using System.Text.Json.Nodes;
using LocalPilot.Acp.FileSystem;
using LocalPilot.Acp.JsonRpc;
using LocalPilot.Acp.Protocol;

namespace LocalPilot.Acp;

/// <summary>Answers a permission request (shows it to the user); a cancelled token means the turn was stopped.</summary>
public delegate Task<PermissionOutcome> PermissionHandler(PermissionRequest request, CancellationToken cancellationToken);

/// <summary>
/// An Agent Client Protocol client over a pair of streams (the agent's stdout and stdin). Advertises the
/// <c>fs.readTextFile</c> / <c>fs.writeTextFile</c> client capabilities (served by <see cref="IAcpFileSystem"/>) and
/// forwards <c>session/request_permission</c> to a <see cref="PermissionHandler"/>. No terminal capability: the agent
/// runs commands itself and streams their output as tool call content.
/// </summary>
public sealed class AcpClient : IAsyncDisposable
{
    private readonly JsonRpcConnection rpc;
    private readonly IAcpFileSystem files;
    private readonly PermissionHandler permissions;

    public AcpClient(Stream fromAgent, Stream toAgent, IAcpFileSystem files, PermissionHandler permissions)
    {
        this.files = files;
        this.permissions = permissions;
        this.rpc = new JsonRpcConnection(fromAgent, toAgent) { RequestHandler = this.HandleRequestAsync };
        this.rpc.NotificationReceived += this.OnNotification;
        this.rpc.Closed += e => this.Disconnected?.Invoke(e);
        this.rpc.ProtocolError += line => this.ProtocolError?.Invoke(line);
        this.rpc.Start();
    }

    /// <summary>A <c>session/update</c> notification, in arrival order.</summary>
    public event Action<SessionUpdate>? Update;

    /// <summary>A LocalPilot chat event (<c>_localpilot/session/event</c>), in arrival order.</summary>
    public event Action<ChatEvent>? ChatEvent;

    /// <summary>The agent's output ended.</summary>
    public event Action<Exception?>? Disconnected;

    /// <summary>A line on the agent's stdout that was not JSON-RPC, or a handler that threw.</summary>
    public event Action<string>? ProtocolError;

    /// <summary>A file request from the agent (for logs and tests): method and path.</summary>
    public event Action<string, string>? FileRequest;

    public AgentInfo? Agent { get; private set; }

    public bool IsConnected => !this.rpc.IsClosed;

    public async Task<AgentInfo> InitializeAsync(string clientVersion, CancellationToken cancellationToken = default)
    {
        var result = await this.rpc.RequestAsync(AcpMethods.Initialize, new JsonObject
        {
            ["protocolVersion"] = AcpMethods.ProtocolVersion,
            ["clientCapabilities"] = new JsonObject
            {
                ["fs"] = new JsonObject { ["readTextFile"] = true, ["writeTextFile"] = true },
                ["terminal"] = false,
                // LocalPilot's chat events (context meter, usage, workers…): only sent to clients that ask.
                ["_meta"] = new JsonObject { ["localpilot"] = new JsonObject { ["events"] = true } },
            },
            ["clientInfo"] = new JsonObject { ["name"] = "localpilot-visualstudio", ["title"] = "LocalPilot for Visual Studio", ["version"] = clientVersion },
        }, cancellationToken).ConfigureAwait(false);
        this.Agent = AgentInfo.Parse(result);
        if (this.Agent.ProtocolVersion != AcpMethods.ProtocolVersion)
        {
            throw new InvalidOperationException($"The agent speaks ACP version {this.Agent.ProtocolVersion}; this extension speaks version {AcpMethods.ProtocolVersion}. Update LocalPilot.");
        }

        return this.Agent;
    }

    public async Task<SessionState> NewSessionAsync(string cwd, CancellationToken cancellationToken = default)
    {
        var result = await this.rpc.RequestAsync(AcpMethods.SessionNew, new JsonObject { ["cwd"] = cwd, ["mcpServers"] = new JsonArray() }, cancellationToken).ConfigureAwait(false);
        return SessionState.Parse(result);
    }

    /// <summary><c>session/load</c>: the agent replays the conversation as updates before this returns.</summary>
    public async Task<SessionState> LoadSessionAsync(string sessionId, string cwd, CancellationToken cancellationToken = default)
    {
        var result = await this.rpc.RequestAsync(AcpMethods.SessionLoad, new JsonObject { ["sessionId"] = sessionId, ["cwd"] = cwd, ["mcpServers"] = new JsonArray() }, cancellationToken).ConfigureAwait(false);
        return SessionState.Parse(result, sessionId);
    }

    /// <summary>Runs one turn; updates stream through <see cref="Update"/> until it returns.</summary>
    public async Task<StopReason> PromptAsync(string sessionId, IEnumerable<JsonNode> blocks, CancellationToken cancellationToken = default)
    {
        var prompt = new JsonArray();
        foreach (var b in blocks)
        {
            prompt.Add(b.DeepClone());
        }

        var result = await this.rpc.RequestAsync(AcpMethods.SessionPrompt, new JsonObject { ["sessionId"] = sessionId, ["prompt"] = prompt }, cancellationToken).ConfigureAwait(false);
        return StopReasons.Parse(Json.Str(result?["stopReason"]));
    }

    /// <summary><c>session/cancel</c> (a notification): the running prompt ends with <see cref="StopReason.Cancelled"/>.</summary>
    public Task CancelAsync(string sessionId) => this.rpc.NotifyAsync(AcpMethods.SessionCancel, new JsonObject { ["sessionId"] = sessionId });

    public Task SetModeAsync(string sessionId, string modeId, CancellationToken cancellationToken = default) =>
        this.rpc.RequestAsync(AcpMethods.SessionSetMode, new JsonObject { ["sessionId"] = sessionId, ["modeId"] = modeId }, cancellationToken);

    public Task SetModelAsync(string sessionId, string modelId, CancellationToken cancellationToken = default) =>
        this.rpc.RequestAsync(AcpMethods.SessionSetModel, new JsonObject { ["sessionId"] = sessionId, ["modelId"] = modelId }, cancellationToken);

    /// <summary>Calls one of the agent's <c>_localpilot/…</c> extension methods (settings and management).</summary>
    public Task<JsonNode?> CallExtensionAsync(string method, JsonObject? parameters = null, CancellationToken cancellationToken = default) =>
        this.rpc.RequestAsync(method, parameters ?? new JsonObject(), cancellationToken);

    /// <summary><c>_localpilot/code/plan</c>: what applying <paramref name="code"/> to a file with <paramref name="current"/> text does.</summary>
    public async Task<CodePlan> PlanCodeAsync(string? current, string code, CancellationToken cancellationToken = default)
    {
        var p = new JsonObject { ["code"] = code };
        if (current is not null)
        {
            p["current"] = current;
        }

        return CodePlan.Parse(await this.rpc.RequestAsync(AcpMethods.CodePlan, p, cancellationToken).ConfigureAwait(false));
    }

    /// <summary><c>_localpilot/session/list</c>: the folder's saved chats, newest first.</summary>
    public async Task<IReadOnlyList<SavedChat>> ListSessionsAsync(string cwd, CancellationToken cancellationToken = default)
    {
        var result = await this.rpc.RequestAsync(AcpMethods.SessionList, new JsonObject { ["cwd"] = cwd }, cancellationToken).ConfigureAwait(false);
        return Json.Items(result?["sessions"]).Select(SavedChat.Parse).Where(c => c.SessionId.Length > 0).OrderByDescending(c => c.UpdatedAt).ToList();
    }

    /// <summary><c>_localpilot/session/rename</c>.</summary>
    public Task RenameSessionAsync(string sessionId, string cwd, string title, CancellationToken cancellationToken = default) =>
        this.rpc.RequestAsync(AcpMethods.SessionRename, new JsonObject { ["sessionId"] = sessionId, ["cwd"] = cwd, ["title"] = title }, cancellationToken);

    /// <summary><c>_localpilot/session/delete</c>.</summary>
    public Task DeleteSessionAsync(string sessionId, string cwd, CancellationToken cancellationToken = default) =>
        this.rpc.RequestAsync(AcpMethods.SessionDelete, new JsonObject { ["sessionId"] = sessionId, ["cwd"] = cwd }, cancellationToken);

    /// <summary><c>_localpilot/session/steer</c>: a message for the running prompt; null when no prompt runs (send it normally).</summary>
    public async Task<string?> SteerAsync(string sessionId, string text, IReadOnlyList<string>? images = null, CancellationToken cancellationToken = default)
    {
        var p = new JsonObject { ["sessionId"] = sessionId, ["text"] = text };
        if (images is { Count: > 0 })
        {
            p["images"] = new JsonArray(images.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray());
        }

        var r = await this.rpc.RequestAsync(AcpMethods.SessionSteer, p, cancellationToken).ConfigureAwait(false);
        return Json.Bool(r?["queued"]) == true ? Json.Str(r?["id"]) : null;
    }

    /// <summary><c>_localpilot/session/unsteer</c>: withdraws a steering message the loop has not read; false when it was read.</summary>
    public async Task<bool> UnsteerAsync(string sessionId, string id, CancellationToken cancellationToken = default) =>
        Json.Bool((await this.rpc.RequestAsync(AcpMethods.SessionUnsteer, new JsonObject { ["sessionId"] = sessionId, ["id"] = id }, cancellationToken).ConfigureAwait(false))?["removed"]) == true;

    /// <summary><c>_localpilot/session/stopWorker</c>: stops one background worker of the running prompt.</summary>
    public async Task<bool> StopWorkerAsync(string sessionId, string childId, CancellationToken cancellationToken = default) =>
        Json.Bool((await this.rpc.RequestAsync(AcpMethods.SessionStopWorker, new JsonObject { ["sessionId"] = sessionId, ["childId"] = childId }, cancellationToken).ConfigureAwait(false))?["stopped"]) == true;

    /// <summary><c>_localpilot/session/turns</c>: the chat's turns and their checkpoints, oldest first.</summary>
    public async Task<IReadOnlyList<ChatTurn>> TurnsAsync(string sessionId, CancellationToken cancellationToken = default) =>
        Json.Items((await this.rpc.RequestAsync(AcpMethods.SessionTurns, new JsonObject { ["sessionId"] = sessionId }, cancellationToken).ConfigureAwait(false))?["turns"]).Select(ChatTurn.Parse).Where(t => t.Index >= 0).ToList();

    /// <summary><c>_localpilot/session/rewind</c>: restores the chat (<c>task</c>), the files (<c>workspace</c>) or <c>both</c> to before a turn.</summary>
    public async Task<RewindResult> RewindAsync(string sessionId, string cwd, int index, string type, CancellationToken cancellationToken = default) =>
        RewindResult.Parse(await this.rpc.RequestAsync(AcpMethods.SessionRewind, new JsonObject { ["sessionId"] = sessionId, ["cwd"] = cwd, ["index"] = index, ["type"] = type }, cancellationToken).ConfigureAwait(false));

    /// <summary><c>_localpilot/session/pin</c>: marks a saved chat as a favourite (pinned chats list first).</summary>
    public Task PinAsync(string sessionId, string cwd, bool pinned, CancellationToken cancellationToken = default) =>
        this.rpc.RequestAsync(AcpMethods.SessionPin, new JsonObject { ["sessionId"] = sessionId, ["cwd"] = cwd, ["pinned"] = pinned }, cancellationToken);

    /// <summary><c>_localpilot/session/export</c>: the chat as Markdown, with its title.</summary>
    public async Task<(string Title, string Markdown)> ExportAsync(string sessionId, string cwd, CancellationToken cancellationToken = default)
    {
        var r = await this.rpc.RequestAsync(AcpMethods.SessionExport, new JsonObject { ["sessionId"] = sessionId, ["cwd"] = cwd }, cancellationToken).ConfigureAwait(false);
        return (Json.Str(r?["title"]) ?? "Chat", Json.Str(r?["markdown"]) ?? string.Empty);
    }

    /// <summary><c>_localpilot/session/search</c>: chats whose title or messages contain <paramref name="query"/>.</summary>
    public async Task<IReadOnlyList<ChatSearchHit>> SearchAsync(string cwd, string query, CancellationToken cancellationToken = default) =>
        Json.Items((await this.rpc.RequestAsync(AcpMethods.SessionSearch, new JsonObject { ["cwd"] = cwd, ["query"] = query }, cancellationToken).ConfigureAwait(false))?["sessions"]).Select(ChatSearchHit.Parse).Where(h => h.SessionId.Length > 0).ToList();

    /// <summary><c>_localpilot/mentions/search</c>: the <c>@</c> menu for what is typed after <c>@</c>.</summary>
    public async Task<IReadOnlyList<MentionItem>> MentionsAsync(string cwd, string query, CancellationToken cancellationToken = default) =>
        Json.Items((await this.rpc.RequestAsync(AcpMethods.MentionsSearch, new JsonObject { ["cwd"] = cwd, ["query"] = query }, cancellationToken).ConfigureAwait(false))?["items"]).Select(MentionItem.Parse).Where(m => m.Ref.Length > 0).ToList();

    private void OnNotification(string method, JsonNode? parameters)
    {
        if (method == AcpMethods.SessionUpdate)
        {
            this.Update?.Invoke(SessionUpdate.Parse(parameters));
        }
        else if (method == AcpMethods.SessionEvent)
        {
            this.ChatEvent?.Invoke(Protocol.ChatEvent.Parse(parameters));
        }
    }

    private async Task<JsonNode?> HandleRequestAsync(string method, JsonNode? p, CancellationToken cancellationToken)
    {
        switch (method)
        {
            case AcpMethods.ReadTextFile:
            {
                string path = RequirePath(p);
                this.FileRequest?.Invoke(method, path);
                string text;
                try
                {
                    text = await this.files.ReadTextFileAsync(path, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
                {
                    throw new JsonRpcException(-32002, $"File not found: {path}");
                }

                return new JsonObject { ["content"] = Slice(text, Json.Int(p?["line"]), Json.Int(p?["limit"])) };
            }

            case AcpMethods.WriteTextFile:
            {
                string path = RequirePath(p);
                this.FileRequest?.Invoke(method, path);
                string content = Json.Str(p?["content"]) ?? throw new JsonRpcException(JsonRpcException.InvalidParams, "content is required");
                await this.files.WriteTextFileAsync(path, content, cancellationToken).ConfigureAwait(false);
                return new JsonObject();
            }

            case AcpMethods.RequestPermission:
            {
                var request = PermissionRequest.Parse(p);
                PermissionOutcome outcome;
                try
                {
                    outcome = await this.permissions(request, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    outcome = PermissionOutcome.Cancelled;
                }

                return outcome.ToJson();
            }

            default:
                throw new JsonRpcException(JsonRpcException.MethodNotFound, $"Method not found: {method}");
        }
    }

    private static string RequirePath(JsonNode? p)
    {
        string? path = Json.Str(p?["path"]);
        if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path))
        {
            throw new JsonRpcException(JsonRpcException.InvalidParams, $"An absolute path is required (got \"{path}\").");
        }

        return Path.GetFullPath(path);
    }

    /// <summary>Lines <paramref name="line"/> (1-based) .. +<paramref name="limit"/> of a text, or all of it.</summary>
    internal static string Slice(string text, int? line, int? limit)
    {
        if (line is null && limit is null)
        {
            return text;
        }

        var lines = text.Split('\n');
        int start = Math.Min(Math.Max((line ?? 1) - 1, 0), lines.Length);
        int count = Math.Min(Math.Max(limit ?? lines.Length, 0), lines.Length - start);
        return string.Join("\n", lines, start, count);
    }

    public ValueTask DisposeAsync() => this.rpc.DisposeAsync();
}
