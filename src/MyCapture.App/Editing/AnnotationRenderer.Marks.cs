using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;

namespace MyCapture.App.Editing;

/// <summary>The marks of the current look (<see cref="AnnotationLook.Current"/>); see <see cref="MarkInk"/>.</summary>
internal sealed partial class AnnotationRenderer
{
    /// <summary>
    /// The strength of a step number's shadow, and of an outline's, which has no ring to set off.
    /// </summary>
    private const double StepShadow = 0.9, OutlineShadow = 0.8;

    private static readonly Brush DiscShadow = CreateDiscShadow();

    private static ColorRgba ShadowInk(double opacity, byte alpha) =>
        new((byte)Math.Round(opacity * alpha), 0, 0, 0);

    /// <summary>The unit an outline's or an arrow's shadow and ring are measured in: a third of its stroke.</summary>
    private static double StrokeUnit(double thickness) => thickness / 3;

    /// <summary>Whether <paramref name="shape"/> is an open outline: a filled one covers what it lies on, and stays plain.</summary>
    private static bool HasOutlineShadow(ShapeAnnotation shape) =>
        shape is { HasCurrentLook: true, HasFill: false, StrokeThickness: > 0, Stroke.A: > 0 };

    /// <summary>
    /// <paramref name="dashes"/>, in strokes of <paramref name="thickness"/>, for a pen that is wider by
    /// <paramref name="spread"/>: the same rhythm, with each dash longer by the spread. A round cap
    /// already grows with the pen.
    /// </summary>
    private static DashStyle Spread(DashStyle dashes, double thickness, double spread, bool roundCaps)
    {
        if (spread == 0) return dashes;
        double pen = thickness + spread, grow = roundCaps ? 0 : spread;
        var wide = new DashStyle(
            dashes.Dashes.Select((length, index) => Math.Max(0, (length * thickness) + (index % 2 == 0 ? grow : -grow)) / pen),
            ((dashes.Offset * thickness) + (grow / 2)) / pen);
        wide.Freeze();
        return wide;
    }

    /// <summary>The shadow of a rectangle's or an ellipse's outline, dash by dash like the outline itself.</summary>
    private void DrawOutlineShadow(DrawingContext dc, ShapeAnnotation shape, Rect bounds, double corner)
    {
        double thickness = shape.EffectiveStrokeThickness, unit = StrokeUnit(thickness);
        bounds.Offset(0, MarkShadow.Drop * unit);
        foreach (MarkShadow.Step step in MarkShadow.StepsFor(unit))
        {
            Pen pen = StrokePen(ShadowInk(step.Opacity * OutlineShadow, shape.Stroke.A), thickness, shape.StrokeStyle, 2 * step.Reach * unit);
            if (shape is EllipseAnnotation)
                dc.DrawEllipse(null, pen, new Point(bounds.Left + (bounds.Width / 2), bounds.Top + (bounds.Height / 2)), bounds.Width / 2, bounds.Height / 2);
            else dc.DrawRoundedRectangle(null, pen, bounds, corner, corner);
        }
    }

    /// <summary>The shadow of a line without heads: one shape, so it does not darken where segments meet.</summary>
    private void DrawLineShadow(DrawingContext dc, PolylineAnnotation line)
    {
        double thickness = line.StrokeThickness, unit = StrokeUnit(thickness);
        Geometry path = CacheFor<ArrowCache>(line).Path(line, MarkShadow.Drop * unit);
        foreach (MarkShadow.Step step in MarkShadow.StepsFor(unit))
            dc.DrawGeometry(null, StrokePen(ShadowInk(step.Opacity * OutlineShadow, line.Stroke.A), thickness + (2 * step.Reach * unit)), path);
    }

    /// <summary>An arrow: its shadow from the outside in, its ring and its colour, each a filled shape.</summary>
    private void DrawArrow(DrawingContext dc, PolylineAnnotation arrow)
    {
        ArrowCache cache = CacheFor<ArrowCache>(arrow);
        Geometry[] layers = cache.Layers(arrow);
        if (layers.Length == 0) return;
        ReadOnlySpan<MarkShadow.Step> steps = MarkShadow.StepsFor(StrokeUnit(arrow.StrokeThickness));
        dc.PushTransform(cache.At(arrow.Points[0]));
        for (int i = 0; i < steps.Length; i++) dc.DrawGeometry(BrushOf(ShadowInk(steps[i].Opacity, arrow.Stroke.A)), null, layers[i]);
        dc.DrawGeometry(BrushOf(MarkInk.RingOf(arrow.Stroke)), null, layers[^2]);
        dc.DrawGeometry(BrushOf(arrow.Stroke), null, layers[^1]);
        dc.Pop();
    }

    /// <summary>
    /// The shapes an arrow of the current look is painted with, relative to its first point: one for
    /// each step of its shadow, its ring, and the arrow itself. Empty for an arrow without length.
    /// </summary>
    /// <remarks>
    /// Filled, a grown outline costs the composition thread a quarter of the same outline stroked with
    /// a wide pen, which is widened anew on every frame (30 arrows, 2026-12-23: 1.0 ms against 4.9 ms).
    /// </remarks>
    private static Geometry[] BuildArrow(PolylineAnnotation line)
    {
        ArrowShape shape = ArrowShape.Of(line);
        // A straight arrow is an outline of its own. Only a bent one needs WPF to find its outline,
        // which takes 0.2 ms for each shape.
        Geometry? figure = shape.Bend.Count < 2 ? null : BentFigure(shape);
        if (figure is null && shape.Outlines.Count == 0) return [];
        PointD origin = line.Points[0];
        double unit = StrokeUnit(line.StrokeThickness), ring = shape.Soft + (2.6 * unit);
        ReadOnlySpan<MarkShadow.Step> steps = MarkShadow.StepsFor(unit);
        var layers = new Geometry[steps.Length + 2];
        for (int i = 0; i < steps.Length; i++) layers[i] = Grown(ring + (2 * steps[i].Reach * unit), MarkShadow.Drop * unit);
        layers[^2] = Grown(ring, 0);
        layers[^1] = Grown(shape.Soft, 0);
        return layers;

        Geometry Grown(double pen, double drop) => figure is null ? Straight(pen / 2, drop) : Compact(Geometry.Combine(
            figure,
            figure.GetWidenedPathGeometry(new Pen(Brushes.Black, pen) { LineJoin = PenLineJoin.Round }, OutlineTolerance, ToleranceType.Absolute),
            GeometryCombineMode.Union,
            new TranslateTransform(-origin.X, drop - origin.Y),
            OutlineTolerance,
            ToleranceType.Absolute));

        StreamGeometry Straight(double reach, double drop)
        {
            var geometry = new StreamGeometry { FillRule = FillRule.Nonzero };
            using (StreamGeometryContext context = geometry.Open())
            {
                foreach (PointD[] outline in shape.Outlines)
                    Grow(context, outline, reach, new Vector(-origin.X, drop - origin.Y));
            }

            return Frozen(geometry);
        }
    }

    /// <summary>
    /// Adds everything within <paramref name="reach"/> of a simple polygon, in figures that turn the same
    /// way as the polygon does, so that they fill together whatever they overlap.
    /// </summary>
    private static void Grow(StreamGeometryContext context, PointD[] polygon, double reach, Vector offset)
    {
        double area = 0;
        for (int i = 0; i < polygon.Length; i++)
        {
            PointD a = polygon[i], b = polygon[(i + 1) % polygon.Length];
            area += (a.X * b.Y) - (b.X * a.Y);
        }

        // From an edge's direction to the normal that points away from the polygon.
        double outwards = area < 0 ? -1 : 1;
        SweepDirection round = area < 0 ? SweepDirection.Counterclockwise : SweepDirection.Clockwise;
        var size = new Size(reach, reach);
        List<Vector>? hollows = null;
        Vector into = Edge(polygon.Length - 1);
        context.BeginFigure((Point)(Corner(0) + (reach * Away(into))), isFilled: true, isClosed: true);
        for (int i = 0; i < polygon.Length; i++)
        {
            Vector corner = Corner(i), from = Edge(i);
            if (i > 0) context.LineTo((Point)(corner + (reach * Away(into))), isStroked: true, isSmoothJoin: false);
            var next = (Point)(corner + (reach * Away(from)));
            if (Vector.CrossProduct(into, from) * outwards >= 0)
            {
                context.ArcTo(next, size, 0, isLargeArc: false, round, isStroked: true, isSmoothJoin: false);
            }
            else
            {
                // Inside a hollow corner the grown edges cross. By way of the corner itself, what they
                // enclose there turns the right way too.
                context.LineTo((Point)corner, isStroked: true, isSmoothJoin: false);
                context.LineTo(next, isStroked: true, isSmoothJoin: false);
                if (Math.Min(into.Length, from.Length) < reach) (hollows ??= []).Add(corner);
            }

            into = from;
        }

        if (hollows is null) return;
        // An edge that ends before the reach of its hollow corner does leaves some of that uncovered.
        foreach (Vector hollow in hollows)
        {
            Point left = (Point)(hollow - new Vector(reach, 0)), right = (Point)(hollow + new Vector(reach, 0));
            context.BeginFigure(left, isFilled: true, isClosed: true);
            context.ArcTo(right, size, 0, isLargeArc: false, round, isStroked: true, isSmoothJoin: false);
            context.ArcTo(left, size, 0, isLargeArc: false, round, isStroked: true, isSmoothJoin: false);
        }

        Vector Corner(int i) => new Vector(polygon[i].X, polygon[i].Y) + offset;

        Vector Edge(int i) => ToPoint(polygon[(i + 1) % polygon.Length]) - ToPoint(polygon[i]);

        Vector Away(Vector edge) => new Vector(edge.Y, -edge.X) * (outwards / edge.Length);
    }

    /// <summary>How far the edge of a grown outline may stray from the true curve, in image pixels.</summary>
    private const double OutlineTolerance = 0.05;

    /// <summary>
    /// A bent arrow as one figure, its shaft widened to an outline of its own, so that growing the figure
    /// gives one even ring.
    /// </summary>
    private static PathGeometry BentFigure(ArrowShape shape)
    {
        Geometry outlines = Closed(shape.Outlines);
        var centre = new StreamGeometry();
        using (StreamGeometryContext context = centre.Open())
        {
            context.BeginFigure(ToPoint(shape.Bend[0]), isFilled: false, isClosed: false);
            for (int i = 1; i < shape.Bend.Count; i++) context.LineTo(ToPoint(shape.Bend[i]), isStroked: true, isSmoothJoin: false);
        }

        var pen = new Pen(Brushes.Black, shape.BendWidth) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        Geometry shaft = centre.GetWidenedPathGeometry(pen, OutlineTolerance, ToleranceType.Absolute);
        return (outlines.IsEmpty() ? shaft
                : Geometry.Combine(shaft, outlines, GeometryCombineMode.Union, null, OutlineTolerance, ToleranceType.Absolute))
            .GetOutlinedPathGeometry(OutlineTolerance, ToleranceType.Absolute);
    }

    private static StreamGeometry Closed(IReadOnlyList<PointD[]> outlines)
    {
        var geometry = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (StreamGeometryContext context = geometry.Open())
        {
            foreach (PointD[] outline in outlines)
            {
                context.BeginFigure(ToPoint(outline[0]), isFilled: true, isClosed: true);
                for (int i = 1; i < outline.Length; i++) context.LineTo(ToPoint(outline[i]), isStroked: true, isSmoothJoin: false);
            }
        }

        return Frozen(geometry);
    }

    /// <summary>
    /// <paramref name="path"/> as a stream, which fills the same pixels in half the time
    /// (30 arrows of five shapes, 2026-12-23: 1.0 ms against 2.0 ms).
    /// </summary>
    private static Geometry Compact(PathGeometry path)
    {
        var geometry = new StreamGeometry { FillRule = path.FillRule };
        using (StreamGeometryContext context = geometry.Open())
        {
            foreach (PathFigure figure in path.Figures)
            {
                context.BeginFigure(figure.StartPoint, isFilled: true, isClosed: true);
                foreach (PathSegment segment in figure.Segments)
                {
                    switch (segment)
                    {
                        case LineSegment line: context.LineTo(line.Point, isStroked: true, isSmoothJoin: false); break;
                        case PolyLineSegment lines: context.PolyLineTo(lines.Points, isStroked: true, isSmoothJoin: false); break;
                        case BezierSegment curve: context.BezierTo(curve.Point1, curve.Point2, curve.Point3, isStroked: true, isSmoothJoin: false); break;
                        case PolyBezierSegment curves: context.PolyBezierTo(curves.Points, isStroked: true, isSmoothJoin: false); break;
                        // Outlining gives lines and cubic curves only.
                        default: return Frozen(path);
                    }
                }
            }
        }

        return Frozen(geometry);
    }

    /// <summary>
    /// A step number's disc: its shadow, its ring and its colour. The number stays clear on top of a
    /// highlighter stroke, as captions and outlines do: it marks a place, and ink across it would read
    /// as part of the number.
    /// </summary>
    private void DrawStepDisc(DrawingContext dc, TextAnnotation step, Rect box)
    {
        double size = Math.Min(box.Width, box.Height);
        double ring = MarkInk.StepRing(size), unit = MarkInk.StepUnit(size), radius = MarkInk.StepRadius(size);
        var centre = new Point(box.Left + (box.Width / 2), box.Top + (box.Height / 2));
        double reach = radius + ring + (MarkShadow.Reach * unit);
        bool translucent = step.Background.A < 255;
        if (translucent) dc.PushOpacity(step.Background.A / 255.0);
        dc.DrawEllipse(DiscShadow, null, new Point(centre.X, centre.Y + (MarkShadow.Drop * unit)), reach, reach);
        if (translucent) dc.Pop();
        dc.DrawEllipse(BrushOf(MarkInk.RingOf(step.Background)), null, centre, radius + ring, radius + ring);
        dc.DrawEllipse(BrushOf(step.Background), null, centre, radius, radius);
    }

    /// <summary>
    /// The shadow of any step number: the ring's edge lies at the same share of the disc at every size
    /// (see <see cref="MarkInk.StepRadius"/>), and the shadow falls off from there.
    /// </summary>
    private static Brush CreateDiscShadow()
    {
        const int stops = 10;
        double edge = MarkInk.StepRadius(34) + MarkInk.StepRing(34), rim = edge + MarkShadow.Reach;
        var falling = new GradientStopCollection(stops + 1);
        for (int i = 0; i <= stops; i++)
        {
            double away = MarkShadow.Reach * i / stops;
            falling.Add(new GradientStop(ShadowInk(MarkShadow.OpacityAt(away) * StepShadow, 255).ToColor(), (edge + away) / rim));
        }

        return Frozen(new RadialGradientBrush(falling));
    }

    /// <summary>A caption's plate: the chosen colour around the text, grown to a text that does not fit its box.</summary>
    private void DrawPlate(DrawingContext dc, TextAnnotation text, FormattedText formatted, LiveCaptionScroll? scroll)
    {
        Rect plate = ToRect(text.PlateBox);
        plate.Width = Math.Max(plate.Width, formatted.WidthIncludingTrailingWhitespace + (2 * TextAnnotation.PlateMarginX * text.FontSize));
        plate.Height = Math.Max(plate.Height, formatted.Height + (2 * TextAnnotation.PlateMarginY * text.FontSize));
        double corner = Math.Min(MarkInk.PlateCorner * text.FontSize, plate.Height / 2);
        dc.DrawRoundedRectangle(BrushOf(text.Foreground), null, plate, corner, corner);
        InkPlate(dc, text, plate, corner, text.Foreground, scroll);
    }

    /// <summary>A caption's shadow and ring, under its glyphs, along the outline cached for them.</summary>
    /// <param name="typed">Whether the caption is being typed, and laid out anew at every keystroke.</param>
    /// <param name="moving">Whether the caption may be following the pointer, and laid out anew at every step.</param>
    private void DrawTextRing(DrawingContext dc, TextAnnotation text, TextCache cache, Geometry outline, bool typed, bool moving)
    {
        if (cache.Key.Text.Length <= (typed ? CaptionShadow.LiveLengthLimit : CaptionShadow.LengthLimit)
            && cache.Shadow.Of(text, cache.Formatted!, cache.Glyphs ??= RecordGlyphs(cache.Formatted!, cache.Origin), cache.Origin, moving) is { } shadow)
        {
            Rect place = shadow.Place;
            place.Offset(cache.Origin.X, cache.Origin.Y + (MarkShadow.Drop * text.FontSize * MarkInk.TextUnit));
            dc.DrawImage(shadow.Picture, place);
        }

        dc.DrawGeometry(null, OutlinePen(MarkInk.RingOf(text.Foreground), text.FontSize * MarkInk.TextRing), outline);
    }

    /// <summary>
    /// A caption's shadow (see <see cref="CaptionShadow"/>), kept for as long as its glyphs stand together
    /// the same way: wherever the caption is, in any colour, in a box of any width that leaves its lines alone.
    /// </summary>
    private sealed class ShadowCache
    {
        private DrawingGroup? _glyphs;
        private Point _origin;
        private double _size;
        private byte _alpha;
        private (BitmapSource Picture, Rect Place)? _shadow;

        /// <summary>The shadow, and where it lies in the caption's layout.</summary>
        /// <param name="glyphs">The caption's glyphs, recorded at <paramref name="origin"/>.</param>
        /// <param name="moving">
        /// Whether the caption may be changing size under the pointer. Meanwhile the shadow it had is
        /// scaled with it, up to twice or half its size: at every step a new size would cost several
        /// times what the caption itself does.
        /// </param>
        internal (BitmapSource Picture, Rect Place)? Of(TextAnnotation text, FormattedText formatted, DrawingGroup glyphs, Point origin, bool moving)
        {
            double scale = text.FontSize / _size;
            if (_glyphs is null || _alpha != text.Foreground.A || !(scale == 1 || (moving && scale is > 0.5 and < 2))
                || !GlyphOutlines.AreAlike(_glyphs, _origin, glyphs, origin, scale))
            {
                if (moving && _glyphs is not null && text.Text.Length > CaptionShadow.LiveLengthLimit) return null;
                // The runs know their extents; the outline would have to be measured glyph by glyph.
                Rect ink = glyphs.Bounds;
                if (!ink.IsEmpty) ink.Offset(-origin.X, -origin.Y);
                (_size, _alpha, scale) = (text.FontSize, text.Foreground.A, 1);
                _shadow = CaptionShadow.Of(formatted, ink, _size * MarkInk.TextUnit, _alpha);
            }

            if (scale == 1) (_glyphs, _origin) = (glyphs, origin);
            if (_shadow is not { } shadow) return null;
            shadow.Place.Scale(scale, scale);
            return shadow;
        }
    }

    private sealed class ArrowCache : ItemCache
    {
        internal ArrowHead Start;
        internal ArrowHead End;

        private PointD[] _points = [];
        private (double Thickness, bool AtStart, bool AtEnd, double HeadFactor)? _shape;
        private Geometry[] _layers = [];
        private Geometry? _path;
        private double _pathDrop;
        private TranslateTransform? _place;

        /// <summary>The shapes of an arrow of the current look, rebuilt when its form changes but not when it moves.</summary>
        internal Geometry[] Layers(PolylineAnnotation line)
        {
            var shape = (line.StrokeThickness, line.HeadAtStart, line.HeadAtEnd, line.HeadSizeFactor);
            if (_shape != shape || !HasFormOf(line.Points))
            {
                _shape = shape;
                _points = [.. line.Points];
                _path = null;
                _layers = BuildArrow(line);
            }

            return _layers;
        }

        internal TranslateTransform At(PointD origin)
        {
            if (_place is null || !_place.X.Equals(origin.X) || !_place.Y.Equals(origin.Y))
                _place = Frozen(new TranslateTransform(origin.X, origin.Y));
            return _place;
        }

        /// <summary>A line's path, <paramref name="drop"/> pixels lower, for its shadow.</summary>
        internal Geometry Path(PolylineAnnotation line, double drop)
        {
            if (_path is null || !_pathDrop.Equals(drop) || !CollectionsMarshal.AsSpan(line.Points).SequenceEqual(_points))
            {
                var path = new StreamGeometry();
                using (StreamGeometryContext context = path.Open())
                {
                    context.BeginFigure(new Point(line.Points[0].X, line.Points[0].Y + drop), isFilled: false, isClosed: false);
                    for (int i = 1; i < line.Points.Count; i++)
                        context.LineTo(new Point(line.Points[i].X, line.Points[i].Y + drop), isStroked: true, isSmoothJoin: false);
                }

                _points = [.. line.Points];
                _shape = null;
                _pathDrop = drop;
                _path = Frozen(path);
            }

            return _path;
        }

        /// <summary>Whether <paramref name="points"/> are the cached ones, moved as a whole or not at all.</summary>
        private bool HasFormOf(List<PointD> points)
        {
            // Moving adds the same distance to every point, which leaves rounding errors far below this.
            const double same = 1e-7;
            if (points.Count != _points.Length) return false;
            for (int i = 1; i < _points.Length; i++)
            {
                if (Math.Abs(points[i].X - points[0].X - (_points[i].X - _points[0].X)) > same
                    || Math.Abs(points[i].Y - points[0].Y - (_points[i].Y - _points[0].Y)) > same) return false;
            }

            return true;
        }
    }
}
