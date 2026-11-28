using System.Collections.Concurrent;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace ImageManager.App.Converters;

public class HexToBrushConverter : IValueConverter
{
    private const int MaxCacheEntries = 2048;
    private static readonly ConcurrentDictionary<string, IBrush> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static readonly HexToBrushConverter Instance = new();

    public static IBrush? GetBrush(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var key = value.Trim();
        if (Cache.TryGetValue(key, out var cached))
            return cached;

        if (!TryParse(key, out var brush) || brush is null)
            return null;

        if (Cache.Count >= MaxCacheEntries)
            Cache.Clear();
        return Cache.GetOrAdd(key, brush);
    }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is string hex ? GetBrush(hex) : null;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();

    private static bool TryParse(string hex, out IBrush? brush)
    {
        brush = null;
        if (hex.StartsWith('#')) hex = hex[1..];

        try
        {
            byte a = 255, r = 0, g = 0, b = 0;
            if (hex.Length == 8)
            {
                a = byte.Parse(hex.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                r = byte.Parse(hex.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                g = byte.Parse(hex.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                b = byte.Parse(hex.AsSpan(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }
            else if (hex.Length == 6)
            {
                r = byte.Parse(hex.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                g = byte.Parse(hex.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                b = byte.Parse(hex.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }
            else return false;

            brush = new ImmutableSolidColorBrush(new Color(a, r, g, b));
            return true;
        }
        catch
        {
            return false;
        }
    }
}
