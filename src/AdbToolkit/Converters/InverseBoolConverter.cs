using System.Globalization;
using System.Windows.Data;

namespace AdbToolkit.Converters;

/// <summary>bool 取反（如 IsBusy → IsEnabled）。</summary>
public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? false : true;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? false : true;
}
