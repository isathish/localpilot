using System.ComponentModel.Design;
using System.Diagnostics;
using LocalPilot.Acp.Chat;
using LocalPilot.Acp.Hosting;
using LocalPilot.Acp.Text;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.TaskStatusCenter;
using Microsoft.VisualStudio.Threading;
using Task = System.Threading.Tasks.Task;

namespace LocalPilot.Ssms.Native;

/// <summary>What the native surfaces need from the package.</summary>
internal interface INativeHost
{
    JoinableTaskFactory JoinableTaskFactory { get; }

    EnvDTE80.DTE2? Dte { get; }

    /// <summary>Shows (and starts) the chat.</summary>
    Task ShowChatAsync();

    /// <summary>The chat tool window's frame if it was created (UI thread).</summary>
    IVsWindowFrame? ChatFrame { get; }

    void RestartAgent();

    void NewChat();

    void StopTurn();

    void OpenOptions();

    void ShowOutput();

    Task SendAsync(string text, string display);

    void Log(string line);
}

/// <summary>
/// LocalPilot in SSMS's own UI, in process: the status bar (state, model, animation), a LocalPilot toolbar with a
/// status button (click opens the chat), InfoBars (a setup problem on the chat window; an approval waiting while the
/// chat is hidden and "updated to …" on the main window), the running turn in the Task Status Center, Output pane
/// lines for each change, and Fix Errors with LocalPilot from the Error List. Everything follows the one
/// <see cref="AgentHost"/> the chat uses.
/// </summary>
internal sealed class SsmsNative : IDisposable
{
    private readonly INativeHost owner;
    private readonly AgentHost host;
    private readonly StatusBar statusBar;
    private readonly TurnProgress turn;
    private readonly IVsInfoBarUIFactory? infoBars;
    private readonly IVsShell? shell;
    private readonly InfoBarSlot setupBar = new();
    private readonly InfoBarSlot approvalBar = new();
    private readonly InfoBarSlot updateBar = new();
    private readonly OleMenuCommand? statusCommand;
    private ActivityDisplay current = AgentActivities.Describe(AgentActivity.Stopped, null);
    private int queued;
    private bool disposed;

    private SsmsNative(INativeHost owner, AgentHost host, IVsStatusbar? statusBar, IVsTaskStatusCenterService? tasks, IVsInfoBarUIFactory? infoBars, IVsShell? shell, OleMenuCommandService? commands)
    {
        this.owner = owner;
        this.host = host;
        this.statusBar = new StatusBar(statusBar);
        this.turn = new TurnProgress(tasks, () => host.StopTurnAsync());
        this.infoBars = infoBars;
        this.shell = shell;
        if (commands is not null)
        {
            this.statusCommand = new OleMenuCommand((_, _) => this.Run(owner.ShowChatAsync), new CommandID(PackageIds.CommandSet, PackageIds.AgentStatus))
            {
                Text = this.current.Text,
            };
            commands.AddCommand(this.statusCommand);
            commands.AddCommand(new MenuCommand((_, _) => this.Run(this.FixErrorsAsync), new CommandID(PackageIds.CommandSet, PackageIds.FixErrors)));
            commands.AddCommand(new MenuCommand((_, _) => owner.ShowOutput(), new CommandID(PackageIds.CommandSet, PackageIds.ShowOutput)));
            commands.AddCommand(new MenuCommand((_, _) => OpenUrl(WhatsNew.ReleaseNotesUrl), new CommandID(PackageIds.CommandSet, PackageIds.WhatsNew)));
            commands.AddCommand(new MenuCommand((_, _) => owner.OpenOptions(), new CommandID(PackageIds.CommandSet, PackageIds.OpenOptions)));
            commands.AddCommand(new MenuCommand((_, _) => owner.NewChat(), new CommandID(PackageIds.CommandSet, PackageIds.NewChat)));
            commands.AddCommand(new MenuCommand((_, _) => owner.StopTurn(), new CommandID(PackageIds.CommandSet, PackageIds.StopTurn)));
        }

        // The chat raises its events under its lock: only queue a refresh here.
        host.StatusChanged += this.Queue;
        host.Chat.StateChanged += this.Queue;
        host.Chat.ItemAdded += this.OnItem;
        host.Chat.ItemChanged += this.OnItem;
    }

    /// <summary>Gets the shell services (UI thread), registers the commands and shows the current state.</summary>
    public static async Task<SsmsNative> CreateAsync(AsyncPackage package, INativeHost owner, AgentHost host, OleMenuCommandService? commands, CancellationToken cancellationToken)
    {
        await package.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
        var statusBar = await package.GetServiceAsync(typeof(SVsStatusbar)) as IVsStatusbar;
        var tasks = await package.GetServiceAsync(typeof(SVsTaskStatusCenterService)) as IVsTaskStatusCenterService;
        var infoBars = await package.GetServiceAsync(typeof(SVsInfoBarUIFactory)) as IVsInfoBarUIFactory;
        var shell = await package.GetServiceAsync(typeof(SVsShell)) as IVsShell;
        await package.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
        var native = new SsmsNative(owner, host, statusBar, tasks, infoBars, shell, commands);
        native.AnnounceUpdate();
        native.Queue();
        return native;
    }

    /// <summary>The chat window was shown: an approval bar on the main window is no longer needed.</summary>
    public void ChatShown() => this.Queue();

    public void Dispose()
    {
        if (this.disposed)
        {
            return;
        }

        this.disposed = true;
        this.host.StatusChanged -= this.Queue;
        this.host.Chat.StateChanged -= this.Queue;
        this.host.Chat.ItemAdded -= this.OnItem;
        this.host.Chat.ItemChanged -= this.OnItem;
        this.turn.Complete();
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // No browser registered: nothing else to do.
        }
    }

    private void OnItem(ChatItem item)
    {
        if (item is PermissionItem)
        {
            this.Queue();
        }
    }

    private void Queue()
    {
        // Coalesce bursts (a streaming turn changes state often).
        if (this.disposed || Interlocked.Exchange(ref this.queued, 1) == 1)
        {
            return;
        }

        _ = this.owner.JoinableTaskFactory.RunAsync(this.RefreshSoonAsync);
    }

    private async Task RefreshSoonAsync()
    {
        await Task.Delay(100).ConfigureAwait(false);
        Interlocked.Exchange(ref this.queued, 0);
        await this.owner.JoinableTaskFactory.SwitchToMainThreadAsync();
        this.Refresh();
    }

    private void Run(Func<Task> work) => _ = this.owner.JoinableTaskFactory.RunAsync(async () =>
    {
        try
        {
            await work();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            this.owner.Log($"Error: {e.Message}");
        }
    });

    private void Refresh()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (this.disposed)
        {
            return;
        }

        try
        {
            var chat = this.host.Chat;
            var pending = chat.PendingPermissions;
            var activity = AgentActivities.From(this.host.Status, chat.IsBusy, pending.Count);
            string? model = AgentActivities.ModelName(chat.Models, chat.CurrentModelId);
            string? approval = pending.FirstOrDefault()?.Request.Title;
            string? detail = activity switch
            {
                AgentActivity.WaitingForApproval => approval,
                AgentActivity.Error => this.host.StatusDetail,
                _ => null,
            };
            var next = AgentActivities.Describe(activity, model, detail);
            var previous = this.current;
            this.current = next;

            if (previous != next)
            {
                this.statusBar.Show(next);
                if (this.statusCommand is not null)
                {
                    this.statusCommand.Text = next.Text;
                }

                if (AgentActivities.TransitionLine(previous.Activity, next.Activity, model, detail) is { } line)
                {
                    this.owner.Log(line);
                }
            }

            if (activity is AgentActivity.Working or AgentActivity.WaitingForApproval)
            {
                this.turn.Update(AgentActivities.ProgressText(activity, model, approval));
            }
            else
            {
                this.turn.Complete();
            }

            this.RefreshApprovalBar(activity, approval, pending.FirstOrDefault()?.Id);
            this.RefreshSetupBar();
        }
        catch (Exception e)
        {
            this.owner.Log($"Status update failed: {e.Message}");
        }
    }

    /// <summary>An approval waits and the chat is not on screen: a bar on the main window brings it forward.</summary>
    private void RefreshApprovalBar(AgentActivity activity, string? title, int? itemId)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        bool chatOnScreen = this.owner.ChatFrame is { } frame && Microsoft.VisualStudio.ErrorHandler.Succeeded(frame.IsOnScreen(out int onScreen)) && onScreen != 0;
        if (activity != AgentActivity.WaitingForApproval || chatOnScreen || itemId is null)
        {
            this.approvalBar.Close();
            return;
        }

        string key = "approval:" + itemId;
        if (this.approvalBar.Key == key || this.approvalBar.DismissedKey == key)
        {
            return;
        }

        this.approvalBar.Show(
            InfoBarSlot.MainWindowHost(this.shell),
            this.infoBars,
            key,
            "LocalPilot is waiting for your approval" + (string.IsNullOrWhiteSpace(title) ? "." : $": {title}"),
            KnownMonikers.StatusPaused,
            new InfoBarAction("Review in the chat", () => this.Run(this.owner.ShowChatAsync), IsButton: true));
    }

    /// <summary>A setup problem (Node.js missing, the agent stopped, no models): a bar on the chat window with the fix.</summary>
    private void RefreshSetupBar()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var problem = SetupProblems.FromStatus(this.host.Status, this.host.StatusDetail, this.host.Chat.Models.Count);
        if (problem.Kind == SetupProblemKind.None)
        {
            this.setupBar.Close();
            this.setupBar.ResetDismissed();
            return;
        }

        string key = problem.Kind + ":" + problem.Message;
        if (this.setupBar.Key == key || this.setupBar.DismissedKey == key)
        {
            return;
        }

        var actions = new List<InfoBarAction>();
        if (problem.Kind == SetupProblemKind.NodeMissing)
        {
            actions.Add(new InfoBarAction("Download Node.js", () => OpenUrl(NodeLocator.DownloadUrl), IsButton: true));
        }

        if (problem.Kind is SetupProblemKind.NoModels or SetupProblemKind.NoModelServer)
        {
            actions.Add(new InfoBarAction("Download Ollama", () => OpenUrl("https://ollama.com/download")));
        }

        actions.Add(new InfoBarAction(problem.Kind == SetupProblemKind.NoModels ? "Retry" : "Restart LocalPilot", this.owner.RestartAgent, IsButton: problem.Kind != SetupProblemKind.NodeMissing));
        actions.Add(new InfoBarAction("Options", this.owner.OpenOptions));
        actions.Add(new InfoBarAction("Show log", this.owner.ShowOutput));

        // On the chat window when it exists (the problem is about it), else on the main window.
        var target = InfoBarSlot.FrameHost(this.owner.ChatFrame) ?? InfoBarSlot.MainWindowHost(this.shell);
        this.setupBar.Show(target, this.infoBars, key, $"{problem.Title}: {problem.Message}", KnownMonikers.StatusWarning, actions.ToArray());
    }

    /// <summary>Once after an update: "LocalPilot was updated to 1.14.0." with a link to the release notes (no telemetry).</summary>
    private void AnnounceUpdate()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        string version = typeof(SsmsNative).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        string state = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalPilot", "ssms-version.txt");
        if (!WhatsNew.CheckAndRecord(state, version))
        {
            return;
        }

        this.owner.Log(WhatsNew.Notice(version) + " Release notes: " + WhatsNew.ReleaseNotesUrl);
        this.updateBar.Show(
            InfoBarSlot.MainWindowHost(this.shell),
            this.infoBars,
            "update:" + version,
            WhatsNew.Notice(version),
            KnownMonikers.StatusInformation,
            new InfoBarAction("What's new", () =>
            {
                OpenUrl(WhatsNew.ReleaseNotesUrl);
                this.updateBar.Close();
            }));
    }

    /// <summary>
    /// Fix Errors with LocalPilot: the Error List's errors and warnings (those of the active query when it has any),
    /// with the query's text, sent to the chat.
    /// </summary>
    private async Task FixErrorsAsync()
    {
        await this.owner.JoinableTaskFactory.SwitchToMainThreadAsync();
        var dte = this.owner.Dte;
        if (dte is null)
        {
            return;
        }

        var all = ErrorListReader.Read(dte);
        string? active = ErrorListReader.ActiveDocumentPath(dte);
        var forActive = active is null ? Array.Empty<ErrorListEntry>() : ErrorListPrompt.Select(all, active);
        var selected = forActive.Count > 0 ? forActive : ErrorListPrompt.Select(all);
        string subject = forActive.Count > 0 ? System.IO.Path.GetFileName(active!) : "the open queries";
        string? prompt = ErrorListPrompt.Build(selected, subject);
        if (prompt is null)
        {
            VsShellUtilities.ShowMessageBox(
                (IServiceProvider)ServiceProvider.GlobalProvider,
                "The Error List has no errors or warnings to fix.",
                "LocalPilot",
                OLEMSGICON.OLEMSGICON_INFO,
                OLEMSGBUTTON.OLEMSGBUTTON_OK,
                OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
            return;
        }

        if (forActive.Count > 0 && QueryWindow.Read(dte) is { } query)
        {
            prompt += "\n\n" + LocalPilot.Acp.Sql.SqlPrompts.Attach(query);
        }

        await this.owner.ShowChatAsync();
        await this.owner.SendAsync(prompt, $"Fix {selected.Count} Error List {(selected.Count == 1 ? "item" : "items")} in {subject}");
    }
}
