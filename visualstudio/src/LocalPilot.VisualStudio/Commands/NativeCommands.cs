using LocalPilot.Acp.Hosting;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;

namespace LocalPilot.VisualStudio.Commands;

/// <summary>
/// View > Toolbars > LocalPilot: the agent's status (a button whose text follows the agent: "LocalPilot: Working…
/// (qwen3:8b)"; click opens the chat) and the chat commands. VisualStudio.Extensibility has no status bar API out of
/// process (17.14 and 18.x), so this toolbar is where Visual Studio shows LocalPilot's state outside the chat.
/// </summary>
internal static class LocalPilotToolbar
{
    [VisualStudioContribution]
    public static ToolbarConfiguration Toolbar => new("%LocalPilot.MainToolbar%")
    {
        Children =
        [
            ToolbarChild.Command<AgentStatusCommand>(),
            ToolbarChild.Separator,
            ToolbarChild.Command<ShowChatCommand>(),
            ToolbarChild.Command<AskAboutSelectionCommand>(),
            ToolbarChild.Command<AddSelectionToChatCommand>(),
            ToolbarChild.Separator,
            ToolbarChild.Command<NewChatCommand>(),
            ToolbarChild.Command<StopCommand>(),
            ToolbarChild.Command<RestartAgentCommand>(),
            ToolbarChild.Command<OpenLocalPilotSettingsCommand>(),
        ],
    };
}

/// <summary>
/// The LocalPilot toolbar's status: its text and tooltip follow <see cref="LocalPilotService.Activity"/>; clicking
/// it opens the chat (where an approval or the setup bar waits).
/// </summary>
[VisualStudioContribution]
internal sealed class AgentStatusCommand : Command
{
    private readonly LocalPilotService service;

    public AgentStatusCommand(LocalPilotService service)
    {
        this.service = service;
        service.Activity.Changed += this.Show;
    }

    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.Status%")
    {
        TooltipText = "%LocalPilot.Status.Tooltip%",
        Icon = new(ImageMoniker.KnownValues.CommentSparkle, IconSettings.IconAndText),
    };

    public override async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await base.InitializeAsync(cancellationToken);
        this.Show(this.service.Activity.Current);
    }

    public override Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken) =>
        this.service.ShowChatAsync(activate: true, cancellationToken);

    private void Show(ActivityDisplay display)
    {
        try
        {
            this.DisplayName = display.Text;
            this.TooltipText = display.Tooltip;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The command is not initialized yet (InitializeAsync shows the current state) or Visual Studio is closing.
            this.service.Trace($"Status update skipped: {e.Message}");
        }
    }
}

/// <summary>Extensions > What's New in LocalPilot: the release notes in the browser (no telemetry, nothing is sent).</summary>
[VisualStudioContribution]
internal sealed class WhatsNewCommand : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.WhatsNew%")
    {
        Placements = [CommandPlacement.KnownPlacements.ExtensionsMenu.WithPriority(0x0200)],
        Icon = new(ImageMoniker.KnownValues.StatusInformation, IconSettings.IconAndText),
        TooltipText = "%LocalPilot.WhatsNew.Tooltip%",
    };

    public override Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken) =>
        LocalPilotService.OpenUrlAsync(WhatsNew.ReleaseNotesUrl);
}
