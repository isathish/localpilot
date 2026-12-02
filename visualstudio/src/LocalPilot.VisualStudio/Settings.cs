using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Settings;

namespace LocalPilot.VisualStudio;

/// <summary>
/// Tools > Options > LocalPilot. Only what Visual Studio needs to start the agent lives here; providers, models,
/// approvals and the rest are LocalPilot's own settings in ~/.localpilot/config.json, shared with the CLI and VS Code.
/// </summary>
internal static class LocalPilotSettings
{
    [VisualStudioContribution]
    internal static SettingCategory Category { get; } = new("localpilot", "%LocalPilot.Settings.Category%")
    {
        Description = "%LocalPilot.Settings.Category.Description%",
    };

    [VisualStudioContribution]
    internal static Setting.String NodePath { get; } = new("nodePath", "%LocalPilot.Settings.NodePath%", Category, defaultValue: string.Empty)
    {
        Description = "%LocalPilot.Settings.NodePath.Description%",
    };

    [VisualStudioContribution]
    internal static Setting.String ExtraArgs { get; } = new("extraArgs", "%LocalPilot.Settings.ExtraArgs%", Category, defaultValue: string.Empty)
    {
        Description = "%LocalPilot.Settings.ExtraArgs.Description%",
    };

    [VisualStudioContribution]
    internal static Setting.Enum DefaultMode { get; } = new(
        "defaultMode",
        "%LocalPilot.Settings.DefaultMode%",
        Category,
        [
            new EnumSettingEntry("agent", "%LocalPilot.Settings.DefaultMode.Agent%"),
            new EnumSettingEntry("ask", "%LocalPilot.Settings.DefaultMode.Ask%"),
            new EnumSettingEntry("plan", "%LocalPilot.Settings.DefaultMode.Plan%"),
            new EnumSettingEntry("debug", "%LocalPilot.Settings.DefaultMode.Debug%"),
            new EnumSettingEntry("multitask", "%LocalPilot.Settings.DefaultMode.Multitask%"),
        ],
        defaultValue: "agent")
    {
        Description = "%LocalPilot.Settings.DefaultMode.Description%",
    };

    [VisualStudioContribution]
    internal static Setting.Boolean OpenEditedFiles { get; } = new("openEditedFiles", "%LocalPilot.Settings.OpenEditedFiles%", Category, defaultValue: true)
    {
        Description = "%LocalPilot.Settings.OpenEditedFiles.Description%",
    };

    [VisualStudioContribution]
    internal static Setting.Boolean ShowOnStartup { get; } = new("showOnStartup", "%LocalPilot.Settings.ShowOnStartup%", Category, defaultValue: true)
    {
        Description = "%LocalPilot.Settings.ShowOnStartup.Description%",
    };

    [VisualStudioContribution]
    internal static Setting.Boolean HighlightChanges { get; } = new("highlightChanges", "%LocalPilot.Settings.HighlightChanges%", Category, defaultValue: true)
    {
        Description = "%LocalPilot.Settings.HighlightChanges.Description%",
    };

    [VisualStudioContribution]
    internal static Setting.Boolean ShowReviewBar { get; } = new("showReviewBar", "%LocalPilot.Settings.ShowReviewBar%", Category, defaultValue: true)
    {
        Description = "%LocalPilot.Settings.ShowReviewBar.Description%",
    };

    [VisualStudioContribution]
    internal static Setting.Boolean ShowCodeLens { get; } = new("showCodeLens", "%LocalPilot.Settings.ShowCodeLens%", Category, defaultValue: true)
    {
        Description = "%LocalPilot.Settings.ShowCodeLens.Description%",
    };

    [VisualStudioContribution]
    internal static Setting.Boolean PreviewEdits { get; } = new("previewEdits", "%LocalPilot.Settings.PreviewEdits%", Category, defaultValue: true)
    {
        Description = "%LocalPilot.Settings.PreviewEdits.Description%",
    };
}
