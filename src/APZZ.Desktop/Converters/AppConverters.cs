using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using APZZ.Core.Enums;

namespace APZZ.Desktop.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool flag = value is bool b && b;
        if (Invert) flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b && !b;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b && !b;
}

public sealed class NullOrEmptyToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool hasValue = value switch
        {
            null => false,
            string s => !string.IsNullOrWhiteSpace(s),
            _ => true
        };
        if (Invert) hasValue = !hasValue;
        return hasValue ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class EnumMatchConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is null || parameter is null) return false;
        return string.Equals(value.ToString(), parameter.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is bool b && b && parameter is not null && Enum.TryParse(targetType, parameter.ToString(), out var parsed))
        {
            return parsed;
        }
        return Binding.DoNothing;
    }
}

public sealed class StatusToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush GreenBrush = new((Color)ColorConverter.ConvertFromString("#16A765"));
    private static readonly SolidColorBrush AmberBrush = new((Color)ColorConverter.ConvertFromString("#D99B26"));
    private static readonly SolidColorBrush RedBrush = new((Color)ColorConverter.ConvertFromString("#D64545"));
    private static readonly SolidColorBrush MutedBrush = new((Color)ColorConverter.ConvertFromString("#6B7973"));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value switch
        {
            true => GreenBrush,
            false => MutedBrush,
            MsiHealthStatus.Healthy => GreenBrush,
            MsiHealthStatus.MultipleInstances => AmberBrush,
            MsiHealthStatus.NotResponding => RedBrush,
            MsiHealthStatus.NotRunning => MutedBrush,
            FreeFireDetectionStatus.Detected => GreenBrush,
            FreeFireDetectionStatus.Checking => AmberBrush,
            LicenseStatus.Activated => GreenBrush,
            LicenseStatus.Trial => AmberBrush,
            LicenseStatus.Expired or LicenseStatus.Invalid => RedBrush,
            OptimizationStatus.Active => GreenBrush,
            OptimizationStatus.Failed => RedBrush,
            _ => MutedBrush
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
