using System.Text.Json.Nodes;
using LocalPilot.Acp.Chat;
using LocalPilot.Acp.FileSystem;
using LocalPilot.Acp.Hosting;
using LocalPilot.Acp.Management;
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

public class SlashCommandsTests
{
    private static readonly SlashCommand[] All =
    [
        new("compact", "Summarize older messages to free context", "what the summary should keep (optional)"),
        new("cost", "Tokens and cost of this chat", null),
        new("context", "How full the context window is", null),
        new("review", "Review the diff", null),
        new("mcp:git:log", "MCP prompt log", "branch"),
    ];

    [Fact]
    public void OpensOnlyForALoneSlashWord()
    {
        Assert.Equal(5, SlashCommands.Filter(All, "/").Count);
        Assert.Empty(SlashCommands.Filter(All, "cost"));
        Assert.Empty(SlashCommands.Filter(All, "/cost now"));
        Assert.Empty(SlashCommands.Filter(All, string.Empty));
        Assert.Empty(SlashCommands.Filter(All, null));
    }

    [Fact]
    public void PrefixMatchesComeBeforeContainsMatches()
    {
        Assert.Equal(new[] { "compact", "cost", "context" }, SlashCommands.Filter(All, "/co").Select(c => c.Name));
        Assert.Equal(new[] { "review", "compact" }, SlashCommands.Filter(All, "/re").Select(c => c.Name)); // "review" by name, "compact" by its description ("free")
        Assert.Equal(new[] { "mcp:git:log" }, SlashCommands.Filter(All, "/GIT").Select(c => c.Name));
        Assert.Equal(2, SlashCommands.Filter(All, "/", max: 2).Count);
    }

    [Fact]
    public void InsertAndMove()
    {
        Assert.Equal("/compact ", SlashCommands.Insert(All[0]));
        Assert.Equal(0, SlashCommands.Move(-1, 1, 3));
        Assert.Equal(2, SlashCommands.Move(-1, -1, 3));
        Assert.Equal(0, SlashCommands.Move(2, 1, 3));
        Assert.Equal(2, SlashCommands.Move(0, -1, 3));
        Assert.Equal(-1, SlashCommands.Move(0, 1, 0));
    }

    [Fact]
    public void ParsesAvailableCommandsAndConfigUpdates()
    {
        var u = SessionUpdate.Parse(JsonNode.Parse("""{"sessionId":"s1","update":{"sessionUpdate":"available_commands_update","availableCommands":[{"name":"compact","description":"Summarize","input":{"hint":"focus"}},{"name":"/cost","description":"Cost"},{"description":"no name"}]}}"""));
        var ac = Assert.IsType<AvailableCommandsUpdated>(u);
        Assert.Equal(new[] { "compact", "cost" }, ac.Commands.Select(c => c.Name));
        Assert.Equal(("focus", (string?)null), (ac.Commands[0].Hint, ac.Commands[1].Hint));
        var cfg = Assert.IsType<ConfigOptionsUpdated>(SessionUpdate.Parse(JsonNode.Parse("""{"sessionId":"s1","update":{"sessionUpdate":"config_option_update","configOptions":[{"id":"mode","currentValue":"plan"},{"id":"model","currentValue":"ollama/qwen3"}]}}""")));
        Assert.Equal(("plan", "ollama/qwen3"), (cfg.ModeId, cfg.ModelId));
    }

    [Fact]
    public void CommandsAreKeptPerSessionEvenBeforeTheSessionIsKnown()
    {
        var chat = new ChatSession();
        int changed = 0;
        chat.CommandsChanged += () => changed++;
        chat.Reset(new SessionState("old", Array.Empty<SessionMode>(), null, Array.Empty<ModelChoice>(), null));
        // The notification for the new session arrives before its session/new answer was applied.
        chat.Apply(new AvailableCommandsUpdated("new", new[] { new SlashCommand("cost", "Cost", null) }));
        Assert.Empty(chat.Commands);
        chat.Reset(new SessionState("new", Array.Empty<SessionMode>(), "agent", Array.Empty<ModelChoice>(), "m1"));
        Assert.Equal("cost", Assert.Single(chat.Commands).Name);
        chat.Apply(new ConfigOptionsUpdated("new", "plan", "m2"));
        Assert.Equal(("plan", "m2"), (chat.CurrentModeId, chat.CurrentModelId));
        Assert.True(changed >= 2);
    }

    [Fact]
    public void AgentInfoReadsTheExtensionMethods()
    {
        var info = AgentInfo.Parse(JsonNode.Parse("""{"protocolVersion":1,"agentInfo":{"name":"localpilot"},"agentCapabilities":{"loadSession":true,"_meta":{"localpilot":{"methods":["_localpilot/session/list","_localpilot/code/plan"],"slashCommands":true}}}}"""));
        Assert.True(info.Supports(AcpMethods.SessionList));
        Assert.True(info.Supports(AcpMethods.CodePlan));
        Assert.False(info.Supports(AcpMethods.SessionDelete));
        Assert.True(info.SlashCommands);
        var old = AgentInfo.Parse(JsonNode.Parse("""{"protocolVersion":1,"agentCapabilities":{"loadSession":true}}"""));
        Assert.Empty(old.Extensions);
        Assert.False(old.Supports(AcpMethods.SessionList));
    }

    [Fact]
    public void SavedChatsAndCodePlansParse()
    {
        var c = SavedChat.Parse(JsonNode.Parse("""{"sessionId":"s1","title":"Fix it","updatedAt":1764400000000,"messageCount":4,"pinned":true}"""));
        Assert.Equal(("s1", "Fix it", 4, true), (c.SessionId, c.Title, c.MessageCount, c.Pinned));
        Assert.Equal(2025, c.UpdatedAt.Year);
        var p = CodePlan.Parse(JsonNode.Parse("""{"kind":"merge","text":"x\n","from":3,"to":5}"""));
        Assert.Equal(("merge", "x\n", 3, 5), (p.Kind, p.Text, p.From, p.To));
        Assert.Equal("create", CodePlan.Fallback(null, "a").Kind);
        Assert.Equal("same", CodePlan.Fallback("a\n", "a").Kind);
        Assert.Equal(("replace", "b\n"), (CodePlan.Fallback("a\n", "b").Kind, CodePlan.Fallback("a\n", "b").Text));
    }
}

public class CodeTargetsTests
{
    // The same cases as the VS Code chat's codePath (media/chat.js).
    [Theory]
    [InlineData("ts src/a.ts", "", "x", "src/a.ts")]
    [InlineData("json title=\"conf/app.json\"", "", "{}", "conf/app.json")]
    [InlineData("python path=tools/run.py", "", "x", "tools/run.py")]
    [InlineData("ts", "src/util/math.ts", "x", "src/util/math.ts")]
    [InlineData("ts", "**src/util/math.ts**", "x", "src/util/math.ts")]
    [InlineData("ts", "### src/util/math.ts", "x", "src/util/math.ts")]
    [InlineData("ts", "File: src/util/math.ts", "x", "src/util/math.ts")]
    [InlineData("ts", "Add this to `src/util/math.ts`:", "x", "src/util/math.ts")]
    [InlineData("ts", "", "// src/util/math.ts", "src/util/math.ts")]
    [InlineData("python", "", "# file: app.py", "app.py")]
    [InlineData("html", "", "<!-- index.html -->", "index.html")]
    public void FindsTheFile(string info, string previous, string first, string path) => Assert.Equal(path, CodeTargets.Find(info, previous, first));

    [Theory]
    [InlineData("ts", "Here is the fix:", "const x = 1;")]
    [InlineData("", "1.5 is the version", "x")]
    [InlineData("bash", "", "# install the deps")]
    [InlineData(null, null, null)]
    public void NoFileWhenNoneIsNamed(string? info, string? previous, string? first) => Assert.Null(CodeTargets.Find(info, previous, first));

    [Fact]
    public void LanguageIsTheFirstWordUnlessItIsAPath()
    {
        Assert.Equal("ts", CodeTargets.Language("ts src/a.ts"));
        Assert.Equal(string.Empty, CodeTargets.Language("src/a.ts"));
        Assert.Equal(string.Empty, CodeTargets.Language(null));
    }

    [Fact]
    public void MarkdownCodeBlocksCarryTheirFileAndWhetherTheyAreClosed()
    {
        var blocks = MarkdownBlocks.Parse("Update `src/a.ts`:\n\n```ts\nexport const a = 1;\n```\n\n```csharp Program.cs\nclass P {}\n```\n\n```py\nprint(1)");
        var code = blocks.Where(b => b.Kind == MarkdownBlockKind.Code).ToList();
        Assert.Equal(3, code.Count);
        Assert.Equal((string?)null, code[0].FilePath); // the path line is two lines up (a blank line between)
        Assert.Equal(("csharp", "Program.cs", true), (code[1].Language, code[1].FilePath, code[1].IsClosed));
        Assert.False(code[2].IsClosed);
        var direct = MarkdownBlocks.Parse("src/a.ts\n```ts\nx\n```").Single(b => b.Kind == MarkdownBlockKind.Code);
        Assert.Equal("src/a.ts", direct.FilePath);
    }

    [Theory]
    [InlineData(100, 100, false)]
    [InlineData(97, 100, false)]
    [InlineData(50, 100, true)]
    [InlineData(0, 0, false)]
    public void ScrolledAwayFromLatest(double offset, double max, bool away) => Assert.Equal(away, ScrollFollow.IsAway(offset, max));
}

public class ManagementModelTests
{
    [Fact]
    public void ProviderStatusSaysWhatToFixFirst()
    {
        ProviderInfo P(string json) => ProviderInfo.Parse(JsonNode.Parse(json));
        Assert.Equal("Disabled", P("""{"id":"a","enabled":false,"key":{"source":"none","ok":false}}""").StatusText);
        Assert.Equal("$OPENAI_API_KEY is not set", P("""{"id":"a","enabled":true,"cloud":true,"key":{"source":"env","ok":false,"env":"OPENAI_API_KEY"}}""").StatusText);
        Assert.Equal("Needs an API key", P("""{"id":"a","enabled":true,"cloud":true,"key":{"source":"none","ok":false}}""").StatusText);
        Assert.Equal("3 models · 12 ms", P("""{"id":"a","enabled":true,"key":{"source":"none","ok":false},"probe":{"ok":true,"models":3,"latencyMs":12}}""").StatusText);
        Assert.Equal("connect ECONNREFUSED", P("""{"id":"a","enabled":true,"key":{"source":"none","ok":false},"probe":{"ok":false,"models":0,"latencyMs":0,"error":"connect ECONNREFUSED"}}""").StatusText);
        Assert.Equal("Key stored", P("""{"id":"a","key":{"source":"keychain","ok":true}}""").KeyText);
    }

    [Fact]
    public void DashboardCostLikeVsCode()
    {
        Assert.Equal("$0.00 (local)", Dashboard.Parse(JsonNode.Parse("""{"days":30,"available":true,"costUsd":0}""")).CostText);
        Assert.Equal("$1.25", Dashboard.Parse(JsonNode.Parse("""{"costUsd":1.25}""")).CostText);
        Assert.Equal("≥ $0.10 · 2 unpriced", Dashboard.Parse(JsonNode.Parse("""{"costUsd":0.1,"unpricedCalls":2}""")).CostText);
        var d = Dashboard.Parse(JsonNode.Parse("""{"days":7,"available":true,"runs":4,"done":3,"failed":1,"promptTokens":1200,"models":[{"model":"ollama/qwen3","calls":5,"costUsd":null}]}"""));
        Assert.Equal((7, 4, 3, 1, 1200L), (d.Days, d.Runs, d.Done, d.Failed, d.PromptTokens));
        Assert.Null(Assert.Single(d.Models).CostUsd);
    }

    [Fact]
    public void ApprovalPresetsMatchLikeVsCode()
    {
        var balanced = new Dictionary<string, string> { ["terminal"] = "ask", ["write"] = "always", ["delete"] = "ask", ["network"] = "always", ["mcp"] = "ask" };
        Assert.Null(ApprovalPresets.Match(balanced)); // all five levels decide, as in VS Code (media/settings.js)
        balanced["mcp"] = "always";
        Assert.Equal("balanced", ApprovalPresets.Match(balanced));
        balanced["terminal"] = "never";
        Assert.Null(ApprovalPresets.Match(balanced));
        Assert.Equal("safe", ApprovalPresets.Match(ApprovalPresets.All[0].Levels));
        var s = AgentSettings.Parse(JsonNode.Parse("""{"defaultModel":"m","approvals":{"terminal":"always"},"maxIterations":40,"memoryEnabled":false}"""));
        Assert.Equal(("always", "ask", 40, false), (s.Approvals["terminal"], s.Approvals["write"], s.MaxIterations, s.MemoryEnabled));
    }

    [Fact]
    public void JobsServersAndSecrets()
    {
        var job = ModelJobInfo.Parse(JsonNode.Parse("""{"id":"j1","kind":"pull","model":"qwen3:8b","status":"running","progress":0.426,"detail":"pulling"}"""));
        Assert.Equal((43, true), (job.Percent, job.IsRunning));
        Assert.Equal(-1, ModelJobInfo.Parse(JsonNode.Parse("""{"progress":-1}""")).Percent);
        Assert.True(McpServerInfo.Parse(JsonNode.Parse("""{"name":"a","source":"user","transport":"stdio","target":"x","enabled":true}""")).Editable);
        Assert.False(McpServerInfo.Parse(JsonNode.Parse("""{"name":"a","source":"managed"}""")).Editable);
        var sec = SecretInfo.Parse(JsonNode.Parse("""{"name":"openai","usedBy":["provider openai"],"source":"cli","updatedAt":1764400000000,"lastUsedAt":null}"""));
        Assert.Equal(("openai", "provider openai", (DateTimeOffset?)null), (sec.Name, sec.UsedBy[0], sec.LastUsed));
    }
}
