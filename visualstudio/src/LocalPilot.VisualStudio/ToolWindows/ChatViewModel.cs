using System.Runtime.Serialization;
using LocalPilot.Acp.Chat;
using LocalPilot.Acp.FileSystem;
using LocalPilot.Acp.Hosting;
using LocalPilot.Acp.Protocol;
using Microsoft.VisualStudio.Extensibility.UI;

namespace LocalPilot.VisualStudio.ToolWindows;

/// <summary>
/// The chat tool window's data context. Mirrors <see cref="ChatSession"/> (rows, plan, mode, model, busy) and
/// <see cref="AgentHost"/> (connection status) into Remote UI types. Every change runs on <see cref="Ui"/>, a
/// non-concurrent synchronization context, so rows never update out of order.
/// </summary>
[DataContract]
internal sealed class ChatViewModel : NotifyPropertyChangedObject
{
    private readonly LocalPilotService service;
    private readonly Dictionary<int, ChatRowViewModel> rows = new();
    private readonly Dictionary<string, ChangedFileViewModel> files = new(StringComparer.OrdinalIgnoreCase);
    private string prompt = string.Empty;
    private string modeId = string.Empty;
    private string modelId = string.Empty;
    private bool isBusy;
    private string status = "stopped";
    private string statusText = "LocalPilot";
    private string statusDetail = string.Empty;
    private bool nodeMissing;
    private bool syncing;

    public ChatViewModel(LocalPilotService service, SynchronizationContext ui)
    {
        this.service = service;
        this.Ui = ui;
        this.SendCommand = new AsyncCommand((_, ct) => this.SendAsync(ct));
        this.StopCommand = new AsyncCommand((_, _) => service.StopAsync());
        this.NewChatCommand = new AsyncCommand((_, ct) => service.NewChatAsync(ct));
        this.RestartCommand = new AsyncCommand((_, ct) => service.RestartAsync(ct));
        this.OpenSettingsCommand = new AsyncCommand((_, ct) => service.OpenLocalPilotSettingsAsync(ct));
        this.OpenOptionsHelpCommand = new AsyncCommand((_, _) => LocalPilotService.OpenUrlAsync(LocalPilotService.DocsUrl));
        this.GetNodeCommand = new AsyncCommand((_, _) => LocalPilotService.OpenUrlAsync(NodeLocator.DownloadUrl));
    }

    public SynchronizationContext Ui { get; }

    [DataMember]
    public ObservableList<ChatRowViewModel> Rows { get; } = new();

    [DataMember]
    public ObservableList<PlanEntryViewModel> Plan { get; } = new();

    [DataMember]
    public ObservableList<ChangedFileViewModel> ChangedFiles { get; } = new();

    [DataMember]
    public ObservableList<AttachmentViewModel> Attachments { get; } = new();

    [DataMember]
    public ObservableList<ChoiceViewModel> Modes { get; } = new();

    [DataMember]
    public ObservableList<ChoiceViewModel> Models { get; } = new();

    [DataMember]
    public string Prompt
    {
        get => this.prompt;
        set => this.SetProperty(ref this.prompt, value);
    }

    /// <summary>The session's mode; choosing one in the picker sends <c>session/set_mode</c>.</summary>
    [DataMember]
    public string ModeId
    {
        get => this.modeId;
        set
        {
            if (this.SetProperty(ref this.modeId, value) && !this.syncing && !string.IsNullOrEmpty(value))
            {
                _ = this.service.SetModeAsync(value);
            }
        }
    }

    /// <summary>The session's model; choosing one sends <c>session/set_model</c>.</summary>
    [DataMember]
    public string ModelId
    {
        get => this.modelId;
        set
        {
            if (this.SetProperty(ref this.modelId, value) && !this.syncing && !string.IsNullOrEmpty(value))
            {
                _ = this.service.SetModelAsync(value);
            }
        }
    }

    [DataMember]
    public bool IsBusy
    {
        get => this.isBusy;
        private set => this.SetProperty(ref this.isBusy, value);
    }

    /// <summary>starting, ready, error or stopped.</summary>
    [DataMember]
    public string Status
    {
        get => this.status;
        private set => this.SetProperty(ref this.status, value);
    }

    [DataMember]
    public string StatusText
    {
        get => this.statusText;
        private set => this.SetProperty(ref this.statusText, value);
    }

    /// <summary>The error with the agent's last stderr lines.</summary>
    [DataMember]
    public string StatusDetail
    {
        get => this.statusDetail;
        private set => this.SetProperty(ref this.statusDetail, value);
    }

    [DataMember]
    public bool NodeMissing
    {
        get => this.nodeMissing;
        private set => this.SetProperty(ref this.nodeMissing, value);
    }

    [DataMember]
    public IAsyncCommand SendCommand { get; }

    [DataMember]
    public IAsyncCommand StopCommand { get; }

    [DataMember]
    public IAsyncCommand NewChatCommand { get; }

    [DataMember]
    public IAsyncCommand RestartCommand { get; }

    [DataMember]
    public IAsyncCommand OpenSettingsCommand { get; }

    [DataMember]
    public IAsyncCommand OpenOptionsHelpCommand { get; }

    [DataMember]
    public IAsyncCommand GetNodeCommand { get; }

    /// <summary>Subscribes to the agent; called once.</summary>
    public void Attach(AgentHost host)
    {
        var chat = host.Chat;
        chat.Cleared += () => this.Post(() =>
        {
            this.Rows.Clear();
            this.rows.Clear();
            this.ChangedFiles.Clear();
            this.files.Clear();
        });
        chat.ItemAdded += item => this.Post(() => this.Add(item));
        chat.ItemChanged += item => this.Post(() => this.Refresh(item));
        chat.PlanChanged += plan => this.Post(() =>
        {
            this.Plan.Clear();
            foreach (var e in plan)
            {
                this.Plan.Add(new PlanEntryViewModel(e.Content, e.Status));
            }
        });
        chat.StateChanged += () => this.Post(() => this.SyncState(chat));
        host.StatusChanged += () => this.Post(() => this.SyncStatus(host));
        host.Files.FileChanged += change => this.Post(() => this.FileChanged(change));
        this.Post(() =>
        {
            this.SyncState(chat);
            this.SyncStatus(host);
        });
    }

    public void AddAttachment(string label, string path, string? text) => this.Post(() =>
    {
        AttachmentViewModel? vm = null;
        vm = new AttachmentViewModel(label, path, text, new AsyncCommand((_, _) =>
        {
            this.Post(() => this.Attachments.Remove(vm!));
            return Task.CompletedTask;
        }));
        this.Attachments.Add(vm);
    });

    private async Task SendAsync(CancellationToken cancellationToken)
    {
        string text = this.Prompt.Trim();
        var attachments = this.Attachments.ToList();
        if ((text.Length == 0 && attachments.Count == 0) || this.IsBusy)
        {
            return;
        }

        this.Prompt = string.Empty;
        this.Attachments.Clear();
        var blocks = attachments.Select(a => a.Text is null ? ContentBlocks.Link(a.Path) : (System.Text.Json.Nodes.JsonNode)ContentBlocks.Resource(a.Path, a.Text)).ToList();
        string display = attachments.Count == 0 ? text : $"{text}\n{string.Join("  ", attachments.Select(a => $"📎 {a.Label}"))}".Trim();
        await this.service.SendAsync(text.Length > 0 ? text : "Explain this.", blocks, display, cancellationToken);
    }

    // A NonConcurrentSynchronizationContext (ordering for Remote UI updates), not Visual Studio's UI thread.
#pragma warning disable VSTHRD001
    private void Post(Action action) => this.Ui.Post(_ => action(), null);
#pragma warning restore VSTHRD001

    private void SyncState(ChatSession chat)
    {
        this.syncing = true;
        try
        {
            this.IsBusy = chat.IsBusy;
            Replace(this.Modes, chat.Modes.Select(m => new ChoiceViewModel(m.Id, m.Name, m.Description)));
            Replace(this.Models, chat.Models.Select(m => new ChoiceViewModel(m.Id, m.Name, m.Id)));
            this.ModeId = chat.CurrentModeId ?? string.Empty;
            this.ModelId = chat.CurrentModelId ?? string.Empty;
        }
        finally
        {
            this.syncing = false;
        }
    }

    private static void Replace(ObservableList<ChoiceViewModel> list, IEnumerable<ChoiceViewModel> items)
    {
        var next = items.ToList();
        if (list.Select(c => c.Id).SequenceEqual(next.Select(c => c.Id)))
        {
            return;
        }

        list.Clear();
        foreach (var c in next)
        {
            list.Add(c);
        }
    }

    private void SyncStatus(AgentHost host)
    {
        this.Status = host.Status.ToString().ToLowerInvariant();
        this.StatusText = host.Status switch
        {
            AgentStatus.Starting => "Starting LocalPilot…",
            AgentStatus.Ready => $"{host.StatusDetail} · {host.WorkingDirectory}",
            AgentStatus.Error => "LocalPilot is not running",
            _ => "LocalPilot is stopped",
        };
        this.StatusDetail = host.Status == AgentStatus.Error ? host.StatusDetail : string.Empty;
        this.NodeMissing = host.Status == AgentStatus.Error && host.StatusDetail.Contains("Node.js", StringComparison.Ordinal) && host.StatusDetail.Contains(NodeLocator.DownloadUrl, StringComparison.Ordinal);
    }

    private void FileChanged(ChangedFile change)
    {
        if (!this.files.TryGetValue(change.Path, out var vm))
        {
            string path = change.Path;
            vm = new ChangedFileViewModel(
                path,
                new AsyncCommand((_, _) => this.service.OpenDiffAsync(path)),
                new AsyncCommand((_, ct) => this.service.OpenFileAsync(path, ct)));
            this.files[path] = vm;
            this.ChangedFiles.Add(vm);
        }

        vm.Summary = change.IsNew ? "new" : change.Writes == 1 ? "edited" : $"edited ×{change.Writes}";
    }

    private void Add(ChatItem item)
    {
        var vm = item switch
        {
            UserItem => new ChatRowViewModel(item.Id, "user"),
            AssistantItem => new ChatRowViewModel(item.Id, "assistant"),
            ThoughtItem => new ChatRowViewModel(item.Id, "thought"),
            ToolCallItem => new ChatRowViewModel(item.Id, "tool"),
            PermissionItem => new ChatRowViewModel(item.Id, "approval"),
            _ => new ChatRowViewModel(item.Id, "notice"),
        };
        if (item is PermissionItem p)
        {
            foreach (var o in p.Request.Options)
            {
                string label = o.Kind switch
                {
                    "allow_once" => "Allow once",
                    "allow_always" => "Always for this chat",
                    "reject_once" or "reject_always" => "Deny",
                    _ => o.Name,
                };
                string optionId = o.OptionId;
                int id = p.Id;
                vm.Options.Add(new ApprovalOptionViewModel(label, o.Name, o.IsAllow, new AsyncCommand((_, _) =>
                {
                    this.service.Respond(id, optionId);
                    return Task.CompletedTask;
                })));
            }
        }

        if (item is ToolCallItem)
        {
            int id = item.Id;
            vm.OpenCommand = new AsyncCommand((_, ct) => this.service.OpenToolLocationAsync(id, ct));
        }

        this.rows[item.Id] = vm;
        this.Rows.Add(vm);
        this.Refresh(item);
    }

    private void Refresh(ChatItem item)
    {
        if (!this.rows.TryGetValue(item.Id, out var vm))
        {
            return;
        }

        switch (item)
        {
            case UserItem u:
                vm.Text = u.Text;
                break;
            case AssistantItem a:
                BlockViewModel.Render(vm.Blocks, a.Text);
                vm.IsStreaming = a.IsStreaming;
                break;
            case ThoughtItem t:
                vm.Text = t.Text;
                break;
            case ToolCallItem c:
                vm.Title = c.Title;
                vm.Status = c.Status;
                vm.Glyph = c.Status switch
                {
                    "completed" => "✓",
                    "failed" => "✗",
                    "in_progress" => "◐",
                    _ => "○",
                };
                vm.IsError = c.Status == "failed";
                vm.Detail = c.Output ?? string.Empty;
                break;
            case PermissionItem p:
                vm.Title = p.Request.Title;
                vm.Detail = p.Request.Detail ?? string.Empty;
                vm.IsPending = p.State == PermissionState.Pending;
                vm.Status = p.State switch
                {
                    PermissionState.Answered => $"Answered: {p.Choice}",
                    PermissionState.Cancelled => "Cancelled",
                    _ => "Waiting for your approval",
                };
                break;
            case NoticeItem n:
                vm.Text = n.Text;
                vm.IsError = n.IsError;
                break;
        }
    }
}
