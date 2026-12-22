using MyCapture.App.Themes;
using MyCapture.Core.Capture;
using MyCapture.Core.Localization;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Display;

namespace MyCapture.App.Capture;

/// <summary>
/// The keyboard edits both selectors share, as arithmetic on a region in frozen-frame pixels. A result
/// stays inside the frame and at least two pixels on each side, the smallest region a selector confirms.
/// </summary>
internal static class SelectionEdits
{
    private const double MinimumSide = 2;

    /// <summary>
    /// Moves every side by <paramref name="step"/> pixels: outwards for a positive step, inwards for a
    /// negative one. A side at the edge of the frame stays there while the others go on. With a ratio locked
    /// the longer side takes the step and the other follows it, around the same centre.
    /// </summary>
    internal static RectD Inflate(RectD selection, double step, RectD frame, SelectionRatio ratio, bool evenSize)
    {
        RectD region = selection.ToPixelBounds();
        if (SelectionRatios.Terms(ratio) is not { } terms)
        {
            double x = Outwards(step, region.Width), y = Outwards(step, region.Height);
            double left = Math.Max(frame.Left, region.Left - x), top = Math.Max(frame.Top, region.Top - y);
            return new RectD(left, top,
                Math.Min(frame.Right, region.Right + x) - left, Math.Min(frame.Bottom, region.Bottom + y) - top);
        }

        RectD size = SelectionRatios.Resize(new RectD(frame.Left, frame.Top, region.Width, region.Height),
            terms.Width >= terms.Height, Math.Sign(step), 2 * Math.Abs(step), frame, ratio, evenSize);
        return size.Width < MinimumSide || size.Height < MinimumSide
            ? region
            : new RectD(Centred(region.Left, region.Width, size.Width), Centred(region.Top, region.Height, size.Height),
                size.Width, size.Height).ClampTo(frame);
    }

    private static double Outwards(double step, double side) =>
        step >= 0 ? step : -Math.Min(-step, Math.Max(0, Math.Floor((side - MinimumSide) / 2)));

    /// <summary>
    /// Where a side of a new length starts to keep its centre. Half a pixel goes one way for an odd length
    /// and the other way for an even one, so any number of presses never carries the region along.
    /// </summary>
    private static double Centred(double start, double length, double wanted)
    {
        double exact = start + ((length - wanted) / 2);
        return wanted % 2 == 0 ? Math.Floor(exact) : Math.Ceiling(exact);
    }

    /// <summary>
    /// The small region a key starts at the pointer: its top-left corner is the pointer's pixel, and the
    /// keys that resize a region move the other corner. At the right or bottom edge it steps back to fit.
    /// </summary>
    internal static RectD StartAt(PointD pointer, double step, RectD frame, SelectionRatio ratio, bool evenSize)
    {
        double side = Math.Max(MinimumSide, step);
        // The longer side of a locked ratio is less than twice the shorter one.
        double reach = ratio == SelectionRatio.Free ? side : side * 2;
        var corner = new PointD(
            Math.Clamp(Math.Floor(pointer.X), frame.Left, Math.Max(frame.Left, frame.Right - reach)),
            Math.Clamp(Math.Floor(pointer.Y), frame.Top, Math.Max(frame.Top, frame.Bottom - reach)));
        return SelectionRatios.FitDrag(corner, corner.Offset(side, side), frame, ratio, evenSize);
    }

    /// <summary>
    /// Whether a press at <paramref name="point"/> picks the placed <paramref name="region"/> up. The whole
    /// frame has nowhere to go, so a press on it starts a new region.
    /// </summary>
    internal static bool PicksUp(RectD region, PointD point, RectD frame) => region != frame
        && point.X >= region.Left && point.X < region.Right && point.Y >= region.Top && point.Y < region.Bottom;
}

/// <summary>
/// Steps through the regions captured earlier in this session, the latest first. They are read once, when
/// a key first asks for them, and fitted to the monitors of the selector that is open.
/// </summary>
internal sealed class RecentRegionSteps
{
    private IReadOnlyList<RectD>? _regions;
    private bool _recorded;
    private int _index;

    /// <param name="older">Towards earlier captures, else back towards the latest.</param>
    /// <param name="restart">Start from the latest: no region is on the screen to step from.</param>
    /// <returns>The region to place, in frame pixels, or null when none can be; and what to tell the user.</returns>
    internal (RectD? Region, string Message) Step(bool older, bool restart, Func<IReadOnlyList<RegionHistoryEntry>> read,
        IReadOnlyList<MonitorInfo> monitors, RectD desktop)
    {
        if (_regions is null)
        {
            IReadOnlyList<RegionHistoryEntry> entries = read();
            _recorded = entries.Count > 0;
            _regions = Fit(entries, monitors, desktop);
            restart = true;
        }
        if (_regions.Count == 0) return (null, UiText.Get(_recorded ? "Text_D5A4B6986227" : "CaptureRecent_None"));
        _index = restart ? 0 : Math.Clamp(_index + (older ? 1 : -1), 0, _regions.Count - 1);
        return (_regions[_index], UiText.Format("CaptureRecent_Position", _index + 1, _regions.Count));
    }

    private static RectD[] Fit(IReadOnlyList<RegionHistoryEntry> entries, IReadOnlyList<MonitorInfo> monitors, RectD desktop)
    {
        var frame = new RectD(0, 0, desktop.Width, desktop.Height);
        return entries.Select(entry => OverlayAdvancedCaptureEnvironment.ResolveRegion(entry, monitors, desktop))
            .OfType<RectD>()
            .Select(region => new RectD(region.Left - desktop.Left, region.Top - desktop.Top, region.Width, region.Height)
                .ClampTo(frame))
            .Where(region => region.Width >= 2 && region.Height >= 2)
            .Distinct().ToArray();
    }
}
