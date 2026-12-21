using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Recording;
using MyCapture.Core.Recording;
using MyCapture.Platform.Recording;
using Xunit;
using Xunit.Abstractions;

namespace MyCapture.App.Tests;

public sealed class TimelineFilmstripTileTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ColourBarsMatchNativeConversionAtFractionalScale(bool bt709, bool fullRange) => StaTestHost.Run(() =>
    {
        var encoding = new VideoYuvEncoding(bt709, fullRange);
        DecodedVideoFrame frame = Pattern(1920, 1080);
        BitmapSource tile = TimelineFilmstrip.ToTile(frame, encoding, 71, 40);
        AssertTile(tile, 71, 40);
        byte[] expected = Pixels(ViaFullFrame(frame, encoding, 71, 40));
        byte[] actual = Pixels(tile);
        int maximum = 0;
        long sum = 0;
        for (int i = 0; i < actual.Length; i++)
        {
            if (i % 4 == 3)
            {
                continue;
            }

            int error = Math.Abs(expected[i] - actual[i]);
            maximum = Math.Max(maximum, error);
            sum += error;
        }

        double mean = (double)sum / (71 * 40 * 3);
        output.WriteLine($"Mean channel error {mean:F3}, maximum {maximum}");
        Assert.InRange(mean, 0, 1);
        Assert.InRange(maximum, 0, 8);
    });

    [Theory]
    [InlineData(63, 47, 24, 18)]
    [InlineData(64, 48, 80, 60)]
    [InlineData(64, 48, 40, 30)]
    [InlineData(320, 180, 107, 60)]
    [InlineData(4096, 48, 24, 12)]
    public void OtherSizesRetainWicScaling(int width, int height, int targetWidth, int targetHeight) => StaTestHost.Run(() =>
    {
        DecodedVideoFrame frame = Pattern(width, height);
        BitmapSource tile = TimelineFilmstrip.ToTile(frame, default, targetWidth, targetHeight);
        AssertTile(tile, targetWidth, targetHeight);
        Assert.Equal(Pixels(ViaFullFrame(frame, default, targetWidth, targetHeight)), Pixels(tile));
    });

    [Fact]
    public void InvalidPixelsNeverBecomeAVisibleTile() => StaTestHost.Run(() =>
    {
        DecodedVideoFrame frame = Pattern(64, 48);
        Assert.Throws<ArgumentException>(() =>
            TimelineFilmstrip.ToTile(frame with { Pixels = [1] }, default, 32, 24));
        Assert.Throws<InvalidOperationException>(() =>
            TimelineFilmstrip.ToTile(frame with { Format = (DecodedVideoPixelFormat)99 }, default, 32, 24));
    });

    [Fact]
    public void RealClipUsesDevicePixelsAndCanBeDisposedBeforeReaderOpens() => StaTestHost.Run(() =>
    {
        string clip = Path.Combine(AppContext.BaseDirectory, "Fixtures", "video-shorter-than-audio.mp4");
        FilmstripLayout layout = FilmstripLayout.Create(1000, 64, 48, 250, 20, 30);
        TimelineFilmstrip Start() => TimelineFilmstrip.Start(
            clip, layout, new DpiScale(1.2, 1.2), Dispatcher.CurrentDispatcher, _ => { }, NullLogger.Instance);
        using TimelineFilmstrip strip = Start();
        Assert.True(strip.CompletionForTest.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal(layout.TileCount, strip.PublishedCount);
        for (int i = 0; i < layout.TileCount; i++)
        {
            BitmapSource tile = Assert.IsAssignableFrom<BitmapSource>(strip.Tile(i));
            AssertTile(tile, 32, 24);
            Assert.True(Pixels(tile)[2] > 235);
        }

        using TimelineFilmstrip cancelled = Start();
        cancelled.Dispose();
        Assert.True(cancelled.CompletionForTest.Wait(TimeSpan.FromSeconds(10)));
    });

    [Fact]
    public void HdTileAvoidsFullFrameAllocation() => StaTestHost.Run(() =>
    {
        DecodedVideoFrame frame = Pattern(1920, 1080);
        var encoding = new VideoYuvEncoding(true, false);
        BitmapSource Legacy() => ViaFullFrame(frame, encoding, 71, 40);
        BitmapSource Direct() => TimelineFilmstrip.ToTile(frame, encoding, 71, 40);
        for (int i = 0; i < 3; i++)
        {
            Legacy();
            Direct();
        }

        const int iterations = 11;
        var legacy = new double[iterations];
        var direct = new double[iterations];
        long legacyBytes = 0;
        long directBytes = 0;
        for (int i = 0; i < iterations; i++)
        {
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            Legacy();
            legacy[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            legacyBytes += GC.GetAllocatedBytesForCurrentThread() - bytes;
            bytes = GC.GetAllocatedBytesForCurrentThread();
            start = Stopwatch.GetTimestamp();
            Direct();
            direct[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            directBytes += GC.GetAllocatedBytesForCurrentThread() - bytes;
        }

        output.WriteLine($"Full/WIC median {legacy.Order().ElementAt(iterations / 2):F2} ms, {legacyBytes / iterations} B/tile");
        output.WriteLine($"Direct median {direct.Order().ElementAt(iterations / 2):F2} ms, {directBytes / iterations} B/tile");
        Assert.True(directBytes * 2 < legacyBytes);
    });

    private static BitmapSource ViaFullFrame(DecodedVideoFrame frame, VideoYuvEncoding encoding, int width, int height)
    {
        DecodedVideoFrame full = RangeAwareVideoFrameDecoder.ToBgr32(frame, encoding);
        return TimelineFilmstrip.ToTile(full, encoding, width, height);
    }

    private static DecodedVideoFrame Pattern(int width, int height)
    {
        int stride = (width + 1) & ~1;
        byte[] pixels = new byte[width * height + stride * ((height + 1) / 2)];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                pixels[y * width + x] = (byte)(y % 37 == 0 ? 255 : (x / 97 + y / 53) % 6 * 45);
            }
        }

        for (int i = width * height; i < pixels.Length; i += 2)
        {
            int column = (i - width * height) % stride;
            pixels[i] = (byte)(column / 144 % 2 == 0 ? 56 : 174);
            pixels[i + 1] = (byte)(column / 96 % 2 == 0 ? 203 : 102);
        }

        return new DecodedVideoFrame(pixels, width, height, width, 0, 33) { Format = DecodedVideoPixelFormat.Nv12 };
    }

    private static void AssertTile(BitmapSource tile, int width, int height)
    {
        Assert.True(tile.IsFrozen);
        Assert.Equal(PixelFormats.Bgr32, tile.Format);
        Assert.Equal(width, tile.PixelWidth);
        Assert.Equal(height, tile.PixelHeight);
        Assert.Equal(96, tile.DpiX);
        Assert.Equal(96, tile.DpiY);
    }

    private static byte[] Pixels(BitmapSource bitmap)
    {
        byte[] pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        return pixels;
    }
}
