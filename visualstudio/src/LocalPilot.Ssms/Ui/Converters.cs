using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace LocalPilot.Ssms.Ui;

/// <summary>True → Collapsed, false → Visible (the opposite of <see cref="BooleanToVisibilityConverter"/>).</summary>
public sealed class InvertedBoolToVisibility : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is Visibility v && v != Visibility.Visible;
}

/// <summary>Visible when the bound text equals the converter parameter (the Settings page shows one section).</summary>
public sealed class EqualsToVisibility : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        string.Equals(value as string, parameter as string, StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
