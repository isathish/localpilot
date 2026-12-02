using LocalPilot.Acp.Chat;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.ToolWindows;

namespace LocalPilot.VisualStudio.ToolWindows;

// The chat's other positions. VisualStudio.Extensibility reads a tool window's ToolWindowConfiguration when the
// extension is built (it goes into extension.json), so a placement cannot change at run time and there is no API to move
// a window frame out of process. Each position is therefore its own tool window with a fixed default placement, all
// showing the same chat; LocalPilotService shows the one Tools > Options > LocalPilot > Chat position names and hides the
// others. Visual Studio remembers where the user drags each of them, as for any tool window.

/// <summary>The chat in its own pane to the right of the editor (not a tab of Solution Explorer's group).</summary>
[VisualStudioContribution]
internal sealed class ChatRightToolWindow(LocalPilotService service) : ChatWindowBase(service, ChatPlacement.Right)
{
    public override ToolWindowConfiguration ToolWindowConfiguration => new()
    {
        Placement = ToolWindowPlacement.DocumentWell,
        DockDirection = Dock.Right,
        AllowAutoCreation = true,
        Toolbar = new ToolWindowToolbar(ChatToolWindow.Toolbar),
    };
}

/// <summary>The chat in its own pane to the left of the editor (where Toolbox and Server Explorer dock).</summary>
[VisualStudioContribution]
internal sealed class ChatLeftToolWindow(LocalPilotService service) : ChatWindowBase(service, ChatPlacement.Left)
{
    public override ToolWindowConfiguration ToolWindowConfiguration => new()
    {
        Placement = ToolWindowPlacement.DocumentWell,
        DockDirection = Dock.Left,
        AllowAutoCreation = true,
        Toolbar = new ToolWindowToolbar(ChatToolWindow.Toolbar),
    };
}

/// <summary>The chat at the bottom, as a tab beside Output and Error List (the Output window's tool window id).</summary>
[VisualStudioContribution]
internal sealed class ChatBottomToolWindow(LocalPilotService service) : ChatWindowBase(service, ChatPlacement.Bottom)
{
    public override ToolWindowConfiguration ToolWindowConfiguration => new()
    {
        // ToolWindowGuids80.Outputwindow (vsshlids.h / Microsoft.VisualStudio.Shell.Interop).
        Placement = ToolWindowPlacement.DockedTo(new Guid("34e76e81-ee4a-11d0-ae2e-00a0c90fffc3")),
        AllowAutoCreation = true,
        Toolbar = new ToolWindowToolbar(ChatToolWindow.Toolbar),
    };
}

/// <summary>The chat as an editor tab: the most room for long answers and code.</summary>
[VisualStudioContribution]
internal sealed class ChatDocumentToolWindow(LocalPilotService service) : ChatWindowBase(service, ChatPlacement.Document)
{
    public override ToolWindowConfiguration ToolWindowConfiguration => new()
    {
        Placement = ToolWindowPlacement.DocumentWell,
        AllowAutoCreation = true,
        Toolbar = new ToolWindowToolbar(ChatToolWindow.Toolbar),
    };
}

/// <summary>The chat in its own floating window (for a second monitor).</summary>
[VisualStudioContribution]
internal sealed class ChatFloatingToolWindow(LocalPilotService service) : ChatWindowBase(service, ChatPlacement.Floating)
{
    public override ToolWindowConfiguration ToolWindowConfiguration => new()
    {
        Placement = ToolWindowPlacement.Floating,
        AllowAutoCreation = true,
        Toolbar = new ToolWindowToolbar(ChatToolWindow.Toolbar),
    };
}
