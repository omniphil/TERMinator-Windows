using System.Globalization;
using System.IO;
using System.Windows.Data;
using System.Windows.Media.Imaging;

namespace TERMinator.Windows.Converters;

/// <summary>
/// Converts a SnapshotImagePath string into a BitmapImage. Bypasses WPF's
/// per-URI BitmapImage cache for absolute file paths so a freshly captured
/// snapshot replaces the previous version on the same path. Pack URIs
/// (the bundled default snapshots under /Assets/snapshots) pass through.
/// </summary>
public class SnapshotPathToImageConverter : IValueConverter
{
    private const string DefaultPackPath = "/Assets/snapshots/no_snapshot.png";

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var path = value as string;
        if (string.IsNullOrEmpty(path))
            return LoadPackUri(DefaultPackPath);

        if (path.StartsWith("/Assets", StringComparison.OrdinalIgnoreCase))
            return LoadPackUri(path);

        if (!File.Exists(path))
            return LoadPackUri(DefaultPackPath);

        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.UriSource = new Uri(path, UriKind.Absolute);
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();

    private static BitmapImage LoadPackUri(string path)
    {
        var bmp = new BitmapImage(new Uri($"pack://application:,,,{path}"));
        bmp.Freeze();
        return bmp;
    }
}
