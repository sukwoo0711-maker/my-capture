using System.Windows.Media.Imaging;
using MyCapture.Core.Annotations;
using MyCapture.Core.Storage;
using MyCapture.Platform.Imaging;

namespace MyCapture.App.Editing;

/// <summary>Shares the delivered PNG between the two workers handling one capture.</summary>
internal sealed class CapturePng(BitmapSource original, string? sourceUrl, string? renderedTitle = null,
    Func<BitmapSource, string?, byte[]>? encoder = null)
{
    private readonly object _gate = new();
    private readonly Func<BitmapSource, string?, byte[]> _encode = encoder ?? ImageCodec.EncodeCapturePng;
    private readonly BitmapSource _original = original;
    private readonly string? _title = renderedTitle;
    private BitmapSource? _delivered = string.IsNullOrWhiteSpace(renderedTitle) ? original : null;
    private byte[]? _bytes;

    // Both callers already run on an STA. A title belongs to the rendered PNG only,
    // never the original. Only the same frozen original and title can share this render.
    internal static BitmapSource RenderTitle(BitmapSource image, string title, CapturePng? png)
    {
        BitmapSource Render() => AnnotationFlattener.Flatten(image,
            AnnotationDocument.CreateFor(image.PixelWidth, image.PixelHeight),
            new AnnotationRenderer(new AnnotationImageStore()), title);

        if (png is null || !ReferenceEquals(png._original, image) || !image.IsFrozen || title != png._title)
            return Render();
        lock (png._gate) return png._delivered ??= Render();
    }

    internal byte[] Encode(BitmapSource bitmap, string? url)
    {
        if (!ReferenceEquals(_delivered, bitmap) || !bitmap.IsFrozen || url != sourceUrl)
            return _encode(bitmap, url);

        // Only workers enter this gate. If encoding throws, the other worker may still
        // succeed. Neither disk I/O nor clipboard/OLE retries hold the gate.
        lock (_gate) return _bytes ??= _encode(bitmap, url);
    }

    internal long Save(BitmapSource bitmap, string path, string? url)
    {
        byte[] png = Encode(bitmap, url);
        AtomicFile.WriteAllBytes(path, png);
        return png.Length;
    }
}
