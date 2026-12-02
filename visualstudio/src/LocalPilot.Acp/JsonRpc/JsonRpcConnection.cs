using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LocalPilot.Acp.JsonRpc;

/// <summary>A JSON-RPC error answer (from the peer, or to be sent to it).</summary>
public sealed class JsonRpcException : Exception
{
    public JsonRpcException(int code, string message, JsonNode? data = null)
        : base(message)
    {
        this.Code = code;
        this.ErrorData = data;
    }

    public int Code { get; }

    public JsonNode? ErrorData { get; }

    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;
}

/// <summary>
/// JSON-RPC 2.0 over newline-delimited JSON (ACP's stdio transport): one message per line in each direction.
/// Notifications are delivered in arrival order on the reader loop (so streamed chunks never reorder and every
/// notification sent before a response is handled before that response completes its request); incoming requests run
/// concurrently, since an ACP permission request waits for the user while the agent keeps streaming.
/// </summary>
public sealed class JsonRpcConnection : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Compact = new() { WriteIndented = false };
    private readonly TextReader reader;
    private readonly Stream output;
    private readonly SemaphoreSlim writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> pending = new();
    private readonly CancellationTokenSource stop = new();
    private long nextId;
    private Task? loop;
    private int closed;

    public JsonRpcConnection(Stream input, Stream output)
    {
        this.reader = new StreamReader(input, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 1 << 16, leaveOpen: true);
        this.output = output;
    }

    /// <summary>Answers a request from the peer: the result object (null for JSON null), or throws <see cref="JsonRpcException"/>.</summary>
    public Func<string, JsonNode?, CancellationToken, Task<JsonNode?>>? RequestHandler { get; set; }

    /// <summary>A notification from the peer, on the reader loop, in order.</summary>
    public event Action<string, JsonNode?>? NotificationReceived;

    /// <summary>The peer's output ended (or could not be read): every pending request fails with this reason.</summary>
    public event Action<Exception?>? Closed;

    /// <summary>A line that was not JSON-RPC (logged by the caller; stdout should only carry protocol messages).</summary>
    public event Action<string>? ProtocolError;

    public bool IsClosed => Volatile.Read(ref this.closed) != 0;

    public void Start()
    {
        this.loop ??= Task.Run(this.ReadLoopAsync);
    }

    /// <summary>Sends a request and waits for its result; throws <see cref="JsonRpcException"/> for an error answer.</summary>
    public async Task<JsonNode?> RequestAsync(string method, JsonNode? parameters, CancellationToken cancellationToken = default)
    {
        if (this.IsClosed)
        {
            throw new IOException("The agent is not running.");
        }

        long id = Interlocked.Increment(ref this.nextId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        this.pending[id] = tcs;
        var msg = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (parameters is not null)
        {
            msg["params"] = parameters;
        }

        using var reg = cancellationToken.Register(() =>
        {
            if (this.pending.TryRemove(id, out var t))
            {
                t.TrySetCanceled(cancellationToken);
            }
        });
        try
        {
            await this.WriteAsync(msg).ConfigureAwait(false);
        }
        catch
        {
            this.pending.TryRemove(id, out _);
            throw;
        }

        return await tcs.Task.ConfigureAwait(false);
    }

    public Task NotifyAsync(string method, JsonNode? parameters)
    {
        var msg = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (parameters is not null)
        {
            msg["params"] = parameters;
        }

        return this.WriteAsync(msg);
    }

    private async Task WriteAsync(JsonObject msg)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(msg.ToJsonString(Compact) + "\n");
        await this.writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await this.output.WriteAsync(bytes).ConfigureAwait(false);
            await this.output.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            this.writeLock.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        Exception? reason = null;
        try
        {
            while (!this.stop.IsCancellationRequested)
            {
                string? line = await this.reader.ReadLineAsync(this.stop.Token).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (line.Length > 0 && !string.IsNullOrWhiteSpace(line))
                {
                    try
                    {
                        this.Dispatch(line);
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        // A malformed message (a non-string method, an odd id) is reported, never the end of the
                        // connection: the reader loop must go on.
                        this.ProtocolError?.Invoke($"{e.Message}: {line}");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            reason = e;
        }

        this.Close(reason);
    }

    private void Close(Exception? reason)
    {
        if (Interlocked.Exchange(ref this.closed, 1) != 0)
        {
            return;
        }

        foreach (var id in this.pending.Keys)
        {
            if (this.pending.TryRemove(id, out var t))
            {
                t.TrySetException(new IOException("The agent stopped before answering.", reason));
            }
        }

        this.Closed?.Invoke(reason);
    }

    private void Dispatch(string line)
    {
        JsonObject? msg;
        try
        {
            msg = JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            msg = null;
        }

        if (msg is null)
        {
            this.ProtocolError?.Invoke(line);
            return;
        }

        msg.TryGetPropertyValue("id", out var idNode);
        string? method = msg["method"] is JsonValue mv && mv.TryGetValue(out string? m) ? m : null;
        if (method is null)
        {
            // A response to one of our requests.
            if (idNode is not null && TryGetLong(idNode, out long id) && this.pending.TryRemove(id, out var tcs))
            {
                if (msg["error"] is JsonObject err)
                {
                    int code = err["code"] is JsonValue c && c.TryGetValue(out int ci) ? ci : JsonRpcException.InternalError;
                    tcs.TrySetException(new JsonRpcException(code, err["message"]?.ToString() ?? "error", err["data"]?.DeepClone()));
                }
                else
                {
                    tcs.TrySetResult(msg["result"]?.DeepClone());
                }
            }

            return;
        }

        JsonNode? parameters = msg["params"]?.DeepClone();
        if (idNode is null)
        {
            try
            {
                this.NotificationReceived?.Invoke(method, parameters);
            }
            catch (Exception e)
            {
                this.ProtocolError?.Invoke($"{method}: {e.Message}");
            }

            return;
        }

        JsonNode requestId = idNode.DeepClone();
        _ = Task.Run(() => this.AnswerAsync(requestId, method, parameters));
    }

    private async Task AnswerAsync(JsonNode id, string method, JsonNode? parameters)
    {
        var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id };
        try
        {
            var handler = this.RequestHandler ?? throw new JsonRpcException(JsonRpcException.MethodNotFound, $"Method not found: {method}");
            reply["result"] = await handler(method, parameters, this.stop.Token).ConfigureAwait(false);
        }
        catch (JsonRpcException e)
        {
            reply["error"] = new JsonObject { ["code"] = e.Code, ["message"] = e.Message };
        }
        catch (Exception e)
        {
            reply["error"] = new JsonObject { ["code"] = JsonRpcException.InternalError, ["message"] = e.Message };
        }

        try
        {
            await this.WriteAsync(reply).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // The agent went away; nothing to answer.
        }
    }

    private static bool TryGetLong(JsonNode node, out long id)
    {
        id = 0;
        if (node is not JsonValue v)
        {
            return false;
        }

        if (v.TryGetValue(out long l))
        {
            id = l;
            return true;
        }

        return v.TryGetValue(out string? s) && long.TryParse(s, out id);
    }

    public async ValueTask DisposeAsync()
    {
        this.stop.Cancel();
        this.Close(null);
        if (this.loop is not null)
        {
            try
            {
                await this.loop.ConfigureAwait(false);
            }
            catch
            {
                // Already reported through Closed.
            }
        }

        this.stop.Dispose();
        this.writeLock.Dispose();
    }
}
