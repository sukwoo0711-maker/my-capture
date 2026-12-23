using System.Windows;
using System.Windows.Media;
using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;

namespace MyCapture.App.Editing;

internal enum PointerAction
{
    None, Create, Move, Resize, Marquee, ToggleSelection, PenDraw, AddStepNumber, Text, Image,

    /// <summary>The eraser removes <see cref="PointerIntent.Target"/>, or nothing when it is null.</summary>
    Erase,
}

/// <summary>The same decision drives hover feedback and the next pointer press.</summary>
internal readonly record struct PointerIntent(
    PointerAction Action,
    AnnotationItem? Target = null,
    ResizeHandle Handle = ResizeHandle.None,
    EditorCursorKind Cursor = EditorCursorKind.Arrow);

internal readonly record struct SelectionHandle(ResizeHandle Handle, PointD Position);

internal static class PointerIntentGeometry
{
    internal const double BodyToleranceDip = 6;
    internal const double HandleToleranceDip = 8;
    internal const double MinimumFrameDip = 24;

    // A handle reaches about four and a half DIP from its centre. Six is the smallest whole offset
    // that keeps it a device pixel clear of the annotation's paint at every display scale.
    internal const double FrameOffsetDip = 6;

    /// <summary>
    /// The frame around a selected annotation, on which its handles lie. It stays outside all that
    /// the annotation paints: what was just drawn is seen whole while it can still be adjusted.
    /// </summary>
    internal static RectD SelectionFrame(AnnotationItem item, double dipPerPixel)
    {
        double scale = double.IsFinite(dipPerPixel) && dipPerPixel > 0 ? dipPerPixel : 1;
        RectD bounds = PaintedBounds(item).Inflate(FrameOffsetDip / scale);
        // Leave an eight-DIP move area between the eight-DIP handle hit areas.
        double width = Math.Max(bounds.Width, MinimumFrameDip / scale);
        double height = Math.Max(bounds.Height, MinimumFrameDip / scale);
        return new RectD(bounds.Center.X - width / 2, bounds.Center.Y - height / 2, width, height);
    }

    /// <summary>
    /// The area an annotation paints, in image pixels, without its soft shadow. A caption counts its
    /// glyphs and an arrow its heads, both of which reach outside the stored geometry.
    /// </summary>
    internal static RectD PaintedBounds(AnnotationItem item)
    {
        if (item is TextAnnotation { IsStepNumber: false } caption) return TextAnnotationLayout.InkBounds(caption);
        RectD bounds = StrokedBounds(item);
        if (item is not PolylineAnnotation line) return bounds;
        foreach (Geometry head in AnnotationRenderer.ArrowHeads(line))
        {
            Rect area = head.Bounds;
            if (!area.IsEmpty) bounds = Union(bounds, new RectD(area.X, area.Y, area.Width, area.Height));
        }

        return bounds;
    }

    /// <summary>
    /// The stored bounds of <paramref name="item"/> with the outer half of its stroke. Unlike
    /// <see cref="PaintedBounds"/> it measures nothing, so it suits a frame around many items.
    /// </summary>
    internal static RectD StrokedBounds(AnnotationItem item) => item switch
    {
        ShapeAnnotation { Stroke.A: > 0, StrokeThickness: > 0 } shape => shape.Bounds.Inflate(shape.EffectiveStrokeThickness / 2),
        PenAnnotation pen => pen.Bounds.Inflate(pen.StrokeThickness / 2),
        PolylineAnnotation line => line.Bounds.Inflate(line.StrokeThickness / 2),
        _ => item.Bounds,
    };

    internal static RectD Union(RectD first, RectD second) => RectD.FromCorners(
        new PointD(Math.Min(first.Left, second.Left), Math.Min(first.Top, second.Top)),
        new PointD(Math.Max(first.Right, second.Right), Math.Max(first.Bottom, second.Bottom)));

    /// <summary>
    /// The length of a selected two-point line's body, centred on its midpoint, that always moves
    /// the line: the same eight DIP <see cref="SelectionFrame"/> keeps between handle hit areas.
    /// </summary>
    internal const double LineMoveZoneDip = 8;

    /// <summary>
    /// Whether <paramref name="point"/> lies on the middle <see cref="LineMoveZoneDip"/> of
    /// <paramref name="line"/>'s body, between its endpoints. Each endpoint handle reaches eight DIP
    /// along both axes, so on a line no longer than 16 DIP each way the two would otherwise meet
    /// and every press would stretch an end. On longer lines the handles end before this zone.
    /// </summary>
    internal static bool InLineMoveZone(PolylineAnnotation line, PointD point, double dipPerPixel, double hitTolerance)
    {
        if (line.Points.Count != 2) return false;
        PointD start = line.Points[0], end = line.Points[1];
        double dx = end.X - start.X, dy = end.Y - start.Y;
        double length = Math.Sqrt((dx * dx) + (dy * dy));
        if (!(length > 0)) return false;
        double scale = double.IsFinite(dipPerPixel) && dipPerPixel > 0 ? dipPerPixel : 1;
        double along = (((point.X - start.X) * dx) + ((point.Y - start.Y) * dy)) / length;
        // Even when the line fits entirely inside the move zone, leave its
        // outer quarters for the endpoints. The middle still moves the line.
        double moveRadius = Math.Min(LineMoveZoneDip / 2 / scale, length / 4);
        return Math.Abs(along - (length / 2)) <= moveRadius
            && line.DistanceTo(point) <= hitTolerance;
    }

    internal static ResizeHandle DraggedHandle(ResizeHandle original, RectD box, PointD point, bool fromCenter)
    {
        PointD side = HandlePoint(new RectD(-1, -1, 2, 2), original);
        PointD anchor = fromCenter ? box.Center : box.Center.Offset(
            -side.X * box.Width / 2, -side.Y * box.Height / 2);
        double x = side.X == 0 || point.X == anchor.X ? side.X : Math.Sign(point.X - anchor.X);
        double y = side.Y == 0 || point.Y == anchor.Y ? side.Y : Math.Sign(point.Y - anchor.Y);
        return (x, y) switch
        {
            (-1, -1) => ResizeHandle.TopLeft,
            (0, -1) => ResizeHandle.TopCenter,
            (1, -1) => ResizeHandle.TopRight,
            (1, 0) => ResizeHandle.MiddleRight,
            (1, 1) => ResizeHandle.BottomRight,
            (0, 1) => ResizeHandle.BottomCenter,
            (-1, 1) => ResizeHandle.BottomLeft,
            (-1, 0) => ResizeHandle.MiddleLeft,
            _ => original,
        };
    }

    internal static IReadOnlyList<SelectionHandle> SelectionHandles(AnnotationItem item, double dipPerPixel)
    {
        if (item is PolylineAnnotation { Points.Count: 2 } line)
            return [new(ResizeHandle.LineStart, line.Points[0]), new(ResizeHandle.LineEnd, line.Points[1])];

        RectD display = SelectionFrame(item, dipPerPixel);
        var result = new List<SelectionHandle>(8);
        foreach (ResizeHandle handle in Enum.GetValues<ResizeHandle>())
        {
            if (handle == ResizeHandle.None || AnnotationEditorController.UsableHandle(item, handle) == ResizeHandle.None) continue;
            PointD point = HandlePoint(display, handle);
            if (item is TextAnnotation { RotationDegrees: not 0 } text)
                point = GeometryMath.Rotate(point, text.Rect.Center, text.RotationDegrees);
            result.Add(new SelectionHandle(handle, point));
        }
        return result;
    }

    internal static PointD HandlePoint(RectD bounds, ResizeHandle handle) => new(
        handle is ResizeHandle.TopLeft or ResizeHandle.MiddleLeft or ResizeHandle.BottomLeft ? bounds.Left
            : handle is ResizeHandle.TopRight or ResizeHandle.MiddleRight or ResizeHandle.BottomRight ? bounds.Right : bounds.Center.X,
        handle is ResizeHandle.TopLeft or ResizeHandle.TopCenter or ResizeHandle.TopRight ? bounds.Top
            : handle is ResizeHandle.BottomLeft or ResizeHandle.BottomCenter or ResizeHandle.BottomRight ? bounds.Bottom : bounds.Center.Y);

    internal static ResizeHandle NearestHandle(IEnumerable<SelectionHandle> handles, PointD point, double tolerance)
    {
        ResizeHandle result = ResizeHandle.None;
        double closest = double.PositiveInfinity;
        foreach (SelectionHandle handle in handles)
        {
            double dx = point.X - handle.Position.X, dy = point.Y - handle.Position.Y;
            double distance = dx * dx + dy * dy;
            if (Math.Abs(dx) <= tolerance && Math.Abs(dy) <= tolerance && distance < closest)
            {
                closest = distance;
                result = handle.Handle;
            }
        }
        return result;
    }

    internal static EditorCursorKind ResizeCursor(AnnotationItem item, ResizeHandle handle)
    {
        if (item is PolylineAnnotation { Points.Count: 2 } line
            && handle is ResizeHandle.LineStart or ResizeHandle.LineEnd)
            return DirectionCursor(Math.Atan2(line.Points[1].Y - line.Points[0].Y,
                line.Points[1].X - line.Points[0].X) * 180 / Math.PI);
        if (item is not TextAnnotation { RotationDegrees: not 0 } text)
            return EditorCursorPolicy.Resolve(EditorTool.Select, new EditorPointerTarget(Handle: handle));
        PointD direction = HandlePoint(new RectD(-1, -1, 2, 2), handle);
        double degrees = Math.Atan2(direction.Y, direction.X) * 180 / Math.PI + text.RotationDegrees;
        return DirectionCursor(degrees);
    }

    private static EditorCursorKind DirectionCursor(double degrees)
    {
        int quadrant = ((int)Math.Round(degrees / 45) % 4 + 4) % 4;
        return quadrant switch
        {
            0 => EditorCursorKind.ResizeWestEast,
            1 => EditorCursorKind.ResizeNorthwestSoutheast,
            2 => EditorCursorKind.ResizeNorthSouth,
            _ => EditorCursorKind.ResizeNortheastSouthwest,
        };
    }
}
