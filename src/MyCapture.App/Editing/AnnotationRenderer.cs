using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;

namespace MyCapture.App.Editing;

/// <summary>
/// Draws annotation items into a <see cref="DrawingContext"/>.
/// </summary>
/// <remarks>
/// <para>
/// The renderer draws in the selected image's pixel coordinates. The caller pushes a
/// single transform that maps those pixels to device-independent units before calling
/// in, so nothing here needs to know the monitor's DPI: the same code renders correctly
/// at 100% and 150%, and would render identically when flattening the layer later.
/// </para>
/// <para>
/// Holds the image store it reads inserted bitmaps from, on the live editor surface the
/// cache of blurred frames, and the drawing resources it built for earlier paints.
/// </para>
/// <para>
/// The editor repaints every item on every pointer move, so whatever a paint derives from an
/// item (pens, brushes, arrowheads, ink and outline geometry, a caption's laid-out glyphs,
/// rotations) is kept frozen and keyed by every value it was built from. An unchanged item
/// then costs no allocation and hands the composition thread the resources it already has.
/// When any input differs the resource is built exactly as before, so a paint issues the
/// same drawing commands with equal resources, and therefore the same pixels, whether or not
/// it was cached. Items that stop being drawn (deleted, undone, edited live) drop out. A caption
/// edited live is drawn through the stand-in its editor keeps for it (see <c>liveText</c>), so
/// typing rebuilds only that stand-in's layout and outline.
/// </para>
/// <para>
/// Blur layers sample the base capture passed as <c>blurSource</c>. Exports blur exactly the
/// covered pixels synchronously. The live surface clips background-computed patches from
/// the same integer kernel. Extremely large previews may sample those blurred pixels.
/// </para>
/// </remarks>
internal sealed partial class AnnotationRenderer
{
    // Distinct pens and brushes in one document; a bound, not a working-set size.
    private const int ResourceCacheLimit = 256;

    // Paints after which an item that was not drawn (deleted, undone, edited live, or left out
    // of a partial render) loses its cached resources.
    private const int UndrawnPassesKept = 32;

    private static readonly Brush BlurCover = CreateBlurCover();
    private static readonly Pen MissingImagePen = CreateMissingImagePen();

    private readonly AnnotationImageStore _images;
    private readonly AnnotationBlurCache? _liveBlur;
    private readonly Dictionary<ColorRgba, SolidColorBrush> _brushes = [];
    private readonly Dictionary<StrokeKey, Pen> _strokePens = [];
    private readonly Dictionary<(ColorRgba Color, double Thickness), Pen> _outlinePens = [];
    private readonly Dictionary<AnnotationItem, ItemCache> _itemCaches = new(ReferenceEqualityComparer.Instance);
    private int _pass;

    /// <param name="images">Resolves inserted image assets.</param>
    /// <param name="liveBlur">
    /// Background blur frames for the interactive surface; <see langword="null"/> for exports,
    /// which blur synchronously.
    /// </param>
    internal AnnotationRenderer(AnnotationImageStore images, AnnotationBlurCache? liveBlur = null)
    {
        _images = images ?? throw new ArgumentNullException(nameof(images));
        _liveBlur = liveBlur;
    }

    /// <summary>
    /// Draws every item in paint order.
    /// </summary>
    /// <param name="pixelsPerDip">
    /// Device pixels per DIP for the target surface, used only to render text crisply.
    /// </param>
    /// <param name="suppress">
    /// An item currently being edited by a live TextBox, so it is not double-drawn.
    /// </param>
    /// <param name="blurSource">
    /// The unannotated base capture in the document's pixel space, sampled by blur layers.
    /// Without it a blur layer draws an opaque cover rather than reveal anything.
    /// </param>
    /// <param name="liveText">
    /// The suppressed caption as its live text box currently reads. Its plate and outline are
    /// drawn in the suppressed caption's place in the paint order, exactly as a committed caption
    /// draws them, without the glyph fill: the text box draws the glyphs, caret and IME
    /// composition on top, so the order stays plate, outline, glyphs.
    /// </param>
    /// <param name="liveScroll">
    /// How far the live box has scrolled <paramref name="liveText"/> when it is taller than the
    /// canvas; its plate and outline then show only in the band the box shows, moved with its glyphs.
    /// </param>
    /// <param name="movingSelection">
    /// Whether the selection is following the pointer, so that its captions may show the glyphs and the
    /// shadow of an earlier step, moved and scaled, until they are let go.
    /// </param>
    /// <param name="overlay">
    /// Whether the result will lie over other pictures than <paramref name="blurSource"/>, as on a video,
    /// so that a highlighter stroke stays plain ink instead of showing this page.
    /// </param>
    /// <param name="zoom">
    /// How many pixels of the target one pixel of the document takes. The document's corner must lie on a
    /// whole pixel.
    /// </param>
    /// <param name="layerOf">
    /// Opens a drawing of its own for the item at a place in the paint order, for
    /// <see cref="RenderAgain"/> to draw it anew. It is called from the lowest item up, and
    /// <paramref name="dc"/> then receives nothing.
    /// </param>
    internal void Render(
        DrawingContext dc,
        AnnotationDocument document,
        double pixelsPerDip,
        AnnotationItem? suppress = null,
        BitmapSource? blurSource = null,
        TextAnnotation? liveText = null,
        LiveCaptionScroll? liveScroll = null,
        bool movingSelection = false,
        bool highQualityImages = false,
        bool overlay = false,
        double zoom = 1,
        Func<int, DrawingContext>? layerOf = null)
    {
        ArgumentNullException.ThrowIfNull(dc);
        ArgumentNullException.ThrowIfNull(document);

        bool livePass = _liveBlur is not null && blurSource is not null;
        if (livePass)
        {
            _liveBlur!.BeginPass(blurSource!, document);
        }

        _pass++;
        _zoom = zoom;
        bool hadInk = _highlights.Count > 0;
        FindHighlights(document, overlay ? null : blurSource);
        try
        {
            RenderItems(dc, document, pixelsPerDip, suppress, blurSource, liveText, liveScroll, movingSelection, highQualityImages, layerOf);
        }
        finally
        {
            if (livePass)
            {
                _liveBlur!.EndPass();
            }
        }

        DropUndrawnItemCaches(hadInk);
    }

    private void RenderItems(
        DrawingContext dc,
        AnnotationDocument document,
        double pixelsPerDip,
        AnnotationItem? suppress,
        BitmapSource? blurSource,
        TextAnnotation? liveText,
        LiveCaptionScroll? liveScroll,
        bool movingSelection,
        bool highQualityImages,
        Func<int, DrawingContext>? layerOf)
    {
        _noteCovers = layerOf is not null;
        // Every other item lies above a highlighter's ink.
        foreach ((int at, _) in _highlights) Draw(at);
        for (int at = 0; at < document.Items.Count; at++)
        {
            if (!IsOnPage(document.Items[at])) Draw(at);
        }

        _noteCovers = false;

        void Draw(int at)
        {
            AnnotationItem item = document.Items[at];
            bool glyphs = true;
            if (ReferenceEquals(item, suppress))
            {
                if (liveText is null)
                {
                    return;
                }

                item = liveText;
                glyphs = false;
            }

            DrawingContext to = layerOf?.Invoke(at) ?? dc;
            _at = at;
            DrawItem(to, item, pixelsPerDip, blurSource, glyphs, glyphs ? null : liveScroll, movingSelection, highQualityImages);
            if (layerOf is not null) to.Close();
        }
    }

    /// <summary>
    /// Draws the item at a place in the paint order as the last <see cref="Render"/> with layers would now
    /// draw it. No item may have been added, removed or reordered since.
    /// </summary>
    internal void RenderAgain(DrawingContext dc, AnnotationItem item, int at, double pixelsPerDip, BitmapSource? blurSource, bool movingSelection)
    {
        _at = at;
        DrawItem(dc, item, pixelsPerDip, blurSource, glyphs: true, liveScroll: null, movingSelection, highQualityImages: false);
    }

    private void DrawItem(DrawingContext dc, AnnotationItem item, double pixelsPerDip, BitmapSource? blurSource, bool glyphs,
        LiveCaptionScroll? liveScroll, bool movingSelection, bool highQualityImages)
    {
        bool needsLayer = item.Opacity < 1.0;
        if (needsLayer)
        {
            dc.PushOpacity(item.Opacity);
        }

        switch (item)
        {
            case RectangleAnnotation rect:
                DrawRectangle(dc, rect);
                break;
            case EllipseAnnotation ellipse:
                DrawEllipse(dc, ellipse);
                break;
            case PolylineAnnotation polyline:
                DrawPolyline(dc, polyline);
                break;
            case PenAnnotation pen when IsOnPage(pen) && !_plainInk:
                OnPage(pen).Draw(dc, _zoom, default);
                break;
            case PenAnnotation pen:
                DrawPen(dc, pen);
                break;
            case TextAnnotation text:
                DrawText(dc, text, pixelsPerDip, glyphs, liveScroll, movingSelection);
                break;
            case ImageAnnotation image:
                DrawImage(dc, image, blurSource, highQualityImages);
                InkImage(dc, image);
                break;
            case BlurAnnotation blur:
                DrawBlur(dc, blur, blurSource);
                InkBlur(dc, blur, blurSource);
                break;
        }

        if (needsLayer)
        {
            dc.Pop();
        }
    }

    private static Rect ToRect(RectD r)
    {
        RectD n = r.Normalized();
        return new Rect(n.Left, n.Top, n.Width, n.Height);
    }

    /// <summary>A frozen brush for <paramref name="color"/>, shared by every item that uses it.</summary>
    private SolidColorBrush BrushOf(ColorRgba color)
    {
        if (!_brushes.TryGetValue(color, out SolidColorBrush? brush))
        {
            if (_brushes.Count >= ResourceCacheLimit)
            {
                _brushes.Clear();
            }

            brush = color.ToBrush();
            _brushes.Add(color, brush);
        }

        return brush;
    }

    /// <summary>As <see cref="WpfConversions.ToBrushOrNull"/>: no brush for a fully transparent colour.</summary>
    private SolidColorBrush? BrushOrNull(ColorRgba color) => color.A == 0 ? null : BrushOf(color);

    /// <param name="spread">
    /// How much wider than a stroke of <paramref name="thickness"/> the pen is, for its shadow. The
    /// dashes keep the stroke's rhythm and grow by the spread at both ends, as they grow at their sides.
    /// </param>
    private Pen StrokePen(ColorRgba color, double thickness, AnnotationStrokeStyle style = AnnotationStrokeStyle.Solid, double spread = 0)
    {
        var key = new StrokeKey(color, thickness, style, spread);
        if (!_strokePens.TryGetValue(key, out Pen? pen))
        {
            if (_strokePens.Count >= ResourceCacheLimit)
            {
                _strokePens.Clear();
            }

            pen = new Pen(BrushOf(color), Math.Max(0.01, thickness + spread))
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round,
                DashCap = style == AnnotationStrokeStyle.Dotted ? PenLineCap.Round : PenLineCap.Flat,
                DashStyle = style switch
                {
                    AnnotationStrokeStyle.Dashed or AnnotationStrokeStyle.ThickDashed => Spread(DashStyles.Dash, thickness, spread, roundCaps: false),
                    AnnotationStrokeStyle.Dotted => Spread(DashStyles.Dot, thickness, spread, roundCaps: true),
                    _ => DashStyles.Solid,
                },
            };
            pen.Freeze();
            _strokePens.Add(key, pen);
        }

        return pen;
    }

    private Pen OutlinePen(ColorRgba color, double thickness)
    {
        if (!_outlinePens.TryGetValue((color, thickness), out Pen? pen))
        {
            if (_outlinePens.Count >= ResourceCacheLimit)
            {
                _outlinePens.Clear();
            }

            pen = new Pen(BrushOf(color), thickness)
            {
                LineJoin = PenLineJoin.Round,
            };
            pen.Freeze();
            _outlinePens.Add((color, thickness), pen);
        }

        return pen;
    }

    private void DrawRectangle(DrawingContext dc, RectangleAnnotation rect)
    {
        Brush? fill = BrushOrNull(rect.Fill);
        Pen? pen = rect.StrokeThickness > 0 ? StrokePen(rect.Stroke, rect.EffectiveStrokeThickness, rect.StrokeStyle) : null;
        Rect bounds = ToRect(rect.Rect);
        double corner = rect.PaintedCornerRadius;
        if (HasOutlineShadow(rect)) DrawOutlineShadow(dc, rect, bounds, corner);
        bool inkUnderBorder = InksUnderBorder(rect);
        Draw(fill, inkUnderBorder ? null : pen);
        if (rect.HasFill) InkShape(dc, rect, bounds, corner);
        if (inkUnderBorder) Draw(null, pen);

        void Draw(Brush? inside, Pen? border)
        {
            if (corner > 0) dc.DrawRoundedRectangle(inside, border, bounds, corner, corner);
            else dc.DrawRectangle(inside, border, bounds);
        }
    }

    private void DrawEllipse(DrawingContext dc, EllipseAnnotation ellipse)
    {
        Brush? fill = BrushOrNull(ellipse.Fill);
        Pen? pen = ellipse.StrokeThickness > 0 ? StrokePen(ellipse.Stroke, ellipse.EffectiveStrokeThickness, ellipse.StrokeStyle) : null;
        Rect b = ToRect(ellipse.Rect);
        var center = new Point(b.Left + (b.Width / 2), b.Top + (b.Height / 2));
        if (HasOutlineShadow(ellipse)) DrawOutlineShadow(dc, ellipse, b, 0);
        bool inkUnderBorder = InksUnderBorder(ellipse);
        dc.DrawEllipse(fill, inkUnderBorder ? null : pen, center, b.Width / 2, b.Height / 2);
        if (ellipse.HasFill) InkShape(dc, ellipse, b, 0);
        if (inkUnderBorder) dc.DrawEllipse(null, pen, center, b.Width / 2, b.Height / 2);
    }

    private void DrawPolyline(DrawingContext dc, PolylineAnnotation polyline)
    {
        IReadOnlyList<PointD> points = polyline.Points;
        if (points.Count < 2)
        {
            return;
        }

        if (polyline.HasCurrentLook)
        {
            if (polyline.IsArrow)
            {
                DrawArrow(dc, polyline);
                return;
            }

            DrawLineShadow(dc, polyline);
        }

        Pen pen = StrokePen(polyline.Stroke, polyline.StrokeThickness);
        // An arrow's shaft stops where its head begins. Drawn to the tip, the shaft's round cap
        // blunted the point by half the stroke width: 32 px at the 64 px maximum.
        double headLength = polyline.StrokeThickness * polyline.HeadSizeFactor;
        int last = points.Count - 2;
        for (int i = 0; i <= last; i++)
        {
            Point from = ToPoint(points[i]);
            Point to = ToPoint(points[i + 1]);
            Vector along = to - from;
            double length = along.Length;
            double startInset = i == 0 && polyline.HeadAtStart ? headLength : 0;
            double endInset = i == last && polyline.HeadAtEnd ? headLength : 0;
            if (startInset + endInset == 0)
            {
                dc.DrawLine(pen, from, to);
            }
            else if (length > startInset + endInset)
            {
                // A segment shorter than its heads is all head; the head covers it.
                along /= length;
                dc.DrawLine(pen, from + (along * startInset), to - (along * endInset));
            }
        }

        if (!polyline.HeadAtEnd && !polyline.HeadAtStart)
        {
            return;
        }

        ArrowCache heads = CacheFor<ArrowCache>(polyline);
        if (polyline.HeadAtEnd)
        {
            DrawArrowHead(dc, polyline, points[^2], points[^1], ref heads.End);
        }

        if (polyline.HeadAtStart)
        {
            DrawArrowHead(dc, polyline, points[1], points[0], ref heads.Start);
        }
    }

    private void DrawArrowHead(DrawingContext dc, PolylineAnnotation polyline, PointD from, PointD to, ref ArrowHead head)
    {
        var key = new ArrowHeadKey(from, to, polyline.StrokeThickness * polyline.HeadSizeFactor);
        if (!head.Built || head.Key != key)
        {
            head = new ArrowHead { Built = true, Key = key, Geometry = BuildArrowHead(key) };
        }

        if (head.Geometry is { } geometry)
        {
            dc.DrawGeometry(BrushOf(polyline.Stroke), null, geometry);
        }
    }

    /// <summary>
    /// The filled heads <see cref="DrawPolyline"/> paints for <paramref name="polyline"/>, in image
    /// pixels: the area its selection rings pass behind. Unlike the heads painted, their edges are
    /// stroked, so the selection can widen them into a margin around the heads.
    /// </summary>
    internal static IEnumerable<Geometry> ArrowHeads(PolylineAnnotation polyline)
    {
        IReadOnlyList<PointD> points = polyline.Points;
        if (points.Count < 2) yield break;
        if (polyline.HasCurrentLook)
        {
            // The ring is part of what a head shows, so it stays in front of the selection's too.
            ArrowShape shape = ArrowShape.Of(polyline);
            if (shape.Heads.Count == 0) yield break;
            Geometry heads = Closed(shape.Heads);
            var edge = new Pen(Brushes.Black, shape.Soft + (2.6 * StrokeUnit(polyline.StrokeThickness))) { LineJoin = PenLineJoin.Round };
            yield return Geometry.Combine(heads, heads.GetWidenedPathGeometry(edge), GeometryCombineMode.Union, null);
            yield break;
        }

        double headLength = polyline.StrokeThickness * polyline.HeadSizeFactor;
        if (polyline.HeadAtEnd && BuildArrowHead(new ArrowHeadKey(points[^2], points[^1], headLength), stroked: true) is { } end) yield return end;
        if (polyline.HeadAtStart && BuildArrowHead(new ArrowHeadKey(points[1], points[0], headLength), stroked: true) is { } start) yield return start;
    }

    /// <summary>The filled head at <c>To</c>, or <see langword="null"/> for a zero-length segment.</summary>
    /// <param name="stroked">
    /// Whether its edges are stroked. Painting only fills a head; widening it needs the edges.
    /// </param>
    private static PathGeometry? BuildArrowHead(ArrowHeadKey key, bool stroked = false)
    {
        PointD from = key.From;
        PointD to = key.To;
        double dx = to.X - from.X;
        double dy = to.Y - from.Y;
        double length = Math.Sqrt((dx * dx) + (dy * dy));
        if (length <= double.Epsilon)
        {
            return null;
        }

        double ux = dx / length;
        double uy = dy / length;
        double headLength = key.HeadLength;
        double headWidth = headLength * 0.6;

        var baseCenter = new Point(to.X - (ux * headLength), to.Y - (uy * headLength));
        double px = -uy;
        double py = ux;

        var left = new Point(baseCenter.X + (px * headWidth / 2), baseCenter.Y + (py * headWidth / 2));
        var right = new Point(baseCenter.X - (px * headWidth / 2), baseCenter.Y - (py * headWidth / 2));

        var figure = new PathFigure { StartPoint = ToPoint(to), IsClosed = true, IsFilled = true };
        figure.Segments.Add(new LineSegment(left, stroked));
        figure.Segments.Add(new LineSegment(right, stroked));
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        geometry.Freeze();
        return geometry;
    }

    /// <summary>The opacity used by old layers with a fully opaque stroke colour.</summary>
    internal const byte HighlighterMaxAlpha = 110;

    /// <summary>
    /// Interpret legacy highlighter ink without capping the opacity of newer layers.
    /// </summary>
    internal static ColorRgba PenInk(ColorRgba stroke, bool isHighlighter) =>
        isHighlighter ? stroke.WithAlpha((byte)Math.Min((int)stroke.A, HighlighterMaxAlpha)) : stroke;

    private void DrawPen(DrawingContext dc, PenAnnotation pen)
    {
        PenPointCollection points = pen.Points;
        if (points.Count == 0)
        {
            return;
        }

        DrawStroke(dc, pen, PenInk(pen.Stroke, pen.IsHighlighter && !pen.UseStrokeAlpha));
    }

    private void DrawStroke(DrawingContext dc, PenAnnotation pen, ColorRgba color)
    {
        PenPointCollection points = pen.Points;
        if (points.Count == 1)
        {
            double r = Math.Max(0.5, pen.StrokeThickness / 2);
            dc.DrawEllipse(BrushOf(color), null, ToPoint(points[0]), r, r);
            return;
        }

        Pen strokePen = StrokePen(color, pen.StrokeThickness);
        dc.DrawGeometry(null, strokePen, InkGeometry(pen, points));
    }

    /// <summary>
    /// The stroke's segments as one frozen geometry, rebuilt only after a point mutation.
    /// </summary>
    /// <remarks>
    /// The collection reports in-place edits as well as replacement, keeping the unchanged
    /// stroke check constant-time even for very long strokes.
    /// </remarks>
    private StreamGeometry InkGeometry(PenAnnotation pen, PenPointCollection points)
    {
        InkCache cache = CacheFor<InkCache>(pen);
        if (cache.Geometry is { } cached
            && cache.PointsVersion == pen.PointsVersion)
        {
            return cached;
        }

        // Ink can contain hundreds of thousands of points. Stream the same stroked
        // segments without allocating a mutable Freezable for every point on every pass.
        var geometry = new StreamGeometry();
        using (StreamGeometryContext context = geometry.Open())
        {
            ReadOnlySpan<PointD> span = points.AsSpan();
            context.BeginFigure(ToPoint(span[0]), isFilled: false, isClosed: false);
            for (int i = 1; i < span.Length; i++)
            {
                context.LineTo(ToPoint(span[i]), isStroked: true, isSmoothJoin: false);
            }
        }

        geometry.Freeze();
        cache.PointsVersion = pen.PointsVersion;
        cache.Geometry = geometry;
        return geometry;
    }

    /// <param name="glyphs">
    /// False for a caption being typed: only its plate and outline, which its live text box
    /// cannot draw. The box draws the glyph fill over them.
    /// </param>
    /// <param name="scroll">How the live box scrolls a caption being typed, if it does.</param>
    private void DrawText(DrawingContext dc, TextAnnotation text, double pixelsPerDip, bool glyphs, LiveCaptionScroll? scroll,
        bool movingSelection)
    {
        Rect box = ToRect(text.Rect);
        TextCache cache = CacheFor<TextCache>(text);

        bool rotated = Math.Abs(text.RotationDegrees) > 1e-6;
        if (rotated)
        {
            dc.PushTransform(cache.Rotation.Get(
                text.RotationDegrees,
                box.Left + (box.Width / 2),
                box.Top + (box.Height / 2)));
        }

        // Never trimmed or cut at the box: see TextAnnotationLayout. Text that fits its box lays
        // out exactly as before, so existing captions keep their pixels.
        TextAnnotationLayout.FormatKey key = TextAnnotationLayout.KeyOf(text, pixelsPerDip);
        if (cache.Formatted is null || !cache.Key.Equals(key))
        {
            cache.Key = key;
            cache.Formatted = TextAnnotationLayout.Format(key);
            cache.Glyphs = null;
            cache.Outline = null;
            cache.Ink = null;
        }

        FormattedText formatted = cache.Formatted;

        if (scroll is { } view)
        {
            // Only the band the live box shows, wide enough for any outline and italic overhang,
            // with the text moved up as far as the box has scrolled its glyphs.
            double width = Math.Max(box.Width, formatted.WidthIncludingTrailingWhitespace);
            var band = new RectangleGeometry(new Rect(
                box.Left - text.FontSize, box.Top + view.Top, width + (2 * text.FontSize), Math.Max(0, view.Height)));
            band.Freeze();
            var moved = new TranslateTransform(0, -view.Offset);
            moved.Freeze();
            dc.PushClip(band);
            dc.PushTransform(moved);
        }

        Brush? plate = BrushOrNull(text.Background);
        if (text.HasCurrentLook)
        {
            if (text.IsStepNumber) DrawStepDisc(dc, text, box);
            else if (plate is not null) DrawPlate(dc, text, formatted, scroll);
        }
        else if (plate is not null)
        {
            Rect under = text.IsStepNumber ? box : TextAnnotationLayout.PlateBounds(box, formatted);
            dc.DrawRectangle(plate, null, under);
            if (text.TakesHighlighter) InkPlate(dc, text, under, 0, text.Background, scroll);
        }

        var origin = !text.IsStepNumber ? new Point(box.Left, box.Top)
            : text.HasCurrentLook ? cache.CentredIn(box)
            : new Point(box.Left + Math.Max(0, (box.Width - formatted.Width) / 2), box.Top + Math.Max(0, (box.Height - formatted.Height) / 2));
        // Record a layout at its first position. While moving a selection, translate
        // those frozen glyph runs and outlines as a unit. The plate, scroll clip and
        // rotation centre above already use the new bounds.
        // WPF rounds glyph contours at their recorded coordinates. On release,
        // record at the final origin again so even subpixel moves match export.
        bool movedLayout = movingSelection && origin != cache.Origin && cache.Glyphs is not null;
        if (!movedLayout && origin != cache.Origin)
        {
            cache.Origin = origin;
            cache.Glyphs = null;
            cache.Outline = null;
        }
        if (movedLayout) dc.PushTransform(cache.OffsetTo(origin));

        if (text.HasCurrentLook)
        {
            if (MarkInk.HasRing(text)) DrawTextRing(dc, text, cache, cache.Outline ??= Frozen(OutlineOf(cache, formatted, cache.Origin)), typed: !glyphs, movingSelection);
        }
        else if (text.HasOutline)
        {
            cache.Outline ??= Frozen(OutlineOf(cache, formatted, cache.Origin));
            bool consistent = text.OutlineStyle == TextOutlineStyle.Consistent;
            double thickness = consistent ? text.FontSize / 18 : Math.Max(1, text.FontSize / 12);
            dc.DrawGeometry(null, OutlinePen(OutlineColor(text), thickness), cache.Outline);
        }

        if (glyphs)
        {
            dc.DrawDrawing(cache.Glyphs ??= RecordGlyphs(formatted, cache.Origin));
        }

        if (movedLayout) dc.Pop();
        if (scroll is not null)
        {
            dc.Pop();
            dc.Pop();
        }

        if (rotated)
        {
            dc.Pop();
        }
    }

    /// <summary>
    /// The caption's outline. A caption that changes where it stands, as one being typed does after
    /// every keystroke, traces only the glyphs its new layout added or moved (see
    /// <see cref="GlyphOutlines"/>). A new layout at another origin traces it whole in one pass.
    /// </summary>
    private static Geometry OutlineOf(TextCache cache, FormattedText formatted, Point origin)
    {
        if (cache.OutlinedAt != origin)
        {
            cache.OutlinedAt = origin;
            cache.OutlineGlyphs = null;
            return formatted.BuildGeometry(origin);
        }

        return GlyphOutlines.Build(cache.Glyphs ??= RecordGlyphs(formatted, origin), formatted, origin, ref cache.OutlineGlyphs);
    }

    /// <summary>The glyph runs <c>DrawText(formatted, origin)</c> issues, recorded once and frozen.</summary>
    private static DrawingGroup RecordGlyphs(FormattedText formatted, Point origin)
    {
        var glyphs = new DrawingGroup();
        using (DrawingContext context = glyphs.Open())
        {
            context.DrawText(formatted, origin);
        }

        return Frozen(glyphs);
    }

    private static T Frozen<T>(T freezable)
        where T : Freezable
    {
        if (freezable.CanFreeze)
        {
            freezable.Freeze();
        }

        return freezable;
    }

    /// <param name="page">
    /// The unannotated capture, whose brightness decides how a watermark blended into the page
    /// is inked (see <see cref="WatermarkOverlay"/>).
    /// </param>
    private void DrawImage(DrawingContext dc, ImageAnnotation image, BitmapSource? page, bool highQuality)
    {
        BitmapSource? bitmap = _images.Get(image.AssetFileName);
        Rect box = ToRect(image.Rect);

        bool rotated = Math.Abs(image.RotationDegrees) > 1e-6;
        if (rotated)
        {
            dc.PushTransform(CacheFor<ImageCache>(image).Rotation.Get(
                image.RotationDegrees,
                box.Left + (box.Width / 2),
                box.Top + (box.Height / 2)));
        }

        if (bitmap is not null)
        {
            if (image.Blend == ImageBlend.IntoPage)
                bitmap = CacheFor<ImageCache>(image).Overlay(bitmap, box, image.RotationDegrees, page);

            // A bare DrawingVisual ignores the scaling option. Scope the group to
            // the reduced image, leaving native pixels, text and shapes untouched.
            if (highQuality && (box.Width < bitmap.PixelWidth || box.Height < bitmap.PixelHeight))
            {
                var group = new DrawingGroup();
                RenderOptions.SetBitmapScalingMode(group, BitmapScalingMode.HighQuality);
                group.Children.Add(new ImageDrawing(bitmap, box));
                dc.DrawDrawing(group);
            }
            else dc.DrawImage(bitmap, box);
        }
        else
        {
            // Asset not decodable this session (for example a document reloaded without its
            // sidecar): draw a placeholder outline so the item is still visible and pickable
            // rather than silently vanishing.
            dc.DrawRectangle(null, MissingImagePen, box);
        }

        if (rotated)
        {
            dc.Pop();
        }
    }

    private void DrawBlur(DrawingContext dc, BlurAnnotation blur, BitmapSource? source)
    {
        if (source is null)
        {
            dc.DrawRectangle(BlurCover, null, ToRect(blur.Rect));
            return;
        }

        RectD region = blur.PixelRegionWithin(source.PixelWidth, source.PixelHeight);
        if (region.IsEmpty)
        {
            return;
        }

        var pixels = new Rect(region.X, region.Y, region.Width, region.Height);
        if (_liveBlur is null)
        {
            dc.DrawImage(AnnotationBlurPixels.BlurRegion(source, region, blur.Radius), pixels);
            return;
        }

        BitmapSource? frame = _liveBlur.Frame(blur.Radius, region, out RectD bounds);
        if (frame is null)
        {
            dc.DrawRectangle(BlurCover, null, pixels);
            return;
        }

        // A moving blur can reuse a clipped patch, but the newly exposed strip must
        // stay opaque even when the original image or the blurred pixels have alpha.
        if (!bounds.Contains(region.TopLeft) || !bounds.Contains(region.BottomRight))
            dc.DrawRectangle(BlurCover, null, pixels);
        dc.PushClip(CacheFor<BlurCache>(blur).Clip(pixels));
        dc.DrawImage(frame, ToRect(bounds));
        dc.Pop();
    }

    /// <summary>
    /// The cache entry of <paramref name="item"/>, created on first use and marked as drawn in
    /// this pass.
    /// </summary>
    private T CacheFor<T>(AnnotationItem item)
        where T : ItemCache, new()
    {
        ref ItemCache? slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_itemCaches, item, out _);
        if (slot is not T cache)
        {
            cache = new T();
            slot = cache;
        }

        cache.Pass = _pass;
        return cache;
    }

    /// <summary>
    /// Every <see cref="UndrawnPassesKept"/> paints, forgets the items none of them drew, so a
    /// deleted or undone item does not keep its geometry alive, while an item a partial render
    /// (a subset document) left out keeps it.
    /// </summary>
    private void DropUndrawnItemCaches(bool hadInk)
    {
        bool sweep = _pass % UndrawnPassesKept == 0;
        if (!sweep && !hadInk) return;
        bool drawsInk = !_plainInk && _highlights.Count > 0;
        foreach ((AnnotationItem item, ItemCache cache) in _itemCaches)
        {
            // A trail can retain many bitmaps. Release missing strokes on the next
            // render rather than keeping them for the geometry cache's grace period.
            if ((cache is HighlightCache && (!drawsInk || cache.Pass != _pass))
                || (sweep && _pass - cache.Pass >= UndrawnPassesKept))
                _itemCaches.Remove(item);
            else if (cache is ImageCache image && (!drawsInk || image.Pass != _pass
                || (image.LastInkPass != 0 && image.LastInkPass != _pass)))
                image.ClearInk();
        }
    }

    /// <summary>
    /// Neutral, opaque fill shown while a blur is unavailable, so sensitive pixels are never
    /// exposed even for one frame.
    /// </summary>
    private static Brush CreateBlurCover()
    {
        var brush = new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80));
        brush.Freeze();
        return brush;
    }

    private static Pen CreateMissingImagePen()
    {
        var pen = new Pen(ColorRgba.FromRgb(0x88, 0x88, 0x88).ToBrush(), 1);
        pen.Freeze();
        return pen;
    }

    private static Point ToPoint(PointD p) => new(p.X, p.Y);

    /// <summary>
    /// The colour <paramref name="text"/>'s glyph outline is drawn in when it has one: black or
    /// white against its fill. A caption being typed outlines its caret in it too, and in the current
    /// look also where the caption has a plate instead of a ring.
    /// </summary>
    internal static ColorRgba OutlineColor(TextAnnotation text) =>
        !text.HasCurrentLook ? Contrasting(text.Foreground, text.OutlineStyle == TextOutlineStyle.Consistent)
        : text.Background.A > 0 ? Contrasting(MarkInk.GlyphInk(text), consistent: false)
        : MarkInk.RingOf(text.Foreground);

    /// <summary>
    /// A near-black or near-white outline that contrasts with the fill colour.
    /// </summary>
    private static ColorRgba Contrasting(ColorRgba c, bool consistent)
    {
        // Red and other mid-tone captions share the dark edge of light captions. Only
        // very dark text needs a light edge; old layers retain their original threshold.
        double luma = (0.299 * c.R) + (0.587 * c.G) + (0.114 * c.B);
        return luma > (consistent ? 45 : 140)
            ? new ColorRgba(c.A, 0, 0, 0)
            : new ColorRgba(c.A, 255, 255, 255);
    }

    private readonly record struct StrokeKey(ColorRgba Color, double Thickness, AnnotationStrokeStyle Style, double Spread);

    private readonly record struct ArrowHeadKey(PointD From, PointD To, double HeadLength);

    /// <summary>One arrowhead and the key it was built for; <see cref="Built"/> is false until first use.</summary>
    private struct ArrowHead
    {
        internal bool Built;
        internal ArrowHeadKey Key;
        internal PathGeometry? Geometry;
    }

    /// <summary>A frozen rotation about a box centre, rebuilt when the angle or centre changes.</summary>
    private struct CachedRotation
    {
        private double _degrees;
        private double _centerX;
        private double _centerY;
        private RotateTransform? _transform;

        internal RotateTransform Get(double degrees, double centerX, double centerY)
        {
            if (_transform is null || !_degrees.Equals(degrees) || !_centerX.Equals(centerX) || !_centerY.Equals(centerY))
            {
                var transform = new RotateTransform(degrees, centerX, centerY);
                transform.Freeze();
                (_degrees, _centerX, _centerY, _transform) = (degrees, centerX, centerY, transform);
            }

            return _transform;
        }
    }

    /// <summary>What one item's paints share; <see cref="Pass"/> is the last paint that drew it.</summary>
    private abstract class ItemCache
    {
        internal int Pass;
    }

    private sealed class TextCache : ItemCache
    {
        internal CachedRotation Rotation;
        internal TextAnnotationLayout.FormatKey Key;
        internal FormattedText? Formatted;
        internal Point Origin;
        internal DrawingGroup? Glyphs;
        internal Geometry? Outline;

        internal readonly ShadowCache Shadow = new();

        /// <summary>The glyphs' extents in the layout, which centre a step number of the current look.</summary>
        internal Rect? Ink;

        internal Point CentredIn(Rect box)
        {
            Rect ink = Ink ??= Formatted!.BuildGeometry(default).Bounds;
            return ink.IsEmpty ? box.TopLeft
                : new Point(box.Left + (box.Width / 2) - ink.Left - (ink.Width / 2), box.Top + (box.Height / 2) - ink.Top - (ink.Height / 2));
        }

        private TranslateTransform? _offset;
        internal TranslateTransform OffsetTo(Point target)
        {
            Vector delta = target - Origin;
            if (_offset is null || _offset.X != delta.X || _offset.Y != delta.Y)
                _offset = Frozen(new TranslateTransform(delta.X, delta.Y));
            return _offset;
        }

        /// <summary>Where the last outline was built; the glyph outlines below are kept for that place only.</summary>
        internal Point? OutlinedAt;
        internal Dictionary<GlyphOutlines.Key, Geometry>? OutlineGlyphs;
    }

    private class InkCache : ItemCache
    {
        internal long PointsVersion;
        internal StreamGeometry? Geometry;
    }

    private sealed class ImageCache : ItemCache
    {
        internal CachedRotation Rotation;

        private BitmapSource? _overlay;
        private (BitmapSource Picture, BitmapSource? Page, Rect Box, double Degrees)? _overlayKey;

        private HighlighterPage? _inked;
        private readonly Dictionary<PenAnnotation, HighlightTrail> _trails = new(ReferenceEqualityComparer.Instance);
        private PointD[] _strokeInPicture = [];
        internal int LastInkPass { get; private set; }

        /// <summary>The picture itself as a page for highlighter strokes over it.</summary>
        internal HighlighterPage PageOf(BitmapSource picture) =>
            _inked is { } page && ReferenceEquals(page.Source, picture) ? page : _inked = new HighlighterPage(picture, inkGaps: false);

        /// <summary>
        /// A highlighter stroke's trail over the picture, in the picture's own pixels.
        /// </summary>
        /// <param name="origin">Where the picture's first pixel lies on the page.</param>
        /// <param name="scale">How large a pixel of the picture is on the page.</param>
        internal HighlightTrail TrailOf(PenAnnotation stroke, BitmapSource picture, ColorRgba ink, Point origin, double scale, int pass)
        {
            if (!_trails.TryGetValue(stroke, out HighlightTrail? trail)) _trails.Add(stroke, trail = new HighlightTrail());
            LastInkPass = pass;
            trail.Pass = pass;
            ReadOnlySpan<PointD> points = stroke.Points.AsSpan();
            if (_strokeInPicture.Length < points.Length) _strokeInPicture = new PointD[points.Length];
            for (int i = 0; i < points.Length; i++)
                _strokeInPicture[i] = new PointD((points[i].X - origin.X) / scale, (points[i].Y - origin.Y) / scale);
            trail.Follow(_strokeInPicture.AsSpan(0, points.Length), stroke.StrokeThickness / scale, ink, PageOf(picture));
            return trail;
        }

        internal void ClearInk()
        {
            LastInkPass = 0;
            _trails.Clear();
            _inked = null;
            _strokeInPicture = [];
        }

        internal void DropTrailsBefore(int pass)
        {
            foreach ((PenAnnotation stroke, HighlightTrail trail) in _trails)
            {
                if (trail.Pass != pass) _trails.Remove(stroke);
            }
        }

        /// <summary>The watermark overlay for this place, rebuilt only when an input changes.</summary>
        internal BitmapSource Overlay(BitmapSource picture, Rect box, double degrees, BitmapSource? page)
        {
            if (_overlay is null
                || _overlayKey is not { } key
                || !ReferenceEquals(key.Picture, picture)
                || !ReferenceEquals(key.Page, page)
                || !key.Box.Equals(box)
                || !key.Degrees.Equals(degrees))
            {
                _overlay = WatermarkOverlay.For(picture, box, degrees, page);
                _overlayKey = (picture, page, box, degrees);
            }

            return _overlay;
        }
    }

    private sealed class BlurCache : ItemCache
    {
        private Rect _bounds;
        private RectangleGeometry? _clip;

        internal RectangleGeometry Clip(Rect bounds)
        {
            if (_clip is null || !_bounds.Equals(bounds))
            {
                var clip = new RectangleGeometry(bounds);
                clip.Freeze();
                (_bounds, _clip) = (bounds, clip);
            }

            return _clip;
        }
    }
}
