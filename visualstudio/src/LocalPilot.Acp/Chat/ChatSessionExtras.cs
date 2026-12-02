using System.Text.Json.Nodes;
using LocalPilot.Acp.Protocol;

namespace LocalPilot.Acp.Chat;

/// <summary>The line under an answer: tokens, cost, time and model of the turn.</summary>
public sealed class UsageItem : ChatItem
{
    public UsageItem(string text)
    {
        this.Text = text;
    }

    public string Text { get; }
}

/// <summary>Plan mode's "Prepared plan" card: the plan's title, summary and steps, with Build (switch to Agent and run it).</summary>
public sealed class PlanCardItem : ChatItem
{
    public PlanCardItem(string title, string summary, string file, IReadOnlyList<string> steps)
    {
        this.Title = title;
        this.Summary = summary;
        this.File = file;
        this.Steps = steps;
    }

    public string Title { get; }

    public string Summary { get; }

    /// <summary>The saved plan file (absolute; empty when it could not be written).</summary>
    public string File { get; }

    public IReadOnlyList<string> Steps { get; }

    /// <summary>Build was pressed (the card keeps showing, without the button).</summary>
    public bool Built { get; internal set; }
}

/// <summary>A background worker of the running prompt (Multitask, parallel subagents): one lane each.</summary>
public sealed class WorkerLane
{
    public WorkerLane(string childId)
    {
        this.ChildId = childId;
    }

    public string ChildId { get; }

    public string Agent { get; internal set; } = "worker";

    public string Label { get; internal set; } = string.Empty;

    /// <summary>running, done, failed or stopped.</summary>
    public string Status { get; internal set; } = "running";

    /// <summary>What it is doing now ("Reading src/a.ts").</summary>
    public string Activity { get; internal set; } = string.Empty;

    public string? Error { get; internal set; }

    public string? Model { get; internal set; }

    public bool IsRunning => this.Status == "running";
}

public enum QueuedKind
{
    /// <summary>Given to the running prompt (<c>_localpilot/session/steer</c>): read at its next step.</summary>
    Steer,

    /// <summary>Sent as the next prompt when the running one ends.</summary>
    After,
}

/// <summary>A message typed while the agent works, waiting to be read or sent.</summary>
public sealed record QueuedMessage(string Id, QueuedKind Kind, string Text, string Display, IReadOnlyList<JsonNode> Context);

public sealed partial class ChatSession
{
    private readonly List<WorkerLane> workers = new();
    private readonly List<QueuedMessage> queue = new();
    private readonly Dictionary<string, NoticeItem> keyed = new(StringComparer.Ordinal);
    private int queueSeq;

    /// <summary>The background workers changed (one started, reported progress or ended).</summary>
    public event Action? WorkersChanged;

    /// <summary>Messages were queued, read or withdrawn.</summary>
    public event Action? QueueChanged;

    /// <summary>The context meter or the chat's usage totals changed.</summary>
    public event Action? MetricsChanged;

    /// <summary>Tokens in the prompt as last measured (0 until the first request).</summary>
    public int ContextUsed { get; private set; }

    /// <summary>The model's context window (0 when unknown).</summary>
    public int ContextWindow { get; private set; }

    /// <summary>The chat's cost so far in US dollars (null when nothing is priced).</summary>
    public double? TotalCostUsd { get; private set; }

    public int TotalTokens { get; private set; }

    public IReadOnlyList<WorkerLane> Workers
    {
        get
        {
            lock (this.gate)
            {
                return this.workers.ToList();
            }
        }
    }

    public IReadOnlyList<QueuedMessage> Queue
    {
        get
        {
            lock (this.gate)
            {
                return this.queue.ToList();
            }
        }
    }

    /// <summary>A new id for a message queued on this side (steering ids come from the agent).</summary>
    public string NextQueueId()
    {
        lock (this.gate)
        {
            return $"after-{++this.queueSeq}";
        }
    }

    public void Enqueue(QueuedMessage message)
    {
        lock (this.gate)
        {
            this.queue.Add(message);
            this.QueueChanged?.Invoke();
        }
    }

    /// <summary>Takes a queued message off the list (withdrawn by the user); null when it is gone (already read).</summary>
    public QueuedMessage? RemoveQueued(string id)
    {
        lock (this.gate)
        {
            var m = this.queue.FirstOrDefault(q => q.Id == id);
            if (m is not null)
            {
                this.queue.Remove(m);
                this.QueueChanged?.Invoke();
            }

            return m;
        }
    }

    /// <summary>The oldest message waiting for the next turn, taken off the list; null when there is none.</summary>
    public QueuedMessage? DequeueAfter()
    {
        lock (this.gate)
        {
            var m = this.queue.FirstOrDefault(q => q.Kind == QueuedKind.After);
            if (m is not null)
            {
                this.queue.Remove(m);
                this.QueueChanged?.Invoke();
            }

            return m;
        }
    }

    /// <summary>Every queued message, taken off the list (Stop gives them back to the composer).</summary>
    public IReadOnlyList<QueuedMessage> TakeQueue()
    {
        lock (this.gate)
        {
            var all = this.queue.ToList();
            if (all.Count > 0)
            {
                this.queue.Clear();
                this.QueueChanged?.Invoke();
            }

            return all;
        }
    }

    /// <summary>Applies a LocalPilot chat event (events of other sessions are ignored).</summary>
    public void Apply(ChatEvent e)
    {
        lock (this.gate)
        {
            if (this.SessionId is not null && e.SessionId.Length > 0 && e.SessionId != this.SessionId)
            {
                return;
            }

            switch (e)
            {
                case ContextEvent c:
                    this.ContextUsed = c.Used;
                    this.ContextWindow = c.Window > 0 ? c.Window : this.ContextWindow;
                    this.MetricsChanged?.Invoke();
                    break;
                case UsageEvent u:
                    this.FinishStreamingLocked();
                    this.AddLocked(new UsageItem(u.Summary));
                    this.TotalCostUsd = u.TotalCostUsd ?? this.TotalCostUsd;
                    this.TotalTokens = u.TotalTokens ?? this.TotalTokens;
                    this.ContextUsed = u.ContextTokens ?? this.ContextUsed;
                    this.MetricsChanged?.Invoke();
                    break;
                case WorkerEvent w when w.ChildId.Length > 0:
                {
                    var lane = this.workers.FirstOrDefault(x => x.ChildId == w.ChildId);
                    if (lane is null)
                    {
                        lane = new WorkerLane(w.ChildId);
                        this.workers.Add(lane);
                    }

                    lane.Agent = w.Agent ?? lane.Agent;
                    lane.Label = string.IsNullOrEmpty(w.Label) ? lane.Label : w.Label!;
                    lane.Status = w.Status ?? lane.Status;
                    lane.Activity = w.Activity ?? (lane.IsRunning ? lane.Activity : string.Empty);
                    lane.Error = w.Error ?? lane.Error;
                    lane.Model = w.Model ?? lane.Model;
                    this.WorkersChanged?.Invoke();
                    break;
                }

                case PlanReadyEvent p:
                    this.FinishStreamingLocked();
                    this.AddLocked(new PlanCardItem(p.Title, p.Summary, p.File, p.Steps));
                    break;
                case SteerDeliveredEvent s:
                {
                    var read = this.queue.Where(q => q.Kind == QueuedKind.Steer && s.Ids.Contains(q.Id)).ToList();
                    foreach (var q in read)
                    {
                        this.queue.Remove(q);
                        this.FinishStreamingLocked();
                        this.AddLocked(new UserItem(q.Display) { IsSteer = true });
                    }

                    if (read.Count > 0)
                    {
                        this.QueueChanged?.Invoke();
                    }

                    break;
                }

                case SteerLeftoverEvent l when l.Texts.Count > 0:
                {
                    // The turn ended before reading them: they lead the queue, so they go out as the next prompt.
                    this.queue.RemoveAll(q => q.Kind == QueuedKind.Steer);
                    string text = string.Join("\n\n", l.Texts);
                    this.queue.Insert(0, new QueuedMessage($"after-{++this.queueSeq}", QueuedKind.After, text, text, Array.Empty<JsonNode>()));
                    this.QueueChanged?.Invoke();
                    break;
                }

                case RecoveryEvent r:
                    if (this.keyed.TryGetValue(r.Id, out var card) && this.items.Contains(card))
                    {
                        card.Text = r.Text;
                        card.IsError = r.IsError;
                        this.ItemChanged?.Invoke(card);
                    }
                    else
                    {
                        card = new NoticeItem(r.Text, r.IsError) { Key = r.Id };
                        this.keyed[r.Id] = card;
                        this.AddLocked(card);
                    }

                    break;
                case NoteEvent n:
                    this.FinishStreamingLocked();
                    this.AddLocked(new NoticeItem(n.Text, n.IsError));
                    break;
            }
        }
    }

    /// <summary>Build on a plan card: marks it built (the button goes away).</summary>
    public void MarkBuilt(int itemId)
    {
        lock (this.gate)
        {
            if (this.items.OfType<PlanCardItem>().FirstOrDefault(p => p.Id == itemId) is { } card)
            {
                card.Built = true;
                this.ItemChanged?.Invoke(card);
            }
        }
    }

    private void ResetExtrasLocked()
    {
        this.workers.Clear();
        this.queue.Clear();
        this.keyed.Clear();
        this.ContextUsed = 0;
        this.ContextWindow = 0;
        this.TotalCostUsd = null;
        this.TotalTokens = 0;
        this.WorkersChanged?.Invoke();
        this.QueueChanged?.Invoke();
        this.MetricsChanged?.Invoke();
    }

    /// <summary>A new prompt: the last turn's finished workers make room for this one's.</summary>
    private void BeginTurnExtrasLocked()
    {
        if (this.workers.Count > 0)
        {
            this.workers.Clear();
            this.WorkersChanged?.Invoke();
        }
    }
}
