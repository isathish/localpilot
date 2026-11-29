using System.Text.Json.Nodes;
using LocalPilot.Acp.Protocol;
using LocalPilot.VisualStudio.ToolWindows;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;
using Microsoft.VisualStudio.Extensibility.Editor;

namespace LocalPilot.VisualStudio.Commands;

/// <summary>Menu placements (guidSHLMainMenu groups from vsshlids.h).</summary>
internal static class Placements
{
    private static readonly Guid ShellMainMenu = new("d309f791-903f-11d0-9efc-00a0c911004f");

    /// <summary>IDG_VS_CODEWIN_LANGUAGE: the editor's context menu (Go To Definition…).</summary>
    public static CommandPlacement EditorContextMenu => CommandPlacement.VsctParent(ShellMainMenu, 0x02D0, 0x0100);

    /// <summary>IDG_VS_CTXT_ITEM_OPEN: a file's context menu in Solution Explorer.</summary>
    public static CommandPlacement SolutionExplorerItem => CommandPlacement.VsctParent(ShellMainMenu, 0x0209, 0x0700);

    [VisualStudioContribution]
    public static MenuConfiguration EditorMenu => new("%LocalPilot.Menu%")
    {
        Placements = [EditorContextMenu],
        Children =
        [
            MenuChild.Command<AskAboutSelectionCommand>(),
            MenuChild.Command<ExplainFileCommand>(),
            MenuChild.Command<FixErrorsCommand>(),
            MenuChild.Separator,
            MenuChild.Command<ShowChatCommand>(),
        ],
    };
}

/// <summary>Tools > LocalPilot Chat (also View > Other Windows).</summary>
[VisualStudioContribution]
internal sealed class ShowChatCommand : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.ShowChat%")
    {
        Placements = [CommandPlacement.KnownPlacements.ToolsMenu, CommandPlacement.KnownPlacements.ViewOtherWindowsMenu],
        Icon = new(ImageMoniker.KnownValues.ToolWindow, IconSettings.IconAndText),
    };

    public override Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken) =>
        this.Extensibility.Shell().ShowToolWindowAsync<ChatToolWindow>(activate: true, cancellationToken);
}

/// <summary>Editor context menu: attaches the selection to the composer; the user types the question.</summary>
[VisualStudioContribution]
internal sealed class AskAboutSelectionCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.AskAboutSelection%")
    {
        Icon = new(ImageMoniker.KnownValues.Comment, IconSettings.IconAndText),
        VisibleWhen = ActivationConstraint.ClientContext(ClientContextKey.Shell.ActiveEditorContentType, ".+"),
    };

    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken)
    {
        using var view = await context.GetActiveTextViewAsync(cancellationToken);
        if (view is null)
        {
            return;
        }

        string path = view.FilePath ?? view.Document.Uri.LocalPath;
        var range = view.Selection.Extent;
        string name = Path.GetFileName(path);
        if (range.Length == 0)
        {
            await service.AttachAsync(name, path, text: null, cancellationToken);
            return;
        }

        int first = view.Document.GetLineNumberFromPosition(range.Start) + 1;
        int last = view.Document.GetLineNumberFromPosition(range.End) + 1;
        await service.AttachAsync($"{name}:{first}-{last}", path, $"// {name}, lines {first}-{last}\n{range.CopyToString()}", cancellationToken);
    }
}

/// <summary>Editor and Solution Explorer: "Explain this file".</summary>
[VisualStudioContribution]
internal sealed class ExplainFileCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.ExplainFile%")
    {
        Placements = [Placements.SolutionExplorerItem],
        Icon = new(ImageMoniker.KnownValues.StatusHelp, IconSettings.IconAndText),
    };

    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken)
    {
        string? path = await FileOfAsync(context, cancellationToken);
        if (path is null)
        {
            return;
        }

        string name = Path.GetFileName(path);
        await service.AskAsync(
            $"Explain {name}: what it is for, how it works, and how it fits into the rest of the project. Ask mode: do not change anything.",
            new JsonNode[] { ContentBlocks.Link(path) },
            $"Explain {name}",
            cancellationToken);
    }

    /// <summary>The file a command is about: the Solution Explorer selection, else the active editor's file.</summary>
    internal static async Task<string?> FileOfAsync(IClientContext context, CancellationToken cancellationToken)
    {
        try
        {
            var selected = await context.GetSelectedPathAsync(cancellationToken);
            if (selected is { IsFile: true } && File.Exists(selected.LocalPath))
            {
                return selected.LocalPath;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // No Solution Explorer selection: use the editor.
        }

        using var view = await context.GetActiveTextViewAsync(cancellationToken);
        return view?.FilePath ?? (view?.Document.Uri is { IsFile: true } u ? u.LocalPath : null);
    }
}

/// <summary>
/// Editor and Solution Explorer: "Fix errors in this file". VisualStudio.Extensibility cannot read the Error List, so
/// the agent builds or type-checks the project itself to see the errors, fixes them and builds again.
/// </summary>
[VisualStudioContribution]
internal sealed class FixErrorsCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.FixErrors%")
    {
        Placements = [Placements.SolutionExplorerItem],
        Icon = new(ImageMoniker.KnownValues.StatusError, IconSettings.IconAndText),
    };

    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken)
    {
        string? path = await ExplainFileCommand.FileOfAsync(context, cancellationToken);
        if (path is null)
        {
            return;
        }

        string name = Path.GetFileName(path);
        await service.AskAsync(
            $"Fix the errors and warnings in {name} (the ones Visual Studio's Error List shows). Build or type-check the project that contains it to see the current errors, fix their causes in {name} (and anything it needs), then build again to confirm they are gone.",
            new JsonNode[] { ContentBlocks.Link(path) },
            $"Fix errors in {name}",
            cancellationToken);
    }
}

[VisualStudioContribution]
internal sealed class NewChatCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.NewChat%")
    {
        Icon = new(ImageMoniker.KnownValues.Add, IconSettings.IconOnly),
    };

    public override Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken) => service.NewChatAsync(cancellationToken);
}

[VisualStudioContribution]
internal sealed class StopCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.Stop%")
    {
        Icon = new(ImageMoniker.KnownValues.Stop, IconSettings.IconOnly),
    };

    public override Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken) => service.StopAsync();
}

[VisualStudioContribution]
internal sealed class RestartAgentCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.Restart%")
    {
        Icon = new(ImageMoniker.KnownValues.Restart, IconSettings.IconOnly),
    };

    public override Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken) => service.RestartAsync(cancellationToken);
}

[VisualStudioContribution]
internal sealed class OpenLocalPilotSettingsCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.OpenSettings%")
    {
        Placements = [CommandPlacement.KnownPlacements.ToolsMenu],
        Icon = new(ImageMoniker.KnownValues.Settings, IconSettings.IconAndText),
    };

    public override Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken) => service.OpenLocalPilotSettingsAsync(cancellationToken);
}
