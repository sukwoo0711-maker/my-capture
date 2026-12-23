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

/// <summary>What is drawn now: arrows, captions, step numbers and outlines of the current look.</summary>
public sealed class MarkLookTests
{
    private static readonly ColorRgba Red = ColorRgba.FromRgb(0xEF, 0x44, 0x44), Amber = ColorRgba.FromRgb(0xFB, 0xBF, 0x24);
    private static readonly ColorRgba Green = ColorRgba.FromRgb(0x34, 0xD3, 0x99), Blue = ColorRgba.FromRgb(0x3B, 0x82, 0xF6);
    private static readonly ColorRgba Dark = ColorRgba.FromRgb(0x11, 0x18, 0x27), DarkRing = ColorRgba.FromRgb(0x2A, 0x2F, 0x3A);
    private static readonly ColorRgba[] Palette = [Red, Amber, Green, Blue, Dark, ColorRgba.White];

    // ---- Which look an annotation gets -----------------------------------------------

    [Fact]
    public void WhatIsDrawnNowHasTheCurrentLook() => StaTestHost.Run(() =>
    {
        AnnotationEditorController controller = NewController(AnnotationDocument.CreateFor(800, 600));
        AnnotationItem Drawn(EditorTool tool)
        {
            controller.Tool = tool;
            controller.PointerDown(new PointD(100, 100));
            controller.PointerMove(new PointD(180, 150));
            controller.PointerUp(new PointD(260, 220));
            return controller.Document.Items[^1];
        }

        foreach (EditorTool tool in new[] { EditorTool.Arrow, EditorTool.Rectangle, EditorTool.Ellipse, EditorTool.Highlighter })
            Assert.True(Drawn(tool).HasCurrentLook, tool.ToString());
        Assert.True(controller.AddStepNumber(new PointD(400, 300)).HasCurrentLook);
        TextAnnotation caption = controller.BeginTextAnnotation(new PointD(300, 400), 100, 30);
        controller.CommitTextEdit(caption, "글자");
        Assert.True(caption.HasCurrentLook);
        // The pen draws as it always has, and says so to a version that would read more into it.
        Assert.False(Drawn(EditorTool.Pen).HasCurrentLook);
    });

    [Theory]
    [InlineData(AnnotationLook.Classic)]
    [InlineData(AnnotationLook.Current)]
    public void CopiesAndTheNextStepNumberFollowTheirOriginal(int look) => StaTestHost.Run(() =>
    {
        AnnotationDocument document = AnnotationDocument.CreateFor(800, 600);
        document.Add(new RectangleAnnotation { Rect = new RectD(20, 20, 80, 60), Look = look });
        document.Add(PolylineAnnotation.CreateArrow(new PointD(150, 40), new PointD(260, 90), Red, 3));
        document.Items[1].Look = look;
        document.Add(new TextAnnotation { IsStepNumber = true, Text = "4", Rect = new RectD(300, 40, 36, 36), FontSize = 18, Look = look });
        AnnotationEditorController controller = NewController(document);

        Assert.Equal(look, controller.NextStepLook);
        controller.SelectAll();
        controller.DuplicateSelected();

        Assert.Equal(6, document.Items.Count);
        Assert.All(document.Items, item => Assert.Equal(look, item.Look));
        TextAnnotation added = controller.AddStepNumber(new PointD(500, 300));
        Assert.Equal("6", added.Text);
        Assert.Equal(look, added.Look);
        Assert.True(controller.PerformUndo());
        Assert.True(controller.PerformUndo());
        Assert.True(controller.PerformRedo());
        Assert.Equal(6, document.Items.Count);
        Assert.All(document.Items, item => Assert.Equal(look, item.Look));
    });

    // ---- One construction for every colour -------------------------------------------

    [Fact]
    public void EveryColourIsBuiltTheSame() => StaTestHost.Run(() =>
    {
        List<string>? first = null;
        foreach (ColorRgba colour in Palette)
        {
            AnnotationDocument document = AnnotationDocument.CreateFor(400, 200);
            document.Add(Caption("글자 Ag", colour, new RectD(20, 20, 120, 40), 24));
            document.Add(Arrow(colour, new PointD(180, 40), new PointD(320, 90)));
            document.Add(Step("3", colour, new RectD(340, 20, 36, 36)));
            List<string> built = Parts(document);
            Assert.True(built.Count > 12, $"Only {built.Count} parts.");
            Assert.Equal(first ??= built, built);
        }
    });

    [Fact]
    public void ARingIsWhiteAroundEveryColourButTheLightestOnes()
    {
        foreach (ColorRgba colour in Palette)
            Assert.Equal(colour == ColorRgba.White ? DarkRing : ColorRgba.White, MarkInk.RingOf(colour));
        Assert.Equal(DarkRing, MarkInk.RingOf(ColorRgba.FromRgb(0xFE, 0xF9, 0xC3)));
        Assert.Equal(120, MarkInk.RingOf(Red.WithAlpha(120)).A);
    }

    // ---- Step numbers ----------------------------------------------------------------

    [Theory]
    [InlineData(24)]
    [InlineData(36)]
    [InlineData(54)]
    public void TheDigitsStandInTheMiddleOfTheirDisc(int size) => StaTestHost.Run(() =>
    {
        foreach (int number in new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 47, 100, 111, 999 })
        {
            AnnotationEditorController controller = NewController(AnnotationDocument.CreateFor(120, 120));
            controller.StrokeColor = Blue;
            Assert.True(controller.TrySetNextStepNumber(number));
            TextAnnotation step = controller.AddStepNumber(new PointD(60, 60));
            controller.ApplyStepSize(size);
            RectD box = step.Rect;
            // Drawn eight times as large, to see where the middle of the ink is.
            const int zoom = 8;
            byte[] pixels = Draw(controller.Document, 120, 120, zoom);
            (double left, double top, double right, double bottom) = (double.MaxValue, double.MaxValue, 0, 0);
            double inner = MarkInk.StepRadius(size) * zoom;
            for (int y = 0; y < 120 * zoom; y++)
            for (int x = 0; x < 120 * zoom; x++)
            {
                double dx = x + 0.5 - (box.Center.X * zoom), dy = y + 0.5 - (box.Center.Y * zoom);
                if ((dx * dx) + (dy * dy) > (inner - 2) * (inner - 2) || pixels[((y * 120 * zoom) + x) * 4 + 2] < 160) continue;
                (left, right) = (Math.Min(left, dx), Math.Max(right, dx));
                (top, bottom) = (Math.Min(top, dy), Math.Max(bottom, dy));
            }

            Assert.True(right > left && bottom > top, $"{number} is not drawn.");
            Assert.True(Math.Abs(left + right) / 2 / zoom <= 0.3 && Math.Abs(top + bottom) / 2 / zoom <= 0.3,
                $"{number} at {size}: the ink stands {(left + right) / 2 / zoom:0.00}, {(top + bottom) / 2 / zoom:0.00} px off the middle.");
            // Not one corner of the ink reaches the ring.
            Assert.True(new Vector(right - left, bottom - top).Length / 2 < inner, $"{number} at {size} is too large for its disc.");
        }
    });

    [Fact]
    public void TheDigitsTakeTheInkThatReadsOnTheColourOfTheDisc() => StaTestHost.Run(() =>
    {
        AnnotationEditorController controller = NewController(AnnotationDocument.CreateFor(120, 120));
        TextAnnotation step = controller.AddStepNumber(new PointD(60, 60));
        foreach ((ColorRgba colour, ColorRgba ink) in new[] { (Red, ColorRgba.White), (Amber, Dark), (Green, Dark), (Blue, ColorRgba.White), (Dark, ColorRgba.White), (ColorRgba.White, Dark) })
        {
            controller.ApplyStrokeColor(colour);
            Assert.Equal(colour, step.Background);
            Assert.Equal(ink, MarkInk.GlyphInk(step));
            byte[] pixels = Draw(controller.Document, 120, 120, 4);
            // The stem of the 1, and the disc beside it.
            Assert.Equal((ink.R, ink.G, ink.B), Pixel(pixels, 480, 242, 240));
            Assert.Equal((colour.R, colour.G, colour.B), Pixel(pixels, 480, 240 - 36, 240));
        }
    });

    // ---- Captions --------------------------------------------------------------------

    [Fact]
    public void APlateTakesTheChosenColourAndSavesAsBefore() => StaTestHost.Run(() =>
    {
        AnnotationEditorController controller = NewController(AnnotationDocument.CreateFor(400, 200));
        TextAnnotation caption = controller.BeginTextAnnotation(new PointD(100, 80), 200, 40);
        controller.CommitTextEdit(caption, "■ 판");
        controller.SetSelected(caption);
        foreach ((ColorRgba colour, ColorRgba ink) in new[] { (Red, ColorRgba.White), (Amber, Dark), (Green, Dark), (ColorRgba.White, Dark), (Dark, ColorRgba.White) })
        {
            controller.ApplyTextBackground(true);
            controller.ApplyStrokeColor(colour);
            Assert.Equal(colour, caption.Foreground);
            Assert.Equal(ColorRgba.Black, caption.Background);
            Assert.False(MarkInk.HasRing(caption));
            byte[] pixels = Draw(controller.Document, 400, 200, 1);
            RectD plate = caption.PlateBox;
            Assert.Equal((colour.R, colour.G, colour.B), Pixel(pixels, 400, (int)plate.Left + 4, (int)plate.Center.Y));
            // Inside the square.
            Assert.Equal((ink.R, ink.G, ink.B), Pixel(pixels, 400, (int)(caption.Rect.Left + (caption.FontSize * 0.45)), (int)(caption.Rect.Top + (caption.FontSize * 0.72))));
        }
    });

    [Fact]
    public void APlateAtTheEdgeOfTheImageMovesItsCaptionInAndOneUndoPutsItBack() => StaTestHost.Run(() =>
    {
        AnnotationEditorController controller = NewController(AnnotationDocument.CreateFor(400, 200), out UndoStack undo);
        TextAnnotation caption = controller.BeginTextAnnotation(new PointD(0, 0), 200, 40);
        controller.CommitTextEdit(caption, "모서리에 친 글");
        controller.SetSelected(caption);
        RectD before = caption.Rect;
        // Its ring already lies inside the image.
        Assert.True(before.Left >= caption.FontSize * MarkInk.TextRing / 2 - 1e-6);
        int steps = undo.UndoCount;

        controller.ApplyTextBackground(true);

        RectD plate = caption.PlateBox;
        Assert.True(plate.Left >= -1e-6 && plate.Top >= -1e-6 && plate.Right <= 400 && plate.Bottom <= 200, $"The plate is {plate}.");
        Assert.Equal(steps + 1, undo.UndoCount);
        Assert.True(controller.PerformUndo());
        Assert.Equal(before, caption.Rect);
        Assert.Equal(0, caption.Background.A);
    });

    [Fact]
    public void ACaptionWithoutAnOutlineHasNeitherRingNorShadow() => StaTestHost.Run(() =>
    {
        AnnotationDocument document = AnnotationDocument.CreateFor(300, 100);
        TextAnnotation caption = Caption("글자", Red, new RectD(40, 30, 120, 40), 24);
        caption.HasOutline = false;
        document.Add(caption);

        byte[] pixels = Draw(document, 300, 100, 1);

        // Nothing but red on grey: every pixel lies between the two.
        for (int i = 0; i < pixels.Length; i += 4)
        {
            Assert.InRange(pixels[i + 2], (byte)0x7F, (byte)0xEF);
            Assert.InRange(pixels[i], (byte)0x43, (byte)0x81);
        }
    });

    // ---- Shapes ----------------------------------------------------------------------

    [Fact]
    public void AFilledRectangleHidesItsWholeBox() => StaTestHost.Run(() =>
    {
        AnnotationDocument document = AnnotationDocument.CreateFor(200, 120);
        document.Add(new RectangleAnnotation { Rect = new RectD(20, 20, 140, 70), Stroke = Red, Fill = Red, FillMatchesStroke = true, StrokeThickness = 3, Look = AnnotationLook.Current });

        byte[] pixels = Draw(document, 200, 120, 1);

        for (int y = 20; y < 90; y++)
        for (int x = 20; x < 160; x++)
            Assert.Equal((Red.R, Red.G, Red.B), Pixel(pixels, 200, x, y));
    });

    [Fact]
    public void AnArrowsGrownOutlinesAreTheOnesWpfWidens() => StaTestHost.Run(() =>
    {
        foreach (double thickness in new[] { 1.0, 4.5, 20 })
        foreach (double length in new[] { 2.0, 14, 60, 240 })
        foreach (double angle in new[] { 0.3, Math.PI / 2, 4.4 })
        foreach (bool both in new[] { false, true })
        {
            var from = new PointD(300, 300);
            PolylineAnnotation line = Arrow(Red, from, new PointD(300 + (length * Math.Cos(angle)), 300 + (length * Math.Sin(angle))), thickness);
            line.HeadAtStart = both;
            ArrowShape shape = ArrowShape.Of(line);
            var plain = new StreamGeometry { FillRule = FillRule.Nonzero };
            using (StreamGeometryContext context = plain.Open())
            {
                foreach (PointD[] outline in shape.Outlines)
                {
                    context.BeginFigure(new Point(outline[0].X, outline[0].Y), isFilled: true, isClosed: true);
                    foreach (PointD point in outline.Skip(1)) context.LineTo(new Point(point.X, point.Y), isStroked: true, isSmoothJoin: false);
                }
            }

            List<Geometry> drawn = Geometries(line);
            double unit = thickness / 3, ring = shape.Soft + (2.6 * unit);
            // The last two are the ring and the arrow itself; its shadow lies under them.
            Assert.True(drawn.Count >= 3);
            foreach ((Geometry grown, double pen) in new[] { (drawn[^2], ring), (drawn[^1], shape.Soft) })
            {
                PathGeometry expected = Geometry.Combine(plain,
                    plain.GetWidenedPathGeometry(new Pen(Brushes.Black, pen) { LineJoin = PenLineJoin.Round }, 0.005, ToleranceType.Absolute),
                    GeometryCombineMode.Union, new TranslateTransform(-from.X, -from.Y), 0.005, ToleranceType.Absolute);
                double off = Geometry.Combine(expected, grown, GeometryCombineMode.Xor, null, 0.005, ToleranceType.Absolute).GetArea();
                double way = 2 * Math.Max(1, expected.Bounds.Width + expected.Bounds.Height);
                Assert.True(off / way <= 0.012, $"{thickness} px, {length} long, {angle:0.0} rad, two heads {both}: {off:0.000} px² along {way:0} px.");
            }
        }
    });

    // ---- What the renderer keeps, and how the canvas paints ----------------------------

    [Fact]
    public void EveryEditRepaintsTheSamePixelsAsAFreshPaint() => StaTestHost.Run(() =>
    {
        AnnotationDocument document = Everything(out AnnotationImageStore images);
        var undo = new UndoStack(mergeWindow: TimeSpan.Zero);
        var renderer = new AnnotationRenderer(images);
        void Check(string step)
        {
            Assert.True(Draw(document, 640, 400, 1, renderer).AsSpan().SequenceEqual(Draw(document, 640, 400, 1, new AnnotationRenderer(images))), step);
            Assert.True(Draw(document, 640, 400, 1, renderer).AsSpan().SequenceEqual(Draw(document, 640, 400, 1, renderer)), $"{step}, again");
        }

        void Change<TItem, TValue>(TItem item, Action<TItem, TValue> set, TValue before, TValue after, string step)
            where TItem : AnnotationItem
        {
            undo.Execute(new PropertyChangeCommand<TItem, TValue>(item, step, set, before, after));
            Check(step);
            Assert.True(undo.Undo());
            Check($"{step}, undone");
            Assert.True(undo.Redo());
        }

        Check("first paint");
        foreach (PolylineAnnotation line in document.Items.OfType<PolylineAnnotation>().ToArray())
        {
            List<PointD> points = [.. line.Points];
            undo.Execute(new ReplacePointsCommand(line, points, [.. points.Select(static point => new PointD(point.X + 7.25, point.Y - 3.5))]));
            Check("line moved");
            line.Points[^1] = new PointD(line.Points[^1].X - 11, line.Points[^1].Y + 6);
            Check("line end moved in place");
            Change(line, static (l, v) => l.StrokeThickness = v, line.StrokeThickness, 7.0, "line width");
            Change(line, static (l, v) => l.Stroke = v, line.Stroke, ColorRgba.White, "line colour");
            Change(line, static (l, v) => l.HeadAtStart = v, line.HeadAtStart, !line.HeadAtStart, "head at the start");
            Change(line, static (l, v) => l.HeadAtEnd = v, line.HeadAtEnd, !line.HeadAtEnd, "head at the end");
        }

        foreach (TextAnnotation text in document.Items.OfType<TextAnnotation>().ToArray())
        {
            Change(text, static (t, v) => t.Text = v, text.Text, text.IsStepNumber ? "12" : "바뀐 글 Ag", "text");
            Change(text, static (t, v) => t.Foreground = v, text.Foreground, ColorRgba.White, "text colour");
            Change(text, static (t, v) => t.Background = v, text.Background, Blue, "plate");
            Change(text, static (t, v) => t.FontSize = v, text.FontSize, text.FontSize + 3, "font size");
            Change(text, static (t, v) => t.HasOutline = v, text.HasOutline, !text.HasOutline, "outline");
            Change(text, static (t, v) => t.RotationDegrees = v, text.RotationDegrees, 15.0, "rotation");
            text.Translate(-6.5, 4.25);
            Check("text moved");
        }

        foreach (ShapeAnnotation shape in document.Items.OfType<ShapeAnnotation>().ToArray())
        {
            Change(shape, static (s, v) => s.StrokeThickness = v, shape.StrokeThickness, 9.0, "outline width");
            Change(shape, static (s, v) => s.StrokeStyle = v, shape.StrokeStyle, AnnotationStrokeStyle.Dashed, "dashes");
            Change(shape, static (s, v) => s.Fill = v, shape.Fill, Green, "fill");
        }

        foreach (PenAnnotation stroke in document.Items.OfType<PenAnnotation>().ToArray())
        {
            stroke.Points.Add(new PointD(430, 380));
            Check("stroke longer");
            stroke.Points[0] = new PointD(stroke.Points[0].X + 9, stroke.Points[0].Y);
            Check("stroke's first point moved in place");
            stroke.Translate(5.5, -8.25);
            Check("stroke moved");
            Change(stroke, static (p, v) => p.Stroke = v, stroke.Stroke, Green.WithAlpha(90), "stroke colour");
            Change(stroke, static (p, v) => p.StrokeThickness = v, stroke.StrokeThickness, 33.0, "stroke width");
            Change(stroke, static (p, v) => p.Opacity = v, stroke.Opacity, 0.5, "stroke opacity");
        }

        for (int i = 0; i + 1 < document.Items.Count; i++)
        {
            undo.Execute(new ReorderAnnotationCommand(document, document.Items[i], i + 1));
            Check("reordered");
        }
    });

    [Fact]
    public void ACaptionKeepsItsShadowUntilItsGlyphsStandOtherwise() => StaTestHost.Run(() =>
    {
        AnnotationDocument document = AnnotationDocument.CreateFor(640, 400);
        TextAnnotation caption = Caption("크기를 바꾸면\n따라오는 그림자", Red, new RectD(60, 60, 300, 80), 24);
        caption.AutoSize = false;
        document.Add(caption);
        var renderer = new AnnotationRenderer(new AnnotationImageStore());
        ImageDrawing[] Shadows(bool dragged)
        {
            var recorded = new DrawingGroup();
            using (DrawingContext dc = recorded.Open()) renderer.Render(dc, document, 1, movingSelection: dragged);
            return [.. recorded.Children.OfType<ImageDrawing>()];
        }

        (ImageSource Picture, Rect Place) Shadow(bool dragged = false)
        {
            ImageDrawing shadow = Assert.Single(Shadows(dragged));
            return (shadow.ImageSource, shadow.Rect);
        }

        (ImageSource first, Rect place) = Shadow();

        // In another colour, elsewhere, and in a wider box that leaves its lines alone.
        caption.Foreground = Blue;
        caption.Translate(12.5, -7.25);
        caption.Rect = caption.Rect with { Width = 340 };
        (ImageSource kept, Rect moved) = Shadow();
        Assert.Same(first, kept);
        Assert.Equal(place.X + 12.5, moved.X, 6);
        Assert.Equal(place.Y - 7.25, moved.Y, 6);
        Assert.Equal(place.Size, moved.Size);

        // Under the pointer it grows with the caption, and off it the caption gets the one for its size.
        caption.FontSize = 36;
        caption.Rect = caption.Rect with { Width = 340 * 1.5, Height = 120 };
        (kept, moved) = Shadow(dragged: true);
        Assert.Same(first, kept);
        Assert.Equal(place.Width * 1.5, moved.Width, 6);
        Assert.NotSame(first, Shadow().Picture);
        Assert.True(Draw(document, 640, 400, 1, renderer).AsSpan().SequenceEqual(Draw(document, 640, 400, 1)));

        // Lines broken elsewhere, and a size too far off, get a new one at once.
        first = Shadow().Picture;
        caption.Rect = caption.Rect with { Width = 120 };
        Assert.NotSame(first, kept = Shadow(dragged: true).Picture);
        caption.FontSize = 12;
        caption.Rect = caption.Rect with { Width = 40 };
        Assert.NotSame(kept, Shadow(dragged: true).Picture);

        // A paragraph gets its new one when it is let go.
        caption.Text = new string('가', CaptionShadow.LiveLengthLimit + 1);
        caption.Rect = caption.Rect with { Width = 300 };
        _ = Shadow();
        caption.Rect = caption.Rect with { Width = 200 };
        Assert.Empty(Shadows(dragged: true));
        _ = Shadow();
    });

    [Theory]
    [InlineData(0.75)]
    [InlineData(1.0)]
    [InlineData(1.37)]
    public void AGesturePaintsEveryItemApartAndTheCanvasLooksTheSame(double zoom) => StaTestHost.Run(() =>
    {
        AnnotationDocument document = Everything(out AnnotationImageStore images);
        AnnotationEditorController controller = NewController(document);
        BitmapSource page = Page(640, 400);
        var area = new RectD(0, 0, 640, 400);
        var surface = new AnnotationEditorSurface(new FrozenFrame(page, area, null, 0), area, controller, new AnnotationRenderer(images));
        surface.Measure(new Size(960, 620));
        surface.Arrange(new Rect(0, 0, 960, 620));
        surface.ZoomAt(new Point(480, 310), zoom);
        surface.UpdateLayout();
        byte[] Shown()
        {
            surface.UpdateLayout();
            var target = new RenderTargetBitmap(960, 620, 96, 96, PixelFormats.Pbgra32);
            target.Render(surface);
            byte[] pixels = new byte[960 * 620 * 4];
            target.CopyPixels(pixels, 960 * 4, 0);
            return pixels;
        }

        byte[] whole = Shown();
        Assert.Null(Field<object?>(surface, "_layers"));

        // A press on an empty part of the image begins a gesture that changes nothing yet but the point
        // where the marquee starts.
        var press = new PointD(638, 398);
        controller.Tool = EditorTool.Select;
        controller.PointerDown(press);
        Rect marquee = Rect.Inflate(new Rect(surface.ToSurfacePoint(press), new Size(0, 0)), 5, 5);
        Invoke(surface, "PaintGesture");
        byte[] apart = Shown();
        Assert.NotNull(Field<object?>(surface, "_layers"));

        int most = 0, at = 0;
        for (int i = 0; i < whole.Length; i++)
        {
            if (Math.Abs(whole[i] - apart[i]) > most && !marquee.Contains(new Point(i / 4 % 960, i / 4 / 960)))
                (most, at) = (Math.Abs(whole[i] - apart[i]), i / 4);
        }

        Assert.True(most <= 1, $"A gesture changes the picture by up to {most} levels, at {at % 960}, {at / 960}.");
    });

    // ---- Helpers ---------------------------------------------------------------------

    private static AnnotationEditorController NewController(AnnotationDocument document) => NewController(document, out _);

    private static AnnotationEditorController NewController(AnnotationDocument document, out UndoStack undo) =>
        new(document, undo = new UndoStack(mergeWindow: TimeSpan.Zero)) { DipPerPixel = 1, HitTolerance = 4 };

    /// <summary>One of each, in an order that has them lie over one another.</summary>
    private static AnnotationDocument Everything(out AnnotationImageStore images)
    {
        images = AnnotationImageStore.FromDecoded(new Dictionary<string, BitmapSource> { ["picture.png"] = Page(90, 60) });
        AnnotationDocument document = AnnotationDocument.CreateFor(640, 400);
        document.Add(new RectangleAnnotation { Rect = new RectD(30.5, 30, 180, 90), Stroke = Red, StrokeThickness = 4.5, Look = AnnotationLook.Current });
        document.Add(new EllipseAnnotation { Rect = new RectD(240, 24, 150, 100), Stroke = Blue, StrokeThickness = 3, StrokeStyle = AnnotationStrokeStyle.Dotted, Look = AnnotationLook.Current });
        document.Add(new RectangleAnnotation { Rect = new RectD(420, 30, 160, 80), Stroke = Dark, Fill = Dark, StrokeThickness = 3, Look = AnnotationLook.Current });
        document.Add(Highlight(Amber, 24, new PointD(20, 80), new PointD(300, 76), new PointD(620, 90)));
        document.Add(Arrow(Red, new PointD(60, 200), new PointD(230, 150), 4.5));
        PolylineAnnotation bent = Arrow(Green, new PointD(260, 160), new PointD(380, 230));
        bent.Points.Insert(1, new PointD(340, 150));
        document.Add(bent);
        document.Add(new PolylineAnnotation { Points = [new PointD(420, 150), new PointD(600, 190)], Stroke = Amber, StrokeThickness = 6, Look = AnnotationLook.Current });
        document.Add(new ImageAnnotation { AssetFileName = "picture.png", SourceWidth = 90, SourceHeight = 60, Rect = new RectD(440, 210, 135, 90) });
        document.Add(Caption("자막 Caption", Blue, new RectD(40, 240, 220, 40), 27));
        TextAnnotation plate = Caption("판 위의 글", Amber, new RectD(60, 310, 180, 40), 24);
        plate.Background = ColorRgba.Black;
        document.Add(plate);
        document.Add(Step("7", Green, new RectD(290, 260, 54, 54)));
        document.Add(Highlight(Green, 20, new PointD(30, 330), new PointD(300, 280), new PointD(600, 250)));
        document.Add(new PenAnnotation { Points = [new PointD(300, 350), new PointD(360, 330), new PointD(420, 370)], Stroke = Red, StrokeThickness = 5 });
        return document;
    }

    private static PenAnnotation Highlight(ColorRgba ink, double thickness, params PointD[] points) => new()
    {
        IsHighlighter = true, Stroke = ink.WithAlpha(AnnotationRenderer.HighlighterMaxAlpha), StrokeThickness = thickness, Points = [.. points], Look = AnnotationLook.Current,
    };

    private static TextAnnotation Caption(string text, ColorRgba ink, RectD box, double size) => new()
    {
        Rect = box, Text = text, Foreground = ink, Background = ColorRgba.Transparent, FontSize = size, AutoSize = true, OutlineStyle = TextOutlineStyle.Consistent, Look = AnnotationLook.Current,
    };

    private static TextAnnotation Step(string text, ColorRgba colour, RectD box) => new()
    {
        IsStepNumber = true, Rect = box, Text = text, Background = colour, Bold = true, FontSize = MarkInk.StepFontSize(box.Width, text.Length), Look = AnnotationLook.Current,
    };

    private static PolylineAnnotation Arrow(ColorRgba ink, PointD from, PointD to, double thickness = 3)
    {
        PolylineAnnotation arrow = PolylineAnnotation.CreateArrow(from, to, ink, thickness);
        arrow.Look = AnnotationLook.Current;
        return arrow;
    }

    /// <summary>What a document is painted with: each drawing's kind, extents and pen, without its colours.</summary>
    private static List<string> Parts(AnnotationDocument document)
    {
        var parts = new List<string>();
        Walk(Recorded(document));
        return parts;

        void Walk(DrawingGroup group)
        {
            foreach (Drawing drawing in group.Children)
            {
                if (drawing is DrawingGroup inner) Walk(inner);
                else parts.Add($"{drawing.GetType().Name} {drawing.Bounds} {(drawing as GeometryDrawing)?.Pen?.Thickness}");
            }
        }
    }

    private static List<Geometry> Geometries(PolylineAnnotation arrow)
    {
        AnnotationDocument document = AnnotationDocument.CreateFor(640, 640);
        document.Add(arrow);
        var geometries = new List<Geometry>();
        Walk(Recorded(document));
        return geometries;

        void Walk(DrawingGroup group)
        {
            foreach (Drawing drawing in group.Children)
            {
                if (drawing is DrawingGroup inner) Walk(inner);
                else if (drawing is GeometryDrawing { Geometry: { } geometry }) geometries.Add(geometry);
            }
        }
    }

    private static DrawingGroup Recorded(AnnotationDocument document)
    {
        var recorded = new DrawingGroup();
        using (DrawingContext dc = recorded.Open()) new AnnotationRenderer(new AnnotationImageStore()).Render(dc, document, 1);
        return recorded;
    }

    private static byte[] Draw(AnnotationDocument document, int width, int height, int zoom, AnnotationRenderer? renderer = null)
    {
        BitmapSource page = Page(width, height);
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(zoom, zoom));
            dc.DrawImage(page, new Rect(0, 0, width, height));
            (renderer ?? new AnnotationRenderer(new AnnotationImageStore())).Render(dc, document, 1, blurSource: page, zoom: zoom);
        }

        var target = new RenderTargetBitmap(width * zoom, height * zoom, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        byte[] pixels = new byte[width * zoom * height * zoom * 4];
        target.CopyPixels(pixels, width * zoom * 4, 0);
        return pixels;
    }

    private static (byte R, byte G, byte B) Pixel(byte[] pixels, int width, int x, int y)
    {
        int at = ((y * width) + x) * 4;
        return (pixels[at + 2], pixels[at + 1], pixels[at]);
    }

    /// <summary>One grey, in one bitmap for each size, as an editor has one page.</summary>
    private static BitmapSource Page(int width, int height)
    {
        if (!Pages.TryGetValue((width, height), out BitmapSource? page)) Pages[(width, height)] = page = Solid(width, height, 0x80);
        return page;
    }

    [ThreadStatic]
    private static Dictionary<(int, int), BitmapSource>? _pages;

    private static Dictionary<(int, int), BitmapSource> Pages => _pages ??= [];
}
