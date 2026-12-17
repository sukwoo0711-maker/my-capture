using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyCapture.Platform.Imaging;

namespace MyCapture.App.Editing;

/// <summary>
/// A short, per-editor queue for newly inserted pictures. Keep only weak references to
/// the result so a collection can reclaim it before the first save. Never warm a reopened
/// sidecar, a transient mosaic, or the desktop bitmap.
/// </summary>
internal sealed class InsertedImagePng(Func<BitmapSource, byte[]>? encode = null, Func<bool>? underPressure = null)
{
    private readonly Func<BitmapSource, byte[]> _encode = encode ?? ImageCodec.EncodePng;
    internal bool IsPreparing => _running;
    private const int MaxImages = 10;
    private const int MaxEncodedBytes = 16 * 1024 * 1024;
    private static readonly ConditionalWeakTable<BitmapSource, WeakReference<byte[]>> Prepared = new();
    private readonly Dictionary<string, BitmapSource> _inserted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<(string Name, BitmapSource Image)> _pending = new();
    private bool _running;
    private int _bytes;

    internal void Schedule(string name, BitmapSource image, Dispatcher dispatcher)
    {
        if (!image.IsFrozen || _inserted.Count >= MaxImages || _pending.Count >= MaxImages
            || (long)image.PixelWidth * image.PixelHeight > 4096L * 2160 || !HasRoom()
            || !_inserted.TryAdd(name, image)) return;
        _pending.Enqueue((name, image));
        if (_running) return;
        _running = true;
        _ = dispatcher.InvokeAsync(() => _ = PrepareAsync(dispatcher), DispatcherPriority.ApplicationIdle);
    }

    private bool HasRoom()
    {
        if (_bytes >= MaxEncodedBytes) return false;
        if (underPressure is not null) return !underPressure();
        GCMemoryInfo memory = GC.GetGCMemoryInfo();
        return memory.HighMemoryLoadThresholdBytes == 0
            || memory.MemoryLoadBytes < memory.HighMemoryLoadThresholdBytes * 0.85;
    }

    private async Task PrepareAsync(Dispatcher dispatcher)
    {
        try
        {
            while (_pending.TryDequeue(out var item))
            {
                if (!HasRoom() || !ReferenceEquals(_inserted.GetValueOrDefault(item.Name), item.Image)) continue;
                byte[] png;
                try { png = await Task.Run(() => _encode(item.Image)); }
                catch (Exception error) when (error is not OutOfMemoryException) { continue; }
                if (png.Length <= MaxEncodedBytes - _bytes && HasRoom()
                    && ReferenceEquals(_inserted.GetValueOrDefault(item.Name), item.Image))
                {
                    _bytes += png.Length;
                    Prepared.AddOrUpdate(item.Image, new WeakReference<byte[]>(png));
                }
                if (_pending.Count > 0 && !dispatcher.HasShutdownStarted)
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            }
        }
        finally { _running = false; }
    }

    internal void KeepOnly(Func<string, bool> reachable)
    {
        foreach (var item in _inserted)
        {
            if (reachable(item.Key)) continue;
            _inserted.Remove(item.Key);
            if (Take(item.Value) is { } removed) _bytes -= removed.Length;
        }
    }

    internal void Clear()
    {
        _pending.Clear();
        KeepOnly(_ => false);
        _bytes = 0;
    }

    internal static byte[]? Take(BitmapSource bitmap)
    {
        if (!Prepared.TryGetValue(bitmap, out var prepared)) return null;
        Prepared.Remove(bitmap);
        return prepared.TryGetTarget(out var png) ? png : null;
    }
}
