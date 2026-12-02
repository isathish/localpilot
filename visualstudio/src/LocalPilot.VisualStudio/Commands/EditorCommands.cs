using LocalPilot.Acp.Editor;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;
using Microsoft.VisualStudio.Extensibility.Editor;

namespace LocalPilot.VisualStudio.Commands;

/// <summary>
/// The editor commands (the editor's LocalPilot menu and their shortcuts). Every shortcut is a Ctrl+\ chord, like the
/// chat's Ctrl+\, Ctrl+L, scoped to the text editor, on keys Visual Studio leaves free in that chord (it uses A, C, D,
/// E, M, N, R, S, T, U, Space, Tab, 1-4 and Down).
/// </summary>
internal static class EditorShortcuts
{
    /// <summary>The text editor's key binding scope (GUID_TextEditorFactory).</summary>
    public static readonly Guid TextEditor = new("8B382828-6202-11D1-8870-0000F87579D2");

    public static ActivationConstraint InEditor => ActivationConstraint.ClientContext(ClientContextKey.Shell.ActiveEditorContentType, ".+");

    /// <summary>The active editor's view, or null (the command was run with no editor focused).</summary>
    public static Task<ITextViewSnapshot?> ViewAsync(IClientContext context, CancellationToken cancellationToken) => context.GetActiveTextViewAsync(cancellationToken);
}

/// <summary>
/// Complete Here (Ctrl+\, Ctrl+Enter): the completion model writes what comes next at the caret, inserted as one undo
/// step. Visual Studio's inline suggestions (gray text) have no API for extensions; this is the explicit form of VS
/// Code's ghost text, with the same request.
/// </summary>
[VisualStudioContribution]
internal sealed class CompleteHereCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.CompleteHere%")
    {
        TooltipText = "%LocalPilot.CompleteHere.Tooltip%",
        Icon = new(ImageMoniker.KnownValues.CompleteWord, IconSettings.IconAndText),
        Shortcuts = [new CommandShortcutConfiguration(ModifierKey.Control, Key.VK_OEM_5, ModifierKey.Control, Key.VK_RETURN, EditorShortcuts.TextEditor)],
        VisibleWhen = EditorShortcuts.InEditor,
    };

    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken)
    {
        using var view = await EditorShortcuts.ViewAsync(context, cancellationToken);
        if (view is not null)
        {
            await service.CompleteHereAsync(view, cancellationToken);
        }
    }
}

/// <summary>Edit with LocalPilot… (Ctrl+\, Ctrl+I): VS Code's inline edit on the selected lines, or the code around the caret.</summary>
[VisualStudioContribution]
internal sealed class EditWithLocalPilotCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.EditCode%")
    {
        TooltipText = "%LocalPilot.EditCode.Tooltip%",
        Icon = new(ImageMoniker.KnownValues.Edit, IconSettings.IconAndText),
        Shortcuts = [new CommandShortcutConfiguration(ModifierKey.Control, Key.VK_OEM_5, ModifierKey.Control, Key.I, EditorShortcuts.TextEditor)],
        VisibleWhen = EditorShortcuts.InEditor,
    };

    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken)
    {
        using var view = await EditorShortcuts.ViewAsync(context, cancellationToken);
        if (view is not null)
        {
            var extent = view.Selection.Extent;
            await service.EditCodeAsync(view.Document, LocalPilotService.PathOf(view), extent.Start, extent.End, cancellationToken);
        }
    }
}

/// <summary>Explain / Fix / Refactor / Tests / Docs for the selection (the whole file when nothing is selected), as in VS Code.</summary>
internal abstract class EditorActionCommand(LocalPilotService service, EditorAction action) : Command
{
    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken)
    {
        string? path;
        string? code = null;
        int first = 0;
        int last = 0;
        using (var view = await EditorShortcuts.ViewAsync(context, cancellationToken))
        {
            if (view is null || (path = LocalPilotService.PathOf(view)) is null)
            {
                return;
            }

            var range = view.Selection.Extent;
            if (range.Length > 0)
            {
                code = range.CopyToString();
                first = view.Document.GetLineNumberFromPosition(range.Start) + 1;
                last = view.Document.GetLineNumberFromPosition(range.End) + 1;
            }
        }

        await service.RunEditorActionAsync(action, path, code, first, last, cancellationToken);
    }
}

[VisualStudioContribution]
internal sealed class ExplainSelectionCommand(LocalPilotService service) : EditorActionCommand(service, EditorAction.Explain)
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.ExplainSelection%")
    {
        Icon = new(ImageMoniker.KnownValues.StatusHelp, IconSettings.IconAndText),
        VisibleWhen = EditorShortcuts.InEditor,
    };
}

[VisualStudioContribution]
internal sealed class FixSelectionCommand(LocalPilotService service) : EditorActionCommand(service, EditorAction.Fix)
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.FixSelection%")
    {
        Icon = new(ImageMoniker.KnownValues.Bug, IconSettings.IconAndText),
        VisibleWhen = EditorShortcuts.InEditor,
    };
}

[VisualStudioContribution]
internal sealed class RefactorSelectionCommand(LocalPilotService service) : EditorActionCommand(service, EditorAction.Refactor)
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.RefactorSelection%")
    {
        Icon = new(ImageMoniker.KnownValues.Refactoring, IconSettings.IconAndText),
        VisibleWhen = EditorShortcuts.InEditor,
    };
}

[VisualStudioContribution]
internal sealed class GenerateTestsCommand(LocalPilotService service) : EditorActionCommand(service, EditorAction.Tests)
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.GenerateTests%")
    {
        Icon = new(ImageMoniker.KnownValues.Test, IconSettings.IconAndText),
        VisibleWhen = EditorShortcuts.InEditor,
    };
}

[VisualStudioContribution]
internal sealed class GenerateDocsCommand(LocalPilotService service) : EditorActionCommand(service, EditorAction.Docs)
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.GenerateDocs%")
    {
        Icon = new(ImageMoniker.KnownValues.XMLCommentTag, IconSettings.IconAndText),
        VisibleWhen = EditorShortcuts.InEditor,
    };
}

/// <summary>
/// Generate Commit Message (Ctrl+\, Ctrl+G; Extensions and Tools menus): VS Code's Source Control button. Git Changes
/// has no API for extensions, so the message is copied to the clipboard for its commit box.
/// </summary>
[VisualStudioContribution]
internal sealed class GenerateCommitMessageCommand(LocalPilotService service) : Command
{
    public override CommandConfiguration CommandConfiguration => new("%LocalPilot.CommitMessage%")
    {
        TooltipText = "%LocalPilot.CommitMessage.Tooltip%",
        Placements = [CommandPlacement.KnownPlacements.ExtensionsMenu, CommandPlacement.KnownPlacements.ToolsMenu],
        Icon = new(ImageMoniker.KnownValues.Commit, IconSettings.IconAndText),
        Shortcuts = [new CommandShortcutConfiguration(ModifierKey.Control, Key.VK_OEM_5, ModifierKey.Control, Key.G)],
    };

    public override Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken) => service.GenerateCommitMessageAsync(cancellationToken);
}
