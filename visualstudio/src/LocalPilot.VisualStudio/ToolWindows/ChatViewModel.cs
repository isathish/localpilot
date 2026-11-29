using System.Runtime.Serialization;
using System.Text.Json.Nodes;
using LocalPilot.Acp.Chat;
using LocalPilot.Acp.FileSystem;
using LocalPilot.Acp.Hosting;
using LocalPilot.Acp.Protocol;
using LocalPilot.Acp.Text;
using LocalPilot.Acp.Workspace;
using Microsoft.VisualStudio.Extensibility.UI;

namespace LocalPilot.VisualStudio.ToolWindows;

/// <summary>
/// The chat tool window's data context. Mirrors <see cref="ChatSession"/> (rows, plan, mode, model, busy) and
/// <see cref="AgentHost"/> (connection status) into Remote UI types, and carries the composer, the welcome screen, the
/// setup info bar, the working folder, the review list and the saved chats. Every change runs on <see cref="Ui"/>, a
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
    private bool canSend;
    private bool showStop;
    private string placeholder = string.Empty;
    private string folderText = string.Empty;
    private bool isFallbackFolder;
    private string folderSwitchPath = string.Empty;
    private string setupKind = "none";
    private string setupTitle = string.Empty;
    private string setupMessage = string.Empty;
    private bool setupDismissed;
    private string currentFileName = string.Empty;
    private string? currentFilePath;
    private bool includeCurrentFile = true;
    private bool showThreads;
    private AgentStatus agentStatus = AgentStatus.Stopped;
    private (string Text, IReadOnlyList<JsonNode> Context, string Display)? lastRequest;
    private bool syncing;

    public ChatViewModel(LocalPilotService service, SynchronizationContext ui)
    {
        this.service = service;
        this.Ui = ui;
        this.SendCommand = new AsyncCommand((p, ct) => this.SendAsync(p as string, ct));
        this.StopCommand = new AsyncCommand((_, _) => service.StopAsync());
        this.NewChatCommand = new AsyncCommand((_, ct) => service.NewChatAsync(ct));
        this.RestartCommand = new AsyncCommand((_, ct) => service.RestartAsync(ct));
        this.RetryCommand = new AsyncCommand((_, ct) => this.RetryAsync(ct));
        this.OpenSettingsCommand = new AsyncCommand((_, ct) => service.OpenLocalPilotSettingsAsync(ct));
        this.OpenOptionsHelpCommand = new AsyncCommand((_, _) => LocalPilotService.OpenUrlAsync(LocalPilotService.DocsUrl));
        this.GetNodeCommand = new AsyncCommand((_, _) => LocalPilotService.OpenUrlAsync(NodeLocator.DownloadUrl));
        this.StartOllamaCommand = new AsyncCommand((_, ct) => service.StartOllamaAsync(ct));
        this.DismissSetupCommand = new AsyncCommand((_, _) => this.OnUiAsync(() =>
        {
            this.setupDismissed = true;
            this.SetupKind = "none";
        }));
        this.SwitchFolderCommand = new AsyncCommand((_, ct) => service.SwitchToSolutionFolderAsync(ct));
        this.DismissFolderSwitchCommand = new AsyncCommand((_, _) => this.OnUiAsync(() => this.FolderSwitchPath = string.Empty));
        this.OpenFolderCommand = new AsyncCommand((_, ct) => service.OpenWorkingFolderAsync(ct));
        this.AttachFileCommand = new AsyncCommand((_, ct) => service.PickFilesAsync(ct));
        this.KeepAllCommand = new AsyncCommand((_, ct) => service.KeepAllAsync(ct));
        this.UndoAllCommand = new AsyncCommand((_, ct) => service.UndoAllAsync(ct));
        this.ToggleThreadsCommand = new AsyncCommand((_, _) => this.OnUiAsync(() =>
        {
            this.ShowThreads = !this.ShowThreads;
            if (this.ShowThreads)
            {
                this.RefreshThreads();
            }
        }));
        foreach (var (title, detail, icon, text) in SuggestionPrompts)
        {
            this.Suggestions.Add(new SuggestionViewModel(title, detail, icon, new AsyncCommand((_, ct) => this.SendTextAsync(text, ct))));
        }

        this.UpdateComposer();
    }

    /// <summary>The welcome screen's ready prompts: title, detail, KnownMonikers image, prompt.</summary>
    internal static readonly (string Title, string Detail, string Icon, string Prompt)[] SuggestionPrompts =
    [
        ("Explain this project", "What it does and how it is organized", "KnownMonikers.StatusHelp", "Give me a short tour of this project: what it does, how the code is organized, the main entry points and how to build and test it. Do not change anything."),
        ("Find and fix a bug", "Build, read the errors, fix them", "KnownMonikers.StatusError", "Build the project (or run its type-check), find the errors and warnings, fix their causes, then build again to confirm."),
        ("Write unit tests", "For the file you are working on", "KnownMonikers.TestGroup", "Write unit tests for the file I am working on, following the project's existing test style, then run them."),
        ("Review my changes", "Uncommitted changes, with suggestions", "KnownMonikers.CodeReview", "Review my uncommitted changes (git diff): point out bugs, risky code and missing tests, most important first. Do not change anything."),
    ];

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
    public ObservableList<SuggestionViewModel> Suggestions { get; } = new();

    [DataMember]
    public ObservableList<ThreadViewModel> Threads { get; } = new();

    [DataMember]
    public string Prompt
    {
        get => this.prompt;
        set
        {
            if (this.SetProperty(ref this.prompt, value ?? string.Empty))
            {
                this.UpdateComposer();
            }
        }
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

    /// <summary>Send is possible (input present, not busy, agent not starting).</summary>
    [DataMember]
    public bool CanSend
    {
        get => this.canSend;
        private set => this.SetProperty(ref this.canSend, value);
    }

    /// <summary>A turn runs: the Send button becomes Stop.</summary>
    [DataMember]
    public bool ShowStop
    {
        get => this.showStop;
        private set => this.SetProperty(ref this.showStop, value);
    }

    /// <summary>The composer's hint text.</summary>
    [DataMember]
    public string Placeholder
    {
        get => this.placeholder;
        private set => this.SetProperty(ref this.placeholder, value);
    }

    /// <summary>Where the agent works, or the no-folder notice.</summary>
    [DataMember]
    public string FolderText
    {
        get => this.folderText;
        private set => this.SetProperty(ref this.folderText, value);
    }

    [DataMember]
    public bool IsFallbackFolder
    {
        get => this.isFallbackFolder;
        private set
        {
            if (this.SetProperty(ref this.isFallbackFolder, value))
            {
                this.RaiseNotifyPropertyChangedEvent(nameof(this.FolderIcon));
            }
        }
    }

    /// <summary>The folder line's KnownMonikers image (an info icon when there is no solution).</summary>
    [DataMember]
    public string FolderIcon => this.isFallbackFolder ? "KnownMonikers.StatusInformation" : "KnownMonikers.FolderOpened";

    /// <summary>The setup bar's KnownMonikers image: an error when LocalPilot cannot run, a warning otherwise.</summary>
    [DataMember]
    public string SetupIcon => this.setupKind is "nodeMissing" or "cliMissing" or "agentFailed" ? "KnownMonikers.StatusError" : "KnownMonikers.StatusWarning";

    /// <summary>A solution folder the chat could switch to (empty when there is nothing to offer).</summary>
    [DataMember]
    public string FolderSwitchPath
    {
        get => this.folderSwitchPath;
        private set => this.SetProperty(ref this.folderSwitchPath, value);
    }

    /// <summary>none, nodeMissing, cliMissing, agentFailed, noModelServer or noModels: picks the info bar's actions.</summary>
    [DataMember]
    public string SetupKind
    {
        get => this.setupKind;
        private set
        {
            if (this.SetProperty(ref this.setupKind, value))
            {
                this.RaiseNotifyPropertyChangedEvent(nameof(this.SetupIcon));
            }
        }
    }

    [DataMember]
    public string SetupTitle
    {
        get => this.setupTitle;
        private set => this.SetProperty(ref this.setupTitle, value);
    }

    [DataMember]
    public string SetupMessage
    {
        get => this.setupMessage;
        private set => this.SetProperty(ref this.setupMessage, value);
    }

    /// <summary>The file in the last active editor (empty when none).</summary>
    [DataMember]
    public string CurrentFileName
    {
        get => this.currentFileName;
        private set => this.SetProperty(ref this.currentFileName, value);
    }

    /// <summary>Send the current file with the next prompt (a toggle on its chip).</summary>
    [DataMember]
    public bool IncludeCurrentFile
    {
        get => this.includeCurrentFile;
        set => this.SetProperty(ref this.includeCurrentFile, value);
    }

    [DataMember]
    public bool ShowThreads
    {
        get => this.showThreads;
        private set => this.SetProperty(ref this.showThreads, value);
    }

    [DataMember]
    public IAsyncCommand SendCommand { get; }

    [DataMember]
    public IAsyncCommand StopCommand { get; }

    [DataMember]
    public IAsyncCommand NewChatCommand { get; }

    [DataMember]
    public IAsyncCommand RestartCommand { get; }

    /// <summary>Re-sends the last prompt (after an error); restarts the agent first when it is not running.</summary>
    [DataMember]
    public IAsyncCommand RetryCommand { get; }

    [DataMember]
    public IAsyncCommand OpenSettingsCommand { get; }

    [DataMember]
    public IAsyncCommand OpenOptionsHelpCommand { get; }

    [DataMember]
    public IAsyncCommand GetNodeCommand { get; }

    [DataMember]
    public IAsyncCommand StartOllamaCommand { get; }

    [DataMember]
    public IAsyncCommand DismissSetupCommand { get; }

    [DataMember]
    public IAsyncCommand SwitchFolderCommand { get; }

    [DataMember]
    public IAsyncCommand DismissFolderSwitchCommand { get; }

    [DataMember]
    public IAsyncCommand OpenFolderCommand { get; }

    [DataMember]
    public IAsyncCommand AttachFileCommand { get; }

    [DataMember]
    public IAsyncCommand KeepAllCommand { get; }

    [DataMember]
    public IAsyncCommand UndoAllCommand { get; }

    [DataMember]
    public IAsyncCommand ToggleThreadsCommand { get; }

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
            this.lastRequest = null;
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
        chat.StateChanged += () => this.Post(() => this.SyncState(chat, host));
        host.StatusChanged += () => this.Post(() => this.SyncStatus(host));
        host.Files.FileChanged += change => this.Post(() => this.FileChanged(change, host.WorkingDirectory));
        host.Files.FileForgotten += path => this.Post(() =>
        {
            if (this.files.Remove(path, out var vm))
            {
                this.ChangedFiles.Remove(vm);
            }
        });
        this.Post(() =>
        {
            this.SyncState(chat, host);
            this.SyncStatus(host);
        });
    }

    public void AddAttachment(string label, string path, string? text) => this.Post(() =>
    {
        if (this.Attachments.Any(a => a.Label == label && string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        AttachmentViewModel? vm = null;
        vm = new AttachmentViewModel(label, path, text, new AsyncCommand((_, _) => this.OnUiAsync(() => this.Attachments.Remove(vm!))));
        this.Attachments.Add(vm);
        this.UpdateComposer();
    });

    /// <summary>The working folder changed (or the agent started in one).</summary>
    public void SetFolder(WorkspaceChoice choice) => this.Post(() =>
    {
        this.IsFallbackFolder = choice.IsFallback;
        this.FolderText = choice.IsFallback ? WorkspaceFolder.NoFolderNotice : choice.Path;
        if (WorkspaceFolder.SameFolder(this.FolderSwitchPath, choice.Path))
        {
            this.FolderSwitchPath = string.Empty;
        }

        this.RefreshThreads();
    });

    /// <summary>Offers to move the chat to a newly opened solution's folder.</summary>
    public void OfferFolderSwitch(string path) => this.Post(() => this.FolderSwitchPath = path);

    public void SetCurrentFile(string? path) => this.Post(() =>
    {
        this.currentFilePath = path;
        this.CurrentFileName = path is null ? string.Empty : Path.GetFileName(path);
    });

    /// <summary>A turn failed because the model server did not answer: show the setup bar.</summary>
    public void ReportModelServerDown(string text) => this.Post(() =>
    {
        this.setupDismissed = false;
        this.ApplySetup(SetupProblems.ModelServerDown(text));
    });

    public void RefreshThreads() => this.Post(() =>
    {
        string? current = this.service.CurrentSessionId;
        var list = this.service.Threads.For(this.service.WorkingDirectory);
        this.Threads.Clear();
        foreach (var t in list)
        {
            string id = t.SessionId;
            this.Threads.Add(new ThreadViewModel(id, t.Title, When(t.Updated), id == current, new AsyncCommand(async (_, ct) =>
            {
                await this.OnUiAsync(() => this.ShowThreads = false);
                await this.service.OpenThreadAsync(id, ct);
            })));
        }
    });

    private static string When(DateTimeOffset t)
    {
        var age = DateTimeOffset.Now - t;
        return age.TotalMinutes < 1 ? "just now"
            : age.TotalHours < 1 ? $"{(int)age.TotalMinutes} min ago"
            : age.TotalDays < 1 ? $"{(int)age.TotalHours} h ago"
            : t.LocalDateTime.ToString("d MMM", System.Globalization.CultureInfo.CurrentCulture);
    }

    private Task SendTextAsync(string text, CancellationToken cancellationToken) => this.SendAsync(text, cancellationToken, fromComposer: false);

    private async Task SendAsync(string? parameter, CancellationToken cancellationToken, bool fromComposer = true)
    {
        // The command parameter is the text box's text at the moment of the key press or click (no binding race).
        string text = (parameter ?? this.Prompt).Trim();
        var attachments = fromComposer ? this.Attachments.ToList() : new List<AttachmentViewModel>();
        if ((text.Length == 0 && attachments.Count == 0) || this.IsBusy)
        {
            return;
        }

        if (fromComposer)
        {
            await this.OnUiAsync(() =>
            {
                this.Prompt = string.Empty;
                this.Attachments.Clear();
                this.UpdateComposer();
            });
        }

        var blocks = new List<JsonNode>();
        var labels = new List<string>();
        foreach (var a in attachments)
        {
            blocks.Add(a.Text is null ? ContentBlocks.Link(a.Path) : ContentBlocks.Resource(a.Path, a.Text));
            labels.Add(a.Label);
        }

        foreach (var f in PromptReferences.Files(text, this.service.WorkingDirectory, File.Exists))
        {
            if (!attachments.Any(a => a.Text is null && string.Equals(a.Path, f, StringComparison.OrdinalIgnoreCase)))
            {
                blocks.Add(ContentBlocks.Link(f));
                labels.Add(Path.GetFileName(f));
            }
        }

        string? current = this.currentFilePath;
        if (fromComposer && this.IncludeCurrentFile && current is not null && File.Exists(current)
            && !attachments.Any(a => string.Equals(a.Path, current, StringComparison.OrdinalIgnoreCase)))
        {
            blocks.Add(ContentBlocks.Link(current));
            labels.Add(Path.GetFileName(current));
        }

        string display = labels.Count == 0 ? text : $"{text}\n{string.Join("  ", labels.Select(l => $"📎 {l}"))}".Trim();
        string sent = text.Length > 0 ? text : "Explain this.";
        this.lastRequest = (sent, blocks, display);
        await this.service.SendAsync(sent, blocks, display, cancellationToken);
    }

    private async Task RetryAsync(CancellationToken cancellationToken)
    {
        await this.OnUiAsync(() =>
        {
            this.setupDismissed = false;
            this.SetupKind = "none";
        });
        if (!this.service.IsReady || this.Models.Count == 0)
        {
            await this.service.RestartAsync(cancellationToken);
        }

        if (this.lastRequest is { } r && this.service.IsReady)
        {
            await this.service.SendAsync(r.Text, r.Context, r.Display, cancellationToken);
        }
    }

    // A NonConcurrentSynchronizationContext (ordering for Remote UI updates), not Visual Studio's UI thread.
#pragma warning disable VSTHRD001
    private void Post(Action action) => this.Ui.Post(_ => action(), null);
#pragma warning restore VSTHRD001

    /// <summary>Runs <paramref name="action"/> on <see cref="Ui"/> and completes after it ran.</summary>
    private Task OnUiAsync(Action action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        this.Post(() =>
        {
            try
            {
                action();
                done.SetResult();
            }
            catch (Exception e)
            {
                done.SetException(e);
            }
        });
        return done.Task;
    }

    private void UpdateComposer()
    {
        var state = Composer.Compute(this.agentStatus, this.IsBusy, this.Prompt.Trim().Length > 0, this.Attachments.Count);
        this.CanSend = state.CanSend;
        this.ShowStop = state.ShowStop;
        this.Placeholder = state.Placeholder;
    }

    private void SyncState(ChatSession chat, AgentHost host)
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

        this.UpdateComposer();
        this.SyncStatus(host);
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
        var previous = this.agentStatus;
        this.agentStatus = host.Status;
        this.Status = host.Status.ToString().ToLowerInvariant();
        string model = this.Models.FirstOrDefault(m => m.Id == this.ModelId)?.Name ?? this.ModelId;
        this.StatusText = host.Status switch
        {
            AgentStatus.Starting => "Starting LocalPilot…",
            AgentStatus.Ready when this.IsBusy => $"Working · {model}",
            AgentStatus.Ready => string.IsNullOrEmpty(model) ? $"Ready · {host.StatusDetail}" : $"Ready · {model}",
            AgentStatus.Error => "LocalPilot is not running",
            _ => "LocalPilot is stopped",
        };
        this.StatusDetail = host.Status == AgentStatus.Error ? host.StatusDetail : string.Empty;
        var problem = SetupProblems.FromStatus(host.Status, host.StatusDetail, this.Models.Count);
        this.NodeMissing = problem.Kind == SetupProblemKind.NodeMissing;
        if (previous != host.Status)
        {
            // A new state is worth showing again even if the last bar was dismissed.
            this.setupDismissed = false;
        }

        if (problem.Kind != SetupProblemKind.None || this.SetupKind != "noModelServer" || host.Status != AgentStatus.Ready)
        {
            this.ApplySetup(problem);
        }

        this.UpdateComposer();
    }

    private void ApplySetup(SetupProblem problem)
    {
        if (this.setupDismissed && problem.Kind != SetupProblemKind.None)
        {
            return;
        }

        this.SetupTitle = problem.Title;
        this.SetupMessage = problem.Message;
        this.SetupKind = problem.Kind switch
        {
            SetupProblemKind.NodeMissing => "nodeMissing",
            SetupProblemKind.CliMissing => "cliMissing",
            SetupProblemKind.AgentFailed => "agentFailed",
            SetupProblemKind.NoModelServer => "noModelServer",
            SetupProblemKind.NoModels => "noModels",
            _ => "none",
        };
    }

    private void FileChanged(ChangedFile change, string? workingDirectory)
    {
        if (!this.files.TryGetValue(change.Path, out var vm))
        {
            string path = change.Path;
            string dir = Path.GetDirectoryName(path) ?? string.Empty;
            string folder = workingDirectory is not null && dir.StartsWith(workingDirectory, StringComparison.OrdinalIgnoreCase)
                ? Path.GetRelativePath(workingDirectory, dir)
                : dir;
            vm = new ChangedFileViewModel(
                path,
                folder == "." ? string.Empty : folder,
                new AsyncCommand((_, _) => this.service.OpenDiffAsync(path)),
                new AsyncCommand((_, ct) => this.service.OpenFileAsync(path, ct)),
                new AsyncCommand((_, _) => this.service.KeepAsync(path)),
                new AsyncCommand((_, ct) => this.service.UndoAsync(path, ct)));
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
            vm.Icon = "KnownMonikers.UACShield";
            int id = p.Id;
            foreach (var c in ApprovalChoices.For(p.Request.Options))
            {
                string optionId = c.OptionId;
                vm.Options.Add(new ApprovalOptionViewModel(c.Label, c.Tooltip, c.IsAllow, new AsyncCommand((_, _) =>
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
                BlockViewModel.Render(vm.Blocks, a.Text, this.InitBlock);
                vm.IsStreaming = a.IsStreaming;
                if (!a.IsStreaming && a.Text.Contains("**Error:**", StringComparison.Ordinal))
                {
                    vm.IsError = true;
                    vm.RetryCommand ??= this.RetryCommand;
                    if (SetupProblems.IsModelServerDown(a.Text))
                    {
                        this.setupDismissed = false;
                        this.ApplySetup(SetupProblems.ModelServerDown(a.Text[a.Text.IndexOf("**Error:**", StringComparison.Ordinal)..]));
                    }
                }

                break;
            case ThoughtItem t:
                vm.Text = t.Text;
                break;
            case ToolCallItem c:
                vm.Title = c.Title;
                vm.Status = c.Status;
                vm.Icon = c.Status switch
                {
                    "completed" => "KnownMonikers.StatusOK",
                    "failed" => "KnownMonikers.StatusError",
                    "in_progress" => "KnownMonikers.StatusRunning",
                    _ => "KnownMonikers.StatusNotStarted",
                };
                vm.Glyph = c.Status switch
                {
                    "completed" => "Done",
                    "failed" => "Failed",
                    "in_progress" => "Running",
                    _ => "Waiting",
                };
                vm.IsError = c.Status == "failed";
                vm.Detail = c.Output ?? string.Empty;
                break;
            case PermissionItem p:
                vm.Title = p.Request.Title;
                vm.Detail = p.Request.Detail ?? string.Empty;
                vm.IsPending = p.State == PermissionState.Pending;
                vm.Status = ApprovalChoices.StatusText(p.State, p.Choice);
                break;
            case NoticeItem n:
                vm.Text = n.Text;
                vm.IsError = n.IsError;
                vm.Icon = n.IsError ? "KnownMonikers.StatusError" : "KnownMonikers.StatusInformation";
                if (n.IsError)
                {
                    vm.RetryCommand ??= this.RetryCommand;
                    if (SetupProblems.IsModelServerDown(n.Text))
                    {
                        this.setupDismissed = false;
                        this.ApplySetup(SetupProblems.ModelServerDown(n.Text));
                    }
                }

                break;
        }
    }

    private void InitBlock(BlockViewModel block)
    {
        block.CopyCommand = new AsyncCommand((_, _) => this.service.CopyAsync(block.Text));
        block.InsertCommand = new AsyncCommand((_, ct) => this.service.InsertAtCursorAsync(block.Text, ct));
    }
}
