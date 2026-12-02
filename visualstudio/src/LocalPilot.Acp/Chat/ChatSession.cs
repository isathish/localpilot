using System.Text;
using LocalPilot.Acp.Protocol;

namespace LocalPilot.Acp.Chat;

/// <summary>One row of the conversation.</summary>
public abstract class ChatItem
{
    private static int nextId;

    protected ChatItem()
    {
        this.Id = Interlocked.Increment(ref nextId);
    }

    public int Id { get; }
}

public sealed class UserItem : ChatItem
{
    public UserItem(string text)
    {
        this.Text = text;
    }

    public string Text { get; internal set; }

    /// <summary>The turn this prompt started (0 for replayed and streamed user rows).</summary>
    public int Turn { get; internal set; }

    /// <summary>Sent while the agent worked (a steering message it read at its next step).</summary>
    public bool IsSteer { get; internal set; }
}

/// <summary>Streamed answer text (markdown).</summary>
public sealed class AssistantItem : ChatItem
{
    internal readonly StringBuilder Buffer = new();

    public string Text => this.Buffer.ToString();

    public bool IsStreaming { get; internal set; } = true;
}

/// <summary>The model's reasoning (shown collapsed).</summary>
public sealed class ThoughtItem : ChatItem
{
    internal readonly StringBuilder Buffer = new();

    public string Text => this.Buffer.ToString();
}

public sealed class ToolCallItem : ChatItem
{
    public ToolCallItem(string toolCallId)
    {
        this.ToolCallId = toolCallId;
    }

    public string ToolCallId { get; }

    public string Title { get; internal set; } = "Tool";

    /// <summary>read, edit, delete, move, search, execute, think, fetch or other.</summary>
    public string Kind { get; internal set; } = "other";

    /// <summary>pending, in_progress, completed or failed (awaiting approval while a permission request is open).</summary>
    public string Status { get; internal set; } = "pending";

    public string? Output { get; internal set; }

    public IReadOnlyList<string> Locations { get; internal set; } = Array.Empty<string>();

    /// <summary>The command line of a <c>run_command</c> call (from its input), for Re-run; null for other tools.</summary>
    public string? Command { get; internal set; }

    /// <summary>Exit code, duration and a test run's counts, once the call finished (LocalPilot's <c>_meta</c>).</summary>
    public ToolDetails? Details { get; internal set; }
}

public enum PermissionState
{
    Pending,
    Answered,
    Cancelled,
}

/// <summary>An approval card: the agent waits until the user picks an option (or the turn is stopped).</summary>
public sealed class PermissionItem : ChatItem
{
    internal readonly TaskCompletionSource<PermissionOutcome> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public PermissionItem(PermissionRequest request)
    {
        this.Request = request;
    }

    public PermissionRequest Request { get; }

    public PermissionState State { get; internal set; } = PermissionState.Pending;

    /// <summary>The chosen option's name (after an answer).</summary>
    public string? Choice { get; internal set; }
}

/// <summary>A status line in the conversation (stopped, errors, the agent restarted).</summary>
public sealed class NoticeItem : ChatItem
{
    public NoticeItem(string text, bool isError)
    {
        this.Text = text;
        this.IsError = isError;
    }

    public string Text { get; internal set; }

    public bool IsError { get; internal set; }

    /// <summary>A row updated in place by later events with the same key (a self-healing card); null for one-off notes.</summary>
    public string? Key { get; init; }

    /// <summary>Retry (re-sending the last prompt) fits this row: the turn failed, not some other action.</summary>
    public bool CanRetry { get; init; }
}

/// <summary>
/// The state of one ACP session as the chat shows it: the conversation rows built from <c>session/update</c>
/// notifications, the plan, the mode and model, whether a turn runs, and open permission requests. Pure state: no I/O,
/// no UI. Thread-safe; events are raised in order under a lock, so handlers must only queue work.
/// </summary>
public sealed partial class ChatSession
{
    private readonly object gate = new();
    private readonly List<ChatItem> items = new();
    private readonly Dictionary<string, ToolCallItem> calls = new();
    private IReadOnlyList<PlanEntry> plan = Array.Empty<PlanEntry>();
    private int turn;

    // By session: an available_commands_update can arrive before the session/new answer that names the session.
    private readonly Dictionary<string, IReadOnlyList<SlashCommand>> commands = new(StringComparer.Ordinal);

    public event Action<ChatItem>? ItemAdded;

    public event Action<ChatItem>? ItemChanged;

    /// <summary>The conversation was cleared (a new chat).</summary>
    public event Action? Cleared;

    public event Action<IReadOnlyList<PlanEntry>>? PlanChanged;

    /// <summary>Busy, mode, model, modes or models changed.</summary>
    public event Action? StateChanged;

    public string? SessionId { get; private set; }

    public IReadOnlyList<SessionMode> Modes { get; private set; } = Array.Empty<SessionMode>();

    public IReadOnlyList<ModelChoice> Models { get; private set; } = Array.Empty<ModelChoice>();

    public string? CurrentModeId { get; private set; }

    public string? CurrentModelId { get; private set; }

    public bool IsBusy { get; private set; }

    /// <summary>The current session's slash commands (empty until the agent advertises them).</summary>
    public IReadOnlyList<SlashCommand> Commands
    {
        get
        {
            lock (this.gate)
            {
                return this.SessionId is { } id && this.commands.TryGetValue(id, out var list) ? list : Array.Empty<SlashCommand>();
            }
        }
    }

    /// <summary>The slash commands changed.</summary>
    public event Action? CommandsChanged;

    public IReadOnlyList<PlanEntry> Plan
    {
        get
        {
            lock (this.gate)
            {
                return this.plan;
            }
        }
    }

    public IReadOnlyList<ChatItem> Items
    {
        get
        {
            lock (this.gate)
            {
                return this.items.ToList();
            }
        }
    }

    /// <summary>Starts over with a new (or loaded) session: rows, plan and open requests are dropped.</summary>
    public void Reset(SessionState state)
    {
        lock (this.gate)
        {
            this.CancelPendingLocked();
            this.turn++;
            this.items.Clear();
            this.calls.Clear();
            this.plan = Array.Empty<PlanEntry>();
            this.ResetExtrasLocked();
            this.SessionId = state.SessionId;
            this.Modes = state.Modes;
            this.Models = state.Models;
            this.CurrentModeId = state.CurrentModeId;
            this.CurrentModelId = state.CurrentModelId;
            this.IsBusy = false;
            this.Cleared?.Invoke();
            this.CommandsChanged?.Invoke();
            this.PlanChanged?.Invoke(this.plan);
            this.StateChanged?.Invoke();
        }
    }

    /// <summary>
    /// Takes a loaded session's modes and models without clearing the rows (<c>session/load</c> replays the conversation
    /// before it returns its state).
    /// </summary>
    public void SetState(SessionState state)
    {
        lock (this.gate)
        {
            this.Modes = state.Modes;
            this.Models = state.Models;
            this.CurrentModeId = state.CurrentModeId ?? this.CurrentModeId;
            this.CurrentModelId = state.CurrentModelId ?? this.CurrentModelId;
            this.StateChanged?.Invoke();
        }
    }

    /// <summary>The user sent a prompt: their row is added and the turn runs.</summary>
    public UserItem BeginTurn(string text)
    {
        lock (this.gate)
        {
            if (this.IsBusy)
            {
                throw new InvalidOperationException("A prompt is already running; stop it first.");
            }

            var item = new UserItem(text) { Turn = ++this.turn };
            this.AddLocked(item);
            this.BeginTurnExtrasLocked();
            this.IsBusy = true;
            this.StateChanged?.Invoke();
            return item;
        }
    }

    /// <summary>The prompt request returned: streaming rows are closed and the reason is noted when it is not a normal end.</summary>
    public void EndTurn(StopReason reason) => this.EndTurn(reason, turn: null);

    /// <summary>
    /// Ends the turn <paramref name="turn"/> (from <see cref="UserItem.Turn"/>); ignored when that turn is over or the
    /// chat was reset since (a prompt of an earlier chat answering late must not end, or add a row to, this one).
    /// </summary>
    public void EndTurn(StopReason reason, int? turn)
    {
        lock (this.gate)
        {
            if (turn is not null && (turn != this.turn || !this.IsBusy))
            {
                return;
            }

            this.FinishStreamingLocked();
            this.CancelPendingLocked();
            string? note = reason switch
            {
                StopReason.Cancelled => "Stopped.",
                StopReason.MaxTurnRequests => "Stopped: the agent reached its step limit for this turn. Send \"continue\" to go on.",
                StopReason.MaxTokens => "Stopped: the model reached its output limit.",
                StopReason.Refusal => "The model refused this request.",
                _ => null,
            };
            if (note is not null)
            {
                this.AddLocked(new NoticeItem(note, isError: reason is StopReason.Refusal));
            }

            this.IsBusy = false;
            this.StateChanged?.Invoke();
        }
    }

    /// <summary>The turn failed (the agent went away, or the request was refused).</summary>
    public void FailTurn(string message) => this.FailTurn(message, turn: null);

    /// <summary>Fails the turn <paramref name="turn"/>; ignored when that turn is over or the chat was reset since.</summary>
    public void FailTurn(string message, int? turn)
    {
        lock (this.gate)
        {
            if (turn is not null && (turn != this.turn || !this.IsBusy))
            {
                return;
            }

            this.FinishStreamingLocked();
            this.CancelPendingLocked();
            this.AddLocked(new NoticeItem(message, isError: true) { CanRetry = true });
            if (this.IsBusy)
            {
                this.IsBusy = false;
                this.StateChanged?.Invoke();
            }
        }
    }

    /// <summary>Adds a status line; <paramref name="canRetry"/> offers Retry (re-send the last prompt), only for a prompt that could not run.</summary>
    public void AddNotice(string text, bool isError = false, bool canRetry = false)
    {
        lock (this.gate)
        {
            this.AddLocked(new NoticeItem(text, isError) { CanRetry = canRetry });
        }
    }

    public void SetMode(string modeId)
    {
        lock (this.gate)
        {
            this.CurrentModeId = modeId;
            this.StateChanged?.Invoke();
        }
    }

    public void SetModel(string modelId)
    {
        lock (this.gate)
        {
            this.CurrentModelId = modelId;
            this.StateChanged?.Invoke();
        }
    }

    /// <summary>Applies a <c>session/update</c> (updates of other sessions are ignored).</summary>
    public void Apply(SessionUpdate update)
    {
        lock (this.gate)
        {
            if (update is AvailableCommandsUpdated ac)
            {
                this.commands[ac.SessionId] = ac.Commands;
                if (ac.SessionId == this.SessionId || this.SessionId is null)
                {
                    this.CommandsChanged?.Invoke();
                }

                return;
            }

            if (this.SessionId is not null && update.SessionId.Length > 0 && update.SessionId != this.SessionId)
            {
                return;
            }

            switch (update)
            {
                case AgentMessageChunk m:
                    if (this.items.LastOrDefault() is AssistantItem a && a.IsStreaming)
                    {
                        a.Buffer.Append(m.Text);
                        this.ItemChanged?.Invoke(a);
                    }
                    else
                    {
                        var item = new AssistantItem();
                        item.Buffer.Append(m.Text);
                        item.IsStreaming = this.IsBusy;
                        this.AddLocked(item);
                    }

                    break;
                case AgentThoughtChunk t:
                    if (this.items.LastOrDefault() is ThoughtItem th)
                    {
                        th.Buffer.Append(t.Text);
                        this.ItemChanged?.Invoke(th);
                    }
                    else
                    {
                        var item = new ThoughtItem();
                        item.Buffer.Append(t.Text);
                        this.AddLocked(item);
                    }

                    break;
                case UserMessageChunk u:
                    if (this.items.LastOrDefault() is UserItem last && !this.IsBusy)
                    {
                        last.Text += u.Text;
                        this.ItemChanged?.Invoke(last);
                    }
                    else
                    {
                        this.AddLocked(new UserItem(u.Text));
                    }

                    break;
                case ToolCallStarted s:
                {
                    this.FinishStreamingLocked();
                    if (!this.calls.TryGetValue(s.Call.ToolCallId, out var call))
                    {
                        call = new ToolCallItem(s.Call.ToolCallId);
                        this.calls[call.ToolCallId] = call;
                        Merge(call, s.Call);
                        this.AddLocked(call);
                    }
                    else
                    {
                        Merge(call, s.Call);
                        this.ItemChanged?.Invoke(call);
                    }

                    break;
                }

                case ToolCallUpdated c:
                {
                    if (this.calls.TryGetValue(c.Call.ToolCallId, out var call))
                    {
                        Merge(call, c.Call);
                        this.ItemChanged?.Invoke(call);
                    }

                    break;
                }

                case PlanUpdated p:
                    this.plan = p.Entries;
                    this.PlanChanged?.Invoke(this.plan);
                    break;
                case CurrentModeChanged mode:
                    this.CurrentModeId = mode.ModeId;
                    this.StateChanged?.Invoke();
                    break;
                case ConfigOptionsUpdated cfg:
                    this.CurrentModeId = cfg.ModeId ?? this.CurrentModeId;
                    this.CurrentModelId = cfg.ModelId ?? this.CurrentModelId;
                    this.StateChanged?.Invoke();
                    break;
            }
        }
    }

    /// <summary>Shows an approval card and waits for the user (cancelled when the turn stops or the token fires).</summary>
    public async Task<PermissionOutcome> RequestPermissionAsync(PermissionRequest request, CancellationToken cancellationToken)
    {
        PermissionItem item;
        lock (this.gate)
        {
            this.FinishStreamingLocked();
            item = new PermissionItem(request);
            this.AddLocked(item);
        }

        using var reg = cancellationToken.Register(() => this.Settle(item, PermissionOutcome.Cancelled, null));
        return await item.Answer.Task.ConfigureAwait(false);
    }

    /// <summary>The user picked an option on an approval card; false when the card is no longer open.</summary>
    public bool Respond(int itemId, string optionId)
    {
        PermissionItem? item;
        lock (this.gate)
        {
            item = this.items.OfType<PermissionItem>().FirstOrDefault(p => p.Id == itemId);
        }

        var option = item?.Request.Options.FirstOrDefault(o => o.OptionId == optionId);
        return item is not null && option is not null && this.Settle(item, PermissionOutcome.Selected(optionId), option.Name);
    }

    /// <summary>The open approval cards (normally at most one).</summary>
    public IReadOnlyList<PermissionItem> PendingPermissions
    {
        get
        {
            lock (this.gate)
            {
                return this.items.OfType<PermissionItem>().Where(p => p.State == PermissionState.Pending).ToList();
            }
        }
    }

    /// <summary>Answers every open approval card with "cancelled" (the user pressed Stop).</summary>
    public void CancelPendingPermissions()
    {
        lock (this.gate)
        {
            this.CancelPendingLocked();
        }
    }

    private bool Settle(PermissionItem item, PermissionOutcome outcome, string? choice)
    {
        lock (this.gate)
        {
            if (item.State != PermissionState.Pending)
            {
                return false;
            }

            item.State = outcome.OptionId is null ? PermissionState.Cancelled : PermissionState.Answered;
            item.Choice = choice;
            this.ItemChanged?.Invoke(item);
        }

        item.Answer.TrySetResult(outcome);
        return true;
    }

    private void CancelPendingLocked()
    {
        foreach (var p in this.items.OfType<PermissionItem>().Where(p => p.State == PermissionState.Pending).ToList())
        {
            p.State = PermissionState.Cancelled;
            this.ItemChanged?.Invoke(p);
            p.Answer.TrySetResult(PermissionOutcome.Cancelled);
        }
    }

    private void FinishStreamingLocked()
    {
        if (this.items.LastOrDefault() is AssistantItem a && a.IsStreaming)
        {
            a.IsStreaming = false;
            this.ItemChanged?.Invoke(a);
        }
    }

    private void AddLocked(ChatItem item)
    {
        this.items.Add(item);
        this.ItemAdded?.Invoke(item);
    }

    private static void Merge(ToolCallItem call, ToolCallInfo info)
    {
        if (info.Title is not null)
        {
            call.Title = info.Title;
        }

        if (info.Kind is not null)
        {
            call.Kind = info.Kind;
        }

        if (info.Status is not null)
        {
            call.Status = info.Status;
        }

        if (info.Content is not null)
        {
            call.Output = info.Content;
        }

        if (info.Locations.Count > 0)
        {
            call.Locations = info.Locations;
        }

        if (info.Details is not null)
        {
            call.Details = info.Details;
        }

        if (info.RawInput?["command"] is System.Text.Json.Nodes.JsonValue cmd && cmd.TryGetValue(out string? line) && !string.IsNullOrWhiteSpace(line))
        {
            call.Command = line;
        }
    }
}
