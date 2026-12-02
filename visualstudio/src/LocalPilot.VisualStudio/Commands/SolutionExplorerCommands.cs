using System.Text.Json.Nodes;
using LocalPilot.Acp.Protocol;
using LocalPilot.Acp.Workspace;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;

namespace LocalPilot.VisualStudio.Commands;

/// <summary>
/// Solution Explorer (solution, project and folder nodes) and the document tab: a LocalPilot submenu with Ask, Explain
/// and Add to Chat. Groups are guidSHLMainMenu groups from vsshlids.h (VSSDK 17.14); a placement on a group is how
/// VisualStudio.Extensibility parents into built-in context menus (the same groups the CommandParentingSample uses).
/// Out of process, the client context carries only the active selection (one node), so a multi-selection acts on the
/// node that was right-clicked.
/// </summary>
internal static class SolutionExplorerPlacements
{
    private static readonly Guid ShellMainMenu = new("d309f791-903f-11d0-9efc-00a0c911004f");

    /// <summary>IDG_VS_CTXT_SOLUTION_EXPLORE: the solution node's "Open Folder in File Explorer" group.</summary>
    public static CommandPlacement Solution => CommandPlacement.VsctParent(ShellMainMenu, 0x0265, 0x0100);

    /// <summary>IDG_VS_CTXT_PROJECT_EXPLORE: the project node's "Open Folder in File Explorer" group.</summary>
    public static CommandPlacement Project => CommandPlacement.VsctParent(ShellMainMenu, 0x0266, 0x0100);

    /// <summary>IDG_VS_CTXT_FOLDER_EXPLORE: a folder node's "Open Folder in File Explorer" group.</summary>
    public static CommandPlacement Folder => CommandPlacement.VsctParent(ShellMainMenu, 0x0267, 0x0100);

    /// <summary>IDG_VS_EZ_DOCWINDOWPATHOPS: the document tab's Copy Full Path / Open Containing Folder group.</summary>
    public static CommandPlacement DocumentTab => CommandPlacement.VsctParent(ShellMainMenu, 0x01ED, 0x0100);

    [VisualStudioContribution]
    public static MenuConfiguration SolutionExplorerMenu => new("%LocalPilot.Menu%")
    {
        Placements = [Solution, Project, Folder],
        Children =
        [
            MenuChild.Command<AskAboutNodeCommand>(),
            MenuChild.Command<ExplainNodeCommand>(),
            MenuChild.Command<AddNodeToChatCommand>(),
        ],
    };

    [VisualStudioContribution]
    public static MenuConfiguration DocumentTabMenu => new("%LocalPilot.Menu%")
    {
        Placements = [DocumentTab],
        Children =
        [
            MenuChild.Command<AddDocumentToChatCommand>(),
            MenuChild.Command<ExplainDocumentCommand>(),
        ],
    };

    /// <summary>The right-clicked Solution Explorer node, or null when there is no selection.</summary>
    internal static async Task<SolutionNode?> SelectedNodeAsync(IClientContext context, CancellationToken cancellationToken)
    {
        try
        {
            var selected = await context.GetSelectedPathAsync(cancellationToken);
            return selected is { IsFile: true } ? SolutionNode.FromPath(selected.LocalPath, Directory.Exists) : null;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }
}

/// <summary>Solution Explorer > LocalPilot > Ask LocalPilot: attaches the solution, project or folder and focuses the chat.</summary>
[VisualStudioContribution]
internal sealed class AskAboutNodeCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.AskAboutNode%")
    {
        Icon = new(ImageMoniker.KnownValues.CommentSparkle, IconSettings.IconAndText),
    };

    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken)
    {
        if (await SolutionExplorerPlacements.SelectedNodeAsync(context, cancellationToken) is { } node)
        {
            await service.AttachAsync(node.Label, node.Path, text: null, cancellationToken, activate: true);
        }
    }
}

/// <summary>Solution Explorer > LocalPilot > Explain with LocalPilot: an overview of the solution, project or folder (Ask mode).</summary>
[VisualStudioContribution]
internal sealed class ExplainNodeCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.ExplainFile%")
    {
        Icon = new(ImageMoniker.KnownValues.StatusHelp, IconSettings.IconAndText),
    };

    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken)
    {
        if (await SolutionExplorerPlacements.SelectedNodeAsync(context, cancellationToken) is { } node)
        {
            await service.AskAsync(node.ExplainPrompt, new JsonNode[] { ContentBlocks.Link(node.Path) }, node.ExplainDisplay, cancellationToken);
        }
    }
}

/// <summary>Solution Explorer > LocalPilot > Add to LocalPilot Chat: attaches the node without moving focus.</summary>
[VisualStudioContribution]
internal sealed class AddNodeToChatCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.AddNodeToChat%")
    {
        Icon = new(ImageMoniker.KnownValues.AddAttachment, IconSettings.IconAndText),
    };

    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken)
    {
        if (await SolutionExplorerPlacements.SelectedNodeAsync(context, cancellationToken) is { } node)
        {
            await service.AttachAsync(node.Label, node.Path, text: null, cancellationToken, activate: false);
        }
    }
}

/// <summary>Document tab > LocalPilot > Add File to LocalPilot Chat: the document of the tab (the active one).</summary>
[VisualStudioContribution]
internal sealed class AddDocumentToChatCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.AddFileToChat%")
    {
        Icon = new(ImageMoniker.KnownValues.AddAttachment, IconSettings.IconAndText),
    };

    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken)
    {
        string? path = await ExplainFileCommand.FileOfAsync(context, preferEditor: true, cancellationToken);
        if (path is not null)
        {
            await service.AttachAsync(Path.GetFileName(path), path, text: null, cancellationToken, activate: false);
        }
    }
}

/// <summary>Document tab > LocalPilot > Explain with LocalPilot.</summary>
[VisualStudioContribution]
internal sealed class ExplainDocumentCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.ExplainFile%")
    {
        Icon = new(ImageMoniker.KnownValues.StatusHelp, IconSettings.IconAndText),
    };

    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken)
        => await ExplainFileCommand.ExplainAsync(service, await ExplainFileCommand.FileOfAsync(context, preferEditor: true, cancellationToken), cancellationToken);
}
