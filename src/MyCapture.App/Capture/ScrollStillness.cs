using System.Threading;
using System.Windows.Threading;
using MyCapture.Core.Capture;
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
    private readonly int _offset;
    private readonly int _height;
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
        _height = height;
        _offset = (height - rows) / 2 * _stride;
        _changed = new bool[(width + ColumnPixels - 1) / ColumnPixels];
        _last = new byte[_stride * rows];
        _next = new byte[_last.Length];
    }

    /// <summary>False once the screen could not be read this way. The full capture handles its own errors.</summary>
    internal bool Available { get; private set; } = true;

    /// <summary>Whether more has changed since <see cref="StartAsync"/> than what already changed before it.</summary>
    internal bool Moved => _most > Math.Max(_resting, Math.Min(MinColumns, _changed.Length) - 1);

    internal bool CanConfirmWithFrame { get; private set; }

    internal bool Matches(ScrollFrame frame) =>
        frame.Width == _stride / BytesPerPixel && frame.Height == _height &&
        frame.Pixels.AsSpan(_offset, _next.Length).SequenceEqual(_next);

    // A full read matched the most recent sample exactly. It leaves _next current.
    internal void ConfirmStill() => _changing = 0;

    /// <summary>Right before the wheel turns.</summary>
    internal async Task StartAsync(CancellationToken cancellation, bool confirmed = false)
    {
        // When the still band and a subsequent, fresh full capture agree byte-for-byte, the
        // latter is already a second baseline. Never reuse a moving band or assume that HDR
        // correction, delayed paint or a change of pointer left its pixels alone.
        CanConfirmWithFrame = confirmed && _changing == 0;
        // What was still changing when the page stood still last time will go on doing so.
        _resting = _changing * 2 <= _most ? _changing : 0;
        _changing = _most = 0;
        if (Available && !CanConfirmWithFrame) await ReadAsync(_next, compare: false, cancellation);
    }

    /// <summary>Whether the view has moved and stood still since the last look.</summary>
    internal async Task<bool> LookAsync(CancellationToken cancellation)
    {
        (_last, _next) = (_next, _last);
        if (!Available) return false;
        _changing = await ReadAsync(_next, compare: true, cancellation);
        if (!Available) return false;
        if (_most != 0 && _changing != 0) CanConfirmWithFrame = false;
        _most = Math.Max(_most, _changing);
        return Moved && _changing <= Math.Max(_most / 3, _resting);
    }

    private int CountChangedColumns()
    {
        if (_last.AsSpan().SequenceEqual(_next)) return 0;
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

    private async Task<int> ReadAsync(byte[] destination, bool compare, CancellationToken cancellation)
    {
        int Read()
        {
            _surface.CaptureScrollSample(_band, destination, _stride);
            cancellation.ThrowIfCancellationRequested();
            return compare ? CountChangedColumns() : 0;
        }

        try
        {
            cancellation.ThrowIfCancellationRequested();
            // Compare on the same worker as the copy. Only the dispatcher updates the motion state.
            int changed = _surface.ScrollPixels is { } reader ? await reader.ReadAsync(Read, cancellation) : Read();
            cancellation.ThrowIfCancellationRequested();
            return changed;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException or ScrollReadTimeoutException))
        {
            Available = false;
            return 0;
        }
    }
}
