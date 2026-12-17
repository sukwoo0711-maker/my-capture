using System.Runtime.InteropServices;
using System.Windows.Threading;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;

namespace MyCapture.App.Capture;

/// <summary>Live captures use the owning dispatcher for input, sampling and frame acquisition.</summary>
internal interface ILiveScrollSurface
{
    Dispatcher ScrollDispatcher { get; }

    /// <summary>Read a small top-down opaque BGRA rectangle into reusable storage.</summary>
    void CaptureScrollSample(RectD bounds, byte[] pixels, int stride);
}

/// <summary>
/// Only an unambiguous vertical translation can shorten the settle delay. Locate the top
/// part of a narrow strip in the previous frame, then watch the whole strip down to the
/// newly exposed bottom rows. Ambiguous or blank content takes the normal path.
/// </summary>
internal sealed class ScrollRepaintProbe
{
    private const int MaxProbePixels = 16 * 1024;
    private readonly ILiveScrollSurface _surface;
    private readonly RectD _bounds;
    private readonly int _leftBytes;
    private readonly int _top;
    private readonly int _stride;
    private readonly int _height;
    private readonly int _anchorRows;
    private readonly byte[] _first;
    private readonly byte[] _next;

    // Avoid a long scan on unusually tall surfaces or a non-representative tiny sample.
    internal static ScrollRepaintProbe? Create(ILiveScrollSurface surface, RectD region) =>
        region.Height is >= 48 and <= 4096 && region.Width >= 8 ? new(surface, region) : null;

    private ScrollRepaintProbe(ILiveScrollSurface surface, RectD region)
    {
        _surface = surface;
        _top = (int)(region.Height * 0.4);
        _height = (int)region.Height - _top;
        _anchorRows = Math.Min(128, (int)region.Height / 6);
        int width = Math.Min((int)region.Width, Math.Min(96, MaxProbePixels / _height));
        int left = ((int)region.Width - width) / 2;
        _bounds = new RectD(region.Left + left, region.Top + _top, width, _height);
        _leftBytes = left * ScrollFrame.BytesPerPixel;
        _stride = width * ScrollFrame.BytesPerPixel;
        _first = new byte[_stride * _height];
        _next = new byte[_first.Length];
    }

    internal bool Available { get; private set; } = true;

    internal int ReadShift(ScrollFrame previous)
    {
        if (!Read(_first) || MatchesAt(previous, _top, _anchorRows)) return 0;

        int found = 0;
        for (int shift = 1; shift <= _height - _anchorRows; shift++)
        {
            if (!MatchesAt(previous, _top + shift, _anchorRows)) continue;
            if (found != 0) return 0;
            found = shift;
        }

        if (found == 0) return 0;
        // Virtualized lists can move their old rows first and paint the blank area later.
        ReadOnlySpan<uint> exposed = MemoryMarshal.Cast<byte, uint>(_first.AsSpan((_height - found) * _stride));
        return exposed.ContainsAnyExcept(exposed[0]) ? found : 0;
    }

    internal bool IsStill() => Read(_next) && _first.AsSpan().SequenceEqual(_next);

    private bool Read(byte[] destination)
    {
        try
        {
            _surface.CaptureScrollSample(_bounds, destination, _stride);
            return true;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            // Sampling is optional. The full capture has its own error handling.
            Available = false;
            return false;
        }
    }

    // The full grab may have raced another repaint after our last observation.
    internal bool Matches(ScrollFrame frame) => MatchesAt(frame, _top, _height);

    private bool MatchesAt(ScrollFrame frame, int top, int rows)
    {
        if (frame.Height - top < rows || frame.Stride - _leftBytes < _stride) return false;
        int offset = top * frame.Stride + _leftBytes;
        for (int row = 0; row < rows; row++, offset += frame.Stride)
        {
            if (!_first.AsSpan(row * _stride, _stride).SequenceEqual(frame.Pixels.AsSpan(offset, _stride)))
                return false;
        }

        return true;
    }
}
