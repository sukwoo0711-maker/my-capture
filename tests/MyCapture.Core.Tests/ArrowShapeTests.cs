using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;
using Xunit;

namespace MyCapture.Core.Tests;

public sealed class ArrowShapeTests
{
    [Fact]
    public void AnArrowWidensFromItsTailToAHeadThatFollowsTheStroke()
    {
        ArrowShape shape = ArrowShape.Of(Arrow(3, new(0, 0), new(100, 0)));

        PointD[] head = Assert.Single(shape.Heads);
        AssertPoints([new(100, 0), new(85, 7.2), new(87.7, 2.25), new(87.7, -2.25), new(85, -7.2)], head);
        PointD[] outline = Assert.Single(shape.Outlines);
        Assert.Equal(-0.9, outline.Min(point => point.X), 6);
        Assert.Equal(0.9, outline.Where(point => point.X <= 1e-9).Max(point => point.Y), 6);
        Assert.Equal(1.5, shape.Soft);
        Assert.Empty(shape.Bend);
    }

    [Fact]
    public void AnArrowTooShortForItsHeadShrinksAsAWhole()
    {
        ArrowShape shape = ArrowShape.Of(Arrow(3, new(0, 0), new(10, 0)));

        // Nine of the ten pixels are head: three fifths of the full one, and so is everything else.
        AssertPoints([new(10, 0), new(1, 4.32), new(2.62, 1.35), new(2.62, -1.35), new(1, -4.32)], Assert.Single(shape.Heads));
        Assert.Equal(0.9, shape.Soft, 6);
    }

    [Fact]
    public void AnArrowWithoutLengthCoversNothing()
    {
        PolylineAnnotation dot = Arrow(3, new(5, 5), new(5, 5));

        Assert.Empty(ArrowShape.Of(dot).Outlines);
        Assert.Equal(double.PositiveInfinity, ArrowShape.Of(dot).DistanceTo(new PointD(5, 5)));
    }

    [Fact]
    public void AHeadAtTheStartIsTheSameArrowDrawnTheOtherWay()
    {
        PolylineAnnotation back = Arrow(4, new(120, 40), new(20, 10));
        PolylineAnnotation there = Arrow(4, new(20, 10), new(120, 40));
        there.HeadAtStart = true;
        there.HeadAtEnd = false;

        AssertPoints(Assert.Single(ArrowShape.Of(back).Outlines), Assert.Single(ArrowShape.Of(there).Outlines));
    }

    [Fact]
    public void TwoHeadsShareAShaftOfOneWidth()
    {
        PolylineAnnotation line = Arrow(3, new(0, 0), new(100, 0));
        line.HeadAtStart = true;
        ArrowShape shape = ArrowShape.Of(line);

        Assert.Equal(2, shape.Heads.Count);
        PointD[] outline = Assert.Single(shape.Outlines);
        Assert.Equal(10, outline.Length);
        Assert.Equal(4, outline.Count(point => Math.Abs(Math.Abs(point.Y) - 1.5) < 1e-9));
        Assert.Equal(0, shape.DistanceTo(new PointD(50, 2.2)));
        Assert.Equal(0.75, shape.DistanceTo(new PointD(50, 3)), 6);
    }

    [Fact]
    public void ABentArrowKeepsOneWidthAlongItsWayAndItsShaftEndsInsideItsHead()
    {
        PolylineAnnotation line = Arrow(3, new(0, 0), new(100, 0), new(100, 80));
        ArrowShape shape = ArrowShape.Of(line);

        Assert.Equal(3, shape.BendWidth);
        Assert.Equal([new PointD(0, 0), new PointD(100, 0)], shape.Bend.Take(2));
        Assert.InRange(shape.Bend[2].Y, 80 - 15 + 0.1, 80 - 10);
        Assert.Equal(0, shape.DistanceTo(new PointD(50, 2.2)));
        Assert.Equal(0, shape.DistanceTo(new PointD(94, 66)));
        Assert.True(shape.DistanceTo(new PointD(94, 40)) > 3);
    }

    [Fact]
    public void APointIsMeasuredToTheArrowAsItIsPainted()
    {
        PolylineAnnotation current = Arrow(3, new(0, 0), new(100, 0)), classic = Arrow(3, new(0, 0), new(100, 0));
        classic.Look = AnnotationLook.Classic;

        // A wing of the head, beyond the small triangle of the classic look.
        var wing = new PointD(86.5, 6.5);
        Assert.Equal(0, current.PaintedDistanceTo(wing));
        Assert.True(classic.PaintedDistanceTo(wing) > 1);
        // Beside the thin tail, and far away.
        Assert.InRange(current.PaintedDistanceTo(new PointD(10, 3)), 1.1, 1.3);
        Assert.InRange(current.PaintedDistanceTo(new PointD(50, 60)), 40, 60);
    }

    [Theory]
    [InlineData(200, 312)]
    [InlineData(300, 320)]
    [InlineData(300, 335)]
    [InlineData(440, 336)]
    public void ADistanceTheCallerCaresAboutIsTheOneToTheArrowAndNotToItsReach(double x, double y)
    {
        PolylineAnnotation thick = Arrow(12, new(100, 300), new(500, 300));
        var point = new PointD(x, y);
        double painted = ArrowShape.Of(thick).DistanceTo(point);
        Assert.True(painted > 0);

        Assert.Equal(painted, thick.PaintedDistanceTo(point, within: 60));
        // Nobody asking for less than that is told it is any nearer.
        foreach (double within in new[] { 0.0, 4, 6, 9 })
            Assert.Equal(painted <= within, thick.PaintedDistanceTo(point, within) <= within);
    }

    private static PolylineAnnotation Arrow(double thickness, params PointD[] points) => new()
    {
        Points = [.. points], StrokeThickness = thickness, HeadAtEnd = true, Look = AnnotationLook.Current,
    };

    private static void AssertPoints(IReadOnlyList<PointD> expected, IReadOnlyList<PointD> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
            Assert.True(expected[i].DistanceTo(actual[i]) < 1e-6, $"Point {i} is {actual[i]}, expected {expected[i]}.");
    }
}
