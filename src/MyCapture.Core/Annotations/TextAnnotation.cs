using System.Text.Json.Serialization;
using MyCapture.Core.Primitives;

namespace MyCapture.Core.Annotations;

/// <summary>
/// A text label.
/// </summary>
/// <remarks>
/// Carries its own <see cref="Rect"/> rather than measuring on demand so that the
/// stored layer file renders identically on a machine that lacks the original font.
/// The text itself is never trimmed: the box's width is where lines wrap (unless
/// <see cref="AutoSize"/> is on), and the editor keeps the box sized to the laid-out text.
/// </remarks>
public sealed class TextAnnotation : AnnotationItem
{
    /// <summary>Optional numbered badge; remains a text layer for older readers.</summary>
    public bool IsStepNumber
    {
        get => _isStepNumber;
        set => SetProperty(ref _isStepNumber, value);
    }
    private bool _isStepNumber;
    private RectD _rect;
    private bool _autoSize;
    private string _text = string.Empty;
    private ColorRgba _foreground = ColorRgba.FromRgb(0xEF, 0x44, 0x44);
    private ColorRgba _background = ColorRgba.Transparent;
    private double _fontSize = 18;
    private string _fontFamily = "Malgun Gothic";
    private bool _bold;
    private bool _italic;
    private double _rotationDegrees;
    private bool _hasOutline = true;
    private TextOutlineStyle _outlineStyle;

    public RectD Rect
    {
        get => _rect;
        set => SetProperty(ref _rect, value.Normalized());
    }

    /// <summary>
    /// Whether the box follows its text: each paragraph stays on one line and the box is
    /// as wide as the longest line. When off, <see cref="Rect"/>'s width is the wrapping width.
    /// </summary>
    /// <remarks>
    /// Text the editor creates starts on. A layer saved before this flag existed reads as
    /// off, so its stored width keeps wrapping exactly where it did; older readers ignore
    /// the field.
    /// </remarks>
    public bool AutoSize
    {
        get => _autoSize;
        set => SetProperty(ref _autoSize, value);
    }

    public string Text
    {
        get => _text;
        set => SetProperty(ref _text, value ?? string.Empty);
    }

    public ColorRgba Foreground
    {
        get => _foreground;
        set => SetProperty(ref _foreground, value);
    }

    /// <summary>
    /// Optional plate behind the text.
    /// </summary>
    public ColorRgba Background
    {
        get => _background;
        set => SetProperty(ref _background, value);
    }

    /// <summary>
    /// Draw a contrasting outline around the glyphs.
    /// </summary>
    /// <remarks>
    /// On by default. Annotation text lands on arbitrary screenshot content, and a
    /// red caption over a red button is unreadable without either a plate or an
    /// outline. An outline is chosen as the default because it does not hide the
    /// pixels the caption refers to.
    /// </remarks>
    public bool HasOutline
    {
        get => _hasOutline;
        set => SetProperty(ref _hasOutline, value);
    }

    /// <summary>The outline appearance, independent of whether it is currently enabled.</summary>
    /// <remarks>
    /// Missing fields retain the legacy renderer. New editor captions explicitly select
    /// <see cref="TextOutlineStyle.Consistent"/>; opening or cloning a saved layer never changes it.
    /// </remarks>
    public TextOutlineStyle OutlineStyle
    {
        get => _outlineStyle;
        set => SetProperty(ref _outlineStyle, value);
    }

    public double FontSize
    {
        get => _fontSize;
        set => SetProperty(ref _fontSize, Math.Clamp(value, 4, 800));
    }

    public string FontFamily
    {
        get => _fontFamily;
        set => SetProperty(ref _fontFamily, string.IsNullOrWhiteSpace(value) ? "Malgun Gothic" : value);
    }

    public bool Bold
    {
        get => _bold;
        set => SetProperty(ref _bold, value);
    }

    public bool Italic
    {
        get => _italic;
        set => SetProperty(ref _italic, value);
    }

    /// <summary>
    /// Rotation about the box centre, in degrees clockwise.
    /// </summary>
    public double RotationDegrees
    {
        get => _rotationDegrees;
        set => SetProperty(ref _rotationDegrees, NormalizeAngle(value));
    }

    [JsonIgnore]
    public override string DisplayName =>
        string.IsNullOrWhiteSpace(Text)
            ? UiText.Get("Text_258AD4B095A1")
            : Text.Length <= 12 ? Text : Text[..12] + "…";

    [JsonIgnore]
    public override RectD Bounds => _rect;

    /// <summary>Only a caption's plate does. Its letters, and a step number, stay clear.</summary>
    [JsonIgnore]
    public override bool TakesHighlighter => !IsStepNumber && Background.A > 0;

    public override void Translate(double dx, double dy) =>
        Rect = new RectD(_rect.X + dx, _rect.Y + dy, _rect.Width, _rect.Height);

    public override void SetBounds(RectD bounds)
    {
        RectD from = _rect;
        RectD to = bounds.Normalized();

        // Scale the font with the box so dragging a corner behaves like resizing
        // text rather than reflowing it, matching how Snipaste's text box behaves.
        if (from.Height > double.Epsilon && to.Height > double.Epsilon)
        {
            FontSize = _fontSize * (to.Height / from.Height);
        }

        Rect = to;
    }

    /// <summary>
    /// The room the box keeps for the outline of its glyphs, below the text and, when it follows the
    /// text, to its right.
    /// </summary>
    [JsonIgnore]
    public double OutlineRoom => Math.Max(1, _fontSize / 12);

    /// <summary>
    /// How far the plate of a caption in the current look reaches past its text, in ems: beside the
    /// text, and above and below it.
    /// </summary>
    public const double PlateMarginX = 0.5, PlateMarginY = 0.22;

    /// <summary>What the caption covers: its box, or the plate around its text when it has one in the current look.</summary>
    [JsonIgnore]
    public RectD PlateBox
    {
        get
        {
            if (!HasCurrentLook || IsStepNumber || Background.A == 0) return _rect;
            // Without the outline's room, which would leave the text off the plate's centre.
            double beside = PlateMarginX * _fontSize, above = PlateMarginY * _fontSize;
            return new RectD(_rect.X - beside, _rect.Y - above,
                Math.Max(0, _rect.Width - (_autoSize ? OutlineRoom : 0)) + (2 * beside),
                Math.Max(0, _rect.Height - OutlineRoom) + (2 * above));
        }
    }

    public override double DistanceTo(PointD point)
    {
        // A step number in the current look is the disc inscribed in its box.
        if (IsStepNumber && HasCurrentLook)
            return Math.Max(0, point.DistanceTo(_rect.Center) - (Math.Min(_rect.Width, _rect.Height) / 2));

        // Rotate the probe into the box's own frame instead of rotating the box.
        PointD local = Math.Abs(_rotationDegrees) < 1e-9
            ? point
            : GeometryMath.Rotate(point, _rect.Center, -_rotationDegrees);

        RectD box = PlateBox;
        if (box.Contains(local))
        {
            return 0;
        }

        return GeometryMath.DistanceToRectOutline(local, box);
    }

    public override AnnotationItem Clone()
    {
        var clone = new TextAnnotation
        {
            IsStepNumber = IsStepNumber,
            Rect = Rect,
            AutoSize = AutoSize,
            Text = Text,
            Foreground = Foreground,
            Background = Background,
            HasOutline = HasOutline,
            OutlineStyle = OutlineStyle,
            FontSize = FontSize,
            FontFamily = FontFamily,
            Bold = Bold,
            Italic = Italic,
            RotationDegrees = RotationDegrees,
        };

        CopyBaseTo(clone);
        return clone;
    }

    private static double NormalizeAngle(double degrees)
    {
        if (double.IsNaN(degrees) || double.IsInfinity(degrees))
        {
            return 0;
        }

        double a = degrees % 360.0;
        return a < 0 ? a + 360.0 : a;
    }
}
