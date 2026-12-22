using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.Core.Storage;

namespace MyCapture.Platform.Imaging;

/// <summary>
/// Encodes and rescales bitmaps.
/// </summary>
/// <remarks>
/// Wraps WPF's imaging stack rather than <c>System.Drawing</c>. The capture engine
/// already produces <see cref="BitmapSource"/>, the annotation renderer produces one
/// too, and staying inside one imaging stack avoids a conversion that would cost a
/// full-frame copy on every save.
/// </remarks>
public static class ImageCodec
{
    /// <summary>
    /// JPEG quality used for gallery thumbnails.
    /// </summary>
    /// <remarks>
    /// Thumbnails are decorative and there can be hundreds of them, so JPEG at 82 is
    /// preferred over PNG: roughly a tenth of the size with no visible difference at
    /// 320px. The captures themselves are always PNG.
    /// </remarks>
    public const int ThumbnailJpegQuality = 82;

    /// <summary>Decodes saved PNG bytes without keeping a stream or file open.</summary>
    public static BitmapSource? TryDecodePng(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            BitmapSource bitmap = decoder.Frames[0];
            KeepFrameMetadata(bitmap);
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Lets every thread encode a decoded frame; call it on the thread that decoded it.
    /// </summary>
    /// <remarks>
    /// A frame reads its metadata from its decoder the first time something asks for it, and the decoder
    /// belongs to the decoding thread. An encoder asks (<see cref="BitmapFrame.Create(BitmapSource)"/> copies
    /// the source's metadata), so encoding the frame on any other thread threw
    /// <see cref="InvalidOperationException"/>: a pin restored at launch, reopened from the closed list or
    /// made from a clipboard PNG is decoded on one pool thread and copied or saved on another. Once it has
    /// been read here the frame keeps its metadata and no longer goes back to the decoder.
    /// </remarks>
    public static void KeepFrameMetadata(BitmapSource decoded)
    {
        ArgumentNullException.ThrowIfNull(decoded);
        if (decoded is not BitmapFrame frame) return;
        try
        {
            _ = frame.Metadata;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or ArgumentException
            or IOException or COMException)
        {
            // The picture itself is intact; only an encode on another thread stays as it was.
        }
    }

    public static byte[] EncodePng(BitmapSource bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);

        var encoder = new PngBitmapEncoder
        {
            // Interlace costs decode time for a benefit that only applies to
            // progressive network loading, which never happens here.
            Interlace = PngInterlaceOption.Off,
        };

        encoder.Frames.Add(BitmapFrame.Create(bitmap));

        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>
    /// Encodes a PNG and attaches the capture's source page URL as a <c>tEXt</c> chunk, so
    /// the origin link travels with the file bytes.
    /// </summary>
    public static byte[] EncodePng(BitmapSource bitmap, string? sourceUrl) =>
        PngSourceUrlMetadata.WithSourceUrl(EncodePng(bitmap), sourceUrl);

    /// <summary>Fast lossless encoding for detached screen pixels during capture delivery.</summary>
    public static byte[] EncodeCapturePng(BitmapSource bitmap, string? sourceUrl)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        return ScreenPngEncoder.Supports(bitmap)
            ? ScreenPngEncoder.Encode(bitmap, sourceUrl)
            : EncodePng(bitmap, sourceUrl);
    }

    public static byte[] EncodeJpeg(BitmapSource bitmap, int quality)
    {
        ArgumentNullException.ThrowIfNull(bitmap);

        // A JPEG cannot carry alpha. Flattening onto white first avoids the black
        // fringes that appear when an encoder discards the alpha channel outright.
        BitmapSource opaque = HasAlpha(bitmap) ? FlattenOnto(bitmap, Colors.White) : bitmap;

        var encoder = new JpegBitmapEncoder { QualityLevel = Math.Clamp(quality, 1, 100) };
        encoder.Frames.Add(BitmapFrame.Create(opaque));

        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>
    /// Writes a PNG atomically and returns the byte count.
    /// </summary>
    public static long SavePng(BitmapSource bitmap, string path) => SavePng(bitmap, path, sourceUrl: null);

    /// <summary>
    /// Writes a PNG atomically with the source page URL embedded as a <c>tEXt</c> chunk.
    /// </summary>
    public static long SavePng(BitmapSource bitmap, string path, string? sourceUrl)
    {
        byte[] bytes = EncodePng(bitmap, sourceUrl);
        AtomicFile.WriteAllBytes(path, bytes);
        return bytes.Length;
    }

    /// <summary>
    /// Writes a user-facing PNG atomically without retaining an internal recovery backup.
    /// </summary>
    public static long SavePngExport(BitmapSource bitmap, string path) => SavePngExport(bitmap, path, sourceUrl: null);

    /// <summary>
    /// Writes a user-facing PNG atomically with the source page URL embedded, and without
    /// retaining an internal recovery backup.
    /// </summary>
    public static long SavePngExport(BitmapSource bitmap, string path, string? sourceUrl)
    {
        byte[] bytes = EncodePng(bitmap, sourceUrl);
        AtomicFile.WriteExportBytes(path, bytes);
        return bytes.Length;
    }

    public static long SaveJpeg(BitmapSource bitmap, string path, int quality)
    {
        byte[] bytes = EncodeJpeg(bitmap, quality);
        AtomicFile.WriteAllBytes(path, bytes);
        return bytes.Length;
    }

    /// <summary>
    /// Scales <paramref name="bitmap"/> so its long edge is <paramref name="longEdge"/>.
    /// </summary>
    /// <remarks>
    /// Never upscales. A capture smaller than the thumbnail size is returned as-is,
    /// because blowing a 60px capture up to 320px produces a blurry tile that looks
    /// like a rendering defect.
    /// </remarks>
    public static BitmapSource CreateThumbnail(BitmapSource bitmap, int longEdge)
    {
        ArgumentNullException.ThrowIfNull(bitmap);

        if (longEdge <= 0)
        {
            return bitmap;
        }

        int sourceLongEdge = Math.Max(bitmap.PixelWidth, bitmap.PixelHeight);
        if (sourceLongEdge <= longEdge)
        {
            return bitmap;
        }

        double scale = (double)longEdge / sourceLongEdge;
        return Resize(bitmap, scale);
    }

    public static BitmapSource Resize(BitmapSource bitmap, double scale)
    {
        ArgumentNullException.ThrowIfNull(bitmap);

        if (Math.Abs(scale - 1.0) < 0.0001)
        {
            return bitmap;
        }

        var scaled = new TransformedBitmap(bitmap, new ScaleTransform(scale, scale));
        scaled.Freeze();
        return scaled;
    }

    /// <summary>
    /// Matches the off-screen bilinear render used for OCR without creating a WPF
    /// MediaContext on the worker thread. Keep both axes unrounded until the final blend.
    /// </summary>
    public static BitmapSource UpscaleForRecognition(BitmapSource bitmap, double factor)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (factor <= 1.0) return bitmap;

        int sourceWidth = bitmap.PixelWidth, sourceHeight = bitmap.PixelHeight;
        int width = (int)Math.Round(sourceWidth * factor), height = (int)Math.Round(sourceHeight * factor);
        BitmapSource source = bitmap.Format == PixelFormats.Pbgra32
            ? bitmap : new FormatConvertedBitmap(bitmap, PixelFormats.Pbgra32, null, 0);
        var pixels = new uint[sourceWidth];
        var output = GC.AllocateUninitializedArray<byte>(checked(width * height * 4));
        // Match the renderer's single-precision inverse transform, including its
        // rounding when the scaled dimensions are not an exact multiple.
        float scaleX = (float)width / sourceWidth, scaleY = (float)height / sourceHeight;
        float inverse = 1f / (scaleX * scaleY);
        int[] xs = SamplePositions(sourceWidth, width, scaleY * inverse);
        int[] ys = SamplePositions(sourceHeight, height, scaleX * inverse);

        // Each horizontal sample holds four 8.8 channels. Only two rows are live at once.
        var top = new ulong[width];
        var bottom = new ulong[width];
        int previous = -1;
        for (int y = 0; y < height; y++)
        {
            int row = ys[y] >> 8;
            if (row != previous)
            {
                if (previous == -1) ExpandRow(row, top);
                else (top, bottom) = (bottom, top);
                ExpandRow(Math.Min(row + 1, sourceHeight - 1), bottom);
                previous = row;
            }
            BlendRows(MemoryMarshal.Cast<ulong, ushort>(top), MemoryMarshal.Cast<ulong, ushort>(bottom),
                output.AsSpan(y * width * 4, width * 4), (uint)ys[y] & 255);
        }

        var result = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, output, width * 4);
        result.Freeze();
        return result;

        void ExpandRow(int y, ulong[] target)
        {
            source.CopyPixels(new System.Windows.Int32Rect(0, y, sourceWidth, 1), pixels, sourceWidth * 4, 0);
            for (int x = 0; x < width; x++)
            {
                int left = xs[x] >> 8, right = Math.Min(left + 1, sourceWidth - 1);
                uint fraction = (uint)xs[x] & 255;
                target[x] = Expand(pixels[left]) * (256 - fraction) + Expand(pixels[right]) * fraction;
            }
        }

        // Unpack BGRA into four independent 16-bit lanes for the weighted sum.
        static ulong Expand(uint p) =>
            (p & 255) | ((ulong)(p & 0xff00) << 8) | ((ulong)(p & 0xff0000) << 16) | ((ulong)(p & 0xff000000) << 24);
    }

    private static int[] SamplePositions(int source, int target, float step)
    {
        // WPF uses 16.16 source coordinates, then the high eight fractional bits as weights.
        int delta = (int)MathF.Floor(step * 65536 + .5f);
        long position = (int)MathF.Floor((step - 1) * 32768 + .5f);
        var positions = new int[target];
        for (int i = 0; i < target; i++, position += delta)
            positions[i] = Math.Clamp((int)(position >> 8), 0, (source - 1) << 8);
        return positions;
    }

    private static void BlendRows(ReadOnlySpan<ushort> a, ReadOnlySpan<ushort> b, Span<byte> output, uint fraction)
    {
        int i = 0;
        for (; i <= output.Length - Vector<byte>.Count; i += Vector<byte>.Count)
        {
            var first = Blend(new Vector<ushort>(a[i..]), new Vector<ushort>(b[i..]), fraction);
            int next = i + Vector<ushort>.Count;
            var second = Blend(new Vector<ushort>(a[next..]), new Vector<ushort>(b[next..]), fraction);
            Vector.Narrow(first, second).CopyTo(output[i..]);
        }
        for (; i < output.Length; i++)
            output[i] = (byte)((a[i] * (256 - fraction) + b[i] * fraction + 32768) >> 16);

        static Vector<ushort> Blend(Vector<ushort> a, Vector<ushort> b, uint f)
        {
            var low = Vector.WidenLower(a) * (256 - f) + Vector.WidenLower(b) * f + new Vector<uint>(32768);
            var high = Vector.WidenUpper(a) * (256 - f) + Vector.WidenUpper(b) * f + new Vector<uint>(32768);
            return Vector.Narrow(low >> 16, high >> 16);
        }
    }

    /// <summary>
    /// Stretches luminance between the 2nd and 98th percentiles so faint grey print on
    /// receipts separates from paper. Flat or already-contrasty images are returned unchanged.
    /// </summary>
    public static BitmapSource StretchContrastForRecognition(BitmapSource bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);

        BitmapSource bgra = bitmap.Format == PixelFormats.Bgra32
            ? bitmap
            : new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        if (!bgra.IsFrozen && bgra.CanFreeze)
        {
            bgra.Freeze();
        }

        int width = bgra.PixelWidth;
        int height = bgra.PixelHeight;
        if (width <= 0 || height <= 0)
        {
            return bitmap;
        }

        int stride = width * 4;
        byte[] pixels = new byte[stride * height];
        bgra.CopyPixels(pixels, stride, 0);

        Span<int> histogram = stackalloc int[256];
        histogram.Clear();
        int counted = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i + 3] == 0)
            {
                continue;
            }

            int luminance = (pixels[i] * 19 + pixels[i + 1] * 183 + pixels[i + 2] * 54) >> 8;
            histogram[Math.Clamp(luminance, 0, 255)]++;
            counted++;
        }

        if (counted == 0)
        {
            return bitmap;
        }

        int tail = Math.Max(1, (int)(counted * 0.02));
        int low = 0;
        int high = 255;
        int accumulated = 0;
        for (int i = 0; i < 256; i++)
        {
            accumulated += histogram[i];
            if (accumulated >= tail)
            {
                low = i;
                break;
            }
        }

        accumulated = 0;
        for (int i = 255; i >= 0; i--)
        {
            accumulated += histogram[i];
            if (accumulated >= tail)
            {
                high = i;
                break;
            }
        }

        if (high <= low + 8)
        {
            return bitmap;
        }

        double scale = 255.0 / (high - low);
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i + 3] == 0)
            {
                continue;
            }

            pixels[i] = StretchChannel(pixels[i], low, scale);
            pixels[i + 1] = StretchChannel(pixels[i + 1], low, scale);
            pixels[i + 2] = StretchChannel(pixels[i + 2], low, scale);
        }

        var result = BitmapSource.Create(
            width,
            height,
            bgra.DpiX,
            bgra.DpiY,
            PixelFormats.Bgra32,
            null,
            pixels,
            stride);
        result.Freeze();
        return result;
    }

    private static byte StretchChannel(byte value, int low, double scale) =>
        (byte)Math.Clamp((int)Math.Round((value - low) * scale), 0, 255);

    /// <summary>
    /// Receipt/document preprocess: flatten uneven lighting, stretch contrast, then sharpen.
    /// No extra model — pixel operations only.
    /// </summary>
    public static BitmapSource CorrectImageForRecognition(BitmapSource bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);

        BitmapSource flattened = FlattenIlluminationForRecognition(bitmap);
        BitmapSource contrasted = StretchContrastForRecognition(flattened);
        return SharpenForRecognition(contrasted);
    }

    /// <summary>
    /// Divides each pixel by a large-radius paper estimate so glare and lighting gradients
    /// collapse toward a mid-grey sheet. Uniform images stay uniform.
    /// </summary>
    public static BitmapSource FlattenIlluminationForRecognition(BitmapSource bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);

        BitmapSource bgra = bitmap.Format == PixelFormats.Bgra32
            ? bitmap
            : new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        if (!bgra.IsFrozen && bgra.CanFreeze)
        {
            bgra.Freeze();
        }

        int width = bgra.PixelWidth;
        int height = bgra.PixelHeight;
        if (width <= 0 || height <= 0)
        {
            return bitmap;
        }

        int stride = width * 4;
        byte[] pixels = new byte[stride * height];
        bgra.CopyPixels(pixels, stride, 0);

        int radius = Math.Clamp(Math.Min(width, height) / 8, 8, 48);
        if (width < radius * 2 + 1 || height < radius * 2 + 1)
        {
            return bitmap;
        }

        int integralW = width + 1;
        int integralH = height + 1;
        long[] integral = new long[integralW * integralH];
        for (int y = 0; y < height; y++)
        {
            long rowSum = 0;
            int pixelRow = y * stride;
            int integralRow = (y + 1) * integralW;
            int prevIntegralRow = y * integralW;
            for (int x = 0; x < width; x++)
            {
                int i = pixelRow + (x * 4);
                int luma = pixels[i + 3] == 0
                    ? 0
                    : (pixels[i] * 19 + pixels[i + 1] * 183 + pixels[i + 2] * 54) >> 8;
                rowSum += luma;
                integral[integralRow + x + 1] = integral[prevIntegralRow + x + 1] + rowSum;
            }
        }

        const int targetPaper = 180;
        for (int y = 0; y < height; y++)
        {
            int y0 = y - radius;
            int y1 = y + radius;
            if (y0 < 0)
            {
                y0 = 0;
            }

            if (y1 >= height)
            {
                y1 = height - 1;
            }

            int pixelRow = y * stride;
            for (int x = 0; x < width; x++)
            {
                int i = pixelRow + (x * 4);
                if (pixels[i + 3] == 0)
                {
                    continue;
                }

                int x0 = x - radius;
                int x1 = x + radius;
                if (x0 < 0)
                {
                    x0 = 0;
                }

                if (x1 >= width)
                {
                    x1 = width - 1;
                }

                long sum = integral[(y1 + 1) * integralW + (x1 + 1)]
                    - integral[y0 * integralW + (x1 + 1)]
                    - integral[(y1 + 1) * integralW + x0]
                    + integral[y0 * integralW + x0];
                int count = (x1 - x0 + 1) * (y1 - y0 + 1);
                int background = count <= 0 ? 1 : (int)(sum / count);
                if (background < 1)
                {
                    background = 1;
                }

                double gain = (double)targetPaper / background;
                pixels[i] = (byte)Math.Clamp((int)Math.Round(pixels[i] * gain), 0, 255);
                pixels[i + 1] = (byte)Math.Clamp((int)Math.Round(pixels[i + 1] * gain), 0, 255);
                pixels[i + 2] = (byte)Math.Clamp((int)Math.Round(pixels[i + 2] * gain), 0, 255);
            }
        }

        var result = BitmapSource.Create(
            width,
            height,
            bgra.DpiX,
            bgra.DpiY,
            PixelFormats.Bgra32,
            null,
            pixels,
            stride);
        result.Freeze();
        return result;
    }

    /// <summary>
    /// Mild 3x3 Laplacian sharpening to recover sharp glyph edges from subpixel ClearType
    /// antialiasing without introducing noise artifacts.
    /// </summary>
    public static BitmapSource SharpenForRecognition(BitmapSource bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);

        BitmapSource bgra = bitmap.Format == PixelFormats.Bgra32
            ? bitmap
            : new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        if (!bgra.IsFrozen && bgra.CanFreeze)
        {
            bgra.Freeze();
        }

        int width = bgra.PixelWidth;
        int height = bgra.PixelHeight;
        if (width < 3 || height < 3)
        {
            return bitmap;
        }

        int stride = width * 4;
        byte[] src = new byte[stride * height];
        bgra.CopyPixels(src, stride, 0);

        byte[] dst = new byte[src.Length];
        Buffer.BlockCopy(src, 0, dst, 0, src.Length);

        const int weight = 90;

        for (int y = 1; y < height - 1; y++)
        {
            int rowOffset = y * stride;
            int topOffset = (y - 1) * stride;
            int bottomOffset = (y + 1) * stride;

            for (int x = 1; x < width - 1; x++)
            {
                int i = rowOffset + (x * 4);
                if (src[i + 3] == 0)
                {
                    continue;
                }

                int top = topOffset + (x * 4);
                int bottom = bottomOffset + (x * 4);
                int left = i - 4;
                int right = i + 4;

                for (int c = 0; c < 3; c++)
                {
                    int centerVal = src[i + c];
                    int neighbors = src[top + c] + src[bottom + c] + src[left + c] + src[right + c];
                    int laplacian = (centerVal * 4) - neighbors;
                    int sharpened = centerVal + ((laplacian * weight) >> 8);
                    dst[i + c] = (byte)Math.Clamp(sharpened, 0, 255);
                }
            }
        }

        var result = BitmapSource.Create(
            width,
            height,
            bgra.DpiX,
            bgra.DpiY,
            PixelFormats.Bgra32,
            null,
            dst,
            stride);
        result.Freeze();
        return result;
    }

    public static bool HasAlpha(BitmapSource bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);

        PixelFormat format = bitmap.Format;
        return format == PixelFormats.Bgra32
            || format == PixelFormats.Pbgra32
            || format == PixelFormats.Rgba64
            || format == PixelFormats.Prgba64
            || format == PixelFormats.Rgba128Float
            || format == PixelFormats.Prgba128Float;
    }

    /// <summary>
    /// Composites <paramref name="bitmap"/> over a solid colour.
    /// </summary>
    /// <remarks>
    /// Draws with WPF, which keeps resources for every thread that has drawn. Call it on a thread
    /// that shuts its dispatcher down, never on the thread pool.
    /// </remarks>
    public static BitmapSource FlattenOnto(BitmapSource bitmap, Color background)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        System.Diagnostics.Debug.Assert(!Thread.CurrentThread.IsThreadPoolThread, "WPF drawing on the thread pool is never released.");

        int width = bitmap.PixelWidth;
        int height = bitmap.PixelHeight;

        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(background), null, new System.Windows.Rect(0, 0, width, height));
            dc.DrawImage(bitmap, new System.Windows.Rect(0, 0, width, height));
        }

        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        target.Freeze();
        return target;
    }

    /// <summary>
    /// Decodes an image file into a frozen bitmap.
    /// </summary>
    /// <remarks>
    /// <c>OnLoad</c> caching is essential: the default delays reading and keeps the
    /// file locked, which would prevent the queue from ever evicting that capture.
    /// </remarks>
    public static BitmapSource? TryLoad(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            // Read the current file rather than WPF's URI cache: an edited capture can
            // replace this path while an older bitmap is still displayed in the gallery.
            using var stream = new FileStream(Path.GetFullPath(path), FileMode.Open, FileAccess.Read, FileShare.Read);
            return Load(stream);
        }
        catch (NotSupportedException)
        {
            // Corrupt or truncated file.
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Decodes and freezes the image while the caller still owns its open stream.</summary>
    public static BitmapSource Load(Stream stream)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>
    /// Decodes an image file at reduced resolution.
    /// </summary>
    /// <remarks>
    /// Used by the gallery. Decoding 300 full-resolution 4K PNGs to draw 320px tiles
    /// would consume gigabytes; <c>DecodePixelWidth</c> lets the decoder do the
    /// downscale and never materialise the full frame. The requested size bounds the long
    /// edge and never enlarges an already-small image.
    /// </remarks>
    public static BitmapSource? TryLoadScaled(string path, int decodePixelWidth)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(Path.GetFullPath(path), FileMode.Open, FileAccess.Read, FileShare.Read);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            BitmapFrame frame = decoder.Frames[0];
            int longEdge = Math.Max(1, decodePixelWidth);
            int width = frame.PixelWidth;
            int height = frame.PixelHeight;
            stream.Position = 0;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            // The caller supplies a long-edge bound. Width-only decoding expands narrow
            // scrolling thumbnails into huge images and also upscales small sources.
            if (Math.Max(width, height) > longEdge)
            {
                if (width >= height) bitmap.DecodePixelWidth = longEdge;
                else bitmap.DecodePixelHeight = longEdge;
            }
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (NotSupportedException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException)
        {
            return null;
        }
    }
}
