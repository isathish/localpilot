using LocalPilot.Acp.Chat;
using LocalPilot.Acp.FileSystem;
using LocalPilot.Acp.Hosting;
using LocalPilot.Acp.Protocol;
using LocalPilot.Acp.Text;
using LocalPilot.Acp.Workspace;
using Xunit;

namespace LocalPilot.Acp.Tests;

public class WorkspaceFolderTests
{
    private static readonly string Profile = Path.Combine(Path.GetTempPath(), "lp-profile");
    private static readonly string Solution = Path.Combine(Path.GetTempPath(), "lp-src", "App");

    [Fact]
    public void SolutionFolderWins()
    {
        var c = WorkspaceFolder.Choose(Solution + Path.DirectorySeparatorChar, Profile, _ => true);
        Assert.False(c.IsFallback);
        Assert.Equal(Path.GetFullPath(Solution), c.Path);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NoSolutionUsesLocalPilotFolderInProfile(string? solution)
    {
        var c = WorkspaceFolder.Choose(solution, Profile, _ => true);
        Assert.True(c.IsFallback);
        Assert.Equal(Path.Combine(Path.GetFullPath(Profile), "LocalPilot"), c.Path);
    }

    [Fact]
    public void MissingSolutionFolderFallsBack() =>
        Assert.True(WorkspaceFolder.Choose(Solution, Profile, _ => false).IsFallback);

    [Fact]
    public void OpeningASolutionMovesAnEmptyChatAndOffersToMoveAConversation()
    {
        string fallback = WorkspaceFolder.FallbackFor(Profile);
        var next = new WorkspaceChoice(Solution, false);
        Assert.Equal(FolderSwitch.SwitchNow, WorkspaceFolder.Decide(fallback, next, hasConversation: false));
        Assert.Equal(FolderSwitch.Offer, WorkspaceFolder.Decide(fallback, next, hasConversation: true));
    }

    [Fact]
    public void SameFolderClosingTheSolutionOrNotStartedNeverMoves()
    {
        Assert.Equal(FolderSwitch.None, WorkspaceFolder.Decide(Solution + Path.DirectorySeparatorChar, new WorkspaceChoice(Solution, false), true));
        Assert.Equal(FolderSwitch.None, WorkspaceFolder.Decide(Solution, new WorkspaceChoice(WorkspaceFolder.FallbackFor(Profile), true), false));
        Assert.Equal(FolderSwitch.None, WorkspaceFolder.Decide(null, new WorkspaceChoice(Solution, false), false));
    }

    [Fact]
    public void NoticeSaysHowToLetLocalPilotEdit() => Assert.Contains("Open a folder or solution", WorkspaceFolder.NoFolderNotice);
}

public class ComposerTests
{
    [Fact]
    public void SendNeedsInputAndAnIdleAgent()
    {
        Assert.False(Composer.Compute(AgentStatus.Ready, isBusy: false, hasText: false, attachments: 0).CanSend);
        Assert.True(Composer.Compute(AgentStatus.Ready, false, true, 0).CanSend);
        Assert.True(Composer.Compute(AgentStatus.Ready, false, false, 1).CanSend);
        Assert.False(Composer.Compute(AgentStatus.Starting, false, true, 0).CanSend);
    }

    [Theory]
    [InlineData(AgentStatus.Stopped)]
    [InlineData(AgentStatus.Error)]
    public void SendingStartsAStoppedOrFailedAgent(AgentStatus status) =>
        Assert.True(Composer.Compute(status, false, true, 0).CanSend);

    [Fact]
    public void BusySwapsSendForStop()
    {
        var busy = Composer.Compute(AgentStatus.Ready, isBusy: true, hasText: true, attachments: 0);
        Assert.True(busy.ShowStop);
        Assert.False(busy.CanSend);
        Assert.True(busy.CanEdit);
        Assert.Contains("Esc", busy.Placeholder);
        Assert.False(Composer.Compute(AgentStatus.Ready, false, true, 0).ShowStop);
    }

    [Theory]
    [InlineData("  Fix the build\nmore detail", "Fix the build")]
    [InlineData("", "New chat")]
    public void TitlesComeFromTheFirstLine(string prompt, string title) => Assert.Equal(title, Composer.TitleFrom(prompt));

    [Fact]
    public void LongTitlesAreShortened()
    {
        string t = Composer.TitleFrom(new string('a', 200), max: 20);
        Assert.Equal(20, t.Length);
        Assert.EndsWith("…", t);
    }
}

public class ApprovalChoicesTests
{
    [Fact]
    public void OrderedAllowOnceAllowForChatDenyWithAccessKeys()
    {
        var choices = ApprovalChoices.For(new[]
        {
            new PermissionOption("reject_once", "Reject", "reject_once"),
            new PermissionOption("allow_always", "Always allow edits in this session", "allow_always"),
            new PermissionOption("allow_once", "Allow", "allow_once"),
        });
        Assert.Equal(new[] { "_Allow once", "Allow for this _chat", "_Deny" }, choices.Select(c => c.Label));
        Assert.Equal(new[] { "allow_once", "allow_always", "reject_once" }, choices.Select(c => c.OptionId));
        Assert.Equal(new[] { true, true, false }, choices.Select(c => c.IsAllow));
        Assert.Equal("Always allow edits in this session", choices[1].Tooltip);
    }

    [Fact]
    public void UnknownKindsKeepTheAgentsName()
    {
        var c = Assert.Single(ApprovalChoices.For(new[] { new PermissionOption("x", "Something else", "custom") }));
        Assert.Equal("Something else", c.Label);
    }

    [Fact]
    public void StatusTextPerState()
    {
        Assert.Equal("Waiting for your approval", ApprovalChoices.StatusText(PermissionState.Pending, null));
        Assert.Equal("You chose: Allow", ApprovalChoices.StatusText(PermissionState.Answered, "Allow"));
        Assert.StartsWith("Not answered", ApprovalChoices.StatusText(PermissionState.Cancelled, null));
    }
}

public class SetupProblemsTests
{
    [Fact]
    public void NodeMissingIsRecognised()
    {
        var p = SetupProblems.FromStatus(AgentStatus.Error, $"LocalPilot needs Node.js 18.17.0 or newer, and none was found. Install the LTS from {NodeLocator.DownloadUrl}.\nTried: a, b", 0);
        Assert.Equal(SetupProblemKind.NodeMissing, p.Kind);
        Assert.DoesNotContain("Tried", p.Message);
    }

    [Fact]
    public void MissingCliAndCrashes()
    {
        Assert.Equal(SetupProblemKind.CliMissing, SetupProblems.FromStatus(AgentStatus.Error, @"The bundled LocalPilot CLI is missing (C:\x\cli.js). Reinstall the extension.", 0).Kind);
        Assert.Equal(SetupProblemKind.AgentFailed, SetupProblems.FromStatus(AgentStatus.Error, "LocalPilot stopped.\n\nstack…", 0).Kind);
    }

    [Fact]
    public void ReadyWithoutModelsAsksForAModelServer()
    {
        Assert.Equal(SetupProblemKind.NoModels, SetupProblems.FromStatus(AgentStatus.Ready, "LocalPilot 1.12.0", 0).Kind);
        Assert.Equal(SetupProblemKind.None, SetupProblems.FromStatus(AgentStatus.Ready, "LocalPilot 1.12.0", 3).Kind);
        Assert.Equal(SetupProblemKind.None, SetupProblems.FromStatus(AgentStatus.Starting, string.Empty, 0).Kind);
    }

    [Theory]
    [InlineData("**Error:** Could not reach the model server for qwen3:8b. Check that it is running", true)]
    [InlineData("connect ECONNREFUSED 127.0.0.1:11434", true)]
    [InlineData("TypeError: fetch failed", true)]
    [InlineData("The model refused this request.", false)]
    [InlineData(null, false)]
    public void ModelServerDown(string? text, bool down) => Assert.Equal(down, SetupProblems.IsModelServerDown(text));

    [Fact]
    public void ModelServerDownDropsTheMarkdownMarker() =>
        Assert.Equal("Could not reach the model server.", SetupProblems.ModelServerDown("**Error:** Could not reach the model server.\nmore").Message);
}

public class PromptReferencesTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "lp-ws");

    [Fact]
    public void ResolvesRelativeQuotedAndAbsoluteReferencesThatExist()
    {
        string a = Path.GetFullPath(Path.Combine(Root, "src", "A.cs"));
        string b = Path.GetFullPath(Path.Combine(Root, "My Docs", "b.md"));
        string abs = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "other.txt"));
        var exists = new HashSet<string>(new[] { a, b, abs }, StringComparer.OrdinalIgnoreCase);
        var files = PromptReferences.Files($"Compare #file:src/A.cs, #file:\"My Docs/b.md\" and #file:{abs}. Also #file:missing.cs", Root, exists.Contains);
        Assert.Equal(new[] { a, b, abs }, files);
    }

    [Fact]
    public void IgnoresLookalikesAndDuplicates()
    {
        string a = Path.GetFullPath(Path.Combine(Root, "A.cs"));
        var files = PromptReferences.Files("issue#file:A.cs ##file:A.cs #file:A.cs #file:A.cs", Root, p => p == a);
        Assert.Equal(new[] { a }, files);
        Assert.Empty(PromptReferences.Files("no references", Root, _ => true));
    }
}

public class ChatThreadsTests
{
    [Fact]
    public void ListsChatsPerFolderNewestFirstAndPersists()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lp-threads-" + Guid.NewGuid().ToString("N"));
        string file = Path.Combine(dir, "chats.json");
        try
        {
            var t0 = new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);
            var threads = new ChatThreads(file);
            int changed = 0;
            threads.Changed += () => changed++;
            threads.Touch("s1", @"C:\src\App", "Fix the build\nplease", t0);
            threads.Touch("s2", @"C:\src\App", "Write tests", t0.AddMinutes(5));
            threads.Touch("s3", @"C:\src\Other", "Elsewhere", t0.AddMinutes(6));
            threads.Touch("s1", @"C:\src\App", "a later prompt", t0.AddMinutes(10));
            Assert.Equal(4, changed);

            var app = threads.For(@"C:\src\App");
            Assert.Equal(new[] { "s1", "s2" }, app.Select(t => t.SessionId));
            Assert.Equal("Fix the build", app[0].Title);

            var reloaded = new ChatThreads(file);
            Assert.Equal(new[] { "s1", "s2" }, reloaded.For(@"C:\src\App").Select(t => t.SessionId));
            reloaded.Remove("s2");
            Assert.Equal(new[] { "s1" }, new ChatThreads(file).For(@"C:\src\App").Select(t => t.SessionId));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void KeepsAtMostTheNewestFifty()
    {
        var threads = new ChatThreads(null);
        var t0 = DateTimeOffset.UnixEpoch;
        for (int i = 0; i < ChatThreads.MaxThreads + 5; i++)
        {
            threads.Touch($"s{i}", "/w", $"prompt {i}", t0.AddMinutes(i));
        }

        var list = threads.For("/w");
        Assert.Equal(ChatThreads.MaxThreads, list.Count);
        Assert.Equal($"s{ChatThreads.MaxThreads + 4}", list[0].SessionId);
        Assert.DoesNotContain(list, t => t.SessionId == "s0");
    }

    [Fact]
    public void ADamagedFileStartsEmpty()
    {
        string file = Path.Combine(Path.GetTempPath(), "lp-bad-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(file, "{ not json");
        try
        {
            Assert.Empty(new ChatThreads(file).For("/w"));
        }
        finally
        {
            File.Delete(file);
        }
    }
}

public class ReviewTests
{
    [Fact]
    public async Task UndoRestoresTheOriginalAndKeepForgets()
    {
        var mem = new MemoryFs();
        mem.Text["/w/a.cs"] = "original";
        var fs = new TrackingFileSystem(mem);
        var forgotten = new List<string>();
        fs.FileForgotten += forgotten.Add;
        await fs.WriteTextFileAsync("/w/a.cs", "edited once", CancellationToken.None);
        await fs.WriteTextFileAsync("/w/a.cs", "edited twice", CancellationToken.None);
        await fs.WriteTextFileAsync("/w/b.cs", "kept", CancellationToken.None);

        Assert.True(await fs.RevertAsync("/w/a.cs", CancellationToken.None));
        Assert.Equal("original", mem.Text["/w/a.cs"]);
        Assert.True(fs.Forget("/w/b.cs"));
        Assert.Equal("kept", mem.Text["/w/b.cs"]);
        Assert.Empty(fs.Changes);
        Assert.Equal(new[] { "/w/a.cs", "/w/b.cs" }, forgotten);
        Assert.False(await fs.RevertAsync("/w/a.cs", CancellationToken.None));
        Assert.False(fs.Forget("/w/b.cs"));
    }

    [Fact]
    public async Task UndoDeletesAFileTheAgentCreated()
    {
        string path = Path.Combine(Path.GetTempPath(), "lp-new-" + Guid.NewGuid().ToString("N") + ".txt");
        var fs = new TrackingFileSystem(new DiskFileSystem());
        await fs.WriteTextFileAsync(path, "new file", CancellationToken.None);
        Assert.True(File.Exists(path));
        Assert.True(await fs.RevertAsync(path, CancellationToken.None));
        Assert.False(File.Exists(path));
    }

    private sealed class MemoryFs : IAcpFileSystem
    {
        public Dictionary<string, string> Text { get; } = new();

        public Task<string> ReadTextFileAsync(string path, CancellationToken cancellationToken) =>
            this.Text.TryGetValue(path, out var t) ? Task.FromResult(t) : Task.FromException<string>(new FileNotFoundException(path));

        public Task WriteTextFileAsync(string path, string content, CancellationToken cancellationToken)
        {
            this.Text[path] = content;
            return Task.CompletedTask;
        }
    }
}

public class LoadedChatTests
{
    [Fact]
    public void ReplayFillsRowsThenStateKeepsThem()
    {
        var chat = new ChatSession();
        int cleared = 0;
        chat.Cleared += () => cleared++;
        chat.Reset(new SessionState("old", Array.Empty<SessionMode>(), null, Array.Empty<ModelChoice>(), null));
        chat.Reset(new SessionState("s9", Array.Empty<SessionMode>(), null, Array.Empty<ModelChoice>(), null));
        chat.Apply(new UserMessageChunk("s9", "earlier question"));
        chat.Apply(new AgentMessageChunk("s9", "earlier answer"));
        chat.SetState(new SessionState("s9", new[] { new SessionMode("ask", "Ask", null) }, "ask", new[] { new ModelChoice("ollama/qwen3", "qwen3") }, "ollama/qwen3"));
        Assert.Equal(2, chat.Items.Count);
        Assert.Equal("ask", chat.CurrentModeId);
        Assert.Equal("ollama/qwen3", chat.CurrentModelId);
        Assert.Single(chat.Models);
        Assert.Equal(2, cleared);
        Assert.False(((AssistantItem)chat.Items[1]).IsStreaming);
    }
}
