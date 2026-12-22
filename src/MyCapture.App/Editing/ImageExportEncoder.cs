using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Themes;
using MyCapture.Platform.Imaging;
using MyCapture.Core.Settings;

namespace MyCapture.App.Editing;

internal sealed record ImageExportResult(byte[] Bytes, string Extension, long OriginalBytes,
    int TargetReductionPercent, int? JpegQuality, bool PreservedTransparency)
{
    internal int? WebpQuality { get; init; }
    internal int PixelWidth { get; init; }
    internal int PixelHeight { get; init; }
    internal double ActualReductionPercent => 100.0 * (1.0 - (double)Bytes.LongLength / OriginalBytes);
    internal bool TargetReached => Bytes.LongLength <= OriginalBytes * (100 - TargetReductionPercent) / 100;
}

/// <summary>Encodes a styled copy; automatic reduction and WebP preserve alpha and explicit JPEG uses white.</summary>
internal static class ImageExportEncoder
{
    internal static byte[] EncodePngCopy(BitmapSource image, ImageExportOptions options, string? sourceUrl)
    {
        BitmapSource copy = ImageExportRenderer.Render(image, new() { LongEdge = options.Normalize().LongEdge }, default);
        byte[] bytes = PngSourceUrlMetadata.StripSourceUrl(ImageCodec.EncodePng(copy));
        return options.IncludeSourceUrl ? PngSourceUrlMetadata.WithSourceUrl(bytes, sourceUrl) : bytes;
    }

    internal static ImageExportResult Encode(BitmapSource image, byte[] originalPng, ImageExportOptions options,
        Color accent, string? sourceUrl, CancellationToken cancellationToken = default)
    {
        options = options.Normalize();
        sourceUrl ??= PngSourceUrlMetadata.TryReadSourceUrl(originalPng);
        cancellationToken.ThrowIfCancellationRequested();
        if (options.Format == ImageExportFormat.Webp)
        {
            // Refused rather than quietly saved as something else.
            (int width, int height) = options.OutputSize(image.PixelWidth, image.PixelHeight);
            if (Math.Max(width, height) > WebpImageCodec.MaxDimension)
                throw UserFacingError.Mark(new NotSupportedException(UiText.Get("ExportOptions.WebpTooLarge")));
        }
        BitmapSource rendered = ImageExportRenderer.Render(image, options, accent);
        byte[] png = ReferenceEquals(rendered, image) ? PngSourceUrlMetadata.StripSourceUrl(originalPng)
            : ImageCodec.EncodePng(rendered);
        if (options.IncludeSourceUrl) png = PngSourceUrlMetadata.WithSourceUrl(png, sourceUrl);
        ImageExportResult result;
        if (options.Format == ImageExportFormat.Png)
            result = new(png, ".png", originalPng.LongLength, options.ReductionPercent, null, false);
        else if (options.Format == ImageExportFormat.Jpeg)
        {
            (byte[] best, int bestQuality) = SearchQuality(
                quality => EncodeJpeg(rendered, quality, options.IncludeSourceUrl ? sourceUrl : null),
                100, originalPng.LongLength, options.ReductionPercent, cancellationToken);
            result = new(best, ".jpg", originalPng.LongLength, options.ReductionPercent, bestQuality, false);
        }
        else if (options.Format == ImageExportFormat.Webp)
            result = EncodeWebp(rendered, originalPng.LongLength, options.ReductionPercent,
                options.IncludeSourceUrl ? sourceUrl : null, cancellationToken);
        else
        {
            // Keep the existing automatic reduction/alpha-preservation policy.
            result = EncodeAutomatic(rendered, png, options.ReductionPercent, originalPng.LongLength, cancellationToken,
                options.IncludeSourceUrl ? sourceUrl : null);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return result with { PixelWidth = rendered.PixelWidth, PixelHeight = rendered.PixelHeight };
    }

    /// <summary>
    /// The top quality, or with a size target the highest quality that meets it, else the smallest
    /// attempt. At most seven further attempts; only the best one is retained.
    /// </summary>
    internal static (byte[] Bytes, int Quality) SearchQuality(Func<int, byte[]> encode, int top, long originalBytes,
        int reduction, CancellationToken cancellationToken)
    {
        long target = originalBytes * (100 - reduction) / 100;
        byte[] best = encode(top);
        int bestQuality = top;
        if (reduction > 0 && best.LongLength > target)
        {
            int lower = 1, upper = top - 1;
            while (lower <= upper)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int quality = lower + (upper - lower) / 2;
                byte[] candidate = encode(quality);
                if (candidate.LongLength <= target || (best.LongLength > target && candidate.Length < best.Length))
                { best = candidate; bestQuality = quality; }
                if (candidate.LongLength <= target) lower = quality + 1;
                else upper = quality - 1;
            }
        }
        return (best, bestQuality);
    }

    internal const int WebpDefaultQuality = 90;

    // Not inlined: compiling the other formats' path must not bring SkiaSharp with it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ImageExportResult EncodeWebp(BitmapSource image, long originalBytes, int reduction, string? sourceUrl,
        CancellationToken cancellationToken)
    {
        using WebpImageCodec pixels = WebpImageCodec.Load(image);
        cancellationToken.ThrowIfCancellationRequested();
        (byte[] best, int quality) = SearchQuality(
            q => WebpSourceUrlMetadata.WithSourceUrl(pixels.Encode(q), sourceUrl, image.PixelWidth, image.PixelHeight),
            WebpDefaultQuality, originalBytes, reduction, cancellationToken);
        return new(best, ".webp", originalBytes, reduction, null, false) { WebpQuality = quality };
    }

    private static byte[] EncodeJpeg(BitmapSource image, int quality, string? sourceUrl)
    {
        byte[] jpeg = ImageCodec.EncodeJpeg(image, quality);
        if (string.IsNullOrEmpty(sourceUrl)) return jpeg;
        // JPEG has no PNG tEXt chunks. Store the opted-in URL in a UTF-8 COM segment.
        byte[] comment = System.Text.Encoding.UTF8.GetBytes("SourceURL=" + sourceUrl);
        if (comment.Length > 65533) throw new ArgumentException("Source URL is too long.", nameof(sourceUrl));
        byte[] result = new byte[jpeg.Length + comment.Length + 4];
        jpeg.AsSpan(0, 2).CopyTo(result);
        result[2] = 0xFF; result[3] = 0xFE;
        result[4] = (byte)((comment.Length + 2) >> 8); result[5] = (byte)(comment.Length + 2);
        comment.CopyTo(result, 6);
        jpeg.AsSpan(2).CopyTo(result.AsSpan(6 + comment.Length));
        return result;
    }

    internal static ImageExportResult Encode(BitmapSource image, byte[] originalPng, int reduction,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(originalPng);
        return EncodeAutomatic(image, originalPng, reduction, originalPng.LongLength, cancellationToken);
    }

    private static ImageExportResult EncodeAutomatic(BitmapSource image, byte[] originalPng, int reduction,
        long baselineBytes, CancellationToken cancellationToken, string? sourceUrl = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(originalPng);
        ArgumentOutOfRangeException.ThrowIfNegative(reduction);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(reduction, 90);
        if (originalPng.Length == 0) throw new ArgumentException("The original PNG is empty.", nameof(originalPng));
        cancellationToken.ThrowIfCancellationRequested();
        if (reduction == 0) return new(originalPng, ".png", baselineBytes, reduction, null, false);

        // Alpha-capable formats are also used for opaque screen captures. Inspect actual
        // pixels instead of rejecting every BGRA screenshot. One scan line bounds scratch RAM.
        var converted = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        converted.Freeze();
        byte[] row = new byte[checked(image.PixelWidth * 4)];
        for (int y = 0; y < image.PixelHeight; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            converted.CopyPixels(new Int32Rect(0, y, image.PixelWidth, 1), row, row.Length, 0);
            for (int x = 3; x < row.Length; x += 4)
                if (row[x] != 255)
                    return new(originalPng, ".png", baselineBytes, reduction, null, true);
        }

        var opaque = new FormatConvertedBitmap(image, PixelFormats.Bgr24, null, 0);
        opaque.Freeze();
        long target = baselineBytes * (100 - reduction) / 100;
        if (originalPng.LongLength <= target) return new(originalPng, ".png", baselineBytes, reduction, null, false);
        byte[] best = originalPng;
        int? bestQuality = null;
        int lower = 1, upper = 100;
        // At most seven attempts. Retain only the best candidate; no quality/image cache.
        while (lower <= upper)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int quality = lower + (upper - lower) / 2;
            byte[] candidate = EncodeJpeg(opaque, quality, sourceUrl);
            if (candidate.LongLength <= target)
            {
                best = candidate;
                bestQuality = quality;
                lower = quality + 1;
            }
            else
            {
                if (best.LongLength > target && candidate.Length < best.Length)
                {
                    best = candidate;
                    bestQuality = quality;
                }
                upper = quality - 1;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(best, bestQuality.HasValue ? ".jpg" : ".png", baselineBytes,
            reduction, bestQuality, false);
    }
}
