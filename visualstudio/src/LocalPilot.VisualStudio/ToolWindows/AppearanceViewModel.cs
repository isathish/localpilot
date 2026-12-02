using System.Runtime.Serialization;
using LocalPilot.Acp.Chat;
using Microsoft.VisualStudio.Extensibility.UI;

namespace LocalPilot.VisualStudio.ToolWindows;

/// <summary>
/// The chat's and the Settings page's look, for Remote UI: the values of Tools > Options > LocalPilot > Chat position and
/// appearance worked out to sizes (<see cref="ChatAppearance"/>). ChatControl.xaml and SettingsControl.xaml bind to it as
/// <c>Appearance.*</c> where they used literal sizes; colours stay Visual Studio's theme brushes. Remote UI XAML cannot
/// compute, so every number the XAML needs is a property here, and changes reach the open windows at once.
/// </summary>
[DataContract]
internal sealed class AppearanceViewModel : NotifyPropertyChangedObject
{
    private ChatAppearance current = ChatAppearance.Default;

    /// <summary>"small", "default" or "large": the XAML picks Visual Studio's 90%, 100% or 111% environment font size.</summary>
    [DataMember]
    public string TextSize => this.current.Shared.TextSize;

    [DataMember]
    public string Density => this.current.Shared.Density;

    /// <summary>Motion set to "reduced": no indeterminate progress animation (the XAML also follows Windows' animation setting).</summary>
    [DataMember]
    public bool ReducedMotion => this.current.Shared.Motion == "reduced";

    /// <summary>The chat font family, or empty for Visual Studio's environment font.</summary>
    [DataMember]
    public string FontFamily => this.current.FontFamily;

    [DataMember]
    public bool HasCustomFont => this.current.FontFamily.Length > 0;

    [DataMember]
    public string CodeFontFamily => this.current.CodeFontFamily;

    [DataMember]
    public string RowMargin => this.current.RowMargin;

    [DataMember]
    public string CardPadding => this.current.CardPadding;

    [DataMember]
    public string ComposerMargin => this.current.ComposerMargin;

    [DataMember]
    public string ComposerPadding => this.current.ComposerPadding;

    [DataMember]
    public double ComposerMinHeight => this.current.ComposerMinHeight;

    [DataMember]
    public string CornerRadius => this.current.CornerRadius;

    [DataMember]
    public double MessageMaxWidth => this.current.MessageMaxWidth;

    [DataMember]
    public bool ShowSuggestions => this.current.ShowSuggestions;

    [DataMember]
    public bool ExpandToolSteps => this.current.ExpandToolSteps;

    [DataMember]
    public bool HideToolSteps => this.current.HideToolSteps;

    [DataMember]
    public bool UseAccent => this.current.UseAccent;

    public ChatAppearance Current => this.current;

    /// <summary>Applies new values; only the properties that changed are raised.</summary>
    public void Update(ChatAppearance next)
    {
        next = next.Normalized();
        var before = this.current;
        this.current = next;
        if (before == next)
        {
            return;
        }

        foreach (string name in Changed(before, next))
        {
            this.RaiseNotifyPropertyChangedEvent(name);
        }
    }

    /// <summary>The bound properties whose value differs between two appearances.</summary>
    internal static IEnumerable<string> Changed(ChatAppearance a, ChatAppearance b)
    {
        var props = new (string Name, Func<ChatAppearance, object> Get)[]
        {
            (nameof(TextSize), x => x.Shared.TextSize),
            (nameof(Density), x => x.Shared.Density),
            (nameof(ReducedMotion), x => x.Shared.Motion),
            (nameof(FontFamily), x => x.FontFamily),
            (nameof(HasCustomFont), x => x.FontFamily.Length > 0),
            (nameof(CodeFontFamily), x => x.CodeFontFamily),
            (nameof(RowMargin), x => x.RowMargin),
            (nameof(CardPadding), x => x.CardPadding),
            (nameof(ComposerMargin), x => x.ComposerMargin),
            (nameof(ComposerPadding), x => x.ComposerPadding),
            (nameof(ComposerMinHeight), x => x.ComposerMinHeight),
            (nameof(CornerRadius), x => x.CornerRadius),
            (nameof(MessageMaxWidth), x => x.MessageMaxWidth),
            (nameof(ShowSuggestions), x => x.ShowSuggestions),
            (nameof(ExpandToolSteps), x => x.ExpandToolSteps),
            (nameof(HideToolSteps), x => x.HideToolSteps),
            (nameof(UseAccent), x => x.UseAccent),
        };
        return props.Where(p => !Equals(p.Get(a), p.Get(b))).Select(p => p.Name);
    }
}
