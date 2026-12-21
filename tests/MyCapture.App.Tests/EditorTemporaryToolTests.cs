using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MyCapture.App.Editing;
using MyCapture.Core.Annotations;
using MyCapture.Core.Localization;
using MyCapture.Core.Primitives;
using Xunit;
using static MyCapture.App.Tests.EditorKeysTests;

namespace MyCapture.App.Tests;

public sealed class EditorTemporaryToolTests
{
    private static bool Route(AnnotationEditorControl editor, Key key, int time, bool up = false,
        ModifierKeys modifiers = ModifierKeys.None, bool repeat = false)
    {
        using var keys = new ThreadKeyboardModifierScope(modifiers);
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(editor)!, time, key)
        {
            RoutedEvent = up ? Keyboard.PreviewKeyUpEvent : Keyboard.PreviewKeyDownEvent,
        };
        if (repeat)
            typeof(KeyEventArgs).GetMethod("SetRepeat", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(args, [true]);
        editor.RaiseEvent(args);
        return args.Handled;
    }

    [Theory]
    [InlineData(Key.V, ModifierKeys.None, "Select")]
    [InlineData(Key.E, ModifierKeys.Shift, "Eraser")]
    public void TapSwitchesImmediatelyAndLongHoldRestoresThePreviousBrush(Key key, ModifierKeys modifiers, string tool) =>
        StaTestHost.Run(() =>
        {
            using var host = EditorWindowHost.Create();
            var editor = host.Editor;
            var c = Controller(editor);
            editor.ShortcutActions[nameof(EditorTool.Highlighter)]();
            c.HighlighterThickness = 32;
            Assert.True(Route(editor, key, 10, modifiers: modifiers));
            Assert.Equal(tool, c.Tool.ToString());
            Assert.True(editor.ToolButton(c.Tool).IsChecked);
            Assert.True(Route(editor, key, 90, up: true));
            Assert.Equal(tool, c.Tool.ToString());
            editor.ShortcutActions[nameof(EditorTool.Highlighter)]();
            Assert.True(Route(editor, key, 100, modifiers: modifiers));
            Assert.Equal(tool, c.Tool.ToString());
            Assert.True(Route(editor, key, 500, up: true));
            Assert.Equal(EditorTool.Highlighter, c.Tool);
            Assert.Equal(32, c.HighlighterThickness);
            Assert.True(editor.ToolButton(EditorTool.Highlighter).IsChecked);
            Assert.False(c.CanUndo);
        });

    [Fact]
    public void EraserAutorepeatWithoutShiftAndKeyUpDuringDragKeepOneUndoableErase() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        host.Window.ConfirmClose = () => EditorCloseChoice.DontSave;
        var editor = host.Editor;
        var c = Controller(editor);
        editor.ShortcutActions[nameof(EditorTool.Pen)]();
        var item = new RectangleAnnotation { Rect = new(120, 90, 140, 100), Fill = ColorRgba.Black };
        c.Document.Add(item);
        Assert.True(Route(editor, Key.E, 10, modifiers: ModifierKeys.Shift));
        Assert.True(Route(editor, Key.E, 20, repeat: true));
        Assert.Equal(EditorTool.Eraser, c.Tool);
        var at = editor.ViewportPointOf(item.Rect.Center);
        editor.SimulatePointerDown(at);
        Assert.Empty(c.Document.Items);
        Assert.True(Route(editor, Key.E, 30, up: true));
        Assert.Equal(EditorTool.Eraser, c.Tool);
        editor.SimulatePointerUp(at);
        Assert.Equal(EditorTool.Pen, c.Tool);
        Assert.Empty(c.Document.Items);
        Assert.True(c.PerformUndo());
        Assert.Same(item, Assert.Single(c.Document.Items));
        Assert.False(c.CanUndo);
        Assert.True(Route(editor, Key.E, 40));
        Assert.Equal(EditorTool.Ellipse, c.Tool);
    });

    [Fact]
    public void BriefSelectGestureMovesAnItemAndEscapeCancelsTheNextOne() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        host.Window.ConfirmClose = () => EditorCloseChoice.DontSave;
        var editor = host.Editor;
        var c = Controller(editor);
        editor.ShortcutActions[nameof(EditorTool.Pen)]();
        var item = new RectangleAnnotation { Rect = new(120, 90, 140, 100), Fill = ColorRgba.Black };
        c.Document.Add(item);
        Assert.True(Route(editor, Key.V, 10));
        editor.SimulatePointerDown(editor.ViewportPointOf(item.Rect.Center));
        editor.SimulatePointerUp(editor.ViewportPointOf(item.Rect.Center.Offset(30, 10)));
        Assert.Equal(EditorTool.Select, c.Tool);
        Assert.True(Route(editor, Key.V, 80, up: true));
        Assert.Equal(EditorTool.Pen, c.Tool);
        Assert.Equal(150, item.Rect.X, 6);
        RectD before = item.Rect;
        Assert.True(Route(editor, Key.V, 100));
        editor.SimulatePointerDown(editor.ViewportPointOf(item.Rect.Center));
        editor.SimulatePointerMove(editor.ViewportPointOf(item.Rect.Center.Offset(20, 20)), true);
        Assert.True(Route(editor, Key.Escape, 120));
        Assert.Equal(before, item.Rect);
        Assert.Equal(EditorTool.Pen, c.Tool);
        Assert.True(c.PerformUndo());
        Assert.Equal(120, item.Rect.X, 6);
        Assert.False(c.CanUndo);
    });

    [Fact]
    public void SpaceDragMovesOnlyTheFrameAndEscapeReturnsToTheLastPan() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        var editor = host.Editor;
        var c = Controller(editor);
        var surface = Field<AnnotationEditorSurface>(editor, "_surface");
        editor.ShortcutActions[nameof(EditorTool.Pen)]();
        host.Window.UpdateLayout();
        PointD pixel = new(160, 120);
        var at = editor.ViewportPointOf(pixel);
        var delta = new Vector(40, 20);
        Point origin = surface.FrameOrigin;
        Assert.True(Route(editor, Key.Space, 1));
        Assert.Same(Cursors.Hand, editor.CanvasCursor);
        editor.SimulatePointerDown(at);
        editor.SimulatePointerMove(at + delta, true);
        Assert.True(Route(editor, Key.Space, 12, up: true));
        editor.SimulatePointerUp(at + delta);
        Assert.InRange(Math.Abs(surface.FrameOrigin.X - origin.X - delta.X), 0, .5);
        Assert.InRange(Math.Abs(surface.FrameOrigin.Y - origin.Y - delta.Y), 0, .5);
        Assert.Equal(pixel, surface.ToImagePoint(surface.ToSurfacePoint(pixel)));
        Point after = surface.FrameOrigin;
        Assert.True(Route(editor, Key.Space, 20));
        editor.SimulatePointerDown(at);
        editor.SimulatePointerMove(at - delta, true);
        Assert.True(Route(editor, Key.Escape, 30));
        Assert.Equal(after, surface.FrameOrigin);
        Assert.Equal(EditorTool.Pen, c.Tool);
        Assert.NotSame(Cursors.Hand, editor.CanvasCursor);
        Assert.Empty(c.Document.Items);
        Assert.False(c.CanUndo);
    });

    [Fact]
    public void LostWindowActivationCancelsAProvisionalEraseAndRestoresTheTool() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        var editor = host.Editor;
        var c = Controller(editor);
        editor.ShortcutActions[nameof(EditorTool.Pen)]();
        var item = new RectangleAnnotation { Rect = new(100, 100, 120, 100), Fill = ColorRgba.Black };
        c.Document.Add(item);
        Assert.True(Route(editor, Key.E, 10, modifiers: ModifierKeys.Shift));
        editor.SimulatePointerDown(editor.ViewportPointOf(item.Rect.Center));
        Assert.Empty(c.Document.Items);
        typeof(Window).GetMethod("OnDeactivated", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(host.Window, [EventArgs.Empty]);
        Assert.Equal(EditorTool.Pen, c.Tool);
        Assert.Same(item, Assert.Single(c.Document.Items));
        Assert.False(c.CanUndo);
        Assert.Null(c.ActivePointerIntent);
    });

    [Fact]
    public void LiveTextKeepsSpaceAndImeKeysAndAnExistingStrokeKeepsItsPointer() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        host.Window.ConfirmClose = () => EditorCloseChoice.DontSave;
        var editor = host.Editor;
        var c = Controller(editor);
        Invoke(editor, "PlaceTextBox", new PointD(80, 80));
        var text = Field<TextBox>(editor, "_activeTextBox");
        Assert.False(Press(text, Key.V, ime: true));
        var space = KeyArgs(text, Key.Space, false, Keyboard.PreviewKeyDownEvent);
        text.RaiseEvent(space);
        Assert.False(space.Handled);
        Assert.Same(text, Field<TextBox>(editor, "_activeTextBox"));
        Assert.True(Press(text, Key.Escape, ime: false));
        editor.ShortcutActions[nameof(EditorTool.Pen)]();
        editor.SimulatePointerDown(editor.ViewportPointOf(new(80, 80)));
        Assert.True(Route(editor, Key.V, 10));
        Assert.True(Route(editor, Key.Space, 12));
        editor.SimulatePointerUp(editor.ViewportPointOf(new(120, 100)));
        Assert.IsType<PenAnnotation>(Assert.Single(c.Document.Items));
        Assert.Equal(EditorTool.Pen, c.Tool);
    });

    [Fact]
    public void LongHoldRestoresAnUnappliedCrop() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        host.Window.ConfirmClose = () => EditorCloseChoice.DontSave;
        var editor = host.Editor;
        editor.ShortcutActions[nameof(EditorTool.Crop)]();
        var crop = Assert.IsType<CropSelection>(editor.PendingCrop);
        RectD region = new(20, 40, 340, 170);
        crop.SetRegion(region);
        Assert.True(Route(editor, Key.V, 10));
        Assert.Null(editor.PendingCrop);
        Assert.True(editor.HasUnsavedChanges);
        Assert.NotEqual(UiText.Get("Crop.Cancelled"), editor.StatusText);
        Assert.True(Route(editor, Key.V, 410, up: true));
        Assert.Same(crop, editor.PendingCrop);
        Assert.Equal(region, crop.Region);
        Assert.Equal(EditorTool.Crop, Controller(editor).Tool);
    });
}
