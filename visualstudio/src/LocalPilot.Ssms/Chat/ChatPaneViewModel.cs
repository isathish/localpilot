using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json.Nodes;
using LocalPilot.Acp.Chat;
using LocalPilot.Acp.FileSystem;
using LocalPilot.Acp.Hosting;
using LocalPilot.Acp.Management;
using LocalPilot.Acp.Protocol;
using LocalPilot.Acp.Workspace;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.Threading;

namespace LocalPilot.Ssms.Chat;

/// <summary>
/// The SSMS chat: one <see cref="AgentHost"/> (the bundled CLI over ACP) and everything the WPF tool window shows, as in
/// the Visual Studio chat: the status strip, the setup bar, saved chats, the conversation or the welcome screen, the
/// plan, Changes to review, and the composer with its chips, slash commands, mode and model. The host raises its events
/// on background threads; every view change is moved to the UI thread. The composer, setup bar and request logic are
/// LocalPilot.Acp's (<see cref="SlashMenu"/>, <see cref="SetupBar"/>, <see cref="ChatRequests"/>), shared and tested.
/// </summary>
public sealed class ChatPaneViewModel : Observable, IDisposable
{
    private readonly JoinableTaskFactory jtf;
    private readonly IChatHostServices services;
    private readonly AgentHost host;
    private readonly ChatThreads threads;
    private readonly Dictionary<int, RowViewModel> rows = new();
    private readonly Dictionary<string, ChangedFileViewModel> files = new(StringComparer.OrdinalIgnoreCase);
    private readonly SlashMenu slash = new();
    private readonly SetupBar setup = new();
    private readonly RelayCommand sendCommand;
    private readonly RelayCommand stopCommand;
    private readonly RelayCommand slashMoveCommand;
    private readonly RelayCommand slashPickCommand;
    private readonly RelayCommand slashCloseCommand;
    private string draft = string.Empty;
    private string status = "LocalPilot is stopped";
    private string statusKind = "stopped";
    private string statusDetail = string.Empty;
    private string folderText = string.Empty;
    private bool isFallbackFolder;
    private bool isBusy;
    private bool modeApplied;
    private bool syncing;
    private string? selectedModeId;
    private string? selectedModelId;
    private bool showThreads;
    private bool canManageChats;
    private bool includeCurrentQuery = true;
    private string currentQueryName = string.Empty;
    private bool awayFromLatest;
    private int threadsVersion;
    private int starting;
    private ChatRequest? lastRequest;

    public ChatPaneViewModel(JoinableTaskFactory jtf, IChatHostServices services, IAcpFileSystem files, string clientVersion)
    {
        this.jtf = jtf;
        this.services = services;
        this.host = new AgentHost(this.LaunchAsync, files, clientVersion);
        this.threads = new ChatThreads(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalPilot", "ssms-chats.json"));

        this.CopyCommand = new RelayCommand(p => this.Copy((p as BlockViewModel)?.Text ?? p as string ?? string.Empty));
        this.InsertCommand = new RelayCommand(p => this.RunOnUi(() => this.InsertAsync((p as BlockViewModel)?.Text ?? p as string ?? string.Empty)));
        this.ApplyCommand = new RelayCommand(p => this.RunOnUi(() => this.ApplyAsync(p as BlockViewModel)), p => p is BlockViewModel { IsClosed: true });
        this.sendCommand = new RelayCommand(_ => this.RunOnUi(this.SendFromComposerAsync), _ => this.CanSend);
        this.stopCommand = new RelayCommand(_ => this.RunOnUi(this.host.StopTurnAsync), _ => this.IsBusy);
        this.NewChatCommand = new RelayCommand(_ => this.RunOnUi(this.NewChatAsync));
        this.RestartCommand = new RelayCommand(_ => this.RunOnUi(this.RestartAsync));
        this.RetryCommand = new RelayCommand(_ => this.RunOnUi(this.RetryAsync));
        this.OpenSettingsCommand = new RelayCommand(_ => this.services.ShowSettings(SetupActions.SettingsSection(this.setup.Problem.Kind)));
        this.GetNodeCommand = new RelayCommand(_ => this.services.OpenExternal(NodeLocator.DownloadUrl));
        this.HelpCommand = new RelayCommand(_ => this.services.OpenExternal(DocsUrl));
        this.StartOllamaCommand = new RelayCommand(_ => this.RunOnUi(this.StartOllamaAsync));
        this.DismissSetupCommand = new RelayCommand(_ =>
        {
            this.setup.Dismiss();
            this.RaiseSetup();
        });
        this.OpenFolderCommand = new RelayCommand(_ =>
        {
            if (this.host.WorkingDirectory is { } dir && Directory.Exists(dir))
            {
                this.services.OpenExternal(dir);
            }
        });
        this.AttachFileCommand = new RelayCommand(_ => this.PickFiles());
        this.AttachQueryCommand = new RelayCommand(_ => this.AttachCurrentQuery());
        this.KeepAllCommand = new RelayCommand(_ => this.KeepAll());
        this.UndoAllCommand = new RelayCommand(_ => this.RunOnUi(this.UndoAllAsync));
        this.ToggleThreadsCommand = new RelayCommand(_ =>
        {
            this.ShowThreads = !this.ShowThreads;
            if (this.ShowThreads)
            {
                this.RefreshThreads();
            }
        });
        this.ClearPendingCommand = new RelayCommand(_ =>
        {
            this.slash.ClearPending(this.host.Chat.Commands, this.Draft);
            this.RaiseSlash();
        });

        // The slash-list keys act only while the list (or a picked command) shows; otherwise Up, Down, Tab and Esc keep
        // their usual meaning in the text box (a KeyBinding whose command cannot run lets the key through).
        this.slashMoveCommand = new RelayCommand(p => this.MoveSlash(p as string == "-1" ? -1 : 1), _ => this.slash.IsOpen);
        this.slashPickCommand = new RelayCommand(_ => this.PickSlash(null), _ => this.slash.IsOpen);
        this.slashCloseCommand = new RelayCommand(_ => this.CloseSlash(), _ => this.slash.CanClose);

        foreach (var s in Suggestions.Ssms)
        {
            string prompt = s.Prompt;
            this.SuggestionList.Add(new SuggestionViewModel(s, new RelayCommand(_ => this.RunOnUi(() => this.SendTextAsync(prompt)))));
        }

        this.host.StatusChanged += () => this.Post(this.RefreshStatus);
        this.host.Log += line => this.services.Log(line);
        var chat = this.host.Chat;
        chat.ItemAdded += item => this.Post(() => this.Add(item));
        chat.ItemChanged += item => this.Post(() => this.Change(item));
        chat.Cleared += () => this.Post(this.Clear);
        chat.StateChanged += () => this.Post(this.RefreshState);
        chat.CommandsChanged += () => this.Post(this.UpdateSlash);
        chat.PlanChanged += plan => this.Post(() =>
        {
            this.Plan.Clear();
            foreach (var e in plan)
            {
                this.Plan.Add(new PlanEntryViewModel(ChatText.PlanGlyph(e.Status), e.Content));
            }

            this.Raise(nameof(this.HasPlan));
        });
        this.host.Files.FileChanged += change => this.Post(() => this.FileChanged(change));
        this.host.Files.FileForgotten += path => this.Post(() =>
        {
            if (this.files.TryGetValue(path, out var vm))
            {
                this.files.Remove(path);
                this.ChangedFiles.Remove(vm);
                this.Raise(nameof(this.HasChanges));
            }
        });
        this.threads.Changed += this.RefreshThreads;
    }

    public const string DocsUrl = "https://isathish.github.io/localpilot/docs/visual-studio/#sql-server-management-studio";

    /// <summary>The agent, for the Settings page (its management methods).</summary>
    internal AgentHost Host => this.host;

    public ObservableCollection<RowViewModel> Rows { get; } = new();

    /// <summary>The agent, for the chat layout's appearance sync (Chat/SsmsChatLayout.cs).</summary>
    public AgentHost Agent => this.host;

    public ObservableCollection<SessionMode> Modes { get; } = new();

    public ObservableCollection<ModelChoice> Models { get; } = new();

    public ObservableCollection<SuggestionViewModel> SuggestionList { get; } = new();

    public ObservableCollection<ThreadViewModel> Threads { get; } = new();

    public ObservableCollection<ChangedFileViewModel> ChangedFiles { get; } = new();

    public ObservableCollection<PlanEntryViewModel> Plan { get; } = new();

    public ObservableCollection<AttachmentViewModel> Attachments { get; } = new();

    public ObservableCollection<SlashItemViewModel> SlashMatches { get; } = new();

    public RelayCommand CopyCommand { get; }

    public RelayCommand InsertCommand { get; }

    public RelayCommand ApplyCommand { get; }

    public RelayCommand SendCommand => this.sendCommand;

    public RelayCommand StopCommand => this.stopCommand;

    public RelayCommand NewChatCommand { get; }

    public RelayCommand RestartCommand { get; }

    /// <summary>Re-sends the last prompt (after an error); restarts the agent first when it is not running.</summary>
    public RelayCommand RetryCommand { get; }

    public RelayCommand OpenSettingsCommand { get; }

    public RelayCommand GetNodeCommand { get; }

    public RelayCommand HelpCommand { get; }

    public RelayCommand StartOllamaCommand { get; }

    public RelayCommand DismissSetupCommand { get; }

    public RelayCommand OpenFolderCommand { get; }

    public RelayCommand AttachFileCommand { get; }

    public RelayCommand AttachQueryCommand { get; }

    public RelayCommand KeepAllCommand { get; }

    public RelayCommand UndoAllCommand { get; }

    public RelayCommand ToggleThreadsCommand { get; }

    public RelayCommand ClearPendingCommand { get; }

    public RelayCommand SlashMoveCommand => this.slashMoveCommand;

    public RelayCommand SlashPickCommand => this.slashPickCommand;

    public RelayCommand SlashCloseCommand => this.slashCloseCommand;

    public string Draft
    {
        get => this.draft;
        set
        {
            if (this.Set(ref this.draft, value ?? string.Empty))
            {
                this.Raise(nameof(this.IsDraftEmpty));
                this.UpdateSlash();
                this.RefreshComposer();
            }
        }
    }

    public bool IsDraftEmpty => this.draft.Length == 0;

    /// <summary>The status line: starting, working or ready with the model, or not running.</summary>
    public string Status { get => this.status; private set => this.Set(ref this.status, value); }

    /// <summary>starting, ready, error or stopped (the status dot's colour).</summary>
    public string StatusKind { get => this.statusKind; private set => this.Set(ref this.statusKind, value); }

    /// <summary>The error with the agent's last stderr lines (the setup bar's Details).</summary>
    public string StatusDetail { get => this.statusDetail; private set => this.Set(ref this.statusDetail, value); }

    /// <summary>Where the agent works, or the no-folder notice.</summary>
    public string FolderText { get => this.folderText; private set => this.Set(ref this.folderText, value); }

    public bool IsFallbackFolder
    {
        get => this.isFallbackFolder;
        private set
        {
            if (this.Set(ref this.isFallbackFolder, value))
            {
                this.Raise(nameof(this.FolderIcon));
            }
        }
    }

    public ImageMoniker FolderIcon => this.isFallbackFolder ? KnownMonikers.StatusInformation : KnownMonikers.FolderOpened;

    public bool IsBusy
    {
        get => this.isBusy;
        private set
        {
            if (this.Set(ref this.isBusy, value))
            {
                this.Raise(nameof(this.IsIdle));
                this.RefreshComposer();
            }
        }
    }

    public bool IsIdle => !this.IsBusy;

    public bool CanSend => this.ComposerState.CanSend;

    /// <summary>The composer's hint (the picked command's, or what Enter does).</summary>
    public string Placeholder => this.slash.Placeholder(this.ComposerState.Placeholder, this.IsBusy);

    public bool IsEmpty => this.Rows.Count == 0;

    public bool HasPlan => this.Plan.Count > 0;

    public bool HasChanges => this.ChangedFiles.Count > 0;

    public bool HasModels => this.Models.Count > 0;

    // Setup bar.
    public bool ShowSetup => this.setup.IsVisible;

    public string SetupTitle => this.setup.Problem.Title;

    public string SetupMessage => this.setup.Problem.Message;

    public ImageMoniker SetupIcon => SetupActions.IsBlocking(this.setup.Problem.Kind) ? KnownMonikers.StatusError : KnownMonikers.StatusWarning;

    public bool SetupGetNode => this.setup.Actions.GetNode;

    public bool SetupStartOllama => this.setup.Actions.StartOllama;

    public bool SetupOpenSettings => this.setup.Actions.OpenSettings;

    public bool SetupRetry => this.setup.Actions.Retry;

    public bool SetupRestart => this.setup.Actions.Restart;

    public bool SetupDetails => this.setup.Actions.Details && this.StatusDetail.Length > 0;

    // Chats.
    public bool ShowThreads { get => this.showThreads; private set => this.Set(ref this.showThreads, value); }

    /// <summary>The agent lists, renames and deletes saved chats (<c>_localpilot/session/*</c>).</summary>
    public bool CanManageChats { get => this.canManageChats; private set => this.Set(ref this.canManageChats, value); }

    public bool HasThreads => this.Threads.Count > 0;

    // Composer.
    public bool ShowSlashMenu => this.slash.IsOpen;

    public string PendingCommand => this.slash.PendingText;

    public bool HasPendingCommand => this.slash.Pending is not null;

    /// <summary>The query window the next message includes (its chip), or empty when none is open.</summary>
    public string CurrentQueryName { get => this.currentQueryName; private set => this.Set(ref this.currentQueryName, value); }

    public bool HasCurrentQuery => this.currentQueryName.Length > 0;

    /// <summary>Send the current query window with the next message (the toggle on its chip).</summary>
    public bool IncludeCurrentQuery { get => this.includeCurrentQuery; set => this.Set(ref this.includeCurrentQuery, value); }

    /// <summary>The conversation is not showing its newest content: show "Jump to latest".</summary>
    public bool AwayFromLatest { get => this.awayFromLatest; set => this.Set(ref this.awayFromLatest, value); }

    public string? SelectedModeId
    {
        get => this.selectedModeId;
        set
        {
            // A picker whose list is replaced pushes null back: that is no choice, keep the session's mode.
            if (!this.syncing && string.IsNullOrEmpty(value))
            {
                return;
            }

            if (this.Set(ref this.selectedModeId, value) && !this.syncing && value is not null && value != this.host.Chat.CurrentModeId)
            {
                this.RunOnUi(() => this.SwitchAsync(value, model: false));
            }
        }
    }

    public string? SelectedModelId
    {
        get => this.selectedModelId;
        set
        {
            if (!this.syncing && string.IsNullOrEmpty(value))
            {
                return;
            }

            if (this.Set(ref this.selectedModelId, value) && !this.syncing && value is not null && value != this.host.Chat.CurrentModelId)
            {
                this.RunOnUi(() => this.SwitchAsync(value, model: true));
            }
        }
    }

    private ComposerState ComposerState => Composer.Compute(this.host.Status, this.host.Chat.IsBusy, this.Draft.Trim().Length > 0 || this.slash.Pending is not null, this.Attachments.Count);

    /// <summary>Starts the agent in the background (the window opened). A failed agent waits for Retry or Restart.</summary>
    public void EnsureStarted()
    {
        // One start at a time: the window showing and a command opening it both ask.
        if (this.host.Status is AgentStatus.Stopped && Interlocked.Exchange(ref this.starting, 1) == 0)
        {
            this.RunOnUi(async () =>
            {
                try
                {
                    // The options page is created here, on the UI thread; the start itself runs in the background: finding
                    // Node.js runs `node --version` (up to 10 s per candidate) and starting the agent must not freeze SSMS.
                    _ = this.services.Options;
                    await this.StartAgentAsync();
                }
                finally
                {
                    Interlocked.Exchange(ref this.starting, 0);
                }
            });
        }
    }

    /// <summary>Starts the agent (when it is not running) and applies the default mode.</summary>
    public async Task StartAgentAsync()
    {
        await TaskScheduler.Default;
        await this.host.StartAsync().ConfigureAwait(false);
        await this.ApplyDefaultModeAsync().ConfigureAwait(false);
    }

    /// <summary>Sends a prompt; <paramref name="display"/> is the short text the conversation shows instead of a long prompt.</summary>
    public Task SendAsync(string text, string? display) =>
        this.SendRequestAsync(new ChatRequest(text, Array.Empty<JsonNode>(), display ?? text, text.StartsWith("/", StringComparison.Ordinal)));

    /// <summary>
    /// For the SQL commands (Write SQL, Format SQL): sends a prompt like <see cref="SendAsync"/>, so the turn shows in the
    /// chat, and returns its answer (the assistant text after the prompt), or null if the turn did not end normally.
    /// </summary>
    public async Task<string?> AskAsync(string text, string display)
    {
        if (this.host.Chat.IsBusy)
        {
            this.host.Chat.AddNotice("LocalPilot is still working on the last message. Press Stop (Esc), then try again.");
            return null;
        }

        await TaskScheduler.Default;
        await this.host.StartAsync().ConfigureAwait(false);
        await this.ApplyDefaultModeAsync().ConfigureAwait(false);
        var reason = await this.host.SendAsync(text, null, display).ConfigureAwait(false);
        if (reason != StopReason.EndTurn)
        {
            return null;
        }

        var items = this.host.Chat.Items;
        int last = items.Select((item, i) => (item, i)).LastOrDefault(x => x.item is UserItem).i;
        return string.Join("\n\n", items.Skip(last + 1).OfType<AssistantItem>().Select(a => a.Text));
    }

    /// <summary>The agent's <c>_localpilot/models/list</c> answer and the chat's model, for the SQL schema consent; nulls when not running.</summary>
    public async Task<(JsonNode? Models, string? CurrentModelId)> GetModelsAsync()
    {
        await TaskScheduler.Default;
        await this.host.StartAsync().ConfigureAwait(false);
        if (this.host.Status != AgentStatus.Ready || !this.host.Supports(ManageMethods.ModelsList))
        {
            return (null, this.host.Chat.CurrentModelId);
        }

        return (await this.host.CallExtensionAsync(ManageMethods.ModelsList).ConfigureAwait(false), this.host.Chat.CurrentModelId);
    }

    /// <summary>Adds a note to the conversation (the SQL commands' outcome).</summary>
    public void AddNotice(string text, bool isError = false) => this.host.Chat.AddNotice(text, isError);

    /// <summary>Puts text in the composer (after what is there), for the user to add a question to.</summary>
    public void AppendToDraft(string text)
    {
        this.Draft = this.Draft.Trim().Length == 0 ? text : this.Draft.TrimEnd() + "\n\n" + text;
    }

    /// <summary>Adds a context chip (a file, or a text such as a query); the user types the question.</summary>
    public void AddAttachment(ChatAttachment attachment)
    {
        if (this.Attachments.Any(a => a.Label == attachment.Label && string.Equals(a.Attachment.Path, attachment.Path, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        AttachmentViewModel? vm = null;
        vm = new AttachmentViewModel(attachment, new RelayCommand(_ =>
        {
            this.Attachments.Remove(vm!);
            this.RefreshComposer();
        }));
        this.Attachments.Add(vm);
        this.RefreshComposer();
    }

    /// <summary>The active document changed: the current-query chip follows it. UI thread.</summary>
    public void RefreshCurrentQuery()
    {
        this.CurrentQueryName = this.services.ActiveDocument()?.Name ?? string.Empty;
        this.Raise(nameof(this.HasCurrentQuery));
    }

    /// <summary>New chat (the toolbar, the Chats list, or the New Chat command).</summary>
    public void NewChat() => this.NewChatCommand.Execute(null);

    /// <summary>Stop (Esc, the Stop button, or the Stop command).</summary>
    public void Stop() => this.RunOnUi(this.host.StopTurnAsync);

    /// <summary>Restart LocalPilot (applies Tools &gt; Options &gt; LocalPilot).</summary>
    public Task RestartAsync() => this.RestartCoreAsync();

    public void Dispose()
    {
        // Ends the agent process; SSMS is closing (or the package is unloaded).
        this.jtf.Run(async () =>
        {
            await TaskScheduler.Default;
            await this.host.DisposeAsync().ConfigureAwait(false);
        });
    }

    private async Task<AgentLaunch> LaunchAsync(CancellationToken cancellationToken)
    {
        var options = this.services.Options;
        var (node, problem) = NodeLocator.Find(options.NodePath);
        if (node is null)
        {
            throw new InvalidOperationException(problem!.Message + (problem.Tried.Count > 0 ? $"{Environment.NewLine}Tried: {string.Join(", ", problem.Tried)}" : string.Empty));
        }

        string extensionDir = Path.GetDirectoryName(typeof(ChatPaneViewModel).Assembly.Location)!;
        string cli = Path.Combine(extensionDir, "cli", "dist", "cli.js");
        if (!File.Exists(cli))
        {
            throw new InvalidOperationException($"The bundled LocalPilot CLI is missing ({cli}). Reinstall the extension.");
        }

        string? solution = await this.services.GetSolutionDirectoryAsync().ConfigureAwait(false);
        var choice = WorkspaceFolder.Choose(solution, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Directory.Exists);
        Directory.CreateDirectory(choice.Path);
        cancellationToken.ThrowIfCancellationRequested();
        this.Post(() =>
        {
            this.IsFallbackFolder = choice.IsFallback;
            this.FolderText = choice.IsFallback ? WorkspaceFolder.NoFolderNotice : choice.Path;
        });
        this.services.Log($"Starting node {node.Version} ({node.Path}) {cli} --acp {options.ExtraArgs} in {choice.Path}");
        return AgentLaunch.ForCli(node.Path, cli, choice.Path, options.ExtraArgs);
    }

    private async Task ApplyDefaultModeAsync()
    {
        if (this.modeApplied || this.host.Status != AgentStatus.Ready)
        {
            return;
        }

        this.modeApplied = true;
        string mode = (this.services.Options.DefaultMode ?? string.Empty).Trim();
        if (this.host.Chat.Modes.Any(m => m.Id == mode) && this.host.Chat.CurrentModeId != mode)
        {
            await this.host.SetModeAsync(mode).ConfigureAwait(false);
        }
    }

    private async Task SwitchAsync(string id, bool model)
    {
        try
        {
            await TaskScheduler.Default;
            if (model)
            {
                await this.host.SetModelAsync(id).ConfigureAwait(false);
            }
            else
            {
                await this.host.SetModeAsync(id).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            this.host.Chat.AddNotice($"Could not switch to {id}: {e.Message}", isError: true);
        }
        finally
        {
            // The pickers show what the session has: the new choice, or the old one when the switch failed.
            this.Post(this.RefreshState);
        }
    }

    /// <summary>Enter or Send: picks the highlighted slash command while the list is open, else sends the composer.</summary>
    private async Task SendFromComposerAsync()
    {
        if (this.slash.EnterPicks(this.Draft))
        {
            this.PickSlash(null);
            return;
        }

        if (this.IsBusy)
        {
            return;
        }

        var current = this.IncludeCurrentQuery ? this.services.CurrentQuery() : null;
        var request = ChatRequests.Build(this.Draft, this.slash.PendingText, this.Attachments.Select(a => a.Attachment).ToList(), current, this.host.WorkingDirectory, File.Exists);
        if (request is null)
        {
            return;
        }

        this.Draft = string.Empty;
        this.slash.ClearPending(this.host.Chat.Commands, string.Empty);
        if (!request.IsCommand)
        {
            this.Attachments.Clear();
        }

        this.RaiseSlash();
        this.RefreshComposer();
        this.AwayFromLatest = false;
        this.ScrollToEndRequested?.Invoke();
        await this.SendRequestAsync(request);
    }

    /// <summary>A suggestion: the prompt, with the current query window when its chip is on.</summary>
    private async Task SendTextAsync(string text)
    {
        var current = this.IncludeCurrentQuery ? this.services.CurrentQuery() : null;
        var request = ChatRequests.Build(text, null, Array.Empty<ChatAttachment>(), current, this.host.WorkingDirectory, File.Exists);
        if (request is not null)
        {
            this.ScrollToEndRequested?.Invoke();
            await this.SendRequestAsync(request);
        }
    }

    /// <summary>Asks the view to pin the conversation to its end (a send, a suggestion, an opened chat).</summary>
    public event Action? ScrollToEndRequested;

    private async Task SendRequestAsync(ChatRequest request)
    {
        if (this.host.Chat.IsBusy)
        {
            this.host.Chat.AddNotice("LocalPilot is still working on the last message. Press Stop (Esc), then try again.");
            return;
        }

        this.lastRequest = request;
        await TaskScheduler.Default;
        try
        {
            await this.host.StartAsync().ConfigureAwait(false);
            await this.ApplyDefaultModeAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            this.services.Log($"Start failed: {e}");
            this.host.Chat.AddNotice($"Send failed: {e.Message}", isError: true, canRetry: true);
            return;
        }

        if (this.host.Chat.SessionId is { } sid && this.host.WorkingDirectory is { } cwd)
        {
            this.threads.Touch(sid, cwd, request.Text, DateTimeOffset.Now);
        }

        await this.host.SendAsync(request.Text, request.Context, request.Display).ConfigureAwait(false);
    }

    private async Task RetryAsync()
    {
        // Taken before a restart: the restart's new chat clears the rows and, with them, the last request.
        var request = this.lastRequest;
        this.setup.Clear();
        this.RaiseSetup();
        await TaskScheduler.Default;
        if (this.host.Status != AgentStatus.Ready || this.host.Chat.Models.Count == 0)
        {
            await this.RestartCoreAsync().ConfigureAwait(false);
        }

        if (request is not null && this.host.Status == AgentStatus.Ready)
        {
            await this.SendRequestAsync(request).ConfigureAwait(false);
        }
    }

    private async Task NewChatAsync()
    {
        await TaskScheduler.Default;
        if (this.host.Status == AgentStatus.Ready)
        {
            await this.host.NewChatAsync().ConfigureAwait(false);
        }
        else
        {
            await this.host.RestartAsync().ConfigureAwait(false);
        }

        this.modeApplied = false;
        await this.ApplyDefaultModeAsync().ConfigureAwait(false);
        this.RefreshThreads();
    }

    private async Task RestartCoreAsync()
    {
        await TaskScheduler.Default;
        await this.host.RestartAsync().ConfigureAwait(false);
        this.modeApplied = false;
        await this.ApplyDefaultModeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Start Ollama: the CLI's model manager starts (or installs and starts) it when the agent runs; otherwise
    /// <c>ollama serve</c> when Ollama is installed, else its download page. LocalPilot restarts to list the models.
    /// </summary>
    private async Task StartOllamaAsync()
    {
        await TaskScheduler.Default;
        if (this.host.Status == AgentStatus.Ready && this.host.Supports(ManageMethods.ModelsStartOllama))
        {
            this.host.Chat.AddNotice("Starting Ollama…");
            var outcome = ManageResult.Parse(await this.host.CallExtensionAsync(ManageMethods.ModelsStartOllama).ConfigureAwait(false));
            if (!outcome.Ok)
            {
                this.host.Chat.AddNotice($"Could not start Ollama: {outcome.Message}", isError: true);
                this.services.OpenExternal(ExecutableSearch.OllamaDownloadUrl);
                return;
            }

            await this.RestartCoreAsync().ConfigureAwait(false);
            return;
        }

        string? exe = ExecutableSearch.FindOllama(
            Environment.GetEnvironmentVariable("PATH"),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            File.Exists,
            Path.PathSeparator);
        if (exe is null)
        {
            this.services.OpenExternal(ExecutableSearch.OllamaDownloadUrl);
            return;
        }

        using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "serve") { UseShellExecute = false, CreateNoWindow = true }))
        {
        }

        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        for (int i = 0; i < 20; i++)
        {
            try
            {
                using var r = await http.GetAsync("http://localhost:11434/api/version").ConfigureAwait(false);
                if (r.IsSuccessStatusCode)
                {
                    break;
                }
            }
            catch (Exception e) when (e is System.Net.Http.HttpRequestException or TaskCanceledException)
            {
                // Not up yet.
            }

            await Task.Delay(500).ConfigureAwait(false);
        }

        await this.RestartCoreAsync().ConfigureAwait(false);
    }

    private void Copy(string text)
    {
        if (!this.services.CopyToClipboard(text))
        {
            this.host.Chat.AddNotice("Could not copy: another program is using the clipboard. Try again.", isError: true);
        }
    }

    private async Task InsertAsync(string text)
    {
        if (!await this.services.InsertIntoQueryWindowAsync(text).ConfigureAwait(true))
        {
            this.host.Chat.AddNotice("Open a query window (and place the cursor) to insert the code.");
        }
    }

    /// <summary>
    /// Apply (code block): to the file the block names (resolved in the working folder), or, when it names none, to the
    /// active query window or a file the user picks. The agent's planner decides create / replace / merge; the change is
    /// previewed in the shell's diff viewer and written after a confirmation. A file goes through the tracking file system
    /// (Changes to review: Diff, Keep, Undo); an unsaved query window is changed as one Undo step (Ctrl+Z puts it back).
    /// </summary>
    private async Task ApplyAsync(BlockViewModel? block)
    {
        if (block is null || !block.IsClosed)
        {
            return;
        }

        string? target = ChatText.ApplyTarget(block.FilePath, this.host.WorkingDirectory);
        if (target is null)
        {
            var active = this.services.ActiveDocument();
            var choices = new List<string>();
            if (active is not null)
            {
                choices.Add($"Apply to {active.Name} (the active query window)");
            }

            choices.Add("_Choose a file...");
            int pick = this.services.Choose(
                block.FilePath.Length > 0 ? $"LocalPilot cannot tell where {block.FilePath} is. Where should this code block go?" : "This code block does not name a file. Where should it go?",
                choices);
            if (pick < 0)
            {
                return;
            }

            if (active is not null && pick == 0)
            {
                if (active.Path is null)
                {
                    await this.ApplyToQueryWindowAsync(active, block.Text);
                    return;
                }

                target = active.Path;
            }
            else
            {
                target = this.services.PickFiles(this.host.WorkingDirectory, multiple: false).FirstOrDefault();
                if (target is null)
                {
                    return;
                }
            }
        }

        await this.ApplyToFileAsync(target, block.Text, block.Language);
    }

    private async Task ApplyToFileAsync(string path, string code, string language)
    {
        string name = Path.GetFileName(path);
        string? current = File.Exists(path) ? await this.host.Files.ReadTextFileAsync(path, CancellationToken.None).ConfigureAwait(true) : null;
        var plan = await this.host.PlanCodeAsync(current, code).ConfigureAwait(true);
        if (plan.Kind == "same")
        {
            this.host.Chat.AddNotice($"{name} already matches this code block.");
            return;
        }

        if (plan.Kind == "partial")
        {
            int choice = this.services.Choose(
                $"This code block looks like part of {name}, and LocalPilot cannot tell where it goes.",
                ["Ask LocalPilot to _merge it", $"_Replace all of {name}"]);
            if (choice == 0)
            {
                await this.SendAsync(ChatRequests.MergePrompt(name, path, language, code), $"Merge the code block into {name}");
                return;
            }

            if (choice != 1)
            {
                return;
            }

            plan = new CodePlan("replace", code.EndsWith("\n", StringComparison.Ordinal) ? code : code + "\n", 0, 0);
        }

        string text = plan.Text ?? code;
        if (current is not null && !this.services.ShowProposedDiff(name, current, text))
        {
            this.services.Log("Apply: SSMS has no diff service, so there is no preview.");
        }

        if (!this.services.Confirm($"{ChatText.ApplyQuestion(plan, name)} It is listed in Changes to review, where Undo puts the file back."))
        {
            return;
        }

        try
        {
            await this.host.Files.WriteTextFileAsync(path, text, CancellationToken.None).ConfigureAwait(true);
            this.host.Chat.AddNotice($"Applied the code block to {name}: review it in Changes to review.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            this.host.Chat.AddNotice($"Could not write {name}: {e.Message}", isError: true);
        }
    }

    /// <summary>Apply to an unsaved query window: its text is replaced as one Undo step, after the diff and a confirmation.</summary>
    private async Task ApplyToQueryWindowAsync(ActiveDocumentInfo window, string code)
    {
        var plan = await this.host.PlanCodeAsync(window.Text.Trim().Length == 0 ? null : window.Text, code).ConfigureAwait(true);
        if (plan.Kind == "same")
        {
            this.host.Chat.AddNotice($"{window.Name} already matches this code block.");
            return;
        }

        if (plan.Kind == "partial")
        {
            int choice = this.services.Choose(
                $"This code block looks like part of the query in {window.Name}, and LocalPilot cannot tell where it goes.",
                ["_Insert it at the cursor", $"_Replace all of {window.Name}"]);
            if (choice == 0)
            {
                await this.InsertAsync(code);
                return;
            }

            if (choice != 1)
            {
                return;
            }

            plan = new CodePlan("replace", code, 0, 0);
        }

        string text = plan.Text ?? code;
        this.services.ShowProposedDiff(window.Name, window.Text, text);
        if (!this.services.Confirm($"{ChatText.ApplyQuestion(plan, window.Name)} Ctrl+Z in the query window puts the text back."))
        {
            return;
        }

        this.host.Chat.AddNotice(this.services.ReplaceActiveDocument(text)
            ? $"Applied the code block to {window.Name}. Press Ctrl+Z in the query window to undo it."
            : $"{window.Name} is no longer the active query window (or it is read-only). Click in it and try again.");
    }

    private void PickFiles()
    {
        foreach (string path in this.services.PickFiles(this.host.WorkingDirectory, multiple: true))
        {
            this.AddAttachment(new ChatAttachment(Path.GetFileName(path), path, null));
        }
    }

    private void AttachCurrentQuery()
    {
        if (this.services.CurrentQuery() is { } q)
        {
            this.AddAttachment(q);
        }
        else
        {
            this.host.Chat.AddNotice("Open a query window first: its query becomes a chip of your next message.");
        }
    }

    private void KeepAll()
    {
        foreach (var c in this.host.Files.Changes)
        {
            this.host.Files.Forget(c.Path);
        }
    }

    private async Task UndoAsync(string path)
    {
        if (this.host.Chat.IsBusy)
        {
            this.host.Chat.AddNotice("Stop LocalPilot before undoing its changes, so it does not write the file again.");
            return;
        }

        try
        {
            if (await this.host.Files.RevertAsync(path, CancellationToken.None).ConfigureAwait(true))
            {
                this.host.Chat.AddNotice($"Undid LocalPilot's changes to {Path.GetFileName(path)}.");
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            this.host.Chat.AddNotice($"Could not undo {Path.GetFileName(path)}: {e.Message}", isError: true);
        }
    }

    private async Task UndoAllAsync()
    {
        var changes = this.host.Files.Changes;
        if (changes.Count == 0 || !this.services.Confirm($"Undo LocalPilot's changes to {changes.Count} file(s)? Each file goes back to its text from before LocalPilot changed it."))
        {
            return;
        }

        foreach (var c in changes)
        {
            await this.UndoAsync(c.Path);
        }
    }

    private void ShowDiff(string path)
    {
        var change = this.host.Files.Changes.FirstOrDefault(c => string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase));
        if (change is not null && !this.services.ShowDiff(change))
        {
            this.host.Chat.AddNotice("SSMS has no diff viewer available, so LocalPilot opened the file instead.");
            this.services.OpenFile(path);
        }
    }

    private void OpenToolLocation(int itemId)
    {
        var call = this.host.Chat.Items.OfType<ToolCallItem>().FirstOrDefault(c => c.Id == itemId);
        string? loc = call?.Locations.FirstOrDefault();
        if (loc is null)
        {
            return;
        }

        string full = Path.IsPathRooted(loc) ? loc : Path.Combine(this.host.WorkingDirectory ?? string.Empty, loc);
        if (File.Exists(full))
        {
            this.services.OpenFile(full);
        }
    }

    /// <summary>Reloads the Chats list: the agent's saved chats when it serves the session methods, else this window's own list.</summary>
    private void RefreshThreads()
    {
        int version = Interlocked.Increment(ref this.threadsVersion);
        this.RunOnUi(async () =>
        {
            IReadOnlyList<ChatThread> list;
            bool managed = false;
            string? cwd = this.host.WorkingDirectory;
            string? current = this.host.Chat.SessionId;
            await TaskScheduler.Default;
            if (this.host.Status == AgentStatus.Ready && this.host.Supports(AcpMethods.SessionList) && cwd is not null)
            {
                try
                {
                    var chats = await this.host.ListChatsAsync().ConfigureAwait(false);
                    list = chats.Where(c => c.MessageCount > 0 || c.SessionId == current).Select(c => new ChatThread(c.SessionId, c.Title, cwd, c.UpdatedAt)).ToList();
                    managed = true;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    this.services.Log($"Listing chats failed, using the local list: {e.Message}");
                    list = this.threads.For(cwd);
                }
            }
            else
            {
                list = this.threads.For(cwd);
            }

            await this.jtf.SwitchToMainThreadAsync();
            if (version != Volatile.Read(ref this.threadsVersion))
            {
                return;
            }

            this.CanManageChats = managed;
            this.Threads.Clear();
            foreach (var t in list)
            {
                string id = t.SessionId;
                string title = t.Title;
                this.Threads.Add(new ThreadViewModel(
                    title,
                    ChatText.When(t.Updated, DateTimeOffset.Now),
                    id == current,
                    managed,
                    new RelayCommand(_ => this.RunOnUi(() => this.OpenThreadAsync(id))),
                    new RelayCommand(_ => this.RunOnUi(() => this.RenameThreadAsync(id, title))),
                    new RelayCommand(_ => this.RunOnUi(() => this.DeleteThreadAsync(id, title)))));
            }

            this.Raise(nameof(this.HasThreads));
        });
    }

    private async Task OpenThreadAsync(string sessionId)
    {
        this.ShowThreads = false;
        if (sessionId == this.host.Chat.SessionId)
        {
            return;
        }

        this.ScrollToEndRequested?.Invoke();
        await TaskScheduler.Default;
        try
        {
            await this.host.LoadChatAsync(sessionId).ConfigureAwait(false);
            this.threads.Touch(sessionId, this.host.WorkingDirectory ?? string.Empty, string.Empty, DateTimeOffset.Now);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The agent no longer has it (deleted, other data folder): drop it from the list and say so.
            this.threads.Remove(sessionId);
            await this.host.NewChatAsync().ConfigureAwait(false);
            this.host.Chat.AddNotice($"That chat could not be opened: {e.Message}", isError: true);
        }

        this.modeApplied = true;
        this.RefreshThreads();
    }

    private async Task RenameThreadAsync(string sessionId, string title)
    {
        string? name = this.services.Prompt("Rename this chat:", title)?.Trim();
        if (string.IsNullOrEmpty(name) || name == title)
        {
            return;
        }

        await TaskScheduler.Default;
        await this.host.RenameChatAsync(sessionId, name!).ConfigureAwait(false);
        this.RefreshThreads();
    }

    private async Task DeleteThreadAsync(string sessionId, string title)
    {
        if (!this.services.Confirm($"Delete the chat \"{title}\"? Its messages are removed for SSMS, Visual Studio, VS Code and the CLI."))
        {
            return;
        }

        await TaskScheduler.Default;
        await this.host.DeleteChatAsync(sessionId).ConfigureAwait(false);
        this.threads.Remove(sessionId);
        this.RefreshThreads();
    }

    private void MoveSlash(int delta)
    {
        this.slash.Move(delta);
        this.SyncSlashSelection();
    }

    private void PickSlash(SlashItemViewModel? item)
    {
        if (this.slash.Pick(item?.Command))
        {
            this.draft = string.Empty;
            this.Raise(nameof(this.Draft));
            this.Raise(nameof(this.IsDraftEmpty));
            this.slash.Update(this.host.Chat.Commands, string.Empty);
            this.RaiseSlash();
            this.RefreshComposer();
        }
    }

    private void CloseSlash()
    {
        this.slash.Close(this.host.Chat.Commands, this.Draft);
        this.RaiseSlash();
        this.RefreshComposer();
    }

    /// <summary>Refilters the command list from the text (only a lone <c>/word</c> being typed opens it).</summary>
    private void UpdateSlash()
    {
        this.slash.Update(this.host.Chat.Commands, this.Draft);
        this.RaiseSlash();
    }

    private void RaiseSlash()
    {
        if (!this.slash.Matches.Select(m => m.Name).SequenceEqual(this.SlashMatches.Select(m => m.Command.Name)))
        {
            this.SlashMatches.Clear();
            foreach (var m in this.slash.Matches)
            {
                SlashItemViewModel? vm = null;
                vm = new SlashItemViewModel(m, new RelayCommand(_ => this.PickSlash(vm)));
                this.SlashMatches.Add(vm);
            }
        }

        this.SyncSlashSelection();
        this.Raise(nameof(this.ShowSlashMenu));
        this.Raise(nameof(this.PendingCommand));
        this.Raise(nameof(this.HasPendingCommand));
        this.Raise(nameof(this.Placeholder));
        this.slashMoveCommand.Refresh();
        this.slashPickCommand.Refresh();
        this.slashCloseCommand.Refresh();
    }

    private void SyncSlashSelection()
    {
        for (int i = 0; i < this.SlashMatches.Count; i++)
        {
            this.SlashMatches[i].IsSelected = i == this.slash.Index;
        }
    }

    private void FileChanged(ChangedFile change)
    {
        if (!this.files.TryGetValue(change.Path, out var vm))
        {
            string path = change.Path;
            vm = new ChangedFileViewModel(
                path,
                ChatText.ChangeFolder(path, this.host.WorkingDirectory),
                new RelayCommand(_ => this.ShowDiff(path)),
                new RelayCommand(_ => this.services.OpenFile(path)),
                new RelayCommand(_ => this.host.Files.Forget(path)),
                new RelayCommand(_ => this.RunOnUi(() => this.UndoAsync(path))));
            this.files[path] = vm;
            this.ChangedFiles.Add(vm);
            this.Raise(nameof(this.HasChanges));
        }

        vm.Summary = ChatText.ChangeSummary(change);
    }

    private void Add(ChatItem item)
    {
        RowViewModel? row = item switch
        {
            UserItem u => new UserRowViewModel(u.Id, u.Text),
            AssistantItem a => new AssistantRowViewModel(a.Id, this.CopyCommand, this.InsertCommand, this.ApplyCommand),
            ThoughtItem t => new ThoughtRowViewModel(t.Id),
            ToolCallItem t => new ToolRowViewModel(t.Id, new RelayCommand(_ => this.OpenToolLocation(t.Id))),
            PermissionItem p => new PermissionRowViewModel(
                p.Id,
                p.Request.Title,
                p.Request.Detail,
                ApprovalChoices.For(p.Request.Options)
                    .Select(c => new ApprovalButton(c.Label, c.Tooltip, c.IsAllow, new RelayCommand(_ => this.host.Chat.Respond(p.Id, c.OptionId))))
                    .ToList()),
            NoticeItem n => new NoticeRowViewModel(n.Id, n.Text, n.IsError),
            _ => null,
        };
        if (row is null)
        {
            return;
        }

        this.rows[item.Id] = row;
        this.Rows.Add(row);
        this.Change(item);
        this.Raise(nameof(this.IsEmpty));
        if (item is PermissionItem)
        {
            // An approval waits for the user: bring the chat forward so a hidden window does not leave the agent waiting.
            this.ApprovalRequested?.Invoke();
        }
    }

    /// <summary>An approval card arrived (the package shows the window).</summary>
    public event Action? ApprovalRequested;

    private void Change(ChatItem item)
    {
        if (!this.rows.TryGetValue(item.Id, out var row))
        {
            return;
        }

        switch ((item, row))
        {
            case (UserItem u, UserRowViewModel vm):
                vm.Text = u.Text;
                break;
            case (AssistantItem a, AssistantRowViewModel vm):
                vm.Update(a.Text);
                vm.IsStreaming = a.IsStreaming;
                if (ChatText.IsErrorAnswer(a.Text, a.IsStreaming))
                {
                    vm.IsError = true;
                    vm.RetryCommand ??= this.RetryCommand;
                    if (SetupProblems.IsModelServerDown(a.Text))
                    {
                        this.setup.OnModelServerDown(ChatText.ErrorPart(a.Text));
                        this.RaiseSetup();
                    }
                }

                break;
            case (ThoughtItem t, ThoughtRowViewModel vm):
                vm.Text = t.Text;
                break;
            case (ToolCallItem t, ToolRowViewModel vm):
                vm.Title = t.Title;
                vm.Status = t.Status;
                vm.Detail = t.Output ?? string.Empty;
                vm.HasLocation = t.Locations.Count > 0;
                break;
            case (PermissionItem p, PermissionRowViewModel vm):
                vm.IsPending = p.State == PermissionState.Pending;
                vm.StatusText = ApprovalChoices.StatusText(p.State, p.Choice);
                break;
            case (NoticeItem n, NoticeRowViewModel vm):
                if (n.IsError)
                {
                    if (n.CanRetry)
                    {
                        vm.RetryCommand ??= this.RetryCommand;
                    }

                    if (SetupProblems.IsModelServerDown(n.Text))
                    {
                        this.setup.OnModelServerDown(n.Text);
                        this.RaiseSetup();
                    }
                }

                break;
        }
    }

    private void Clear()
    {
        this.rows.Clear();
        this.Rows.Clear();
        this.files.Clear();
        this.ChangedFiles.Clear();
        this.Plan.Clear();
        this.lastRequest = null;
        this.AwayFromLatest = false;
        this.Raise(nameof(this.IsEmpty));
        this.Raise(nameof(this.HasChanges));
        this.Raise(nameof(this.HasPlan));
    }

    private void RefreshStatus()
    {
        var s = this.host.Status;
        this.StatusKind = s.ToString().ToLowerInvariant();
        this.StatusDetail = s == AgentStatus.Error ? this.host.StatusDetail : string.Empty;
        this.RefreshStatusLine();
        this.setup.OnStatus(s, this.host.StatusDetail, this.host.Chat.Models.Count);
        this.RaiseSetup();
        this.RefreshComposer();
        if (s == AgentStatus.Ready)
        {
            this.RefreshThreads();
        }
    }

    private void RefreshStatusLine()
    {
        string? model = this.host.Chat.Models.FirstOrDefault(m => m.Id == this.host.Chat.CurrentModelId)?.Name ?? this.host.Chat.CurrentModelId;
        this.Status = ChatText.Status(this.host.Status, this.host.Chat.IsBusy, model, this.host.StatusDetail);
    }

    private void RaiseSetup()
    {
        this.Raise(nameof(this.ShowSetup));
        this.Raise(nameof(this.SetupTitle));
        this.Raise(nameof(this.SetupMessage));
        this.Raise(nameof(this.SetupIcon));
        this.Raise(nameof(this.SetupGetNode));
        this.Raise(nameof(this.SetupStartOllama));
        this.Raise(nameof(this.SetupOpenSettings));
        this.Raise(nameof(this.SetupRetry));
        this.Raise(nameof(this.SetupRestart));
        this.Raise(nameof(this.SetupDetails));
    }

    private void RefreshState()
    {
        var chat = this.host.Chat;
        this.IsBusy = chat.IsBusy;
        this.syncing = true;
        try
        {
            Sync(this.Modes, chat.Modes);
            Sync(this.Models, chat.Models);
            this.selectedModeId = chat.CurrentModeId;
            this.selectedModelId = chat.CurrentModelId;
            this.Raise(nameof(this.SelectedModeId));
            this.Raise(nameof(this.SelectedModelId));
        }
        finally
        {
            this.syncing = false;
        }

        this.Raise(nameof(this.HasModels));
        this.RefreshStatusLine();
        if (this.setup.OnStatus(this.host.Status, this.host.StatusDetail, chat.Models.Count))
        {
            this.RaiseSetup();
        }

        this.UpdateSlash();
        this.RefreshComposer();
    }

    private void RefreshComposer()
    {
        this.Raise(nameof(this.CanSend));
        this.Raise(nameof(this.Placeholder));
        this.sendCommand.Refresh();
        this.stopCommand.Refresh();
    }

    private static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> source)
    {
        if (target.SequenceEqual(source))
        {
            return;
        }

        target.Clear();
        foreach (var x in source)
        {
            target.Add(x);
        }
    }

    /// <summary>Runs a view change on the UI thread.</summary>
    private void Post(Action change) => this.RunOnUi(() =>
    {
        change();
        return Task.CompletedTask;
    });

    /// <summary>Runs work that starts on the UI thread; errors become a notice in the chat instead of being lost.</summary>
    private void RunOnUi(Func<Task> work)
    {
        _ = this.jtf.RunAsync(async () =>
        {
            await this.jtf.SwitchToMainThreadAsync();
            try
            {
                await work().ConfigureAwait(true);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                this.services.Log($"Error: {e}");
                this.host.Chat.AddNotice(e.Message, isError: true);
            }
        });
    }
}
