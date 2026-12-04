using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace AutoParser.App;

/// <summary>Выбор стиля по булеву значению: true → <see cref="TrueStyle"/>, false → <see cref="FalseStyle"/>.</summary>
public class BoolToStyleConverter : IValueConverter
{
    public Style? TrueStyle { get; set; }
    public Style? FalseStyle { get; set; }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? TrueStyle : FalseStyle;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
