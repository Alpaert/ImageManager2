using System.Diagnostics;
using System.Reflection;
using Avalonia;
using ImageManager.App.Controls;
using ImageManager.App.Helpers;
using ImageManager.App.Services;
using ImageManager.Core.Models;
using Xunit;

namespace ContinuousDisplay.UnitTests;

/// <summary>
/// P3 补充单元测试：覆盖 RegionSelectionGeometry、OnlineSearchHelper、WheelAnimationDiagnostics。
/// </summary>
public sealed class SecondaryHelpersUnitTests
{
    [Fact]
    public void RegionSelectionGeometry_ImageBounds_HandlesInvalidAndFitsCenteredWithZoomAndPan()
    {
        Assert.Equal(default, RegionSelectionGeometry.ImageBounds(new Size(0, 400), new PixelSize(100, 100), 1, default));
        Assert.Equal(default, RegionSelectionGeometry.ImageBounds(new Size(400, 400), new PixelSize(0, 100), 1, default));

        var bounds = RegionSelectionGeometry.ImageBounds(new Size(444, 444), new PixelSize(200, 100), zoom: 1.0, pan: default);
        // margin = min(22, 444/12 = 37) = 22 -> inner = 400x400 -> fit = 2.0 -> 400x200 centered at (22, 122).
        Assert.Equal(22, bounds.X, precision: 2);
        Assert.Equal(122, bounds.Y, precision: 2);
        Assert.Equal(400, bounds.Width, precision: 2);
        Assert.Equal(200, bounds.Height, precision: 2);

        var zoomedPanned = RegionSelectionGeometry.ImageBounds(new Size(444, 444), new PixelSize(200, 100), zoom: 2.0, pan: new Vector(15, -10));
        Assert.Equal(800, zoomedPanned.Width, precision: 2);
        Assert.Equal(400, zoomedPanned.Height, precision: 2);
        Assert.Equal((444 - 800) / 2.0 + 15, zoomedPanned.X, precision: 2);
        Assert.Equal((444 - 400) / 2.0 - 10, zoomedPanned.Y, precision: 2);
    }

    [Fact]
    public void RegionSelectionGeometry_RoundTripsNormalizedViewportAndPixelCoordinates()
    {
        var bounds = new Rect(50, 100, 400, 200);
        var source = new PixelSize(1000, 500);
        var pixelRegion = new ImageRegion(100, 50, 500, 250);

        var normalized = RegionSelectionGeometry.FromPixels(pixelRegion, source);
        Assert.Equal(new Rect(0.1, 0.1, 0.5, 0.5), normalized);
        Assert.Equal(pixelRegion, RegionSelectionGeometry.ToPixels(normalized, source));

        var viewportRect = RegionSelectionGeometry.ToViewport(normalized, bounds);
        Assert.Equal(new Rect(90, 120, 200, 100), viewportRect);
        var backPt = RegionSelectionGeometry.ToImage(viewportRect.TopLeft, bounds);
        Assert.Equal(0.1, backPt.X, precision: 6);
        Assert.Equal(0.1, backPt.Y, precision: 6);

        // Degenerate zero-width normalized rect clamps to at least 1x1 pixel inside source.
        var tiny = RegionSelectionGeometry.ToPixels(new Rect(1.0, 1.0, 0, 0), source);
        Assert.Equal(new ImageRegion(999, 499, 1, 1), tiny);
    }

    [Fact]
    public void RegionSelectionGeometry_DrawMoveResizeClampPanAndFindHandle()
    {
        // Reverse-direction draw clamps current point to [0, 1].
        var drawn = RegionSelectionGeometry.Draw(new Point(0.6, 0.7), new Point(-0.2, 0.2));
        Assert.Equal(0, drawn.X, precision: 6);
        Assert.Equal(0.2, drawn.Y, precision: 6);
        Assert.Equal(0.6, drawn.Width, precision: 6);
        Assert.Equal(0.5, drawn.Height, precision: 6);

        // Move clamps inside unit square without altering size.
        var moved = RegionSelectionGeometry.Move(new Rect(0.7, 0.7, 0.2, 0.2), new Vector(0.5, -1.0));
        Assert.Equal(0.8, moved.X, precision: 6);
        Assert.Equal(0.0, moved.Y, precision: 6);
        Assert.Equal(0.2, moved.Width, precision: 6);
        Assert.Equal(0.2, moved.Height, precision: 6);

        // Resize enforces minimum 12px display size when dragging past opposite edge.
        var display = new Size(120, 120); // 12 / 120 = 0.1
        var resized = RegionSelectionGeometry.Resize(new Rect(0.2, 0.2, 0.5, 0.5), new Vector(0.9, 0.9),
            RegionResizeEdge.North | RegionResizeEdge.West, display);
        Assert.Equal(0.6, resized.Left, precision: 6);
        Assert.Equal(0.6, resized.Top, precision: 6);
        Assert.Equal(0.1, resized.Width, precision: 6);
        Assert.Equal(0.1, resized.Height, precision: 6);

        // ClampPan guarantees at least 32px of image stays reachable.
        var pan = RegionSelectionGeometry.ClampPan(new Size(400, 300), new Rect(0, 0, 200, 100), new Vector(9999, -9999));
        Assert.Equal(268, pan.X, precision: 2);
        Assert.Equal(-168, pan.Y, precision: 2);

        // FindHandle resolves nearest corner/edge within 7px radius and None outside.
        var rect = new Rect(100, 100, 200, 100);
        Assert.Equal(RegionResizeEdge.North | RegionResizeEdge.West, RegionSelectionGeometry.FindHandle(rect, new Point(102, 103)));
        Assert.Equal(RegionResizeEdge.East, RegionSelectionGeometry.FindHandle(rect, new Point(300, 151)));
        Assert.Equal(RegionResizeEdge.None, RegionSelectionGeometry.FindHandle(rect, new Point(200, 150)));
    }

    [Fact]
    public async Task OnlineSearchHelper_RejectsUnknownEngineAndMissingFileAndCleansTempDir()
    {
        Assert.False(await OnlineSearchHelper.SearchAsync(@"C:\nonexistent\a.png", "unknown_engine"));
        Assert.False(await OnlineSearchHelper.SearchAsync(@"C:\nonexistent\definitely_missing_12345.png", "saucenao"));

        var tempDir = Path.Combine(Path.GetTempPath(), "IM2-OnlineSearchTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dummy = Path.Combine(tempDir, "stale.html");
            await File.WriteAllTextAsync(dummy, "<html/>");
            OnlineSearchHelper.SetTempDir(tempDir);
            OnlineSearchHelper.CleanupOldTempFiles();
            Assert.False(File.Exists(dummy));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void OnlineSearchHelper_ParseTraceMoeResult_AndIsRedirect_HandleValidAndInvalidInputs()
    {
        var parseMethod = typeof(OnlineSearchHelper).GetMethod("ParseTraceMoeResult", BindingFlags.NonPublic | BindingFlags.Static)!;
        var redirectMethod = typeof(OnlineSearchHelper).GetMethod("IsRedirect", BindingFlags.NonPublic | BindingFlags.Static)!;

        const string validJson = """
            {
              "result": [
                { "anilist": { "id": 154587 }, "filename": "Frieren Ep 01 [1080p].mp4" }
              ]
            }
            """;
        var url = (string?)parseMethod.Invoke(null, [validJson]);
        Assert.Equal("https://trace.moe/?id=154587&query=Frieren%20Ep%2001%20%5B1080p%5D.mp4", url);

        Assert.Null(parseMethod.Invoke(null, ["""{"result":[]}"""]));
        Assert.Null(parseMethod.Invoke(null, ["not-json"]));

        Assert.True((bool)redirectMethod.Invoke(null, [System.Net.HttpStatusCode.Found])!);
        Assert.True((bool)redirectMethod.Invoke(null, [System.Net.HttpStatusCode.SeeOther])!);
        Assert.True((bool)redirectMethod.Invoke(null, [System.Net.HttpStatusCode.TemporaryRedirect])!);
        Assert.False((bool)redirectMethod.Invoke(null, [System.Net.HttpStatusCode.OK])!);
        Assert.False((bool)redirectMethod.Invoke(null, [System.Net.HttpStatusCode.NotFound])!);
    }

    [Fact]
    public void WheelAnimationDiagnostics_TracksReversalsHitchesAndResetsAfterComplete()
    {
        var diag = new WheelAnimationDiagnostics(verboseEnabled: false);
        var t0 = Stopwatch.GetTimestamp();
        var tickPerMs = Stopwatch.Frequency / 1000.0;

        // Completing with zero recorded inputs is a no-op.
        diag.Complete("idle", 0);

        diag.RecordInput(t0, 360);
        diag.RecordInput(t0 + (long)(5 * tickPerMs), -180); // 1 direction reversal
        diag.RecordFrame(t0 + (long)(8 * tickPerMs), 120);
        diag.RecordFrame(t0 + (long)(48 * tickPerMs), 60); // 40ms gap -> >20ms and >33ms hitch

        var inputsField = typeof(WheelAnimationDiagnostics).GetField("_inputs", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var reversalsField = typeof(WheelAnimationDiagnostics).GetField("_directionChanges", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var over33Field = typeof(WheelAnimationDiagnostics).GetField("_intervalsOver33", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.Equal(2, (int)inputsField.GetValue(diag)!);
        Assert.Equal(1, (int)reversalsField.GetValue(diag)!);
        Assert.Equal(1, (int)over33Field.GetValue(diag)!);

        diag.Complete("settled", offset: 180, realizedCount: 16);
        Assert.Equal(0, (int)inputsField.GetValue(diag)!);
        Assert.Equal(0, (int)reversalsField.GetValue(diag)!);
        Assert.Equal(0, (int)over33Field.GetValue(diag)!);
    }
}
