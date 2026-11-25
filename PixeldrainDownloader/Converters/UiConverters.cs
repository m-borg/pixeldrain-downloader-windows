using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using PixeldrainDownloader.Core.Models;
using PixeldrainDownloader.Helpers;

namespace PixeldrainDownloader.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var flag = value is bool b && b;
        if (parameter is string s && s.Equals("Invert", StringComparison.OrdinalIgnoreCase))
        {
            flag = !flag;
        }
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class StringNotEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var hasText = value is string s && !string.IsNullOrEmpty(s);
        if (parameter is string p && p.Equals("Invert", StringComparison.OrdinalIgnoreCase))
        {
            hasText = !hasText;
        }
        return hasText ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class FilenameToIconConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => NativeInterop.GetFileIconForFilename(value as string);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class StatusToProgressBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var status = value is DownloadStatusKind s ? s : DownloadStatusKind.Queued;
        var key = status switch
        {
            DownloadStatusKind.Completed => "SuccessBrush",
            DownloadStatusKind.SwitchingMirror or DownloadStatusKind.Paused => "WarningBrush",
            DownloadStatusKind.Failed => "DangerBrush",
            _ => "AccentBrush"
        };
        return Application.Current.TryFindResource(key) ?? Brushes.DeepSkyBlue;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class StatusToTextBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var status = value is DownloadStatusKind s ? s : DownloadStatusKind.Queued;
        var key = status switch
        {
            DownloadStatusKind.Completed => "SuccessBrush",
            DownloadStatusKind.Failed => "DangerBrush",
            DownloadStatusKind.SwitchingMirror => "WarningBrush",
            _ => "SecondaryTextBrush"
        };
        return Application.Current.TryFindResource(key) ?? Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class BypassToForegroundBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var isBypass = value is bool b && b;
        var key = isBypass ? "TealBrush" : "AccentBrush";
        return Application.Current.TryFindResource(key) ?? Brushes.Teal;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class BypassToBackgroundBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var isBypass = value is bool b && b;
        var key = isBypass ? "TealPillBackgroundBrush" : "AccentPillBackgroundBrush";
        return Application.Current.TryFindResource(key) ?? Brushes.Transparent;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class ProgressToWidthConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length >= 2
            && values[0] is double fraction
            && values[1] is double trackWidth
            && !double.IsNaN(trackWidth)
            && trackWidth > 0)
        {
            var clamped = Math.Clamp(fraction, 0.0, 1.0);
            if (clamped <= 0) return 0.0;
            return Math.Max(6.0, clamped * trackWidth);
        }
        return 0.0;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
