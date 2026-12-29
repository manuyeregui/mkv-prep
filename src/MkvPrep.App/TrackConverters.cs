using System.Globalization;
using System.Windows;
using System.Windows.Data;
using MkvPrep.Core;

namespace MkvPrep.App;

public sealed class TrackLabelConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        TrackKind.Video => "Video",
        TrackKind.Audio => "Audio",
        TrackKind.Subtitles => "Subtitles",
        TrackKind.Other => "Other",
        _ => "—"
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class BitrateMbpsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is long bitrate && bitrate >= 0 ? (bitrate / 1_000_000d).ToString("F2", culture) : "—";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class TrackSizeConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values[0] is not long bytes) return "—";
        decimal size = bytes / 1_000_000_000m;
        string label = size.ToString("F2", culture) + " GB";
        if (values[1] is not long fileSize || fileSize <= 0) return label;
        double share = bytes / (double)fileSize;
        string percent = share.ToString("P2", culture);
        return $"{label} ({percent})";
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        targetTypes.Select(_ => Binding.DoNothing).ToArray();
}

public sealed class TrackCompatibilityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is not PlannedTrack track) return CompatibilityStatus.Unknown;
        return CompatibilityEvaluator.ForTrack(values[1] as DeviceProfile, track);
    }
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => targetTypes.Select(_ => Binding.DoNothing).ToArray();
}
