using LocalPilot.Acp.Chat;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Settings;

namespace LocalPilot.VisualStudio;

/// <summary>
/// Tools > Options > LocalPilot > Chat appearance: where the chat opens and how it looks. Density, text size and motion
/// are LocalPilot's shared <c>appearance.*</c> settings: the extension keeps them in step with ~/.localpilot/config.json
/// (and so with VS Code and the CLI) whenever the agent runs. The rest is Visual Studio's own. Every change applies to the
/// open chat at once.
/// </summary>
internal static class AppearanceSettings
{
    [VisualStudioContribution]
    internal static SettingCategory Category { get; } = new("appearance", "%LocalPilot.Appearance.Category%", LocalPilotSettings.Category)
    {
        Description = "%LocalPilot.Appearance.Category.Description%",
    };

    [VisualStudioContribution]
    internal static Setting.Enum ChatPosition { get; } = new(
        "chatPosition",
        "%LocalPilot.Appearance.ChatPosition%",
        Category,
        [
            new EnumSettingEntry(ChatPlacement.SolutionExplorer, "%LocalPilot.Placement.SolutionExplorer%"),
            new EnumSettingEntry(ChatPlacement.Right, "%LocalPilot.Placement.Right%"),
            new EnumSettingEntry(ChatPlacement.Left, "%LocalPilot.Placement.Left%"),
            new EnumSettingEntry(ChatPlacement.Bottom, "%LocalPilot.Placement.Bottom%"),
            new EnumSettingEntry(ChatPlacement.Document, "%LocalPilot.Placement.Document%"),
            new EnumSettingEntry(ChatPlacement.Floating, "%LocalPilot.Placement.Floating%"),
        ],
        defaultValue: ChatPlacement.SolutionExplorer)
    {
        Description = "%LocalPilot.Appearance.ChatPosition.Description%",
    };

    [VisualStudioContribution]
    internal static Setting.Enum Density { get; } = new(
        "density",
        "%LocalPilot.Appearance.Density%",
        Category,
        [
            new EnumSettingEntry("comfortable", "%LocalPilot.Appearance.Density.Comfortable%"),
            new EnumSettingEntry("compact", "%LocalPilot.Appearance.Density.Compact%"),
        ],
        defaultValue: "comfortable")
    {
        Description = "%LocalPilot.Appearance.Density.Description%",
    };

    [VisualStudioContribution]
    internal static Setting.Enum TextSize { get; } = new(
        "textSize",
        "%LocalPilot.Appearance.TextSize%",
        Category,
        [
            new EnumSettingEntry("small", "%LocalPilot.Appearance.TextSize.Small%"),
            new EnumSettingEntry("default", "%LocalPilot.Appearance.TextSize.Default%"),
            new EnumSettingEntry("large", "%LocalPilot.Appearance.TextSize.Large%"),
        ],
        defaultValue: "default")
    {
        Description = "%LocalPilot.Appearance.TextSize.Description%",
    };

    [VisualStudioContribution]
    internal static Setting.Enum Motion { get; } = new(
        "motion",
        "%LocalPilot.Appearance.Motion%",
        Category,
        [
            new EnumSettingEntry("system", "%LocalPilot.Appearance.Motion.System%"),
            new EnumSettingEntry("reduced", "%LocalPilot.Appearance.Motion.Reduced%"),
        ],
        defaultValue: "system")
    {
        Description = "%LocalPilot.Appearance.Motion.Description%",
    };

    [VisualStudioContribution]
    internal static Setting.String FontFamily { get; } = new("fontFamily", "%LocalPilot.Appearance.FontFamily%", Category, defaultValue: string.Empty)
    {
        Description = "%LocalPilot.Appearance.FontFamily.Description%",
    };

    [VisualStudioContribution]
    internal static Setting.String CodeFontFamily { get; } = new("codeFontFamily", "%LocalPilot.Appearance.CodeFontFamily%", Category, defaultValue: ChatAppearance.DefaultCodeFont)
    {
        Description = "%LocalPilot.Appearance.CodeFontFamily.Description%",
    };

    [VisualStudioContribution]
    internal static Setting.Enum MessageWidth { get; } = new(
        "messageWidth",
        "%LocalPilot.Appearance.MessageWidth%",
        Category,
        [
            new EnumSettingEntry("full", "%LocalPilot.Appearance.MessageWidth.Full%"),
            new EnumSettingEntry("readable", "%LocalPilot.Appearance.MessageWidth.Readable%"),
            new EnumSettingEntry("narrow", "%LocalPilot.Appearance.MessageWidth.Narrow%"),
        ],
        defaultValue: "full")
    {
        Description = "%LocalPilot.Appearance.MessageWidth.Description%",
    };

    [VisualStudioContribution]
    internal static Setting.Boolean ShowSuggestions { get; } = new("showSuggestions", "%LocalPilot.Appearance.ShowSuggestions%", Category, defaultValue: true)
    {
        Description = "%LocalPilot.Appearance.ShowSuggestions.Description%",
    };

    [VisualStudioContribution]
    internal static Setting.Enum ToolSteps { get; } = new(
        "toolSteps",
        "%LocalPilot.Appearance.ToolSteps%",
        Category,
        [
            new EnumSettingEntry("collapsed", "%LocalPilot.Appearance.ToolSteps.Collapsed%"),
            new EnumSettingEntry("expanded", "%LocalPilot.Appearance.ToolSteps.Expanded%"),
            new EnumSettingEntry("hidden", "%LocalPilot.Appearance.ToolSteps.Hidden%"),
        ],
        defaultValue: "collapsed")
    {
        Description = "%LocalPilot.Appearance.ToolSteps.Description%",
    };

    [VisualStudioContribution]
    internal static Setting.Boolean CompactComposer { get; } = new("compactComposer", "%LocalPilot.Appearance.CompactComposer%", Category, defaultValue: false)
    {
        Description = "%LocalPilot.Appearance.CompactComposer.Description%",
    };

    [VisualStudioContribution]
    internal static Setting.Enum Accent { get; } = new(
        "accent",
        "%LocalPilot.Appearance.Accent%",
        Category,
        [
            new EnumSettingEntry("subtle", "%LocalPilot.Appearance.Accent.Subtle%"),
            new EnumSettingEntry("accent", "%LocalPilot.Appearance.Accent.Accent%"),
        ],
        defaultValue: "subtle")
    {
        Description = "%LocalPilot.Appearance.Accent.Description%",
    };

    [VisualStudioContribution]
    internal static Setting.Boolean RoundedCorners { get; } = new("roundedCorners", "%LocalPilot.Appearance.RoundedCorners%", Category, defaultValue: false)
    {
        Description = "%LocalPilot.Appearance.RoundedCorners.Description%",
    };

    /// <summary>
    /// The chat's appearance from a snapshot of this category. A snapshot may carry only some settings (a change
    /// notification), so the others keep their values in <paramref name="current"/>.
    /// </summary>
    internal static ChatAppearance Read(SettingValues v, ChatAppearance current)
    {
        T Get<T>(Setting<T> s, T fallback)
            where T : notnull => v.ContainsKey(s) ? v.ValueOrDefault(s, fallback) : fallback;

        return new ChatAppearance
        {
            Shared = SharedAppearance.Of(Get(Density, current.Shared.Density), Get(TextSize, current.Shared.TextSize), Get(Motion, current.Shared.Motion)),
            FontFamily = Get(FontFamily, current.FontFamily),
            CodeFontFamily = Get(CodeFontFamily, current.CodeFontFamily),
            MessageWidth = Get(MessageWidth, current.MessageWidth),
            ShowSuggestions = Get(ShowSuggestions, current.ShowSuggestions),
            ToolSteps = Get(ToolSteps, current.ToolSteps),
            CompactComposer = Get(CompactComposer, current.CompactComposer),
            Accent = Get(Accent, current.Accent),
            RoundedCorners = Get(RoundedCorners, current.RoundedCorners),
        }.Normalized();
    }

    /// <summary>The Visual Studio setting that holds one shared <c>appearance.*</c> key.</summary>
    internal static Setting.Enum ForSharedKey(string key) => key switch
    {
        AppearanceKeys.Density => Density,
        AppearanceKeys.TextSize => TextSize,
        AppearanceKeys.Motion => Motion,
        _ => throw new ArgumentOutOfRangeException(nameof(key), key, "Not a shared appearance key."),
    };
}
