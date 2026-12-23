using MyCapture.App.Editing;
using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;
using MyCapture.Core.Undo;
using Xunit;
using static MyCapture.App.Tests.EditorKeysTests;

namespace MyCapture.App.Tests;

public sealed class EditorPrecisionSelectionTests
{
    private static AnnotationEditorController Create(double scale = 1) =>
        new(AnnotationDocument.CreateFor(1600, 900), new UndoStack())
        {
            Tool = EditorTool.Select, DipPerPixel = scale,
        };

    [Theory]
    [InlineData(.25)]
    [InlineData(1)]
    [InlineData(4)]
    public void SixDipToleranceStartsAtTheVisibleStrokeAtEveryZoom(double scale)
    {
        var c = Create(scale);
        var box = new RectangleAnnotation { Rect = new(100, 100, 200, 120), StrokeThickness = 1 };
        var pen = new PenAnnotation { Points = [new(100, 320), new(300, 320)], StrokeThickness = 1 };
        c.Document.Add(box);
        c.Document.Add(pen);
        foreach (AnnotationItem item in new AnnotationItem[] { box, pen })
        {
            PointD edge = new(200, item.Bounds.Top - .5);
            Assert.Same(item, c.ResolvePointerIntent(edge.Offset(0, -5.9 / scale)).Target);
            Assert.Null(c.ResolvePointerIntent(edge.Offset(0, -6.1 / scale)).Target);
        }
    }

    [Theory]
    [InlineData(.25)]
    [InlineData(1)]
    [InlineData(4)]
    public void TinyOutlinesExposeTheBodyAndShortLinesKeepBothEndpoints(double scale)
    {
        var c = Create(scale);
        ShapeAnnotation item = new EllipseAnnotation { Rect = new(150, 150, 22 / scale, 22 / scale), StrokeThickness = 1 };
        c.Document.Add(item);
        PointD center = item.Rect.Center;
        Assert.Same(item, c.ResolvePointerIntent(center).Target);
        c.SetSelected(item);
        PointD inside = center.Offset(5 / scale, 0);
        Assert.Equal(PointerAction.Move, c.ResolvePointerIntent(inside).Action);
        c.PointerDown(inside);
        c.PointerUp(inside.Offset(.5 / scale, 0));
        Assert.Equal(center.X + .5 / scale, item.Rect.Center.X, 7);
        foreach (var h in c.GetSelectionHandles(scale))
            Assert.Equal(h.Handle, c.ResolvePointerIntent(h.Position).Handle);

        var line = PolylineAnnotation.CreateLine(new(450, 200), new(450 + 5 / scale, 200), ColorRgba.Black, 1);
        c.Document.Add(line);
        c.SetSelected(line);
        Assert.Equal(PointerAction.Move, c.ResolvePointerIntent(line.Bounds.Center).Action);
        Assert.Equal(ResizeHandle.LineStart, c.ResolvePointerIntent(line.Points[0]).Handle);
        Assert.Equal(ResizeHandle.LineEnd, c.ResolvePointerIntent(line.Points[1]).Handle);
    }

    [Theory]
    [InlineData(.25)]
    [InlineData(1)]
    [InlineData(4)]
    public void StationaryReleasesCyclePaintOrderWithoutMovingItemsOrHijackingTheNextDrag(double scale)
    {
        var c = Create(scale);
        RectD rect = new(100, 100, 400, 240);
        var bottom = new RectangleAnnotation { Rect = rect, Fill = ColorRgba.White };
        var middle = new EllipseAnnotation { Rect = rect, Fill = ColorRgba.Black };
        var top = new RectangleAnnotation { Rect = rect, Fill = ColorRgba.White };
        c.Document.Add(bottom);
        c.Document.Add(middle);
        c.Document.Add(top);
        PointD p = rect.Center;
        foreach (var expected in new AnnotationItem[] { top, middle, bottom, top, middle })
        {
            var before = c.Selected;
            c.PointerDown(p);
            Assert.Same(before ?? top, c.Selected);
            c.PointerMove(p);
            c.PointerUp(p);
            Assert.Same(expected, c.Selected);
            Assert.False(c.CanUndo);
        }
        c.PointerDown(p);
        c.PointerUp(p.Offset(1 / scale, 0));
        Assert.Same(middle, c.Selected);
        Assert.Equal(rect.X + 1 / scale, middle.Rect.X);
        Assert.Equal(rect, top.Rect);
        Assert.Equal(rect, bottom.Rect);
        Assert.True(c.PerformUndo());
        Assert.Equal(rect, middle.Rect);
        Assert.False(c.CanUndo);
        c.PointerDown(p);
        c.PointerUp(p);
        Assert.Same(top, c.Selected);
    }

    [Fact]
    public void DoubleClickEditsCaptionInsteadOfCyclingToTheShapeBehindIt()
    {
        var c = Create();
        var box = new RectangleAnnotation { Rect = new(100, 100, 240, 100), Fill = ColorRgba.Black };
        var text = new TextAnnotation { Rect = box.Rect, Text = "Caption" };
        c.Document.Add(box);
        c.Document.Add(text);
        c.PointerDown(box.Rect.Center);
        c.PointerUp(box.Rect.Center);
        Assert.Same(text, c.BeginTextAtPointer(box.Rect.Center, 2, shift: false));
        Assert.Same(text, c.Selected);
        Assert.False(c.CanUndo);
    }

    [Fact]
    public void ANumberAndACaptionTakeThePressOnTopOfAHighlighterStrokeDrawnAfterThem()
    {
        var c = Create();
        var number = new TextAnnotation { IsStepNumber = true, Rect = new(100, 100, 40, 40), Text = "1", Background = ColorRgba.Black, Look = AnnotationLook.Current };
        var caption = new TextAnnotation { Rect = new(200, 100, 120, 40), Text = "Caption", Look = AnnotationLook.Current };
        var stroke = new PenAnnotation { IsHighlighter = true, Points = [new(60, 120), new(400, 120)], StrokeThickness = 30, Look = AnnotationLook.Current };
        foreach (AnnotationItem item in new AnnotationItem[] { number, caption, stroke }) c.Document.Add(item);

        foreach (TextAnnotation item in new[] { number, caption })
        {
            PointD p = item.Rect.Center;
            // Another click on the same spot still reaches the stroke under it.
            foreach (AnnotationItem expected in new AnnotationItem[] { item, stroke, item })
            {
                c.PointerDown(p);
                c.PointerUp(p);
                Assert.Same(expected, c.Selected);
            }
        }

        c.SetSelected(null);
        Assert.Same(stroke, c.ResolvePointerIntent(new(170, 120)).Target);
        Assert.Same(caption, c.BeginTextAtPointer(caption.Rect.Center, 2, shift: false));
    }

    [Fact]
    public void ExtraHandleReachGivesWayToVisibleNeighbourWhileTheHandleItselfResizes()
    {
        var c = Create();
        var box = new RectangleAnnotation { Rect = new(100, 100, 240, 100) };
        // The square reaches about four and a half DIP from its centre, and a press near it eight.
        double square = PointerIntentGeometry.SelectionFrame(box, c.DipPerPixel).Right, beyond = square + 6.5;
        var line = PolylineAnnotation.CreateLine(new(beyond, 100), new(beyond, 200), ColorRgba.Black, 1);
        c.Document.Add(box);
        c.SetSelected(box);
        Assert.Equal(ResizeHandle.MiddleRight, c.ResolvePointerIntent(new(beyond, 150)).Handle);
        c.Document.Add(line);
        Assert.Equal(ResizeHandle.MiddleRight, c.ResolvePointerIntent(new(square, 150)).Handle);
        Assert.Same(line, c.ResolvePointerIntent(new(beyond, 150)).Target);
        Assert.Equal(PointerAction.Move, c.ResolvePointerIntent(new(beyond, 150)).Action);
    }

    [Fact]
    public void ShiftCornerUsesLargerRelativeChangeAndReleasingRestoresThePointer()
    {
        var c = Create();
        var box = new RectangleAnnotation { Rect = new(100, 100, 200, 100) };
        c.Document.Add(box);
        c.SetSelected(box);
        c.PointerDown(box.Rect.BottomRight);
        c.PointerMove(new(380, 216), shift: true);
        Assert.Equal(new RectD(100, 100, 280, 140), box.Rect);
        c.UpdateGestureModifiers(false);
        Assert.Equal(new RectD(100, 100, 280, 116), box.Rect);
        c.PointerMove(new(320, 250), shift: true);
        Assert.Equal(new RectD(100, 100, 300, 150), box.Rect);
        c.CancelGesture();
        Assert.Equal(new RectD(100, 100, 200, 100), box.Rect);
    }

    [Fact]
    public void FullyTransparentTinyBodiesCannotBePickedOrCycledTo()
    {
        var c = Create();
        RectD rect = new(150, 150, 10, 10);
        c.Document.Add(new RectangleAnnotation { Rect = rect, Stroke = ColorRgba.Transparent });
        c.Document.Add(new EllipseAnnotation { Rect = rect, StrokeThickness = 0 });
        Assert.Null(c.HitTest(rect.Center));
        var visible = new RectangleAnnotation { Rect = rect, Fill = ColorRgba.Black };
        c.Document.Add(visible);
        for (int i = 0; i < 2; i++)
        {
            c.PointerDown(rect.Center);
            c.PointerUp(rect.Center);
            Assert.Same(visible, c.Selected);
        }
    }

    [Fact]
    public void RatioLockedCornerShrinksThroughAnchorEvenWhenTheOtherAxisHasGrown()
    {
        var c = Create();
        var box = new RectangleAnnotation { Rect = new(100, 100, 100, 50) };
        c.Document.Add(box);
        c.SetSelected(box);
        c.PointerDown(box.Rect.BottomRight);
        c.PointerMove(new(101, 250), shift: true);
        Assert.Equal(100, box.Rect.Left, 6);
        Assert.InRange(box.Rect.Width, 1, 2);
        c.PointerMove(new(100, 250), shift: true);
        Assert.Equal(new RectD(100, 100, 0, 0), box.Rect);
        c.PointerMove(new(99, 250), shift: true);
        Assert.Equal(100, box.Rect.Right, 6);
        Assert.InRange(box.Rect.Width, 1, 2);
        Assert.Equal(2, box.Rect.Width / box.Rect.Height, 6);
        Assert.Equal(ResizeHandle.BottomLeft, c.ActivePointerIntent?.Handle);
        c.PointerMove(new(350, 99), shift: true);
        Assert.Equal(100, box.Rect.Bottom, 6);
        Assert.InRange(box.Rect.Height, 1, 2);
        c.CancelGesture();
        Assert.Equal(new RectD(100, 100, 100, 50), box.Rect);
    }

    [Fact]
    public void CrossingAxesFlipsTheLiveCursorWhileTheOriginalAnchorStaysFixed() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        var editor = host.Editor;
        var c = Controller(editor);
        editor.ShortcutActions[nameof(EditorTool.Select)]();
        var box = new RectangleAnnotation { Rect = new(100, 100, 200, 100) };
        c.Document.Add(box);
        c.SetSelected(box);
        host.Window.UpdateLayout();
        editor.SimulatePointerDown(editor.ViewportPointOf(box.Rect.BottomRight));
        editor.SimulatePointerMove(editor.ViewportPointOf(new(80, 140)), true);
        Assert.Equal(ResizeHandle.BottomLeft, c.ActivePointerIntent?.Handle);
        Assert.Equal(EditorCursorKind.ResizeNortheastSouthwest, editor.CanvasCursorKind);
        Assert.Equal(100, box.Rect.Right, 6);
        Assert.Equal(100, box.Rect.Top, 6);
        editor.SimulatePointerMove(editor.ViewportPointOf(new(80, 70)), true);
        Assert.Equal(ResizeHandle.TopLeft, c.ActivePointerIntent?.Handle);
        Assert.Equal(EditorCursorKind.ResizeNorthwestSoutheast, editor.CanvasCursorKind);
        Assert.Equal(100, box.Rect.Right, 6);
        Assert.Equal(100, box.Rect.Bottom, 6);
        c.CancelGesture();
        Assert.Equal(new RectD(100, 100, 200, 100), box.Rect);
    });
}
