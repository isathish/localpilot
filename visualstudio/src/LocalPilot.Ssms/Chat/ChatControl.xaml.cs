using System.Windows.Controls;
using System.Windows.Input;
using LocalPilot.Acp.Chat;

namespace LocalPilot.Ssms.Chat;

/// <summary>The chat view: the composer's Enter key and following the newest answer (with "Jump to latest").</summary>
public partial class ChatControl : UserControl
{
    private readonly ChatPaneViewModel viewModel;
    private bool away;

    public ChatControl(ChatPaneViewModel viewModel)
    {
        this.InitializeComponent();
        this.viewModel = viewModel;
        this.DataContext = viewModel;
        // Raised on the UI thread (a send, a suggestion, an opened chat): pin the conversation to its end.
        viewModel.ScrollToEndRequested += this.FollowLatest;

        // Shown (also when SSMS restores the window at startup): the current-query chip, and the agent starts in the
        // background (a failed agent waits for Retry or Restart instead).
        this.IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
            {
                viewModel.RefreshCurrentQuery();
                viewModel.EnsureStarted();
            }
        };
    }

    public void FocusInput() => this.Input.Focus();

    // Enter (or Ctrl+Enter) sends, or picks the highlighted slash command; Shift+Enter adds a line.
    private void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            e.Handled = true;
            if (this.viewModel.SendCommand.CanExecute(null))
            {
                this.viewModel.SendCommand.Execute(null);
            }
        }
    }

    // Keeps the newest content in view while an answer streams, unless the user scrolled up to read.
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

        this.viewModel.AwayFromLatest = this.away && ScrollFollow.IsAway(this.Scroller.VerticalOffset, this.Scroller.ScrollableHeight);
    }

    private void OnJumpToLatest(object sender, System.Windows.RoutedEventArgs e)
    {
        this.FollowLatest();
        this.Input.Focus();
    }

    private void FollowLatest()
    {
        this.away = false;
        this.viewModel.AwayFromLatest = false;
        this.Scroller.ScrollToEnd();
    }
}
