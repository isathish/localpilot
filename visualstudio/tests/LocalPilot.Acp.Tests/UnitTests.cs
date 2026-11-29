using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using LocalPilot.Acp;
using LocalPilot.Acp.Chat;
using LocalPilot.Acp.FileSystem;
using LocalPilot.Acp.Hosting;
using LocalPilot.Acp.JsonRpc;
using LocalPilot.Acp.Protocol;
using LocalPilot.Acp.Text;
using Xunit;

namespace LocalPilot.Acp.Tests;

public class ContentBlockTests
{
    [Theory]
    [InlineData(@"C:\src\My App\Program.cs", "file:///C:/src/My%20App/Program.cs")]
    [InlineData("/home/me/a#b.ts", "file:///home/me/a%23b.ts")]
    [InlineData("D:/x/y.cs", "file:///D:/x/y.cs")]
    public void FileUris(string path, string uri) => Assert.Equal(uri, ContentBlocks.FileUri(path));

    [Fact]
    public void ResourceAndLinkBlocks()
    {
        var r = ContentBlocks.Resource(@"C:\a\b.cs", "int x;", "text/x-csharp");
        Assert.Equal("resource", r["type"]!.ToString());
        Assert.Equal("file:///C:/a/b.cs", r["resource"]!["uri"]!.ToString());
        Assert.Equal("int x;", r["resource"]!["text"]!.ToString());
        var l = ContentBlocks.Link("/w/src/main.ts");
        Assert.Equal("resource_link", l["type"]!.ToString());
        Assert.Equal("main.ts", l["name"]!.ToString());
    }
}

public class CommandLineTests
{
    [Fact]
    public void SplitsQuotedArguments()
    {
        Assert.Equal(new[] { "-m", "ollama/qwen3:8b", "--data-dir", @"C:\My Data", "it's" }, CommandLine.Split("-m ollama/qwen3:8b  --data-dir \"C:\\My Data\" it\\'s"));
        Assert.Empty(CommandLine.Split("   "));
        Assert.Equal(new[] { string.Empty }, CommandLine.Split("\"\""));
    }

    [Fact]
    public void LaunchForCli()
    {
        var l = AgentLaunch.ForCli("node", "/ext/cli/dist/cli.js", "/ws", "--no-mcp -m 'a b'");
        Assert.Equal(new[] { "/ext/cli/dist/cli.js", "--acp", "--no-mcp", "-m", "a b" }, l.Arguments);
        Assert.Equal("/ws", l.WorkingDirectory);
    }
}

public class NodeLocatorTests
{
    [Theory]
    [InlineData("v20.11.1\n", 20, 11, 1)]
    [InlineData("18.17.0", 18, 17, 0)]
    public void ParsesVersions(string text, int major, int minor, int patch) => Assert.Equal(new Version(major, minor, patch), NodeLocator.ParseVersion(text));

    [Fact]
    public void RejectsGarbage() => Assert.Null(NodeLocator.ParseVersion("not node"));

    [Fact]
    public void CandidatesOnWindowsSkipVsCodeAndAddInstallFolders()
    {
        var env = new Dictionary<string, string?> { ["ProgramFiles"] = @"C:\Program Files", ["LOCALAPPDATA"] = @"C:\Users\me\AppData\Local", ["NVM_SYMLINK"] = @"C:\nvm4w\nodejs" };
        var list = NodeLocator.Candidates(null, @"C:\Windows;C:\Users\me\AppData\Local\Programs\Microsoft VS Code\bin;C:\Program Files\nodejs", windows: true, k => env.GetValueOrDefault(k));
        Assert.DoesNotContain(list, c => c.Contains("VS Code", StringComparison.Ordinal));
        Assert.Contains(Path.Combine(@"C:\nvm4w\nodejs", "node.exe"), list);
        Assert.Equal(list.Count, list.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void ConfiguredPathComesFirst()
    {
        var list = NodeLocator.Candidates("/opt/node/bin/node", "/usr/bin", windows: false, _ => null);
        Assert.Equal("/opt/node/bin/node", list[0]);
    }

    [Fact]
    public void TooOldNodeIsReported()
    {
        string fake = Path.Combine(Path.GetTempPath(), $"lp-node-{Guid.NewGuid():N}");
        File.WriteAllText(fake, string.Empty);
        try
        {
            var (node, problem) = NodeLocator.Find(fake, p => p == fake ? new Version(16, 20, 0) : null);
            Assert.Null(node);
            Assert.Contains("v16.20.0", problem!.Message, StringComparison.Ordinal);
            Assert.Contains(NodeLocator.DownloadUrl, problem.Message, StringComparison.Ordinal);
            var (ok, _) = NodeLocator.Find(fake, p => p == fake ? new Version(22, 1, 0) : null);
            Assert.Equal(fake, ok!.Path);
        }
        finally
        {
            File.Delete(fake);
        }
    }
}

public class MarkdownTests
{
    [Fact]
    public void SplitsBlocks()
    {
        var b = MarkdownBlocks.Parse("# Title\n\nSome **bold** and `code` with [docs](https://x.y).\nsame para\n\n- one\n  - two\n1. first\n- [x] done\n\n```csharp\nvar x = 1;\n\nreturn x;\n```\n> quote\n---\n| a | b |\n|---|---|\n| 1 | 2 |\n\n```js\nstill streaming");
        Assert.Equal(MarkdownBlockKind.Heading, b[0].Kind);
        Assert.Equal(1, b[0].Level);
        Assert.Equal("Some bold and code with docs (https://x.y). same para", b[1].Text);
        Assert.Equal(("one", "•", 0), (b[2].Text, b[2].Marker, b[2].Level));
        Assert.Equal(("two", 1), (b[3].Text, b[3].Level));
        Assert.Equal("1.", b[4].Marker);
        Assert.Equal(("done", "☑"), (b[5].Text, b[5].Marker));
        Assert.Equal((MarkdownBlockKind.Code, "csharp", "var x = 1;\n\nreturn x;"), (b[6].Kind, b[6].Language, b[6].Text));
        Assert.Equal(MarkdownBlockKind.Quote, b[7].Kind);
        Assert.Equal(MarkdownBlockKind.Rule, b[8].Kind);
        Assert.Equal((MarkdownBlockKind.Table, "| a | b |\n| 1 | 2 |"), (b[9].Kind, b[9].Text));
        Assert.Equal((MarkdownBlockKind.Code, "still streaming"), (b[10].Kind, b[10].Text));
    }
}

public class SessionUpdateTests
{
    private static SessionUpdate Parse(string json) => SessionUpdate.Parse(JsonNode.Parse(json));

    [Fact]
    public void ParsesEveryKind()
    {
        Assert.Equal("hi", Assert.IsType<AgentMessageChunk>(Parse("""{"sessionId":"s","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"hi"}}}""")).Text);
        Assert.Equal("hmm", Assert.IsType<AgentThoughtChunk>(Parse("""{"sessionId":"s","update":{"sessionUpdate":"agent_thought_chunk","content":{"type":"text","text":"hmm"}}}""")).Text);
        var call = Assert.IsType<ToolCallStarted>(Parse("""{"sessionId":"s","update":{"sessionUpdate":"tool_call","toolCallId":"c1","title":"Read a.cs","kind":"read","status":"pending","rawInput":{"path":"a.cs"},"locations":[{"path":"a.cs"}]}}""")).Call;
        Assert.Equal(("c1", "Read a.cs", "read", "pending"), (call.ToolCallId, call.Title, call.Kind, call.Status));
        Assert.Equal(new[] { "a.cs" }, call.Locations);
        var upd = Assert.IsType<ToolCallUpdated>(Parse("""{"sessionId":"s","update":{"sessionUpdate":"tool_call_update","toolCallId":"c1","status":"completed","content":[{"type":"content","content":{"type":"text","text":"ok"}}]}}""")).Call;
        Assert.Equal(("completed", "ok"), (upd.Status, upd.Content));
        Assert.Null(upd.Title);
        var plan = Assert.IsType<PlanUpdated>(Parse("""{"sessionId":"s","update":{"sessionUpdate":"plan","entries":[{"content":"Step","priority":"medium","status":"in_progress"}]}}"""));
        Assert.Equal("in_progress", plan.Entries[0].Status);
        Assert.Equal("ask", Assert.IsType<CurrentModeChanged>(Parse("""{"sessionId":"s","update":{"sessionUpdate":"current_mode_update","currentModeId":"ask"}}""")).ModeId);
        Assert.IsType<UnknownUpdate>(Parse("""{"sessionId":"s","update":{"sessionUpdate":"available_commands_update"}}"""));
    }

    [Fact]
    public void ParsesSessionStateAndPermission()
    {
        var st = SessionState.Parse(JsonNode.Parse("""{"sessionId":"x","modes":{"currentModeId":"agent","availableModes":[{"id":"agent","name":"Agent"},{"id":"ask","name":"Ask","description":"Read-only"}]},"models":{"currentModelId":"o/q","availableModels":[{"modelId":"o/q","name":"Q"}]}}"""));
        Assert.Equal(("x", "agent", "o/q"), (st.SessionId, st.CurrentModeId, st.CurrentModelId));
        Assert.Equal(2, st.Modes.Count);
        Assert.Equal("Q", st.Models[0].Name);
        var pr = PermissionRequest.Parse(JsonNode.Parse("""{"sessionId":"x","toolCall":{"toolCallId":"c2","title":"Overwrite a.cs","kind":"edit","content":[{"type":"content","content":{"type":"text","text":"@@ diff"}}]},"options":[{"optionId":"allow_once","name":"Allow","kind":"allow_once"},{"optionId":"allow_always","name":"Always allow edits in this session","kind":"allow_always"},{"optionId":"reject_once","name":"Reject","kind":"reject_once"}]}"""));
        Assert.Equal(("c2", "Overwrite a.cs", "@@ diff"), (pr.ToolCallId, pr.Title, pr.Detail));
        Assert.True(pr.Option("allow_always")!.IsAlways);
        Assert.False(pr.Option("reject_once")!.IsAllow);
        Assert.Equal("""{"outcome":{"outcome":"selected","optionId":"allow_once"}}""", PermissionOutcome.Selected("allow_once").ToJson().ToJsonString());
        Assert.Equal("""{"outcome":{"outcome":"cancelled"}}""", PermissionOutcome.Cancelled.ToJson().ToJsonString());
    }
}

public class ChatSessionTests
{
    private static ChatSession Started()
    {
        var chat = new ChatSession();
        chat.Reset(new SessionState("s1", new[] { new SessionMode("agent", "Agent", null) }, "agent", Array.Empty<ModelChoice>(), null));
        return chat;
    }

    [Fact]
    public void StreamsAnswerToolCallsAndPlan()
    {
        var chat = Started();
        var added = new List<ChatItem>();
        chat.ItemAdded += added.Add;
        chat.BeginTurn("fix it");
        chat.Apply(new AgentThoughtChunk("s1", "Let me "));
        chat.Apply(new AgentThoughtChunk("s1", "look."));
        chat.Apply(new AgentMessageChunk("s1", "Reading "));
        chat.Apply(new AgentMessageChunk("s1", "the file."));
        chat.Apply(new ToolCallStarted("s1", new ToolCallInfo("c1", "Read a.cs", "read", "pending", null, new[] { "a.cs" }, null)));
        chat.Apply(new ToolCallUpdated("s1", new ToolCallInfo("c1", null, null, "completed", "text", Array.Empty<string>(), null)));
        chat.Apply(new AgentMessageChunk("s1", "Done."));
        chat.Apply(new AgentMessageChunk("other", "ignored"));
        chat.Apply(new PlanUpdated("s1", new[] { new PlanEntry("Read", "completed", "medium") }));
        chat.EndTurn(StopReason.EndTurn);
        var items = chat.Items;
        Assert.Equal(new[] { typeof(UserItem), typeof(ThoughtItem), typeof(AssistantItem), typeof(ToolCallItem), typeof(AssistantItem) }, items.Select(i => i.GetType()));
        Assert.Equal("Let me look.", ((ThoughtItem)items[1]).Text);
        Assert.Equal("Reading the file.", ((AssistantItem)items[2]).Text);
        Assert.False(((AssistantItem)items[2]).IsStreaming);
        var call = (ToolCallItem)items[3];
        Assert.Equal(("Read a.cs", "completed", "text"), (call.Title, call.Status, call.Output));
        Assert.Equal("Done.", ((AssistantItem)items[4]).Text);
        Assert.Single(chat.Plan);
        Assert.False(chat.IsBusy);
        Assert.Equal(5, added.Count);
    }

    [Fact]
    public async Task PermissionCardsAreAnsweredOrCancelled()
    {
        var chat = Started();
        chat.BeginTurn("write");
        var req = new PermissionRequest("s1", "c2", "Overwrite a.cs", "edit", null, new[] { new PermissionOption("allow_once", "Allow", "allow_once"), new PermissionOption("reject_once", "Reject", "reject_once") });
        var pending = chat.RequestPermissionAsync(req, CancellationToken.None);
        var card = Assert.Single(chat.PendingPermissions);
        Assert.False(chat.Respond(card.Id, "nope"));
        Assert.True(chat.Respond(card.Id, "allow_once"));
        Assert.Equal("allow_once", (await pending).OptionId);
        Assert.Equal((PermissionState.Answered, "Allow"), (card.State, card.Choice));
        Assert.False(chat.Respond(card.Id, "reject_once"));

        var second = chat.RequestPermissionAsync(req, CancellationToken.None);
        chat.EndTurn(StopReason.Cancelled);
        Assert.Null((await second).OptionId);
        Assert.Empty(chat.PendingPermissions);
        Assert.Equal("Stopped.", Assert.IsType<NoticeItem>(chat.Items[^1]).Text);
    }

    [Fact]
    public void ReplayedConversationBuildsRows()
    {
        var chat = Started();
        chat.Apply(new UserMessageChunk("s1", "hello"));
        chat.Apply(new AgentMessageChunk("s1", "hi there"));
        chat.Apply(new UserMessageChunk("s1", "again"));
        Assert.Equal(new[] { typeof(UserItem), typeof(AssistantItem), typeof(UserItem) }, chat.Items.Select(i => i.GetType()));
        Assert.Throws<InvalidOperationException>(() =>
        {
            chat.BeginTurn("a");
            chat.BeginTurn("b");
        });
    }
}

public class FileSystemTests
{
    [Fact]
    public async Task TrackingRemembersFirstBeforeAndLastAfter()
    {
        string dir = Directory.CreateTempSubdirectory("lp-fs-").FullName;
        try
        {
            var fs = new TrackingFileSystem(new DiskFileSystem());
            string a = Path.Combine(dir, "a.txt");
            string b = Path.Combine(dir, "sub", "b.txt");
            await File.WriteAllTextAsync(a, "one");
            var seen = new List<ChangedFile>();
            fs.FileChanged += seen.Add;
            await fs.WriteTextFileAsync(a, "two", default);
            await fs.WriteTextFileAsync(a, "three", default);
            await fs.WriteTextFileAsync(b, "new", default);
            var changes = fs.Changes;
            Assert.Equal(2, changes.Count);
            Assert.Equal(("one", "three", 2, false), (changes[0].Before, changes[0].After, changes[0].Writes, changes[0].IsNew));
            Assert.True(changes[1].IsNew);
            Assert.Equal("new", await File.ReadAllTextAsync(b));
            Assert.Equal(3, seen.Count);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task DiskWritesKeepAnExistingBom()
    {
        string f = Path.Combine(Path.GetTempPath(), $"lp-bom-{Guid.NewGuid():N}.cs");
        await File.WriteAllTextAsync(f, "old", new UTF8Encoding(true));
        try
        {
            await new DiskFileSystem().WriteTextFileAsync(f, "new", default);
            var bytes = await File.ReadAllBytesAsync(f);
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF, (byte)'n', (byte)'e', (byte)'w' }, bytes);
        }
        finally
        {
            File.Delete(f);
        }
    }

    [Fact]
    public void SlicesLines()
    {
        Assert.Equal("b\nc", AcpClient.Slice("a\nb\nc\nd", 2, 2));
        Assert.Equal("d", AcpClient.Slice("a\nb\nc\nd", 4, 10));
        Assert.Equal("a\nb", AcpClient.Slice("a\nb", null, null));
    }
}

/// <summary>The client against an in-process scripted agent over pipes: requests both ways, ordering, errors.</summary>
public sealed class AcpClientProtocolTests : IAsyncLifetime
{
    private readonly AnonymousPipeServerStream toClient = new(PipeDirection.Out);
    private readonly AnonymousPipeServerStream fromClient = new(PipeDirection.In);
    private AnonymousPipeClientStream clientIn = null!;
    private AnonymousPipeClientStream clientOut = null!;
    private StreamReader agentReader = null!;
    private StreamWriter agentWriter = null!;
    private AcpClient client = null!;
    private readonly MemoryFs files = new();
    private readonly List<PermissionRequest> asked = new();

    public Task InitializeAsync()
    {
        this.clientIn = new AnonymousPipeClientStream(PipeDirection.In, this.toClient.ClientSafePipeHandle);
        this.clientOut = new AnonymousPipeClientStream(PipeDirection.Out, this.fromClient.ClientSafePipeHandle);
        this.agentReader = new StreamReader(this.fromClient);
        this.agentWriter = new StreamWriter(this.toClient, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        this.client = new AcpClient(this.clientIn, this.clientOut, this.files, (r, _) =>
        {
            this.asked.Add(r);
            return Task.FromResult(PermissionOutcome.Selected(r.Options[0].OptionId));
        });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await this.client.DisposeAsync();
        this.toClient.Dispose();
        this.fromClient.Dispose();
    }

    private async Task<JsonObject> ReadAsync() => (JsonObject)JsonNode.Parse((await this.agentReader.ReadLineAsync())!)!;

    private Task SendAsync(string json) => this.agentWriter.WriteLineAsync(json);

    [Fact]
    public async Task InitializeAdvertisesFileSystem()
    {
        var init = this.client.InitializeAsync("1.2.3");
        var req = await this.ReadAsync();
        Assert.Equal("initialize", req["method"]!.ToString());
        Assert.True(req["params"]!["clientCapabilities"]!["fs"]!["writeTextFile"]!.GetValue<bool>());
        await this.SendAsync($$$$"""{"jsonrpc":"2.0","id":{{{{req["id"]}}}},"result":{"protocolVersion":1,"agentCapabilities":{"loadSession":true,"promptCapabilities":{"embeddedContext":true}},"agentInfo":{"name":"localpilot","title":"LocalPilot","version":"9.9.9"}}}""");
        var info = await init;
        Assert.Equal(("LocalPilot", "9.9.9", true), (info.Title, info.Version, info.LoadSession));
    }

    [Fact]
    public async Task PromptStreamsUpdatesThenServesFileAndPermissionRequests()
    {
        var updates = new List<SessionUpdate>();
        this.client.Update += updates.Add;
        string path = Path.Combine(Path.GetTempPath(), "x", "a.cs");
        this.files.Text[Path.GetFullPath(path)] = "buffer";
        var prompt = this.client.PromptAsync("s", new[] { ContentBlocks.Text("go") });
        var req = await this.ReadAsync();
        Assert.Equal("session/prompt", req["method"]!.ToString());
        await this.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"a"}}}}""");
        await this.SendAsync($$$"""{"jsonrpc":"2.0","id":100,"method":"fs/read_text_file","params":{"sessionId":"s","path":{{{JsonValue.Create(path).ToJsonString()}}}}}""");
        var read = await this.ReadAsync();
        Assert.Equal(("100", "buffer"), (read["id"]!.ToString(), read["result"]!["content"]!.ToString()));
        await this.SendAsync("""{"jsonrpc":"2.0","id":101,"method":"session/request_permission","params":{"sessionId":"s","toolCall":{"toolCallId":"c","title":"Write"},"options":[{"optionId":"allow_once","name":"Allow","kind":"allow_once"}]}}""");
        var perm = await this.ReadAsync();
        Assert.Equal("allow_once", perm["result"]!["outcome"]!["optionId"]!.ToString());
        await this.SendAsync($$$"""{"jsonrpc":"2.0","id":"w1","method":"fs/write_text_file","params":{"sessionId":"s","path":{{{JsonValue.Create(path).ToJsonString()}}},"content":"new"}}""");
        var write = await this.ReadAsync();
        Assert.Equal("w1", write["id"]!.ToString());
        Assert.NotNull(write["result"]);
        Assert.Equal("new", this.files.Text[Path.GetFullPath(path)]);
        await this.SendAsync("""{"jsonrpc":"2.0","id":7,"method":"fs/read_text_file","params":{"sessionId":"s","path":"relative.txt"}}""");
        Assert.Equal(-32602, (await this.ReadAsync())["error"]!["code"]!.GetValue<int>());
        await this.SendAsync("""{"jsonrpc":"2.0","id":8,"method":"terminal/create","params":{}}""");
        Assert.Equal(-32601, (await this.ReadAsync())["error"]!["code"]!.GetValue<int>());
        await this.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"b"}}}}""");
        await this.SendAsync($$$"""{"jsonrpc":"2.0","id":{{{req["id"]}}},"result":{"stopReason":"end_turn"}}""");
        Assert.Equal(StopReason.EndTurn, await prompt);
        // Every notification sent before the response was delivered before the prompt completed, in order.
        Assert.Equal("ab", string.Concat(updates.OfType<AgentMessageChunk>().Select(u => u.Text)));
        Assert.Single(this.asked);
    }

    [Fact]
    public async Task ErrorsAndDisconnects()
    {
        var newSession = this.client.NewSessionAsync("/w");
        var req = await this.ReadAsync();
        await this.SendAsync($$$"""{"jsonrpc":"2.0","id":{{{req["id"]}}},"error":{"code":-32602,"message":"bad cwd"}}""");
        var e = await Assert.ThrowsAsync<JsonRpcException>(() => newSession);
        Assert.Equal((-32602, "bad cwd"), (e.Code, e.Message));
        var cancel = this.client.CancelAsync("s");
        await cancel;
        var note = await this.ReadAsync();
        Assert.Equal("session/cancel", note["method"]!.ToString());
        Assert.Null(note["id"]);
        var hanging = this.client.PromptAsync("s", new[] { ContentBlocks.Text("x") });
        await this.ReadAsync();
        var gone = new TaskCompletionSource();
        this.client.Disconnected += _ => gone.TrySetResult();
        this.toClient.Dispose();
        await Assert.ThrowsAsync<IOException>(() => hanging);
        await gone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(this.client.IsConnected);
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
