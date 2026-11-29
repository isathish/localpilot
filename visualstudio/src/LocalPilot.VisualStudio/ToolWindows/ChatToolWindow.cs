using LocalPilot.VisualStudio.Commands;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;
using Microsoft.VisualStudio.Extensibility.ToolWindows;
using Microsoft.VisualStudio.Extensibility.UI;
using Microsoft.VisualStudio.RpcContracts.RemoteUI;

namespace LocalPilot.VisualStudio.ToolWindows;

/// <summary>The LocalPilot chat, docked with Solution Explorer by default.</summary>
[VisualStudioContribution]
internal sealed class ChatToolWindow : ToolWindow
{
    private readonly LocalPilotService service;

    public ChatToolWindow(LocalPilotService service)
    {
        this.service = service;
        this.Title = "LocalPilot";
    }

    public override ToolWindowConfiguration ToolWindowConfiguration => new()
    {
        // Solution Explorer's tool window, so the chat opens as a tab beside it.
        Placement = ToolWindowPlacement.DockedTo(new Guid("3ae79031-e1bc-11d0-8f78-00a0c9110057")),
        AllowAutoCreation = true,
        Toolbar = new ToolWindowToolbar(Toolbar),
    };

    [VisualStudioContribution]
    private static ToolbarConfiguration Toolbar => new("%LocalPilot.Toolbar%")
    {
        Children =
        [
            ToolbarChild.Command<NewChatCommand>(),
            ToolbarChild.Command<StopCommand>(),
            ToolbarChild.Command<RestartAgentCommand>(),
            ToolbarChild.Command<OpenLocalPilotSettingsCommand>(),
        ],
    };

    public override Task<IRemoteUserControl> GetContentAsync(CancellationToken cancellationToken)
    {
        this.service.EnsureStarted();
        return Task.FromResult<IRemoteUserControl>(new ChatControl(this.service.ViewModel, this.service.UiContext));
    }
}

/// <summary>The chat's Remote UI control (ChatControl.xaml).</summary>
internal sealed class ChatControl : RemoteUserControl
{
    public ChatControl(object? dataContext, SynchronizationContext synchronizationContext)
        : base(dataContext, synchronizationContext)
    {
    }
}
