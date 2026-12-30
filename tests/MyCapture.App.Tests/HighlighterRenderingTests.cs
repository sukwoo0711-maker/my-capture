using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Editing;
using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;
using MyCapture.Core.Undo;
using MyCapture.Platform.Capture;
using Xunit;
using static MyCapture.App.Tests.EditorKeysTests;

namespace MyCapture.App.Tests;

/// <summary>
/// The highlighter of the current look shows the page itself, coloured. It must never show the part of
/// the page that something else was put there to hide.
/// </summary>
/// <remarks>
/// The covered pages come in pairs that differ only under the cover: stripes there, and the same stripes
/// the other way round, so that every average over them is the same. A pixel of the page that reaches the
/// picture through the ink makes the two pictures differ.
/// </remarks>
public sealed class HighlighterRenderingTests
{
    private const int Width = 512, Height = 192;

    /// <summary>The hidden part of the page: two whole cells of its brightness averages.</summary>
    private static readonly RectD Secret = new(192, 64, 128, 64);

    private static readonly ColorRgba Yellow = ColorRgba.FromRgb(0xFF, 0xE0, 0x1B).WithAlpha(AnnotationRenderer.HighlighterMaxAlpha);
    private static readonly ColorRgba Green = ColorRgba.FromRgb(0x34, 0xD3, 0x99).WithAlpha(AnnotationRenderer.HighlighterMaxAlpha);

    public static TheoryData<string> Covers => new(AllCovers.Keys);

    [Theory]
    [MemberData(nameof(Covers))]
    public void WhatACoverHidesStaysHiddenUnderAStroke(string cover) => StaTestHost.Run(() =>
    {
        byte[][] pictures = new byte[2][], bare = new byte[2][];
        for (int side = 0; side < 2; side++)
        {
            BitmapSource page = Page(side == 1);
            AnnotationDocument document = Covered(cover, page, out AnnotationImageStore images);
            pictures[side] = Pixels(AnnotationFlattener.Flatten(page, document, new AnnotationRenderer(images)));
            document.Items[^3].Opacity = 0;
            bare[side] = Pixels(AnnotationFlattener.Flatten(page, document, new AnnotationRenderer(images)));
        }

        AssertSame(pictures[0], pictures[1], cover);
        // Without the cover the pages do differ, under the ink as well.
        Assert.False(bare[0].AsSpan().SequenceEqual(bare[1]));
    });

    [Theory]
    [MemberData(nameof(Covers))]
    public void WhatACoverHidesStaysHiddenOnTheCanvasThroughEveryGesture(string cover) => StaTestHost.Run(() =>
    {
        List<(string Step, byte[] Pixels)>[] shown = [Canvas(cover, page: 0), Canvas(cover, page: 1)];

        Assert.Equal(10, shown[0].Count);
        // Under a clip, as on the canvas, WPF carries the page into the edges of the letters on an opaque
        // plate by one level of 255, with ink on it or without.
        int slack = AllCovers[cover]() is TextAnnotation ? 1 : 0;
        for (int i = 0; i < shown[0].Count; i++) AssertSame(shown[0][i].Pixels, shown[1][i].Pixels, $"{cover}, {shown[0][i].Step}", slack);
    });

    /// <summary>The canvas, step by step, while strokes and the cover itself are drawn and moved about.</summary>
    private static List<(string Step, byte[] Pixels)> Canvas(string cover, int page)
    {
        BitmapSource bitmap = Page(page == 1);
        AnnotationDocument document = Covered(cover, bitmap, out AnnotationImageStore images);
        AnnotationItem hiding = document.Items[^3];
        (AnnotationEditorSurface surface, AnnotationEditorController controller) = Surface(bitmap, document, images);
        var steps = new List<(string, byte[])>();
        void Note(string step) => steps.Add((step, Shown(surface)));

        Note("at rest");
        controller.Tool = EditorTool.Highlighter;
        controller.HighlighterThickness = 26;
        surface.UpdatePointerPreview(new PointD(250, 90));
        Note("the pen point over it");
        controller.PointerDown(new PointD(150, 80));
        Paint(surface, layered: true);
        Note("a stroke begins");
        foreach (double x in new double[] { 200, 262, 330 })
        {
            controller.PointerMove(new PointD(x, 84 + (x / 20)));
            surface.UpdatePointerPreview(new PointD(x, 84 + (x / 20)));
            Paint(surface, layered: true);
        }

        Note("a stroke across it");
        controller.PointerUp(new PointD(350, 100));
        surface.UpdatePointerPreview(null);
        Paint(surface, layered: false);
        Note("the stroke is there");

        AnnotationItem stroke = document.Items[^1];
        controller.Tool = EditorTool.Select;
        controller.SetSelected(stroke);
        // Taken beside the cover: a step number and the border of a shape lie on top of the stroke, and take the press there.
        Drag(stroke, new PointD(143, 81), -6, 5, "a stroke moves over it");
        controller.SetSelected(hiding);
        // Taken where no stroke lies on it, and not so far that it uncovers what it hides.
        Drag(hiding, new PointD(300, 124), 2, -2, "the cover moves");
        controller.SetSelected(null);
        Assert.True(controller.PerformUndo());
        Assert.True(controller.PerformUndo());
        Paint(surface, layered: false);
        Note("both moves undone");
        return steps;

        void Drag(AnnotationItem item, PointD from, double dx, double dy, string step)
        {
            RectD before = item.Bounds;
            controller.PointerDown(from);
            for (int i = 1; i <= 2; i++)
            {
                controller.PointerMove(new PointD(from.X + (dx * i / 2), from.Y + (dy * i / 2)));
                Paint(surface, layered: true);
            }

            Assert.Equal(before.X + dx, item.Bounds.X, 6);
            Note(step);
            controller.PointerUp(new PointD(from.X + dx, from.Y + dy));
            Paint(surface, layered: false);
            Note($"{step}, done");
        }
    }

    [Theory]
    [InlineData(4)]
    [InlineData(16)]
    [InlineData(40)]
    public void OnABlurTheInkShowsWhatTheBlurShowsAndNothingElse(int radius) => StaTestHost.Run(() =>
    {
        BitmapSource page = Page(flipped: false);
        AnnotationDocument document = AnnotationDocument.CreateFor(Width, Height);
        document.Add(new BlurAnnotation { Rect = new RectD(200, 68, 112, 56), Radius = radius });
        var renderer = new AnnotationRenderer(new AnnotationImageStore());
        byte[] blurred = Pixels(AnnotationFlattener.Flatten(page, document, renderer));
        document.Add(Stroke(Yellow, 44, new PointD(100, 96), new PointD(420, 96)));
        byte[] inked = Pixels(AnnotationFlattener.Flatten(page, document, renderer));

        // Wherever the blur gave one colour the ink gives one colour, whatever the page has there.
        var seen = new Dictionary<int, (int Low, int High)>();
        for (int y = 80; y < 112; y++)
        for (int x = 201; x < 311; x++)
        {
            int at = ((y * Width) + x) * 4;
            for (int channel = 0; channel < 3; channel++)
            {
                int key = (channel << 8) | blurred[at + channel], value = inked[at + channel];
                seen[key] = seen.TryGetValue(key, out (int Low, int High) range) ? (Math.Min(range.Low, value), Math.Max(range.High, value)) : (value, value);
            }
        }

        Assert.All(seen, entry => Assert.True(entry.Value.High - entry.Value.Low <= 1, $"One blurred colour turned into {entry.Value.Low} to {entry.Value.High}."));
        // The ink is there, and evens out what is left of the page's contrast instead of raising it.
        int middle = ((96 * Width) + 256) * 4;
        Assert.True(inked[middle] < inked[middle + 2] - 40, "The blurred part must be yellow.");
        Assert.True(Spread(inked) <= Spread(blurred), $"The contrast rose from {Spread(blurred)} to {Spread(inked)}.");

        static int Spread(byte[] pixels)
        {
            int low = 255, high = 0;
            for (int x = 201; x < 311; x++)
            {
                int value = pixels[(((96 * Width) + x) * 4) + 1];
                (low, high) = (Math.Min(low, value), Math.Max(high, value));
            }

            return high - low;
        }
    });

    [Fact]
    public void TextKeepsItsContrastOnALightPageAndOnADarkOne() => StaTestHost.Run(() =>
    {
        // Left half white with black letters, right half dark with white ones; letters are single columns.
        BitmapSource page = Bitmap(Width, Height, (x, _) => x < Width / 2 ? (x % 16 < 3 ? (byte)0 : (byte)255) : (x % 16 < 3 ? (byte)255 : (byte)0x1E));
        AnnotationDocument document = AnnotationDocument.CreateFor(Width, Height);
        document.Add(Stroke(Yellow, 24, new PointD(20, 100), new PointD(490, 100)));

        byte[] inked = Pixels(AnnotationFlattener.Flatten(page, document, new AnnotationRenderer(new AnnotationImageStore())));

        AssertPixel(inked, 57, 100, 255, 235, 107, "white paper");
        AssertPixel(inked, 49, 100, 0, 0, 0, "a black letter");
        (int r, int g, int b) = Pixel(inked, 457, 100);
        Assert.True(r > 0x1E + 60 && g > 0x1E + 50 && b < 0x1E + 20, $"The dark page is {r}, {g}, {b} under yellow ink.");
        (r, g, b) = Pixel(inked, 449, 100);
        Assert.True(r == 255 && g >= 254 && b >= 240, $"A white letter is {r}, {g}, {b} under the ink.");
        // Off the stroke the page is untouched.
        AssertPixel(inked, 57, 60, 255, 255, 255, "beside the stroke");
    });

    [Fact]
    public void WhereTwoStrokesCrossOnlyTheUpperOneShows() => StaTestHost.Run(() =>
    {
        BitmapSource page = Bitmap(Width, Height, static (_, _) => 240);
        byte[] Drawn(params PenAnnotation[] strokes)
        {
            AnnotationDocument document = AnnotationDocument.CreateFor(Width, Height);
            foreach (PenAnnotation stroke in strokes) document.Add(stroke);
            return Pixels(AnnotationFlattener.Flatten(page, document, new AnnotationRenderer(new AnnotationImageStore())));
        }

        PenAnnotation Across() => Stroke(Yellow, 24, new PointD(60, 96), new PointD(440, 96));
        PenAnnotation Down(ColorRgba ink) => Stroke(ink, 24, new PointD(250, 20), new PointD(250, 170));

        Assert.Equal(Pixel(Drawn(Down(Green)), 250, 96), Pixel(Drawn(Across(), Down(Green)), 250, 96));
        Assert.Equal(Pixel(Drawn(Across()), 250, 96), Pixel(Drawn(Down(Green), Across()), 250, 96));
        // The same colour twice, and a stroke that turns back over itself, look like one.
        Assert.Equal(Pixel(Drawn(Across()), 250, 96), Pixel(Drawn(Across(), Down(Yellow)), 250, 96));
        Assert.Equal(Pixel(Drawn(Across()), 250, 96),
            Pixel(Drawn(Stroke(Yellow, 24, new PointD(60, 96), new PointD(440, 96), new PointD(200, 99))), 250, 96));
    });

    [Fact]
    public void CaptionsAndOutlinesStayClearOnTopOfAStrokeDrawnAfterThem() => StaTestHost.Run(() =>
    {
        BitmapSource page = Bitmap(Width, Height, static (_, _) => 255);
        AnnotationDocument document = AnnotationDocument.CreateFor(Width, Height);
        document.Add(new RectangleAnnotation
        {
            Rect = new RectD(60, 60, 120, 72), Stroke = ColorRgba.FromRgb(0x3B, 0x82, 0xF6), StrokeThickness = 8, Fill = ColorRgba.Transparent, Look = AnnotationLook.Current,
        });
        foreach ((double left, int look) in new[] { (240.0, AnnotationLook.Current), (320.0, AnnotationLook.Classic) })
        {
            document.Add(new TextAnnotation
            {
                IsStepNumber = true, Rect = new RectD(left, 76, 40, 40), Text = "1", FontSize = 20, Bold = true, Background = ColorRgba.FromRgb(0xEF, 0x44, 0x44), Look = look,
            });
        }

        document.Add(Stroke(Yellow, 40, new PointD(20, 96), new PointD(490, 96)));

        byte[] inked = Pixels(AnnotationFlattener.Flatten(page, document, new AnnotationRenderer(new AnnotationImageStore())));

        AssertPixel(inked, 60, 96, 0x3B, 0x82, 0xF6, "the outline");
        AssertPixel(inked, 120, 96, 255, 235, 107, "the page inside it");
        AssertPixel(inked, 249, 96, 0xEF, 0x44, 0x44, "the number's disc");
        AssertPixel(inked, 325, 96, 0xEF, 0x44, 0x44, "the disc of a number of 7.0.0");
        AssertPixel(inked, 300, 96, 255, 235, 107, "the page between the numbers");
    });

    public static TheoryData<bool, int, AnnotationStrokeStyle> Borders => new()
    {
        { false, 255, AnnotationStrokeStyle.Solid }, { true, 255, AnnotationStrokeStyle.Solid },
        { false, 90, AnnotationStrokeStyle.Solid }, { true, 90, AnnotationStrokeStyle.Solid },
        { false, 255, AnnotationStrokeStyle.Dashed },
    };

    [Theory]
    [MemberData(nameof(Borders))]
    public void ABorderOfItsOwnColourStaysClearOnTopOfAStrokeOverItsFill(bool ellipse, int opacity, AnnotationStrokeStyle style) => StaTestHost.Run(() =>
    {
        ColorRgba blue = ColorRgba.FromRgb(0x3B, 0x82, 0xF6);
        BitmapSource page = Bitmap(Width, Height, static (_, _) => 255);
        byte[] Drawn(ColorRgba border, bool inked)
        {
            AnnotationDocument document = AnnotationDocument.CreateFor(Width, Height);
            ShapeAnnotation shape = ellipse ? new EllipseAnnotation() : new RectangleAnnotation();
            shape.Rect = new RectD(100, 40, 200, 112);
            shape.Stroke = border;
            shape.StrokeThickness = 8;
            shape.StrokeStyle = style;
            shape.Fill = ColorRgba.White.WithAlpha((byte)opacity);
            shape.Look = AnnotationLook.Current;
            document.Add(shape);
            if (inked) document.Add(Stroke(Yellow, 40, new PointD(20, 96), new PointD(400, 96)));
            return Pixels(AnnotationFlattener.Flatten(page, document, new AnnotationRenderer(new AnnotationImageStore())));
        }

        byte[] plain = Drawn(blue, inked: false), inked = Drawn(blue, inked: true);

        // The middle of the border is blue with the stroke and without it. A dashed border has it where its dashes are.
        int seen = 0;
        for (int y = 80; y < 112; y++)
        {
            if (Pixel(plain, 100, y) != (0x3B, 0x82, 0xF6)) continue;
            seen++;
            AssertPixel(inked, 100, y, 0x3B, 0x82, 0xF6, $"the border at {y}");
        }

        Assert.True(seen > 8, $"Only {seen} rows of the border were found.");
        // A translucent white makes the ink under it a little lighter.
        AssertPixel(inked, 200, 96, 255, 235, 107, "the inside", tolerance: opacity == 255 ? 2 : 24);
        AssertPixel(inked, 60, 96, 255, 235, 107, "the page beside it", tolerance: 2);
        // A border of the colour of the inside is one surface with it, and takes the ink as well.
        if (opacity == 255) AssertPixel(Drawn(ColorRgba.White, inked: true), 100, 96, 255, 235, 107, "a border of the same colour", tolerance: 2);
    });

    [Fact]
    public void ATransparentPictureTakesTheInkAsATranslucentColour() => StaTestHost.Run(() =>
    {
        byte[] pixels = new byte[Width * Height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            // The right half is white paper, the left one nothing.
            if (i / 4 % Width >= Width / 2) pixels.AsSpan(i, 4).Fill(255);
        }

        BitmapSource page = BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgra32, null, pixels, Width * 4);
        page.Freeze();
        AnnotationDocument document = AnnotationDocument.CreateFor(Width, Height);
        document.Add(Stroke(Yellow, 24, new PointD(40, 96), new PointD(470, 96)));

        byte[] inked = Pixels(AnnotationFlattener.Flatten(page, document, new AnnotationRenderer(new AnnotationImageStore())));

        int clear = ((96 * Width) + 120) * 4;
        Assert.InRange((int)inked[clear + 3], 165, 167);
        AssertPixel(inked, 120, 96, 255, 224, 27, "the colour over nothing", tolerance: 2);
        AssertPixel(inked, 400, 96, 255, 235, 107, "white paper");
        Assert.Equal(255, inked[(((96 * Width) + 400) * 4) + 3]);
        Assert.Equal(0, inked[(((40 * Width) + 120) * 4) + 3]);
    });

    [Theory]
    [InlineData(0.613)]
    [InlineData(1.0)]
    [InlineData(1.37)]
    public void AStrokeHasNoSeamsWhereItsPagesMeet(double zoom) => StaTestHost.Run(() =>
    {
        // Across eight pages of the inked picture, on an even background.
        const int wide = 1100;
        BitmapSource page = Bitmap(wide, 300, static (_, _) => 0x60);
        AnnotationDocument document = AnnotationDocument.CreateFor(wide, 300);
        document.Add(Stroke(Yellow, 60, new PointD(20, 128), new PointD(1080, 128)));
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(zoom, zoom));
            dc.DrawImage(page, new Rect(0, 0, wide, 300));
            new AnnotationRenderer(new AnnotationImageStore()).Render(dc, document, 1, blurSource: page, zoom: zoom);
        }

        int columns = (int)(wide * zoom), rows = (int)(300 * zoom);
        var target = new RenderTargetBitmap(columns, rows, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        byte[] drawn = Pixels(target);
        int middle = (int)(128 * zoom), first = (((middle - 4) * columns) + (int)(60 * zoom)) * 4;
        for (int y = middle - 4; y <= middle + 4; y++)
        for (int x = (int)(60 * zoom); x < (int)(1040 * zoom); x++)
        {
            int at = ((y * columns) + x) * 4;
            for (int channel = 0; channel < 3; channel++)
                Assert.True(Math.Abs(drawn[at + channel] - drawn[first + channel]) <= 1, $"({x},{y}) is {drawn[at + channel]} instead of {drawn[first + channel]}.");
        }
    });

    [Fact]
    public void RepeatedSweeps_ReuseLiveBlocksWithoutSharingAcrossInkOrSource() => StaTestHost.Run(() =>
    {
        const int wide = 2048, high = 1536;
        BitmapSource page = Bitmap(wide, high, static (_, _) => 240);
        var inked = new HighlighterPage(page, inkGaps: true);
        var blocks = new List<HighlighterPage.Block>();
        for (int row = 0; row < inked.Rows; row++)
            for (int column = 0; column < inked.Columns; column++)
                blocks.Add(inked.BlockAt(column, row, Yellow));
        Assert.Equal(96, blocks.Count);
        for (int row = 0; row < inked.Rows; row++)
            for (int column = 0; column < inked.Columns; column++)
                Assert.Same(blocks[row * inked.Columns + column], inked.BlockAt(column, row, Yellow));
        Assert.NotSame(blocks[0], inked.BlockAt(0, 0, Green));
        Assert.NotSame(blocks[0], new HighlighterPage(page, inkGaps: false).BlockAt(0, 0, Yellow));
        inked.Clear();
        Assert.NotSame(blocks[0], inked.BlockAt(0, 0, Yellow));
    });

    [Fact]
    public void StrokesThatMoveTogetherKeepTheirInkedPages() => StaTestHost.Run(() =>
    {
        // Far more of the page than is kept for strokes to come: selecting everything and dragging it
        // must not ink all of it again at every step.
        const int wide = 2048, high = 1536;
        BitmapSource page = Bitmap(wide, high, static (_, _) => 240);
        AnnotationDocument document = AnnotationDocument.CreateFor(wide, high);
        for (int y = 40; y < high; y += 128) document.Add(Stroke(Yellow, 24, new PointD(20, y), new PointD(wide - 30, y)));
        var renderer = new AnnotationRenderer(new AnnotationImageStore());

        HashSet<ImageSource> before = InkedPages();
        Assert.Equal(8 * 12, before.Count);
        foreach (AnnotationItem stroke in document.Items) stroke.Translate(1, 1);
        Assert.Equal(before, InkedPages());

        HashSet<ImageSource> InkedPages()
        {
            var drawing = new DrawingGroup();
            using (DrawingContext dc = drawing.Open()) renderer.Render(dc, document, 1, blurSource: page);
            return [.. All(drawing).OfType<GeometryDrawing>().Select(stroke => ((ImageBrush)stroke.Pen.Brush).ImageSource)];
        }

        static IEnumerable<Drawing> All(DrawingGroup group) =>
            group.Children.SelectMany(child => child is DrawingGroup inner ? All(inner) : [child]);
    });

    [Fact]
    public void OnAVideoOverlayAndWithoutThePageAStrokeIsPlainTranslucentInk() => StaTestHost.Run(() =>
    {
        BitmapSource page = Page(flipped: false);
        AnnotationDocument document = AnnotationDocument.CreateFor(Width, Height);
        document.Add(Stroke(Yellow, 30, new PointD(100, 96), new PointD(420, 96)));
        byte[] Drawn(BitmapSource? source, bool overlay)
        {
            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
                new AnnotationRenderer(new AnnotationImageStore()).Render(dc, document, 1, blurSource: source, overlay: overlay);
            var target = new RenderTargetBitmap(Width, Height, 96, 96, PixelFormats.Pbgra32);
            target.Render(visual);
            byte[] pixels = new byte[Width * Height * 4];
            target.CopyPixels(pixels, Width * 4, 0);
            return pixels;
        }

        byte[] over = Drawn(page, overlay: true), without = Drawn(null, overlay: false);

        // The same colour over the stripes and beside them: none of this page is in it.
        Assert.Equal(over, without);
        for (int x = 120; x < 400; x++)
            Assert.Equal(AnnotationRenderer.HighlighterMaxAlpha, over[(((96 * Width) + x) * 4) + 3]);
    });

    [Fact]
    public void OnAVideoOverlayAStrokeLeavesWhatWasDrawnBeforeItClear() => StaTestHost.Run(() =>
    {
        BitmapSource page = Bitmap(Width, Height, static (_, _) => 255);
        AnnotationImageStore images = AnnotationImageStore.FromDecoded(new Dictionary<string, BitmapSource> { ["white.png"] = Bitmap(90, 72, static (_, _) => 255) });
        byte[] Drawn(params AnnotationItem[] items)
        {
            AnnotationDocument document = AnnotationDocument.CreateFor(Width, Height);
            foreach (AnnotationItem item in items) document.Add(item);
            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
                new AnnotationRenderer(images).Render(dc, document, 1, blurSource: page, overlay: true);
            var target = new RenderTargetBitmap(Width, Height, 96, 96, PixelFormats.Pbgra32);
            target.Render(visual);
            return Pixels(target);
        }

        TextAnnotation Number() => new()
        {
            IsStepNumber = true, Rect = new RectD(60, 76, 40, 40), Text = "1", FontSize = 20, Bold = true, Background = ColorRgba.FromRgb(0xEF, 0x44, 0x44), Look = AnnotationLook.Current,
        };
        PolylineAnnotation Arrow()
        {
            PolylineAnnotation arrow = PolylineAnnotation.CreateArrow(new PointD(140, 96), new PointD(240, 96), ColorRgba.FromRgb(0x3B, 0x82, 0xF6), 10);
            arrow.Look = AnnotationLook.Current;
            return arrow;
        }
        RectangleAnnotation Cover() => new()
        {
            Rect = new RectD(280, 60, 90, 72), Stroke = ColorRgba.White, StrokeThickness = 4, Fill = ColorRgba.White, Look = AnnotationLook.Current,
        };
        PenAnnotation Ink() => Stroke(Yellow, 40, new PointD(20, 96), new PointD(490, 96));

        // As on a capture, it makes no difference when the stroke was drawn, except to a shape that covers the page.
        Assert.Equal(Drawn(Ink(), Number(), Arrow()), Drawn(Number(), Arrow(), Ink()));
        byte[] after = Drawn(Number(), Arrow(), Cover(), Ink());
        AssertPixel(after, 66, 96, 0xEF, 0x44, 0x44, "the number's disc");
        AssertPixel(after, 220, 96, 0x3B, 0x82, 0xF6, "the arrow");
        AssertPixel(after, 325, 96, 255, 242, 157, "the ink on the cover", tolerance: 2);
        AssertPixel(Drawn(Ink(), Cover()), 325, 96, 255, 255, 255, "a cover drawn over the ink");
        Assert.Equal(AnnotationRenderer.HighlighterMaxAlpha, after[(((96 * Width) + 440) * 4) + 3]);
        // The same ink on a picture and on a blur, which hide the video as the cover does.
        AssertPixel(Drawn(new ImageAnnotation { Rect = new RectD(280, 60, 90, 72), AssetFileName = "white.png", SourceWidth = 90, SourceHeight = 72 }, Ink()),
            325, 96, 255, 242, 157, "the ink on a picture", tolerance: 2);
        AssertPixel(Drawn(new BlurAnnotation { Rect = new RectD(280, 60, 90, 72), Radius = 8 }, Ink()), 325, 96, 255, 242, 157, "the ink on a blur", tolerance: 2);
        // Through a translucent shape the ink under it shows as well, and is not laid twice.
        RectangleAnnotation glass = Cover();
        glass.Fill = ColorRgba.White.WithAlpha(90);
        int at = ((96 * Width) + 325) * 4;
        byte[] seen = Drawn(glass, Ink());
        Assert.InRange(255 - ((255 - seen[at]) * seen[at + 3] / 255), 150, 175);
    });

    // ---- The pages and what covers them ----------------------------------------------

    /// <summary>White paper with some text on it, and stripes in the part to be hidden.</summary>
    private static BitmapSource Page(bool flipped) => Bitmap(Width, Height, (x, y) =>
        Secret.Contains(new PointD(x + 0.5, y + 0.5)) ? (x % 8 < 4) == flipped ? (byte)255 : (byte)0
            : y % 20 is > 5 and < 14 && ((x * 7) + (y * 3)) % 11 < 4 ? (byte)40 : (byte)255);

    private static readonly Dictionary<string, Func<AnnotationItem>> AllCovers = new()
    {
        ["filled rectangle"] = () => Box(AnnotationLook.Current),
        ["filled rectangle, dashed"] = () => { RectangleAnnotation box = Box(AnnotationLook.Current); box.StrokeStyle = AnnotationStrokeStyle.Dashed; return box; },
        ["filled rectangle of 7.0.0"] = () => Box(AnnotationLook.Classic),
        ["privacy cover"] = () => new RectangleAnnotation
        {
            Rect = new RectD(184, 56, 144, 80), Stroke = ColorRgba.FromRgb(0x16, 0x16, 0x16), Fill = ColorRgba.FromRgb(0x16, 0x16, 0x16), StrokeThickness = 1, CornerRadius = 2,
        },
        ["filled ellipse"] = () => new EllipseAnnotation
        {
            Rect = new RectD(150, 38, 212, 116), Stroke = ColorRgba.Black, StrokeThickness = 3, Fill = ColorRgba.FromRgb(0x3B, 0x82, 0xF6), Look = AnnotationLook.Current,
        },
        ["plate"] = () => Plate(0),
        ["turned plate"] = () => Plate(12),
        ["plate of 7.0.0"] = () => new TextAnnotation
        {
            Rect = new RectD(184, 56, 144, 80), Text = "가림", FontSize = 40, Background = ColorRgba.Black, Foreground = ColorRgba.White,
        },
        ["step number"] = () => new TextAnnotation
        {
            IsStepNumber = true, Rect = new RectD(166, 6, 180, 180), Text = "1", FontSize = 90, Bold = true, Background = ColorRgba.FromRgb(0xEF, 0x44, 0x44), Look = AnnotationLook.Current,
        },
        ["picture"] = () => Picture(new RectD(184, 56, 144, 80), 0),
        ["stretched picture"] = () => Picture(new RectD(180, 50, 152, 92), 0),
        ["turned picture"] = () => Picture(new RectD(156, 26, 200, 140), 9),
    };

    private static RectangleAnnotation Box(int look) => new()
    {
        Rect = new RectD(184, 56, 144, 80), Stroke = ColorRgba.FromRgb(0xEF, 0x44, 0x44), StrokeThickness = 3, Fill = ColorRgba.FromRgb(0xEF, 0x44, 0x44), FillMatchesStroke = true, Look = look,
    };

    private static TextAnnotation Plate(double degrees) => new()
    {
        Rect = new RectD(186, 40, 140, 112), Text = "가림", FontSize = 48, Background = ColorRgba.Black, Foreground = ColorRgba.FromRgb(0x34, 0xD3, 0x99),
        RotationDegrees = degrees, Look = AnnotationLook.Current,
    };

    private static ImageAnnotation Picture(RectD rect, double degrees) => new()
    {
        AssetFileName = "cover.png", SourceWidth = 144, SourceHeight = 80, Rect = rect, RotationDegrees = degrees,
    };

    /// <summary>A stroke below the cover, the cover, and two strokes above it, all across the hidden part.</summary>
    private static AnnotationDocument Covered(string cover, BitmapSource page, out AnnotationImageStore images)
    {
        // A picture the size of the cover, itself striped, as a mosaic or a pasted image would be.
        images = AnnotationImageStore.FromDecoded(new Dictionary<string, BitmapSource>
        {
            ["cover.png"] = Bitmap(144, 80, static (x, y) => (byte)(((x / 16) + (y / 16)) % 2 == 0 ? 0xF0 : 0x50)),
        });
        AnnotationDocument document = AnnotationDocument.CreateFor(page.PixelWidth, page.PixelHeight);
        document.Add(Stroke(Green, 40, new PointD(120, 110), new PointD(400, 80)));
        document.Add(AllCovers[cover]());
        document.Add(Stroke(Yellow, 30, new PointD(90, 90), new PointD(430, 100)));
        document.Add(Stroke(Green, 18, new PointD(250, 10), new PointD(262, 185)));
        return document;
    }

    private static PenAnnotation Stroke(ColorRgba ink, double thickness, params PointD[] points) => new()
    {
        IsHighlighter = true, Stroke = ink, StrokeThickness = thickness, Points = [.. points], Look = AnnotationLook.Current,
    };

    // ---- Drawing and reading ---------------------------------------------------------

    private static (AnnotationEditorSurface Surface, AnnotationEditorController Controller) Surface(
        BitmapSource page, AnnotationDocument document, AnnotationImageStore images)
    {
        var area = new RectD(0, 0, page.PixelWidth, page.PixelHeight);
        var controller = new AnnotationEditorController(document, new UndoStack(mergeWindow: TimeSpan.Zero)) { DipPerPixel = 1, HitTolerance = 4 };
        var surface = new AnnotationEditorSurface(new FrozenFrame(page, area, null, 0), area, controller, new AnnotationRenderer(images));
        var size = new Size(page.PixelWidth + 32, page.PixelHeight + 32);
        surface.Measure(size);
        surface.Arrange(new Rect(size));
        surface.UpdateLayout();
        Assert.Equal(1, surface.DipPerPixel, 6);
        return (surface, controller);
    }

    /// <summary>Paints as the editor does after a pointer move or, without a gesture, the document as a whole.</summary>
    private static void Paint(AnnotationEditorSurface surface, bool layered)
    {
        surface.UpdateLayout();
        Invoke(surface, "PaintGesture");
        surface.UpdateLayout();
        Assert.Equal(layered, Field<object?>(surface, "_layers") is not null);
    }

    private static byte[] Shown(AnnotationEditorSurface surface)
    {
        surface.UpdateLayout();
        var target = new RenderTargetBitmap((int)surface.ActualWidth, (int)surface.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        target.Render(surface);
        return Pixels(target);
    }

    private static void AssertSame(byte[] first, byte[] second, string what, int slack = 0)
    {
        if (first.AsSpan().SequenceEqual(second)) return;
        int[] off = [.. Enumerable.Range(0, first.Length).Where(i => Math.Abs(first[i] - second[i]) > slack)];
        Assert.True(off.Length == 0, $"{what}: the hidden part of the page shows, in {off.Length} bytes from byte {off.FirstOrDefault()} on.");
    }

    private static (int R, int G, int B) Pixel(byte[] pixels, int x, int y)
    {
        int at = ((y * Width) + x) * 4;
        return (pixels[at + 2], pixels[at + 1], pixels[at]);
    }

    private static void AssertPixel(byte[] pixels, int x, int y, int red, int green, int blue, string what, int tolerance = 1)
    {
        (int r, int g, int b) = Pixel(pixels, x, y);
        Assert.True(Math.Abs(r - red) <= tolerance && Math.Abs(g - green) <= tolerance && Math.Abs(b - blue) <= tolerance,
            $"{what} is {r}, {g}, {b}; expected {red}, {green}, {blue}.");
    }

    private static byte[] Pixels(BitmapSource bitmap)
    {
        var straight = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        byte[] pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        straight.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        return pixels;
    }

    private static BitmapSource Bitmap(int width, int height, Func<int, int, byte> value)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels.AsSpan(i, 3).Fill(value(i / 4 % width, i / 4 / width));
            pixels[i + 3] = 255;
        }

        BitmapSource bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
    }
}
