using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using LocalPilot.Acp.Chat;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace LocalPilot.Ssms.Chat;

/// <summary>
/// The SSMS chat's appearance as WPF resources: ChatControl.xaml uses these keys with DynamicResource where it had literal
/// sizes, and <see cref="Apply"/> fills them from <see cref="ChatAppearance"/> (Tools > Options > LocalPilot > Chat
/// position and appearance). Text size and font are resource references to SSMS's own environment font keys, so they
/// follow Tools > Options > Fonts and Colors; brushes are the theme's.
/// </summary>
public static class ChatAppearanceResources
{
    public const string CardPadding = "LocalPilot.CardPadding";
    public const string CardMargin = "LocalPilot.CardMargin";
    public const string CornerRadius = "LocalPilot.CornerRadius";
    public const string CodeFontFamily = "LocalPilot.CodeFontFamily";
    public const string ComposerMargin = "LocalPilot.ComposerMargin";
    public const string ComposerMinHeight = "LocalPilot.ComposerMinHeight";
    public const string MessageMaxWidth = "LocalPilot.MessageMaxWidth";
    public const string ToolStepVisibility = "LocalPilot.ToolStepVisibility";
    public const string UserCardBorderBrush = "LocalPilot.UserCardBorderBrush";

    /// <summary>Every key ChatControl.xaml may use (a test checks the XAML against this list).</summary>
    public static readonly string[] All = [CardPadding, CardMargin, CornerRadius, CodeFontFamily, ComposerMargin, ComposerMinHeight, MessageMaxWidth, ToolStepVisibility, UserCardBorderBrush];

    /// <summary>
    /// Sets the resources on <paramref name="control"/> and the text size and font on its "Root" element (the grid that
    /// set the environment font in XAML). Call again after a theme change: the accent brush is looked up then.
    /// </summary>
    public static void Apply(FrameworkElement control, ChatAppearance appearance)
    {
        var a = appearance.Normalized();
        var r = control.Resources;
        r[CardPadding] = Thickness(a.CardPadding);
        r[CardMargin] = Thickness(a.CardMargin);
        r[CornerRadius] = new CornerRadiusConverter().ConvertFromInvariantString(a.CornerRadius);
        r[CodeFontFamily] = new FontFamily(a.CodeFontFamily);
        r[ComposerMargin] = Thickness(a.IsCompact ? "6,4,6,6" : "8,6,8,8");
        r[ComposerMinHeight] = a.CompactComposer ? 24.0 : a.IsCompact ? 36.0 : 48.0;
        r[MessageMaxWidth] = a.MessageMaxWidth;
        r[ToolStepVisibility] = a.HideToolSteps ? Visibility.Collapsed : Visibility.Visible;
        object? accent = control.TryFindResource(a.UseAccent ? EnvironmentColors.AccentMediumBrushKey : EnvironmentColors.ToolWindowBorderBrushKey);
        r[UserCardBorderBrush] = accent as Brush ?? SystemColors.ActiveBorderBrush;

        var root = control.FindName("Root") as FrameworkElement ?? control;
        root.SetResourceReference(TextElement.FontSizeProperty, a.Shared.TextSize switch
        {
            "small" => VsFonts.Environment90PercentFontSizeKey,
            "large" => VsFonts.Environment111PercentFontSizeKey,
            _ => VsFonts.EnvironmentFontSizeKey,
        });
        if (a.FontFamily.Length > 0)
        {
            root.SetValue(TextElement.FontFamilyProperty, new FontFamily(a.FontFamily));
        }
        else
        {
            root.SetResourceReference(TextElement.FontFamilyProperty, VsFonts.EnvironmentFontFamilyKey);
        }
    }

    private static Thickness Thickness(string value) => (Thickness)new ThicknessConverter().ConvertFromInvariantString(value)!;
}
