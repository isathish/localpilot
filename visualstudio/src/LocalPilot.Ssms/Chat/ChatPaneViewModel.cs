using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json.Nodes;
using LocalPilot.Acp.Chat;
using LocalPilot.Acp.FileSystem;
using LocalPilot.Acp.Hosting;
using LocalPilot.Acp.Management;
using LocalPilot.Acp.Protocol;
using LocalPilot.Acp.Workspace;
using Microsoft.VisualStudio.Threading;

namespace LocalPilot.Ssms.Chat;

/// <summary>What the chat needs from SSMS: settings, the folder to work in, and the query window.</summary>
public interface IChatHostServices
{
    SsmsOptions Options { get; }

    /// <summary>The open solution's or folder's directory, if any (SSMS usually has none).</summary>
    Task<string?> GetSolutionDirectoryAsync();

    /// <summary>Inserts text at the caret of the active query window (replacing its selection); false if there is none.</summary>
    Task<bool> InsertIntoQueryWindowAsync(string text);

    void CopyToClipboard(string text);

    void Log(string line);
}

/// <summary>
/// The SSMS chat: one <see cref="AgentHost"/> (the bundled CLI over ACP) and the rows of its conversation for the WPF
/// tool window. The host raises its events on background threads; every view change is moved to the UI thread.
/// </summary>
public sealed class ChatPaneViewModel : Observable, IDisposable
{
    private readonly JoinableTaskFactory jtf;
    private readonly IChatHostServices services;
    private readonly AgentHost host;
    private readonly Dictionary<int, RowViewModel> rows = new();
    private readonly RelayCommand sendCommand;
    private readonly RelayCommand stopCommand;
    private string draft = string.Empty;
    private string status = "Not started";
    private string statusDetail = string.Empty;
    private bool isBusy;
    private bool modeApplied;
    private string? selectedModeId;
    private string? selectedModelId;

    public ChatPaneViewModel(JoinableTaskFactory jtf, IChatHostServices services, string clientVersion)
    {
        this.jtf = jtf;
        this.services = services;
        this.host = new AgentHost(this.LaunchAsync, new DiskFileSystem(), clientVersion);
        this.CopyCommand = new RelayCommand(p => this.services.CopyToClipboard(p as string ?? string.Empty));
        this.InsertCommand = new RelayCommand(p => this.RunOnUi(() => this.InsertAsync(p as string ?? string.Empty)));
        this.sendCommand = new RelayCommand(_ => this.RunOnUi(() => this.SendAsync(this.Draft.Trim(), null, clearDraft: true)), _ => this.CanSend);
        this.stopCommand = new RelayCommand(_ => this.RunOnUi(this.host.StopTurnAsync), _ => this.IsBusy);
        this.NewChatCommand = new RelayCommand(_ => this.RunOnUi(this.NewChatAsync));
        this.RestartCommand = new RelayCommand(_ => this.RunOnUi(this.RestartAsync));

        this.host.StatusChanged += () => this.Post(this.RefreshStatus);
        this.host.Log += line => this.services.Log(line);
        var chat = this.host.Chat;
        chat.ItemAdded += item => this.Post(() => this.Add(item));
        chat.ItemChanged += item => this.Post(() => this.Change(item));
        chat.Cleared += () => this.Post(this.Clear);
        chat.StateChanged += () => this.Post(this.RefreshState);
    }

    public ObservableCollection<RowViewModel> Rows { get; } = new();

    public ObservableCollection<SessionMode> Modes { get; } = new();

    public ObservableCollection<ModelChoice> Models { get; } = new();

    public RelayCommand CopyCommand { get; }

    public RelayCommand InsertCommand { get; }

    public RelayCommand SendCommand => this.sendCommand;

    public RelayCommand StopCommand => this.stopCommand;

    public RelayCommand NewChatCommand { get; }

    public RelayCommand RestartCommand { get; }

    public string Draft
    {
        get => this.draft;
        set
        {
            if (this.Set(ref this.draft, value ?? string.Empty))
            {
                this.RefreshComposer();
            }
        }
    }

    public string Status { get => this.status; private set => this.Set(ref this.status, value); }

    public string StatusDetail { get => this.statusDetail; private set => this.Set(ref this.statusDetail, value); }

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

    public bool CanSend => Composer.Compute(this.host.Status, this.host.Chat.IsBusy, this.Draft.Trim().Length > 0, 0).CanSend;

    public string Placeholder => Composer.Compute(this.host.Status, this.host.Chat.IsBusy, this.Draft.Trim().Length > 0, 0).Placeholder;

    public bool IsEmpty => this.Rows.Count == 0;

    public string? SelectedModeId
    {
        get => this.selectedModeId;
        set
        {
            if (this.Set(ref this.selectedModeId, value) && value is not null && value != this.host.Chat.CurrentModeId)
            {
                this.RunOnUi(() => this.host.SetModeAsync(value));
            }
        }
    }

    public string? SelectedModelId
    {
        get => this.selectedModelId;
        set
        {
            if (this.Set(ref this.selectedModelId, value) && value is not null && value != this.host.Chat.CurrentModelId)
            {
                this.RunOnUi(() => this.host.SetModelAsync(value));
            }
        }
    }

    /// <summary>Starts the agent in the background (the window opened).</summary>
    public void EnsureStarted()
    {
        if (this.host.Status is AgentStatus.Stopped)
        {
            this.RunOnUi(async () =>
            {
                await this.host.StartAsync().ConfigureAwait(true);
                await this.ApplyDefaultModeAsync().ConfigureAwait(true);
            });
        }
    }

    /// <summary>Sends a prompt; <paramref name="display"/> is the short text the conversation shows instead of a long prompt.</summary>
    public async Task SendAsync(string text, string? display, bool clearDraft = false)
    {
        if (text.Length == 0)
        {
            return;
        }

        if (this.host.Chat.IsBusy)
        {
            this.host.Chat.AddNotice("LocalPilot is still working on the last message. Press Stop (Esc), then try again.");
            return;
        }

        if (clearDraft)
        {
            this.Draft = string.Empty;
        }

        await TaskScheduler.Default;
        await this.host.StartAsync().ConfigureAwait(false);
        await this.ApplyDefaultModeAsync().ConfigureAwait(false);
        await this.host.SendAsync(text, null, display).ConfigureAwait(false);
    }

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
        if (this.host.Chat.Modes.Any(m => m.Id == mode))
        {
            await this.host.SetModeAsync(mode).ConfigureAwait(false);
        }
    }

    private async Task NewChatAsync()
    {
        await TaskScheduler.Default;
        await this.host.NewChatAsync().ConfigureAwait(false);
        this.modeApplied = false;
        await this.ApplyDefaultModeAsync().ConfigureAwait(false);
    }

    private async Task RestartAsync()
    {
        await TaskScheduler.Default;
        await this.host.RestartAsync().ConfigureAwait(false);
        this.modeApplied = false;
        await this.ApplyDefaultModeAsync().ConfigureAwait(false);
    }

    private async Task InsertAsync(string text)
    {
        if (!await this.services.InsertIntoQueryWindowAsync(text).ConfigureAwait(true))
        {
            this.host.Chat.AddNotice("Open a query window (and place the cursor) to insert the code.", isError: false);
        }
    }

    private void Add(ChatItem item)
    {
        RowViewModel? row = item switch
        {
            UserItem u => new UserRowViewModel(u.Id, u.Text),
            AssistantItem a => new AssistantRowViewModel(a.Id, this.CopyCommand, this.InsertCommand),
            ThoughtItem t => new ThoughtRowViewModel(t.Id),
            ToolCallItem t => new ToolRowViewModel(t.Id),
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
    }

    private void Change(ChatItem item)
    {
        if (!this.rows.TryGetValue(item.Id, out var row))
        {
            return;
        }

        switch ((item, row))
        {
            case (AssistantItem a, AssistantRowViewModel vm):
                vm.Update(a.Text);
                vm.IsStreaming = a.IsStreaming;
                break;
            case (ThoughtItem t, ThoughtRowViewModel vm):
                vm.Text = t.Text;
                break;
            case (ToolCallItem t, ToolRowViewModel vm):
                vm.Title = t.Title;
                vm.Status = t.Status;
                break;
            case (PermissionItem p, PermissionRowViewModel vm):
                vm.IsPending = p.State == PermissionState.Pending;
                vm.StatusText = ApprovalChoices.StatusText(p.State, p.Choice);
                break;
        }
    }

    private void Clear()
    {
        this.rows.Clear();
        this.Rows.Clear();
        this.Raise(nameof(this.IsEmpty));
    }

    private void RefreshStatus()
    {
        this.Status = this.host.Status switch
        {
            AgentStatus.Starting => "Starting…",
            AgentStatus.Ready => "Ready",
            AgentStatus.Error => "Not running",
            _ => "Not started",
        };
        this.StatusDetail = this.host.StatusDetail;
        this.RefreshComposer();
    }

    private void RefreshState()
    {
        var chat = this.host.Chat;
        this.IsBusy = chat.IsBusy;
        Sync(this.Modes, chat.Modes);
        Sync(this.Models, chat.Models);
        this.selectedModeId = chat.CurrentModeId;
        this.selectedModelId = chat.CurrentModelId;
        this.Raise(nameof(this.SelectedModeId));
        this.Raise(nameof(this.SelectedModelId));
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
