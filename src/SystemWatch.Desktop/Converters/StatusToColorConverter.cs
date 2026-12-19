using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using SystemWatch.Shared.Models;

namespace SystemWatch.Desktop.Converters;

public class StatusToColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is MachineStatus status)
        {
            return status switch
            {
                MachineStatus.Online => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#a6e3a1")),
                MachineStatus.Offline => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#f38ba8")),
                MachineStatus.Updating => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#f9e2af")),
                _ => new SolidColorBrush((Color)ColorConverter.ConvertFromString("#6c7086"))
            };
        }
        return new SolidColorBrush(Colors.Gray);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

public class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}
