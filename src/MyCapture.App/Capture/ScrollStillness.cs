using System.Threading;
using System.Windows.Threading;
using MyCapture.Core.Primitives;

namespace MyCapture.App.Capture;

/// <summary>Input always belongs to the dispatcher. Only thread-safe pixel sources opt into worker reads.</summary>
internal interface ILiveScrollSurface
{
    Dispatcher ScrollDispatcher { get; }
    ScrollPixelReader? ScrollPixels => null;

    /// <summary>Read a small top-down opaque BGRA rectangle into reusable storage.</summary>
    void CaptureScrollSample(RectD bounds, byte[] pixels, int stride);
}

/// <summary>
/// Watches a band across the middle of the view and tells when it has moved and stands still again.
/// Reading the screen takes a few milliseconds however small the part is, so one band spans the whole
/// width. What keeps moving beside the page, such as a video, does not hold the capture up.
/// </summary>
internal sealed class ScrollStillness
{
    private const int BytesPerPixel = 4;
    private const int ColumnPixels = 16;
    private const int MaxPixels = 512 * 1024;
    // Fewer columns than this are a blinking caret.
    private const int MinColumns = 3;

    private readonly ILiveScrollSurface _surface;
    private readonly RectD _band;
    private readonly int _stride;
    private readonly bool[] _changed;
    private byte[] _last;
    private byte[] _next;
    private int _changing;
    private int _most;
    private int _resting;

    internal static ScrollStillness? Create(ILiveScrollSurface surface, RectD region) =>
        region.Height >= 16 && region.Width is >= 8 and <= MaxPixels / 16 ? new(surface, region) : null;

    private ScrollStillness(ILiveScrollSurface surface, RectD region)
    {
        _surface = surface;
        int width = (int)region.Width, height = (int)region.Height;
        int rows = Math.Clamp(MaxPixels / width, 16, Math.Max(16, height * 3 / 5));
        _band = new RectD(region.Left, region.Top + (height - rows) / 2, width, rows);
        _stride = width * BytesPerPixel;
        _changed = new bool[(width + ColumnPixels - 1) / ColumnPixels];
        _last = new byte[_stride * rows];
        _next = new byte[_last.Length];
    }

    /// <summary>False once the screen could not be read this way. The full capture handles its own errors.</summary>
    internal bool Available { get; private set; } = true;

    /// <summary>Whether more has changed since <see cref="Start"/> than what already changed before it.</summary>
    internal bool Moved => _most > Math.Max(_resting, Math.Min(MinColumns, _changed.Length) - 1);

    /// <summary>Right before the wheel turns.</summary>
    internal async Task StartAsync(CancellationToken cancellation)
    {
        // What was still changing when the page stood still last time will go on doing so.
        _resting = _changing * 2 <= _most ? _changing : 0;
        _changing = _most = 0;
        if (Available) await ReadAsync(_next, cancellation);
    }

    /// <summary>Whether the view has moved and stood still since the last look.</summary>
    internal async Task<bool> LookAsync(CancellationToken cancellation)
    {
        (_last, _next) = (_next, _last);
        if (!Available || !await ReadAsync(_next, cancellation)) return false;
        _changing = CountChangedColumns();
        _most = Math.Max(_most, _changing);
        return Moved && _changing <= Math.Max(_most / 3, _resting);
    }

    private int CountChangedColumns()
    {
        Array.Clear(_changed);
        int count = 0;
        for (int start = 0; start < _next.Length && count < _changed.Length; start += _stride)
        {
            ReadOnlySpan<byte> before = _last.AsSpan(start, _stride), now = _next.AsSpan(start, _stride);
            if (before.SequenceEqual(now)) continue;
            for (int column = 0; column < _changed.Length; column++)
            {
                if (_changed[column]) continue;
                int left = column * ColumnPixels * BytesPerPixel, bytes = Math.Min(ColumnPixels * BytesPerPixel, _stride - left);
                if (before.Slice(left, bytes).SequenceEqual(now.Slice(left, bytes))) continue;
                _changed[column] = true;
                count++;
            }
        }

        return count;
    }

    private async Task<bool> ReadAsync(byte[] destination, CancellationToken cancellation)
    {
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (_surface.ScrollPixels is { } reader)
                await reader.ReadAsync(() =>
                {
                    _surface.CaptureScrollSample(_band, destination, _stride);
                    return true;
                }, cancellation);
            else _surface.CaptureScrollSample(_band, destination, _stride);
            cancellation.ThrowIfCancellationRequested();
            return true;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException or ScrollReadTimeoutException))
        {
            return Available = false;
        }
    }
}
