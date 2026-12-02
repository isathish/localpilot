using System.ComponentModel;
using LocalPilot.Acp.Chat;
using Microsoft.VisualStudio.Shell;

namespace LocalPilot.Ssms;

/// <summary>Where the SSMS chat goes (SSMS's window frame can dock, be a document tab, or float).</summary>
public enum SsmsChatPosition
{
    [Description("Docked (beside Solution Explorer at first)")]
    Docked,

    [Description("Bottom, with the Output window")]
    Bottom,

    [Description("Document tab")]
    DocumentTab,

    [Description("Floating window")]
    Floating,
}

public enum SsmsDensity
{
    Comfortable,
    Compact,
}

public enum SsmsTextSize
{
    Small,
    Default,
    Large,
}

public enum SsmsMotion
{
    System,
    Reduced,
}

public enum SsmsMessageWidth
{
    Full,
    Readable,
    Narrow,
}

public enum SsmsToolSteps
{
    Shown,
    Hidden,
}

public enum SsmsAccent
{
    Subtle,
    Accent,
}

/// <summary>
/// Tools > Options > LocalPilot > Chat position and appearance. Density, text size and motion are LocalPilot's shared
/// <c>appearance.*</c> settings, kept in step with ~/.localpilot/config.json (VS Code, the CLI, Visual Studio) whenever
/// the agent runs. OK applies to the open chat at once.
/// </summary>
[DesignerCategory("code")]
public sealed class SsmsAppearanceOptions : DialogPage
{
    /// <summary>Raised (on the UI thread) after OK, and after the agent's shared values were taken.</summary>
    public event EventHandler? Changed;

    [Category("Position")]
    [DisplayName("Chat position")]
    [Description("Where the chat goes. OK moves an open chat; View > Other Windows > LocalPilot Chat and Window > Move LocalPilot Chat To use it too. SSMS remembers where you drag the chat; Window > Move LocalPilot Chat To > Reset Chat Position docks it beside Solution Explorer again.")]
    [DefaultValue(SsmsChatPosition.Docked)]
    [TypeConverter(typeof(EnumDescriptionConverter<SsmsChatPosition>))]
    public SsmsChatPosition ChatPosition { get; set; } = SsmsChatPosition.Docked;

    /// <summary>The position last applied to the window frame (so a new frame is moved only when the setting changed).</summary>
    [Browsable(false)]
    public string AppliedPosition { get; set; } = string.Empty;

    [Category("Shared with VS Code and the CLI")]
    [DisplayName("Density")]
    [Description("Spacing in the chat: Comfortable or Compact (appearance.density in ~/.localpilot/config.json).")]
    [DefaultValue(SsmsDensity.Comfortable)]
    public SsmsDensity Density { get; set; } = SsmsDensity.Comfortable;

    [Category("Shared with VS Code and the CLI")]
    [DisplayName("Text size")]
    [Description("Text size relative to SSMS's environment font: Small (90%), Default or Large (111%) (appearance.textSize).")]
    [DefaultValue(SsmsTextSize.Default)]
    public SsmsTextSize TextSize { get; set; } = SsmsTextSize.Default;

    [Category("Shared with VS Code and the CLI")]
    [DisplayName("Motion")]
    [Description("Animations: System follows Windows' animation setting; Reduced turns them off (appearance.motion). The SSMS chat has no animations today; the value is kept for VS Code and Visual Studio.")]
    [DefaultValue(SsmsMotion.System)]
    public SsmsMotion Motion { get; set; } = SsmsMotion.System;

    [Category("Chat")]
    [DisplayName("Chat font")]
    [Description("A font family for the chat, for example Segoe UI. Empty: SSMS's environment font (Tools > Options > Environment > Fonts and Colors).")]
    [DefaultValue("")]
    public string FontFamily { get; set; } = string.Empty;

    [Category("Chat")]
    [DisplayName("Code font")]
    [Description("The font of code blocks and approvals, as a list WPF tries in order. Set it to your query editor's font to match it.")]
    [DefaultValue(ChatAppearance.DefaultCodeFont)]
    public string CodeFontFamily { get; set; } = ChatAppearance.DefaultCodeFont;

    [Category("Chat")]
    [DisplayName("Message width")]
    [Description("How wide the conversation may grow: Full, Readable (about 100 characters) or Narrow (about 75), centred. Useful as a document tab.")]
    [DefaultValue(SsmsMessageWidth.Full)]
    public SsmsMessageWidth MessageWidth { get; set; } = SsmsMessageWidth.Full;

    [Category("Chat")]
    [DisplayName("Tool steps")]
    [Description("Show the steps LocalPilot takes (reading files, running queries) or only answers, approvals and notices.")]
    [DefaultValue(SsmsToolSteps.Shown)]
    public SsmsToolSteps ToolSteps { get; set; } = SsmsToolSteps.Shown;

    [Category("Chat")]
    [DisplayName("Compact message box")]
    [Description("Start the message box at one line high.")]
    [DefaultValue(false)]
    public bool CompactComposer { get; set; }

    [Category("Chat")]
    [DisplayName("Accent colour")]
    [Description("Subtle: theme borders. Accent: your messages outlined in the theme's accent colour. Both follow the SSMS theme.")]
    [DefaultValue(SsmsAccent.Subtle)]
    public SsmsAccent Accent { get; set; } = SsmsAccent.Subtle;

    [Category("Chat")]
    [DisplayName("Rounded corners")]
    [Description("Round the corners of messages, code blocks and approvals.")]
    [DefaultValue(true)]
    public bool RoundedCorners { get; set; } = true;

    /// <summary>The chat's appearance from these options.</summary>
    public ChatAppearance ToAppearance() => new ChatAppearance
    {
        Shared = this.Shared,
        FontFamily = this.FontFamily,
        CodeFontFamily = this.CodeFontFamily,
        MessageWidth = this.MessageWidth.ToString().ToLowerInvariant(),
        ShowSuggestions = true,
        ToolSteps = this.ToolSteps == SsmsToolSteps.Hidden ? "hidden" : "collapsed",
        CompactComposer = this.CompactComposer,
        Accent = this.Accent.ToString().ToLowerInvariant(),
        RoundedCorners = this.RoundedCorners,
    }.Normalized();

    /// <summary>The shared values (density, text size, motion) as config.json spells them.</summary>
    [Browsable(false)]
    public SharedAppearance Shared => SharedAppearance.Of(
        this.Density.ToString().ToLowerInvariant(),
        this.TextSize.ToString().ToLowerInvariant(),
        this.Motion.ToString().ToLowerInvariant());

    /// <summary>The <see cref="ChatPlacement"/> id of the position option.</summary>
    [Browsable(false)]
    public string PlacementId => PlacementOf(this.ChatPosition);

    public static string PlacementOf(SsmsChatPosition p) => p switch
    {
        SsmsChatPosition.Bottom => ChatPlacement.Bottom,
        SsmsChatPosition.DocumentTab => ChatPlacement.Document,
        SsmsChatPosition.Floating => ChatPlacement.Floating,
        _ => ChatPlacement.SolutionExplorer,
    };

    /// <summary>Takes shared values from the agent's config.json, saves them and applies them.</summary>
    public void TakeShared(SharedAppearance values)
    {
        this.Density = Parse(values.Density, SsmsDensity.Comfortable);
        this.TextSize = Parse(values.TextSize, SsmsTextSize.Default);
        this.Motion = Parse(values.Motion, SsmsMotion.System);
        this.SaveSettingsToStorage();
        this.Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Saves the position the frame was moved to.</summary>
    public void SetPosition(SsmsChatPosition position, bool applied)
    {
        this.ChatPosition = position;
        if (applied)
        {
            this.AppliedPosition = PlacementOf(position);
        }

        this.SaveSettingsToStorage();
    }

    protected override void OnApply(PageApplyEventArgs e)
    {
        base.OnApply(e);
        if (e.ApplyBehavior == ApplyKind.Apply)
        {
            this.Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private static T Parse<T>(string value, T fallback)
        where T : struct => Enum.TryParse(value, ignoreCase: true, out T v) ? v : fallback;
}

/// <summary>Shows an enum's [Description] in the Options grid's drop-down.</summary>
public sealed class EnumDescriptionConverter<T> : EnumConverter
    where T : struct, Enum
{
    public EnumDescriptionConverter()
        : base(typeof(T))
    {
    }

    public override object? ConvertTo(ITypeDescriptorContext? context, System.Globalization.CultureInfo? culture, object? value, Type destinationType)
    {
        if (destinationType == typeof(string) && value is T v)
        {
            var field = typeof(T).GetField(v.ToString());
            if (field?.GetCustomAttributes(typeof(DescriptionAttribute), false).FirstOrDefault() is DescriptionAttribute d)
            {
                return d.Description;
            }
        }

        return base.ConvertTo(context, culture, value, destinationType);
    }

    public override object? ConvertFrom(ITypeDescriptorContext? context, System.Globalization.CultureInfo? culture, object value)
    {
        if (value is string s)
        {
            foreach (var field in typeof(T).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
            {
                if (field.GetCustomAttributes(typeof(DescriptionAttribute), false).FirstOrDefault() is DescriptionAttribute d && d.Description == s)
                {
                    return field.GetValue(null);
                }
            }
        }

        return base.ConvertFrom(context, culture, value);
    }
}
