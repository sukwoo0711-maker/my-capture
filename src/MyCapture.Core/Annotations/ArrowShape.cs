using MyCapture.Core.Primitives;

namespace MyCapture.Core.Annotations;

/// <summary>
/// What an arrow in the current look covers, in image pixels: the outlines to fill, and the width of
/// the round-joined pen drawn along them that softens their corners. Drawing and hit testing share it.
/// </summary>
/// <remarks>
/// <para>
/// A two-point arrow with one head is a single outline that widens from the tail to the head, so the
/// direction reads before the head does. With a head at both ends, or a bend, the shaft keeps one
/// width. A bent shaft is given as its centre line (<see cref="Bend"/>) next to the outlines of its
/// heads.
/// </para>
/// <para>
/// All sizes follow the stroke width. An arrow too short for a full head shrinks as a whole, so it
/// keeps its proportions down to nothing instead of turning into a wide, flat triangle.
/// </para>
/// </remarks>
public sealed class ArrowShape
{
    /// <summary>The head's length and width, and where the shaft meets it, for a stroke width of one.</summary>
    private const double HeadLength = 5, HeadWidth = 4.8, Neck = 0.82;

    /// <summary>The shaft's width at the head and at the tail, and of a shaft that does not taper.</summary>
    private const double NeckWidth = 1.5, TailWidth = 0.6, EvenWidth = 1;

    private const double Softness = 0.5;

    /// <summary>The most of its segment a head takes, so some shaft always shows.</summary>
    private const double HeadShare = 0.9;

    private ArrowShape(IReadOnlyList<PointD[]> outlines, IReadOnlyList<PointD[]> heads, double soft,
        IReadOnlyList<PointD> bend, double bendWidth) =>
        (Outlines, Heads, Soft, Bend, BendWidth) = (outlines, heads, soft, bend, bendWidth);

    /// <summary>Closed outlines, filled together. Empty for an arrow without length.</summary>
    public IReadOnlyList<PointD[]> Outlines { get; }

    /// <summary>The closed outlines of the heads alone, without the shaft.</summary>
    public IReadOnlyList<PointD[]> Heads { get; }

    /// <summary>The width of the pen drawn along the outlines; half of it lies outside them.</summary>
    public double Soft { get; }

    /// <summary>The centre line of a shaft with bends, round at its ends and joins; empty for a straight arrow.</summary>
    public IReadOnlyList<PointD> Bend { get; }

    /// <summary>The width of <see cref="Bend"/>, without the pen of <see cref="Soft"/>.</summary>
    public double BendWidth { get; }

    public static ArrowShape Of(PolylineAnnotation line)
    {
        ArgumentNullException.ThrowIfNull(line);
        IReadOnlyList<PointD> points = line.Points;
        double t = line.StrokeThickness;
        double head = t * HeadLength * HeadScale(line);
        return points.Count == 2
            ? Straight(points[0], points[1], line.HeadAtStart, line.HeadAtEnd, t, head)
            : Bent(points, line.HeadAtStart, line.HeadAtEnd, t, head);
    }

    /// <summary>The farthest <paramref name="line"/>'s arrow reaches from its centre line.</summary>
    public static double Reach(PolylineAnnotation line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return line.StrokeThickness * ((Math.Max(HeadWidth * HeadScale(line), NeckWidth) + Softness) / 2);
    }

    /// <summary>The factor that scales the head of the classic look scales this one alike.</summary>
    private static double HeadScale(PolylineAnnotation line) => Math.Max(0, line.HeadSizeFactor) / 4;

    private static ArrowShape Straight(PointD start, PointD end, bool atStart, bool atEnd, double t, double head)
    {
        double length = start.DistanceTo(end);
        // Any shorter, and the corners of the outline would fall together.
        if (!(length > 0.001) || !(head > 0)) return new([], [], 0, [], 0);
        bool both = atStart && atEnd;
        double drawn = Math.Min(head, length * HeadShare / (both ? 2 : 1));
        double scale = drawn / head;
        (PointD tail, PointD tip) = atEnd ? (start, end) : (end, start);
        double ux = (tip.X - tail.X) / length, uy = (tip.Y - tail.Y) / length;

        // A point `along` the way from the tail to the tip, `aside` to its left.
        PointD At(double along, double aside) => new(
            tail.X + (ux * along) - (uy * aside), tail.Y + (uy * along) + (ux * aside));

        double wing = drawn * HeadWidth / HeadLength / 2, neck = drawn * Neck;
        double shaft = t * scale * (both ? EvenWidth : NeckWidth) / 2;
        PointD[] front = [tip, At(length - drawn, wing), At(length - neck, shaft), At(length - neck, -shaft), At(length - drawn, -wing)];
        if (both)
        {
            PointD[] back = [tail, At(drawn, -wing), At(neck, -shaft), At(neck, shaft), At(drawn, wing)];
            PointD[] whole = [front[0], front[1], front[2], back[3], back[4], back[0], back[1], back[2], front[3], front[4]];
            return new([whole], [front, back], t * scale * Softness, [], 0);
        }

        double radius = t * scale * TailWidth / 2;
        int steps = Math.Clamp((int)Math.Ceiling(3 * Math.Sqrt(radius)), 4, 16);
        var outline = new PointD[front.Length + steps + 1];
        front.AsSpan(0, 3).CopyTo(outline);
        for (int i = 0; i <= steps; i++)
        {
            double angle = Math.PI * ((double)i / steps);
            outline[3 + i] = At(-radius * Math.Sin(angle), radius * Math.Cos(angle));
        }

        front.AsSpan(3).CopyTo(outline.AsSpan(4 + steps));
        return new([outline], [front], t * scale * Softness, [], 0);
    }

    private static ArrowShape Bent(IReadOnlyList<PointD> points, bool atStart, bool atEnd, double t, double head)
    {
        var heads = new List<PointD[]>(2);
        PointD[] centre = [.. points];
        if (centre.Length < 2) return new([], [], 0, [], 0);
        if (atEnd && Head(points[^2], points[^1], head) is { } end)
        {
            heads.Add(end.Outline);
            centre[^1] = end.Neck;
        }

        if (atStart && Head(points[1], points[0], head) is { } start)
        {
            heads.Add(start.Outline);
            centre[0] = start.Neck;
        }

        return new(heads, heads, t * Softness, centre, t * EvenWidth);
    }

    /// <summary>A bent arrow's head and where its shaft ends inside it; <see langword="null"/> without a direction.</summary>
    private static (PointD[] Outline, PointD Neck)? Head(PointD from, PointD tip, double head)
    {
        double length = from.DistanceTo(tip);
        if (!(length > 0) || !(head > 0)) return null;
        double drawn = Math.Min(head, length * HeadShare);
        double ux = (tip.X - from.X) / length, uy = (tip.Y - from.Y) / length;
        PointD At(double back, double aside) => new(tip.X - (ux * back) - (uy * aside), tip.Y - (uy * back) + (ux * aside));
        double wing = drawn * HeadWidth / HeadLength / 2, neck = drawn * Neck;
        return ([tip, At(drawn, wing), At(neck, 0), At(drawn, -wing)], At(neck * 0.95, 0));
    }

    /// <summary>Distance from <paramref name="point"/> to the arrow, without its ring and shadow; zero on it.</summary>
    public double DistanceTo(PointD point)
    {
        double best = Bend.Count < 2 ? double.PositiveInfinity
            : GeometryMath.DistanceToPolyline(point, Bend) - (BendWidth / 2);
        foreach (PointD[] outline in Outlines)
        {
            if (GeometryMath.IsInsidePolygon(point, outline)) return 0;
            for (int i = 0; i < outline.Length; i++)
                best = Math.Min(best, GeometryMath.DistanceToSegment(point, outline[i], outline[(i + 1) % outline.Length]));
        }

        return Math.Max(0, best - (Soft / 2));
    }
}
