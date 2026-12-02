using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using LocalPilot.Acp.Editor;
using LocalPilot.Acp.FileSystem;
using LocalPilot.Acp.Hosting;
using LocalPilot.Acp.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace LocalPilot.Acp.Tests;

/// <summary>
/// Visual Studio's editor features against the real CLI (<c>node dist/cli.js --acp</c>), the way the extension calls
/// them: Complete Here (<c>_localpilot/complete</c>: fill-in-the-middle through <c>/v1/completions</c>), Edit with
/// LocalPilot (<c>_localpilot/edit</c>) and Generate Commit Message (<c>_localpilot/commitMessage</c> on a real git
/// repository), with a scripted OpenAI-compatible model server in a throwaway HOME.
/// </summary>
public sealed class EditorRealCliTests : IAsyncLifetime
{
    private readonly ITestOutputHelper output;
    private readonly string root = Directory.CreateTempSubdirectory("lp-vs-editor-").FullName;
    private readonly ScriptedModel model = new();
    private AgentHost host = null!;

    public EditorRealCliTests(ITestOutputHelper output)
    {
        this.output = output;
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
            ["GIT_CONFIG_GLOBAL"] = Path.Combine(home, ".gitconfig"),
        };
        string? overridden = Environment.GetEnvironmentVariable("LOCALPILOT_CLI_JS");
        string cli = string.IsNullOrEmpty(overridden) ? Path.Combine(RealCliTests.RepoRoot(), "dist", "cli.js") : overridden;
        Assert.True(File.Exists(cli), $"{cli} is missing: run `node esbuild.js` in the repo first.");
        var (node, problem) = NodeLocator.Find(Environment.GetEnvironmentVariable("LOCALPILOT_NODE"));
        Assert.True(node is not null, problem?.Message);
        this.host = new AgentHost(() => AgentLaunch.ForCli(node!.Path, cli, this.Workspace, "--no-mcp", env), new DiskFileSystem(), "0.0.0-test");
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
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A file the agent's process (or git) held a moment longer: the temp folder is not a test failure.
        }
    }

    [Fact]
    public async Task CompleteEditAndCommitMessageThroughTheRealCli()
    {
        await this.host.StartAsync();
        Assert.True(this.host.Status == AgentStatus.Ready, this.host.StatusDetail);
        foreach (string m in new[] { AcpMethods.Complete, AcpMethods.Edit, AcpMethods.CommitMessage })
        {
            Assert.True(this.host.Supports(m), m);
        }

        // Complete Here: mid-line, so the answer is one line and stops before what follows the cursor.
        string text = "class Calc\r\n{\r\n    int Add(int a, int b) => \r\n}\r\n";
        int caret = text.IndexOf("=> ", StringComparison.Ordinal) + 3;
        string doc = text.Insert(caret, ";");
        var done = await this.host.CompleteAsync(CompletionContext.At(doc, caret), Path.Combine(this.Workspace, "Calc.cs"), "csharp");
        Assert.Equal("a + b", done.Text);
        Assert.Equal("fake/coder", done.Model);
        var fim = this.model.Completions.Single();
        Assert.StartsWith("// File: Calc.cs (csharp)\n", fim["prompt"]!.ToString(), StringComparison.Ordinal);
        Assert.StartsWith(";\r\n}", fim["suffix"]!.ToString(), StringComparison.Ordinal);

        // Edit with LocalPilot: the region's code, rewritten as told; applied to the document with its \r\n.
        string source = "class Calc\r\n{\r\n    int Add(int a, int b) { return a - b; }\r\n}\r\n";
        int at = source.IndexOf("int Add", StringComparison.Ordinal);
        var region = EditRegion.For(source, at, at + 5);
        string code = await this.host.EditAsync(region, "fix the bug", Path.Combine(this.Workspace, "Calc.cs"), "csharp");
        Assert.Equal("    int Add(int a, int b) => a + b;", code);
        Assert.Equal("class Calc\r\n{\r\n    int Add(int a, int b) => a + b;\r\n}\r\n", region.Apply(source, source, code));
        string system = this.model.ChatSystems.Single(s => s.Contains("in-place code edit", StringComparison.Ordinal));
        Assert.Contains("inside Visual Studio", system, StringComparison.Ordinal);
        Assert.Contains("Instruction: fix the bug", this.model.ChatUsers.Single(u => u.Contains("<edit>", StringComparison.Ordinal)), StringComparison.Ordinal);

        // A cut-off edit is an error that says what to do.
        this.model.CutOffEdits = true;
        var cut = await Assert.ThrowsAnyAsync<Exception>(() => this.host.EditAsync(region, "fix the bug", null, "csharp"));
        Assert.Contains("cut off", cut.Message, StringComparison.Ordinal);

        // Generate Commit Message: an unstaged change in a real repository, then a clean tree.
        string repo = Path.Combine(this.Workspace, "repo");
        Directory.CreateDirectory(repo);
        Git(repo, "init", "-q");
        Git(repo, "config", "user.email", "test@example.invalid");
        Git(repo, "config", "user.name", "test");
        await File.WriteAllTextAsync(Path.Combine(repo, "a.txt"), "one\n");
        Git(repo, "add", "a.txt");
        Git(repo, "commit", "-q", "-m", "init");
        await File.WriteAllTextAsync(Path.Combine(repo, "a.txt"), "two\n");
        var message = await this.host.CommitMessageAsync(repo, notes: "draft: numbers");
        Assert.Equal(("feat: add numbers", false, false), (message.Message, message.Staged, message.Empty));
        string commitUser = this.model.ChatUsers.Single(u => u.Contains("```diff", StringComparison.Ordinal));
        Assert.Contains("-one", commitUser, StringComparison.Ordinal);
        Assert.Contains("draft: numbers", commitUser, StringComparison.Ordinal);

        Git(repo, "commit", "-q", "-am", "second");
        Assert.True((await this.host.CommitMessageAsync(repo, null)).Empty);
    }

    private static void Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(" ", args)}: {err}");
    }

    /// <summary>
    /// An OpenAI-compatible server for the editor methods: <c>/v1/completions</c> answers a FIM completion that echoes
    /// the text after the cursor (the CLI must cut it); chat answers by the system prompt: an in-place edit gets a fenced
    /// block (or a reply cut off by the token limit), a commit message request gets a fenced message.
    /// </summary>
    private sealed class ScriptedModel : IDisposable
    {
        private readonly HttpListener listener = new();
        private readonly CancellationTokenSource stop = new();

        public string BaseUrl { get; private set; } = string.Empty;

        public ConcurrentQueue<JsonNode> Completions { get; } = new();

        public ConcurrentQueue<string> ChatSystems { get; } = new();

        public ConcurrentQueue<string> ChatUsers { get; } = new();

        public bool CutOffEdits { get; set; }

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

                string body;
                using (var r = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                {
                    body = await r.ReadToEndAsync();
                }

                var req = JsonNode.Parse(body)!;
                if (path.EndsWith("/v1/completions", StringComparison.Ordinal))
                {
                    this.Completions.Enqueue(req);
                    await WriteAsync(ctx, "application/json", new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["text"] = "a + b;\n}", ["finish_reason"] = "stop" }) }.ToJsonString());
                    return;
                }

                if (!path.EndsWith("/chat/completions", StringComparison.Ordinal))
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    return;
                }

                var messages = (JsonArray)req["messages"]!;
                string system = messages[0]?["content"]?.ToString() ?? string.Empty;
                string user = messages[^1]?["content"]?.ToString() ?? string.Empty;
                this.ChatSystems.Enqueue(system);
                this.ChatUsers.Enqueue(user);
                string reply;
                string finish = "stop";
                if (system.Contains("in-place code edit", StringComparison.Ordinal))
                {
                    reply = this.CutOffEdits ? "```csharp\n    int Add(int a, int b) =>" : "```csharp\n    int Add(int a, int b) => a + b;\n```";
                    finish = this.CutOffEdits ? "length" : "stop";
                }
                else if (system.Contains("commit messages", StringComparison.Ordinal))
                {
                    reply = "```\nfeat: add numbers\n```";
                }
                else
                {
                    reply = "A title";
                }

                string chunk = new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["delta"] = new JsonObject { ["content"] = reply }, ["finish_reason"] = finish }) }.ToJsonString();
                await WriteAsync(ctx, "text/event-stream", $"data: {chunk}\n\ndata: [DONE]\n\n");
            }
            catch (Exception) when (this.stop.IsCancellationRequested)
            {
            }
            catch (HttpListenerException)
            {
            }
        }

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
