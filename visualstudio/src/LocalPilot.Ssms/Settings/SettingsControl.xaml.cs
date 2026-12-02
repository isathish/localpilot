using System.Windows.Controls;

namespace LocalPilot.Ssms.Settings;

/// <summary>The LocalPilot Settings page (all its behavior is in <see cref="SettingsPaneViewModel"/>).</summary>
public partial class SettingsControl : UserControl
{
    public SettingsControl(SettingsPaneViewModel viewModel)
    {
        this.InitializeComponent();
        this.DataContext = viewModel;

        // Shown (also when SSMS restores the tab at startup): load it the first time.
        this.IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
            {
                viewModel.LoadIfNeeded();
            }
        };
    }
}
