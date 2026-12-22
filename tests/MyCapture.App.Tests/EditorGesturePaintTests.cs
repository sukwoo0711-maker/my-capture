using System.Windows.Media;
using System.Windows.Threading;
using MyCapture.App.Editing;
using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;
using Xunit;
using static MyCapture.App.Tests.EditorKeysTests;

namespace MyCapture.App.Tests;

public sealed class EditorGesturePaintTests
{
    [Theory]
    [InlineData((int)EditorTool.Pen)]
    [InlineData((int)EditorTool.Highlighter)]
    public void BurstRecordsEveryPointAndPausePaintsTheLastOneBeforeRelease(int tool) => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        host.Window.ConfirmClose = () => EditorCloseChoice.DontSave;
        var editor = host.Editor;
        var controller = Controller(editor);
        var surface = Field<AnnotationEditorSurface>(editor, "_surface");
        editor.ShortcutActions[((EditorTool)tool).ToString()]();
        host.Window.UpdateLayout();
        PointD At(int i) => new(60 + 3 * i, 120 + 10 * (i % 3));
        editor.SimulatePointerDown(editor.ViewportPointOf(At(0)));
        host.Window.UpdateLayout();
        int before = surface.RenderPasses;
        var stroke = Assert.IsType<PenAnnotation>(Assert.Single(controller.Document.Items));
        var cursor = editor.CanvasCursor;

        for (int i = 1; i <= 64; i++)
        {
            editor.SimulatePointerMove(editor.ViewportPointOf(At(i)), true);
            host.Window.UpdateLayout();
            if (i == 1) Assert.True(surface.RenderPasses > before);
            Assert.Equal(i + 1, stroke.Points.Count);
            Assert.True(stroke.Points[^1].DistanceTo(At(i)) < 1e-6);
        }
        Assert.InRange(surface.RenderPasses - before, 1, 63);
        Assert.Same(cursor, editor.CanvasCursor);
        // A stationary pointer does not send another move to flush the pending paint.
        int last = 64;
        while (Field<DispatcherTimer?>(surface, "_gestureTimer")?.IsEnabled != true && last < 80)
            editor.SimulatePointerMove(editor.ViewportPointOf(At(++last)), true);
        var timer = Assert.IsType<DispatcherTimer>(Field<DispatcherTimer?>(surface, "_gestureTimer"));
        Assert.True(timer.IsEnabled);
        int prior = surface.RenderPasses;
        WindowDetectOverlayTests.PumpUntil(() => !timer.IsEnabled && surface.RenderPasses > prior);
        Assert.True(controller.IsDrawingStroke);
        Assert.Equal(last + 1, stroke.Points.Count);
        AssertFootprintAt(At(last));
        Assert.False(controller.CanUndo);
        editor.SimulatePointerUp(editor.ViewportPointOf(At(90)));
        host.Window.UpdateLayout();
        Assert.False(timer.IsEnabled);
        AssertFootprintAt(At(90));
        Assert.True(stroke.Points[^1].DistanceTo(At(90)) < 1e-6);
        Assert.True(controller.PerformUndo());
        Assert.Empty(controller.Document.Items);
        Assert.True(controller.PerformRedo());
        Assert.Same(stroke, Assert.Single(controller.Document.Items));

        void AssertFootprintAt(PointD point)
        {
            var layer = Assert.IsType<DrawingVisual>(VisualTreeHelper.GetChild(surface, 1));
            var bounds = layer.ContentBounds;
            var expected = surface.ToSurfacePoint(point);
            Assert.False(bounds.IsEmpty);
            Assert.InRange(Math.Abs(bounds.Left + bounds.Width / 2 - expected.X), 0, 0.25);
            Assert.InRange(Math.Abs(bounds.Top + bounds.Height / 2 - expected.Y), 0, 0.25);
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ShapeResizeUpdatesEverySampleAndReleaseOrCancelFlushesThePreview(bool cancel) => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        host.Window.ConfirmClose = () => EditorCloseChoice.DontSave;
        var editor = host.Editor;
        var controller = Controller(editor);
        var surface = Field<AnnotationEditorSurface>(editor, "_surface");
        var before = new RectD(70, 80, 120, 100);
        var box = new RectangleAnnotation { Rect = before };
        controller.Document.Add(box);
        editor.ShortcutActions[EditorTool.Select.ToString()]();
        controller.SetSelected(box);
        host.Window.UpdateLayout();
        editor.SimulatePointerDown(editor.ViewportPointOf(new PointD(before.Right, before.Bottom)));
        Assert.True(controller.IsResizingShape);
        int repaints = 0;
        controller.VisualInvalidated += (_, _) => repaints++;
        int passes = surface.RenderPasses;
        for (int i = 1; i <= 64; i++)
        {
            var p = new PointD(before.Right + i, before.Bottom + i);
            editor.SimulatePointerMove(editor.ViewportPointOf(p), true);
            editor.SimulatePointerMove(editor.ViewportPointOf(p), true);
            host.Window.UpdateLayout();
            Assert.Equal(p.X, box.Rect.Right, 6);
            Assert.Equal(p.Y, box.Rect.Bottom, 6);
        }
        Assert.Equal(64, repaints);
        Assert.InRange(surface.RenderPasses - passes, 1, 63);
        var timer = Assert.IsType<DispatcherTimer>(Field<DispatcherTimer?>(surface, "_gestureTimer"));
        passes = surface.RenderPasses;
        if (cancel) controller.CancelGesture();
        else editor.SimulatePointerUp(editor.ViewportPointOf(new PointD(290, 265)));
        host.Window.UpdateLayout();
        Assert.True(surface.RenderPasses > passes);
        Assert.False(timer.IsEnabled);
        Assert.False(controller.IsResizingShape);
        if (cancel)
        {
            Assert.Equal(before, box.Rect);
            Assert.False(controller.CanUndo);
        }
        else
        {
            RectD after = box.Rect;
            Assert.Equal(290, after.Right, 6);
            Assert.Equal(265, after.Bottom, 6);
            Assert.True(controller.PerformUndo());
            Assert.Equal(before, box.Rect);
            Assert.False(controller.CanUndo);
            Assert.True(controller.PerformRedo());
            Assert.Equal(after, box.Rect);
        }
    });
}
