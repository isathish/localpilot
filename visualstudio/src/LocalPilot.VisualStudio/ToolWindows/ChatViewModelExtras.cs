using System.Globalization;
using System.Runtime.Serialization;
using LocalPilot.Acp.Chat;
using LocalPilot.Acp.Hosting;
using LocalPilot.Acp.Protocol;
using Microsoft.VisualStudio.Extensibility.UI;

namespace LocalPilot.VisualStudio.ToolWindows;

/// <summary>
/// The chat's parity features with VS Code: the context meter and usage, background workers, the message queue
/// (steering and "after this turn"), the <c>@</c> menu, images, checkpoints, the task list's progress, and chat search,
/// favourites and export.
/// </summary>
internal sealed partial class ChatViewModel
{
    private string contextText = string.Empty;
    private double contextPercent;
    private string contextTooltip = string.Empty;
    private string usageText = string.Empty;
    private string workersTitle = string.Empty;
    private string planTitle = "Tasks";
    private bool showMentionMenu;
    private int mentionIndex = -1;
    private int mentionStart = -1;
    private int mentionVersion;
    private string? mentionDismissedFor;
    private bool showCheckpoints;
    private bool canRewind;
    private string checkpointsNote = string.Empty;
    private string threadFilter = string.Empty;
    private bool canQueue;

    /// <summary>"Context 42%": how full the model's window is (empty until the first request).</summary>
    [DataMember]
    public string ContextText
    {
        get => this.contextText;
        private set => this.SetProperty(ref this.contextText, value);
    }

    /// <summary>The meter's fill, 0 to 100.</summary>
    [DataMember]
    public double ContextPercent
    {
        get => this.contextPercent;
        private set => this.SetProperty(ref this.contextPercent, value);
    }

    [DataMember]
    public string ContextTooltip
    {
        get => this.contextTooltip;
        private set => this.SetProperty(ref this.contextTooltip, value);
    }

    /// <summary>The chat's tokens and cost so far ("12.3k tokens · $0.02"); empty before the first turn.</summary>
    [DataMember]
    public string UsageText
    {
        get => this.usageText;
        private set => this.SetProperty(ref this.usageText, value);
    }

    /// <summary>The background workers of the running (or last) turn.</summary>
    [DataMember]
    public ObservableList<WorkerViewModel> Workers { get; } = new();

    /// <summary>"Workers · 2 running, 1 done".</summary>
    [DataMember]
    public string WorkersTitle
    {
        get => this.workersTitle;
        private set => this.SetProperty(ref this.workersTitle, value);
    }

    /// <summary>"Tasks · 2 of 5 done" over the agent's checklist.</summary>
    [DataMember]
    public string PlanTitle
    {
        get => this.planTitle;
        private set => this.SetProperty(ref this.planTitle, value);
    }

    /// <summary>Messages typed while LocalPilot works.</summary>
    [DataMember]
    public ObservableList<QueuedViewModel> Queue { get; } = new();

    /// <summary>The agent takes messages while it works (steering or after the turn).</summary>
    [DataMember]
    public bool CanQueue
    {
        get => this.canQueue;
        private set => this.SetProperty(ref this.canQueue, value);
    }

    [DataMember]
    public ObservableList<MentionViewModel> MentionMatches { get; } = new();

    [DataMember]
    public bool ShowMentionMenu
    {
        get => this.showMentionMenu;
        private set => this.SetProperty(ref this.showMentionMenu, value);
    }

    [DataMember]
    public bool ShowCheckpoints
    {
        get => this.showCheckpoints;
        private set => this.SetProperty(ref this.showCheckpoints, value);
    }

    /// <summary>The agent can list and restore checkpoints (<c>_localpilot/session/turns</c>).</summary>
    [DataMember]
    public bool CanRewind
    {
        get => this.canRewind;
        private set => this.SetProperty(ref this.canRewind, value);
    }

    [DataMember]
    public ObservableList<CheckpointViewModel> Checkpoints { get; } = new();

    /// <summary>Under the checkpoint list: none yet, or what the last restore did.</summary>
    [DataMember]
    public string CheckpointsNote
    {
        get => this.checkpointsNote;
        private set => this.SetProperty(ref this.checkpointsNote, value);
    }

    /// <summary>The Chats list's search box: titles here, and messages too when the agent can search them.</summary>
    [DataMember]
    public string ThreadFilter
    {
        get => this.threadFilter;
        set
        {
            if (this.SetProperty(ref this.threadFilter, value ?? string.Empty))
            {
                this.RefreshThreads();
            }
        }
    }

    [DataMember]
    public IAsyncCommand CompactCommand { get; private set; } = null!;

    [DataMember]
    public IAsyncCommand AddImageCommand { get; private set; } = null!;

    [DataMember]
    public IAsyncCommand PasteImageCommand { get; private set; } = null!;

    /// <summary>Alt+Enter: send the message after this turn instead of into it.</summary>
    [DataMember]
    public IAsyncCommand QueueCommand { get; private set; } = null!;

    [DataMember]
    public IAsyncCommand ToggleCheckpointsCommand { get; private set; } = null!;

    [DataMember]
    public IAsyncCommand ClearThreadFilterCommand { get; private set; } = null!;

    private void InitExtras()
    {
        this.CompactCommand = this.Guarded("Compact", (_, ct) => this.SendTextAsync("/compact", ct));
        this.AddImageCommand = this.Guarded("Add images", (_, ct) => this.service.PickImagesAsync(ct));
        this.PasteImageCommand = this.Guarded("Paste image", (_, ct) => this.service.PasteImageAsync(ct));
        this.QueueCommand = this.Guarded("Send after this turn", (p, ct) => this.SendAsync(p as string, ct, fromComposer: true, afterTurn: true));
        this.ToggleCheckpointsCommand = new AsyncCommand((_, _) => this.OnUiAsync(() =>
        {
            this.ShowCheckpoints = !this.ShowCheckpoints;
            if (this.ShowCheckpoints)
            {
                this.ShowThreads = false;
                this.RefreshCheckpoints();
            }
        }));
        this.ClearThreadFilterCommand = new AsyncCommand((_, _) => this.OnUiAsync(() => this.ThreadFilter = string.Empty));
    }

    private void AttachExtras(AgentHost host)
    {
        var chat = host.Chat;
        chat.MetricsChanged += () => this.Post(() => this.SyncMetrics(chat));
        chat.WorkersChanged += () => this.Post(() => this.SyncWorkers(chat));
        chat.QueueChanged += () => this.Post(() => this.SyncQueue(chat));
        host.QueueReturned += back => this.Post(() => this.RestoreDraft(string.Join("\n\n", back.Select(m => m.Text))));
        // The checkpoint list follows the chat: a new or reopened chat, and every finished turn.
        chat.Cleared += () => this.Post(() => this.Checkpoints.Clear());
        chat.StateChanged += () => this.Post(() =>
        {
            if (this.ShowCheckpoints && !chat.IsBusy)
            {
                this.RefreshCheckpoints();
            }
        });
    }

    /// <summary>An image (picked or pasted) for the next message.</summary>
    public void AddImage(string label, string mimeType, string base64) => this.Post(() =>
    {
        AttachmentViewModel? vm = null;
        vm = new AttachmentViewModel(label, mimeType, base64, new AsyncCommand((_, _) => this.OnUiAsync(() =>
        {
            this.Attachments.Remove(vm!);
            this.UpdateComposer();
        })), isImage: true);
        this.Attachments.Add(vm);
        this.UpdateComposer();
    });

    /// <summary>Puts text back into the box (a queued message withdrawn, a stopped turn's queue, a rewound prompt).</summary>
    public void RestoreDraft(string text) => this.Post(() =>
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        this.Prompt = this.Prompt.Trim().Length == 0 ? text : $"{this.Prompt.TrimEnd()}\n\n{text}";
    });

    private void SyncMetrics(ChatSession chat)
    {
        int used = chat.ContextUsed;
        int window = chat.ContextWindow;
        if (used > 0 && window > 0)
        {
            double pct = Math.Min(100, used * 100.0 / window);
            this.ContextPercent = pct;
            this.ContextText = $"Context {pct.ToString("0", CultureInfo.InvariantCulture)}%";
            this.ContextTooltip = $"{ChatEvent.Tokens(used)} of {ChatEvent.Tokens(window)} tokens in the model's context window. Compact summarizes older messages to free it.";
        }
        else
        {
            this.ContextPercent = 0;
            this.ContextText = string.Empty;
            this.ContextTooltip = string.Empty;
        }

        var parts = new List<string>();
        if (chat.TotalTokens > 0)
        {
            parts.Add($"{ChatEvent.Tokens(chat.TotalTokens)} tokens");
        }

        if (chat.TotalCostUsd is double cost)
        {
            parts.Add(ChatEvent.Usd(cost));
        }

        this.UsageText = parts.Count == 0 ? string.Empty : $"This chat: {string.Join(" · ", parts)}";
    }

    private void SyncWorkers(ChatSession chat)
    {
        var lanes = chat.Workers;
        this.Workers.Clear();
        foreach (var lane in lanes)
        {
            string id = lane.ChildId;
            this.Workers.Add(new WorkerViewModel(lane, this.Guarded("Stop the worker", (_, ct) => this.service.StopWorkerAsync(id, ct))));
        }

        int running = lanes.Count(l => l.IsRunning);
        int done = lanes.Count(l => l.Status == "done");
        int other = lanes.Count - running - done;
        var parts = new List<string>();
        if (running > 0)
        {
            parts.Add($"{running} running");
        }

        if (done > 0)
        {
            parts.Add($"{done} done");
        }

        if (other > 0)
        {
            parts.Add($"{other} stopped or failed");
        }

        this.WorkersTitle = lanes.Count == 0 ? string.Empty : $"Workers · {string.Join(", ", parts)}";
    }

    private void SyncQueue(ChatSession chat)
    {
        this.Queue.Clear();
        foreach (var m in chat.Queue)
        {
            string id = m.Id;
            this.Queue.Add(new QueuedViewModel(
                m,
                this.Guarded("Remove the queued message", (_, ct) => this.service.RemoveQueuedAsync(id, edit: false, ct)),
                this.Guarded("Edit the queued message", (_, ct) => this.service.RemoveQueuedAsync(id, edit: true, ct))));
        }
    }

    private void SyncPlanTitle()
    {
        int total = this.Plan.Count;
        int done = this.Plan.Count(p => p.Status == "completed");
        this.PlanTitle = total == 0 ? "Tasks" : $"Tasks · {done} of {total} done";
    }

    private void SyncCapabilities()
    {
        this.CanQueue = this.service.SupportsAgentMethod(AcpMethods.SessionSteer);
        this.CanRewind = this.service.SupportsAgentMethod(AcpMethods.SessionTurns);
    }

    /// <summary>Reloads the checkpoint list (newest first).</summary>
    public void RefreshCheckpoints() => _ = Task.Run(async () =>
    {
        IReadOnlyList<ChatTurn> turns;
        try
        {
            turns = await this.service.TurnsAsync(CancellationToken.None);
        }
        catch (Exception e)
        {
            this.Post(() => this.CheckpointsNote = $"Could not list the checkpoints: {e.Message}");
            return;
        }

        this.Post(() =>
        {
            this.Checkpoints.Clear();
            foreach (var t in turns.Reverse())
            {
                int index = t.Index;
                string prompt = t.Prompt;
                this.Checkpoints.Add(new CheckpointViewModel(
                    t,
                    this.Guarded("Restore the checkpoint", (_, ct) => this.service.RestoreCheckpointAsync(index, "both", prompt, ct)),
                    this.Guarded("Restore the files", (_, ct) => this.service.RestoreCheckpointAsync(index, "workspace", prompt, ct)),
                    this.Guarded("Rewind the chat", (_, ct) => this.service.RestoreCheckpointAsync(index, "task", prompt, ct))));
            }

            this.CheckpointsNote = turns.Count == 0 ? "No turns yet. Each message you send is a checkpoint you can come back to." : string.Empty;
        });
    });

    /// <summary>A restore finished: the note says what it did; the list is reloaded.</summary>
    public void CheckpointRestored(string message) => this.Post(() =>
    {
        this.CheckpointsNote = message;
        this.RefreshCheckpoints();
    });

    /// <summary>Refilters the <c>@</c> menu from the prompt (a lone <c>@word</c> at its end opens it).</summary>
    private void UpdateMention()
    {
        if (this.mentionDismissedFor is not null && this.mentionDismissedFor != this.Prompt)
        {
            this.mentionDismissedFor = null;
        }

        var typing = this.PendingCommand.Length > 0 || this.mentionDismissedFor is not null ? null : Mentions.Typing(this.Prompt);
        if (typing is null)
        {
            this.CloseMentionList();
            return;
        }

        var (start, query) = typing.Value;
        int version = Interlocked.Increment(ref this.mentionVersion);
        string prompt = this.Prompt;
        _ = Task.Run(async () =>
        {
            // A short pause so fast typing asks once.
            await Task.Delay(120);
            if (version != Volatile.Read(ref this.mentionVersion))
            {
                return;
            }

            IReadOnlyList<MentionItem> items;
            try
            {
                items = await this.service.MentionsAsync(query, CancellationToken.None);
            }
            catch (Exception e)
            {
                this.service.Trace($"@ menu: {e.Message}");
                return;
            }

            this.Post(() =>
            {
                if (version != Volatile.Read(ref this.mentionVersion) || this.Prompt != prompt)
                {
                    return;
                }

                this.mentionStart = start;
                this.MentionMatches.Clear();
                foreach (var item in items.Take(15))
                {
                    MentionViewModel? vm = null;
                    vm = new MentionViewModel(item, this.Guarded("Pick the mention", (_, _) => this.OnUiAsync(() => this.PickMention(vm))));
                    this.MentionMatches.Add(vm);
                }

                this.mentionIndex = this.MentionMatches.Count > 0 ? 0 : -1;
                this.SyncMentionSelection();
                this.ShowMentionMenu = this.MentionMatches.Count > 0;
                this.UpdateListKeys();
            });
        });
    }

    private void CloseMentionList()
    {
        Interlocked.Increment(ref this.mentionVersion);
        if (this.MentionMatches.Count > 0)
        {
            this.MentionMatches.Clear();
        }

        this.mentionIndex = -1;
        this.ShowMentionMenu = false;
        this.UpdateListKeys();
    }

    private void SyncMentionSelection()
    {
        for (int i = 0; i < this.MentionMatches.Count; i++)
        {
            this.MentionMatches[i].IsSelected = i == this.mentionIndex;
        }
    }

    private void MoveMention(int delta)
    {
        this.mentionIndex = SlashCommands.Move(this.mentionIndex, delta, this.MentionMatches.Count);
        this.SyncMentionSelection();
    }

    /// <summary>Picks a mention (the highlighted one when <paramref name="item"/> is null).</summary>
    private void PickMention(MentionViewModel? item)
    {
        item ??= this.mentionIndex >= 0 && this.mentionIndex < this.MentionMatches.Count ? this.MentionMatches[this.mentionIndex] : null;
        if (item is null || this.mentionStart < 0)
        {
            return;
        }

        var (prompt, attach) = Mentions.Pick(this.Prompt, this.mentionStart, item.Item);
        if (attach && this.service.WorkingDirectory is { } cwd)
        {
            string full = Path.GetFullPath(Path.Combine(cwd, item.Item.Ref.Replace('/', Path.DirectorySeparatorChar)));
            this.AddAttachmentNow(item.Label, full, null);
        }

        this.CloseMentionList();
        this.Prompt = prompt;
    }

    private void CloseMention()
    {
        this.mentionDismissedFor = this.Prompt;
        this.CloseMentionList();
    }

    /// <summary>Up/Down/Tab/Esc act on whichever list is open (commands or mentions), and only then.</summary>
    private void UpdateListKeys()
    {
        bool list = this.ShowSlashMenu || this.ShowMentionMenu;
        this.SlashMoveCommand.CanExecute = list;
        this.SlashPickCommand.CanExecute = list;
        this.SlashCloseCommand.CanExecute = list || this.PendingCommand.Length > 0;
    }

    /// <summary>The models "Retry with" offers on an error row: every model but the current one.</summary>
    private void FillRetryModels(ChatRowViewModel vm)
    {
        if (vm.RetryWithModel is not null)
        {
            return;
        }

        vm.RetryModels.Clear();
        foreach (var m in this.Models.Where(m => m.Id != this.ModelId))
        {
            vm.RetryModels.Add(new ChoiceViewModel(m.Id, m.Name, m.Description));
        }

        vm.RetryWithModel = id => _ = this.RunGuardedAsync("Retry with another model", ct => this.service.RetryWithModelAsync(id, ct));
    }

    /// <summary>Sends the last message again (Retry, and "Retry with" after the model switched).</summary>
    public Task RetryLastAsync(CancellationToken cancellationToken) => this.RetryAsync(cancellationToken);

    private async Task RunGuardedAsync(string action, Func<CancellationToken, Task> run)
    {
        try
        {
            await run(CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            this.service.ReportFailure(action, e);
        }
    }
}
