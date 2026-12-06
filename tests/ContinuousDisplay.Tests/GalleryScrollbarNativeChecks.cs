using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ImageManager.App.Controls;
using ImageManager.App.Models;
using ImageManager.App.Services;

internal static class GalleryScrollbarNativeChecks
{
    public static void Run()
    {
        var app = Application.Current!;
        if (!app.Styles.OfType<StyleInclude>().Any(s =>
                s.Source?.OriginalString.EndsWith("ScrollBarStyles.axaml", StringComparison.OrdinalIgnoreCase) == true))
        {
            app.Styles.Add(new StyleInclude(new Uri("avares://ImageManager.App/"))
            {
                Source = new Uri("avares://ImageManager.App/Views/ScrollBarStyles.axaml")
            });
        }

        // Verify the exact gallery ScrollViewer configuration:
        // AllowAutoHide=False + Horizontal=Disabled + Vertical=Visible reserves a fixed 16 DIP lane
        // and hides PART_Root cleanly whenever Maximum <= 0.
        var spacer = new Border { Height = 200 };
        var scroller = new ScrollViewer
        {
            AllowAutoHide = false,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
            Content = spacer
        };
        scroller.Classes.Add("gallery-scroller");

        var viewportWidthChanges = 0;
        scroller.ScrollChanged += (_, e) =>
        {
            if (Math.Abs(e.ViewportDelta.X) >= 0.01)
                viewportWidthChanges++;
        };

        var window = new Window
        {
            Width = 600,
            Height = 400,
            Content = scroller,
            ShowInTaskbar = false
        };

        try
        {
            window.Show();
            Pump(window);

            var verticalBar = scroller.GetVisualDescendants()
                .OfType<ScrollBar>()
                .FirstOrDefault(sb => sb.Orientation == Orientation.Vertical)
                ?? throw new InvalidOperationException("Gallery ScrollViewer did not create a vertical ScrollBar.");
            var partRoot = verticalBar.GetVisualDescendants()
                .OfType<Grid>()
                .FirstOrDefault(g => g.Name == "PART_Root")
                ?? throw new InvalidOperationException("Gallery vertical ScrollBar template is missing PART_Root.");

            var fitViewportWidth = scroller.Viewport.Width;
            var fitBarWidth = verticalBar.Bounds.Width;
            if (fitViewportWidth <= 0 || Math.Abs(fitBarWidth - 16) > 0.5)
                throw new InvalidOperationException($"Non-scrollable gallery must reserve a 16 DIP vertical scrollbar lane: viewport={fitViewportWidth:F2}, bar={fitBarWidth:F2}.");
            if (partRoot.IsVisible)
                throw new InvalidOperationException("Non-scrollable gallery scrollbar must hide PART_Root to avoid a ghost thumb or hover backdrop.");

            // Cross the overflow boundary repeatedly (fits -> overflows -> fits -> critical +1px overflow -> fits).
            viewportWidthChanges = 0;
            foreach (var height in new[] { 1200d, 200d, scroller.Viewport.Height + 1d, scroller.Viewport.Height - 1d, 900d, 100d })
            {
                spacer.Height = height;
                Pump(window);
                var expectedVisible = height > scroller.Viewport.Height + 0.01;
                if (Math.Abs(scroller.Viewport.Width - fitViewportWidth) > 0.01)
                    throw new InvalidOperationException($"Viewport width shifted when content height changed to {height:F1}: {fitViewportWidth:F2} -> {scroller.Viewport.Width:F2}.");
                if (Math.Abs(verticalBar.Bounds.Width - 16) > 0.5)
                    throw new InvalidOperationException($"Vertical scrollbar width drifted at height {height:F1}: {verticalBar.Bounds.Width:F2}.");
                if (partRoot.IsVisible != expectedVisible)
                    throw new InvalidOperationException($"PART_Root visibility mismatch at height {height:F1} (viewport={scroller.Viewport.Height:F1}): expected {expectedVisible}, got {partRoot.IsVisible}.");
            }
            if (viewportWidthChanges != 0)
                throw new InvalidOperationException($"Crossing the scroll overflow boundary must not emit ViewportDelta.X changes, observed {viewportWidthChanges}.");

            // Now test the exact responsive aspect-ratio killer scenario:
            // ResponsiveFolderGridPanel (1:1 squares) + VirtualizingWaterfallPanel (Vertical) right on the
            // boundary where H(W - 16) <= Viewport.Height < H(W).
            var folderItems = Enumerable.Range(0, 4).Select(i => new FolderViewItem
            {
                DisplayName = $"Folder {i}",
                FolderPath = $@"C:\gallery\folder-{i}",
                MediaCount = 1
            }).ToArray();
            var foldersControl = new ItemsControl
            {
                ItemsSource = folderItems,
                ItemsPanel = new Avalonia.Controls.Templates.FuncTemplate<Panel?>(() => new ResponsiveFolderGridPanel
                {
                    MinItemWidth = 150,
                    ItemSpacing = 10,
                    ItemAspectRatio = 1
                })
            };

            var sizes = Enumerable.Range(0, 6).Select(_ => new ImageDisplayItemSize(1000, 1000)).ToArray();
            var geometry = ImageDisplayGeometryIndex.Build(
                sizes,
                new ImageDisplayGeometryOptions(ImageDisplayLayoutMode.Vertical, fitViewportWidth, 160, 1));
            var imagesSource = new ContinuousImageItemSource(
                Enumerable.Range(0, sizes.Length).Select(i => $@"C:\gallery\img-{i}.jpg").ToArray(),
                sizes,
                _ => new List<string>());
            var imagesControl = new ThumbnailItemsControl
            {
                ItemsSource = imagesSource,
                ItemsPanel = new Avalonia.Controls.Templates.FuncTemplate<Panel?>(() => new VirtualizingWaterfallPanel
                {
                    GeometryIndex = geometry,
                    ViewportBuffer = 400
                })
            };

            var host = new Grid
            {
                RowDefinitions = RowDefinitions.Parse("Auto,*")
            };
            Grid.SetRow(foldersControl, 0);
            Grid.SetRow(imagesControl, 1);
            host.Children.Add(foldersControl);
            host.Children.Add(imagesControl);
            scroller.Content = host;
            Pump(window);

            // Size window height right at the knife-edge of total content height at W-16 (+0.5px above it,
            // so widening by 16px would have pushed height > viewport and triggered infinite oscillation).
            var knifeEdgeHeight = host.DesiredSize.Height + 0.5;
            window.Height = knifeEdgeHeight + 2;
            Pump(window);

            var settledWidth = scroller.Viewport.Width;
            viewportWidthChanges = 0;
            for (var frame = 0; frame < 10; frame++)
            {
                Pump(window);
                if (Math.Abs(scroller.Viewport.Width - settledWidth) > 0.01)
                    throw new InvalidOperationException($"Knife-edge responsive gallery oscillated viewport width: {settledWidth:F2} -> {scroller.Viewport.Width:F2}.");
            }
            if (viewportWidthChanges != 0)
                throw new InvalidOperationException($"Knife-edge responsive gallery emitted {viewportWidthChanges} unexpected ViewportDelta.X events.");

            Console.WriteLine($"PASS native gallery scrollbar lane: fixed 16 DIP lane, viewport={settledWidth:F1}, emptyTrackHidden=True, knifeEdgeOscillations=0");
        }
        finally
        {
            window.Close();
        }
    }

    private static void Pump(Window window)
    {
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
    }
}
