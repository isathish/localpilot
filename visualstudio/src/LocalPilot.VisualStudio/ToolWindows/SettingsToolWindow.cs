using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.ToolWindows;
using Microsoft.VisualStudio.Extensibility.UI;
using Microsoft.VisualStudio.RpcContracts.RemoteUI;
using Microsoft.VisualStudio.Threading;

namespace LocalPilot.VisualStudio.ToolWindows;

/// <summary>
/// LocalPilot Settings: providers, models, approvals, MCP servers, secrets, memory and usage. It opens in the document
/// well, like VS Code's Settings editor tab and Visual Studio's own Manage Extensions page: it is a full page of lists
/// and forms that needs the width of an editor, not a narrow tool window docked by Solution Explorer. Visual Studio's
/// own startup options stay in Tools > Options > LocalPilot.
/// </summary>
[VisualStudioContribution]
internal sealed class SettingsToolWindow : ToolWindow
{
    private readonly LocalPilotService service;
    private readonly NonConcurrentSynchronizationContext ui = new(sticky: false);

    public SettingsToolWindow(LocalPilotService service)
    {
        this.service = service;
        this.Title = "LocalPilot Settings";
    }

    public override ToolWindowConfiguration ToolWindowConfiguration => new()
    {
        Placement = ToolWindowPlacement.DocumentWell,
        AllowAutoCreation = false,
    };

    public override Task<IRemoteUserControl> GetContentAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IRemoteUserControl>(new SettingsControl(this.service.Settings, this.ui));

    public override async Task OnShowAsync(CancellationToken cancellationToken)
    {
        await base.OnShowAsync(cancellationToken);
        _ = Task.Run(() => this.service.Settings.LoadAsync(CancellationToken.None));
    }
}

/// <summary>The Settings page's Remote UI control (SettingsControl.xaml).</summary>
internal sealed class SettingsControl : RemoteUserControl
{
    public SettingsControl(object? dataContext, SynchronizationContext synchronizationContext)
        : base(dataContext, synchronizationContext)
    {
    }
}
