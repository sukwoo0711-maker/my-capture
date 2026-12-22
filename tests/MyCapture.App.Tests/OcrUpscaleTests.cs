using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyCapture.App.Threading;
using MyCapture.Platform.Imaging;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class OcrUpscaleTests
{
    [Fact]
    public async Task RecognitionWorker_DoesNotCreateAMediaContext()
    {
        BitmapSource source = await StaThreadTask.RunAsync(() => Pattern(40, 40, 96, false));
        PropertyInfo slot = typeof(Dispatcher).GetProperty("Reserved0", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMemberException(typeof(Dispatcher).FullName, "Reserved0");

        Task<bool> CreatesContext(Func<BitmapSource, double, BitmapSource> scale) => StaThreadTask.RunAsync(() =>
        {
            Assert.True(scale(source, 2).IsFrozen);
            return Dispatcher.FromThread(Thread.CurrentThread) is { } dispatcher && slot.GetValue(dispatcher) is not null;
        });

        Assert.True(await CreatesContext(RenderReference));
        Assert.False(await CreatesContext(ImageCodec.UpscaleForRecognition));
    }

    [Theory]
    [InlineData(40, 40, 2, 96, false)]
    [InlineData(319, 117, 3, 144, false)]
    [InlineData(117, 83, 4, 96, true)]
    [InlineData(53, 37, 1.75, 120, true)]
    [InlineData(641, 43, 2.13, 96, false)]
    [InlineData(109, 13, 290d / 109, 96, true)]
    [InlineData(217, 13, 414d / 217, 96, true)]
    [InlineData(3097, 6, 10000d / 3097, 96, true)]
    [InlineData(1, 27, 1.5, 96, true)]
    [InlineData(31, 1, 2.5, 96, false)]
    public void Upscale_MatchesRenderedPixels(int width, int height, double factor, double dpi, bool transparent)
        => StaTestHost.Run(() =>
        {
            BitmapSource source = Pattern(width, height, dpi, transparent);
            BitmapSource expected = RenderReference(source, factor);
            BitmapSource actual = ImageCodec.UpscaleForRecognition(source, factor);
            Assert.True(actual.IsFrozen);
            Assert.Equal(expected.Format, actual.Format);
            Assert.Equal(expected.PixelWidth, actual.PixelWidth);
            Assert.Equal(expected.PixelHeight, actual.PixelHeight);
            Assert.Equal(expected.DpiX, actual.DpiX);
            Assert.Equal(expected.DpiY, actual.DpiY);
            int stride = expected.PixelWidth * 4;
            byte[] reference = new byte[stride * expected.PixelHeight];
            byte[] calculated = new byte[reference.Length];
            expected.CopyPixels(reference, stride, 0);
            actual.CopyPixels(calculated, stride, 0);
            Assert.Equal(reference, calculated);
        });

    private static BitmapSource Pattern(int width, int height, double dpi, bool transparent)
    {
        byte[] bytes = new byte[width * height * 4];
        new Random(243).NextBytes(bytes);
        if (!transparent)
            for (int i = 3; i < bytes.Length; i += 4) bytes[i] = 255;
        var source = BitmapSource.Create(width, height, dpi, dpi, PixelFormats.Bgra32, null, bytes, width * 4);
        source.Freeze();
        return source;
    }

    // The old visual-level option does not apply to DrawImage in this off-screen render.
    // Keep this path as a pixel oracle, including its edge and channel rounding.
    private static BitmapSource RenderReference(BitmapSource source, double factor)
    {
        int width = (int)Math.Round(source.PixelWidth * factor);
        int height = (int)Math.Round(source.PixelHeight * factor);
        var visual = new DrawingVisual();
        using (DrawingContext context = visual.RenderOpen())
        {
            RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.NearestNeighbor);
            context.DrawImage(source, new Rect(0, 0, width, height));
        }
        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        target.Freeze();
        return target;
    }
}
