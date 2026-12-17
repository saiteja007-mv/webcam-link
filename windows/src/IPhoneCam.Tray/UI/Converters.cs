using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace IPhoneCam.Tray.UI;

public sealed class InverseBoolToVisibility : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Width to the height of a 16:9 box.</summary>
public sealed class AspectHeight : IValueConverter
{
    public static readonly AspectHeight Instance = new();
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double w && w > 0 ? Math.Round(w * 9 / 16) : 0d;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class NullToCollapsed : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is null || value is string { Length: 0 } ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
