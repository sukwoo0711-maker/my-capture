using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Capture;
using MyCapture.App.Themes;
using MyCapture.App.Threading;
using MyCapture.Core.Primitives;
using MyCapture.Core.Themes;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class FreeformPreviewRasterTests
{
    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void FrozenFramesKeepTheirPixelsAndDpiAfterWorkerExit(double scale) => StaTestHost.Run(() =>
    {
        var palette = new Dictionary<string, Brush>(CaptureGuidePalette.Create(AppTheme.Daylight, null, false))
        {
            ["Accent.Default"] = Brushes.Magenta,
            ["Surface.Floating"] = Brushes.White,
        };
        var ui = new FontFamily("Segoe UI");
        var mono = new FontFamily("Consolas");
        RectD screen = new(-1920, 0, 4208, 1440);
        var frames = StaThreadTask.RunAsync(() =>
        {
            var raster = new FreeformPreviewRaster(palette, ui, mono, 4208, 1440,
                [new CaptureGuideArea(screen, screen, scale)], 1);
            var chip = raster.SizeChip("123 × 456", 102, scale, true);
            Assert.Same(chip, raster.SizeChip("123 × 456", 102, scale, true));
            var changed = raster.SizeChip("987 × 654", 102, scale, true);
            byte[] sample = new byte[15 * 15 * 4];
            int centre = (7 * 15 + 7) * 4;
            sample[centre] = 17;
            sample[centre + 1] = 49;
            sample[centre + 2] = 213;
            var square = raster.Magnifier(scale, false, 300, 240, 293, 233, 15, 15, sample);
            var inset = raster.MagnifierInset;
            var width = raster.MagnifierImageWidth;
            var round = raster.Magnifier(scale, true, 300, 240, 293, 233, 15, 15, sample);
            var moved = raster.Magnifier(scale, true, 301, 240, 294, 233, 15, 15, sample);
            Array.Clear(sample);
            _ = raster.Magnifier(1, false, 0, 0, 0, 0, 15, 15, sample);
            return (chip, changed, square, round, moved, inset, width);
        }).GetAwaiter().GetResult();

        foreach (var frame in new[] { frames.chip, frames.changed, frames.square, frames.round, frames.moved })
        {
            Assert.True(frame.IsFrozen);
            Assert.Equal(PixelFormats.Pbgra32, frame.Format);
            Assert.Equal(96 * scale, frame.DpiX, 5);
            Assert.Equal(96 * scale, frame.DpiY, 5);
        }
        Assert.Equal((int)Math.Ceiling(102 * scale), frames.chip.PixelWidth);
        Assert.Equal((int)Math.Ceiling(NativeSelectorChrome.ReadoutHeight * scale), frames.chip.PixelHeight);
        Assert.Equal(0, Pixels(frames.chip)[3]);
        Assert.False(Pixels(frames.chip).AsSpan().SequenceEqual(Pixels(frames.changed)));
        Assert.Equal(Math.Ceiling(3 * scale), frames.inset * scale, 6);
        Assert.Equal((int)Math.Ceiling((frames.width + 6) * scale - 0.0001), frames.round.PixelWidth);
        int centrePixel = (int)((frames.inset + frames.width / 2) * scale);
        int offset = (centrePixel * frames.round.PixelWidth + centrePixel) * 4;
        var pixels = Pixels(frames.round);
        Assert.Equal(0, pixels[3]);
        Assert.True(Pixels(frames.square)[3] > 0);
        Assert.Equal(new byte[] { 17, 49, 213, 255 }, pixels[offset..(offset + 4)]);
        Assert.True(pixels.AsSpan().IndexOf(new byte[] { 255, 0, 255, 255 }) >= 0);
        int footer = (int)Math.Ceiling((frames.inset + frames.width) * scale) * frames.round.PixelWidth * 4;
        Assert.False(pixels.AsSpan(footer).SequenceEqual(Pixels(frames.moved).AsSpan(footer)));
    });

    private static byte[] Pixels(BitmapSource bitmap)
    {
        byte[] bytes = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(bytes, bitmap.PixelWidth * 4, 0);
        return bytes;
    }
}
