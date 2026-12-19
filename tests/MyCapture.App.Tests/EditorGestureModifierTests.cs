using System.Windows.Input;
using MyCapture.App.Editing;
using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;
using MyCapture.Core.Undo;
using Xunit;
using static MyCapture.App.Tests.EditorKeysTests;

namespace MyCapture.App.Tests;

public sealed class EditorGestureModifierTests
{
    private static AnnotationEditorController Create(EditorTool tool) =>
        new(AnnotationDocument.CreateFor(640, 360), new UndoStack()) { Tool = tool };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StationaryInkSwitchesPreviewWithoutInventingSamples(bool highlighter)
    {
        var c = Create(highlighter ? EditorTool.Highlighter : EditorTool.Pen);
        PointD[] path = [new(80, 100), new(120, 140), new(160, 110)];
        c.PointerDown(path[0]);
        c.UpdateGestureModifiers(true);
        var pen = Assert.IsType<PenAnnotation>(Assert.Single(c.Document.Items));
        Assert.Single(pen.Points);
        c.PointerMove(path[1], shift: true);
        c.PointerMove(path[2], shift: true);
        c.UpdateGestureModifiers(false);
        Assert.Equal(path, pen.Points);
        int paints = 0;
        c.VisualInvalidated += (_, _) => paints++;
        c.UpdateGestureModifiers(true);
        c.UpdateGestureModifiers(true);
        Assert.Equal(1, paints);
        PointD[] segment = [path[0], AnnotationGestureConstraints.Line(path[0], path[2])];
        Assert.Equal(segment, pen.Points);
        c.UpdateGestureModifiers(false);
        Assert.Equal(path, pen.Points);
        c.UpdateGestureModifiers(true);
        Assert.False(c.CanUndo);
        c.PointerUp(path[2], shift: true);
        Assert.Equal(segment, pen.Points);
        Assert.True(c.PerformUndo());
        Assert.Empty(c.Document.Items);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StationaryCreationAlternatesBetweenFreeShapeAndSquareOrCircle(bool ellipse)
    {
        var c = Create(ellipse ? EditorTool.Ellipse : EditorTool.Rectangle);
        PointD end = new(60, 120);
        c.PointerDown(new(100, 100));
        c.PointerMove(end);
        var shape = Assert.IsAssignableFrom<ShapeAnnotation>(Assert.Single(c.Document.Items));
        c.UpdateGestureModifiers(true);
        Assert.Equal(new RectD(60, 100, 40, 40), shape.Rect);
        c.UpdateGestureModifiers(false);
        Assert.Equal(new RectD(60, 100, 40, 20), shape.Rect);
        RectD preview = shape.Rect;
        c.PointerUp(end);
        Assert.Equal(preview, shape.Rect);
    }

    [Theory]
    [InlineData(ArrowHeadStyle.None)]
    [InlineData(ArrowHeadStyle.End)]
    public void LineCreationAndEndpointResizeReevaluateTheSameRawPosition(ArrowHeadStyle heads)
    {
        var c = Create(EditorTool.Arrow);
        c.ApplyArrowHeads(heads);
        PointD start = new(100, 100), end = new(180, 160);
        c.PointerDown(start);
        c.PointerMove(end);
        var line = Assert.IsType<PolylineAnnotation>(Assert.Single(c.Document.Items));
        c.UpdateGestureModifiers(true);
        Assert.Equal(AnnotationGestureConstraints.Line(start, end), line.Points[1]);
        c.UpdateGestureModifiers(false);
        Assert.Equal(end, line.Points[1]);
        c.PointerUp(end);
        c.Tool = EditorTool.Select;
        c.SetSelected(line);
        c.PointerDown(end);
        PointD moved = new(190, 116);
        c.PointerMove(moved);
        c.UpdateGestureModifiers(true);
        Assert.Equal(AnnotationGestureConstraints.Line(start, moved), line.Points[1]);
        c.UpdateGestureModifiers(false);
        Assert.Equal(moved, line.Points[1]);
        c.CancelGesture();
        Assert.Equal(end, line.Points[1]);
    }

    [Fact]
    public void ShiftOnBodyStillTogglesAndMovingAGroupCanLockAndReleaseWithoutPointerInput()
    {
        var c = Create(EditorTool.Select);
        var first = new RectangleAnnotation { Rect = new(100, 100, 100, 50), Fill = ColorRgba.Black };
        var second = new RectangleAnnotation { Rect = new(300, 100, 100, 50), Fill = ColorRgba.Black };
        c.Document.Add(first);
        c.Document.Add(second);
        c.SetSelected(first);
        Assert.Equal(PointerAction.ToggleSelection, c.ResolvePointerIntent(first.Rect.Center, shift: true).Action);
        Assert.Equal(PointerAction.ToggleSelection, c.ResolvePointerIntent(first.Rect.TopLeft, shift: true, control: true).Action);
        c.PointerDown(second.Rect.Center, shift: true);
        c.PointerUp(second.Rect.Center, shift: true);
        Assert.Equal(2, c.SelectedItems.Count);
        c.PointerDown(first.Rect.Center);
        PointD moved = first.Rect.Center.Offset(40, 10);
        c.PointerMove(moved);
        c.UpdateGestureModifiers(true);
        Assert.Equal(new PointD(140, 100), first.Rect.TopLeft);
        Assert.Equal(new PointD(340, 100), second.Rect.TopLeft);
        c.UpdateGestureModifiers(false);
        Assert.Equal(new PointD(140, 110), first.Rect.TopLeft);
        Assert.Equal(new PointD(340, 110), second.Rect.TopLeft);
        c.PointerUp(moved);
        Assert.True(c.PerformUndo());
        Assert.Equal(new PointD(100, 100), first.Rect.TopLeft);
        Assert.Equal(new PointD(300, 100), second.Rect.TopLeft);
        Assert.False(c.CanUndo);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShiftSideResizeAndAltCenterResizeUseTheOriginalBox(bool ellipse)
    {
        var c = Create(EditorTool.Select);
        ShapeAnnotation shape = ellipse ? new EllipseAnnotation() : new RectangleAnnotation();
        RectD before = shape.Rect = new(100, 100, 100, 50);
        c.Document.Add(shape);
        c.SetSelected(shape);
        c.PointerDown(new(203, 125), shift: true);
        Assert.True(c.IsResizingShape);
        PointD end = new(243, 140);
        c.PointerMove(end, shift: true);
        Assert.Equal(new RectD(100, 90, 140, 70), shape.Rect);
        c.UpdateGestureModifiers(false);
        Assert.Equal(new RectD(100, 100, 140, 50), shape.Rect);
        c.UpdateGestureModifiers(false, alt: true);
        Assert.Equal(new RectD(60, 100, 180, 50), shape.Rect);
        c.UpdateGestureModifiers(true, alt: true);
        Assert.Equal(new RectD(60, 80, 180, 90), shape.Rect);
        RectD preview = shape.Rect;
        c.PointerUp(end, shift: true, alt: true);
        Assert.Equal(preview, shape.Rect);
        Assert.True(c.PerformUndo());
        Assert.Equal(before, shape.Rect);
        Assert.False(c.CanUndo);
        Assert.True(c.PerformRedo());
        Assert.Equal(preview, shape.Rect);
    }

    [Fact]
    public void WindowKeyDownAndUpChangeCornerPreviewAndEscapeRestoresBeforeMouseUp() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        var editor = host.Editor;
        var c = Controller(editor);
        editor.ShortcutActions[nameof(EditorTool.Select)]();
        RectD before = new(100, 100, 100, 50);
        var shape = new RectangleAnnotation { Rect = before };
        c.Document.Add(shape);
        c.SetSelected(shape);
        host.Window.UpdateLayout();
        editor.SimulatePointerDown(editor.ViewportPointOf(before.BottomRight));
        var end = editor.ViewportPointOf(new PointD(230, 180));
        editor.SimulatePointerMove(end, true);
        RectD free = shape.Rect;
        using (new ThreadKeyboardModifierScope(ModifierKeys.Shift))
        {
            Press(editor, Key.LeftShift, ime: false);
            Assert.Equal(before.X, shape.Rect.X, 6);
            Assert.Equal(before.Y, shape.Rect.Y, 6);
            Assert.Equal(2, shape.Rect.Width / shape.Rect.Height, 6);
        }
        using (new ThreadKeyboardModifierScope())
            editor.RaiseEvent(KeyArgs(editor, Key.LeftShift, false, Keyboard.PreviewKeyUpEvent));
        Assert.Equal(free, shape.Rect);
        using (new ThreadKeyboardModifierScope(ModifierKeys.Alt))
        {
            Press(editor, Key.LeftAlt, ime: false);
            Assert.Equal(before.Center.X, shape.Rect.Center.X, 6);
            Assert.Equal(before.Center.Y, shape.Rect.Center.Y, 6);
            Assert.Equal(160, shape.Rect.Width, 6);
            Assert.Equal(110, shape.Rect.Height, 6);
        }
        using (new ThreadKeyboardModifierScope(ModifierKeys.Alt | ModifierKeys.Shift))
        {
            Press(editor, Key.LeftShift, ime: false);
            Assert.Equal(2, shape.Rect.Width / shape.Rect.Height, 6);
            Assert.Equal(before.Center.X, shape.Rect.Center.X, 6);
            Assert.Equal(before.Center.Y, shape.Rect.Center.Y, 6);
            Assert.True(Press(editor, Key.Escape, ime: false));
        }
        Assert.Equal(before, shape.Rect);
        Assert.Same(shape, c.Selected);
        editor.SimulatePointerUp(end, shift: true, alt: true);
        Assert.Equal(before, shape.Rect);
        Assert.False(c.CanUndo);
    });
}
