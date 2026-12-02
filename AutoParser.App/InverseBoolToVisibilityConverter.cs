using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace AutoParser.App;

/// <summary>Видимость, обратная булеву значению (false → Visible, true → Collapsed).</summary>
public class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Visibility.Collapsed;
}
