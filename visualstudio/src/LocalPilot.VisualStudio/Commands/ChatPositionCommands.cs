using LocalPilot.Acp.Chat;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;

namespace LocalPilot.VisualStudio.Commands;

/// <summary>
/// Window > Move LocalPilot Chat To (next to Window > Reset Window Layout) and Extensions > LocalPilot: the chat
/// positions, and Reset Chat Position. The chat's toolbar has <see cref="MoveChatCommand"/>, which asks with a list.
/// </summary>
internal static class ChatPositionMenu
{
    private static readonly Guid ShellMainMenu = new("d309f791-903f-11d0-9efc-00a0c911004f");

    /// <summary>IDG_VS_WINDOW_LAYOUT (vsshlids.h): the Window menu's Save / Apply / Manage / Reset Window Layout group.</summary>
    public static CommandPlacement WindowLayoutGroup => CommandPlacement.VsctParent(ShellMainMenu, 0x0164, 0x0200);

    [VisualStudioContribution]
    public static MenuConfiguration MoveChatMenu => new("%LocalPilot.MoveChatTo%")
    {
        Placements = [WindowLayoutGroup, CommandPlacement.KnownPlacements.ExtensionsMenu],
        Children =
        [
            MenuChild.Command<MoveChatBesideSolutionExplorerCommand>(),
            MenuChild.Command<MoveChatRightCommand>(),
            MenuChild.Command<MoveChatLeftCommand>(),
            MenuChild.Command<MoveChatBottomCommand>(),
            MenuChild.Command<MoveChatToDocumentCommand>(),
            MenuChild.Command<MoveChatToFloatingCommand>(),
            MenuChild.Separator,
            MenuChild.Command<ResetChatPositionCommand>(),
        ],
    };
}

/// <summary>The chat toolbar's "Move chat": picks a position from a list.</summary>
[VisualStudioContribution]
internal sealed class MoveChatCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.MoveChat%")
    {
        Icon = new(ImageMoniker.KnownValues.DockPanel, IconSettings.IconOnly),
        TooltipText = "%LocalPilot.MoveChat.Tooltip%",
    };

    public override Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken) => service.PickChatPositionAsync(cancellationToken);
}

/// <summary>Moves the chat back beside Solution Explorer (the default) and makes that the saved position.</summary>
[VisualStudioContribution]
internal sealed class ResetChatPositionCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.ResetChatPosition%")
    {
        TooltipText = "%LocalPilot.ResetChatPosition.Tooltip%",
    };

    public override Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken) => service.MoveChatAsync(ChatPlacement.Default, cancellationToken);
}

[VisualStudioContribution]
internal sealed class MoveChatBesideSolutionExplorerCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.Placement.SolutionExplorer%");

    public override Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken) => service.MoveChatAsync(ChatPlacement.SolutionExplorer, cancellationToken);
}

[VisualStudioContribution]
internal sealed class MoveChatRightCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.Placement.Right%");

    public override Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken) => service.MoveChatAsync(ChatPlacement.Right, cancellationToken);
}

[VisualStudioContribution]
internal sealed class MoveChatLeftCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.Placement.Left%");

    public override Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken) => service.MoveChatAsync(ChatPlacement.Left, cancellationToken);
}

[VisualStudioContribution]
internal sealed class MoveChatBottomCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.Placement.Bottom%");

    public override Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken) => service.MoveChatAsync(ChatPlacement.Bottom, cancellationToken);
}

[VisualStudioContribution]
internal sealed class MoveChatToDocumentCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.Placement.Document%");

    public override Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken) => service.MoveChatAsync(ChatPlacement.Document, cancellationToken);
}

[VisualStudioContribution]
internal sealed class MoveChatToFloatingCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.Placement.Floating%");

    public override Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken) => service.MoveChatAsync(ChatPlacement.Floating, cancellationToken);
}
