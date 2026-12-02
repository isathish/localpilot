using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;

namespace LocalPilot.Ssms.Settings;

/// <summary>View > Other Windows > LocalPilot Settings: the Settings page, a tab in the document well.</summary>
[Guid(PackageIds.SettingsWindowGuidString)]
public sealed class SettingsToolWindow : ToolWindowPane
{
    public SettingsToolWindow(SettingsPaneViewModel viewModel)
        : base(null)
    {
        this.Caption = "LocalPilot Settings";
        this.BitmapImageMoniker = KnownMonikers.Settings;
        this.ViewModel = viewModel;
        this.Content = new SettingsControl(viewModel);
    }

    public SettingsPaneViewModel ViewModel { get; }
}
