using System.Globalization;
using Avalonia.Data.Converters;

namespace ImageManager.App.Converters;

/// <summary>
/// Returns true only when a scrollbar has a meaningful positive scroll range,
/// keeping permanently reserved scrollbar lanes visually empty and non-interactive
/// whenever the content fits within the viewport.
/// </summary>
public sealed class PositiveScrollMaximumConverter : IValueConverter
{
    public static PositiveScrollMaximumConverter Instance { get; } = new();

    private const double ScrollableEpsilon = 0.01;

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is double maximum && double.IsFinite(maximum) && maximum > ScrollableEpsilon;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
