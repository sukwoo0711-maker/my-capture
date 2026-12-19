using MyCapture.Core.Primitives;

namespace MyCapture.App.Capture;

/// <summary>Trim by distance so a key repeat has the same effect at any pointer report rate.</summary>
internal readonly record struct FreeformRewind(int Keep, PointD End, RectD Removed)
{
    internal static FreeformRewind Measure(ReadOnlySpan<PointD> points)
    {
        double remaining = 24;
        PointD end = points[^1];
        double x = end.X, y = end.Y, right = x, bottom = y;
        int keep = points.Length;
        while (keep > 1 && remaining > 0)
        {
            PointD previous = points[--keep - 1];
            double length = previous.DistanceTo(end);
            end = length <= remaining ? previous :
                end.Offset((previous.X - end.X) * remaining / length, (previous.Y - end.Y) * remaining / length);
            x = Math.Min(x, end.X);
            y = Math.Min(y, end.Y);
            right = Math.Max(right, end.X);
            bottom = Math.Max(bottom, end.Y);
            remaining -= length;
        }
        return new(keep, end, new RectD(x, y, right - x, bottom - y));
    }

    internal void Apply(List<PointD> points)
    {
        points.RemoveRange(Keep, points.Count - Keep);
        if (points[^1] != End) points.Add(End);
    }

    internal static RectD Bounds(ReadOnlySpan<PointD> points)
    {
        double x = points[0].X, y = points[0].Y, right = x, bottom = y;
        foreach (var point in points)
        {
            x = Math.Min(x, point.X);
            y = Math.Min(y, point.Y);
            right = Math.Max(right, point.X);
            bottom = Math.Max(bottom, point.Y);
        }
        return new RectD(x, y, right - x, bottom - y);
    }

    // A release over the erased tail must not draw it back. Test the entire motion segment
    // against the marker so a fast diagonal that skips its centre can still resume the pen.
    internal static bool TryResume(ref PointD? cursor, PointD end, ref PointD point)
    {
        if (cursor is not { } previous) return true;
        // A short erased tail can already be inside the marker. Ignore release
        // jitter there until the user actually draws out of the circle.
        if (previous.DistanceTo(end) <= 6 && point.DistanceTo(end) <= 6)
        {
            cursor = point;
            return false;
        }
        double dx = point.X - previous.X, dy = point.Y - previous.Y;
        double lengthSquared = dx * dx + dy * dy;
        double t = lengthSquared == 0 ? 1 :
            Math.Clamp(((end.X - previous.X) * dx + (end.Y - previous.Y) * dy) / lengthSquared, 0, 1);
        if (previous.Offset(t * dx, t * dy).DistanceTo(end) > 6)
        {
            cursor = point;
            return false;
        }
        cursor = null;
        if (t == 1) point = end;
        return true;
    }
}
