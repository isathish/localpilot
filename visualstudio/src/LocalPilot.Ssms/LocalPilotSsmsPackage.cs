using System.ComponentModel.Design;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using EnvDTE;
using EnvDTE80;
using LocalPilot.Acp.Chat;
using LocalPilot.Acp.FileSystem;
using LocalPilot.Acp.Hosting;
using LocalPilot.Acp.Sql;
using LocalPilot.Ssms.Chat;
using LocalPilot.Ssms.Editor;
using LocalPilot.Ssms.Native;
using LocalPilot.Ssms.Settings;
using LocalPilot.Ssms.Ui;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;

namespace LocalPilot.Ssms;

/// <summary>
/// LocalPilot in SQL Server Management Studio: the chat tool window, the LocalPilot Settings page, Tools > Options >
/// LocalPilot, and the query window commands. Loads on first use (a command or a restored tool window). It is also the
/// chat's link to SSMS (<see cref="IChatHostServices"/>): the query window through DTE, dialogs, the shell's diff viewer.
/// </summary>
[PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
[InstalledProductRegistration("LocalPilot", "The AI agent that runs on your machine.", "1.0")]
[ProvideMenuResource("Menus.ctmenu", 1)]
[ProvideToolWindow(typeof(ChatToolWindow), Style = VsDockStyle.Tabbed, Window = ToolWindowGuids.SolutionExplorer, Orientation = ToolWindowOrientation.Right)]
[ProvideToolWindow(typeof(SettingsToolWindow), Style = VsDockStyle.MDI, MultiInstances = false)]
[ProvideOptionPage(typeof(SsmsOptions), "LocalPilot", "General", 0, 0, true)]
[ProvideOptionPage(typeof(SsmsAppearanceOptions), "LocalPilot", "Chat position and appearance", 0, 0, true)]
[ProvideOptionPage(typeof(Sql.SqlOptions), "LocalPilot", "SQL", 0, 0, true)]
[Guid(PackageIds.PackageGuidString)]
public sealed class LocalPilotSsmsPackage : AsyncPackage, IChatHostServices, INativeHost
{
    private DTE2? dte;
    private IVsOutputWindowPane? output;
    private ChatPaneViewModel? viewModel;
    private SsmsNative? native;
    private SettingsPaneViewModel? settings;
    private WindowEvents? windowEvents;

    public SsmsOptions Options => (SsmsOptions)this.GetDialogPage(typeof(SsmsOptions));

    private ChatPaneViewModel ViewModel => this.viewModel ??= this.CreateViewModel();

    private SettingsPaneViewModel SettingsViewModel => this.settings ??= this.CreateSettings();

    public override IVsAsyncToolWindowFactory? GetAsyncToolWindowFactory(Guid toolWindowType) =>
        toolWindowType == typeof(ChatToolWindow).GUID || toolWindowType == typeof(SettingsToolWindow).GUID ? this : null;

    public async Task<string?> GetSolutionDirectoryAsync()
    {
        await this.JoinableTaskFactory.SwitchToMainThreadAsync(this.DisposalToken);
        return this.dte is null ? null : QueryWindow.SolutionDirectory(this.dte);
    }

    public async Task<bool> InsertIntoQueryWindowAsync(string text)
    {
        await this.JoinableTaskFactory.SwitchToMainThreadAsync(this.DisposalToken);
        return this.dte is not null && QueryWindow.Insert(this.dte, text);
    }

    public bool CopyToClipboard(string text)
    {
        try
        {
            System.Windows.Clipboard.SetText(text);
            return true;
        }
        catch (COMException)
        {
            // The clipboard is busy (another app holds it).
            return false;
        }
    }

    public void Log(string line)
    {
        _ = this.JoinableTaskFactory.RunAsync(async () =>
        {
            await this.JoinableTaskFactory.SwitchToMainThreadAsync();
            this.output?.OutputStringThreadSafe(AgentActivities.Stamp(DateTime.Now, line) + Environment.NewLine);
        });
    }

    public ChatAttachment? CurrentQuery()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var context = this.dte is null ? null : QueryWindow.Read(this.dte);
        if (context is null)
        {
            return null;
        }

        // A saved query is named by its file; an unsaved one by a name in the temp folder (its text goes with the message).
        string path = OpenDocuments.ActiveFile(this.dte!) ?? Path.Combine(Path.GetTempPath(), "LocalPilot", context.FileName);
        return new ChatAttachment(context.IsSelection ? $"{context.FileName} (selection)" : context.FileName, path, SqlPrompts.Attach(context));
    }

    public ActiveDocumentInfo? ActiveDocument()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (this.dte is null || OpenDocuments.Active(this.dte, out var doc) is not { } text || doc is null)
        {
            return null;
        }

        string caption = doc.ActiveWindow?.Caption ?? doc.Name;
        return new ActiveDocumentInfo(SqlCaption.FileName(caption), OpenDocuments.ActiveFile(this.dte), OpenDocuments.Text(text));
    }

    public bool ReplaceActiveDocument(string text)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (this.dte is null || OpenDocuments.Active(this.dte, out var doc) is not { } target || doc is null || doc.ReadOnly)
        {
            return false;
        }

        OpenDocuments.ReplaceAll(this.dte, target, text, "Apply from LocalPilot", crlf: true);
        return true;
    }

    public bool Confirm(string question)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return Dialogs.Confirm(this, question);
    }

    public string? Prompt(string question, string initial)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return Dialogs.Prompt(question, initial);
    }

    public int Choose(string question, IReadOnlyList<string> choices)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return Dialogs.Choose(question, choices);
    }

    public IReadOnlyList<string> PickFiles(string? folder, bool multiple)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = multiple ? "Add files to the LocalPilot chat" : "Apply the code block to",
            Multiselect = multiple,
            CheckFileExists = multiple,
            InitialDirectory = folder is not null && Directory.Exists(folder) ? folder : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Filter = "All files (*.*)|*.*|SQL files (*.sql)|*.sql",
        };
        return dialog.ShowDialog() == true ? dialog.FileNames : Array.Empty<string>();
    }

    public bool ShowDiff(ChangedFile change)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (this.GetService(typeof(SVsDifferenceService)) is not IVsDifferenceService diff)
        {
            return false;
        }

        try
        {
            DiffViewer.ShowChange(diff, change);
            return true;
        }
        catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException)
        {
            this.Log($"Diff failed: {e.Message}");
            return false;
        }
    }

    public bool ShowProposedDiff(string name, string current, string proposed)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (this.GetService(typeof(SVsDifferenceService)) is not IVsDifferenceService diff)
        {
            return false;
        }

        try
        {
            DiffViewer.ShowProposed(diff, name, current, proposed);
            return true;
        }
        catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException)
        {
            this.Log($"Apply preview failed: {e.Message}");
            return false;
        }
    }

    public void OpenFile(string path)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            if (this.dte is not null)
            {
                OpenDocuments.Open(this.dte, path);
            }
            else
            {
                VsShellUtilities.OpenDocument(this, path);
            }
        }
        catch (Exception e) when (e is COMException or ArgumentException)
        {
            this.Log($"Could not open {path}: {e.Message}");
        }
    }

    public void OpenExternal(string pathOrUrl)
    {
        try
        {
            using (System.Diagnostics.Process.Start(new ProcessStartInfo(pathOrUrl) { UseShellExecute = true }))
            {
            }
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            this.Log($"Could not open {pathOrUrl}: {e.Message}");
        }
    }

    public void ShowSettings(string? section) => _ = this.JoinableTaskFactory.RunAsync(async () =>
    {
        var window = await this.ShowToolWindowAsync(typeof(SettingsToolWindow), 0, create: true, this.DisposalToken) as SettingsToolWindow;
        await this.JoinableTaskFactory.SwitchToMainThreadAsync(this.DisposalToken);
        if (window?.Frame is IVsWindowFrame frame)
        {
            ErrorHandler.ThrowOnFailure(frame.Show());
        }

        if (section is not null)
        {
            this.SettingsViewModel.ShowSection(section);
        }
        else
        {
            this.SettingsViewModel.LoadIfNeeded();
        }
    });

    protected override string GetToolWindowTitle(Type toolWindowType, int id) =>
        toolWindowType == typeof(SettingsToolWindow) ? "LocalPilot Settings" : "LocalPilot";

    protected override Task<object> InitializeToolWindowAsync(Type toolWindowType, int id, CancellationToken cancellationToken) =>
        Task.FromResult<object>(toolWindowType == typeof(SettingsToolWindow) ? this.SettingsViewModel : this.ViewModel);

    protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
    {
        await this.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
        var commands = await this.GetServiceAsync(typeof(IMenuCommandService)) as OleMenuCommandService;
        this.dte = await this.GetServiceAsync(typeof(SDTE)) as DTE2;
        var outputWindow = await this.GetServiceAsync(typeof(SVsOutputWindow)) as IVsOutputWindow;
        if (outputWindow is not null)
        {
            var paneId = new Guid(PackageIds.PackageGuidString);
            outputWindow.CreatePane(ref paneId, "LocalPilot", 1, 0);
            outputWindow.GetPane(ref paneId, out this.output);
        }

        if (this.dte is not null)
        {
            // The current-query chip follows the window the user works in. The events object is kept: DTE drops the
            // handlers of an events object that is garbage-collected.
            this.windowEvents = this.dte.Events.WindowEvents;
            this.windowEvents.WindowActivated += (_, _) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                this.viewModel?.RefreshCurrentQuery();
            };
        }

        if (commands is null)
        {
            return;
        }

        commands.AddCommand(new MenuCommand((_, _) => this.ShowChat(), new CommandID(PackageIds.CommandSet, PackageIds.ShowChat)));
        commands.AddCommand(new MenuCommand((_, _) => this.ShowChat(), new CommandID(PackageIds.CommandSet, PackageIds.ShowChatTools)));
        commands.AddCommand(this.QueryCommand(PackageIds.ExplainQuery, explain: true));
        commands.AddCommand(this.QueryCommand(PackageIds.AddQueryToChat, explain: false));

        // Chat and Settings commands (Tools > LocalPilot; bindable in Tools > Options > Environment > Keyboard).
        commands.AddCommand(new MenuCommand((_, _) => this.ShowSettings(null), new CommandID(PackageIds.CommandSet, PackageIds.ShowSettings)));
        commands.AddCommand(new MenuCommand((_, _) => this.WithChat(vm => vm.NewChat()), new CommandID(PackageIds.CommandSet, PackageIds.NewChat)));
        var stop = new OleMenuCommand((_, _) => this.viewModel?.Stop(), new CommandID(PackageIds.CommandSet, PackageIds.StopChat));
        stop.BeforeQueryStatus += (s, _) => ((OleMenuCommand)s).Enabled = this.viewModel?.IsBusy == true;
        commands.AddCommand(stop);
        commands.AddCommand(new MenuCommand((_, _) => this.WithChat(vm => _ = vm.RestartAsync()), new CommandID(PackageIds.CommandSet, PackageIds.RestartAgent)));

        // The "LocalPilot SQL" menu: Write SQL, Optimize, Explain Plan, Explain Error, Format, Database Object.
        var monitor = await this.GetServiceAsync(typeof(SVsShellMonitorSelection)) as IVsMonitorSelection;
        if (this.dte is not null)
        {
            new Sql.SqlCommands(
                this,
                this.dte,
                () => (Sql.SqlOptions)this.GetDialogPage(typeof(Sql.SqlOptions)),
                () => this.ViewModel,
                async () => await this.ShowChatAsync(),
                monitor,
                this.Log).Register(commands);
        }

        // Status bar, LocalPilot toolbar, the approval InfoBar, Task Status Center, Error List (Native/SsmsNative.cs).
        this.native = await SsmsNative.CreateAsync(this, this, this.ViewModel.Host, commands, cancellationToken);

        // Chat position and appearance: Window > Move LocalPilot Chat To, and the options page (Chat/SsmsChatLayout.cs).
        SsmsChatLayout.Current = new SsmsChatLayout(this, (SsmsAppearanceOptions)this.GetDialogPage(typeof(SsmsAppearanceOptions)), () => this.ViewModel, this.Log);
        SsmsChatLayout.Current.Register(commands, this.dte);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            this.native?.Dispose();
            this.native = null;
            this.viewModel?.Dispose();
            this.viewModel = null;
        }

        base.Dispose(disposing);
    }

    private ChatPaneViewModel CreateViewModel()
    {
        var files = new SsmsFileSystem(this.JoinableTaskFactory, () => this.dte, () => this.Options.OpenEditedFiles);
        var vm = new ChatPaneViewModel(this.JoinableTaskFactory, this, files, typeof(LocalPilotSsmsPackage).Assembly.GetName().Version?.ToString(3) ?? "0.0.0");
        vm.ApprovalRequested += this.RevealForApproval;
        return vm;
    }

    private SettingsPaneViewModel CreateSettings()
    {
        var s = new SettingsPaneViewModel(this.JoinableTaskFactory, this.ViewModel, this);
        s.OptionsRequested += () => this.ShowOptionPage(typeof(SsmsOptions));
        return s;
    }

    /// <summary>An approval waits: show the chat without taking the keyboard, so a hidden window does not leave the agent waiting.</summary>
    private void RevealForApproval()
    {
        _ = this.JoinableTaskFactory.RunAsync(async () =>
        {
            await this.JoinableTaskFactory.SwitchToMainThreadAsync(this.DisposalToken);
            if (!this.Options.RevealForApprovals)
            {
                return;
            }

            var window = await this.FindToolWindowAsync(typeof(ChatToolWindow), 0, create: true, this.DisposalToken);
            await this.JoinableTaskFactory.SwitchToMainThreadAsync(this.DisposalToken);
            if (window?.Frame is IVsWindowFrame frame)
            {
                frame.ShowNoActivate();
            }
        });
    }

    private OleMenuCommand QueryCommand(int id, bool explain)
    {
        var command = new OleMenuCommand((_, _) => this.RunQueryCommand(explain), new CommandID(PackageIds.CommandSet, id));
        command.BeforeQueryStatus += (s, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ((OleMenuCommand)s).Visible = this.dte is not null && QueryWindow.IsTextDocumentActive(this.dte);
        };
        return command;
    }

    private void RunQueryCommand(bool explain)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var context = this.dte is null ? null : QueryWindow.Read(this.dte);
        _ = this.JoinableTaskFactory.RunAsync(async () =>
        {
            var window = await this.ShowChatAsync();
            if (context is null)
            {
                return;
            }

            if (explain)
            {
                string display = context.IsSelection ? $"Explain the selection in {context.FileName}" : $"Explain {context.FileName}";
                await this.ViewModel.SendAsync(SqlPrompts.Explain(context), display);
            }
            else
            {
                await this.JoinableTaskFactory.SwitchToMainThreadAsync();
                this.ViewModel.AppendToDraft(SqlPrompts.Attach(context));
                window?.Control.FocusInput();
            }
        });
    }

    private void ShowChat() => _ = this.JoinableTaskFactory.RunAsync(async () => await this.ShowChatAsync());

    /// <summary>Shows the chat, then runs <paramref name="action"/> on its view model.</summary>
    private void WithChat(Action<ChatPaneViewModel> action) => _ = this.JoinableTaskFactory.RunAsync(async () =>
    {
        await this.ShowChatAsync();
        await this.JoinableTaskFactory.SwitchToMainThreadAsync();
        action(this.ViewModel);
    });

    private async Task<ChatToolWindow?> ShowChatAsync()
    {
        var window = await this.ShowToolWindowAsync(typeof(ChatToolWindow), 0, create: true, this.DisposalToken) as ChatToolWindow;
        await this.JoinableTaskFactory.SwitchToMainThreadAsync(this.DisposalToken);
        if (window?.Frame is IVsWindowFrame frame)
        {
            ErrorHandler.ThrowOnFailure(frame.Show());
        }

        this.ViewModel.RefreshCurrentQuery();
        this.ViewModel.EnsureStarted();
        this.native?.ChatShown();
        return window;
    }

    // INativeHost: what the status bar, InfoBars, toolbar and Error List command use.
    EnvDTE80.DTE2? INativeHost.Dte => this.dte;

    IVsWindowFrame? INativeHost.ChatFrame
    {
        get
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return this.FindToolWindow(typeof(ChatToolWindow), 0, create: false)?.Frame as IVsWindowFrame;
        }
    }

    Task INativeHost.ShowChatAsync() => this.ShowChatAsync();

    void INativeHost.RestartAgent() => _ = this.ViewModel.RestartAsync();

    void INativeHost.NewChat() => this.ViewModel.NewChat();

    void INativeHost.StopTurn() => this.ViewModel.Stop();

    void INativeHost.OpenOptions() => this.ShowOptionPage(typeof(SsmsOptions));

    Task INativeHost.SendAsync(string text, string display) => this.ViewModel.SendAsync(text, display);

    void INativeHost.ShowOutput()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (this.GetService(typeof(SVsUIShell)) is IVsUIShell shell)
        {
            var outputWindow = new Guid(ToolWindowGuids80.Outputwindow);
            if (ErrorHandler.Succeeded(shell.FindToolWindow((uint)__VSFINDTOOLWIN.FTW_fForceCreate, ref outputWindow, out var frame)) && frame is not null)
            {
                frame.Show();
            }
        }

        this.output?.Activate();
    }
}
