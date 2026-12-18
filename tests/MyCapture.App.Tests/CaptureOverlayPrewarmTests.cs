using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Capture;
using MyCapture.App.Themes;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Display;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class CaptureOverlayPrewarmTests
{
    [Fact]
    public void Prewarm_HandsFirstSelectorOneDetachedBarWithoutRetainingAnyWindow() => StaTestHost.Run(() =>
    {
        var desktop = new RectD(-200, 0, 1024, 768);
        CaptureOverlayPrewarm.Run(desktop);
        Assert.Equal(0, NativeSelectorChromeCache.RetainedWindowCount);
        var bar = Assert.IsType<CaptureModeBar>(NativeSelectorChromeCache.TakePreparedBar());
        Assert.Null(NativeSelectorChromeCache.TakePreparedBar());
        Assert.Null(bar.Parent);
        Assert.Null(VisualTreeHelper.GetParent(bar));
        Assert.True(bar.LayoutTransform.Value.IsIdentity);
        NativeSelectorChromeCache.PrepareBar(bar);
        using var owner = new NativeCaptureOverlay(desktop, false, false)
        {
            ReadMonitors = () => [new MonitorInfo("display", desktop, desktop, 96, true)],
            ReadCursor = () => new PointD(100, 200), PlaceCursor = _ => false,
            OffersOtherActions = true,
        };
        Assert.Same(bar, owner.ModeBar);
        using var chrome = new NativeSelectorChrome(owner, false, false);
        Assert.InRange(chrome.Windows[0].Width, 100, 1000);
        Assert.All(chrome.Windows, window => Assert.False(window.IsVisible));
        bar.ActivateButton(bar.ScrollButton);
        Assert.Equal(CaptureSelectorMode.Scroll, owner.Mode);
        CaptureOverlayPrewarm.Run(desktop);
        NativeSelectorChromeCache.Trim();
        Assert.Null(NativeSelectorChromeCache.TakePreparedBar());
    });

    [Fact]
    public void WpfMagnifierFollowsThePointerMonitorAndAvoidsItsTaskbarAndDesktopGaps() => StaTestHost.Run(() =>
    {
        var left = new RectD(-320, -80, 320, 360);
        var right = new RectD(0, 0, 320, 280);
        var frame = WindowDetectOverlayTests.Frame() with { ScreenBounds = new RectD(-320, -80, 640, 360) };
        PointD cursor = new(-1, 10);
        int reads = 0;
        var view = new CaptureOverlayView(frame)
        {
            ReadMonitors = () =>
            {
                reads++;
                return [new("left", left, left, 96, true),
                    new("right", right, new RectD(20, 0, 300, 240), 144, false)];
            },
            ReadCursor = () => cursor, PlaceCursor = _ => false, SimulatedPointerInside = true,
        };
        try
        {
            view.InitializePointer();
            WindowDetectOverlayTests.Render(view);
            Assert.True(view.MagnifierImageBoundsForTest!.Value.Right <= 312);
            cursor = new PointD(22, 225);
            view.UpdatePointer(false, false);
            view.InvalidateVisual(); // Offscreen views have no Loaded render scheduler.
            WindowDetectOverlayTests.Render(view);
            var image = view.MagnifierImageBoundsForTest!.Value;
            Assert.True(image.Left >= 348 && image.Right <= 632, image.ToString());
            Assert.True(image.Top >= 88 && image.Bottom + 38 <= 312, image.ToString());
            Assert.Equal(1, reads);
        }
        finally { view.ReleaseResources(); }
    });

    [Fact]
    public void Prewarm_RendersOffScreen_AndLeavesTheDesktopGuideStripsCached() => StaTestHost.Run(() =>
    {
        // An odd size no other test uses, so the strips can only come from this prewarm.
        var desktop = new RectD(-17, 3, 1987, 1103);
        CaptureOverlayPrewarm.Run(desktop);
        IReadOnlyDictionary<string, Brush> palette = CaptureGuidePalette.Resolve();
        Brush shadow = palette["CaptureGuide.LineShadow"], line = palette["CaptureGuide.Line"];
        BitmapSource horizontal = CaptureGuideStrip.Get(shadow, line, 1987, horizontal: true);
        BitmapSource vertical = CaptureGuideStrip.Get(shadow, line, 1103, horizontal: false);
        if (shadow is SolidColorBrush && line is SolidColorBrush)
        {
            // A second prewarm reuses them rather than rasterising again.
            CaptureOverlayPrewarm.Run(desktop);
            Assert.Same(horizontal, CaptureGuideStrip.Get(shadow, line, 1987, horizontal: true));
            Assert.Same(vertical, CaptureGuideStrip.Get(shadow, line, 1103, horizontal: false));
        }
        Assert.Equal(1987, horizontal.PixelWidth);
        Assert.Equal(1103, vertical.PixelHeight);
    });
}
