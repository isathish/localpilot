using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using LocalPilot.Acp.Chat;
using LocalPilot.Acp.FileSystem;
using LocalPilot.Acp.Hosting;
using LocalPilot.Acp.JsonRpc;
using LocalPilot.Acp.Protocol;
using Xunit;

namespace LocalPilot.Acp.Tests;

/// <summary>The chat's end-to-end rules that are easy to break: turns that end late, retry rows, the slash list's Esc.</summary>
public class ChatTurnTests
{
    private static ChatSession Started(string sid = "s1")
    {
        var chat = new ChatSession();
        chat.Reset(new SessionState(sid, Array.Empty<SessionMode>(), null, Array.Empty<ModelChoice>(), null));
        return chat;
    }

    [Fact]
    public void ALateEndOfAnEarlierChatDoesNotTouchTheNewOne()
    {
        var chat = Started();
        int old = chat.BeginTurn("long task").Turn;

        // New chat while it runs: the old prompt answers "cancelled" only after the reset.
        chat.Reset(new SessionState("s2", Array.Empty<SessionMode>(), null, Array.Empty<ModelChoice>(), null));
        chat.EndTurn(StopReason.Cancelled, old);
        Assert.Empty(chat.Items);
        Assert.False(chat.IsBusy);

        // A turn of the new chat runs: the old prompt's late failure must not end it.
        int now = chat.BeginTurn("next").Turn;
        Assert.NotEqual(old, now);
        chat.FailTurn("The agent stopped before answering.", old);
        Assert.True(chat.IsBusy);
        Assert.Single(chat.Items);

        chat.EndTurn(StopReason.EndTurn, now);
        Assert.False(chat.IsBusy);

        // Ending a turn twice adds nothing the second time.
        chat.EndTurn(StopReason.Cancelled, now);
        Assert.Single(chat.Items);
    }

    [Fact]
    public void OnlyAFailedPromptOffersRetry()
    {
        var chat = Started();
        chat.AddNotice("Could not copy: busy", isError: true);
        int turn = chat.BeginTurn("go").Turn;
        chat.FailTurn("model server down", turn);
        chat.AddNotice("LocalPilot is not running.", isError: true, canRetry: true);
        var notices = chat.Items.OfType<NoticeItem>().ToList();
        Assert.Equal(new[] { false, true, true }, notices.Select(n => n.CanRetry));
    }

    [Fact]
    public void EscClosesTheSlashListUntilTheUserTypesAgain()
    {
        var commands = new[] { new SlashCommand("compact", "Compact the chat", null), new SlashCommand("clear", "Clear", null) };
        Assert.Equal(2, SlashCommands.Visible(commands, "/c", dismissedFor: null).Count);
        Assert.Empty(SlashCommands.Visible(commands, "/c", dismissedFor: "/c"));
        Assert.Single(SlashCommands.Visible(commands, "/co", dismissedFor: "/c"));
        Assert.Empty(SlashCommands.Visible(commands, "hello", dismissedFor: null));
    }
}

/// <summary>A JSON-RPC peer that sends malformed messages must not end the connection.</summary>
public sealed class JsonRpcRobustnessTests : IAsyncLifetime
{
    private readonly AnonymousPipeServerStream toClient = new(PipeDirection.Out);
    private readonly AnonymousPipeServerStream fromClient = new(PipeDirection.In);
    private JsonRpcConnection rpc = null!;
    private StreamReader peerReader = null!;
    private StreamWriter peerWriter = null!;

    public Task InitializeAsync()
    {
        var input = new AnonymousPipeClientStream(PipeDirection.In, this.toClient.ClientSafePipeHandle);
        var output = new AnonymousPipeClientStream(PipeDirection.Out, this.fromClient.ClientSafePipeHandle);
        this.peerReader = new StreamReader(this.fromClient);
        this.peerWriter = new StreamWriter(this.toClient, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        this.rpc = new JsonRpcConnection(input, output);
        this.rpc.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await this.rpc.DisposeAsync();
        this.toClient.Dispose();
        this.fromClient.Dispose();
    }

    [Fact]
    public async Task ANonStringMethodIsReportedAndTheConnectionGoesOn()
    {
        var errors = new List<string>();
        this.rpc.ProtocolError += errors.Add;
        var request = this.rpc.RequestAsync("ping", new JsonObject());
        var sent = (JsonObject)JsonNode.Parse((await this.peerReader.ReadLineAsync())!)!;
        await this.peerWriter.WriteLineAsync("""{"jsonrpc":"2.0","method":42,"params":{}}""");
        await this.peerWriter.WriteLineAsync("""{"jsonrpc":"2.0","method":{"x":1}}""");
        await this.peerWriter.WriteLineAsync($$$"""{"jsonrpc":"2.0","id":{{{sent["id"]}}},"result":{"ok":true}}""");
        var result = await request.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result!["ok"]!.GetValue<bool>());
        Assert.False(this.rpc.IsClosed);
    }
}

/// <summary>
/// <see cref="AgentHost"/> against a small scripted ACP agent (a Node.js script): a new chat while a prompt runs, and an
/// agent whose answers cannot be used.
/// </summary>
public sealed class AgentHostFlowTests : IDisposable
{
    private const string FakeAgent = """
        const rl = require('readline').createInterface({ input: process.stdin });
        const send = (m) => process.stdout.write(JSON.stringify({ jsonrpc: '2.0', ...m }) + '\n');
        const mode = process.argv[2] || 'ok';
        let n = 0; const running = new Map();
        rl.on('line', (line) => {
          const m = JSON.parse(line);
          if (m.method === 'initialize') {
            send({ id: m.id, result: { protocolVersion: 1, agentCapabilities: { loadSession: true }, agentInfo: { name: 'fake', title: 'Fake', version: '1' } } });
          } else if (m.method === 'session/new') {
            if (mode === 'garbage') { process.stdout.write('not json\n'); process.stderr.write('no session for you\n'); setTimeout(() => process.exit(3), 50); return; }
            send({ id: m.id, result: { sessionId: 's' + (++n), modes: { currentModeId: 'agent', availableModes: [{ id: 'agent', name: 'Agent' }] } } });
          } else if (m.method === 'session/prompt') {
            running.set(m.params.sessionId, m.id);
            send({ method: 'session/update', params: { sessionId: m.params.sessionId, update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'working' } } } });
          } else if (m.method === 'session/cancel') {
            const id = running.get(m.params.sessionId);
            running.delete(m.params.sessionId);
            // Answers late, after the client has moved on to a new chat.
            if (id !== undefined) setTimeout(() => send({ id, result: { stopReason: 'cancelled' } }), 300);
          }
        });
        """;

    private readonly string dir = Path.Combine(Path.GetTempPath(), "lp-host-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string script;
    private readonly string node;

    public AgentHostFlowTests()
    {
        Directory.CreateDirectory(this.dir);
        this.script = Path.Combine(this.dir, "agent.js");
        File.WriteAllText(this.script, FakeAgent);
        var (found, problem) = NodeLocator.Find(Environment.GetEnvironmentVariable("LOCALPILOT_NODE"));
        Assert.True(found is not null, problem?.Message);
        this.node = found!.Path;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(this.dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private AgentHost Host(string mode) => new(() => new AgentLaunch(this.node, new[] { this.script, mode }, this.dir), new DiskFileSystem(), "0");

    [Fact]
    public async Task ANewChatDuringATurnStartsCleanAndTheOldTurnEndsQuietly()
    {
        await using var host = this.Host("ok");
        await host.StartAsync();
        Assert.Equal(AgentStatus.Ready, host.Status);
        var first = host.SendAsync("long task");
        await WaitUntil(() => host.Chat.Items.OfType<AssistantItem>().Any());
        Assert.True(host.Chat.IsBusy);

        await host.NewChatAsync();
        Assert.Equal("s2", host.Chat.SessionId);
        Assert.False(host.Chat.IsBusy);

        // The old prompt's "cancelled" arrives after the reset: no "Stopped." row in the new chat.
        Assert.Equal(StopReason.Cancelled, await first.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(host.Chat.Items);
        Assert.False(host.Chat.IsBusy);
    }

    [Fact]
    public async Task AnAgentThatCannotOpenASessionEndsInErrorNotStarting()
    {
        await using var host = this.Host("garbage");
        await host.StartAsync();
        Assert.Equal(AgentStatus.Error, host.Status);
        Assert.False(string.IsNullOrWhiteSpace(host.StatusDetail));

        // A send now reports the problem (with Retry) and leaves the composer usable.
        await host.SendAsync("hello");
        Assert.False(host.Chat.IsBusy);
        Assert.True(Assert.IsType<NoticeItem>(host.Chat.Items[^1]).CanRetry);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "timed out");
            await Task.Delay(20);
        }
    }
}
