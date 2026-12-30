using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;

namespace MyCapture.App.Editing;

/// <summary>The highlighter of the current look (<see cref="AnnotationLook.Current"/>).</summary>
/// <remarks>
/// <para>
/// Its strokes show the page itself, coloured (see <see cref="HighlighterPage"/>), and a stroke may be
/// drawn over something put there to hide the page. All of them are therefore painted right on the
/// capture, before any other annotation, wherever they stand in the paint order: whatever hides the page
/// hides them with it, and no stroke can bring back what a blur, a mosaic or a filled shape covers.
/// Captions, step numbers, arrows and outlines stay clear on top of the ink for the same reason. Without
/// a page to show, as over a video, the strokes are plain ink in the same place.
/// </para>
/// <para>
/// An earlier annotation that covers the page takes the ink instead, right after it is drawn (see
/// <see cref="AnnotationItem.TakesHighlighter"/>): an inserted picture from its own pixels, everything
/// else as a plain colour. Neither reads the capture there.
/// </para>
/// </remarks>
internal sealed partial class AnnotationRenderer
{
    /// <summary>The strokes this pass paints on the page, and their places in the paint order.</summary>
    private readonly List<(int At, PenAnnotation Stroke)> _highlights = [];

    /// <summary>What covers the page in the last pass, for <see cref="CoversChangedBy"/>.</summary>
    private readonly List<(int At, Rect Bounds)> _covers = [];
    private bool _noteCovers;

    /// <summary>The place in the paint order of the item being drawn.</summary>
    private int _at;
    private double _zoom = 1;
    private HighlighterPage? _page;

    /// <summary>Whether the strokes of this pass are plain ink instead of the page, coloured.</summary>
    private bool _plainInk;

    private static bool IsCurrentHighlight(AnnotationItem item) =>
        item is PenAnnotation { IsHighlighter: true, HasCurrentLook: true, Stroke.A: > 0, Points.Count: > 0 };

    private HighlighterPage PageOf(BitmapSource page) =>
        _page is { } known && ReferenceEquals(known.Source, page) ? known : _page = new HighlighterPage(page, inkGaps: true);

    /// <summary>Lists the strokes to paint on <paramref name="page"/>, or as plain ink without one.</summary>
    private void FindHighlights(AnnotationDocument document, BitmapSource? page)
    {
        _highlights.Clear();
        _covers.Clear();
        _plainInk = page is null;
        for (int i = 0; i < document.Items.Count; i++)
        {
            if (IsCurrentHighlight(document.Items[i])) _highlights.Add((i, (PenAnnotation)document.Items[i]));
        }

        if (_highlights.Count > 0 && page is not null) PageOf(page);
        else if (ReferenceEquals(_page?.Source, page)) _page?.Clear();
        else _page = null;
    }

    /// <summary>Whether this pass paints <paramref name="item"/> before everything else rather than in its turn.</summary>
    private bool IsOnPage(AnnotationItem item) => _highlights.Count > 0 && IsCurrentHighlight(item);

    private static ColorRgba HighlightInk(PenAnnotation stroke) => PenInk(stroke.Stroke, isHighlighter: !stroke.UseStrokeAlpha);

    private HighlightTrail OnPage(PenAnnotation stroke)
    {
        HighlightTrail trail = CacheFor<HighlightCache>(stroke).Trail;
        trail.Follow(stroke.Points.AsSpan(), stroke.StrokeThickness, HighlightInk(stroke), _page!);
        return trail;
    }

    /// <summary>
    /// The places in the paint order of the annotations whose ink has changed with <paramref name="item"/>
    /// since this was last asked, for <see cref="RenderAgain"/>.
    /// </summary>
    internal IEnumerable<int> CoversChangedBy(AnnotationItem item)
    {
        if (_covers.Count == 0 || !IsOnPage(item)) yield break;
        Rect changed = OnPage((PenAnnotation)item).TakeChanged();
        int place = _highlights.Find(highlight => ReferenceEquals(highlight.Stroke, item)).At;
        foreach ((int at, Rect bounds) in _covers)
        {
            if (at < place && bounds.IntersectsWith(changed)) yield return at;
        }
    }

    /// <summary>
    /// The colour of the pen point over the page at <paramref name="point"/>: what a stroke gives the page
    /// there on average, as translucent as the ink. The point also passes over whatever hides the page, so
    /// it shows none of the page's pixels.
    /// </summary>
    internal ColorRgba HighlighterTip(ColorRgba ink, PointD point, BitmapSource page) =>
        HighlighterInk.Over(PageOf(page).ColourAt(point), ink, translucent: true);

    // ---- Ink on what covers the page -------------------------------------------------

    /// <summary>The strokes that cross the item being drawn and were drawn after it.</summary>
    private IEnumerable<PenAnnotation> StrokesOver(Rect bounds)
    {
        if (_noteCovers) _covers.Add((_at, bounds));
        foreach ((int at, PenAnnotation stroke) in _highlights)
        {
            if (at > _at && ExtentsOf(stroke).IntersectsWith(bounds)) yield return stroke;
        }

        Rect ExtentsOf(PenAnnotation stroke)
        {
            if (!_plainInk) return OnPage(stroke).Extents;
            double reach = (Math.Max(1, stroke.StrokeThickness) / 2) + 1;
            return Rect.Inflate(ToRect(stroke.Bounds), reach, reach);
        }
    }

    /// <summary>Lays plain ink over an item that hides the page.</summary>
    /// <param name="shape">What the item covers.</param>
    /// <param name="bounds">The extents of <paramref name="shape"/> on the page.</param>
    /// <param name="colour">The item's colour there. Of a translucent one the ink takes only that much, for it shows through as well.</param>
    /// <param name="even">Whether the item has that colour throughout.</param>
    /// <param name="toPage">From the space the item is being drawn in back to the page's.</param>
    private void InkCover(DrawingContext dc, Geometry shape, Rect bounds, ColorRgba colour, bool even = true, Transform? toPage = null)
    {
        bool clipped = false;
        foreach (PenAnnotation stroke in StrokesOver(bounds))
        {
            if (!clipped)
            {
                dc.PushClip(shape);
                if (toPage is not null) dc.PushTransform(toPage);
                clipped = true;
            }

            if (stroke.Opacity < 1) dc.PushOpacity(stroke.Opacity);
            ColorRgba ink = HighlightInk(stroke);
            DrawStroke(dc, stroke, _plainInk ? ink.WithAlpha((byte)Math.Round(ink.A * colour.A / 255.0))
                : HighlighterInk.Over(colour, ink, translucent: !even));
            if (stroke.Opacity < 1) dc.Pop();
        }

        if (!clipped) return;
        if (toPage is not null) dc.Pop();
        dc.Pop();
    }

    /// <summary>Whether <paramref name="shape"/> is drawn with the ink between its inside and its border.</summary>
    private bool InksUnderBorder(ShapeAnnotation shape) => _highlights.Count > 0 && shape.HasFill && !shape.IsOneSurface;

    private void InkShape(DrawingContext dc, ShapeAnnotation shape, Rect bounds, double corner)
    {
        if (_highlights.Count == 0) return;
        // An unbroken border of the same colour hides the page as the fill does.
        double border = shape is { IsOneSurface: true, StrokeStyle: AnnotationStrokeStyle.Solid } ? shape.EffectiveStrokeThickness / 2 : 0;
        bounds.Inflate(border, border);
        if (corner > 0) corner += border;
        InkCover(dc, Frozen<Geometry>(shape is EllipseAnnotation ? new EllipseGeometry(bounds) : new RectangleGeometry(bounds, corner, corner)),
            bounds, shape.Fill);
    }

    /// <summary>Inks the plate of a caption, before its glyphs are drawn on it.</summary>
    private void InkPlate(DrawingContext dc, TextAnnotation text, Rect plate, double corner, ColorRgba colour, LiveCaptionScroll? scroll)
    {
        if (_highlights.Count == 0) return;
        Rect bounds = plate;
        MatrixTransform? toPage = null;
        if (scroll is not null || Math.Abs(text.RotationDegrees) > 1e-6)
        {
            // The caption is drawn turned about its centre, and the one being typed moved up as well.
            Rect box = ToRect(text.Rect);
            Matrix place = Matrix.Identity;
            place.Translate(0, -(scroll?.Offset ?? 0));
            place.RotateAt(text.RotationDegrees, box.Left + (box.Width / 2), box.Top + (box.Height / 2));
            bounds.Transform(place);
            place.Invert();
            toPage = Frozen(new MatrixTransform(place));
        }

        InkCover(dc, Frozen<Geometry>(new RectangleGeometry(plate, corner, corner)), bounds, colour, toPage: toPage);
    }

    private void InkBlur(DrawingContext dc, BlurAnnotation blur, BitmapSource? page)
    {
        if (_highlights.Count == 0 || page is null) return;
        RectD region = blur.PixelRegionWithin(page.PixelWidth, page.PixelHeight);
        if (region.IsEmpty) return;
        Rect bounds = ToRect(region);
        InkCover(dc, CacheFor<BlurCache>(blur).Clip(bounds), bounds, PageOf(page).ColourAt(region.Center), even: false);
    }

    private void InkImage(DrawingContext dc, ImageAnnotation image)
    {
        // A picture that blends into the page lets the page, and the ink on it, show through.
        if (_highlights.Count == 0 || image.Blend != ImageBlend.Normal || _images.Get(image.AssetFileName) is not { } bitmap) return;
        Rect box = ToRect(image.Rect);
        if (box.Width <= 0 || box.Height <= 0) return;
        double across = box.Width / bitmap.PixelWidth, down = box.Height / bitmap.PixelHeight;
        ImageCache cache = CacheFor<ImageCache>(image);
        // In the pixels of a picture that was stretched, a stroke is not equally wide in every direction,
        // and one that was turned has no upright blocks.
        if (_plainInk || Math.Abs(across - down) > 0.01 * down || across < SmallestInkedScale || Math.Abs(image.RotationDegrees) > 1e-6)
        {
            var shape = new RectangleGeometry(box)
            {
                Transform = Frozen(new RotateTransform(image.RotationDegrees, box.Left + (box.Width / 2), box.Top + (box.Height / 2))),
            };
            var middle = new PointD(bitmap.PixelWidth / 2.0, bitmap.PixelHeight / 2.0);
            InkCover(dc, Frozen<Geometry>(shape), shape.Bounds, cache.PageOf(bitmap).ColourAt(middle), even: false);
            return;
        }

        bool placed = false;
        foreach (PenAnnotation stroke in StrokesOver(box))
        {
            if (!placed) dc.PushTransform(Frozen(new MatrixTransform(across, 0, 0, across, box.Left, box.Top)));
            placed = true;
            if (stroke.Opacity < 1) dc.PushOpacity(stroke.Opacity);
            cache.TrailOf(stroke, bitmap, HighlightInk(stroke), box.TopLeft, across, _pass)
                .Draw(dc, across * _zoom, new Point(box.Left * _zoom, box.Top * _zoom));
            if (stroke.Opacity < 1) dc.Pop();
        }

        if (placed) dc.Pop();
        cache.DropTrailsBefore(_pass);
    }

    /// <summary>The scale below which an inserted picture is inked as a plain area: a stroke would cross most of its blocks.</summary>
    private const double SmallestInkedScale = 0.25;

    private sealed class HighlightCache : InkCache
    {
        internal HighlightTrail Trail { get; } = new();
    }

    /// <summary>One stroke's way through the blocks of the picture it colours.</summary>
    private sealed class HighlightTrail
    {
        private sealed class Part(HighlighterPage.Block block)
        {
            /// <summary>The runs of consecutive points whose segments reach the block.</summary>
            internal readonly List<(int First, int Last)> Runs = [];
            internal bool Stale = true;

            internal HighlighterPage.Block Block { get; } = block;

            /// <summary>The stroke within the block, or <see langword="null"/> for a single dot.</summary>
            internal StreamGeometry? Path { get; set; }
        }

        private Dictionary<(int Column, int Row), Part> _parts = [];

        /// <summary>
        /// The parts from before the stroke moved, while it is being followed. It stays on most of its
        /// blocks, and among many strokes that move together the page may have let go of them since.
        /// </summary>
        private Dictionary<(int Column, int Row), Part> _before = [];

        private HighlighterPage? _page;
        private ColorRgba _ink;
        private double _thickness;
        private PointD[] _points = [];
        private int _count;
        private Rect _changed = Rect.Empty;

        /// <summary>The last paint that drew the trail.</summary>
        internal int Pass;

        /// <summary>The extents of the stroke as painted.</summary>
        internal Rect Extents { get; private set; } = Rect.Empty;

        /// <param name="scale">How many pixels of the target one pixel of the coloured picture takes.</param>
        /// <param name="origin">Where that picture's corner lies on the target, in its pixels.</param>
        internal void Draw(DrawingContext dc, double scale, Point origin)
        {
            double radius = Math.Max(0.5, _thickness / 2);
            foreach (Part part in _parts.Values)
            {
                dc.PushClip(part.Block.Area(scale, origin));
                if (part.Path is null) dc.DrawEllipse(part.Block.Pixels, null, ToPoint(_points[0]), radius, radius);
                else dc.DrawGeometry(null, part.Block.Pen(_thickness), part.Path);
                dc.Pop();
            }
        }

        /// <summary>Brings the trail up to date with the stroke. Points added to its end leave alone the parts they do not reach.</summary>
        internal void Follow(ReadOnlySpan<PointD> points, double thickness, ColorRgba ink, HighlighterPage page)
        {
            bool grown = ReferenceEquals(_page, page) && _ink == ink && _thickness.Equals(thickness) && points.Length >= _count
                && MemoryMarshal.AsBytes(points[.._count]).SequenceEqual(MemoryMarshal.AsBytes(_points.AsSpan(0, _count)));
            if (grown && points.Length == _count) return;
            // A dot has a shape of its own, not a segment that could be added to.
            if (!grown || _count == 1)
            {
                _changed.Union(Extents);
                Extents = Rect.Empty;
                if (ReferenceEquals(_page, page) && _ink == ink) (_parts, _before) = (_before, _parts);
                _parts.Clear();
                (_page, _ink, _thickness, _count) = (page, ink, thickness, 0);
            }

            if (points.Length == 1) Reach(points, 0, 0);
            for (int i = Math.Max(0, _count - 1); i + 1 < points.Length; i++) Reach(points, i, i + 1);
            foreach (Part part in _parts.Values)
            {
                if (part.Stale) Trace(part, points);
            }

            _before.Clear();
            if (_points.Length < points.Length) Array.Resize(ref _points, Math.Max(points.Length, _points.Length * 2));
            points[_count..].CopyTo(_points.AsSpan(_count));
            _count = points.Length;
        }

        /// <summary>The extents of everything that changed since the last call.</summary>
        internal Rect TakeChanged()
        {
            Rect changed = _changed;
            _changed = Rect.Empty;
            return changed;
        }

        /// <summary>Adds the segment between two points to the blocks it reaches.</summary>
        private void Reach(ReadOnlySpan<PointD> points, int first, int last)
        {
            PointD from = points[first], to = points[last];
            // One pixel more than half the stroke, for its softened edge.
            double reach = (Math.Max(1, _thickness) / 2) + 1;
            Rect extents = Rect.Inflate(new Rect(ToPoint(from), ToPoint(to)), reach, reach);
            _changed.Union(extents);
            Extents = Rect.Union(Extents, extents);

            int left = Block(extents.Left, HighlighterPage.BlockWidth, _page!.Columns), right = Block(extents.Right, HighlighterPage.BlockWidth, _page.Columns);
            int top = Block(extents.Top, HighlighterPage.BlockHeight, _page.Rows), bottom = Block(extents.Bottom, HighlighterPage.BlockHeight, _page.Rows);
            for (int row = top; row <= bottom; row++)
            {
                for (int column = left; column <= right; column++)
                {
                    if (!Crosses(from, to, column * HighlighterPage.BlockWidth, row * HighlighterPage.BlockHeight, reach)) continue;
                    ref Part? part = ref CollectionsMarshal.GetValueRefOrAddDefault(_parts, (column, row), out _);
                    part ??= new Part(_before.TryGetValue((column, row), out Part? old) ? old.Block : _page.BlockAt(column, row, _ink));
                    part.Stale = true;
                    if (part.Runs.Count > 0 && part.Runs[^1].Last == first) part.Runs[^1] = (part.Runs[^1].First, last);
                    else part.Runs.Add((first, last));
                }
            }

            static int Block(double position, int size, int count) => (int)Math.Clamp(Math.Floor(position / size), 0, count - 1);
        }

        /// <summary>Whether the segment comes within <paramref name="reach"/> of the block at a corner, by clipping it to the block's sides.</summary>
        private static bool Crosses(PointD from, PointD to, double left, double top, double reach)
        {
            double enter = 0, leave = 1;
            return Within(from.X, to.X - from.X, left - reach, left + HighlighterPage.BlockWidth + reach)
                && Within(from.Y, to.Y - from.Y, top - reach, top + HighlighterPage.BlockHeight + reach);

            bool Within(double start, double along, double low, double high)
            {
                if (along == 0) return start >= low && start <= high;
                double a = (low - start) / along, b = (high - start) / along;
                enter = Math.Max(enter, Math.Min(a, b));
                leave = Math.Min(leave, Math.Max(a, b));
                return enter <= leave;
            }
        }

        private static void Trace(Part part, ReadOnlySpan<PointD> points)
        {
            part.Stale = false;
            if (points.Length == 1) return;
            var path = new StreamGeometry();
            using (StreamGeometryContext context = path.Open())
            {
                foreach ((int first, int last) in part.Runs)
                {
                    context.BeginFigure(ToPoint(points[first]), isFilled: false, isClosed: false);
                    for (int i = first + 1; i <= last; i++) context.LineTo(ToPoint(points[i]), isStroked: true, isSmoothJoin: false);
                }
            }

            path.Freeze();
            part.Path = path;
        }
    }
}
