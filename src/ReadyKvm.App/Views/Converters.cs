using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace ReadyKvm.App.Views;

/// <summary>Visible when the bound text isn't empty (a status line, a problem), collapsed otherwise.</summary>
public sealed class HasTextToVisibility : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
