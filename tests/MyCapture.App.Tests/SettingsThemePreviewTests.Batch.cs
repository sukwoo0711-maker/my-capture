using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Capture;
using MyCapture.App.Diagnostics;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Primitives;
using MyCapture.Core.Themes;
using MyCapture.Platform.Capture;
using Xunit;

namespace MyCapture.App.Tests;

public sealed partial class SettingsThemePreviewTests
{
    [Fact]
    public Task BatchSelection_RendersDistinctRegionsOnOneFrozenFrame() =>
        RunIsolated(nameof(BatchSelection_RendersDistinctRegionsOnOneFrozenFrame), () =>
        {
            Application application = CreateLibraryMotionApplication();
            using var language = UiText.UseLanguage("ko-KR");
            ThemeService.Apply(AppTheme.GlassLight);
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.AliceBlue, null, new Rect(0, 0, 1120, 650));
                for (int i = 0; i < 3; i++)
                {
                    int left = i * 342 + 58;
                    dc.DrawRoundedRectangle(Brushes.White, null, new Rect(left, 148, 320, 390), 12, 12);
                    dc.DrawRoundedRectangle(new[] { Brushes.MidnightBlue, Brushes.SteelBlue, Brushes.Teal }[i],
                        null, new Rect(left + 16, 166, 288, 192), 8, 8);
                    for (int j = 0; j < 4; j++) dc.DrawRoundedRectangle(Brushes.LightSteelBlue, null,
                        new Rect(left + 16, 384 + 32 * j, 256 - j * 32, 12), 6, 6);
                }
            }
            var bitmap = new RenderTargetBitmap(1120, 650, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();
            var frame = new FrozenFrame(bitmap, new RectD(0, 0, 1120, 650), null, 0);
            var window = new BatchSelectionWindow(frame, false, false);
            try
            {
                var content = (Grid)window.Content;
                foreach (int left in new[] { 58, 400, 742 })
                {
                    window.Regions.Begin(new PointD(left, 148), 5, false);
                    window.Regions.Update(new PointD(left + 320, 538));
                    window.Regions.End();
                }
                window.Redraw();
                content.Measure(new Size(1120, 650));
                content.Arrange(new Rect(0, 0, 1120, 650));
                content.UpdateLayout();
                Assert.Equal(3, window.Areas.Count);
                Assert.Same(frame.Bitmap, ((Image)content.Children[0]).Source);
                Assert.Equal(12, ((Canvas)content.Children[1]).Children.Count);
                Assert.True(((Viewbox)content.Children[2]).ActualWidth > 250);
                if (Environment.GetEnvironmentVariable("MYCAPTURE_BATCH_EVIDENCE") is { Length: > 0 } path)
                {
                    var render = new RenderTargetBitmap(1120, 650, 96, 96, PixelFormats.Pbgra32);
                    render.Render(content);
                    render.Freeze();
                    string output = DiagnosticOutputPaths.Create(path);
                    System.IO.File.WriteAllBytes(DiagnosticOutputPaths.Child(output, "regions.png"),
                        Platform.Imaging.ImageCodec.EncodePng(render));
                }

                var canvas = (Canvas)content.Children[1];
                window.Regions.Begin(new PointD(142, 220), 5, false);
                window.Redraw();
                var original = canvas.Children.Cast<UIElement>().ToArray();
                for (int n = 1; n <= 100; n++) window.UpdateDrag(new PointD(142 + n, 220 + n));
                Assert.Equal(158, Canvas.GetLeft(original[1]), 5);
                Assert.Equal(248, Canvas.GetTop(original[1]), 5);
                Assert.Equal(400, Canvas.GetLeft(original[5]), 5);
                Assert.Equal(original, canvas.Children.Cast<UIElement>().ToArray());
                window.Regions.End(true);
                Assert.Equal(-1, window.Regions.DragIndex);
                window.Redraw();
                Assert.Equal(58, Canvas.GetLeft(canvas.Children[1]), 5);
                window.Regions.Begin(new PointD(10, 10), 5, true);
                window.Redraw();
                window.UpdateDrag(new PointD(110, 80));
                Assert.Equal(16, canvas.Children.Count);
                Assert.Equal(100, ((Border)canvas.Children[13]).Width, 5);
                Assert.Equal(70, ((Border)canvas.Children[13]).Height, 5);
            }
            finally { window.Close(); application.Shutdown(); }
        });
}
