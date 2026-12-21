using System.Buffers;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;

namespace MyCapture.App.Editing;

/// <summary>
/// Bridges WPF bitmaps and <see cref="GaussianBlurKernel"/>.
/// </summary>
/// <remarks>
/// Both entry points convert to premultiplied BGRA, run the same integer kernel and return a
/// frozen 96-DPI bitmap. Annotation coordinates are image pixels and every caller draws the
/// result into an explicit pixel rectangle, so neither the source bitmap's DPI nor the
/// monitor scale changes the outcome, and a region cut from <see cref="BlurWhole"/> holds
/// exactly the bytes <see cref="BlurRegion"/> returns for it.
/// </remarks>
internal static class AnnotationBlurPixels
{
    private static readonly ArrayPool<byte> Windows = ArrayPool<byte>.Create(8 * 1024 * 1024, 1);

    /// <summary>Blurs the whole of <paramref name="source"/>. Safe to call off the UI thread for a frozen source.</summary>
    internal static BitmapSource BlurWhole(BitmapSource source, int radius, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        BitmapSource pixels = AsPremultiplied(source);
        int width = pixels.PixelWidth;
        int height = pixels.PixelHeight;
        int stride = checked(width * 4);
        byte[] buffer = new byte[checked(stride * height)];
        pixels.CopyPixels(buffer, stride, 0);
        cancellationToken.ThrowIfCancellationRequested();
        GaussianBlurKernel.BlurInPlace(buffer, width, height, radius, cancellationToken);
        return Freeze(BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, buffer, stride));
    }

    /// <summary>
    /// Blurs only <paramref name="pixelRegion"/> (whole pixels inside the source), reading just
    /// the margin the kernel needs around it.
    /// </summary>
    internal static BitmapSource BlurRegion(BitmapSource source, RectD pixelRegion, int radius,
        CancellationToken cancellationToken = default, int sampleStep = 1)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleStep, 1);
        BitmapSource pixels = AsPremultiplied(source);
        int width = (int)Math.Ceiling(pixelRegion.Width / sampleStep);
        int height = (int)Math.Ceiling(pixelRegion.Height / sampleStep);
        cancellationToken.ThrowIfCancellationRequested();
        // Write completed tiles straight to the final WPF surface. No second, full-sized
        // managed copy of the patch survives while BitmapSource allocates native pixels.
        var patch = new WriteableBitmap(width, height, 96, 96, PixelFormats.Pbgra32, null);
        int tile = Math.Max(1, 1024 / sampleStep);
        int Column(int x) => (int)pixelRegion.X + (int)((x + 0.5) * pixelRegion.Width / width);
        int Row(int y) => (int)pixelRegion.Y + (int)((y + 0.5) * pixelRegion.Height / height);
        for (int y = 0; y < height; y += tile)
        for (int x = 0; x < width; x += tile)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int right = Math.Min(width, x + tile), bottom = Math.Min(height, y + tile);
            int leftPixel = Column(x), topPixel = Row(y);
            (int wx, int wy, int ww, int wh) = GaussianBlurKernel.SourceWindow(
                pixels.PixelWidth, pixels.PixelHeight, leftPixel, topPixel,
                Column(right - 1) - leftPixel + 1, Row(bottom - 1) - topPixel + 1, radius);
            int windowStride = checked(ww * 4);
            int size = checked(windowStride * wh);
            byte[] window = Windows.Rent(size);
            try
            {
                pixels.CopyPixels(new Int32Rect(wx, wy, ww, wh), window, windowStride, 0);
                GaussianBlurKernel.BlurInPlace(window, ww, wh, radius, cancellationToken);
                int sx = leftPixel - wx, sy = topPixel - wy;
                if (sampleStep > 1)
                {
                    // Compact the fully blurred samples towards the top left, in place.
                    // Successive source coordinates are at least one pixel apart.
                    for (int row = y; row < bottom; row++)
                    {
                        int start = (Row(row) - wy) * windowStride;
                        for (int column = x; column < right; column++)
                            window.AsSpan(start + (Column(column) - wx) * 4, 4)
                                .CopyTo(window.AsSpan((row - y) * windowStride + (column - x) * 4, 4));
                    }
                    sx = sy = 0;
                }
                patch.WritePixels(new Int32Rect(sx, sy, right - x, bottom - y), window, windowStride, x, y);
            }
            finally
            {
                window.AsSpan(0, size).Clear();
                Windows.Return(window);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return Freeze(patch);
    }

    private static BitmapSource AsPremultiplied(BitmapSource source) =>
        source.Format == PixelFormats.Pbgra32 ? source : new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);

    private static BitmapSource Freeze(BitmapSource bitmap)
    {
        bitmap.Freeze();
        return bitmap;
    }
}
