using LocalPilot.Acp.Chat;
using LocalPilot.VisualStudio.Commands;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;
using Microsoft.VisualStudio.Extensibility.ToolWindows;
using Microsoft.VisualStudio.Extensibility.UI;
using Microsoft.VisualStudio.RpcContracts.RemoteUI;

namespace LocalPilot.VisualStudio.ToolWindows;

/// <summary>
/// The LocalPilot chat, docked as a tab next to Solution Explorer and shown when Visual Studio starts. The other chat
/// positions (Tools > Options > LocalPilot > Chat position and appearance, Move Chat To) are the windows in
/// ChatPlacementWindows.cs: the same chat in a window whose default placement is elsewhere (see <see cref="ChatWindowBase"/>).
/// </summary>
[VisualStudioContribution]
internal sealed class ChatToolWindow : ChatWindowBase
{
    public ChatToolWindow(LocalPilotService service)
        : base(service, ChatPlacement.SolutionExplorer)
    {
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

    /// <summary>The chat's toolbar, shared by every chat position.</summary>
    [VisualStudioContribution]
    internal static ToolbarConfiguration Toolbar => new("%LocalPilot.Toolbar%")
    {
        Children =
        [
            ToolbarChild.Command<NewChatCommand>(),
            ToolbarChild.Command<StopCommand>(),
            ToolbarChild.Separator,
            ToolbarChild.Command<RestartAgentCommand>(),
            ToolbarChild.Command<MoveChatCommand>(),
            ToolbarChild.Command<OpenLocalPilotSettingsCommand>(),
        ],
    };
}

/// <summary>
/// One chat window. Every position shows the same chat (one view model); only the window of the current position
/// (<see cref="LocalPilotService.ChatPositionAsync"/>) stays open. A window Visual Studio shows for another position
/// (its saved layout, the startup constraint) hands over to the current one, so there is never a second chat.
/// </summary>
internal abstract class ChatWindowBase : ToolWindow
{
    private bool shownOnce;

    protected ChatWindowBase(LocalPilotService service, string placement)
    {
        this.Service = service;
        this.Placement = placement;
        this.Title = "LocalPilot";
    }

    /// <summary>The <see cref="ChatPlacement"/> this window stands for.</summary>
    public string Placement { get; }

    protected LocalPilotService Service { get; }

    public override async Task OnShowAsync(CancellationToken cancellationToken)
    {
        await base.OnShowAsync(cancellationToken);
        bool first = !this.shownOnce;
        this.shownOnce = true;
        if (first && !this.Service.ShowRequested && this.Service.IsStartupShow && !await this.Service.ShowOnStartupAsync(cancellationToken))
        {
            // Shown by the startup constraint or the saved layout, and the user turned that off.
            await this.HideAsync(cancellationToken);
            return;
        }

        if (!await this.Service.OnChatWindowShownAsync(this.Placement, cancellationToken))
        {
            // Another position is the current one: this window handed the chat over and closed.
            return;
        }

        this.Service.EnsureStarted();
    }

    public override async Task OnHideAsync(CancellationToken cancellationToken)
    {
        await base.OnHideAsync(cancellationToken);
        this.Service.OnChatWindowHidden(this.Placement);
    }

    public override Task<IRemoteUserControl> GetContentAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IRemoteUserControl>(new ChatControl(this.Service.ViewModel, this.Service.UiContext));
}

/// <summary>The chat's Remote UI control (ChatControl.xaml).</summary>
internal sealed class ChatControl : RemoteUserControl
{
    public ChatControl(object? dataContext, SynchronizationContext synchronizationContext)
        : base(dataContext, synchronizationContext)
    {
    }
}
