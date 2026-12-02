using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using LocalPilot.Acp.Chat;
using LocalPilot.Acp.FileSystem;
using LocalPilot.Acp.Hosting;
using LocalPilot.Acp.JsonRpc;
using LocalPilot.Acp.Management;
using LocalPilot.Acp.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace LocalPilot.Acp.Tests;

/// <summary>
/// Drives the real LocalPilot CLI (<c>node dist/cli.js --acp</c>, built by <c>node esbuild.js</c>; or the copy in
/// <c>LOCALPILOT_CLI_JS</c>) through <see cref="AgentHost"/>, the way the Visual Studio extension does, against a
/// scripted OpenAI-compatible model server, in a throwaway HOME. Covers initialize → session/new → session/prompt →
/// streamed chunks → a read through fs/read_text_file → a permission request answered on the approval card →
/// fs/write_text_file → end of turn; a denied write; Stop; and a new chat on the same agent.
/// </summary>
public sealed class RealCliTests : IAsyncLifetime
{
    private readonly ITestOutputHelper output;
    private readonly string root = Directory.CreateTempSubdirectory("lp-vs-it-").FullName;
    private readonly FakeModel model = new();
    private readonly EditorFs editor;
    private AgentHost host = null!;

    public RealCliTests(ITestOutputHelper output)
    {
        this.output = output;
        this.editor = new EditorFs();
    }

    private string Workspace => Path.Combine(this.root, "ws");

    public async Task InitializeAsync()
    {
        string home = Path.Combine(this.root, "home");
        Directory.CreateDirectory(Path.Combine(home, ".localpilot"));
        Directory.CreateDirectory(this.Workspace);
        this.model.Start();
        var config = new JsonObject
        {
            ["providers"] = new JsonArray(new JsonObject { ["id"] = "fake", ["type"] = "openai", ["baseUrl"] = $"{this.model.BaseUrl}/v1" }),
            ["defaultModel"] = "fake/coder",
            ["telemetry.enabled"] = false,
            ["skills.autoInstall"] = "off",
            ["autoClarify"] = false,
        };
        await File.WriteAllTextAsync(Path.Combine(home, ".localpilot", "config.json"), config.ToJsonString());
        var env = new Dictionary<string, string?>
        {
            ["HOME"] = home,
            ["USERPROFILE"] = home,
            ["APPDATA"] = Path.Combine(home, "AppData", "Roaming"),
            ["LOCALAPPDATA"] = Path.Combine(home, "AppData", "Local"),
            ["XDG_CONFIG_HOME"] = Path.Combine(home, ".config"),
            ["LOCALPILOT_KEYCHAIN"] = "none",
            ["LOCALPILOT_SECRETS_PASSPHRASE"] = "vs-integration-test",
            ["LOCALPILOT_DATA_DIR"] = null,
            ["OPENAI_API_KEY"] = null,
            ["ANTHROPIC_API_KEY"] = null,
        };
        string cli = FindCli();
        var (node, problem) = NodeLocator.Find(Environment.GetEnvironmentVariable("LOCALPILOT_NODE"));
        Assert.True(node is not null, problem?.Message);
        this.output.WriteLine($"node {node!.Version} at {node.Path}; cli {cli}");
        this.host = new AgentHost(() => AgentLaunch.ForCli(node.Path, cli, this.Workspace, "--no-mcp", env), this.editor, "0.0.0-test");
        this.host.Log += line => this.output.WriteLine($"[cli] {line}");
    }

    public async Task DisposeAsync()
    {
        await this.host.DisposeAsync();
        this.model.Dispose();
        try
        {
            Directory.Delete(this.root, recursive: true);
        }
        catch (IOException)
        {
            // A file the agent's process held a moment longer (Windows); the temp folder is not a test failure.
        }
    }

    [Fact]
    public async Task FullPromptRoundTripThroughTheEditor()
    {
        string file = Path.Combine(this.Workspace, "hello.txt");
        await File.WriteAllTextAsync(file, "on disk\n");
        // The editor has unsaved changes: the agent must see those, not the disk.
        this.editor.Buffers[Path.GetFullPath(file)] = "unsaved buffer text\n";
        var autoAnswer = this.AnswerApprovals("allow_once");

        await this.host.StartAsync();
        Assert.True(this.host.Status == AgentStatus.Ready, this.host.StatusDetail);
        string version = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(RepoRoot(), "package.json")))!["version"]!.ToString();
        Assert.Equal(("localpilot", version), (this.host.Agent!.Name, this.host.Agent.Version));
        Assert.True(this.host.Agent.LoadSession);
        Assert.Contains(this.host.Chat.Modes, m => m.Id == "agent");
        Assert.Contains(this.host.Chat.Modes, m => m.Id == "ask");
        Assert.Contains(this.host.Chat.Models, m => m.Id == "fake/coder");
        string firstSession = this.host.Chat.SessionId!;

        var reason = await this.host.SendAsync("Rewrite hello.txt", new[] { ContentBlocks.Link(file) }, "Rewrite hello.txt").WaitAsync(TimeSpan.FromMinutes(2));

        Assert.Equal(StopReason.EndTurn, reason);
        var items = this.host.Chat.Items;
        foreach (var i in items)
        {
            this.output.WriteLine(Describe(i));
        }

        Assert.IsType<UserItem>(items[0]);
        var calls = items.OfType<ToolCallItem>().ToList();
        Assert.Equal(2, calls.Count);
        Assert.Equal(("read", "completed"), (calls[0].Kind, calls[0].Status));
        Assert.Contains("unsaved buffer text", calls[0].Output, StringComparison.Ordinal);
        Assert.Equal(("edit", "completed"), (calls[1].Kind, calls[1].Status));
        var card = Assert.Single(items.OfType<PermissionItem>());
        Assert.Equal((PermissionState.Answered, "Allow"), (card.State, card.Choice));
        Assert.Contains(card.Request.Options, o => o.Kind == "allow_always");
        Assert.Contains(card.Request.Options, o => o.Kind == "reject_once");
        Assert.Contains("unsaved buffer text", card.Request.Detail, StringComparison.Ordinal);
        Assert.StartsWith("All done.", items.OfType<AssistantItem>().First().Text, StringComparison.Ordinal);

        // The read and the write went through the editor's file system.
        Assert.Contains(("fs/read_text_file", Path.GetFullPath(file)), this.editor.Requests);
        Assert.Contains(("fs/write_text_file", Path.GetFullPath(file)), this.editor.Requests);
        Assert.Equal("written by the agent\n", this.editor.Buffers[Path.GetFullPath(file)]);
        var change = Assert.Single(this.host.Files.Changes);
        Assert.Equal(("unsaved buffer text\n", "written by the agent\n"), (change.Before, change.After));
        Assert.Equal(1, this.model.ToolRequests("c1"));

        // The prompt's link reached the model as an @mention of the file.
        Assert.Contains("hello.txt", this.model.FirstUserMessage, StringComparison.Ordinal);

        // A second turn with a write the user rejects: nothing is written and the tool call fails.
        autoAnswer.Dispose();
        using var reject = this.AnswerApprovals("reject_once");
        this.model.Script = "DENY";
        reason = await this.host.SendAsync("DENY: write it again").WaitAsync(TimeSpan.FromMinutes(2));
        Assert.Equal(StopReason.EndTurn, reason);
        Assert.Equal("written by the agent\n", this.editor.Buffers[Path.GetFullPath(file)]);
        var denied = this.host.Chat.Items.OfType<ToolCallItem>().Last();
        Assert.Equal("failed", denied.Status);
        Assert.Contains("declined", denied.Output ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // New chat: a fresh session on the same agent process.
        await this.host.NewChatAsync();
        Assert.NotEqual(firstSession, this.host.Chat.SessionId);
        Assert.Empty(this.host.Chat.Items);
        Assert.Empty(this.host.Files.Changes);

        // Reopening the first chat (the Chats list): session/load replays it into the rows, then mode and models apply.
        await this.host.LoadChatAsync(firstSession);
        Assert.Equal(firstSession, this.host.Chat.SessionId);
        var replayed = this.host.Chat.Items;
        foreach (var i in replayed)
        {
            this.output.WriteLine($"replayed {Describe(i)}");
        }

        Assert.Contains(replayed, i => i is UserItem u && u.Text.Contains("Rewrite hello.txt", StringComparison.Ordinal));
        Assert.Contains(replayed, i => i is AssistantItem a && a.Text.StartsWith("All done.", StringComparison.Ordinal));
        Assert.False(this.host.Chat.IsBusy);
        Assert.Contains(this.host.Chat.Models, m => m.Id == "fake/coder");
        Assert.Contains(this.host.Chat.Modes, m => m.Id == "agent");
    }

    [Fact]
    public async Task StopCancelsARunningTurnAndModeChanges()
    {
        await this.host.StartAsync();
        Assert.True(this.host.Status == AgentStatus.Ready, this.host.StatusDetail);
        await this.host.SetModeAsync("ask");
        Assert.Equal("ask", this.host.Chat.CurrentModeId);
        this.model.Script = "SLOW";
        var turn = this.host.SendAsync("SLOW: think for a long time");
        await this.model.SlowStarted.Task.WaitAsync(TimeSpan.FromMinutes(1));
        await this.host.StopTurnAsync();
        Assert.Equal(StopReason.Cancelled, await turn.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.False(this.host.Chat.IsBusy);
        Assert.Equal("Stopped.", Assert.IsType<NoticeItem>(this.host.Chat.Items[^1]).Text);

        // Restart: a new process and session; the status goes back to ready.
        string before = this.host.Chat.SessionId!;
        await this.host.RestartAsync();
        Assert.Equal(AgentStatus.Ready, this.host.Status);
        Assert.NotEqual(before, this.host.Chat.SessionId);
    }

    [Fact]
    public async Task SlashCommandsChatManagementAndCodePlans()
    {
        await this.host.StartAsync();
        Assert.True(this.host.Status == AgentStatus.Ready, this.host.StatusDetail);
        Assert.True(this.host.Agent!.SlashCommands);
        Assert.True(this.host.Supports(AcpMethods.SessionList) && this.host.Supports(AcpMethods.SessionRename) && this.host.Supports(AcpMethods.SessionDelete) && this.host.Supports(AcpMethods.CodePlan));

        // available_commands_update arrives after session/new: the CLI's real commands, with input hints.
        for (int i = 0; i < 100 && this.host.Chat.Commands.Count == 0; i++)
        {
            await Task.Delay(50);
        }

        var names = this.host.Chat.Commands.Select(c => c.Name).ToList();
        this.output.WriteLine(string.Join(", ", names));
        Assert.Contains("mode", names);
        Assert.Contains("model", names);
        Assert.Contains("cost", names);
        Assert.Contains("clear", names);
        Assert.NotNull(this.host.Chat.Commands.Single(c => c.Name == "compact").Hint);

        // /cost is answered by the CLI's own report, without a model request.
        int requests = this.model.Requests;
        Assert.Equal(StopReason.EndTurn, await this.host.SendAsync("/cost").WaitAsync(TimeSpan.FromMinutes(1)));
        string reply = this.host.Chat.Items.OfType<AssistantItem>().Last().Text;
        this.output.WriteLine(reply);
        Assert.False(string.IsNullOrWhiteSpace(reply));
        Assert.Equal(requests, this.model.Requests);

        // /mode switches the chat and the picker follows (config_option_update).
        await this.host.SendAsync("/mode plan").WaitAsync(TimeSpan.FromMinutes(1));
        for (int i = 0; i < 50 && this.host.Chat.CurrentModeId != "plan"; i++)
        {
            await Task.Delay(20);
        }

        Assert.Equal("plan", this.host.Chat.CurrentModeId);

        // Chats: a real turn saves this chat; list, rename and delete it in the CLI's store.
        await this.host.SetModeAsync("agent");
        using (this.AnswerApprovals("allow_once"))
        {
            await File.WriteAllTextAsync(Path.Combine(this.Workspace, "hello.txt"), "on disk\n");
            await this.host.SendAsync("Rewrite hello.txt").WaitAsync(TimeSpan.FromMinutes(2));
        }

        string sid = this.host.Chat.SessionId!;
        var chats = await this.host.ListChatsAsync();
        Assert.Contains(chats, c => c.SessionId == sid && c.MessageCount > 0);
        await this.host.RenameChatAsync(sid, "Renamed from Visual Studio");
        Assert.Equal("Renamed from Visual Studio", (await this.host.ListChatsAsync()).Single(c => c.SessionId == sid).Title);
        await this.host.DeleteChatAsync(sid);
        Assert.NotEqual(sid, this.host.Chat.SessionId);
        Assert.DoesNotContain(await this.host.ListChatsAsync(), c => c.SessionId == sid);

        // Apply on a code block: the CLI's planner merges a fragment into the function it replaces.
        string current = "class A {\n  int f() {\n    return 1;\n  }\n  int g() {\n    return 2;\n  }\n  int h() { return 3; }\n  int i() { return 4; }\n}\n";
        var plan = await this.host.PlanCodeAsync(current, "  int f() {\n    return 10;\n  }");
        Assert.Equal("merge", plan.Kind);
        Assert.Contains("return 10;", plan.Text);
        Assert.Contains("return 2;", plan.Text);
        Assert.Equal("create", (await this.host.PlanCodeAsync(null, "x")).Kind);
    }

    [Fact]
    public async Task SettingsAndManagementRoundTrips()
    {
        await this.host.StartAsync();
        Assert.True(this.host.Status == AgentStatus.Ready, this.host.StatusDetail);
        foreach (string m in new[] { ManageMethods.Info, ManageMethods.Dashboard, ManageMethods.ProvidersList, ManageMethods.ProvidersAdd, ManageMethods.ProvidersSetKey, ManageMethods.SettingsSet, ManageMethods.McpAdd, ManageMethods.SecretsSet, ManageMethods.MemoryList, ManageMethods.ModelsPull })
        {
            Assert.True(this.host.Supports(m), m);
        }

        async Task<JsonNode?> Call(string method, JsonObject? p = null) => await this.host.CallExtensionAsync(method, p);

        var env = AgentEnvironment.Parse(await Call(ManageMethods.Info));
        Assert.EndsWith("config.json", env.ConfigFile, StringComparison.Ordinal);
        Assert.StartsWith("v", env.Node, StringComparison.Ordinal);

        // Providers: the configured fake server is listed and reachable with its model.
        var providers = Json(await Call(ManageMethods.ProvidersList, new JsonObject { ["probe"] = true }), "providers").Select(ProviderInfo.Parse).ToList();
        var fake = providers.Single(p => p.Id == "fake");
        Assert.True(fake.Reachable, fake.Error);
        Assert.Equal(1, fake.Models);
        Assert.Contains(Json(await Call(ManageMethods.ProvidersPresets), "presets").Select(ProviderPresetInfo.Parse), p => p.Key == "ollama" && p.Group == "local");

        // Add a second server by URL, store a key for it (write-only), switch it off and on, test, remove.
        var added = ManageResult.Parse(await Call(ManageMethods.ProvidersAdd, new JsonObject { ["target"] = $"{this.model.BaseUrl}/v1", ["id"] = "second" }));
        Assert.True(added.Ok, added.Message);
        var keyed = ManageResult.Parse(await Call(ManageMethods.ProvidersSetKey, new JsonObject { ["id"] = "second", ["key"] = "sk-test-value-123" }));
        Assert.True(keyed.Ok, keyed.Message);
        var listed = await Call(ManageMethods.ProvidersList, new JsonObject { ["probe"] = false });
        Assert.DoesNotContain("sk-test-value-123", listed!.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(("keychain", true), (ProviderInfo.Parse(Json(listed, "providers").Single(p => p?["id"]?.ToString() == "second")).KeySource, ProviderInfo.Parse(Json(listed, "providers").Single(p => p?["id"]?.ToString() == "second")).KeyOk));
        Assert.True(ManageResult.Parse(await Call(ManageMethods.ProvidersSetEnabled, new JsonObject { ["id"] = "second", ["enabled"] = false })).Ok);
        Assert.False(ProviderInfo.Parse(Json(await Call(ManageMethods.ProvidersList, new JsonObject { ["probe"] = false }), "providers").Single(p => p?["id"]?.ToString() == "second")).Enabled);
        Assert.True(ManageResult.Parse(await Call(ManageMethods.ProvidersSetEnabled, new JsonObject { ["id"] = "second", ["enabled"] = true })).Ok);
        Assert.True(ManageResult.Parse(await Call(ManageMethods.ProvidersTest, new JsonObject { ["id"] = "second" })).Ok);
        var secrets = await Call(ManageMethods.SecretsList);
        Assert.Contains(Json(secrets, "secrets").Select(SecretInfo.Parse), x => x.Name == "second" && x.UsedBy.Count > 0);
        Assert.DoesNotContain("sk-test-value-123", secrets!.ToJsonString(), StringComparison.Ordinal);
        Assert.True(ManageResult.Parse(await Call(ManageMethods.ProvidersRemove, new JsonObject { ["id"] = "second" })).Ok);
        Assert.DoesNotContain(Json(await Call(ManageMethods.ProvidersList, new JsonObject { ["probe"] = false }), "providers"), p => p?["id"]?.ToString() == "second");

        // Models and the default model.
        var models = Json(await Call(ManageMethods.ModelsList), "models").Select(ModelEntry.Parse).ToList();
        Assert.Contains(models, m => m.Id == "fake/coder" && m.IsDefault);
        Assert.True(ManageResult.Parse(await Call(ManageMethods.ModelsSetDefault, new JsonObject { ["id"] = "fake/coder" })).Ok);

        // Agent & approvals: saved to config.json; invalid values and other keys are refused.
        var settings = AgentSettings.Parse(await Call(ManageMethods.SettingsSet, new JsonObject { ["key"] = "approvals.terminal", ["value"] = "always" }));
        Assert.Equal("always", settings.Approvals["terminal"]);
        Assert.Contains("\"approvals.terminal\": \"always\"", await File.ReadAllTextAsync(settings.ConfigFile), StringComparison.Ordinal);
        await Assert.ThrowsAsync<JsonRpcException>(() => Call(ManageMethods.SettingsSet, new JsonObject { ["key"] = "approvals.write", ["value"] = "safe" }));
        await Assert.ThrowsAsync<JsonRpcException>(() => Call(ManageMethods.SettingsSet, new JsonObject { ["key"] = "providers", ["value"] = "x" }));
        Assert.Equal(25, AgentSettings.Parse(await Call(ManageMethods.SettingsSet, new JsonObject { ["key"] = "maxIterations", ["value"] = 25 })).MaxIterations);

        // The shared chat appearance (VS Code's localpilot.appearance.*): defaults, then saved to config.json and read back.
        Assert.Equal(SharedAppearance.Default, SharedAppearance.FromSettings(await Call(ManageMethods.SettingsGet)));
        var look = SharedAppearance.FromSettings(await Call(ManageMethods.SettingsSet, AppearanceSync.SetRequest(AppearanceKeys.Density, "compact")));
        Assert.Equal("compact", look?.Density);
        await Call(ManageMethods.SettingsSet, AppearanceSync.SetRequest(AppearanceKeys.TextSize, "large"));
        await Call(ManageMethods.SettingsSet, AppearanceSync.SetRequest(AppearanceKeys.Motion, "reduced"));
        Assert.Equal(new SharedAppearance("compact", "large", "reduced"), SharedAppearance.FromSettings(await Call(ManageMethods.SettingsGet)));
        Assert.Contains("\"appearance.density\": \"compact\"", await File.ReadAllTextAsync(settings.ConfigFile), StringComparison.Ordinal);
        await Assert.ThrowsAsync<JsonRpcException>(() => Call(ManageMethods.SettingsSet, new JsonObject { ["key"] = AppearanceKeys.TextSize, ["value"] = "huge" }));

        // MCP servers in the user file: add, disable, enable, remove.
        var mcpAdd = ManageResult.Parse(await Call(ManageMethods.McpAdd, new JsonObject { ["name"] = "echo", ["target"] = "node -e \"process.stdin.resume()\"" }));
        Assert.True(mcpAdd.Ok, mcpAdd.Message);
        var echo = Json(await Call(ManageMethods.McpList), "servers").Select(McpServerInfo.Parse).Single(m => m.Name == "echo");
        Assert.True(echo.Enabled && echo.Editable);
        Assert.True(ManageResult.Parse(await Call(ManageMethods.McpSetEnabled, new JsonObject { ["name"] = "echo", ["enabled"] = false })).Ok);
        Assert.False(Json(await Call(ManageMethods.McpList), "servers").Select(McpServerInfo.Parse).Single(m => m.Name == "echo").Enabled);
        Assert.True(ManageResult.Parse(await Call(ManageMethods.McpRemove, new JsonObject { ["name"] = "echo" })).Ok);
        Assert.DoesNotContain(Json(await Call(ManageMethods.McpList), "servers"), m => m?["name"]?.ToString() == "echo");

        // Secrets: set (write-only), list without values, delete.
        Assert.True(ManageResult.Parse(await Call(ManageMethods.SecretsSet, new JsonObject { ["name"] = "my.token", ["value"] = "very-secret-42" })).Ok);
        var after = await Call(ManageMethods.SecretsList);
        Assert.Contains(Json(after, "secrets").Select(SecretInfo.Parse), x => x.Name == "my.token");
        Assert.DoesNotContain("very-secret-42", after!.ToJsonString(), StringComparison.Ordinal);
        Assert.True(ManageResult.Parse(await Call(ManageMethods.SecretsDelete, new JsonObject { ["name"] = "my.token" })).Ok);
        await Assert.ThrowsAsync<JsonRpcException>(() => Call(ManageMethods.SecretsDelete, new JsonObject { ["name"] = "my.token" }));

        // Memory and the dashboard answer.
        Assert.NotNull((await Call(ManageMethods.MemoryList))?["notes"]);
        var dash = Dashboard.Parse(await Call(ManageMethods.Dashboard, new JsonObject { ["days"] = 7 }));
        Assert.Equal(7, dash.Days);
        var jobs = await Call(ManageMethods.ModelsJobs);
        Assert.NotNull(jobs?["jobs"]);
    }

    [Fact]
    public async Task SettingsPageGapsSkillsMemoryGalleryAndPolicyRoundTrips()
    {
        // A workspace skill to switch off and on, open and delete.
        string skillDir = Path.Combine(this.Workspace, ".localpilot", "skills", "release-notes");
        Directory.CreateDirectory(skillDir);
        await File.WriteAllTextAsync(Path.Combine(skillDir, "SKILL.md"), "---\nname: release-notes\ndescription: Write release notes from the git log\n---\nRead the log, group by type.\n");
        await this.host.StartAsync();
        Assert.True(this.host.Status == AgentStatus.Ready, this.host.StatusDetail);
        foreach (string m in new[] { ManageMethods.SkillsList, ManageMethods.SkillsSetEnabled, ManageMethods.SkillsRemove, ManageMethods.MemorySave, ManageMethods.ModelsGallery, ManageMethods.ModelsGalleryTags, ManageMethods.McpAuth })
        {
            Assert.True(this.host.Supports(m), m);
        }

        async Task<JsonNode?> Call(string method, JsonObject? p = null) => await this.host.CallExtensionAsync(method, p);

        // Skills & subagents: listed with their file, switched off (skills.disabled in config.json) and on, deleted.
        var overview = SkillsOverview.Parse(await Call(ManageMethods.SkillsList));
        var skill = overview.Skills.Single(x => x.Name == "release-notes");
        Assert.Equal(("workspace", false, true), (skill.Source, skill.Disabled, skill.Removable));
        Assert.True(File.Exists(skill.Path), skill.Path);
        Assert.NotEmpty(overview.Agents);
        Assert.Contains(overview.Skills, x => x.Source == "builtin" && !x.Removable);
        var off = ManageResult.Parse(await Call(ManageMethods.SkillsSetEnabled, new JsonObject { ["name"] = "release-notes", ["enabled"] = false }));
        Assert.True(off.Ok, off.Message);
        Assert.True(SkillsOverview.Parse(await Call(ManageMethods.SkillsList)).Skills.Single(x => x.Name == "release-notes").Disabled);
        string configFile = Path.Combine(this.root, "home", ".localpilot", "config.json");
        Assert.Contains("release-notes", JsonNode.Parse(await File.ReadAllTextAsync(configFile))!["skills.disabled"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.True(ManageResult.Parse(await Call(ManageMethods.SkillsSetEnabled, new JsonObject { ["name"] = "release-notes", ["enabled"] = true })).Ok);
        Assert.False(SkillsOverview.Parse(await Call(ManageMethods.SkillsList)).Skills.Single(x => x.Name == "release-notes").Disabled);
        var builtin = overview.Skills.First(x => x.Source == "builtin");
        Assert.False(ManageResult.Parse(await Call(ManageMethods.SkillsRemove, new JsonObject { ["name"] = builtin.Name })).Ok);
        await Assert.ThrowsAsync<JsonRpcException>(() => Call(ManageMethods.SkillsSetEnabled, new JsonObject { ["name"] = "no-such-skill", ["enabled"] = false }));
        Assert.True(ManageResult.Parse(await Call(ManageMethods.SkillsRemove, new JsonObject { ["name"] = "release-notes" })).Ok);
        Assert.False(Directory.Exists(skillDir));
        Assert.DoesNotContain(SkillsOverview.Parse(await Call(ManageMethods.SkillsList)).Skills, x => x.Name == "release-notes");

        // Memory notes: written from the page, listed with their file, deleted.
        var saved = await Call(ManageMethods.MemorySave, new JsonObject { ["name"] = "build", ["content"] = "Build with `npm run build`.\n", ["scope"] = "global" });
        Assert.True(ManageResult.Parse(saved).Ok);
        var note = Json(await Call(ManageMethods.MemoryList), "notes").Select(MemoryNoteInfo.Parse).Single(n => n.Name == "build");
        Assert.Equal("global", note.Scope);
        Assert.Contains("npm run build", await File.ReadAllTextAsync(note.Path!), StringComparison.Ordinal);
        await Assert.ThrowsAsync<JsonRpcException>(() => Call(ManageMethods.MemorySave, new JsonObject { ["name"] = "empty", ["content"] = "  " }));
        Assert.True(LocalPilot.Acp.Protocol.Json.Bool((await Call(ManageMethods.MemoryDelete, new JsonObject { ["name"] = "build", ["scope"] = "global" }))?["ok"]) == true);

        // Settings: "use memory notes" is memory.enabled (the old name still maps to it); max steps is 5–500.
        Assert.False(AgentSettings.Parse(await Call(ManageMethods.SettingsSet, new JsonObject { ["key"] = ManageMethods.MemoryEnabledKey, ["value"] = false })).MemoryEnabled);
        var cfg = JsonNode.Parse(await File.ReadAllTextAsync(configFile))!;
        Assert.False(LocalPilot.Acp.Protocol.Json.Bool(cfg["memory.enabled"]));
        Assert.Null(cfg["memoryEnabled"]);
        Assert.True(AgentSettings.Parse(await Call(ManageMethods.SettingsSet, new JsonObject { ["key"] = "memoryEnabled", ["value"] = true })).MemoryEnabled);
        await Assert.ThrowsAsync<JsonRpcException>(() => Call(ManageMethods.SettingsSet, new JsonObject { ["key"] = "maxIterations", ["value"] = 1000 }));
        await Assert.ThrowsAsync<JsonRpcException>(() => Call(ManageMethods.SettingsSet, new JsonObject { ["key"] = "maxIterations", ["value"] = 2 }));

        // Another process (a second Visual Studio window, a terminal run) changes config.json: the page shows it, and
        // the next save keeps it.
        cfg = JsonNode.Parse(await File.ReadAllTextAsync(configFile))!;
        cfg["approvals.delete"] = "never";
        await File.WriteAllTextAsync(configFile, cfg.ToJsonString());
        File.SetLastWriteTimeUtc(configFile, DateTime.UtcNow.AddSeconds(5));
        Assert.Equal("never", AgentSettings.Parse(await Call(ManageMethods.SettingsGet)).Approvals["delete"]);
        AgentSettings.Parse(await Call(ManageMethods.SettingsSet, new JsonObject { ["key"] = "approvals.network", ["value"] = "ask" }));
        cfg = JsonNode.Parse(await File.ReadAllTextAsync(configFile))!;
        Assert.Equal(("never", "ask"), (cfg["approvals.delete"]?.ToString(), cfg["approvals.network"]?.ToString()));

        // Downloads: a name the runtime would refuse is refused before anything starts.
        await Assert.ThrowsAsync<JsonRpcException>(() => Call(ManageMethods.ModelsPull, new JsonObject { ["model"] = "../etc/passwd", ["target"] = "ollama" }));
        await Assert.ThrowsAsync<JsonRpcException>(() => Call(ManageMethods.ModelsPull, new JsonObject { ["model"] = "bad name with spaces", ["target"] = "docker" }));

        // The gallery answers with results or with why the registry did not (this machine may be offline).
        var page = GalleryPage.Parse(await Call(ManageMethods.ModelsGallery, new JsonObject { ["source"] = "nope", ["q"] = "qwen" }));
        Assert.True(page.Models.Count > 0 || page.Error is not null);

        // MCP sign-in: a local (stdio) server has nothing to sign in to; the CLI says so.
        Assert.True(ManageResult.Parse(await Call(ManageMethods.McpAdd, new JsonObject { ["name"] = "local", ["target"] = "node -e \"process.stdin.resume()\"" })).Ok);
        var auth = ManageResult.Parse(await Call(ManageMethods.McpAuth, new JsonObject { ["name"] = "local" }));
        Assert.False(auth.Ok);
        Assert.Contains("only remote servers sign in", auth.Message, StringComparison.Ordinal);
    }

    private static IEnumerable<JsonNode?> Json(JsonNode? n, string key) => n?[key] is JsonArray a ? a : Enumerable.Empty<JsonNode?>();

    [Fact]
    public async Task ChatParityModesSteeringQueueUsageCommandsAndCheckpoints()
    {
        await this.host.StartAsync();
        Assert.True(this.host.Status == AgentStatus.Ready, this.host.StatusDetail);
        foreach (string m in new[] { "SessionSteer", "SessionUnsteer", "SessionTurns", "SessionRewind", "SessionPin", "SessionExport", "SessionSearch", "MentionsSearch", "SessionStopWorker" })
        {
            string method = (string)typeof(AcpMethods).GetField(m)!.GetValue(null)!;
            Assert.True(this.host.Supports(method), method);
        }

        // Modes: Auto and the specialists come with the core modes; a specialist is the chat's mode.
        var modes = this.host.Chat.Modes.Select(m => m.Id).ToList();
        Assert.Contains("auto", modes);
        Assert.Contains("review", modes);
        await this.host.SetModeAsync("review");
        Assert.Equal("review", this.host.Chat.CurrentModeId);

        // Auto: the message picks its mode and the chat says which; usage and the context meter follow the turn.
        await this.host.SetModeAsync("auto");
        this.model.Script = "PING";
        Assert.Equal(StopReason.EndTurn, await this.host.SendAsync("PING what does this project do?").WaitAsync(TimeSpan.FromMinutes(2)));
        foreach (var i in this.host.Chat.Items)
        {
            this.output.WriteLine(Describe(i));
        }

        Assert.Contains(this.host.Chat.Items, i => i is NoticeItem n && n.Text.StartsWith("Auto → ", StringComparison.Ordinal));
        Assert.Contains(this.host.Chat.Items, i => i is AssistantItem a && a.Text.Contains("pong", StringComparison.Ordinal));
        var usage = Assert.Single(this.host.Chat.Items.OfType<UsageItem>());
        Assert.Contains(" in · ", usage.Text, StringComparison.Ordinal);
        Assert.Contains("fake/coder", usage.Text, StringComparison.Ordinal);
        Assert.True(this.host.Chat.ContextUsed > 0, $"context {this.host.Chat.ContextUsed}");
        Assert.Equal("auto", this.host.Chat.CurrentModeId);

        // A command's card: its command line for Re-run, exit code in the details, output.
        await this.host.SetModeAsync("agent");
        using (this.AnswerApprovals("allow_once"))
        {
            this.model.Script = "CMD";
            Assert.Equal(StopReason.EndTurn, await this.host.SendAsync("CMD run it").WaitAsync(TimeSpan.FromMinutes(2)));
        }

        var run = this.host.Chat.Items.OfType<ToolCallItem>().Last();
        this.output.WriteLine(Describe(run) + $" [{run.Details?.Badge}]");
        Assert.Equal("execute", run.Kind);
        Assert.Contains("process.exit(3)", run.Command, StringComparison.Ordinal);
        Assert.Equal(3, run.Details?.ExitCode);
        Assert.StartsWith("exit 3", run.Details!.Badge, StringComparison.Ordinal);

        // Steering: a message typed while the agent works is read at its next step and shows in the conversation.
        this.model.Script = "STEER";
        var turn = this.host.SendAndDrainAsync("STEER read the file");
        await this.model.SteerStarted.Task.WaitAsync(TimeSpan.FromMinutes(1));
        Assert.True(await this.host.SteerOrQueueAsync("STEERMSG also say hi", null, "also say hi"));
        Assert.Equal(QueuedKind.Steer, Assert.Single(this.host.Chat.Queue).Kind);
        // And one for after this turn: sent as its own prompt when the turn ends.
        Assert.True(await this.host.SteerOrQueueAsync("PING after", null, "PING after", afterTurn: true));
        Assert.Equal(StopReason.EndTurn, await turn.WaitAsync(TimeSpan.FromMinutes(2)));
        foreach (var i in this.host.Chat.Items)
        {
            this.output.WriteLine(Describe(i));
        }

        Assert.Empty(this.host.Chat.Queue);
        Assert.Contains(this.host.Chat.Items, i => i is UserItem { IsSteer: true } u && u.Text == "also say hi");
        Assert.Contains(this.host.Chat.Items, i => i is AssistantItem a && a.Text.Contains("Steered.", StringComparison.Ordinal));
        Assert.Contains(this.host.Chat.Items, i => i is UserItem u && u.Text == "PING after");
        Assert.True(this.model.SawSteer);

        // @ menu: files of the folder and @codebase.
        await File.WriteAllTextAsync(Path.Combine(this.Workspace, "hello.txt"), "on disk\n");
        var hits = await this.host.MentionsAsync("hel");
        Assert.Contains(hits, h => h.Ref == "hello.txt" && h.Kind == "file");
        Assert.Equal("codebase", (await this.host.MentionsAsync("co"))[0].Ref);

        // Checkpoints: a turn that writes a file can be restored (files and chat), and its prompt comes back.
        using (this.AnswerApprovals("allow_once"))
        {
            this.model.Script = "DEFAULT";
            Assert.Equal(StopReason.EndTurn, await this.host.SendAsync("Rewrite hello.txt").WaitAsync(TimeSpan.FromMinutes(2)));
        }

        string file = Path.GetFullPath(Path.Combine(this.Workspace, "hello.txt"));
        Assert.Equal("written by the agent\n", await File.ReadAllTextAsync(file));
        var turns = await this.host.TurnsAsync();
        var last = turns[^1];
        this.output.WriteLine(string.Join("; ", turns.Select(t => $"{t.N} {t.Index} {t.Prompt} cp={t.HasCheckpoint} files={t.Files}")));
        Assert.Equal("Rewrite hello.txt", last.Prompt);
        Assert.True(last.HasCheckpoint);
        int rowsBefore = this.host.Chat.Items.Count;
        var restored = await this.host.RewindAsync(last.Index, "both");
        this.output.WriteLine($"rewind: {restored.Message}");
        Assert.True(restored.Ok, restored.Message);
        Assert.Equal("Rewrite hello.txt", restored.Prompt);
        Assert.Equal("on disk\n", await File.ReadAllTextAsync(file));
        Assert.DoesNotContain(this.host.Chat.Items, i => i is UserItem u && u.Text == "Rewrite hello.txt");
        Assert.True(this.host.Chat.Items.Count < rowsBefore);

        // Chats: search finds this chat by its messages; favourite it; export it as Markdown.
        string sid = this.host.Chat.SessionId!;
        var found = await this.host.SearchChatsAsync("STEER read");
        Assert.Contains(found, h => h.SessionId == sid);
        await this.host.PinChatAsync(sid, true);
        Assert.True((await this.host.ListChatsAsync()).Single(c => c.SessionId == sid).Pinned);
        var (title, markdown) = await this.host.ExportChatAsync(sid);
        Assert.False(string.IsNullOrWhiteSpace(title));
        Assert.Contains("PING after", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StopHandsQueuedMessagesBack()
    {
        await this.host.StartAsync();
        Assert.True(this.host.Status == AgentStatus.Ready, this.host.StatusDetail);
        IReadOnlyList<QueuedMessage>? back = null;
        this.host.QueueReturned += q => back = q;
        this.model.Script = "SLOW";
        var turn = this.host.SendAndDrainAsync("SLOW: think for a long time");
        await this.model.SlowStarted.Task.WaitAsync(TimeSpan.FromMinutes(1));
        Assert.True(await this.host.SteerOrQueueAsync("PING later", null, "PING later", afterTurn: true));
        await this.host.StopTurnAsync();
        Assert.Equal(StopReason.Cancelled, await turn.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal("PING later", Assert.Single(back!).Text);
        Assert.Empty(this.host.Chat.Queue);
        Assert.False(await this.host.SteerOrQueueAsync("idle", null, null));
    }

    [Fact]
    public async Task MissingCliReportsAnError()
    {
        await using var broken = new AgentHost(() => AgentLaunch.ForCli(NodeLocator.Find(null).Node!.Path, Path.Combine(this.root, "missing.js"), this.Workspace), new DiskFileSystem(), "0");
        await broken.StartAsync();
        Assert.Equal(AgentStatus.Error, broken.Status);
        Assert.Contains("missing.js", broken.StatusDetail, StringComparison.Ordinal);
        await using var noNode = new AgentHost(() => throw new InvalidOperationException("LocalPilot needs Node.js"), new DiskFileSystem(), "0");
        await noNode.StartAsync();
        Assert.Equal((AgentStatus.Error, "LocalPilot needs Node.js"), (noNode.Status, noNode.StatusDetail));
    }

    /// <summary>Answers every approval card with the given option, the way a user clicks it.</summary>
    private IDisposable AnswerApprovals(string optionId)
    {
        void OnAdded(ChatItem item)
        {
            if (item is PermissionItem p)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(50);
                    this.host.Chat.Respond(p.Id, optionId);
                });
            }
        }

        this.host.Chat.ItemAdded += OnAdded;
        return new Unsubscribe(() => this.host.Chat.ItemAdded -= OnAdded);
    }

    private static string Describe(ChatItem i) => i switch
    {
        UserItem u => $"user: {u.Text}",
        AssistantItem a => $"assistant: {a.Text}",
        ThoughtItem t => $"thought: {t.Text}",
        ToolCallItem c => $"tool {c.Kind} {c.Status}: {c.Title} → {c.Output?.Split('\n')[0]}",
        PermissionItem p => $"approval {p.State} {p.Choice}: {p.Request.Title}",
        NoticeItem n => $"notice: {n.Text}",
        UsageItem u => $"usage: {u.Text}",
        _ => i.ToString() ?? string.Empty,
    };

    internal static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            if (File.Exists(Path.Combine(d.FullName, "package.json")) && Directory.Exists(Path.Combine(d.FullName, "visualstudio")))
            {
                return d.FullName;
            }
        }

        throw new InvalidOperationException("The repo root (package.json next to visualstudio/) was not found above the test binaries.");
    }

    private static string FindCli()
    {
        string? overridden = Environment.GetEnvironmentVariable("LOCALPILOT_CLI_JS");
        string cli = string.IsNullOrEmpty(overridden) ? Path.Combine(RepoRoot(), "dist", "cli.js") : overridden;
        Assert.True(File.Exists(cli), $"{cli} is missing: run `node esbuild.js` in the repo first.");
        return cli;
    }

    private sealed class Unsubscribe(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    /// <summary>The editor's documents: unsaved buffers win over the disk; writes land in the buffer and are saved.</summary>
    private sealed class EditorFs : IAcpFileSystem
    {
        public ConcurrentDictionary<string, string> Buffers { get; } = new();

        public ConcurrentQueue<(string Method, string Path)> Requests { get; } = new();

        public async Task<string> ReadTextFileAsync(string path, CancellationToken cancellationToken)
        {
            this.Requests.Enqueue(("fs/read_text_file", path));
            return this.Buffers.TryGetValue(path, out var text) ? text : await File.ReadAllTextAsync(path, cancellationToken);
        }

        public async Task WriteTextFileAsync(string path, string content, CancellationToken cancellationToken)
        {
            this.Requests.Enqueue(("fs/write_text_file", path));
            this.Buffers[path] = content;
            await File.WriteAllTextAsync(path, content, cancellationToken);
        }
    }

    /// <summary>
    /// A scripted OpenAI-compatible server. Default script: read hello.txt → write it → answer "All done." in two
    /// chunks. DENY: write hello.txt (the user rejects) → answer. SLOW: hold the response until the client goes away.
    /// Requests without tools (titles, summaries) get a short plain answer.
    /// </summary>
    private sealed class FakeModel : IDisposable
    {
        private readonly HttpListener listener = new();
        private readonly ConcurrentDictionary<string, int> toolResults = new();
        private readonly CancellationTokenSource stop = new();
        private int requests;

        public string BaseUrl { get; private set; } = string.Empty;

        public string Script { get; set; } = "DEFAULT";

        public string FirstUserMessage { get; private set; } = string.Empty;

        public TaskCompletionSource SlowStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource SteerStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>A request carried the steering message as a user message after a tool result.</summary>
        public bool SawSteer { get; private set; }

        public int ToolRequests(string callId) => this.toolResults.GetValueOrDefault(callId);

        /// <summary>Chat completion requests so far (a slash command the CLI answers itself makes none).</summary>
        public int Requests => this.requests;

        public void Start()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            this.BaseUrl = $"http://127.0.0.1:{port}";
            this.listener.Prefixes.Add($"{this.BaseUrl}/");
            this.listener.Start();
            _ = Task.Run(this.LoopAsync);
        }

        private async Task LoopAsync()
        {
            while (!this.stop.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await this.listener.GetContextAsync();
                }
                catch (Exception) when (this.stop.IsCancellationRequested || !this.listener.IsListening)
                {
                    return;
                }

                _ = Task.Run(() => this.HandleAsync(ctx));
            }
        }

        private async Task HandleAsync(HttpListenerContext ctx)
        {
            try
            {
                string path = ctx.Request.Url!.AbsolutePath;
                if (path.EndsWith("/models", StringComparison.Ordinal))
                {
                    await WriteAsync(ctx, "application/json", """{"data":[{"id":"coder","capabilities":["tool_use"]}]}""");
                    return;
                }

                if (!path.EndsWith("/chat/completions", StringComparison.Ordinal))
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    return;
                }

                Interlocked.Increment(ref this.requests);
                string body;
                using (var r = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                {
                    body = await r.ReadToEndAsync();
                }

                var req = JsonNode.Parse(body)!;
                bool tools = req["tools"] is JsonArray { Count: > 0 };
                var messages = (JsonArray)req["messages"]!;
                var last = messages[^1]!;
                var chunks = new List<string>();
                if (!tools)
                {
                    chunks.Add(Text("A title", finish: true));
                }
                else if (last["role"]!.ToString() == "user")
                {
                    // The trailing user messages: the prompt, and any note the agent adds after it (a mode note).
                    string user = string.Join("\n", messages.Reverse().TakeWhile(m => m?["role"]?.ToString() == "user").Select(m => m?["content"]?.ToJsonString() ?? string.Empty));
                    if (this.FirstUserMessage.Length == 0)
                    {
                        this.FirstUserMessage = user;
                    }

                    if (user.Contains("STEERMSG", StringComparison.Ordinal))
                    {
                        this.SawSteer = messages.Count >= 2 && messages[^2]?["role"]?.ToString() == "tool";
                        chunks.Add(Text("Steered.", finish: true));
                        await WriteAsync(ctx, "text/event-stream", string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n");
                        return;
                    }

                    if (user.Contains("PING", StringComparison.Ordinal))
                    {
                        chunks.Add(Text("pong", finish: true));
                        await WriteAsync(ctx, "text/event-stream", string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n");
                        return;
                    }

                    if (user.Contains("STEER", StringComparison.Ordinal))
                    {
                        // Hold the first answer a moment so a steering message arrives while the turn runs.
                        this.SteerStarted.TrySetResult();
                        await Task.Delay(1500);
                        chunks.Add(Call("s1", "read_file", new JsonObject { ["path"] = "hello.txt" }));
                        await WriteAsync(ctx, "text/event-stream", string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n");
                        return;
                    }

                    if (user.Contains("CMD", StringComparison.Ordinal))
                    {
                        chunks.Add(Call("r1", "run_command", new JsonObject { ["command"] = "node -e \"process.stdout.write('hi');process.exit(3)\"" }));
                        await WriteAsync(ctx, "text/event-stream", string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n");
                        return;
                    }

                    if (user.Contains("SLOW", StringComparison.Ordinal))
                    {
                        ctx.Response.ContentType = "text/event-stream";
                        await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes($"data: {Text("Thinking", finish: false)}\n\n"));
                        await ctx.Response.OutputStream.FlushAsync();
                        this.SlowStarted.TrySetResult();
                        await Task.Delay(TimeSpan.FromSeconds(60), this.stop.Token).ContinueWith(_ => { });
                        ctx.Response.Abort();
                        return;
                    }

                    chunks.Add(user.Contains("DENY", StringComparison.Ordinal)
                        ? Call("d1", "write_file", new JsonObject { ["path"] = "hello.txt", ["content"] = "should not be written\n" })
                        : Call("c1", "read_file", new JsonObject { ["path"] = "hello.txt" }));
                }
                else
                {
                    string callId = last["tool_call_id"]?.ToString() ?? string.Empty;
                    this.toolResults.AddOrUpdate(callId, 1, (_, n) => n + 1);
                    if (callId is "s1" or "r1")
                    {
                        chunks.Add(Text(callId == "s1" ? "Read it." : "Ran it.", finish: true));
                    }
                    else if (callId == "c1")
                    {
                        chunks.Add(Call("c2", "write_file", new JsonObject { ["path"] = "hello.txt", ["content"] = "written by the agent\n" }));
                    }
                    else
                    {
                        chunks.Add(Text(callId == "d1" ? "Understood, " : "All ", finish: false));
                        chunks.Add(Text(callId == "d1" ? "left it." : "done.", finish: true));
                    }
                }

                await WriteAsync(ctx, "text/event-stream", string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n");
            }
            catch (Exception) when (this.stop.IsCancellationRequested)
            {
            }
            catch (HttpListenerException)
            {
                // The client went away (Stop).
            }
        }

        private static string Text(string text, bool finish) =>
            new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["delta"] = new JsonObject { ["content"] = text }, ["finish_reason"] = finish ? "stop" : null }) }.ToJsonString();

        private static string Call(string id, string name, JsonObject args) =>
            new JsonObject
            {
                ["choices"] = new JsonArray(new JsonObject
                {
                    ["delta"] = new JsonObject { ["tool_calls"] = new JsonArray(new JsonObject { ["index"] = 0, ["id"] = id, ["type"] = "function", ["function"] = new JsonObject { ["name"] = name, ["arguments"] = args.ToJsonString() } }) },
                    ["finish_reason"] = "tool_calls",
                }),
            }.ToJsonString();

        private static async Task WriteAsync(HttpListenerContext ctx, string type, string text)
        {
            ctx.Response.ContentType = type;
            var bytes = Encoding.UTF8.GetBytes(text);
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        }

        public void Dispose()
        {
            this.stop.Cancel();
            try
            {
                this.listener.Stop();
                this.listener.Close();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
