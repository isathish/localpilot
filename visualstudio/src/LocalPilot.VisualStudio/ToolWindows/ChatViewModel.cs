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
internal sealed partial class ChatViewModel : NotifyPropertyChangedObject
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
    private bool showSlashMenu;
    private int slashIndex = -1;
    private string pendingCommand = string.Empty;
    private string pendingHint = string.Empty;
    private bool awayFromLatest;
    private double scrollOffset;
    private double scrollMax;
    private bool canManageChats;
    private AgentStatus agentStatus = AgentStatus.Stopped;
    private (string Text, IReadOnlyList<JsonNode> Context, string Display)? lastRequest;
    private bool syncing;
    private string? slashDismissedFor;
    private int threadsVersion;
    private AgentHost? host;

    public ChatViewModel(LocalPilotService service, SynchronizationContext ui)
    {
        this.service = service;
        this.Ui = ui;
        this.SendCommand = this.Guarded("Send", (p, ct) => this.SendAsync(p as string, ct));
        this.StopCommand = this.Guarded("Stop", (_, _) => service.StopAsync());
        this.NewChatCommand = this.Guarded("New chat", (_, ct) => service.NewChatAsync(ct));
        this.RestartCommand = this.Guarded("Restart", (_, ct) => service.RestartAsync(ct));
        this.RetryCommand = this.Guarded("Retry", (_, ct) => this.RetryAsync(ct));
        this.OpenSettingsCommand = this.Guarded("Open settings", (_, ct) => service.OpenSettingsPanelAsync(this.SetupKind is "noModelServer" or "noModels" ? "providers" : null, ct));
        this.OpenOptionsHelpCommand = this.Guarded("Help", (_, _) => LocalPilotService.OpenUrlAsync(LocalPilotService.DocsUrl));
        this.GetNodeCommand = this.Guarded("Download Node.js", (_, _) => LocalPilotService.OpenUrlAsync(NodeLocator.DownloadUrl));
        this.StartOllamaCommand = this.Guarded("Start Ollama", (_, ct) => service.StartOllamaAsync(ct));
        this.DismissSetupCommand = new AsyncCommand((_, _) => this.OnUiAsync(() =>
        {
            this.setupDismissed = true;
            this.SetupKind = "none";
        }));
        this.SwitchFolderCommand = this.Guarded("Start a new chat in the solution's folder", (_, ct) => service.SwitchToSolutionFolderAsync(ct));
        this.DismissFolderSwitchCommand = new AsyncCommand((_, _) => this.OnUiAsync(() => this.FolderSwitchPath = string.Empty));
        this.OpenFolderCommand = this.Guarded("Open the folder", (_, ct) => service.OpenWorkingFolderAsync(ct));
        this.AttachFileCommand = this.Guarded("Add files", (_, ct) => service.PickFilesAsync(ct));
        this.KeepAllCommand = this.Guarded("Keep all", (_, ct) => service.KeepAllAsync(ct));
        this.UndoAllCommand = this.Guarded("Undo all", (_, ct) => service.UndoAllAsync(ct));
        this.ToggleThreadsCommand = new AsyncCommand((_, _) => this.OnUiAsync(() =>
        {
            this.ShowThreads = !this.ShowThreads;
            if (this.ShowThreads)
            {
                this.ShowCheckpoints = false;
                this.RefreshThreads();
            }
        }));
        // Slash-command list keys: they only act while the list (or a picked command) is showing, so otherwise
        // Up/Down/Tab/Esc keep their usual meaning in the text box (a KeyBinding whose command cannot execute lets the
        // key through).
        this.SlashMoveCommand = new AsyncCommand((p, _) => this.OnUiAsync(() =>
        {
            if (this.ShowMentionMenu)
            {
                this.MoveMention(p as string == "-1" ? -1 : 1);
            }
            else
            {
                this.MoveSlash(p as string == "-1" ? -1 : 1);
            }
        })) { CanExecute = false };
        this.SlashPickCommand = new AsyncCommand((p, _) => this.OnUiAsync(() =>
        {
            if (this.ShowMentionMenu)
            {
                this.PickMention(null);
            }
            else
            {
                this.PickSlash(p as SlashCommandViewModel);
            }
        })) { CanExecute = false };
        this.SlashCloseCommand = new AsyncCommand((_, _) => this.OnUiAsync(() =>
        {
            if (this.ShowMentionMenu)
            {
                this.CloseMention();
            }
            else
            {
                this.CloseSlash();
            }
        })) { CanExecute = false };
        this.ClearPendingCommand = new AsyncCommand((_, _) => this.OnUiAsync(() => this.SetPending(null)));
        this.ScrollOffsetCommand = new AsyncCommand((p, _) => this.OnUiAsync(() => this.Scrolled(offset: p as double? ?? AsDouble(p), max: null)));
        this.ScrollMaxCommand = new AsyncCommand((p, _) => this.OnUiAsync(() => this.Scrolled(offset: null, max: p as double? ?? AsDouble(p))));
        this.InitExtras();
        foreach (var (title, detail, icon, text) in SuggestionPrompts)
        {
            this.Suggestions.Add(new SuggestionViewModel(title, detail, icon, this.Guarded("Send", (_, ct) => this.SendTextAsync(text, ct))));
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

    /// <summary>Chat position and appearance (Tools > Options > LocalPilot): sizes ChatControl.xaml binds as Appearance.*.</summary>
    [DataMember]
    public AppearanceViewModel Appearance => this.service.Appearance;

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
                this.UpdateSlash();
                this.UpdateMention();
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
            // A picker whose list is replaced pushes null back: that is no choice, keep the session's mode.
            if (!this.syncing && string.IsNullOrEmpty(value))
            {
                return;
            }

            if (this.SetProperty(ref this.modeId, value ?? string.Empty) && !this.syncing)
            {
                _ = this.service.SetModeAsync(value!);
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
            if (!this.syncing && string.IsNullOrEmpty(value))
            {
                return;
            }

            if (this.SetProperty(ref this.modelId, value ?? string.Empty) && !this.syncing)
            {
                _ = this.service.SetModelAsync(value!);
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

    /// <summary>The slash commands matching what is typed (the list under the composer).</summary>
    [DataMember]
    public ObservableList<SlashCommandViewModel> SlashMatches { get; } = new();

    [DataMember]
    public bool ShowSlashMenu
    {
        get => this.showSlashMenu;
        private set => this.SetProperty(ref this.showSlashMenu, value);
    }

    /// <summary>A picked slash command (<c>/compact</c>) shown as a chip; the text box holds its input.</summary>
    [DataMember]
    public string PendingCommand
    {
        get => this.pendingCommand;
        private set => this.SetProperty(ref this.pendingCommand, value);
    }

    /// <summary>The picked command's input hint, shown in the text box while it is empty.</summary>
    [DataMember]
    public string PendingHint
    {
        get => this.pendingHint;
        private set => this.SetProperty(ref this.pendingHint, value);
    }

    /// <summary>The conversation is not showing its newest content: show "Jump to latest".</summary>
    [DataMember]
    public bool AwayFromLatest
    {
        get => this.awayFromLatest;
        private set => this.SetProperty(ref this.awayFromLatest, value);
    }

    /// <summary>The agent can list, rename and delete saved chats (<c>_localpilot/session/*</c>).</summary>
    [DataMember]
    public bool CanManageChats
    {
        get => this.canManageChats;
        private set => this.SetProperty(ref this.canManageChats, value);
    }

    [DataMember]
    public AsyncCommand SlashMoveCommand { get; }

    [DataMember]
    public AsyncCommand SlashPickCommand { get; }

    [DataMember]
    public AsyncCommand SlashCloseCommand { get; }

    [DataMember]
    public IAsyncCommand ClearPendingCommand { get; }

    /// <summary>The conversation's scroll position (VerticalOffset), from its ScrollChanged event.</summary>
    [DataMember]
    public IAsyncCommand ScrollOffsetCommand { get; }

    /// <summary>The conversation's ScrollableHeight, from its ScrollChanged event.</summary>
    [DataMember]
    public IAsyncCommand ScrollMaxCommand { get; }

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
        this.host = host;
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

            this.SyncPlanTitle();
        });
        chat.StateChanged += () => this.Post(() => this.SyncState(chat, host));
        this.AttachExtras(host);
        chat.CommandsChanged += () => this.Post(this.UpdateSlash);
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

    public void AddAttachment(string label, string path, string? text) => this.Post(() => this.AddAttachmentNow(label, path, text));

    private void AddAttachmentNow(string label, string path, string? text)
    {
        if (this.Attachments.Any(a => a.Label == label && string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        AttachmentViewModel? vm = null;
        vm = new AttachmentViewModel(label, path, text, new AsyncCommand((_, _) => this.OnUiAsync(() =>
        {
            this.Attachments.Remove(vm!);
            this.UpdateComposer();
        })));
        this.Attachments.Add(vm);
        this.UpdateComposer();
    }

    /// <summary>Shows the session's mode and model again (a picker change the agent did not take).</summary>
    public void Resync() => this.Post(() =>
    {
        if (this.host is { } h)
        {
            this.SyncState(h.Chat, h);
        }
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

    /// <summary>
    /// Reloads the Chats list: from the agent's own store when it serves <c>_localpilot/session/list</c> (with Rename
    /// and Delete), else the chats this window started (open only, as before).
    /// </summary>
    public void RefreshThreads() => _ = Task.Run(async () =>
    {
        // Refreshes overlap (every send, folder change and list change asks): only the newest one shows.
        int version = Interlocked.Increment(ref this.threadsVersion);
        IReadOnlyList<ChatThread> list;
        bool managed;
        string filter = this.ThreadFilter.Trim();
        try
        {
            (list, managed) = await this.service.ListThreadsAsync(filter, CancellationToken.None);
        }
        catch (Exception e)
        {
            this.service.Trace($"Listing chats failed: {e.Message}");
            return;
        }

        string? current = this.service.CurrentSessionId;
        this.Post(() =>
        {
            if (version != Volatile.Read(ref this.threadsVersion))
            {
                return;
            }

            this.CanManageChats = managed;
            this.Threads.Clear();
            // Favourites first, then newest first.
            foreach (var t in list.OrderByDescending(t => t.Pinned).ThenByDescending(t => t.Updated))
            {
                string id = t.SessionId;
                string title = t.Title;
                bool pinned = t.Pinned;
                this.Threads.Add(new ThreadViewModel(
                    id,
                    title,
                    When(t.Updated),
                    id == current,
                    managed,
                    this.Guarded("Open the chat", async (_, ct) =>
                    {
                        await this.OnUiAsync(() => this.ShowThreads = false);
                        await this.service.OpenThreadAsync(id, ct);
                    }),
                    this.Guarded("Rename the chat", (_, ct) => this.service.RenameThreadAsync(id, title, ct)),
                    this.Guarded("Delete the chat", (_, ct) => this.service.DeleteThreadAsync(id, title, ct)),
                    pinned,
                    t.Snippet,
                    managed && this.service.SupportsAgentMethod(AcpMethods.SessionPin) ? this.Guarded("Favourite the chat", (_, ct) => this.service.PinThreadAsync(id, !pinned, ct)) : null,
                    managed && this.service.SupportsAgentMethod(AcpMethods.SessionExport) ? this.Guarded("Export the chat", (_, ct) => this.service.ExportThreadAsync(id, title, ct)) : null));
            }
        });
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

    private async Task SendAsync(string? parameter, CancellationToken cancellationToken, bool fromComposer = true, bool afterTurn = false)
    {
        if (fromComposer && this.ShowMentionMenu && this.mentionIndex >= 0)
        {
            // Enter while the @ menu is open picks the highlighted entry.
            await this.OnUiAsync(() => this.PickMention(null));
            return;
        }

        // The command parameter is the text box's text at the moment of the key press or click (no binding race).
        string typed = (parameter ?? this.Prompt).Trim();
        bool exactNoInput = this.SlashMatches.Any(m => string.Equals(m.Name, typed, StringComparison.OrdinalIgnoreCase) && m.Hint.Length == 0);
        if (fromComposer && !exactNoInput && this.ShowSlashMenu && this.slashIndex >= 0 && this.slashIndex < this.SlashMatches.Count)
        {
            // Enter while the command list is open picks the highlighted command.
            var pick = this.SlashMatches[this.slashIndex];
            await this.OnUiAsync(() => this.PickSlash(pick));
            return;
        }

        string text = (parameter ?? this.Prompt).Trim();
        string command = fromComposer ? this.PendingCommand : string.Empty;
        if (command.Length > 0)
        {
            text = $"{command} {text}".Trim();
        }

        // A slash command goes as typed: attachments stay for the next message (they would become its arguments).
        bool isCommand = text.StartsWith('/');
        var attachments = fromComposer && !isCommand ? this.Attachments.ToList() : new List<AttachmentViewModel>();
        // While a turn runs, a message joins it (or waits for the next turn) when the agent takes them.
        bool busy = this.IsBusy;
        if ((text.Length == 0 && attachments.Count == 0) || (busy && !this.CanQueue))
        {
            return;
        }

        if (fromComposer)
        {
            await this.OnUiAsync(() =>
            {
                this.Prompt = string.Empty;
                this.SetPending(null);
                if (!isCommand)
                {
                    this.Attachments.Clear();
                }

                this.UpdateComposer();
            });
        }

        var blocks = new List<JsonNode>();
        var labels = new List<string>();
        foreach (var a in attachments)
        {
            blocks.Add(a.ImageData is not null ? ContentBlocks.Image(a.ImageMime!, a.ImageData) : a.Text is null ? ContentBlocks.Link(a.Path) : ContentBlocks.Resource(a.Path, a.Text));
            labels.Add(a.ImageData is not null ? $"🖼 {a.Label}" : $"📎 {a.Label}");
        }

        foreach (var f in isCommand ? Array.Empty<string>() : PromptReferences.Files(text, this.service.WorkingDirectory, File.Exists))
        {
            if (!attachments.Any(a => a.Text is null && string.Equals(a.Path, f, StringComparison.OrdinalIgnoreCase)))
            {
                blocks.Add(ContentBlocks.Link(f));
                labels.Add($"📎 {Path.GetFileName(f)}");
            }
        }

        string? current = this.currentFilePath;
        // The current file goes with suggestions too ("Write unit tests for the file you are working on" needs it);
        // not with a message for the running turn, which already has it.
        if (!isCommand && !busy && this.IncludeCurrentFile && current is not null && File.Exists(current)
            && !attachments.Any(a => string.Equals(a.Path, current, StringComparison.OrdinalIgnoreCase)))
        {
            blocks.Add(ContentBlocks.Link(current));
            labels.Add($"📎 {Path.GetFileName(current)}");
        }

        string display = labels.Count == 0 ? text : $"{text}\n{string.Join("  ", labels)}".Trim();
        string sent = text.Length > 0 ? text : attachments.Any(a => a.ImageData is not null) ? "Look at this image." : "Explain this.";
        if (busy)
        {
            // A slash command never steers (it is not a message for the model): it waits for the turn to end.
            await this.service.SteerOrQueueAsync(sent, blocks, display, afterTurn || isCommand, cancellationToken);
            return;
        }

        this.lastRequest = (sent, blocks, display);
        await this.service.SendAsync(sent, blocks, display, cancellationToken);
    }

    private async Task RetryAsync(CancellationToken cancellationToken)
    {
        // Taken before a restart: the restart's new chat clears the rows and, with them, the last request.
        var request = this.lastRequest;
        await this.OnUiAsync(() =>
        {
            this.setupDismissed = false;
            this.SetupKind = "none";
        });
        if (!this.service.IsReady || this.Models.Count == 0)
        {
            await this.service.RestartAsync(cancellationToken);
        }

        if (request is { } r && this.service.IsReady)
        {
            this.lastRequest = r;
            await this.service.SendAsync(r.Text, r.Context, r.Display, cancellationToken);
        }
    }

    /// <summary>
    /// An async command whose failure shows as an error row in the chat. Remote UI drops an exception thrown by a
    /// command, so without this a failed action (a new chat the agent refused…) would look like a dead button.
    /// </summary>
    private AsyncCommand Guarded(string action, Func<object?, CancellationToken, Task> run) => new(async (p, ct) =>
    {
        try
        {
            await run(p, ct);
        }
        catch (OperationCanceledException)
        {
            // Cancelled (Stop, or the window closed).
        }
        catch (Exception e)
        {
            this.service.ReportFailure(action, e);
        }
    });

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
        var state = Composer.Compute(this.agentStatus, this.IsBusy, this.Prompt.Trim().Length > 0 || this.PendingCommand.Length > 0, this.Attachments.Count, this.CanQueue);
        this.CanSend = state.CanSend;
        this.ShowStop = state.ShowStop;
        this.Placeholder = this.PendingCommand.Length > 0 && !state.ShowStop
            ? (this.PendingHint.Length > 0 ? $"{this.PendingCommand} {this.PendingHint}. Enter runs it, Esc removes it." : $"{this.PendingCommand}: press Enter to run it, Esc to remove it.")
            : this.CanQueue && !state.ShowStop && state.CanEdit && this.agentStatus != AgentStatus.Starting
                ? "Ask LocalPilot. Type @ to mention a file, / for commands. Enter sends, Shift+Enter adds a line."
                : state.Placeholder;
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

        this.SyncCapabilities();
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
                this.Guarded("Show the diff", (_, _) => this.service.OpenDiffAsync(path)),
                this.Guarded("Open the file", (_, ct) => this.service.OpenFileAsync(path, ct)),
                this.Guarded("Keep", (_, _) => this.service.KeepAsync(path)),
                this.Guarded("Undo", (_, ct) => this.service.UndoAsync(path, ct)));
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
            UsageItem => new ChatRowViewModel(item.Id, "usage"),
            PlanCardItem => new ChatRowViewModel(item.Id, "plan"),
            _ => new ChatRowViewModel(item.Id, "notice"),
        };
        if (item is PermissionItem p)
        {
            vm.Icon = "KnownMonikers.UACShield";
            int id = p.Id;
            foreach (var c in ApprovalChoices.For(p.Request.Options))
            {
                string optionId = c.OptionId;
                vm.Options.Add(new ApprovalOptionViewModel(c.Label, c.Tooltip, c.IsAllow, this.Guarded("Answer the approval", (_, _) =>
                {
                    this.service.Respond(id, optionId);
                    return Task.CompletedTask;
                })));
            }
        }

        if (item is ToolCallItem)
        {
            int id = item.Id;
            vm.OpenCommand = this.Guarded("Open the file", (_, ct) => this.service.OpenToolLocationAsync(id, ct));
        }

        if (item is PlanCardItem plan)
        {
            int id = plan.Id;
            string file = plan.File;
            vm.Icon = "KnownMonikers.CheckBoxList";
            vm.BuildCommand = this.Guarded("Build", (_, ct) => this.service.BuildPlanAsync(id, ct));
            vm.OpenPlanCommand = file.Length > 0 ? this.Guarded("Open the plan", (_, ct) => this.service.OpenFileAsync(file, ct)) : null;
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
                vm.IsSteer = u.IsSteer;
                break;
            case UsageItem usage:
                vm.Text = usage.Text;
                break;
            case PlanCardItem plan:
                vm.Title = plan.Title;
                vm.Text = plan.Summary;
                vm.Detail = string.Join("\n", plan.Steps.Select((step, i) => $"{i + 1}. {step}"));
                vm.Status = plan.Built ? "Building: LocalPilot switched to Agent mode and is running the plan." : "Build switches to Agent mode and runs this checklist.";
                if (plan.Built)
                {
                    vm.BuildCommand = null;
                }

                break;
            case AssistantItem a:
                BlockViewModel.Render(vm.Blocks, a.Text, this.InitBlock);
                vm.IsStreaming = a.IsStreaming;
                if (!a.IsStreaming && a.Text.Contains("**Error:**", StringComparison.Ordinal))
                {
                    vm.IsError = true;
                    vm.RetryCommand ??= this.RetryCommand;
                    this.FillRetryModels(vm);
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
                vm.HasLocation = c.Locations.Count > 0;
                vm.Badge = c.Details?.Badge ?? string.Empty;
                vm.BadgeIsError = c.Details is { } d && ((d.ExitCode is int code && code != 0) || d.Failed > 0);
                if (c.Details is { Failures.Count: > 0 } withFailures && !vm.Detail.StartsWith("Failing tests:", StringComparison.Ordinal))
                {
                    vm.Detail = $"Failing tests:\n{string.Join("\n", withFailures.Failures.Select(f => $"  ✗ {f}"))}\n\n{vm.Detail}";
                }

                if (c.Command is { } command && c.Status is "completed" or "failed" && vm.RerunCommand is null)
                {
                    vm.RerunCommand = this.Guarded("Re-run", (_, ct) => this.service.RerunCommandAsync(command, ct));
                }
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
                    if (n.CanRetry)
                    {
                        vm.RetryCommand ??= this.RetryCommand;
                        this.FillRetryModels(vm);
                    }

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
        block.CopyCommand = this.Guarded("Copy", (_, _) => this.service.CopyAsync(block.Text));
        block.InsertCommand = this.Guarded("Insert at cursor", (_, ct) => this.service.InsertAtCursorAsync(block.Text, ct));
        block.ApplyCommand = this.Guarded("Apply", (_, ct) => this.service.ApplyCodeAsync(block.Text, block.FilePath.Length > 0 ? block.FilePath : null, block.Language, ct));
    }

    /// <summary>Refilters the command list from the prompt (only a lone <c>/word</c> being typed opens it).</summary>
    private void UpdateSlash()
    {
        if (this.slashDismissedFor is not null && this.slashDismissedFor != this.Prompt)
        {
            // Typing again after Esc brings the list back.
            this.slashDismissedFor = null;
        }

        var matches = this.PendingCommand.Length > 0
            ? Array.Empty<SlashCommand>()
            : SlashCommands.Visible(this.service.SlashCommands, this.Prompt, this.slashDismissedFor);
        if (!matches.Select(m => m.Name).SequenceEqual(this.SlashMatches.Select(m => m.Name)))
        {
            this.SlashMatches.Clear();
            foreach (var m in matches)
            {
                SlashCommandViewModel? vm = null;
                vm = new SlashCommandViewModel(m, this.Guarded("Pick the command", (_, _) => this.OnUiAsync(() => this.PickSlash(vm))));
                this.SlashMatches.Add(vm);
            }

            this.slashIndex = this.SlashMatches.Count > 0 ? 0 : -1;
            this.SyncSlashSelection();
        }

        this.ShowSlashMenu = this.SlashMatches.Count > 0;
        this.UpdateListKeys();
    }

    private void MoveSlash(int delta)
    {
        this.slashIndex = SlashCommands.Move(this.slashIndex, delta, this.SlashMatches.Count);
        this.SyncSlashSelection();
    }

    private void SyncSlashSelection()
    {
        for (int i = 0; i < this.SlashMatches.Count; i++)
        {
            this.SlashMatches[i].IsSelected = i == this.slashIndex;
        }
    }

    /// <summary>Picks a command (the highlighted one when <paramref name="item"/> is null): it becomes the composer's chip.</summary>
    private void PickSlash(SlashCommandViewModel? item)
    {
        item ??= this.slashIndex >= 0 && this.slashIndex < this.SlashMatches.Count ? this.SlashMatches[this.slashIndex] : null;
        if (item is null)
        {
            return;
        }

        this.SetPending(item.Command);
        this.Prompt = string.Empty;
    }

    private void CloseSlash()
    {
        if (this.ShowSlashMenu)
        {
            // Closed until the text changes (UpdateSlash would otherwise list the same matches again at once).
            this.slashDismissedFor = this.Prompt;
        }
        else
        {
            this.SetPending(null);
        }

        this.UpdateSlash();
    }

    private void SetPending(SlashCommand? command)
    {
        this.PendingCommand = command is null ? string.Empty : $"/{command.Name}";
        this.PendingHint = command?.Hint ?? string.Empty;
        this.UpdateComposer();
        this.UpdateSlash();
    }

    private static double AsDouble(object? p) => p switch
    {
        double d => d,
        float f => f,
        int i => i,
        long l => l,
        string str when double.TryParse(str, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d) => d,
        _ => 0,
    };

    /// <summary>The conversation scrolled or grew: "Jump to latest" shows while its end is out of view.</summary>
    private void Scrolled(double? offset, double? max)
    {
        this.scrollOffset = offset ?? this.scrollOffset;
        this.scrollMax = max ?? this.scrollMax;
        this.AwayFromLatest = ScrollFollow.IsAway(this.scrollOffset, this.scrollMax);
    }
}
