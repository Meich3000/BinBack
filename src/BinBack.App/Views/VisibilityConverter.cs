using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace BinBack.App.Views;

/// <summary>
/// Visible for <c>true</c>, a non-empty string or any other non-null value; Collapsed for <c>false</c>, null or an empty
/// string. <see cref="Invert"/> swaps the result.
/// </summary>
public sealed class VisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var visible = value switch
        {
            null => false,
            bool flag => flag,
            string text => !string.IsNullOrWhiteSpace(text),
            _ => true,
        };
        return visible != Invert ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
