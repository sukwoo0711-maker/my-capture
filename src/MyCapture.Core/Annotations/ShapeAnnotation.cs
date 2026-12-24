using System.Text.Json.Serialization;
using MyCapture.Core.Primitives;

namespace MyCapture.Core.Annotations;

public enum AnnotationStrokeStyle
{
    Solid = 0,
    Dashed = 1,
    Dotted = 2,
    ThickDashed = 3,
}

/// <summary>
/// Common state for annotations defined by a bounding box with a stroke and fill.
/// </summary>
public abstract class ShapeAnnotation : AnnotationItem
{
    private RectD _rect;
    private ColorRgba _stroke = ColorRgba.FromRgb(0xEF, 0x44, 0x44);
    private ColorRgba _fill = ColorRgba.Transparent;
    private double _strokeThickness = 3;
    private AnnotationStrokeStyle _strokeStyle;
    private bool _fillMatchesStroke;

    public RectD Rect
    {
        get => _rect;
        set => SetProperty(ref _rect, value.Normalized());
    }

    public ColorRgba Stroke
    {
        get => _stroke;
        set => SetProperty(ref _stroke, value);
    }

    /// <summary>
    /// Interior fill. Fully transparent by default: an opaque box would hide the
    /// screenshot content the annotation is pointing at.
    /// </summary>
    public ColorRgba Fill
    {
        get => _fill;
        set => SetProperty(ref _fill, value);
    }

    public double StrokeThickness
    {
        get => _strokeThickness;
        set => SetProperty(ref _strokeThickness, Math.Clamp(value, 0, 256));
    }

    public AnnotationStrokeStyle StrokeStyle
    {
        get => _strokeStyle;
        set => SetProperty(ref _strokeStyle, Enum.IsDefined(value) ? value : AnnotationStrokeStyle.Solid);
    }

    /// <summary>
    /// New user-created fills follow the outline color. Legacy and privacy-redaction fills
    /// remain independent unless the user explicitly changes their transparency.
    /// </summary>
    public bool FillMatchesStroke
    {
        get => _fillMatchesStroke;
        set => SetProperty(ref _fillMatchesStroke, value);
    }

    [JsonIgnore]
    public double FillTransparency => Math.Round(100 - Fill.A * 100.0 / 255);

    [JsonIgnore]
    public double EffectiveStrokeThickness => StrokeStyle == AnnotationStrokeStyle.ThickDashed
        ? Math.Max(6, StrokeThickness) : StrokeThickness;

    public static ColorRgba FillForTransparency(ColorRgba stroke, double transparency)
    {
        double safe = double.IsFinite(transparency) ? Math.Clamp(transparency, 0, 100) : 100;
        return stroke.WithAlpha((byte)Math.Round(255 * (100 - safe) / 100, MidpointRounding.AwayFromZero));
    }

    [JsonIgnore]
    public override RectD Bounds => _rect;

    [JsonIgnore]
    public bool HasFill => Fill.A > 0;

    /// <summary>
    /// Whether the border and the inside are one opaque colour, which a highlighter stroke crosses as one
    /// surface. Any other border stays clear on top of the stroke, as that of an unfilled shape does.
    /// </summary>
    [JsonIgnore]
    public bool IsOneSurface => Fill.A == 255 && Stroke == Fill;

    [JsonIgnore]
    public override bool TakesHighlighter => HasFill;

    public override bool TakesHighlighterAt(PointD point) =>
        HasFill && (IsOneSurface || !(BorderDistance(SignedBoundaryDistance(point)) <= 1e-9));

    public override void Translate(double dx, double dy) =>
        Rect = new RectD(_rect.X + dx, _rect.Y + dy, _rect.Width, _rect.Height);

    public override void SetBounds(RectD bounds) => Rect = bounds.Normalized();

    protected void CopyShapeTo(ShapeAnnotation target)
    {
        ArgumentNullException.ThrowIfNull(target);
        CopyBaseTo(target);
        target.Rect = Rect;
        target.Stroke = Stroke;
        target.Fill = Fill;
        target.StrokeThickness = StrokeThickness;
        target.StrokeStyle = StrokeStyle;
        target.FillMatchesStroke = FillMatchesStroke;
    }

    /// <summary>
    /// Half the stroke width, floored so a hairline stroke still has a grabbable
    /// band.
    /// </summary>
    /// <remarks>
    /// Without the floor, a 1px stroke would require pixel-perfect aiming to
    /// select, which reads as the annotation being unselectable.
    /// </remarks>
    protected double PickBand => Math.Max(EffectiveStrokeThickness / 2.0, 3.0);

    /// <summary>Distance to the middle of the painted border, negative inside the shape.</summary>
    protected abstract double SignedBoundaryDistance(PointD point);

    public override double PaintedDistanceTo(PointD point, double within = 0)
    {
        double boundary = SignedBoundaryDistance(point);
        return Math.Min(HasFill ? Math.Max(0, boundary) : double.PositiveInfinity, BorderDistance(boundary));
    }

    private double BorderDistance(double signedBoundaryDistance) => StrokeThickness > 0 && Stroke.A > 0
        ? Math.Max(0, Math.Abs(signedBoundaryDistance) - EffectiveStrokeThickness / 2)
        : double.PositiveInfinity;
}

/// <summary>
/// A rectangle, optionally with rounded corners.
/// </summary>
public sealed class RectangleAnnotation : ShapeAnnotation
{
    private double _cornerRadius;

    public double CornerRadius
    {
        get => _cornerRadius;
        set => SetProperty(ref _cornerRadius, Math.Max(0, value));
    }

    [JsonIgnore]
    public override string DisplayName => UiText.Get("Text_DC0760235344");

    public override double DistanceTo(PointD point)
    {
        // A filled shape is pickable anywhere inside it; an outline-only shape is
        // pickable only near the outline, so that a rectangle drawn around content
        // does not swallow clicks meant for annotations underneath it.
        if (HasFill && Rect.Contains(point))
        {
            return 0;
        }

        double d = GeometryMath.DistanceToRectOutline(point, Rect);
        return Math.Max(0, d - PickBand);
    }

    /// <summary>
    /// The corner radius drawn. An outline in the current look has corners rounded with its stroke
    /// width, a small box up to a quarter of its shorter side. A filled box keeps the corners it was
    /// given: it is used to cover content, and a rounded corner would show what lies under it.
    /// </summary>
    [JsonIgnore]
    public double PaintedCornerRadius
    {
        get
        {
            if (!HasCurrentLook || HasFill || CornerRadius > 0) return CornerRadius;
            return Math.Min(EffectiveStrokeThickness * 13 / 6, Math.Min(Rect.Width, Rect.Height) / 4);
        }
    }

    protected override double SignedBoundaryDistance(PointD point) =>
        GeometryMath.SignedDistanceToRoundedRect(point, Rect, PaintedCornerRadius);

    public override AnnotationItem Clone()
    {
        var clone = new RectangleAnnotation { CornerRadius = CornerRadius };
        CopyShapeTo(clone);
        return clone;
    }
}

/// <summary>
/// An ellipse inscribed in its bounding box.
/// </summary>
public sealed class EllipseAnnotation : ShapeAnnotation
{
    [JsonIgnore]
    public override string DisplayName => UiText.Get("Text_59ADEC0FB6E4");

    public override double DistanceTo(PointD point)
    {
        if (HasFill)
        {
            RectD r = Rect;
            double rx = r.Width / 2.0;
            double ry = r.Height / 2.0;

            if (rx > double.Epsilon && ry > double.Epsilon)
            {
                PointD c = r.Center;
                double nx = (point.X - c.X) / rx;
                double ny = (point.Y - c.Y) / ry;
                if ((nx * nx) + (ny * ny) <= 1.0)
                {
                    return 0;
                }
            }
        }

        double d = GeometryMath.DistanceToEllipseOutline(point, Rect);
        return Math.Max(0, d - PickBand);
    }

    protected override double SignedBoundaryDistance(PointD point)
    {
        double distance = GeometryMath.DistanceToEllipseOutlineExact(point, Rect);
        double rx = Rect.Width / 2, ry = Rect.Height / 2;
        bool inside = rx > 0 && ry > 0
            && Math.Pow((point.X - Rect.Center.X) / rx, 2) + Math.Pow((point.Y - Rect.Center.Y) / ry, 2) <= 1;
        return inside ? -distance : distance;
    }

    public override AnnotationItem Clone()
    {
        var clone = new EllipseAnnotation();
        CopyShapeTo(clone);
        return clone;
    }
}
