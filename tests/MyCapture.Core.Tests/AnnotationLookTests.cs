using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;
using Xunit;

namespace MyCapture.Core.Tests;

/// <summary>The drawing an annotation keeps from when it was made, and what follows from it.</summary>
public sealed class AnnotationLookTests
{
    [Fact]
    public void ALayerOfEarlierVersionsIsSavedAsTheyWroteIt()
    {
        AnnotationDocument document = Document(AnnotationLook.Classic);

        string json = document.ToJson();

        Assert.DoesNotContain("\"look\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.All(AnnotationDocument.TryFromJson(json)!.Items, item => Assert.False(item.HasCurrentLook));
    }

    [Fact]
    public void TheLookIsSavedReadAndCloned()
    {
        AnnotationDocument document = Document(AnnotationLook.Current);

        AnnotationDocument reopened = AnnotationDocument.TryFromJson(document.ToJson())!;

        Assert.Equal(document.Items.Count, reopened.Items.Count);
        Assert.All(reopened.Items, item => Assert.Equal(AnnotationLook.Current, item.Look));
        Assert.All(document.Items, item => Assert.Equal(AnnotationLook.Current, item.Clone().Look));
    }

    [Fact]
    public void ALookOfALaterVersionReadsAsTheCurrentOneAndIsKept()
    {
        AnnotationDocument reopened = AnnotationDocument.TryFromJson("""
            {"schemaVersion":1,"canvasWidth":100,"canvasHeight":80,"items":[
              {"kind":"rect","zIndex":0,"look":7,"rect":{"x":10,"y":10,"width":40,"height":30}}
            ]}
            """)!;

        AnnotationItem item = Assert.Single(reopened.Items);
        Assert.True(item.HasCurrentLook);
        Assert.Equal(7, item.Look);
        Assert.Equal(7, item.Clone().Look);
    }

    [Theory]
    [InlineData(200, 100, 6.5)]
    [InlineData(20, 8, 2)]
    public void AnOutlineOfTheCurrentLookRoundsItsCornersWithItsStroke(double width, double height, double radius)
    {
        var box = new RectangleAnnotation { Rect = new RectD(0, 0, width, height), StrokeThickness = 3, Fill = ColorRgba.Transparent, Look = AnnotationLook.Current };

        Assert.Equal(radius, box.PaintedCornerRadius, 6);
        Assert.Equal(0, box.CornerRadius);

        // The painted corner is what a click is measured to.
        Assert.Equal(Math.Max(0, (radius * (Math.Sqrt(2) - 1)) - 1.5), box.PaintedDistanceTo(new PointD(0, 0)), 6);
    }

    [Fact]
    public void AFilledBoxAnOldOneAndOneWithItsOwnRadiusKeepTheirCorners()
    {
        var rect = new RectD(0, 0, 200, 100);

        // Used to cover content: a rounded corner would uncover some.
        Assert.Equal(0, new RectangleAnnotation { Rect = rect, StrokeThickness = 3, Fill = ColorRgba.Black, Look = AnnotationLook.Current }.PaintedCornerRadius);
        Assert.Equal(0, new RectangleAnnotation { Rect = rect, StrokeThickness = 3, Fill = ColorRgba.Black.WithAlpha(40), Look = AnnotationLook.Current }.PaintedCornerRadius);
        Assert.Equal(0, new RectangleAnnotation { Rect = rect, StrokeThickness = 3, Fill = ColorRgba.Transparent }.PaintedCornerRadius);
        Assert.Equal(12, new RectangleAnnotation { Rect = rect, StrokeThickness = 3, Fill = ColorRgba.Transparent, CornerRadius = 12, Look = AnnotationLook.Current }.PaintedCornerRadius);
    }

    [Fact]
    public void APlateOfTheCurrentLookReachesPastTheTextAndCountsAsTheCaption()
    {
        var caption = new TextAnnotation
        {
            Rect = new RectD(100, 100, 61.5, 31.5), FontSize = 18, AutoSize = true, Text = "판", Background = ColorRgba.Black, Look = AnnotationLook.Current,
        };

        // Half an em beside the 60 x 30 text, and 0.22 em above and below it.
        Assert.Equal(new RectD(91, 96.04, 78, 37.92), Rounded(caption.PlateBox));
        Assert.Equal(0, caption.DistanceTo(new PointD(93, 115)));

        caption.Background = ColorRgba.Transparent;
        Assert.Equal(caption.Rect, caption.PlateBox);
        Assert.Equal(7, caption.DistanceTo(new PointD(93, 115)), 6);

        var old = new TextAnnotation { Rect = caption.Rect, FontSize = 18, AutoSize = true, Text = "판", Background = ColorRgba.Black };
        Assert.Equal(old.Rect, old.PlateBox);
        Assert.Equal(7, old.DistanceTo(new PointD(93, 115)), 6);
    }

    [Fact]
    public void AStepNumberOfTheCurrentLookIsTheDiscInItsBox()
    {
        TextAnnotation Step(int look) => new() { IsStepNumber = true, Text = "1", Rect = new RectD(0, 0, 36, 36), Look = look };

        Assert.Equal((17 * Math.Sqrt(2)) - 18, Step(AnnotationLook.Current).DistanceTo(new PointD(1, 1)), 6);
        Assert.Equal(0, Step(AnnotationLook.Current).DistanceTo(new PointD(18, 1)));
        Assert.Equal(0, Step(AnnotationLook.Classic).DistanceTo(new PointD(1, 1)));
    }

    [Fact]
    public void AHighlighterStrokeIsPickedOnlyWhereNothingLiesClearOnTopOfIt()
    {
        var inside = new PointD(100, 100);
        var edge = new PointD(60, 100);
        (AnnotationItem Item, PointD Point, bool Clear)[] cases =
        [
            (new TextAnnotation { IsStepNumber = true, Rect = new RectD(80, 80, 40, 40), Text = "1", Background = ColorRgba.Black, Look = AnnotationLook.Current }, inside, true),
            (new TextAnnotation { IsStepNumber = true, Rect = new RectD(80, 80, 40, 40), Text = "1", Background = ColorRgba.Black }, inside, true),
            (new TextAnnotation { Rect = new RectD(60, 80, 80, 40), Text = "글자" }, inside, true),
            (new TextAnnotation { Rect = new RectD(60, 80, 80, 40), Text = "글자", Background = ColorRgba.Black, Look = AnnotationLook.Current }, inside, false),
            (new PolylineAnnotation { Points = [new PointD(20, 100), new PointD(180, 100)] }, inside, true),
            (new PenAnnotation { Points = [new PointD(20, 100), new PointD(180, 100)] }, inside, true),
            (new RectangleAnnotation { Rect = new RectD(60, 60, 80, 80), Fill = ColorRgba.Transparent }, edge, true),
            (new RectangleAnnotation { Rect = new RectD(60, 60, 80, 80), Fill = ColorRgba.Transparent }, inside, false),
            // The border stays clear on top of the stroke, unless it is one surface with the inside.
            (new RectangleAnnotation { Rect = new RectD(60, 60, 80, 80), Fill = ColorRgba.Black }, edge, true),
            (new RectangleAnnotation { Rect = new RectD(60, 60, 80, 80), Fill = ColorRgba.Black }, inside, false),
            (new RectangleAnnotation { Rect = new RectD(60, 60, 80, 80), Fill = ColorRgba.Black, Stroke = ColorRgba.Black }, edge, false),
            (new EllipseAnnotation { Rect = new RectD(60, 60, 80, 80), Fill = ColorRgba.Black }, edge, true),
            (new EllipseAnnotation { Rect = new RectD(60, 60, 80, 80), Fill = ColorRgba.Black }, inside, false),
            (new EllipseAnnotation { Rect = new RectD(60, 60, 80, 80), Fill = ColorRgba.Black, Stroke = ColorRgba.Black }, edge, false),
            (new BlurAnnotation { Rect = new RectD(60, 60, 80, 80) }, inside, false),
            (new ImageAnnotation { Rect = new RectD(60, 60, 80, 80), AssetFileName = "a.png", SourceWidth = 80, SourceHeight = 80 }, inside, false),
        ];
        foreach ((AnnotationItem item, PointD point, bool clear) in cases)
        {
            string what = $"{item.GetType().Name} at {point.X}, {point.Y}";
            AnnotationDocument document = AnnotationDocument.CreateFor(200, 200);
            PenAnnotation Stroke(int look) => new() { IsHighlighter = true, Points = [new PointD(20, 100), new PointD(180, 100)], StrokeThickness = 30, Look = look };
            document.Add(item);
            PenAnnotation stroke = Stroke(AnnotationLook.Current);
            document.Add(stroke);
            Assert.True(ReferenceEquals(clear ? item : stroke, document.HitTest(point, 0)), what);

            // The stroke on top is the one that shows of two, and neither reaches the item.
            PenAnnotation upper = Stroke(AnnotationLook.Current);
            document.Add(upper);
            Assert.True(ReferenceEquals(clear ? item : upper, document.HitTest(point, 0)), $"{what}, two strokes");

            // What is drawn over the stroke is met first, as ever.
            document.SendToBack(upper);
            document.SendToBack(stroke);
            Assert.True(ReferenceEquals(item.PaintedDistanceTo(point) <= 1e-9 ? item : upper, document.HitTest(point, 0)), $"{what}, drawn over them");

            // A stroke of 7.0.0 lies over everything before it, and so does the one next to an item that is not shown.
            document = AnnotationDocument.CreateFor(200, 200);
            document.Add(item);
            PenAnnotation classic = Stroke(AnnotationLook.Classic);
            document.Add(classic);
            Assert.True(ReferenceEquals(classic, document.HitTest(point, 0)), $"{what}, a stroke of 7.0.0");
            item.Opacity = 0;
            classic.Look = AnnotationLook.Current;
            Assert.True(ReferenceEquals(classic, document.HitTest(point, 0)), $"{what}, not shown");
        }
    }

    private static RectD Rounded(RectD rect) =>
        new(Math.Round(rect.X, 6), Math.Round(rect.Y, 6), Math.Round(rect.Width, 6), Math.Round(rect.Height, 6));

    private static AnnotationDocument Document(int look)
    {
        AnnotationDocument document = AnnotationDocument.CreateFor(400, 300);
        foreach (AnnotationItem item in new AnnotationItem[]
        {
            new RectangleAnnotation { Rect = new RectD(10, 10, 40, 30) },
            new EllipseAnnotation { Rect = new RectD(60, 10, 40, 30) },
            new PolylineAnnotation { Points = [new PointD(10, 60), new PointD(90, 80)] },
            new PenAnnotation { Points = [new PointD(10, 100), new PointD(90, 100)], IsHighlighter = true },
            new TextAnnotation { Rect = new RectD(10, 120, 80, 30), Text = "글자" },
            new TextAnnotation { Rect = new RectD(110, 120, 36, 36), Text = "3", IsStepNumber = true },
            new ImageAnnotation { Rect = new RectD(10, 170, 40, 30), AssetFileName = "a.png", SourceWidth = 40, SourceHeight = 30 },
            new BlurAnnotation { Rect = new RectD(60, 170, 40, 30) },
        })
        {
            item.Look = look;
            document.Add(item);
        }

        return document;
    }
}
