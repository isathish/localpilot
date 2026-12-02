using System.Text.Json.Nodes;
using LocalPilot.Acp.Protocol;
using LocalPilot.VisualStudio.ToolWindows;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;
using Microsoft.VisualStudio.Extensibility.Editor;

namespace LocalPilot.VisualStudio.Commands;

/// <summary>Menu and toolbar placements (guidSHLMainMenu groups from vsshlids.h, VSSDK 17.14).</summary>
internal static class Placements
{
    private static readonly Guid ShellMainMenu = new("d309f791-903f-11d0-9efc-00a0c911004f");

    /// <summary>IDG_VS_CODEWIN_LANGUAGE: the editor's context menu (Go To Definition…).</summary>
    public static CommandPlacement EditorContextMenu => CommandPlacement.VsctParent(ShellMainMenu, 0x02D0, 0x0100);

    /// <summary>IDG_VS_CTXT_ITEM_OPEN: a file's context menu in Solution Explorer.</summary>
    public static CommandPlacement SolutionExplorerItem => CommandPlacement.VsctParent(ShellMainMenu, 0x0209, 0x0700);

    /// <summary>IDG_VS_VIEW_DEV_WINDOWS: the View menu's tool window group (Error List, Output, Toolbox…), where Copilot Chat sits too.</summary>
    public static CommandPlacement ViewMenu => CommandPlacement.VsctParent(ShellMainMenu, 0x0723, 0x0050);

    /// <summary>IDG_VS_TOOLSB_NEWWINDOWS: the Standard toolbar's tool window buttons (Solution Explorer, Properties…).</summary>
    public static CommandPlacement StandardToolbar => CommandPlacement.VsctParent(ShellMainMenu, 0x0178, 0x0050);

    [VisualStudioContribution]
    public static MenuConfiguration EditorMenu => new("%LocalPilot.Menu%")
    {
        Placements = [EditorContextMenu],
        Children =
        [
            MenuChild.Command<AskAboutSelectionCommand>(),
            MenuChild.Command<AddSelectionToChatCommand>(),
            MenuChild.Separator,
            MenuChild.Command<CompleteHereCommand>(),
            MenuChild.Command<EditWithLocalPilotCommand>(),
            MenuChild.Separator,
            MenuChild.Command<ExplainSelectionCommand>(),
            MenuChild.Command<FixSelectionCommand>(),
            MenuChild.Command<RefactorSelectionCommand>(),
            MenuChild.Command<GenerateTestsCommand>(),
            MenuChild.Command<GenerateDocsCommand>(),
            MenuChild.Separator,
            MenuChild.Command<ExplainEditorFileCommand>(),
            MenuChild.Command<FixEditorErrorsCommand>(),
            MenuChild.Separator,
            MenuChild.Command<ShowChatCommand>(),
        ],
    };
}

/// <summary>
/// View > LocalPilot Chat, the Standard toolbar, Extensions > LocalPilot Chat and Ctrl+\, Ctrl+L. (VS Code's Ctrl+Alt+L
/// is Solution Explorer in Visual Studio, so the chord mirrors Copilot Chat's Ctrl+\, Ctrl+C instead.)
/// </summary>
[VisualStudioContribution]
internal sealed class ShowChatCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.ShowChat%")
    {
        TooltipText = "%LocalPilot.ShowChat.Tooltip%",
        Placements = [Placements.ViewMenu, Placements.StandardToolbar, CommandPlacement.KnownPlacements.ExtensionsMenu],
        Icon = new(ImageMoniker.KnownValues.CommentSparkle, IconSettings.IconAndText),
        Shortcuts = [new CommandShortcutConfiguration(ModifierKey.Control, Key.VK_OEM_5, ModifierKey.Control, Key.L)],
    };

    public override Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken) => service.ShowChatAsync(activate: true, cancellationToken);
}

/// <summary>Editor context menu: attaches the selection (or the file) and focuses the chat; the user types the question.</summary>
[VisualStudioContribution]
internal sealed class AskAboutSelectionCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.AskAboutSelection%")
    {
        Icon = new(ImageMoniker.KnownValues.CommentSparkle, IconSettings.IconAndText),
        VisibleWhen = ActivationConstraint.ClientContext(ClientContextKey.Shell.ActiveEditorContentType, ".+"),
    };

    public override Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken) =>
        AttachSelectionAsync(service, context, activate: true, cancellationToken);

    /// <summary>Attaches the active editor's selection (or the whole file when nothing is selected) to the composer.</summary>
    internal static async Task AttachSelectionAsync(LocalPilotService service, IClientContext context, bool activate, CancellationToken cancellationToken)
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
            await service.AttachAsync(name, path, text: null, cancellationToken, activate);
            return;
        }

        int first = view.Document.GetLineNumberFromPosition(range.Start) + 1;
        int last = view.Document.GetLineNumberFromPosition(range.End) + 1;
        await service.AttachAsync($"{name}:{first}-{last}", path, $"// {name}, lines {first}-{last}\n{range.CopyToString()}", cancellationToken, activate);
    }
}

/// <summary>
/// Editor context menu and Ctrl+\, Ctrl+' (VS Code's Ctrl+'; Visual Studio gives Ctrl+' to Team Explorer search): adds
/// the selection to the chat without moving focus away from the editor.
/// </summary>
[VisualStudioContribution]
internal sealed class AddSelectionToChatCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.AddSelectionToChat%")
    {
        Icon = new(ImageMoniker.KnownValues.AddAttachment, IconSettings.IconAndText),
        Shortcuts = [new CommandShortcutConfiguration(ModifierKey.Control, Key.VK_OEM_5, ModifierKey.Control, Key.VK_OEM_7, EditorShortcuts.TextEditor)],
        VisibleWhen = ActivationConstraint.ClientContext(ClientContextKey.Shell.ActiveEditorContentType, ".+"),
    };

    public override Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken) =>
        AskAboutSelectionCommand.AttachSelectionAsync(service, context, activate: false, cancellationToken);
}

/// <summary>Solution Explorer: adds the selected file to the chat.</summary>
[VisualStudioContribution]
internal sealed class AddFileToChatCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.AddFileToChat%")
    {
        Placements = [Placements.SolutionExplorerItem],
        Icon = new(ImageMoniker.KnownValues.AddAttachment, IconSettings.IconAndText),
    };

    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken)
    {
        string? path = await ExplainFileCommand.FileOfAsync(context, preferEditor: false, cancellationToken);
        if (path is not null)
        {
            await service.AttachAsync(Path.GetFileName(path), path, text: null, cancellationToken, activate: false);
        }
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
        => await ExplainAsync(service, await FileOfAsync(context, preferEditor: false, cancellationToken), cancellationToken);

    internal static async Task ExplainAsync(LocalPilotService service, string? path, CancellationToken cancellationToken)
    {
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

    /// <summary>
    /// The file a command is about. The same command class can't tell which menu it was invoked from (the client context
    /// has no such key), so the editor's right-click menu uses its own commands that prefer the active editor, and the
    /// Solution Explorer ones prefer the selection there.
    /// </summary>
    internal static async Task<string?> FileOfAsync(IClientContext context, bool preferEditor, CancellationToken cancellationToken)
    {
        if (preferEditor && await EditorFileAsync(context, cancellationToken) is { } fromEditor)
        {
            return fromEditor;
        }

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

        return await EditorFileAsync(context, cancellationToken);
    }

    private static async Task<string?> EditorFileAsync(IClientContext context, CancellationToken cancellationToken)
    {
        using var view = await context.GetActiveTextViewAsync(cancellationToken);
        return view?.FilePath ?? (view?.Document.Uri is { IsFile: true } u ? u.LocalPath : null);
    }
}

/// <summary>The editor's right-click "Explain this file": the file in the editor, not Solution Explorer's selection.</summary>
[VisualStudioContribution]
internal sealed class ExplainEditorFileCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.ExplainFile%")
    {
        Icon = new(ImageMoniker.KnownValues.StatusHelp, IconSettings.IconAndText),
    };

    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken)
        => await ExplainFileCommand.ExplainAsync(service, await ExplainFileCommand.FileOfAsync(context, preferEditor: true, cancellationToken), cancellationToken);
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
        => await FixAsync(service, await ExplainFileCommand.FileOfAsync(context, preferEditor: false, cancellationToken), cancellationToken);

    internal static async Task FixAsync(LocalPilotService service, string? path, CancellationToken cancellationToken)
    {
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

/// <summary>The editor's right-click "Fix errors in this file": the file in the editor, not Solution Explorer's selection.</summary>
[VisualStudioContribution]
internal sealed class FixEditorErrorsCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.FixErrors%")
    {
        Icon = new(ImageMoniker.KnownValues.StatusError, IconSettings.IconAndText),
    };

    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken)
        => await FixErrorsCommand.FixAsync(service, await ExplainFileCommand.FileOfAsync(context, preferEditor: true, cancellationToken), cancellationToken);
}

[VisualStudioContribution]
internal sealed class NewChatCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.NewChat%")
    {
        Icon = new(ImageMoniker.KnownValues.Add, IconSettings.IconOnly),
        TooltipText = "%LocalPilot.NewChat%",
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

/// <summary>
/// LocalPilot Settings (providers, models, approvals, MCP, secrets, memory, usage): View, Tools and Extensions menus
/// and the chat's toolbar gear. Visual Studio's own startup options stay in Tools > Options > LocalPilot.
/// </summary>
[VisualStudioContribution]
internal sealed class OpenLocalPilotSettingsCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.OpenSettings%")
    {
        Placements = [Placements.ViewMenu.WithPriority(0x0051), CommandPlacement.KnownPlacements.ToolsMenu, CommandPlacement.KnownPlacements.ExtensionsMenu],
        Icon = new(ImageMoniker.KnownValues.Settings, IconSettings.IconAndText),
        TooltipText = "%LocalPilot.OpenSettings.Tooltip%",
    };

    public override Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken) => service.OpenSettingsPanelAsync(null, cancellationToken);
}
