using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;
using MyCapture.App.Threading;
using MyCapture.App.Pinning;
using MyCapture.Core.Capture;
using MyCapture.Core.Pin;
using MyCapture.Platform.Imaging;

namespace MyCapture.App.Editing;

/// <summary>
/// Places an image on the Windows clipboard as exact PNG plus a legacy Bitmap fallback.
/// </summary>
/// <remarks>
/// PNG encoding runs on a worker and the WPF/OLE clipboard operation runs on an isolated STA
/// worker. Copying a large scrolling capture therefore never blocks every WPF window while
/// another application briefly holds <c>OpenClipboard</c>.
/// </remarks>
internal static class ClipboardImageService
{
    private const uint ClipboardCantOpen = 0x800401D0;
    private static readonly SemaphoreSlim CopyGate = new(1, 1);
    // Access to _lastWrite is serialized by CopyGate, including the STA callback
    // awaited by its owner. Track a successful write, never just a request.
    private sealed record ClipboardWrite(long Request, uint Version, bool Image);
    private static long _nextWrite;
    internal static long IssuedWritesForTest => Volatile.Read(ref _nextWrite);
    private static ClipboardWrite? _lastWrite;

    /// <summary>Copies <paramref name="bitmap"/> without blocking the caller's dispatcher.</summary>
    internal static Task<bool> CopyImageAsync(BitmapSource bitmap) => CopyImageAsync(bitmap, sourceUrl: null);

    /// <summary>
    /// Copies <paramref name="bitmap"/> and embeds the capture's source page URL in the PNG
    /// payload, so a paste — or a later F9 upload — keeps the capture's origin.
    /// </summary>
    internal static Task<bool> CopyImageAsync(BitmapSource bitmap, string? sourceUrl) => CopyImageAsync(bitmap, sourceUrl, null);

    internal static Task<bool> CopyImageAsync(BitmapSource bitmap, string? sourceUrl, Action<IDataObject>? writeData) =>
        CopyImageWithTextAsync(bitmap, sourceUrl, originalText: null, writeData);

    internal static Task<bool> CopyImageWithProvenanceAsync(BitmapSource bitmap, string? sourceUrl,
        CaptureProvenance? provenance, Action<IDataObject>? writeData = null,
        Task<CaptureProvenance>? pendingProvenance = null, Action<uint>? copied = null) =>
        CopyImageWithTextAsync(bitmap, sourceUrl, originalText: null, writeData, provenance, pendingProvenance, copied: copied);

    /// <summary>Reserve the capture's place before its optional title finishes rendering.</summary>
    /// <param name="keptNewer">
    /// Called before the copy ends false because something copied after the capture is on the clipboard and
    /// stays there. Without it, false is a failure.
    /// </param>
    internal static Task<bool> CopyCaptureAsync(Task<BitmapSource> rendering, string? sourceUrl,
        CaptureProvenance? provenance, Task<CaptureProvenance>? pendingProvenance, CapturePng? png, Action<uint>? copied = null, uint? requestedAt = null,
        Action? keptNewer = null)
    {
        // Snapshot at invocation, not after an earlier capture's encoder releases the gate.
        // Otherwise a queued frame can silently adopt and overwrite an external copy.
        long request = Interlocked.Increment(ref _nextWrite);
        uint initial = requestedAt ?? ClipboardWriter.GetVersion();
        // A direct copy can still belong to the caller's dispatcher until frozen.
        if (rendering.IsCompletedSuccessfully && !rendering.Result.IsFrozen)
            rendering = Task.FromResult(Freeze(rendering.Result));
        return RunCopySerializedAsync(async () =>
        {
            BitmapSource image = await rendering.ConfigureAwait(false);
            uint version = ClipboardWriter.GetVersion();
            // A manual pin/gallery copy can be ahead of a capture in the same
            // queue. Only adopt that write if it still owns the observed sequence.
            // Explicit batch versions already account for their own series.
            if (_lastWrite is { } last && last.Request > request) return KeepNewer();
            if (version != initial && (requestedAt.HasValue || _lastWrite is not { } previous
                || previous.Version == 0 || (previous.Image
                    ? !ClipboardAvailability.SameImage(previous.Version, version)
                    : previous.Version != version))) return KeepNewer();
            return await CopyFrozenAsync(image, sourceUrl, null, null, provenance, pendingProvenance,
                png is null ? null : png.Encode, null, written =>
                {
                    _lastWrite = new ClipboardWrite(request, written, Image: true);
                    copied?.Invoke(written);
                }, version, keptNewer).ConfigureAwait(false);
        });

        bool KeepNewer()
        {
            keptNewer?.Invoke();
            return false;
        }
    }

    /// <summary>Copies the image and any exact retained source in one clipboard data object.</summary>
    internal static Task<bool> CopyImageWithTextAsync(BitmapSource bitmap, string? sourceUrl, string? originalText) =>
        CopyImageWithTextAsync(bitmap, sourceUrl, originalText, writeData: null);

    /// <param name="formatted">The look of <paramref name="originalText"/>, copied as HTML for programs that take formatted text.</param>
    internal static async Task<bool> CopyImageWithTextAsync(BitmapSource bitmap, string? sourceUrl, string? originalText, Action<IDataObject>? writeData,
        CaptureProvenance? provenance = null, Task<CaptureProvenance>? pendingProvenance = null,
        Func<BitmapSource, string?, byte[]>? encodePng = null, PngCache? pngCache = null, Action<uint>? copied = null,
        PinRichDocument? formatted = null)
    {
        ArgumentNullException.ThrowIfNull(bitmap);

        long request = Interlocked.Increment(ref _nextWrite);
        BitmapSource frozen = Freeze(bitmap);
        return await RunCopySerializedAsync(() => CopyFrozenAsync(frozen, sourceUrl, originalText, writeData,
            provenance, pendingProvenance, encodePng, pngCache, writeData is null ? Written : copied, formatted: formatted)).ConfigureAwait(false);

        void Written(uint version)
        {
            _lastWrite = new ClipboardWrite(request, version, Image: true);
            copied?.Invoke(version);
        }
    }

    /// <summary>
    /// Copies an exact Unicode source string retained by a rendered text or table pin.
    /// </summary>
    internal static async Task<bool> CopyTextAsync(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        long request = Interlocked.Increment(ref _nextWrite);
        return await RunCopySerializedAsync(() => CopyTextCoreAsync(text, request)).ConfigureAwait(false);
    }

    /// <summary>
    /// A conversion or OCR request began before entering CopyGate. Its caller's clipboard
    /// snapshot remains authoritative through the gate wait and the STA handoff.
    /// </summary>
    internal static Task<bool> CopyTextAtVersionAsync(string text, uint version, Func<bool> stillCurrent)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(stillCurrent);
        long request = Interlocked.Increment(ref _nextWrite);
        return RunCopySerializedAsync(() => CopyTextCoreAsync(text, request, version, stillCurrent));
    }

    /// <summary>
    /// Copies files as Explorer does, so a paste makes a copy of each. False when a file is gone or
    /// another program held the clipboard.
    /// </summary>
    internal static Task<bool> CopyFilesAsync(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        long request = Interlocked.Increment(ref _nextWrite);
        return RunCopySerializedAsync(() => StaThreadTask.RunAsync(
            () => TrySetFilesOnce(paths, request), "MyCapture clipboard writer"));
    }

    /// <summary>
    /// Preserves user invocation order across independent encodes and OLE retries, so a slow
    /// earlier copy can never overwrite a newer clipboard selection after it completes.
    /// </summary>
    internal static async Task<bool> RunCopySerializedAsync(Func<Task<bool>> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        await CopyGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await operation().ConfigureAwait(false);
        }
        finally
        {
            CopyGate.Release();
        }
    }

    private static async Task<bool> CopyFrozenAsync(BitmapSource frozen, string? sourceUrl, string? originalText, Action<IDataObject>? writeData,
        CaptureProvenance? provenance, Task<CaptureProvenance>? pendingProvenance,
        Func<BitmapSource, string?, byte[]>? encodePng, PngCache? pngCache, Action<uint>? copied, uint? expectedVersion = null,
        Action? keptNewer = null, PinRichDocument? formatted = null)
    {
        byte[] pngBytes;
        try
        {
            Func<BitmapSource, string?, byte[]> encode = encodePng ?? ImageCodec.EncodePng;
            pngBytes = await Task.Run(() => pngCache is null
                ? encode(frozen, sourceUrl) : pngCache.GetOrEncode(frozen, sourceUrl, encode)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException
                                   or InvalidOperationException
                                   or NotSupportedException
                                   or ArgumentException)
        {
            return false;
        }

        try
        {
            // WPF's ClipboardCore already performs its bounded native OLE retry. That retry
            // can synchronously sleep, so run the single operation on an isolated STA instead
            // of stacking another retry loop on the UI dispatcher.
            return await StaThreadTask.RunAsync(
                () => TrySetOnce(frozen, pngBytes, originalText, writeData, provenance, pendingProvenance, copied, expectedVersion, pngCache, keptNewer, formatted),
                "MyCapture clipboard writer").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is COMException or ExternalException)
        {
            return false;
        }
    }

    private static async Task<bool> CopyTextCoreAsync(string text, long request, uint? version = null, Func<bool>? stillCurrent = null)
    {
        try
        {
            return await StaThreadTask.RunAsync(
                () =>
                {
                    if (version is not { } expected) return TrySetTextOnce(text, request);
                    if (!ClipboardWriter.TrySetTextAtVersion(text, expected, stillCurrent, out uint written)) return false;
                    _lastWrite = new ClipboardWrite(request, written, Image: false);
                    return true;
                },
                "MyCapture clipboard text writer").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is COMException or ExternalException)
        {
            return false;
        }
    }

    private static bool TrySetOnce(BitmapSource frozen, byte[] pngBytes, string? originalText, Action<IDataObject>? writeData,
        CaptureProvenance? provenance, Task<CaptureProvenance>? pendingProvenance, Action<uint>? copied, uint? expectedVersion, PngCache? pngCache,
        Action? keptNewer, PinRichDocument? formatted)
    {
        try
        {
            var data = new DataObject();
            using var pngStream = new MemoryStream(pngBytes, writable: false);
            data.SetData("PNG", pngStream);
            // CF_BITMAP has no reliable alpha contract. PNG keeps the exact transparent
            // picture; legacy consumers get the same white matte as JPEG exports.
            // A fresh 32-bit desktop capture is opaque. Publishing CF_DIB directly avoids
            // OLE's expensive WPF -> HBITMAP -> DIB round trip. Windows also synthesizes
            // CF_BITMAP and CF_DIBV5. Keep the existing path for other clipboard operations.
            using var dib = expectedVersion.HasValue ? CreateCaptureDib(frozen) : null;
            if (dib is not null) data.SetData(DataFormats.Dib, dib, autoConvert: false);
            else data.SetImage(pngCache?.CompatibleImage(frozen) ?? LegacyBitmap(frozen));
            if (originalText is not null) data.SetText(originalText, TextDataFormat.UnicodeText);
            if (formatted is not null) data.SetData(DataFormats.Html, PinHtmlWriter.WriteClipboard(formatted));
            // Only an opaque process-local reference travels with the clipboard. File exports
            // and PNG metadata retain their existing privacy rules.
            string? sourceToken = copied is not null || provenance is { HasSource: true } || pendingProvenance is not null
                ? Guid.NewGuid().ToString("N") : null;
            if (sourceToken is not null)
                data.SetData(ClipboardProvenance.Format, sourceToken, autoConvert: false);

            // copy:true materialises the delayed formats before this method and the stream
            // return, so clipboard content remains after MyCapture exits.
            if (expectedVersion is { } version && ClipboardWriter.GetVersion() != version)
            {
                keptNewer?.Invoke();
                return false;
            }
            if (writeData is null)
            {
                ClipboardWriter.SetDataObject(data, copy: true);
                copied?.Invoke(ClipboardAvailability.CopiedImageVersion(sourceToken!));
            }
            else writeData(data);
            if (sourceToken is not null)
                ClipboardProvenance.Publish(sourceToken, provenance ?? CaptureProvenance.None, pendingProvenance);
            return true;
        }
        catch (COMException ex) when ((uint)ex.HResult == ClipboardCantOpen)
        {
            return false;
        }
        catch (COMException)
        {
            return false;
        }
        catch (ExternalException)
        {
            return false;
        }
    }

    private static bool TrySetTextOnce(string text, long request)
    {
        try
        {
            var data = new DataObject();
            data.SetText(text, TextDataFormat.UnicodeText);
            ClipboardWriter.SetDataObject(data, copy: true);
            _lastWrite = new ClipboardWrite(request, ClipboardWriter.GetVersion(), Image: false);
            return true;
        }
        catch (COMException ex) when ((uint)ex.HResult == ClipboardCantOpen)
        {
            return false;
        }
        catch (COMException)
        {
            return false;
        }
        catch (ExternalException)
        {
            return false;
        }
    }

    private static bool TrySetFilesOnce(IReadOnlyList<string> paths, long request)
    {
        if (paths.Count == 0 || !paths.All(File.Exists)) return false;
        try
        {
            ClipboardWriter.SetDataObject(Gallery.GalleryDragExportService.CreateFileDropData(paths), copy: true);
            _lastWrite = new ClipboardWrite(request, ClipboardWriter.GetVersion(), Image: false);
            return true;
        }
        catch (ExternalException)
        {
            return false;
        }
    }

    private static BitmapSource Freeze(BitmapSource bitmap)
    {
        if (bitmap.IsFrozen)
        {
            return bitmap;
        }

        BitmapSource copy = bitmap.Clone();
        copy.Freeze();
        return copy;
    }

    // Bound the extra managed image to 8 MiB in a 32-bit process, 32 MiB in a
    // 64-bit process. Account for the header in addition to all pixel bytes.
    internal static bool FitsCaptureDib(int width, int height, bool is64Bit)
    {
        if (width is < 1 or > 32767 || height is < 1 or > 32767) return false;
        return 40L + 4L * width * height <= (is64Bit ? 32 : 8) * 1024 * 1024;
    }

    internal static MemoryStream? CreateCaptureDib(BitmapSource image)
    {
        // Only use a bounded scratch image for the common opaque screen format.
        // Other layouts (especially alpha and long scroll captures) need the normal path.
        int width = image.PixelWidth, height = image.PixelHeight;
        if (image.Format != System.Windows.Media.PixelFormats.Bgr32
            || !FitsCaptureDib(width, height, Environment.Is64BitProcess))
            return null;

        // BITMAPINFOHEADER, BI_RGB, bottom-up. WPF's GetImage treats the
        // reserved high byte as alpha, so normalize every BGRX pixel to opaque.
        const int header = 40;
        int stride = width * 4;
        int size = checked(stride * height);
        byte[] bytes = new byte[header + size];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, header);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), width);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), height);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(12), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(14), 32);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(20), size);
        try
        {
            image.CopyPixels(bytes, stride, header);
        }
        catch (Exception error) when (error is COMException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            // A codec refusing the conversion can still supply WPF's legacy bitmap.
            return null;
        }
        Span<uint> pixels = MemoryMarshal.Cast<byte, uint>(bytes.AsSpan(header));
        for (int i = 0; i < pixels.Length; i++) pixels[i] |= 0xFF000000u;
        byte[] scratch = ArrayPool<byte>.Shared.Rent(stride);
        try
        {
            for (int row = 0; row < height / 2; row++)
            {
                Span<byte> top = bytes.AsSpan(header + row * stride, stride);
                Span<byte> bottom = bytes.AsSpan(header + (height - 1 - row) * stride, stride);
                top.CopyTo(scratch);
                bottom.CopyTo(top);
                scratch.AsSpan(0, stride).CopyTo(bottom);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(scratch, clearArray: true); }
        return new MemoryStream(bytes, writable: false);
    }

    private static BitmapSource LegacyBitmap(BitmapSource bitmap)
    {
        if (!ImageCodec.HasAlpha(bitmap)) return bitmap;
        BitmapSource bgra = bitmap.Format == System.Windows.Media.PixelFormats.Bgra32
            || bitmap.Format == System.Windows.Media.PixelFormats.Pbgra32 ? bitmap
            : new FormatConvertedBitmap(bitmap, System.Windows.Media.PixelFormats.Bgra32, null, 0);
        int stride = checked(bitmap.PixelWidth * 4);
        int rows = Math.Min(bitmap.PixelHeight, Math.Max(1, 131072 / stride));
        byte[] block = ArrayPool<byte>.Shared.Rent(stride * rows);
        try
        {
            for (int y = 0; y < bitmap.PixelHeight; y += rows)
            {
                int count = Math.Min(bitmap.PixelHeight - y, rows);
                bgra.CopyPixels(new Int32Rect(0, y, bitmap.PixelWidth, count), block, stride, 0);
                for (int x = 3; x < stride * count; x += 4)
                    if (block[x] != 255)
                        return ImageCodec.FlattenOnto(bitmap, System.Windows.Media.Colors.White);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(block, clearArray: true); }
        // An ordinary opaque capture retains its original bitmap and needs no composition.
        return bitmap;
    }

    /// <summary>
    /// One pin's PNG, released on image replacement or close; clipboard tokens are never cached. The bitmap
    /// that keys it is held weakly: a lightweight pin builds its bitmap for a copy and keeps none, so a strong
    /// key would keep that whole bitmap alive. A pin that holds its bitmap keeps the key alive itself.
    /// </summary>
    internal sealed class PngCache : IDisposable
    {
        // A single compatibility image across all pins, even if dozens remain open.
        // An opaque image is its own value. The weak table must not keep that key alive.
        private static readonly ConditionalWeakTable<BitmapSource, BitmapSource> Compatibility = new();

        internal BitmapSource CompatibleImage(BitmapSource image)
        {
            lock (_gate)
            {
                if (IsKey(image) && Compatibility.TryGetValue(image, out var hit)) return hit;
            }
            var result = LegacyBitmap(image);
            if (!image.IsFrozen || !result.IsFrozen || (long)result.PixelWidth * result.PixelHeight > 10 * 1024 * 1024)
                return result;
            lock (_gate)
            {
                if (!_disposed && IsKey(image))
                {
                    lock (Compatibility)
                    {
                        Compatibility.Clear();
                        Compatibility.Add(image, result);
                    }
                }
            }
            return result;
        }

        private void ForgetCompatibility()
        {
            if (_image?.TryGetTarget(out var previous) == true) Compatibility.Remove(previous);
        }

        private readonly object _gate = new();
        private WeakReference<BitmapSource>? _image;
        private string? _sourceUrl;
        private byte[]? _bytes;
        private int _generation;
        private bool _disposed;

        internal int ByteCount { get { lock (_gate) return KeyAlive() ? _bytes?.Length ?? 0 : 0; } }

        internal byte[]? TryGetEncoded(BitmapSource image, string? sourceUrl)
        {
            lock (_gate)
                return !_disposed && IsKey(image) && sourceUrl == _sourceUrl ? _bytes : null;
        }

        internal byte[] GetOrEncode(BitmapSource image, string? sourceUrl, Func<BitmapSource, string?, byte[]> encode)
        {
            int generation;
            lock (_gate)
            {
                if (!_disposed && IsKey(image) && sourceUrl == _sourceUrl && _bytes is { } cached)
                    return cached;
                generation = _generation;
            }

            byte[] bytes = encode(image, sourceUrl);
            lock (_gate)
            {
                // Closing or rerendering during an encode must not retain the old payload.
                if (!_disposed && generation == _generation)
                {
                    if (!IsKey(image)) ForgetCompatibility();
                    _image = new WeakReference<BitmapSource>(image);
                    _sourceUrl = sourceUrl;
                    _bytes = bytes;
                }
            }
            return bytes;
        }

        private bool IsKey(BitmapSource image) => _image is { } key && key.TryGetTarget(out BitmapSource? held) && ReferenceEquals(held, image);

        // The payload goes with its bitmap: no later bitmap can be that instance again.
        private bool KeyAlive()
        {
            if (_image is null || _image.TryGetTarget(out _)) return _image is not null;
            _image = null;
            _sourceUrl = null;
            _bytes = null;
            return false;
        }

        internal void Clear()
        {
            lock (_gate)
            {
                _generation++;
                ForgetCompatibility();
                _image = null;
                _sourceUrl = null;
                _bytes = null;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                Clear();
            }
        }
    }
}
