using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media.Imaging;

namespace ImageManager.App.Converters;

public class ByteArrayToBitmapConverter : IValueConverter
{
    // 缓存已解码的 Bitmap，避免 UI 线程重复 JPEG 解码
    // 使用引用相等：同一 byte[] 实例不解码两次；旧数组 GC 后缓存自动清除
    private static readonly ConditionalWeakTable<byte[], Bitmap> _cache = new();

    /// <summary>
    /// 在后台线程预解码字节数组并填入弱引用缓存，UI 绑定命中时零解码开销。
    /// </summary>
    public static void Predecode(byte[]? data)
    {
        if (data is not { Length: > 0 } || Application.Current is null)
            return;

        try
        {
            _ = _cache.GetValue(data, Decode);
        }
        catch
        {
            // Ignore corrupt image bytes or headless test environments without platform render interface.
        }
    }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not byte[] data || data.Length == 0)
            return null;

        return _cache.GetValue(data, Decode);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }

    private static Bitmap Decode(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        return new Bitmap(ms);
    }
}
