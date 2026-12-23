using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Editing;
using MyCapture.Core.Annotations;
using MyCapture.Core.Localization;
using MyCapture.Core.Primitives;
using MyCapture.Core.Settings;
using Xunit;
using static MyCapture.App.Tests.EditorKeysTests;

namespace MyCapture.App.Tests;

public sealed class EditorInputRegressionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DoneOffersTheSavedGenerationOnlyForACleanEditor(bool edited) => StaTestHost.Run(() =>
    {
        var id = Guid.NewGuid();
        using var host = EditorWindowHost.Create(beforeShow: window => window.DraftRecordSource = () => (id, 7));
        host.Window.ConfirmClose = () => EditorCloseChoice.DontSave;
        if (edited)
        {
            Invoke(host.Editor, "PlaceTextBox", new PointD(40, 40));
            Field<TextBox>(host.Editor, "_activeTextBox").Text = "Changed";
        }
        AnnotationEditingResult? result = null;
        host.Window.CommitRequested = value => { result = value; return Task.FromResult(false); };
        Assert.True(host.Editor.HandleShortcut(Key.C, ModifierKeys.Control));
        Assert.NotNull(result);
        if (edited) Assert.Null(result.UnchangedSavedCapture);
        else
        {
            Assert.Equal(id, result.UnchangedSavedCapture?.Id);
            Assert.Equal(7, result.UnchangedSavedCapture?.Revision);
        }
    });

    [Fact]
    public void RepairedCaptionCannotReuseTheTruncatedRender() => StaTestHost.Run(() =>
    {
        var doc = AnnotationDocument.CreateFor(640, 360);
        var caption = new TextAnnotation { Rect = new RectD(40, 40, 8, 8), AutoSize = false, Text = "Full text" };
        doc.Add(caption);
        var id = Guid.NewGuid();
        using var host = EditorWindowHost.Create(document: doc, beforeShow: window => window.DraftRecordSource = () => (id, 3));
        Assert.True(caption.Rect.Width > 8);
        Assert.False(host.Editor.HasUnsavedChanges);
        AnnotationEditingResult? done = null;
        host.Window.CommitRequested = result => { done = result; return Task.FromResult(false); };
        Assert.True(host.Editor.HandleShortcut(Key.C, ModifierKeys.Control));
        Assert.NotNull(done);
        Assert.Null(done.UnchangedSavedCapture);
    });

    [Fact]
    public void ExportFollowedByLibraryFailureCannotReuseTheOldRender() => StaTestHost.Run(() =>
    {
        var id = Guid.NewGuid();
        using var host = EditorWindowHost.Create(beforeShow: window => window.DraftRecordSource = () => (id, 3));
        host.Window.ConfirmClose = () => EditorCloseChoice.DontSave;
        Invoke(host.Editor, "PlaceTextBox", new PointD(40, 40));
        Field<TextBox>(host.Editor, "_activeTextBox").Text = "New label";
        AnnotationEditingResult? done = null;
        host.Window.CommitRequested = result =>
        {
            if (result.Action == EditorCommitAction.SaveAs)
            {
                result.SaveCompleted = true; // The exported file exists, but library persistence failed.
                return Task.FromException<bool>(new System.IO.IOException());
            }
            done = result;
            return Task.FromResult(false);
        };
        Assert.True(host.Editor.HandleShortcut(Key.S, ModifierKeys.Control | ModifierKeys.Shift));
        Assert.True(host.Editor.HasUnsavedChanges);
        Assert.True(host.Editor.HandleShortcut(Key.C, ModifierKeys.Control));
        Assert.NotNull(done);
        Assert.Null(done.UnchangedSavedCapture);
        Assert.Equal("New label", Assert.IsType<TextAnnotation>(Assert.Single(done.Document.Items)).Text);
    });

    [Fact]
    public void FailedSaveShowsTheHostReasonInsideTheEditor() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        var reason = UiText.Get("Text_884F73809F89");
        host.Window.CommitRequested = result =>
        {
            result.CommitFailure = reason;
            return Task.FromResult(false);
        };
        Assert.True(host.Editor.HandleShortcut(Key.C, ModifierKeys.Control));
        Assert.True(host.Window.IsVisible);
        Assert.Equal(reason, host.Editor.StatusText);
    });

    [Fact]
    public void ObjectMenuReusesTheExistingCommandsAndCropExplainsBlockedPaste() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        host.Window.ConfirmClose = () => EditorCloseChoice.DontSave;
        var editor = host.Editor;
        var controller = Controller(editor);
        var shape = new RectangleAnnotation { Rect = new RectD(40, 40, 60, 70) };
        controller.Document.Add(shape);
        controller.SetSelected(shape);
        var create = typeof(AnnotationEditorControl).GetMethod("CreateObjectMenu",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(create);
        var menu = Assert.IsType<ContextMenu>(create.Invoke(editor, new object[] { System.Windows.Controls.Primitives.PlacementMode.Center }));
        var entries = menu.Items.OfType<MenuItem>().ToList();
        Assert.Equal(new[] { "Ctrl+D", "Ctrl+]", "Ctrl+[", "", "Del" }, entries.Select(item => item.InputGestureText));
        entries[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Equal(2, controller.Document.Items.Count);
        entries[^1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Same(shape, Assert.Single(controller.Document.Items));
        editor.ShortcutActions[nameof(EditorTool.Crop)]();
        Assert.True(editor.PasteCanvasAsync().IsCompletedSuccessfully);
        Assert.Equal(UiText.Get("Editor.PasteDuringCrop"), editor.StatusText);
    });

    [Fact]
    public void EscapeFinishesNewCaptionButRollsBackExistingText() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        host.Window.ConfirmClose = () => EditorCloseChoice.DontSave;
        var editor = host.Editor;
        var controller = Controller(editor);
        Invoke(editor, "PlaceTextBox", new PointD(40, 40));
        Field<TextBox>(editor, "_activeTextBox").Text = "여러 줄로\n적은 설명";
        Assert.True(editor.HandleShortcut(Key.Escape, ModifierKeys.None));
        var caption = Assert.IsType<TextAnnotation>(Assert.Single(controller.Document.Items));
        Assert.Equal(1, controller.Undo.UndoCount);
        Assert.True(controller.BeginTextEdit(caption));
        Invoke(editor, "OpenTextBox", caption);
        Field<TextBox>(editor, "_activeTextBox").Text = "other";
        Assert.True(editor.HandleShortcut(Key.Escape, ModifierKeys.None));
        Assert.Equal("여러 줄로\n적은 설명", caption.Text);
        Assert.True(controller.PerformUndo());
        Assert.Empty(controller.Document.Items);
    });

    [Fact]
    public void LosingKeyboardFocusKeepsLiveCaptionUntilHidden() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        host.Window.ConfirmClose = () => EditorCloseChoice.DontSave;
        var editor = host.Editor;
        Invoke(editor, "PlaceTextBox", new PointD(40, 40));
        var box = Field<TextBox>(editor, "_activeTextBox");
        box.Text = "첫 문장";
        box.CaretIndex = 1;
        Assert.True(box.IsKeyboardFocused);
        Keyboard.ClearFocus();
        Assert.Same(box, Field<TextBox?>(editor, "_activeTextBox"));
        Assert.False(editor.HandleShortcut(Key.Q, ModifierKeys.None));
        Assert.False(editor.HandleShortcut(Key.Back, ModifierKeys.None));
        Assert.Equal(1, box.CaretIndex);
        Assert.True(box.Focus());
        box.SelectedText = "째";
        host.Window.Hide();
        Assert.Null(Field<TextBox?>(editor, "_activeTextBox"));
        var controller = Controller(editor);
        Assert.Equal("첫째 문장", Assert.IsType<TextAnnotation>(Assert.Single(controller.Document.Items)).Text);
        Assert.Equal(1, controller.Undo.UndoCount);
    });

    [Fact]
    public void NextPressStartsSecondCaptionAndUnselectedCopyFinishesBoth() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        host.Window.ConfirmClose = () => EditorCloseChoice.DontSave;
        var editor = host.Editor;
        editor.ShortcutActions[nameof(EditorTool.Text)]();
        foreach (int x in new[] { 40, 340 })
        {
            var point = editor.ViewportPointOf(new PointD(x, 80));
            editor.SimulatePointerDown(point);
            editor.SimulatePointerUp(point);
            var box = Assert.IsType<TextBox>(Field<TextBox?>(editor, "_activeTextBox"));
            box.Text = x.ToString();
            box.Select(0, 0);
        }
        Assert.Equal(EditorTool.Text, Controller(editor).Tool);
        AnnotationEditingResult? result = null;
        host.Window.CommitRequested = value => { result = value; return Task.FromResult(true); };
        Assert.True(editor.HandleShortcut(Key.C, ModifierKeys.Control));
        Assert.NotNull(result);
        Assert.Equal(EditorCommitAction.Done, result.Action);
        Assert.Equal(new[] { "40", "340" }, result.Document.Items.Cast<TextAnnotation>().Select(x => x.Text));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ImageCornerKeepsRatioAndOppositeCornerEvenWithShift(bool shift) => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        host.Window.ConfirmClose = () => EditorCloseChoice.DontSave;
        var controller = Controller(host.Editor);
        var image = new ImageAnnotation { Rect = new RectD(100, 100, 320, 180), SourceWidth = 1920, SourceHeight = 1080, AssetFileName = "x.png" };
        controller.Document.Add(image);
        controller.Tool = EditorTool.Select;
        controller.SetSelected(image);
        controller.PointerDown(new PointD(420, 280), shift);
        controller.PointerMove(new PointD(520, 290), shift);
        controller.PointerUp(new PointD(520, 290), shift);
        Assert.Equal(new RectD(100, 100, 420, 236.25), image.Rect);
        Assert.True(controller.PerformUndo());
        controller.SetSelected(image);
        controller.PointerDown(new PointD(420, 190), shift);
        controller.PointerUp(new PointD(520, 190), shift);
        Assert.Equal(new RectD(100, 100, 420, 180), image.Rect);
    });

    [Theory]
    // Black ink on white paper leaves what its strength lets through: 65 % of it at opacity 110, all of it at 255.
    [InlineData(51, 178)]
    [InlineData(110, 89)]
    [InlineData(179, 47)]
    [InlineData(255, 0)]
    public void HighlighterUsesChosenAlphaIncludingFullOpacity(int alpha, int paper) => StaTestHost.Run(() =>
    {
        var previous = AnnotationEditorPreferences.Read;
        try
        {
            AnnotationEditorPreferences.Read = () => new AnnotationDefaults { HighlighterAlpha = (byte)alpha };
            using var host = EditorWindowHost.Create();
            host.Window.ConfirmClose = () => EditorCloseChoice.DontSave;
            var controller = Controller(host.Editor);
            controller.Tool = EditorTool.Highlighter;
            controller.HighlighterColor = ColorRgba.Black;
            controller.PointerDown(new PointD(20, 20));
            controller.PointerUp(new PointD(150, 20));
            var pen = Assert.IsType<PenAnnotation>(Assert.Single(controller.Document.Items));
            Assert.Equal((byte)alpha, pen.Stroke.A);
            var reloaded = Assert.IsType<AnnotationDocument>(AnnotationDocument.TryFromJson(controller.Document.ToJson()));
            var bitmap = AnnotationFlattener.Flatten(Solid(640, 360, 255), reloaded,
                new AnnotationRenderer(new AnnotationImageStore()));
            byte[] pixel = new byte[4];
            bitmap.CopyPixels(new Int32Rect(80, 20, 1, 1), pixel, 4, 0);
            Assert.Equal(paper, (int)pixel[0]);
            Assert.Equal(110, (int)AnnotationRenderer.PenInk(ColorRgba.Black, true).A);
        }
        finally { AnnotationEditorPreferences.Read = previous; }
    });

    [Fact]
    public void ArrowEndCanBeCorrectedWithoutChangingTools() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        host.Window.ConfirmClose = () => EditorCloseChoice.DontSave;
        var editor = host.Editor;
        var controller = Controller(editor);
        editor.ShortcutActions[nameof(EditorTool.Arrow)]();
        var start = new PointD(50, 70);
        var end = new PointD(240, 180);
        editor.SimulatePointerDown(editor.ViewportPointOf(start));
        editor.SimulatePointerUp(editor.ViewportPointOf(end));
        var arrow = Assert.IsType<PolylineAnnotation>(Assert.Single(controller.Document.Items));
        Assert.Equal(UiText.Format("EditorFlow_Added", arrow.DisplayName), editor.StatusText);
        Assert.Equal(2, controller.GetSelectionHandles(1).Count);
        controller.PointerDown(end);
        controller.PointerUp(new PointD(260, 230));
        Assert.Same(arrow, Assert.Single(controller.Document.Items));
        Assert.Equal(new PointD(260, 230), arrow.Points[1]);
        Assert.Equal(EditorTool.Arrow, controller.Tool);
    });

    [Fact]
    public void TabFollowsPaintOrderAndLeavesAtTheEnd() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        var editor = host.Editor;
        var controller = Controller(editor);
        var first = new RectangleAnnotation { Rect = new RectD(40, 40, 60, 70) };
        var second = new EllipseAnnotation { Rect = new RectD(210, 40, 60, 70) };
        controller.Document.Add(first);
        controller.Document.Add(second);
        editor.Focus();
        Assert.True(editor.HandleShortcut(Key.Tab, ModifierKeys.None));
        Assert.Same(first, controller.Selected);
        Assert.Contains(first.DisplayName, editor.StatusText);
        Assert.True(editor.HandleShortcut(Key.Tab, ModifierKeys.None));
        Assert.Same(second, controller.Selected);
        Assert.False(editor.HandleShortcut(Key.Tab, ModifierKeys.None));
        Assert.True(editor.HandleShortcut(Key.Tab, ModifierKeys.Shift));
        Assert.Same(first, controller.Selected);
        Assert.False(editor.HandleShortcut(Key.Tab, ModifierKeys.Shift));
    });

    [Fact]
    public void RepeatedNudgesMergeOnlyOnTheSameSideOfASave() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        host.Window.ConfirmClose = () => EditorCloseChoice.DontSave;
        var controller = Controller(host.Editor);
        var item = new RectangleAnnotation { Rect = new RectD(40, 40, 60, 70) };
        controller.Document.Add(item);
        controller.SetSelected(item);
        controller.NudgeSelected(1, 0);
        controller.Undo.MarkSaved();
        for (int i = 0; i < 20; i++) controller.NudgeSelected(1, 0);
        Assert.Equal(2, controller.Undo.UndoCount);
        Assert.True(host.Editor.HasUnsavedChanges);
        Assert.True(controller.PerformUndo());
        Assert.Equal(41, item.Rect.X);
        Assert.False(host.Editor.HasUnsavedChanges);
        Assert.True(controller.PerformRedo());
        Assert.Equal(61, item.Rect.X);
    });

    [Fact]
    public void SelectionStyleAppliesToAllEligibleObjectsAndUndoesTogether() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        host.Window.ConfirmClose = () => EditorCloseChoice.DontSave;
        var controller = Controller(host.Editor);
        var blurs = new[] { new BlurAnnotation { Radius = 5 }, new BlurAnnotation { Radius = 6 } };
        var captions = new[] { new TextAnnotation { HasOutline = false }, new TextAnnotation { HasOutline = false } };
        foreach (var blur in blurs) controller.Document.Add(blur);
        foreach (var text in captions) controller.Document.Add(text);
        controller.SelectAll();
        Assert.Equal(Visibility.Visible, Field<FrameworkElement>(host.Editor, "_blurSection").Visibility);
        var slider = Field<Slider>(host.Editor, "_blurSlider");
        Assert.Equal(6, slider.Value);
        slider.Value = 12;
        Invoke(host.Editor, "ApplyTextOutline", true);
        Assert.All(blurs, item => Assert.Equal(12, item.Radius));
        Assert.All(captions, item => Assert.True(item.HasOutline));
        Assert.True(controller.PerformUndo());
        Assert.All(captions, item => Assert.False(item.HasOutline));
        Assert.True(controller.PerformUndo());
        Assert.Equal(5, blurs[0].Radius);
        Assert.Equal(6, blurs[1].Radius);
    });
}
