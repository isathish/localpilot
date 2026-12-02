using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace LocalPilot.Ssms.Native;

/// <summary>One InfoBar action: its text, whether it is a button (else a link), and what it does.</summary>
internal sealed record InfoBarAction(string Text, Action Run, bool IsButton = false);

/// <summary>
/// One InfoBar in one host (SSMS's main window or the chat tool window), through the shell's InfoBar service
/// (IVsInfoBarUIFactory, IVsInfoBarHost). Showing it again replaces the previous one; the user's close button and
/// <see cref="Close"/> both remove it.
/// </summary>
internal sealed class InfoBarSlot : IVsInfoBarUIEvents
{
    private IVsInfoBarUIElement? element;
    private uint cookie;
    private IReadOnlyList<InfoBarAction> actions = Array.Empty<InfoBarAction>();

    /// <summary>The key of the bar on screen (to show a bar once per problem), or null.</summary>
    public string? Key { get; private set; }

    /// <summary>The key of a bar the user closed with its X (not shown again until the key changes).</summary>
    public string? DismissedKey { get; private set; }

    public bool IsShown => this.element is not null;

    /// <summary>The main window's InfoBar host (above the documents).</summary>
    public static IVsInfoBarHost? MainWindowHost(IVsShell? shell)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return shell is not null && ErrorHandler.Succeeded(shell.GetProperty((int)__VSSPROPID7.VSSPROPID_MainWindowInfoBarHost, out object host))
            ? host as IVsInfoBarHost
            : null;
    }

    /// <summary>A tool window's InfoBar host (above its content).</summary>
    public static IVsInfoBarHost? FrameHost(IVsWindowFrame? frame)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return frame is not null && ErrorHandler.Succeeded(frame.GetProperty((int)__VSFPROPID7.VSFPROPID_InfoBarHost, out object host))
            ? host as IVsInfoBarHost
            : null;
    }

    /// <summary>Shows a bar (replacing this slot's previous one). False when the host or factory is missing.</summary>
    public bool Show(IVsInfoBarHost? host, IVsInfoBarUIFactory? factory, string key, string text, ImageMoniker icon, params InfoBarAction[] actions)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        this.Close();
        if (host is null || factory is null)
        {
            return false;
        }

        var items = new List<InfoBarActionItem>();
        foreach (var a in actions)
        {
            items.Add(a.IsButton ? new InfoBarButton(a.Text, a) : new InfoBarHyperlink(a.Text, a));
        }

        var model = new InfoBarModel(new[] { new InfoBarTextSpan(text) }, items, icon, isCloseButtonVisible: true);
        var created = factory.CreateInfoBar(model);
        if (created is null)
        {
            return false;
        }

        created.Advise(this, out this.cookie);
        host.AddInfoBar(created);
        this.element = created;
        this.actions = actions;
        this.Key = key;
        return true;
    }

    /// <summary>Removes the bar (not counted as the user dismissing it).</summary>
    public void Close()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var shown = this.element;
        if (shown is null)
        {
            return;
        }

        this.Detach(shown);
        shown.Close();
    }

    /// <summary>Forgets a dismissal, so the same bar may show again (a new problem, a new approval).</summary>
    public void ResetDismissed() => this.DismissedKey = null;

    public void OnClosed(IVsInfoBarUIElement infoBarUIElement)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (ReferenceEquals(infoBarUIElement, this.element))
        {
            // Closed by the user (Close() detaches first).
            this.DismissedKey = this.Key;
            this.Detach(infoBarUIElement);
        }
    }

    public void OnActionItemClicked(IVsInfoBarUIElement infoBarUIElement, IVsInfoBarActionItem actionItem)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (actionItem.ActionContext is InfoBarAction action && this.actions.Contains(action))
        {
            action.Run();
        }
    }

    private void Detach(IVsInfoBarUIElement shown)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (this.cookie != 0)
        {
            shown.Unadvise(this.cookie);
            this.cookie = 0;
        }

        this.element = null;
        this.Key = null;
        this.actions = Array.Empty<InfoBarAction>();
    }
}
