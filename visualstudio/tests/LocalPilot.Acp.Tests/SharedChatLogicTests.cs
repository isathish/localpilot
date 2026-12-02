using System.Globalization;
using System.Text.Json.Nodes;
using LocalPilot.Acp.Chat;
using LocalPilot.Acp.FileSystem;
using LocalPilot.Acp.Hosting;
using LocalPilot.Acp.Management;
using LocalPilot.Acp.Protocol;
using Xunit;

namespace LocalPilot.Acp.Tests;

/// <summary>The UI-agnostic chat logic the SSMS chat (and any other client) shares: requests, slash menu, setup bar, texts.</summary>
public class ChatRequestsTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "lp-req");
    private static readonly string Existing = Path.Combine(Root, "src", "a.sql");

    private static bool Exists(string p) => string.Equals(p, Existing, StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void NothingToSendIsNull()
    {
        Assert.Null(ChatRequests.Build("   ", null, [], null, Root, Exists));
        Assert.Null(ChatRequests.Build(null, string.Empty, [], null, Root, Exists));
    }

    [Fact]
    public void PlainTextGoesAsTyped()
    {
        var r = ChatRequests.Build("  Why is this slow?  ", null, [], null, Root, Exists)!;
        Assert.Equal("Why is this slow?", r.Text);
        Assert.Equal("Why is this slow?", r.Display);
        Assert.Empty(r.Context);
        Assert.False(r.IsCommand);
    }

    [Fact]
    public void ChipsBecomeBlocksAndAreListedInTheDisplay()
    {
        var chips = new[] { new ChatAttachment("a.sql", Existing, null), new ChatAttachment("SQLQuery1.sql", Path.Combine(Root, "SQLQuery1.sql"), "SELECT 1") };
        var r = ChatRequests.Build("Compare these", null, chips, null, Root, Exists)!;
        Assert.Equal(2, r.Context.Count);
        Assert.Equal("resource_link", (string?)r.Context[0]["type"]);
        Assert.Equal("resource", (string?)r.Context[1]["type"]);
        Assert.Equal("SELECT 1", (string?)r.Context[1]["resource"]!["text"]);
        Assert.Equal("Compare these\n📎 a.sql  📎 SQLQuery1.sql", r.Display);
    }

    [Fact]
    public void ChipsAloneAskToExplain()
    {
        var r = ChatRequests.Build(string.Empty, null, [new ChatAttachment("a.sql", Existing, null)], null, Root, Exists)!;
        Assert.Equal(ChatRequests.DefaultPrompt, r.Text);
        Assert.Single(r.Context);
    }

    [Fact]
    public void FileReferencesAreLinkedOnceAndOnlyWhenTheFileExists()
    {
        var r = ChatRequests.Build("Look at #file:src/a.sql and #file:missing.sql", null, [new ChatAttachment("a.sql", Existing, null)], null, Root, Exists)!;
        Assert.Single(r.Context); // the chip already links a.sql; missing.sql does not exist
        var r2 = ChatRequests.Build("Look at #file:src/a.sql", null, [], null, Root, Exists)!;
        Assert.Single(r2.Context);
        Assert.EndsWith("📎 a.sql", r2.Display, StringComparison.Ordinal);
    }

    [Fact]
    public void TheCurrentQueryGoesAlongUnlessItIsAlreadyAChip()
    {
        var query = new ChatAttachment("SQLQuery1.sql", Path.Combine(Root, "SQLQuery1.sql"), "T-SQL query ...");
        var r = ChatRequests.Build("Explain", null, [], query, Root, Exists)!;
        Assert.Single(r.Context);
        Assert.Equal("resource", (string?)r.Context[0]["type"]);
        Assert.Contains("📎 SQLQuery1.sql", r.Display, StringComparison.Ordinal);

        var twice = ChatRequests.Build("Explain", null, [query], query, Root, Exists)!;
        Assert.Single(twice.Context);
    }

    [Fact]
    public void ACurrentFileWithoutTextGoesOnlyWhenItExists()
    {
        Assert.Single(ChatRequests.Build("Explain", null, [], new ChatAttachment("a.sql", Existing, null), Root, Exists)!.Context);
        Assert.Empty(ChatRequests.Build("Explain", null, [], new ChatAttachment("b.sql", Path.Combine(Root, "b.sql"), null), Root, Exists)!.Context);
    }

    [Fact]
    public void ACommandGoesAsTypedWithoutContext()
    {
        var query = new ChatAttachment("SQLQuery1.sql", Path.Combine(Root, "SQLQuery1.sql"), "SELECT 1");
        var r = ChatRequests.Build("keep the schema", "/compact", [query], query, Root, Exists)!;
        Assert.True(r.IsCommand);
        Assert.Equal("/compact keep the schema", r.Text);
        Assert.Empty(r.Context);
        Assert.True(ChatRequests.Build(string.Empty, "/cost", [], null, Root, Exists)!.IsCommand);
    }

    [Fact]
    public void MergePromptFencesTheBlock()
    {
        string p = ChatRequests.MergePrompt("a.sql", Existing, "sql", "SELECT 1\n");
        Assert.Contains("```sql\nSELECT 1\n```", p, StringComparison.Ordinal);
        Assert.StartsWith("Merge this code block into a.sql (", p, StringComparison.Ordinal);
    }
}

public class SlashMenuTests
{
    private static readonly SlashCommand[] All =
    [
        new("compact", "Summarize older messages to free context", "what the summary should keep (optional)"),
        new("cost", "Tokens and cost of this chat", null),
        new("context", "How full the context window is", null),
    ];

    [Fact]
    public void OpensForASlashAndFilters()
    {
        var m = new SlashMenu();
        Assert.False(m.Update(All, "hello"));
        Assert.False(m.IsOpen);
        Assert.True(m.Update(All, "/co"));
        Assert.Equal(new[] { "compact", "cost", "context" }, m.Matches.Select(c => c.Name));
        Assert.Equal(0, m.Index);
        Assert.False(m.Update(All, "/co")); // same list
        m.Update(All, "/cos");
        Assert.Equal("cost", Assert.Single(m.Matches).Name);
    }

    [Fact]
    public void UpAndDownWrap()
    {
        var m = new SlashMenu();
        m.Update(All, "/");
        m.Move(-1);
        Assert.Equal(2, m.Index);
        m.Move(1);
        Assert.Equal(0, m.Index);
    }

    [Fact]
    public void PickingMakesAChipAndClosesTheList()
    {
        var m = new SlashMenu();
        m.Update(All, "/com");
        Assert.True(m.Pick());
        Assert.Equal("/compact", m.PendingText);
        Assert.Equal("what the summary should keep (optional)", m.PendingHint);
        Assert.False(m.IsOpen);
        m.Update(All, "/co"); // no list while a command is picked
        Assert.False(m.IsOpen);
        Assert.Equal("/compact what the summary should keep (optional). Enter runs it, Esc removes it.", m.Placeholder("fallback", busy: false));
        Assert.Equal("fallback", m.Placeholder("fallback", busy: true));
        Assert.False(new SlashMenu().Pick());
    }

    [Fact]
    public void EscClosesUntilTheTextChangesThenRemovesThePick()
    {
        var m = new SlashMenu();
        m.Update(All, "/co");
        m.Close(All, "/co");
        Assert.False(m.IsOpen);
        m.Update(All, "/co");
        Assert.False(m.IsOpen); // still closed for the same text
        m.Update(All, "/c");
        Assert.True(m.IsOpen); // typing brings it back

        m.Pick(All[1]);
        Assert.True(m.CanClose);
        m.Close(All, string.Empty);
        Assert.Null(m.Pending);
        Assert.False(m.CanClose);
    }

    [Fact]
    public void EnterRunsACompleteCommandWithoutInput()
    {
        var m = new SlashMenu();
        m.Update(All, "/cost");
        Assert.False(m.EnterPicks("/cost")); // runs at once
        m.Update(All, "/co");
        Assert.True(m.EnterPicks("/co"));
        m.Update(All, "/compact");
        Assert.True(m.EnterPicks("/compact")); // takes input: pick it
        Assert.Equal("/cost: press Enter to run it, Esc to remove it.", Picked(All[1]).Placeholder("x", busy: false));
    }

    private static SlashMenu Picked(SlashCommand c)
    {
        var m = new SlashMenu();
        m.Pick(c);
        return m;
    }
}

public class SetupBarTests
{
    private const string NodeError = "LocalPilot needs Node.js 18.17.0 or newer. Install it from https://nodejs.org/en/download, then Restart.";

    [Fact]
    public void ActionsFitTheProblem()
    {
        Assert.Equal(new SetupActions(true, false, false, false, true, true), SetupActions.For(SetupProblemKind.NodeMissing));
        Assert.Equal(new SetupActions(false, true, true, true, false, false), SetupActions.For(SetupProblemKind.NoModelServer));
        Assert.Equal(SetupActions.For(SetupProblemKind.NoModelServer), SetupActions.For(SetupProblemKind.NoModels));
        Assert.True(SetupActions.For(SetupProblemKind.AgentFailed).Restart);
        Assert.Equal(SetupActions.None, SetupActions.For(SetupProblemKind.None));
        Assert.True(SetupActions.IsBlocking(SetupProblemKind.CliMissing));
        Assert.False(SetupActions.IsBlocking(SetupProblemKind.NoModels));
        Assert.Equal("providers", SetupActions.SettingsSection(SetupProblemKind.NoModels));
        Assert.Null(SetupActions.SettingsSection(SetupProblemKind.AgentFailed));
    }

    [Fact]
    public void ShowsTheStatusProblem()
    {
        var bar = new SetupBar();
        Assert.False(bar.OnStatus(AgentStatus.Starting, string.Empty, 0));
        Assert.True(bar.OnStatus(AgentStatus.Error, NodeError, 0));
        Assert.Equal(SetupProblemKind.NodeMissing, bar.Problem.Kind);
        Assert.True(bar.Actions.GetNode);
        Assert.True(bar.OnStatus(AgentStatus.Ready, "LocalPilot 1.13.0", 3));
        Assert.False(bar.IsVisible);
        bar.OnStatus(AgentStatus.Ready, string.Empty, 0);
        Assert.Equal(SetupProblemKind.NoModels, bar.Problem.Kind);
    }

    [Fact]
    public void AClosedBarStaysClosedUntilTheStatusChanges()
    {
        var bar = new SetupBar();
        bar.OnStatus(AgentStatus.Error, NodeError, 0);
        bar.Dismiss();
        Assert.False(bar.IsVisible);
        bar.OnStatus(AgentStatus.Error, NodeError, 0);
        Assert.False(bar.IsVisible);
        bar.OnStatus(AgentStatus.Starting, string.Empty, 0);
        bar.OnStatus(AgentStatus.Error, NodeError, 0);
        Assert.True(bar.IsVisible);
    }

    [Fact]
    public void AModelServerErrorStaysWhileTheAgentIsReady()
    {
        var bar = new SetupBar();
        bar.OnStatus(AgentStatus.Ready, string.Empty, 2);
        bar.OnModelServerDown("**Error:** Could not reach the model server at http://localhost:11434");
        Assert.Equal(SetupProblemKind.NoModelServer, bar.Problem.Kind);
        Assert.Equal("Could not reach the model server at http://localhost:11434", bar.Problem.Message);
        bar.OnStatus(AgentStatus.Ready, string.Empty, 2);
        Assert.Equal(SetupProblemKind.NoModelServer, bar.Problem.Kind);
        bar.Clear();
        Assert.False(bar.IsVisible);
        bar.Dismiss();
        bar.OnModelServerDown("ECONNREFUSED");
        Assert.True(bar.IsVisible); // a new error shows again
    }
}

public class ChatTextTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void WhenIsRelative()
    {
        Assert.Equal("just now", ChatText.When(Now.AddSeconds(-20), Now));
        Assert.Equal("5 min ago", ChatText.When(Now.AddMinutes(-5), Now));
        Assert.Equal("3 h ago", ChatText.When(Now.AddHours(-3), Now));
        Assert.Equal(Now.AddDays(-2).ToLocalTime().ToString("d MMM", CultureInfo.InvariantCulture), ChatText.When(Now.AddDays(-2), Now, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void StatusLine()
    {
        Assert.Equal("Starting LocalPilot…", ChatText.Status(AgentStatus.Starting, false, null, string.Empty));
        Assert.Equal("Working · qwen3", ChatText.Status(AgentStatus.Ready, true, "qwen3", string.Empty));
        Assert.Equal("Ready · qwen3", ChatText.Status(AgentStatus.Ready, false, "qwen3", "x"));
        Assert.Equal("Ready · LocalPilot 1.13", ChatText.Status(AgentStatus.Ready, false, null, "LocalPilot 1.13"));
        Assert.Equal("Ready", ChatText.Status(AgentStatus.Ready, false, string.Empty, string.Empty));
        Assert.Equal("LocalPilot is not running", ChatText.Status(AgentStatus.Error, false, null, "boom"));
        Assert.Equal("LocalPilot is stopped", ChatText.Status(AgentStatus.Stopped, false, null, string.Empty));
    }

    [Theory]
    [InlineData("completed", "Done", "✓")]
    [InlineData("failed", "Failed", "○")]
    [InlineData("in_progress", "Running", "▸")]
    [InlineData("pending", "Waiting", "○")]
    public void ToolAndPlanStates(string status, string word, string glyph)
    {
        Assert.Equal(word, ChatText.ToolState(status));
        Assert.Equal(glyph, ChatText.PlanGlyph(status));
    }

    [Fact]
    public void ChangedFiles()
    {
        string root = Path.Combine(Path.GetTempPath(), "lp-root");
        Assert.Equal("new", ChatText.ChangeSummary(new ChangedFile(Path.Combine(root, "a.sql"), null, "x", 1)));
        Assert.Equal("edited", ChatText.ChangeSummary(new ChangedFile(Path.Combine(root, "a.sql"), "y", "x", 1)));
        Assert.Equal("edited ×3", ChatText.ChangeSummary(new ChangedFile(Path.Combine(root, "a.sql"), "y", "x", 3)));
        Assert.Equal(string.Empty, ChatText.ChangeFolder(Path.Combine(root, "a.sql"), root));
        Assert.Equal(Path.Combine("db", "views"), ChatText.ChangeFolder(Path.Combine(root, "db", "views", "v.sql"), root + Path.DirectorySeparatorChar));
        string other = Path.Combine(Path.GetTempPath(), "elsewhere");
        Assert.Equal(other, ChatText.ChangeFolder(Path.Combine(other, "b.sql"), root));
        Assert.Equal(other, ChatText.ChangeFolder(Path.Combine(other, "b.sql"), null));
    }

    [Fact]
    public void ErrorAnswers()
    {
        Assert.True(ChatText.IsErrorAnswer("Sorry.\n\n**Error:** ECONNREFUSED", streaming: false));
        Assert.False(ChatText.IsErrorAnswer("**Error:** still streaming", streaming: true));
        Assert.False(ChatText.IsErrorAnswer("All good", streaming: false));
        Assert.Equal("**Error:** ECONNREFUSED", ChatText.ErrorPart("Sorry.\n\n**Error:** ECONNREFUSED"));
        Assert.Equal("plain", ChatText.ErrorPart("plain"));
    }

    [Fact]
    public void ApplyQuestionAndTarget()
    {
        Assert.Equal("Create a.sql from this code block?", ChatText.ApplyQuestion(new CodePlan("create", "x", 0, 0), "a.sql"));
        Assert.Equal("Replace lines 3-5 of a.sql with this code block?", ChatText.ApplyQuestion(new CodePlan("merge", "x", 2, 4), "a.sql"));
        Assert.Equal("Replace the contents of a.sql with this code block?", ChatText.ApplyQuestion(new CodePlan("replace", "x", 0, 0), "a.sql"));

        string root = Path.Combine(Path.GetTempPath(), "lp-apply");
        Assert.Equal(Path.Combine(root, "db", "a.sql"), ChatText.ApplyTarget("db/a.sql", root));
        Assert.Null(ChatText.ApplyTarget("db/a.sql", null));
        Assert.Null(ChatText.ApplyTarget("  ", root));
        string abs = Path.Combine(Path.GetTempPath(), "x.sql");
        Assert.Equal(abs, ChatText.ApplyTarget(abs, root));
    }

    [Fact]
    public void SsmsSuggestionsAreReadyToSend()
    {
        Assert.Equal(4, Suggestions.Ssms.Count);
        Assert.All(Suggestions.Ssms, s =>
        {
            Assert.False(string.IsNullOrWhiteSpace(s.Title));
            Assert.False(string.IsNullOrWhiteSpace(s.Prompt));
            Assert.Matches("^[A-Z][A-Za-z]+$", s.Icon); // a KnownMonikers name
        });
    }
}

public class ExecutableSearchTests
{
    [Fact]
    public void FindsOnPathInOrder()
    {
        string a = Path.Combine(Path.GetTempPath(), "lp-a");
        string b = Path.Combine(Path.GetTempPath(), "lp-b");
        string path = $"{a};\"{b}\";;";
        Assert.Equal(Path.Combine(b, "ollama.exe"), ExecutableSearch.FindOnPath("ollama.exe", path, p => p == Path.Combine(b, "ollama.exe")));
        Assert.Null(ExecutableSearch.FindOnPath("ollama.exe", path, _ => false));
        Assert.Null(ExecutableSearch.FindOnPath("ollama.exe", null, _ => true));
    }

    [Fact]
    public void FindsOllamaOnPathOrInItsInstallFolder()
    {
        string local = Path.Combine(Path.GetTempPath(), "lp-local");
        string installed = Path.Combine(local, "Programs", "Ollama", "ollama.exe");
        string bin = Path.Combine(Path.GetTempPath(), "lp-bin");
        Assert.Equal(installed, ExecutableSearch.FindOllama(bin, local, p => p == installed));
        Assert.Equal(Path.Combine(bin, "ollama"), ExecutableSearch.FindOllama(bin, local, p => p == Path.Combine(bin, "ollama")));
        Assert.Null(ExecutableSearch.FindOllama(bin, null, _ => false));
    }
}

public class SettingsTextTests
{
    private static readonly CultureInfo C = CultureInfo.InvariantCulture;

    [Fact]
    public void SectionsAreVsCodesInOrder()
    {
        Assert.Equal(
            new[] { "dashboard", "providers", "models", "gallery", "approvals", "skills", "mcp", "secrets", "memory", "advanced" },
            SettingsText.Sections.Select(s => s.Id));
        Assert.Equal(ManageMethods.ModelsGallery, SettingsText.SectionMethod("gallery"));
        Assert.Equal(ManageMethods.SkillsList, SettingsText.SectionMethod("skills"));
        Assert.Null(SettingsText.SectionMethod("providers"));
        Assert.Equal(AgentSettings.Kinds, SettingsText.ApprovalKinds.Select(k => k.Kind));
    }

    [Fact]
    public void LevelsAndMask()
    {
        Assert.Equal(new[] { "ask", "safe", "always", "never" }, SettingsText.Levels(terminal: true).Select(l => l.Key));
        Assert.Equal(new[] { "ask", "always", "never" }, SettingsText.Levels(terminal: false).Select(l => l.Key));
        Assert.Equal("•••", SettingsText.Mask("abc"));
        Assert.Equal(40, SettingsText.Mask(new string('x', 99)).Length);
        Assert.Equal(string.Empty, SettingsText.Mask(null));
    }

    [Fact]
    public void DashboardTexts()
    {
        var d = Dashboard.Parse(JsonNode.Parse("""
            {"days":30,"available":true,"runs":1200,"done":1100,"stopped":50,"failed":50,"modelCalls":3400,"promptTokens":1234567,"completionTokens":89012,
             "costUsd":0,"unpricedCalls":0,"toolCalls":5600,"tokPerSec":42.3,
             "models":[{"model":"ollama/qwen3","calls":10,"promptTokens":100,"completionTokens":50,"remote":false},
                       {"model":"openai/gpt","calls":2,"promptTokens":10,"completionTokens":5,"costUsd":0.5,"remote":true},
                       {"model":"x/y","calls":1,"promptTokens":1,"completionTokens":1,"remote":true}]}
            """));
        Assert.Equal("1,200 runs · 1100 done · 50 stopped · 50 failed (last 30 days)", SettingsText.DashboardSummary(d, C));
        Assert.Equal("1,234,567 tokens in · 89,012 out · 3,400 model calls · 42.3 tok/s", SettingsText.DashboardTokens(d, C));
        Assert.Equal("5,600 tool calls", SettingsText.DashboardTools(d, C));
        Assert.Equal("10 calls · 150 tokens · local", SettingsText.DashboardModel(d.Models[0], C));
        Assert.Equal("2 calls · 15 tokens · $0.50", SettingsText.DashboardModel(d.Models[1], C));
        Assert.Equal("1 calls · 2 tokens · price unknown", SettingsText.DashboardModel(d.Models[2], C));
        Assert.StartsWith("Usage is recorded", SettingsText.DashboardSummary(Dashboard.Parse(new JsonObject()), C), StringComparison.Ordinal);
    }

    [Fact]
    public void ProviderAndModelTexts()
    {
        var p = ProviderInfo.Parse(JsonNode.Parse("""{"id":"ollama","name":"Ollama","type":"openai","baseUrl":"http://localhost:11434/v1","enabled":true,"key":{"source":"none"},"probe":{"ok":true,"models":3,"latencyMs":12}}"""));
        Assert.Equal("ollama · openai · http://localhost:11434/v1", SettingsText.ProviderDetail(p));
        Assert.True(SettingsText.ProviderOk(p));
        Assert.False(SettingsText.ProviderOk(p with { Enabled = false }));
        Assert.False(SettingsText.ProviderOk(p with { KeySource = "keychain", KeyOk = false }));
        Assert.Equal("LM Studio (On this machine)", SettingsText.PresetLabel(new ProviderPresetInfo("lmstudio", "LM Studio", "local", "u", false, null, false)));
        Assert.Equal("OpenAI (Cloud API (your key))", SettingsText.PresetLabel(new ProviderPresetInfo("openai", "OpenAI", "cloud", "u", false, null, true)));
        Assert.Equal("OpenRouter (Gateway)", SettingsText.PresetLabel(new ProviderPresetInfo("openrouter", "OpenRouter", "gateway", "u", false, null, true)));
        Assert.Equal("ollama · local", SettingsText.ModelDetail(new ModelEntry("ollama/qwen3", "qwen3", "ollama", false, true)));
        Assert.Equal("openai · cloud", SettingsText.ModelDetail(new ModelEntry("openai/gpt", "gpt", "openai", true, false)));
    }

    [Fact]
    public void DownloadOutcomes()
    {
        Assert.Equal("qwen3 is ready.", SettingsText.DownloadOutcome("qwen3", null));
        Assert.Equal("qwen3: download stopped.", SettingsText.DownloadOutcome("qwen3", new ModelJobInfo("1", "pull", "qwen3", "cancelled", 0.5, "", null)));
        Assert.Equal("qwen3: disk full", SettingsText.DownloadOutcome("qwen3", new ModelJobInfo("1", "pull", "qwen3", "error", 0.5, "detail", "disk full")));
        Assert.Equal("qwen3: detail", SettingsText.DownloadOutcome("qwen3", new ModelJobInfo("1", "pull", "qwen3", "error", 0.5, "detail", null)));
    }

    [Fact]
    public void McpSecretsMemorySkills()
    {
        Assert.Equal("This project (.mcp.json)", SettingsText.McpSource("project"));
        Assert.Equal("odd", SettingsText.McpSource("odd"));
        var s = new SecretInfo("GH_TOKEN", ["github"], "user", DateTimeOffset.FromUnixTimeMilliseconds(0), null);
        Assert.Equal("Used by github", SettingsText.SecretUsedBy(s));
        Assert.Equal("Not used", SettingsText.SecretUsedBy(s with { UsedBy = [] }));
        Assert.StartsWith("Changed ", SettingsText.SecretChanged(s, C), StringComparison.Ordinal);
        Assert.Equal("The secret store is locked: no key", SettingsText.SecretStore(JsonNode.Parse("""{"locked":true,"error":"no key"}""")));
        Assert.Equal(
            "2 secret(s) in /h/.localpilot/secrets.enc · aes-256-gcm, unlocked by keychain. Values are never shown.",
            SettingsText.SecretStore(JsonNode.Parse("""{"locked":false,"count":2,"file":"/h/.localpilot/secrets.enc","cipher":"aes-256-gcm","unlockedBy":"keychain"}""")));
        Assert.Equal("Every project · Prefers CTEs", SettingsText.MemoryDetail(new MemoryNoteInfo("style", "global", "Prefers CTEs", null)));
        Assert.Equal("This project · x", SettingsText.MemoryDetail(new MemoryNoteInfo("n", "project", "x", null)));
        Assert.Equal("built-in · disabled", SettingsText.SkillDetail(new SkillInfo("s", "d", "builtin", true, false, null, false)));
        Assert.Equal("organization · always on (organization)", SettingsText.SkillDetail(new SkillInfo("s", "d", "managed", false, true, null, false)));
    }

    [Fact]
    public void LockNoteAndSettingValues()
    {
        var open = AgentSettings.Parse(new JsonObject());
        Assert.Equal(string.Empty, SettingsText.LockNote(open));
        var locked = AgentSettings.Parse(JsonNode.Parse("""{"locked":{"telemetry.enabled":"policy"},"disabledOptions":{"approvals.terminal":["always"]}}"""));
        Assert.Equal("Your organization's policy decides some of these: telemetry.enabled: policy; approvals.terminal cannot be always", SettingsText.LockNote(locked));
        Assert.Equal("true", SettingsText.SettingValue(true)!.ToJsonString());
        Assert.Equal("40", SettingsText.SettingValue(40)!.ToJsonString());
        Assert.Equal("\"ask\"", SettingsText.SettingValue("ask")!.ToJsonString());
    }
}
