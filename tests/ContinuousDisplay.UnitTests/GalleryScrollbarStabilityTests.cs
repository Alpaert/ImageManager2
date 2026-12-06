using System.Globalization;
using System.Xml.Linq;
using ImageManager.App.Converters;
using ImageManager.App.Gallery;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class GalleryScrollbarStabilityTests
{
    [Theory]
    [InlineData(0d, false)]
    [InlineData(-10d, false)]
    [InlineData(0.005d, false)]
    [InlineData(double.NaN, false)]
    [InlineData(double.PositiveInfinity, false)]
    [InlineData(0.5d, true)]
    [InlineData(1d, true)]
    [InlineData(420d, true)]
    public void PositiveScrollMaximumConverter_MatchesScrollableRange(double maximum, bool expected)
    {
        var result = PositiveScrollMaximumConverter.Instance.Convert(
            maximum, typeof(bool), null, CultureInfo.InvariantCulture);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void PositiveScrollMaximumConverter_ReturnsFalseForNullOrNonDouble()
    {
        Assert.Equal(false, PositiveScrollMaximumConverter.Instance.Convert(null, typeof(bool), null, CultureInfo.InvariantCulture));
        Assert.Equal(false, PositiveScrollMaximumConverter.Instance.Convert("100", typeof(bool), null, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void ContinuousReflowOscillationGuard_BreaksTwoWidthPingPongAndSettlesOnNarrowerWidth()
    {
        var guard = new ContinuousReflowOscillationGuard();
        var t = TimeSpan.Zero;

        // 1000 -> 984 -> 1000 -> 984 -> 1000 rapid ping-pong
        Assert.True(guard.TryAllowWidthOnlyReflow(1000, 984, t, out var tripped1));
        Assert.False(tripped1);

        t += TimeSpan.FromMilliseconds(50);
        Assert.True(guard.TryAllowWidthOnlyReflow(984, 1000, t, out var tripped2));
        Assert.False(tripped2);

        t += TimeSpan.FromMilliseconds(50);
        Assert.True(guard.TryAllowWidthOnlyReflow(1000, 984, t, out var tripped3));
        Assert.False(tripped3);

        // 4th flip back toward the wider width trips and blocks so layout stays on 984 (unclipped).
        t += TimeSpan.FromMilliseconds(50);
        Assert.False(guard.TryAllowWidthOnlyReflow(984, 1000, t, out var tripped4));
        Assert.True(tripped4);
        Assert.True(guard.IsLocked);

        // Subsequent ping-pong attempts stay blocked without re-reporting justTripped.
        t += TimeSpan.FromMilliseconds(50);
        Assert.False(guard.TryAllowWidthOnlyReflow(984, 1000, t, out var tripped5));
        Assert.False(tripped5);
    }

    [Fact]
    public void ContinuousReflowOscillationGuard_AllowsFinalSettleToNarrowerWhenTripHappensOnShrink()
    {
        var guard = new ContinuousReflowOscillationGuard();
        var t = TimeSpan.Zero;

        Assert.True(guard.TryAllowWidthOnlyReflow(984, 1000, t, out _));
        t += TimeSpan.FromMilliseconds(50);
        Assert.True(guard.TryAllowWidthOnlyReflow(1000, 984, t, out _));
        t += TimeSpan.FromMilliseconds(50);
        Assert.True(guard.TryAllowWidthOnlyReflow(984, 1000, t, out _));

        // 4th transition shrinks 1000 -> 984: trips lock AND allows this final step onto 984.
        t += TimeSpan.FromMilliseconds(50);
        Assert.True(guard.TryAllowWidthOnlyReflow(1000, 984, t, out var justTripped));
        Assert.True(justTripped);
        Assert.True(guard.IsLocked);

        // Next bounce back to 1000 is blocked.
        t += TimeSpan.FromMilliseconds(50);
        Assert.False(guard.TryAllowWidthOnlyReflow(984, 1000, t, out _));
    }

    [Fact]
    public void ContinuousReflowOscillationGuard_AllowsNormalResizesAndReleasesAfterNewWidthOrCooldown()
    {
        var guard = new ContinuousReflowOscillationGuard();
        var t = TimeSpan.Zero;

        // Single open + close toggle of detail pane (only 2 transitions) must never trip.
        Assert.True(guard.TryAllowWidthOnlyReflow(1000, 688, t, out _));
        t += TimeSpan.FromMilliseconds(60);
        Assert.True(guard.TryAllowWidthOnlyReflow(688, 1000, t, out _));
        Assert.False(guard.IsLocked);

        // Trip the guard between 1000 and 984.
        t += TimeSpan.FromMilliseconds(60);
        Assert.True(guard.TryAllowWidthOnlyReflow(1000, 984, t, out _));
        t += TimeSpan.FromMilliseconds(60);
        Assert.True(guard.TryAllowWidthOnlyReflow(984, 1000, t, out _));
        t += TimeSpan.FromMilliseconds(60);
        Assert.True(guard.TryAllowWidthOnlyReflow(1000, 984, t, out _));
        t += TimeSpan.FromMilliseconds(60);
        Assert.False(guard.TryAllowWidthOnlyReflow(984, 1000, t, out _));
        Assert.True(guard.IsLocked);

        // A genuinely new width immediately releases the lock.
        t += TimeSpan.FromMilliseconds(60);
        Assert.True(guard.TryAllowWidthOnlyReflow(984, 820, t, out _));
        Assert.False(guard.IsLocked);

        // Re-trip and verify cooldown release.
        t += TimeSpan.FromMilliseconds(60);
        Assert.True(guard.TryAllowWidthOnlyReflow(820, 804, t, out _));
        t += TimeSpan.FromMilliseconds(60);
        Assert.True(guard.TryAllowWidthOnlyReflow(804, 820, t, out _));
        t += TimeSpan.FromMilliseconds(60);
        Assert.True(guard.TryAllowWidthOnlyReflow(820, 804, t, out _));
        t += TimeSpan.FromMilliseconds(60);
        Assert.False(guard.TryAllowWidthOnlyReflow(804, 820, t, out _));
        Assert.True(guard.IsLocked);

        t += ContinuousReflowOscillationGuard.LockReleaseCooldown + TimeSpan.FromMilliseconds(100);
        Assert.True(guard.TryAllowWidthOnlyReflow(804, 820, t, out _));
        Assert.False(guard.IsLocked);
    }

    [Fact]
    public void MainWindowXaml_ThumbnailScrollViewer_ReservesDedicatedVerticalScrollbarLane()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        string? mainWindowXamlPath = null;
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "src", "ImageManager.App", "Views", "MainWindow.axaml");
            if (File.Exists(candidate))
            {
                mainWindowXamlPath = candidate;
                break;
            }
            current = current.Parent;
        }

        Assert.NotNull(mainWindowXamlPath);
        var doc = XDocument.Load(mainWindowXamlPath!);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var scrollViewer = doc.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "ScrollViewer" &&
                                 string.Equals(e.Attribute(x + "Name")?.Value, "ThumbnailScrollViewer", StringComparison.Ordinal));

        Assert.NotNull(scrollViewer);
        Assert.Equal("False", scrollViewer!.Attribute("AllowAutoHide")?.Value);
        Assert.Equal("Disabled", scrollViewer.Attribute("HorizontalScrollBarVisibility")?.Value);
        Assert.Equal("Visible", scrollViewer.Attribute("VerticalScrollBarVisibility")?.Value);
    }
}
