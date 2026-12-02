using LocalPilot.VisualStudio.Commands;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;
using Microsoft.VisualStudio.Extensibility.ToolWindows;
using Microsoft.VisualStudio.Extensibility.UI;
using Microsoft.VisualStudio.RpcContracts.RemoteUI;

namespace LocalPilot.VisualStudio.ToolWindows;

/// <summary>The LocalPilot chat, docked as a tab next to Solution Explorer and shown when Visual Studio starts.</summary>
[VisualStudioContribution]
internal sealed class ChatToolWindow : ToolWindow
{
    private readonly LocalPilotService service;
    private bool shownOnce;

    public ChatToolWindow(LocalPilotService service)
    {
        this.service = service;
        this.Title = "LocalPilot";
    }

    public override ToolWindowConfiguration ToolWindowConfiguration => new()
    {
        // Solution Explorer's tool window, so the chat opens as a tab beside it (like Copilot Chat).
        Placement = ToolWindowPlacement.DockedTo(new Guid("3ae79031-e1bc-11d0-8f78-00a0c9110057")),
        AllowAutoCreation = true,

        // Visible by default, with or without a solution: the constraint is true in both solution states, so Visual
        // Studio shows the window (and loads the extension) at startup. A visibility constraint only shows a window when
        // it turns true; it is never re-evaluated while it stays true, so a user who closes the chat is not fought: it
        // stays closed until the next start. Opening or closing a solution flips the two terms at once, which keeps the
        // whole expression true. The "Show the chat when Visual Studio starts" setting turns the startup show off
        // (OnShowAsync hides a window the user did not ask for), since the constraint itself is static.
        VisibleWhen = ActivationConstraint.SolutionState(SolutionState.NoSolution) | ActivationConstraint.SolutionState(SolutionState.Exists),
        Toolbar = new ToolWindowToolbar(Toolbar),
    };

    [VisualStudioContribution]
    private static ToolbarConfiguration Toolbar => new("%LocalPilot.Toolbar%")
    {
        Children =
        [
            ToolbarChild.Command<NewChatCommand>(),
            ToolbarChild.Command<StopCommand>(),
            ToolbarChild.Separator,
            ToolbarChild.Command<RestartAgentCommand>(),
            ToolbarChild.Command<OpenLocalPilotSettingsCommand>(),
        ],
    };

    public override async Task OnShowAsync(CancellationToken cancellationToken)
    {
        await base.OnShowAsync(cancellationToken);
        bool first = !this.shownOnce;
        this.shownOnce = true;
        if (first && !this.service.ShowRequested && this.service.IsStartupShow && !await this.service.ShowOnStartupAsync(cancellationToken))
        {
            // Shown by the startup constraint or the saved layout, and the user turned that off.
            await this.HideAsync(cancellationToken);
            return;
        }

        this.service.EnsureStarted();
    }

    public override Task<IRemoteUserControl> GetContentAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IRemoteUserControl>(new ChatControl(this.service.ViewModel, this.service.UiContext));
}

/// <summary>The chat's Remote UI control (ChatControl.xaml).</summary>
internal sealed class ChatControl : RemoteUserControl
{
    public ChatControl(object? dataContext, SynchronizationContext synchronizationContext)
        : base(dataContext, synchronizationContext)
    {
    }
}
