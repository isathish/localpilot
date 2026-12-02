using System.Windows.Controls;
using System.Windows.Input;
using LocalPilot.Acp.Chat;

namespace LocalPilot.Ssms.Chat;

/// <summary>The chat view: keyboard handling of the composer and following the newest answer.</summary>
public partial class ChatControl : UserControl
{
    private bool away;

    public ChatControl(ChatPaneViewModel viewModel)
    {
        this.InitializeComponent();
        this.DataContext = viewModel;
    }

    public void FocusInput() => this.Input.Focus();

    // Enter sends, Shift+Enter (or Ctrl+Enter) adds a line.
    private void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & (ModifierKeys.Shift | ModifierKeys.Control)) == 0)
        {
            e.Handled = true;
            if (this.DataContext is ChatPaneViewModel vm && vm.SendCommand.CanExecute(null))
            {
                vm.SendCommand.Execute(null);
            }
        }
    }

    // Keeps the newest content in view while streaming, unless the user scrolled up to read.
    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange == 0)
        {
            this.away = ScrollFollow.IsAway(this.Scroller.VerticalOffset, this.Scroller.ScrollableHeight);
        }
        else if (!this.away)
        {
            this.Scroller.ScrollToEnd();
        }
    }
}
