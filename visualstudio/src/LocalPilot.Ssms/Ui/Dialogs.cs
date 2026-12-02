using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace LocalPilot.Ssms.Ui;

/// <summary>
/// LocalPilot's small dialogs in SSMS: a confirmation (the shell's message box), a text prompt and a choice of actions
/// (themed <see cref="DialogWindow"/>s, parented to SSMS's main window, with keyboard access keys). UI thread only.
/// </summary>
internal static class Dialogs
{
    public static bool Confirm(IServiceProvider services, string question)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return VsShellUtilities.ShowMessageBox(services, question, "LocalPilot", OLEMSGICON.OLEMSGICON_QUERY, OLEMSGBUTTON.OLEMSGBUTTON_OKCANCEL, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST) == 1;
    }

    public static void Tell(IServiceProvider services, string message)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        VsShellUtilities.ShowMessageBox(services, message, "LocalPilot", OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
    }

    /// <summary>Asks for a line of text; null when cancelled.</summary>
    public static string? Prompt(string question, string initial)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var box = new TextBox { Text = initial, MinWidth = 360, Margin = new Thickness(0, 6, 0, 0) };
        box.SetResourceReference(FrameworkElement.StyleProperty, VsResourceKeys.ThemedDialogTextBoxStyleKey);
        AutomationProperties.SetName(box, question);
        var label = new Label { Content = question, Target = box, Padding = new Thickness(0) };
        label.SetResourceReference(FrameworkElement.StyleProperty, VsResourceKeys.ThemedDialogLabelStyleKey);
        string? result = null;
        var dialog = Build(new StackPanel { Children = { label, box } }, new[] { ("_OK", true), ("_Cancel", false) }, i =>
        {
            if (i == 0)
            {
                result = box.Text;
            }
        });
        dialog.Loaded += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };
        dialog.ShowModal();
        return result;
    }

    /// <summary>Offers <paramref name="choices"/> (access keys with "_"); the index picked, or -1 when cancelled.</summary>
    public static int Choose(string question, IReadOnlyList<string> choices)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var text = new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 };
        int picked = -1;
        var buttons = choices.Select(c => (c, false)).Concat(new[] { ("_Cancel", false) }).ToArray();
        var dialog = Build(text, buttons, i => picked = i < choices.Count ? i : -1);
        dialog.ShowModal();
        return picked;
    }

    private static DialogWindow Build(UIElement body, IReadOnlyList<(string Label, bool IsDefault)> buttons, Action<int> chose)
    {
        var dialog = new DialogWindow
        {
            Title = "LocalPilot",
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            HasMinimizeButton = false,
            HasMaximizeButton = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

        // The theme's dialog colours and control styles (Light, Dark, Blue).
        dialog.SetResourceReference(Control.BackgroundProperty, ThemedDialogColors.WindowPanelBrushKey);
        dialog.SetResourceReference(Control.ForegroundProperty, ThemedDialogColors.WindowPanelTextBrushKey);
        ThemedDialogStyleLoader.SetUseDefaultThemedDialogStyles(dialog, true);
        var row = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        for (int i = 0; i < buttons.Count; i++)
        {
            int index = i;
            var b = new Button
            {
                Content = new AccessText { Text = buttons[i].Label },
                IsDefault = buttons[i].IsDefault,
                IsCancel = i == buttons.Count - 1,
                MinWidth = 75,
                Margin = new Thickness(6, 0, 0, 0),
                Padding = new Thickness(10, 3, 10, 3),
            };
            b.SetResourceReference(FrameworkElement.StyleProperty, VsResourceKeys.ThemedDialogButtonStyleKey);
            AutomationProperties.SetName(b, buttons[i].Label.Replace("_", string.Empty));
            b.Click += (_, _) =>
            {
                chose(index);
                // Setting the result of a modal window closes it.
                dialog.DialogResult = index < buttons.Count - 1;
            };
            row.Children.Add(b);
        }

        dialog.Content = new StackPanel { Margin = new Thickness(14), Children = { body, row } };
        return dialog;
    }
}
