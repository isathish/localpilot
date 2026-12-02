using LocalPilot.Acp.Hosting;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace LocalPilot.Ssms.Native;

/// <summary>
/// SSMS's status bar (IVsStatusbar): the agent's state and model as text ("LocalPilot: Working… (qwen3:8b)") with the
/// standard animation while it starts or works. The status bar is shared with SSMS itself, so the text is written only
/// when LocalPilot's state changes, and never while another component froze it. IVsStatusbar has no click events, so
/// the click action is the LocalPilot toolbar's status button.
/// </summary>
internal sealed class StatusBar
{
    private readonly IVsStatusbar? statusBar;
    private object animationIcon = (short)Constants.SBAI_General;
    private bool animating;

    public StatusBar(IVsStatusbar? statusBar) => this.statusBar = statusBar;

    public void Show(ActivityDisplay display)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (this.statusBar is null)
        {
            return;
        }

        if (this.animating != display.IsAnimated)
        {
            this.statusBar.Animation(display.IsAnimated ? 1 : 0, ref this.animationIcon);
            this.animating = display.IsAnimated;
        }

        if (ErrorHandler.Succeeded(this.statusBar.IsFrozen(out int frozen)) && frozen == 0)
        {
            this.statusBar.SetText(display.Text);
        }
    }
}
