using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;

namespace LocalPilot.Ssms.Chat;

/// <summary>View > Other Windows > LocalPilot Chat: the WPF chat, first shown as a tab on the right (where Solution Explorer docks).</summary>
[Guid(PackageIds.ChatWindowGuidString)]
public sealed class ChatToolWindow : ToolWindowPane
{
    public ChatToolWindow(ChatPaneViewModel viewModel)
        : base(null)
    {
        this.Caption = "LocalPilot";
        this.BitmapImageMoniker = KnownMonikers.Comment;
        this.Control = new ChatControl(viewModel);
        this.Content = this.Control;
    }

    public ChatControl Control { get; }

    /// <summary>The frame exists: position and appearance (Tools > Options > LocalPilot > Chat position and appearance).</summary>
    public override void OnToolWindowCreated()
    {
        base.OnToolWindowCreated();
        ThreadHelper.ThrowIfNotOnUIThread();
        SsmsChatLayout.Current?.Attach(this);
    }
}
