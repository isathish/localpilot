using System.Text.Json.Nodes;
using LocalPilot.Acp.Chat;
using LocalPilot.Acp.FileSystem;
using LocalPilot.Acp.JsonRpc;
using LocalPilot.Acp.Protocol;

namespace LocalPilot.Acp.Hosting;

public enum AgentStatus
{
    Stopped,
    Starting,
    Ready,
    Error,
}

/// <summary>
/// Runs the LocalPilot agent for one chat: starts the CLI (<see cref="AgentLaunch"/>), initializes ACP, opens a session
/// for the folder and drives prompts, cancel, mode and model. Keeps the connection status (starting / ready / error
/// with the agent's stderr tail) and restarts on request. The conversation itself lives in <see cref="Chat"/>.
/// </summary>
public sealed class AgentHost : IAsyncDisposable
{
    private readonly Func<CancellationToken, Task<AgentLaunch>> launch;
    private readonly string clientVersion;
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private AgentProcess? process;
    private AcpClient? client;
    private int generation;

    /// <param name="launch">How to start the agent (evaluated at each start); may throw (no Node.js) with a message for the user.</param>
    /// <param name="files">The editor's file system (wrapped to track the agent's changes).</param>
    /// <param name="clientVersion">This extension's version, sent in <c>initialize</c>.</param>
    public AgentHost(Func<CancellationToken, Task<AgentLaunch>> launch, IAcpFileSystem files, string clientVersion)
    {
        this.launch = launch;
        this.clientVersion = clientVersion;
        this.Files = new TrackingFileSystem(files);
    }

    public AgentHost(Func<AgentLaunch> launch, IAcpFileSystem files, string clientVersion)
        : this(_ => Task.FromResult(launch()), files, clientVersion)
    {
    }

    public ChatSession Chat { get; } = new();

    public TrackingFileSystem Files { get; }

    public AgentStatus Status { get; private set; } = AgentStatus.Stopped;

    /// <summary>What went wrong (with the agent's last stderr lines), or the agent's name and version when ready.</summary>
    public string StatusDetail { get; private set; } = string.Empty;

    public AgentInfo? Agent => this.client?.Agent;

    /// <summary>The folder the agent works in (the solution's folder).</summary>
    public string? WorkingDirectory { get; private set; }

    public event Action? StatusChanged;

    /// <summary>A line of the agent's log (stderr).</summary>
    public event Action<string>? Log;

    /// <summary>Starts the agent and opens a session, unless it is already running.</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await this.lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (this.Status is AgentStatus.Ready && this.client?.IsConnected == true)
            {
                return;
            }

            await this.StartLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            this.lifecycle.Release();
        }
    }

    /// <summary>Stops the agent (a running prompt is cancelled) and starts it again with a new session.</summary>
    public async Task RestartAsync(CancellationToken cancellationToken = default)
    {
        await this.lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await this.StopLockedAsync().ConfigureAwait(false);
            await this.StartLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            this.lifecycle.Release();
        }
    }

    /// <summary>A new chat: a fresh session on the running agent (started first if needed).</summary>
    public async Task NewChatAsync(CancellationToken cancellationToken = default)
    {
        await this.StartAsync(cancellationToken).ConfigureAwait(false);
        var c = this.client ?? throw new InvalidOperationException("LocalPilot is not running.");
        if (this.Chat.IsBusy)
        {
            await this.StopTurnAsync().ConfigureAwait(false);
        }

        var state = await c.NewSessionAsync(this.WorkingDirectory!, cancellationToken).ConfigureAwait(false);
        this.Files.Clear();
        this.Chat.Reset(state);
    }

    /// <summary>Whether the running agent serves an extension method (false for an older CLI).</summary>
    public bool Supports(string method) => this.client?.Agent?.Supports(method) == true;

    /// <summary>Calls a <c>_localpilot/…</c> method of the running agent.</summary>
    public async Task<JsonNode?> CallExtensionAsync(string method, JsonObject? parameters = null, CancellationToken cancellationToken = default)
    {
        var c = this.client ?? throw new InvalidOperationException("LocalPilot is not running.");
        return await c.CallExtensionAsync(method, parameters, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The agent's plan for applying a code block; a whole-file replace when the agent has no planner.</summary>
    public async Task<CodePlan> PlanCodeAsync(string? current, string code, CancellationToken cancellationToken = default)
    {
        if (this.client is { } c && this.Supports(AcpMethods.CodePlan))
        {
            return await c.PlanCodeAsync(current, code, cancellationToken).ConfigureAwait(false);
        }

        return CodePlan.Fallback(current, code);
    }

    /// <summary>The folder's saved chats, from the agent's own store (<c>_localpilot/session/list</c>).</summary>
    public async Task<IReadOnlyList<SavedChat>> ListChatsAsync(CancellationToken cancellationToken = default)
    {
        var c = this.client ?? throw new InvalidOperationException("LocalPilot is not running.");
        return await c.ListSessionsAsync(this.WorkingDirectory!, cancellationToken).ConfigureAwait(false);
    }

    public async Task RenameChatAsync(string sessionId, string title, CancellationToken cancellationToken = default)
    {
        var c = this.client ?? throw new InvalidOperationException("LocalPilot is not running.");
        await c.RenameSessionAsync(sessionId, this.WorkingDirectory!, title, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes a saved chat; deleting the open one starts a new chat.</summary>
    public async Task DeleteChatAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var c = this.client ?? throw new InvalidOperationException("LocalPilot is not running.");
        bool current = sessionId == this.Chat.SessionId;
        if (current && this.Chat.IsBusy)
        {
            // The agent refuses to delete a chat that still runs a prompt: wait for the cancel to land.
            await this.StopTurnAndWaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }

        await c.DeleteSessionAsync(sessionId, this.WorkingDirectory!, cancellationToken).ConfigureAwait(false);
        if (current)
        {
            await this.NewChatAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Opens a saved chat (<c>session/load</c>): the rows are cleared, the agent replays the conversation into
    /// <see cref="Chat"/>, then its modes and models apply. Needs an agent that advertises <c>loadSession</c>.
    /// </summary>
    public async Task LoadChatAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        await this.StartAsync(cancellationToken).ConfigureAwait(false);
        var c = this.client ?? throw new InvalidOperationException("LocalPilot is not running.");
        if (c.Agent is { LoadSession: false })
        {
            throw new InvalidOperationException("This LocalPilot version cannot reopen saved chats.");
        }

        if (this.Chat.IsBusy)
        {
            await this.StopTurnAsync().ConfigureAwait(false);
        }

        this.Files.Clear();
        this.Chat.Reset(new SessionState(sessionId, Array.Empty<SessionMode>(), null, Array.Empty<ModelChoice>(), null));
        var state = await c.LoadSessionAsync(sessionId, this.WorkingDirectory!, cancellationToken).ConfigureAwait(false);
        this.Chat.SetState(state);
    }

    /// <summary>
    /// Sends a prompt (text plus context blocks such as a selection or a file) and waits for the end of the turn. The
    /// turn's rows stream into <see cref="Chat"/>. Errors end the turn with an error row instead of throwing.
    /// </summary>
    public async Task<StopReason?> SendAsync(string text, IReadOnlyList<JsonNode>? context = null, string? display = null, CancellationToken cancellationToken = default)
    {
        await this.StartAsync(cancellationToken).ConfigureAwait(false);
        var c = this.client;
        string? sid = this.Chat.SessionId;
        if (c is null || sid is null)
        {
            this.Chat.AddNotice($"LocalPilot is not running. {this.StatusDetail}".Trim(), isError: true, canRetry: true);
            return null;
        }

        var blocks = new List<JsonNode>();
        if (!string.IsNullOrWhiteSpace(text))
        {
            blocks.Add(ContentBlocks.Text(text));
        }

        if (context is not null)
        {
            blocks.AddRange(context);
        }

        // The turn's own number: a chat reset (new chat, restart, open) while it runs makes its late end a no-op.
        int turn = this.Chat.BeginTurn(display ?? text).Turn;
        try
        {
            var reason = await c.PromptAsync(sid, blocks, cancellationToken).ConfigureAwait(false);
            this.Chat.EndTurn(reason, turn);
            return reason;
        }
        catch (JsonRpcException e)
        {
            this.Chat.FailTurn(e.Message, turn);
        }
        catch (OperationCanceledException)
        {
            this.Chat.EndTurn(StopReason.Cancelled, turn);
            return StopReason.Cancelled;
        }
        catch (IOException e)
        {
            this.Chat.FailTurn($"{e.Message} {this.process?.StderrTail}".Trim(), turn);
        }
        catch (Exception e)
        {
            // Anything else (the connection was disposed mid-write by a restart…) must still end the turn, or the
            // composer would stay on Stop for good.
            this.Chat.FailTurn(e.Message, turn);
        }

        return null;
    }

    /// <summary>Messages still queued when a turn was stopped: they go back to the composer.</summary>
    public event Action<IReadOnlyList<QueuedMessage>>? QueueReturned;

    /// <summary>
    /// Sends a prompt, then the messages queued while it ran (one turn each, oldest first), until the queue is empty, a
    /// turn is stopped or one fails. A stopped turn hands the rest of the queue back through <see cref="QueueReturned"/>.
    /// </summary>
    public async Task<StopReason?> SendAndDrainAsync(string text, IReadOnlyList<JsonNode>? context = null, string? display = null, CancellationToken cancellationToken = default)
    {
        var reason = await this.SendAsync(text, context, display, cancellationToken).ConfigureAwait(false);
        while (reason is not null and not StopReason.Cancelled && !cancellationToken.IsCancellationRequested && this.Chat.DequeueAfter() is { } next)
        {
            reason = await this.SendAsync(next.Text, next.Context, next.Display, cancellationToken).ConfigureAwait(false);
        }

        if (reason is StopReason.Cancelled)
        {
            var back = this.Chat.TakeQueue();
            if (back.Count > 0)
            {
                this.QueueReturned?.Invoke(back);
            }
        }

        return reason;
    }

    /// <summary>
    /// A message typed while a turn runs: given to the running prompt when the agent takes steering (it reads it at
    /// its next step), otherwise queued as the next prompt. False when no turn runs (send it normally).
    /// </summary>
    public async Task<bool> SteerOrQueueAsync(string text, IReadOnlyList<JsonNode>? context, string? display, bool afterTurn = false, CancellationToken cancellationToken = default)
    {
        if (!this.Chat.IsBusy)
        {
            return false;
        }

        var ctx = context ?? Array.Empty<JsonNode>();
        string shown = display ?? text;
        if (!afterTurn && this.client is { } c && this.Chat.SessionId is { } sid && this.Supports(AcpMethods.SessionSteer))
        {
            // Files go as @mentions and images as images: a steering message is plain text for the loop.
            var (steerText, images) = SteerContent(text, ctx);
            string? id = null;
            try
            {
                id = await c.SteerAsync(sid, steerText, images, cancellationToken).ConfigureAwait(false);
            }
            catch (JsonRpcException)
            {
                // An agent that refuses it: queue the message for the next turn instead.
            }

            if (id is not null)
            {
                this.Chat.Enqueue(new QueuedMessage(id, QueuedKind.Steer, text, shown, ctx));
                return true;
            }
        }

        this.Chat.Enqueue(new QueuedMessage(this.Chat.NextQueueId(), QueuedKind.After, text, shown, ctx));
        return true;
    }

    /// <summary>Withdraws a queued message; null when the agent already read it.</summary>
    public async Task<QueuedMessage?> RemoveQueuedAsync(string id, CancellationToken cancellationToken = default)
    {
        var m = this.Chat.Queue.FirstOrDefault(q => q.Id == id);
        if (m is null)
        {
            return null;
        }

        if (m.Kind == QueuedKind.Steer && this.client is { } c && this.Chat.SessionId is { } sid)
        {
            bool removed = false;
            try
            {
                removed = await c.UnsteerAsync(sid, id, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is JsonRpcException or IOException)
            {
                removed = false;
            }

            if (!removed)
            {
                return null;
            }
        }

        return this.Chat.RemoveQueued(id);
    }

    /// <summary>Pure: a steering message's text and images from a prompt's text and context blocks.</summary>
    public static (string Text, IReadOnlyList<string> Images) SteerContent(string text, IReadOnlyList<JsonNode> context)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(text))
        {
            parts.Add(text.Trim());
        }

        var images = new List<string>();
        foreach (var b in context)
        {
            switch (Json.Str(b["type"]))
            {
                case "image" when Json.Str(b["data"]) is { } data:
                    images.Add(data);
                    break;
                case "resource_link" when Json.Str(b["uri"]) is { } uri:
                    parts.Add($"@{FileUriPath(uri)}");
                    break;
                case "resource" when Json.Str(b["resource"]?["text"]) is { } body:
                    parts.Add($"<file path=\"{FileUriPath(Json.Str(b["resource"]?["uri"]) ?? string.Empty)}\">\n{body}\n</file>");
                    break;
            }
        }

        return (string.Join("\n\n", parts), images);
    }

    private static string FileUriPath(string uri)
    {
        string p = uri.StartsWith("file://", StringComparison.Ordinal) ? Uri.UnescapeDataString(uri.Substring(7)) : uri;
        return p.Length > 3 && p[0] == '/' && p[2] == ':' ? p.Substring(1) : p;
    }

    /// <summary>Stops one background worker of the running turn (the others go on).</summary>
    public async Task<bool> StopWorkerAsync(string childId, CancellationToken cancellationToken = default) =>
        this.client is { } c && this.Chat.SessionId is { } sid && await c.StopWorkerAsync(sid, childId, cancellationToken).ConfigureAwait(false);

    /// <summary>The current chat's turns with their checkpoints (<c>_localpilot/session/turns</c>).</summary>
    public async Task<IReadOnlyList<ChatTurn>> TurnsAsync(CancellationToken cancellationToken = default)
    {
        var c = this.client ?? throw new InvalidOperationException("LocalPilot is not running.");
        return this.Chat.SessionId is { } sid ? await c.TurnsAsync(sid, cancellationToken).ConfigureAwait(false) : Array.Empty<ChatTurn>();
    }

    /// <summary>
    /// Restore checkpoint: the chat (<c>task</c>), the files (<c>workspace</c>) or <c>both</c> go back to before the turn
    /// at message <paramref name="index"/>. When the chat is rewound it is loaded again, so the rows match.
    /// </summary>
    public async Task<RewindResult> RewindAsync(int index, string type, CancellationToken cancellationToken = default)
    {
        var c = this.client ?? throw new InvalidOperationException("LocalPilot is not running.");
        string sid = this.Chat.SessionId ?? throw new InvalidOperationException("No chat is open.");
        if (this.Chat.IsBusy)
        {
            await this.StopTurnAndWaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }

        var r = await c.RewindAsync(sid, this.WorkingDirectory!, index, type, cancellationToken).ConfigureAwait(false);
        if (type != "workspace")
        {
            await this.LoadChatAsync(sid, cancellationToken).ConfigureAwait(false);
        }

        return r;
    }

    public async Task PinChatAsync(string sessionId, bool pinned, CancellationToken cancellationToken = default)
    {
        var c = this.client ?? throw new InvalidOperationException("LocalPilot is not running.");
        await c.PinAsync(sessionId, this.WorkingDirectory!, pinned, cancellationToken).ConfigureAwait(false);
    }

    public async Task<(string Title, string Markdown)> ExportChatAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var c = this.client ?? throw new InvalidOperationException("LocalPilot is not running.");
        return await c.ExportAsync(sessionId, this.WorkingDirectory!, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ChatSearchHit>> SearchChatsAsync(string query, CancellationToken cancellationToken = default)
    {
        var c = this.client ?? throw new InvalidOperationException("LocalPilot is not running.");
        return await c.SearchAsync(this.WorkingDirectory!, query, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The composer's <c>@</c> menu; empty when the agent has none (an older CLI) or is not running.</summary>
    public async Task<IReadOnlyList<MentionItem>> MentionsAsync(string query, CancellationToken cancellationToken = default)
    {
        if (this.client is not { } c || this.WorkingDirectory is not { } cwd || !this.Supports(AcpMethods.MentionsSearch))
        {
            return Array.Empty<MentionItem>();
        }

        return await c.MentionsAsync(cwd, query, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stop: cancels the running turn and answers open approval cards with "cancelled".</summary>
    public async Task StopTurnAsync()
    {
        this.Chat.CancelPendingPermissions();
        if (this.client is { IsConnected: true } c && this.Chat.SessionId is { } sid)
        {
            try
            {
                await c.CancelAsync(sid).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                // The agent went away while stopping: the disconnect ends the turn.
            }
        }
    }

    /// <summary>Stop, then wait (up to <paramref name="timeout"/>) for the agent to end the turn.</summary>
    public async Task StopTurnAndWaitAsync(TimeSpan timeout)
    {
        await this.StopTurnAsync().ConfigureAwait(false);
        var until = DateTime.UtcNow + timeout;
        while (this.Chat.IsBusy && DateTime.UtcNow < until)
        {
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    public async Task SetModeAsync(string modeId, CancellationToken cancellationToken = default)
    {
        if (this.client is { } c && this.Chat.SessionId is { } sid && modeId != this.Chat.CurrentModeId)
        {
            await c.SetModeAsync(sid, modeId, cancellationToken).ConfigureAwait(false);
            this.Chat.SetMode(modeId);
        }
    }

    public async Task SetModelAsync(string modelId, CancellationToken cancellationToken = default)
    {
        if (this.client is { } c && this.Chat.SessionId is { } sid && modelId != this.Chat.CurrentModelId)
        {
            await c.SetModelAsync(sid, modelId, cancellationToken).ConfigureAwait(false);
            this.Chat.SetModel(modelId);
        }
    }

    private async Task StartLockedAsync(CancellationToken cancellationToken)
    {
        await this.StopLockedAsync().ConfigureAwait(false);
        int gen = ++this.generation;
        this.SetStatus(AgentStatus.Starting, "Starting LocalPilot…");
        AgentLaunch spec;
        try
        {
            spec = await this.launch(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            this.SetStatus(AgentStatus.Error, e.Message);
            return;
        }

        this.WorkingDirectory = spec.WorkingDirectory;
        AgentProcess p;
        try
        {
            p = AgentProcess.Start(spec);
        }
        catch (Exception e)
        {
            this.SetStatus(AgentStatus.Error, $"Could not start {spec.FileName}: {e.Message}");
            return;
        }

        this.process = p;
        p.StderrLine += line => this.Log?.Invoke(line);
        var c = new AcpClient(p.FromAgent, p.ToAgent, this.Files, this.Chat.RequestPermissionAsync);
        this.client = c;
        c.Update += this.Chat.Apply;
        c.ChatEvent += this.Chat.Apply;
        c.ProtocolError += line => this.Log?.Invoke($"[protocol] {line}");
        c.Disconnected += _ => this.OnDisconnected(gen, p);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var info = await c.InitializeAsync(this.clientVersion, timeout.Token).ConfigureAwait(false);
            var state = await c.NewSessionAsync(spec.WorkingDirectory, timeout.Token).ConfigureAwait(false);
            this.Files.Clear();
            this.Chat.Reset(state);
            this.SetStatus(AgentStatus.Ready, $"{info.Title} {info.Version}".Trim());
        }
        catch (Exception e)
        {
            // Any failure here (not only protocol errors: a malformed answer too) must leave the Error state with the
            // reason, never "Starting" for good. Give the process a moment to flush its last stderr lines first.
            await Task.Delay(300, CancellationToken.None).ConfigureAwait(false);
            string why = e is OperationCanceledException
                ? (cancellationToken.IsCancellationRequested ? "Starting LocalPilot was cancelled." : "LocalPilot did not answer within 60 seconds.")
                : e.Message;
            string tail = p.StderrTail;

            // The half-started agent is of no use: stop it (a later start launches a fresh one).
            this.generation++;
            this.client = null;
            this.process = null;
            await c.DisposeAsync().ConfigureAwait(false);
            await p.DisposeAsync().ConfigureAwait(false);
            this.SetStatus(AgentStatus.Error, WithTail(why, tail));
        }
    }

    private void OnDisconnected(int gen, AgentProcess p)
    {
        if (gen != this.generation)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(300).ConfigureAwait(false);
            if (gen != this.generation)
            {
                return;
            }

            if (this.Chat.IsBusy)
            {
                this.Chat.FailTurn("LocalPilot stopped.");
            }

            this.SetStatus(AgentStatus.Error, WithTail("LocalPilot stopped.", p.StderrTail));
        });
    }

    private async Task StopLockedAsync()
    {
        this.generation++;
        this.Chat.CancelPendingPermissions();
        var c = this.client;
        var p = this.process;
        this.client = null;
        this.process = null;
        if (c is not null)
        {
            await c.DisposeAsync().ConfigureAwait(false);
        }

        if (p is not null)
        {
            await p.DisposeAsync().ConfigureAwait(false);
        }

        if (this.Chat.IsBusy)
        {
            this.Chat.EndTurn(StopReason.Cancelled);
        }

        this.SetStatus(AgentStatus.Stopped, string.Empty);
    }

    private void SetStatus(AgentStatus status, string detail)
    {
        this.Status = status;
        this.StatusDetail = detail;
        this.StatusChanged?.Invoke();
    }

    private static string WithTail(string message, string tail) =>
        string.IsNullOrWhiteSpace(tail) ? message : $"{message}{Environment.NewLine}{Environment.NewLine}{tail}";

    public async ValueTask DisposeAsync()
    {
        await this.lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await this.StopLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            this.lifecycle.Release();
        }
    }
}
