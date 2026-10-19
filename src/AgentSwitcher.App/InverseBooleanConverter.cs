using System.Globalization;
using System.Windows.Data;

namespace AgentSwitcher.App;

public sealed class InverseBooleanConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var flag = value is bool b && b;
        if (targetType == typeof(System.Windows.Visibility))
            return flag ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
        return !flag;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is System.Windows.Visibility v)
            return v != System.Windows.Visibility.Visible;
        return value is bool b && !b;
    }
}
