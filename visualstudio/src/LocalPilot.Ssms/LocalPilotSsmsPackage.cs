using System.ComponentModel.Design;
using System.Runtime.InteropServices;
using EnvDTE;
using EnvDTE80;
using LocalPilot.Acp.Sql;
using LocalPilot.Ssms.Chat;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;

namespace LocalPilot.Ssms;

/// <summary>
/// LocalPilot in SQL Server Management Studio: the chat tool window, Tools > Options > LocalPilot, and the query window
/// commands Explain Query and Add Query to Chat. Loads on first use (a command or the restored tool window).
/// </summary>
[PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
[InstalledProductRegistration("LocalPilot", "The AI agent that runs on your machine.", "1.0")]
[ProvideMenuResource("Menus.ctmenu", 1)]
[ProvideToolWindow(typeof(ChatToolWindow), Style = VsDockStyle.Tabbed, Window = ToolWindowGuids.SolutionExplorer, Orientation = ToolWindowOrientation.Right)]
[ProvideOptionPage(typeof(SsmsOptions), "LocalPilot", "General", 0, 0, true)]
[ProvideOptionPage(typeof(Sql.SqlOptions), "LocalPilot", "SQL", 0, 0, true)]
[Guid(PackageIds.PackageGuidString)]
public sealed class LocalPilotSsmsPackage : AsyncPackage, IChatHostServices
{
    private DTE2? dte;
    private IVsOutputWindowPane? output;
    private ChatPaneViewModel? viewModel;

    public SsmsOptions Options => (SsmsOptions)this.GetDialogPage(typeof(SsmsOptions));

    private ChatPaneViewModel ViewModel => this.viewModel ??= new ChatPaneViewModel(
        this.JoinableTaskFactory,
        this,
        typeof(LocalPilotSsmsPackage).Assembly.GetName().Version?.ToString(3) ?? "0.0.0");

    public override IVsAsyncToolWindowFactory? GetAsyncToolWindowFactory(Guid toolWindowType) =>
        toolWindowType == typeof(ChatToolWindow).GUID ? this : null;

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

    public void CopyToClipboard(string text)
    {
        try
        {
            System.Windows.Clipboard.SetText(text);
        }
        catch (COMException)
        {
            // The clipboard is busy (another app holds it); nothing to do.
        }
    }

    public void Log(string line)
    {
        _ = this.JoinableTaskFactory.RunAsync(async () =>
        {
            await this.JoinableTaskFactory.SwitchToMainThreadAsync();
            this.output?.OutputStringThreadSafe(line + Environment.NewLine);
        });
    }

    protected override string GetToolWindowTitle(Type toolWindowType, int id) => "LocalPilot";

    protected override Task<object> InitializeToolWindowAsync(Type toolWindowType, int id, CancellationToken cancellationToken) =>
        Task.FromResult<object>(this.ViewModel);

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

        if (commands is null)
        {
            return;
        }

        commands.AddCommand(new MenuCommand((_, _) => this.ShowChat(), new CommandID(PackageIds.CommandSet, PackageIds.ShowChat)));
        commands.AddCommand(new MenuCommand((_, _) => this.ShowChat(), new CommandID(PackageIds.CommandSet, PackageIds.ShowChatTools)));
        commands.AddCommand(this.QueryCommand(PackageIds.ExplainQuery, explain: true));
        commands.AddCommand(this.QueryCommand(PackageIds.AddQueryToChat, explain: false));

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
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            this.viewModel?.Dispose();
            this.viewModel = null;
        }

        base.Dispose(disposing);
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

    private async Task<ChatToolWindow?> ShowChatAsync()
    {
        var window = await this.ShowToolWindowAsync(typeof(ChatToolWindow), 0, create: true, this.DisposalToken) as ChatToolWindow;
        await this.JoinableTaskFactory.SwitchToMainThreadAsync(this.DisposalToken);
        if (window?.Frame is IVsWindowFrame frame)
        {
            ErrorHandler.ThrowOnFailure(frame.Show());
        }

        this.ViewModel.EnsureStarted();
        return window;
    }
}
