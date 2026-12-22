using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyCapture.App.Editing;
using MyCapture.App.Ocr;
using MyCapture.App.Themes;
using MyCapture.Core.Annotations;
using MyCapture.Core.Localization;
using MyCapture.Core.Primitives;
using MyCapture.Core.Themes;
using MyCapture.Platform.Imaging;
using Xunit;
using static MyCapture.App.Tests.EditorKeysTests;

namespace MyCapture.App.Tests;

public sealed class EditorCanvasTests
{
    private static bool SendKey(UIElement target, Key key, ModifierKeys modifiers = ModifierKeys.Control, bool repeat = false)
    {
        using var keys = new ThreadKeyboardModifierScope(modifiers);
        var args = KeyArgs(target, key, ime: false, Keyboard.PreviewKeyDownEvent);
        if (repeat)
        {
            typeof(KeyEventArgs).GetMethod("SetRepeat", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(args, [true]);
            Assert.True(args.IsRepeat);
        }
        target.RaiseEvent(args);
        return args.Handled;
    }

    private static bool Wheel(UIElement target, int delta, ModifierKeys modifiers)
    {
        using var keys = new ThreadKeyboardModifierScope(modifiers);
        var args = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
            { RoutedEvent = Mouse.PreviewMouseWheelEvent };
        target.RaiseEvent(args);
        return args.Handled;
    }

    private static void Wait(Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }
        Assert.True(task.IsCompleted);
        task.GetAwaiter().GetResult();
    }

    [Fact]
    public void WheelAndKeyRoutesPreserveTheAnchorAndOriginalPixelsAndResetPan() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create(Solid(1920, 1080, 0x44));
        var editor = host.Editor;
        var surface = Field<AnnotationEditorSurface>(editor, "_surface");
        double fit = surface.DeviceZoom;
        Assert.True(fit < 1);
        Assert.False(Wheel(surface, 120, ModifierKeys.None));
        Assert.Equal(fit, surface.DeviceZoom);
        Assert.True(Wheel(surface, 120, ModifierKeys.Control));
        Assert.True(surface.DeviceZoom > fit);
        Assert.True(SendKey(editor, Key.D1));
        Assert.Equal(1, surface.DeviceZoom, 8);
        PointD image = new(853, 498);
        Point anchor = surface.ToSurfacePoint(image);
        double dpi = VisualTreeHelper.GetDpi(surface).PixelsPerDip;
        editor.ZoomCanvas(anchor, 2);
        Point projected = surface.ToSurfacePoint(image);
        Assert.InRange(Math.Abs(projected.X - anchor.X) * dpi, 0, .500001);
        Assert.InRange(Math.Abs(projected.Y - anchor.Y) * dpi, 0, .500001);
        Assert.Equal(image, surface.ToImagePoint(projected));
        double zoom = surface.DeviceZoom;
        Assert.True(SendKey(editor, Key.Add));
        Assert.True(surface.DeviceZoom > zoom);
        Assert.True(SendKey(editor, Key.OemMinus));
        Assert.Equal(zoom, surface.DeviceZoom, 8);
        Assert.True(SendKey(editor, Key.OemPlus, ModifierKeys.Control | ModifierKeys.Shift));
        Assert.True(SendKey(editor, Key.Subtract));
        Assert.Equal(zoom, surface.DeviceZoom, 8);
        Assert.True(SendKey(editor, Key.Space, ModifierKeys.None));
        Point start = editor.ViewportPointOf(image);
        editor.SimulatePointerDown(start);
        editor.SimulatePointerMove(start + new Vector(43, 21), true);
        editor.SimulatePointerUp(start + new Vector(43, 21));
        editor.RaiseEvent(KeyArgs(editor, Key.Space, false, Keyboard.PreviewKeyUpEvent));
        Assert.NotEqual(default, surface.PanOffset);
        Assert.True(SendKey(editor, Key.NumPad0));
        Assert.Equal(fit, surface.DeviceZoom, 8);
        Assert.Equal(default, surface.PanOffset);
        Assert.False(editor.HasUnsavedChanges);
        Assert.False(Controller(editor).CanUndo);
        Assert.True(SendKey(editor, Key.NumPad1));
        Assert.Equal(1, surface.DipPerPixel * dpi, 8);
        Assert.True(SendKey(editor, Key.D0));
        Assert.Equal(fit, surface.DeviceZoom, 8);
    });

    [Fact]
    public void PastedUnicodeTextIsEditableAndAnActiveTextBoxKeepsItsOwnPasteAndCopy() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        var editor = host.Editor;
        var controller = Controller(editor);
        const string content = "검토 중\r\nEditor\t42";
        int reads = 0;
        editor.ReadPasteData = () => { reads++; return new DataObject(DataFormats.UnicodeText, content); };
        Assert.True(SendKey(editor, Key.V));
        var caption = Assert.IsType<TextAnnotation>(Assert.Single(controller.Document.Items));
        Assert.Equal(content, caption.Text);
        Assert.Same(caption, controller.Selected);
        Assert.True(editor.HasUnsavedChanges);
        Assert.True(SendKey(editor, Key.Z));
        Assert.Empty(controller.Document.Items);
        Assert.True(SendKey(editor, Key.Y));
        Assert.Equal(content, Assert.IsType<TextAnnotation>(Assert.Single(controller.Document.Items)).Text);
        var draft = editor.CaptureDraftAsync();
        Wait(draft);
        var saved = AnnotationDocument.TryFromJson(Assert.IsType<DraftSnapshot>(draft.Result).Document)!;
        Assert.Equal(content, Assert.IsType<TextAnnotation>(Assert.Single(saved.Items)).Text);
        Invoke(editor, "PlaceTextBox", new PointD(31, 22));
        var box = Field<TextBox>(editor, "_activeTextBox");
        Assert.False(SendKey(box, Key.V));
        Assert.False(SendKey(box, Key.V, repeat: true));
        box.Text = "Selected";
        box.SelectAll();
        Assert.False(SendKey(box, Key.C));
        Assert.Equal(1, reads);
        box.Clear();
        Assert.True(SendKey(box, Key.Escape, ModifierKeys.None));
        Assert.Single(controller.Document.Items);
        Assert.True(SendKey(editor, Key.R, ModifierKeys.None));
        TextBox hex = ColorInput(editor);
        Assert.True(hex.Focus());
        Assert.False(SendKey(hex, Key.V));
        Assert.Equal(1, reads);
    });

    [Fact]
    public void PastedPngKeepsAlphaAndAssetThroughUndoRedoDraftAndCopyCompletion() => StaTestHost.Run(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        using var host = EditorWindowHost.Create();
        var editor = host.Editor;
        var controller = Controller(editor);
        byte[] pixels = [0x28, 0x50, 0x78, 0x80, 0x13, 0x33, 0x65, 0xFF];
        var source = BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgra32, null, pixels, 8);
        source.Freeze();
        byte[] png = ImageCodec.EncodePng(source);
        var data = new DataObject(DataFormats.UnicodeText, "discarded fallback");
        data.SetData("PNG", new MemoryStream(png, writable: false), false);
        data.SetData(DataFormats.Bitmap, Solid(13, 4, 0x70), true);
        editor.ReadPasteData = () => data;
        Assert.True(SendKey(editor, Key.V));
        Wait(editor.ImageInsertsSettledAsync());
        var inserted = Assert.IsType<ImageAnnotation>(Assert.Single(controller.Document.Items));
        Assert.Equal(2, inserted.SourceWidth);
        Assert.Equal(1, inserted.SourceHeight);
        Assert.True(SendKey(editor, Key.Z));
        Assert.Empty(controller.Document.Items);
        Assert.True(SendKey(editor, Key.Y));
        Assert.Single(controller.Document.Items);
        Task<DraftSnapshot?> draft = editor.CaptureDraftAsync();
        Wait(draft);
        var snapshot = Assert.IsType<DraftSnapshot>(draft.Result);
        Assert.Contains(inserted.AssetFileName, snapshot.Document);
        Assert.True(snapshot.Files.ContainsKey(snapshot.Metadata["asset:" + inserted.AssetFileName]));
        var done = new TaskCompletionSource<AnnotationEditingResult>();
        host.Window.CommitRequested = result => { done.TrySetResult(result); return Task.FromResult(true); };
        Assert.True(SendKey(editor, Key.C));
        Wait(done.Task);
        var committed = done.Task.Result;
        Assert.Equal(EditorCommitAction.Done, committed.Action);
        Assert.Empty(committed.ImageAssetSources);
        var bitmap = committed.ImageAssetBitmaps[inserted.AssetFileName];
        Assert.True(bitmap.IsFrozen);
        var read = new byte[8];
        new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0).CopyPixels(read, 8, 0);
        Assert.Equal(pixels, read);
    });

    [Fact]
    public void PasteAcceptsBitmapOrTextFallbackAndAnUnavailableClipboardDoesNotChangeHistory() => StaTestHost.Run(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        using var host = EditorWindowHost.Create();
        var editor = host.Editor;
        var controller = Controller(editor);
        editor.ReadPasteData = () => throw new System.Runtime.InteropServices.COMException();
        Assert.True(SendKey(editor, Key.V));
        Assert.False(controller.CanUndo);
        Assert.Equal(UiText.Get("Editor.PasteUnavailable"), editor.StatusText);
        var data = new DataObject(DataFormats.Bitmap, Solid(54, 20, 0x14));
        editor.ReadPasteData = () => data;
        Assert.True(SendKey(editor, Key.V));
        Assert.Equal(54, Assert.IsType<ImageAnnotation>(Assert.Single(controller.Document.Items)).SourceWidth);
        data = new DataObject(DataFormats.UnicodeText, "fallback");
        data.SetData("PNG", new byte[] { 1, 2, 3 }, false);
        Assert.True(SendKey(editor, Key.V));
        Wait(editor.ImageInsertsSettledAsync());
        Assert.Equal("fallback", Assert.IsType<TextAnnotation>(controller.Document.Items[^1]).Text);
    });

    [Fact]
    public void CtrlCImmediatelyAfterPastingWaitsForTheSameImage() => StaTestHost.Run(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        using var host = EditorWindowHost.Create();
        var editor = host.Editor;
        var data = new DataObject();
        data.SetData("PNG", ImageCodec.EncodePng(Solid(960, 580, 0x71)), false);
        int reads = 0;
        editor.ReadPasteData = () => { reads++; return data; };
        var saved = new TaskCompletionSource<AnnotationEditingResult>();
        host.Window.CommitRequested = result => { saved.TrySetResult(result); return Task.FromResult(true); };
        Assert.True(SendKey(editor, Key.V));
        Assert.True(SendKey(editor, Key.C));
        Wait(saved.Task);
        Assert.Equal(1, reads);
        Assert.Equal(EditorCommitAction.Done, saved.Task.Result.Action);
        var layer = Assert.IsType<ImageAnnotation>(Assert.Single(saved.Task.Result.Document.Items));
        Assert.Equal(960, saved.Task.Result.ImageAssetBitmaps[layer.AssetFileName].PixelWidth);
    });

    [Fact]
    public void PasteAndImmediateRedactionUseTheCompositedRotatedCroppedCanvasInDocumentCoordinates() => StaTestHost.Run(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var service = new InspectRedaction();
        using var host = EditorWindowHost.Create(privacy: service);
        var editor = host.Editor;
        var controller = Controller(editor);
        editor.ShortcutActions["RotateRight"]();
        editor.ApplyCrop(new RectD(10, 20, 300, 480));
        editor.UpdateLayout();
        Assert.True(SendKey(editor, Key.D1));
        Assert.True(SendKey(editor, Key.Add));
        int before = controller.Undo.UndoCount;
        var first = PngData(90, 90, 0x90);
        var second = PngData(60, 60, 0xCF);
        const string content = "abc@example.com";
        var clipboard = new Queue<IDataObject>([first, second, new DataObject(DataFormats.UnicodeText, content)]);
        editor.ReadPasteData = clipboard.Dequeue;
        using var unblock = new ManualResetEventSlim();
        var started = new TaskCompletionSource();
        var decode = editor.DecodePastedPng;
        int decodes = 0;
        editor.DecodePastedPng = bytes =>
        {
            Interlocked.Increment(ref decodes);
            started.TrySetResult();
            if (!unblock.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
            return decode(bytes);
        };
        try
        {
            Assert.True(SendKey(editor, Key.V));
            Wait(started.Task);
            Assert.True(SendKey(editor, Key.V, repeat: true));
            Assert.Equal(2, clipboard.Count);
            Assert.True(SendKey(editor, Key.V));
            Assert.True(SendKey(editor, Key.V));
            Assert.Empty(clipboard);
            Assert.True(SendKey(editor, Key.R, ModifierKeys.Control | ModifierKeys.Shift));
            Assert.True(SendKey(editor, Key.R, ModifierKeys.Control | ModifierKeys.Shift));
            Assert.True(SendKey(editor, Key.C));
            Assert.False(editor.IsCommitInProgress);
            Assert.True(editor.IsEditingOperationInProgress);
            Assert.False(editor.IsOnlyReadingPictures);
            Assert.False(service.Received.Task.IsCompleted);
            Assert.Empty(controller.Document.Items);
            Assert.Equal(1, Volatile.Read(ref decodes));
        }
        finally { unblock.Set(); }
        Wait(service.Received.Task);
        Assert.False(editor.IsEditingOperationInProgress);
        Assert.Equal(2, decodes);
        Assert.Equal(1, service.Calls);
        var scanned = service.Received.Task.Result;
        Assert.True(scanned.IsFrozen);
        Assert.Equal(300, scanned.PixelWidth);
        Assert.Equal(480, scanned.PixelHeight);
        var items = controller.Document.Items;
        Assert.Equal(90, Assert.IsType<ImageAnnotation>(items[0]).SourceWidth);
        Assert.Equal(60, Assert.IsType<ImageAnnotation>(items[1]).SourceWidth);
        Assert.Equal(content, Assert.IsType<TextAnnotation>(items[2]).Text);
        Assert.Equal(service.Regions, items.OfType<RectangleAnnotation>().Select(item => item.Rect));
        Assert.Equal(before + 4, controller.Undo.UndoCount);
        Assert.True(controller.PerformUndo());
        Assert.Equal(3, items.Count);
        var expected = editor.RenderCurrentImageAsync();
        Wait(expected);
        byte[] pixels = ReadPixels(scanned);
        Assert.Equal(ReadPixels(expected.Result), pixels);
        Assert.Contains((byte)0x90, pixels);
        Assert.Contains((byte)0xCF, pixels);
        Assert.True(controller.PerformUndo());
        var withoutText = editor.RenderCurrentImageAsync();
        Wait(withoutText);
        Assert.False(pixels.AsSpan().SequenceEqual(ReadPixels(withoutText.Result)));
        Assert.True(controller.PerformRedo());
        Assert.True(controller.PerformRedo());
        Assert.Equal(service.Regions, items.OfType<RectangleAnnotation>().Select(item => item.Rect));

        static byte[] ReadPixels(BitmapSource image)
        {
            var result = new byte[image.PixelWidth * image.PixelHeight * 4];
            image.CopyPixels(result, image.PixelWidth * 4, 0);
            return result;
        }
    });

    [Fact]
    public void EscDuringPasteCancelsOnlyRedactionAndThePasteQueueStaysBounded() => StaTestHost.Run(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var service = new InspectRedaction();
        using var host = EditorWindowHost.Create(privacy: service);
        var editor = host.Editor;
        var data = PngData(24, 14, 0x90);
        int reads = 0;
        editor.ReadPasteData = () => ++reads switch
        {
            1 => data,
            2 => throw new System.Runtime.InteropServices.COMException(),
            _ => new DataObject(DataFormats.UnicodeText, "text " + reads),
        };
        using var unblock = new ManualResetEventSlim();
        var decode = editor.DecodePastedPng;
        editor.DecodePastedPng = bytes =>
        {
            if (!unblock.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
            return decode(bytes);
        };
        try
        {
            for (int i = 0; i < 30; i++) Assert.True(SendKey(editor, Key.V));
            Assert.InRange(reads, 3, 8);
            Assert.Empty(Controller(editor).Document.Items);
            Task redaction = editor.ApplyPrivacyRedactionsAsync();
            Assert.False(redaction.IsCompleted);
            Assert.True(SendKey(editor, Key.Escape, ModifierKeys.None));
            Wait(redaction);
            Assert.True(editor.IsOnlyReadingPictures);
        }
        finally { unblock.Set(); }
        Wait(editor.ImageInsertsSettledAsync());
        Assert.Equal(0, service.Calls);
        Assert.False(editor.IsEditingOperationInProgress);
        var items = Controller(editor).Document.Items;
        Assert.Equal(reads - 1, items.Count);
        Assert.IsType<ImageAnnotation>(items[0]);
        Assert.Equal(Enumerable.Range(3, reads - 2).Select(n => "text " + n), items.OfType<TextAnnotation>().Select(t => t.Text));
    });

    private static DataObject PngData(int width, int height, byte value)
    {
        var data = new DataObject();
        data.SetData("PNG", ImageCodec.EncodePng(Solid(width, height, value)), false);
        return data;
    }

    private sealed class InspectRedaction : IPrivacyRedactionService
    {
        internal TaskCompletionSource<BitmapSource> Received { get; } = new();
        internal RectD[] Regions { get; } = [new(115, 205, 21, 10), new(152, 241, 50, 18)];
        internal int Calls { get; private set; }
        public bool IsAvailable => true;
        public Task<PrivacyRedactionResult> FindAsync(BitmapSource bitmap, CancellationToken cancellationToken = default)
        {
            Calls++;
            Received.TrySetResult(bitmap);
            return Task.FromResult(new PrivacyRedactionResult(PrivacyRedactionStatus.Success, Regions));
        }
    }

    [Fact]
    public void EyedropperUsesThePendingPrivacyCoverAndRecolorsSelectionInOneUndoStep() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        var editor = host.Editor;
        var c = Controller(editor);
        var shape = new RectangleAnnotation { Rect = new RectD(45, 45, 94, 90), Stroke = ColorRgba.Black };
        c.Document.Add(shape);
        c.SetSelected(shape);
        ColorInput(editor);
        Button picker = Assert.Single(Descendants(editor).OfType<Button>(),
            b => AutomationProperties.GetAutomationId(b) == "AnnotationEyedropper");
        picker.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        // No dispatcher pump between adding the blur and sampling. Its bitmap cannot
        // have reached the live cache yet, so the sampled colour must be the cover.
        c.Document.Add(new BlurAnnotation { Rect = new RectD(201, 105, 90, 80), Radius = 18 });
        Point at = editor.ViewportPointOf(new PointD(240, 135));
        editor.SimulatePointerDown(at);
        editor.SimulatePointerUp(at);
        Assert.Equal(new ColorRgba(255, 128, 128, 128), shape.Stroke);
        Assert.Equal(1, c.Undo.UndoCount);
        Assert.True(c.PerformUndo());
        Assert.Equal(ColorRgba.Black, shape.Stroke);
        Assert.True(c.PerformRedo());
        Assert.Equal(new ColorRgba(255, 128, 128, 128), shape.Stroke);
    });

    [Fact]
    public void EyedropperSamplesCompositedPixelsAtZoomAndEscapeLeavesTheToolAndDrawingAlone() => StaTestHost.Run(() =>
    {
        var document = AnnotationDocument.CreateFor(640, 360);
        var fill = new ColorRgba(255, 36, 127, 188);
        document.Add(new RectangleAnnotation { Rect = new RectD(210, 110, 160, 100), Fill = fill });
        using var host = EditorWindowHost.Create(document: document, beforeShow: window =>
        {
            window.Resources = SystemHighContrastThemeTests.LoadTheme();
            ThemeService.ApplyResources(AppTheme.Midnight, window.Resources, systemHighContrast: false);
        });
        var editor = host.Editor;
        var controller = Controller(editor);
        var surface = Field<AnnotationEditorSurface>(editor, "_surface");
        Assert.True(SendKey(editor, Key.P, ModifierKeys.None));
        Assert.True(SendKey(editor, Key.D1));
        Assert.True(SendKey(editor, Key.Add));
        editor.UpdateLayout();
        ColorRgba initial = controller.StrokeColor;
        RenderEditor(editor, "canvas");
        StartPicker();
        Assert.True(SendKey(editor, Key.Escape, ModifierKeys.None));
        Assert.NotSame(Cursors.Cross, editor.CanvasCursor);
        Assert.Equal(initial, controller.StrokeColor);
        StartPicker();
        Point at = editor.ViewportPointOf(new PointD(270, 140));
        editor.SimulatePointerDown(at);
        editor.SimulatePointerUp(at);
        Assert.Equal(fill, controller.StrokeColor);
        Assert.Equal(EditorTool.Pen, controller.Tool);
        Assert.False(controller.CanUndo);
        Assert.Single(controller.Document.Items);
        Assert.Equal(new ColorRgba(255, 48, 48, 48), surface.SampleCanvasPixel(400, 250));
        Assert.Contains("#247FBC", editor.StatusText, StringComparison.OrdinalIgnoreCase);

        void StartPicker()
        {
            TextBox input = ColorInput(editor);
            Button picker = Assert.Single(Descendants(editor).OfType<Button>(),
                b => AutomationProperties.GetAutomationId(b) == "AnnotationEyedropper");
            Assert.True(picker.IsVisible);
            Assert.IsType<Viewbox>(picker.Content);
            Assert.InRange(Math.Abs(picker.TranslatePoint(new Point(), input).Y), 0, 2);
            Assert.True(picker.TranslatePoint(new Point(), input).X >= input.ActualWidth);
            RenderEditor(editor, "eyedropper");
            picker.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.False(editor.IsCustomColorFlyoutOpenForTest);
            Assert.Same(Cursors.Cross, editor.CanvasCursor);
        }
    });

    private static void RenderEditor(AnnotationEditorControl editor, string name)
    {
        editor.UpdateLayout();
        int width = (int)Math.Ceiling(editor.ActualWidth);
        int height = (int)Math.Ceiling(editor.ActualHeight);
        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(editor);
        byte[] pixel = new byte[4];
        Point at = editor.PointerInputElement.TranslatePoint(editor.ViewportPointOf(new PointD(270, 140)), editor);
        target.CopyPixels(new Int32Rect((int)at.X, (int)at.Y, 1, 1), pixel, 4, 0);
        Assert.Equal(new byte[] { 188, 127, 36, 255 }, pixel);
        if (Environment.GetEnvironmentVariable("MYCAPTURE_EDITOR_EVIDENCE") is not { Length: > 0 } directory) return;
        using var file = new FileStream(Path.Combine(directory, $"{name}-{Guid.NewGuid():N}.png"), FileMode.CreateNew);
        file.Write(ImageCodec.EncodePng(target));
    }
}
