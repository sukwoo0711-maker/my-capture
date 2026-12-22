using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkiaSharp;

namespace MyCapture.App.Editing;

/// <summary>
/// The only place the export path touches SkiaSharp, which the text recognition package already
/// ships. Callers reach it only for WebP, and the entry points are never inlined, so app startup
/// and the other formats do not load libSkiaSharp.
/// </summary>
internal sealed class WebpImageCodec : IDisposable
{
    /// <summary>The longest side a WebP file can describe.</summary>
    internal const int MaxDimension = 16383;

    private readonly SKBitmap _pixels;

    private WebpImageCodec(SKBitmap pixels) => _pixels = pixels;

    /// <summary>One copy of the pixels, shared by every quality attempt.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static WebpImageCodec Load(BitmapSource image)
    {
        // Straight alpha, as WebP stores it. The conversion also writes 255 over the undefined
        // fourth byte of an opaque capture. It stays unfrozen (see NeuralOcrEngine.ForSkia).
        BitmapSource source = image.Format == PixelFormats.Bgra32 ? image
            : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        var pixels = new SKBitmap();
        try
        {
            if (!pixels.TryAllocPixels(new SKImageInfo(source.PixelWidth, source.PixelHeight, SKColorType.Bgra8888, SKAlphaType.Unpremul)))
                throw new InvalidOperationException("Not enough memory for the WebP pixels.");
            source.CopyPixels(new Int32Rect(0, 0, source.PixelWidth, source.PixelHeight),
                pixels.GetPixels(), pixels.ByteCount, pixels.RowBytes);
            return new WebpImageCodec(pixels);
        }
        catch
        {
            pixels.Dispose();
            throw;
        }
    }

    /// <summary>A lossy encode. Alpha is kept; no profile or metadata is written.</summary>
    internal byte[] Encode(int quality)
    {
        using SKPixmap pixmap = _pixels.PeekPixels();
        using SKData data = pixmap.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossy, quality))
            ?? throw new InvalidOperationException("The WebP image could not be encoded.");
        return data.ToArray();
    }

    /// <summary>The encoded result for the screen; Windows does not always have a WebP decoder of its own.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static BitmapSource Decode(byte[] bytes, int maxEdge)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data) ?? throw new NotSupportedException("The WebP image could not be read.");
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using SKBitmap full = SKBitmap.Decode(codec, info) ?? throw new NotSupportedException("The WebP image could not be read.");
        double scale = Math.Min(1, (double)maxEdge / Math.Max(info.Width, info.Height));
        using SKBitmap? reduced = scale < 1
            ? full.Resize(info.WithSize(Math.Max(1, (int)Math.Round(info.Width * scale)), Math.Max(1, (int)Math.Round(info.Height * scale))),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
            : null;
        SKBitmap shown = reduced ?? full;
        BitmapSource result = BitmapSource.Create(shown.Width, shown.Height, 96, 96, PixelFormats.Pbgra32, null,
            shown.GetPixels(), shown.ByteCount, shown.RowBytes);
        result.Freeze();
        return result;
    }

    public void Dispose() => _pixels.Dispose();
}
