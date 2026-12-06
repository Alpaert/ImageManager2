using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia.Data.Converters;
using Avalonia.Media.Imaging;

namespace ImageManager.App.Converters;

/// <summary>
/// Weakly caches decoded folder-card bitmaps by byte[] identity so scrolling/recycling
/// does not re-decode the same JPEG on the UI thread, while automatically releasing
/// bitmaps once FolderCoverSession clears ThumbnailData off-viewport.
/// </summary>
public sealed class FolderByteArrayToBitmapConverter : IValueConverter
{
    private static readonly ConditionalWeakTable<byte[], Bitmap> _cache = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not byte[] data || data.Length == 0)
            return null;

        return _cache.GetValue(data, static bytes =>
        {
            using var stream = new MemoryStream(bytes, writable: false);
            return new Bitmap(stream);
        });
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
