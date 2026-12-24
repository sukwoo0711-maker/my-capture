using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Editing;
using MyCapture.App.Threading;
using MyCapture.Platform.Imaging;
using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;
using MyCapture.Core.Settings;
using Xunit;
using static MyCapture.App.Tests.EditorKeysTests;

namespace MyCapture.App.Tests;

public sealed class EditorCanvasRegressionTests
{
    [Theory]
    [InlineData(nameof(EditorTool.Arrow))]
    [InlineData(nameof(EditorTool.Rectangle))]
    [InlineData(nameof(EditorTool.Select))]
    public void BurstCombinesPaintsButUsesTheReleasePosition(string tool) => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        host.Window.ConfirmClose = () => EditorCloseChoice.DontSave;
        var editor = host.Editor;
        var controller = Controller(editor);
        var surface = Field<AnnotationEditorSurface>(editor, "_surface");
        editor.ShortcutActions[tool]();
        var box = new RectangleAnnotation { Rect = new RectD(50, 50, 120, 100), Fill = ColorRgba.Black };
        if (tool == nameof(EditorTool.Select)) controller.Document.Add(box);
        Point At(int i) => editor.ViewportPointOf(new PointD(90 + i, 90 + i));
        editor.SimulatePointerDown(At(0));
        host.Window.UpdateLayout();
        int passes = surface.RenderPasses;
        for (int i = 1; i <= 64; i++)
        {
            editor.SimulatePointerMove(At(i), true);
            host.Window.UpdateLayout();
            if (tool == nameof(EditorTool.Select)) Assert.Equal(50 + i, box.Rect.Left, 6);
        }
        Assert.InRange(surface.RenderPasses - passes, 0, 63);
        editor.SimulatePointerUp(At(80));
        host.Window.UpdateLayout();
        var item = Assert.Single(controller.Document.Items);
        if (item is PolylineAnnotation arrow) Assert.Equal(new PointD(170, 170), arrow.Points[^1]);
        else Assert.Equal(tool == nameof(EditorTool.Select) ? new RectD(130, 130, 120, 100)
            : new RectD(90, 90, 80, 80), item.Bounds);
        Assert.True(controller.PerformUndo());
        Assert.False(controller.CanUndo);
    });

    [Fact]
    public void DraftInkPaintsOnItsOwnLayerUntilCommit() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        host.Window.ConfirmClose = () => EditorCloseChoice.DontSave;
        var editor = host.Editor;
        var surface = Field<AnnotationEditorSurface>(editor, "_surface");
        editor.ShortcutActions[nameof(EditorTool.Pen)]();
        editor.SimulatePointerDown(editor.ViewportPointOf(new PointD(50, 50)));
        host.Window.UpdateLayout();
        editor.SimulatePointerMove(editor.ViewportPointOf(new PointD(170, 130)), true);
        host.Window.UpdateLayout();
        Assert.Equal(2, VisualTreeHelper.GetChildrenCount(surface));
        var draft = Assert.IsType<DrawingVisual>(VisualTreeHelper.GetChild(surface, 0));
        Assert.False(VisualTreeHelper.GetDescendantBounds(draft).IsEmpty);
        editor.SimulatePointerUp(editor.ViewportPointOf(new PointD(220, 150)));
        host.Window.UpdateLayout();
        Assert.True(VisualTreeHelper.GetDescendantBounds(draft).IsEmpty);
    });

    [Fact]
    public void ZoomSettlesBackToHighQuality() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create(Solid(1600, 900, 48));
        var surface = Field<AnnotationEditorSurface>(host.Editor, "_surface");
        surface.ZoomAt(new Point(200, 200), .65);
        Assert.Equal(BitmapScalingMode.LowQuality, RenderOptions.GetBitmapScalingMode(surface));
        WindowDetectOverlayTests.PumpUntil(() => RenderOptions.GetBitmapScalingMode(surface) == BitmapScalingMode.HighQuality);
    });

    [Fact]
    public void LargeZoomCombinesRapidRequestsWithoutUploadingAFullSizeTexture() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create(Solid(3840, 2160, 48));
        var surface = Field<AnnotationEditorSurface>(host.Editor, "_surface");
        int before = surface.RenderPasses;
        for (int i = 0; i < 32; i++)
        {
            surface.ZoomAt(new Point(200, 180), .34 + i * .01);
            host.Window.UpdateLayout();
        }
        Assert.InRange(surface.RenderPasses - before, 1, 31);
        Assert.Equal(.65, surface.DeviceZoom, 6);
        Assert.Equal(BitmapScalingMode.HighQuality, RenderOptions.GetBitmapScalingMode(surface));
    });

    [Fact]
    public void TallImageStartsAtTopAndExplicitFitShowsEntireFrame() => StaTestHost.Run(() =>
    {
        var narrow = AnnotationEditorSurface.CalculateFrameLayout(new Size(800, 500), new Size(320, 1440), 1, fitWidth: true);
        Assert.Equal(768, narrow.Scale * 320, 6);
        Assert.Equal(16, narrow.Origin.Y);
        using var host = EditorWindowHost.Create(Solid(1000, 3000, 48));
        var surface = Field<AnnotationEditorSurface>(host.Editor, "_surface");
        Assert.True(surface.FrameRectDip.Height > surface.ActualHeight);
        Assert.InRange(surface.FrameRectDip.Top, 15, 17);
        var viewport = Field<FrameworkElement>(host.Editor, "_viewport");
        var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120) { RoutedEvent = Mouse.PreviewMouseWheelEvent };
        viewport.RaiseEvent(wheel);
        Assert.True(wheel.Handled);
        Assert.True(surface.FrameRectDip.Top < 0);
        surface.ZoomAt(default, null);
        Assert.True(surface.FrameRectDip.Height <= surface.ActualHeight);
        var fit = surface.FrameRectDip;
        viewport.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120) { RoutedEvent = Mouse.PreviewMouseWheelEvent });
        Assert.Equal(fit, surface.FrameRectDip);
        surface.ZoomAt(new Point(260, 170), 2);
        var zoomed = surface.FrameRectDip;
        Assert.True(host.Editor.ScrollCanvas(-120, horizontal: true));
        Assert.True(surface.FrameRectDip.Left < zoomed.Left);
        Assert.Equal(zoomed.Top, surface.FrameRectDip.Top);
    });

    [Fact]
    public void RestoredPortraitCropStartsAtTheTopBeforeTheFirstLayout() => StaTestHost.Run(() =>
    {
        var document = AnnotationDocument.CreateFor(360, 1440);
        document.SourceCropOrigin = new PointD(40, 16);
        using var host = EditorWindowHost.Create(Solid(1500, 1500, 48), document,
            beforeShow: window => window.Editor.RestoreSavedGeometry());
        var surface = Field<AnnotationEditorSurface>(host.Editor, "_surface");
        Assert.True(surface.FrameRectDip.Height > surface.ActualHeight);
        Assert.InRange(surface.FrameRectDip.Top, 15, 17);
    });

    [Fact]
    public void InsertedJpegKeepsTheCameraOrientationAfterClosingTheStream() => StaTestHost.Run(() =>
    {
        BitmapSource image;
        using (var stream = new System.IO.MemoryStream())
        {
            var metadata = new BitmapMetadata("jpg");
            metadata.SetQuery("/app1/ifd/{ushort=274}", (ushort)6);
            var encoder = new JpegBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(Solid(80, 40, 36), null, metadata, null));
            encoder.Save(stream);
            stream.Position = 0;
            image = AnnotationImageStore.DecodeUpright(stream);
        }
        Assert.True(image.IsFrozen);
        Assert.Equal((40, 80), (image.PixelWidth, image.PixelHeight));
        image.CopyPixels(new byte[40 * 80 * 4], 40 * 4, 0);
    });

    [Theory]
    [InlineData("Bgr24")]
    [InlineData("Bgr32")]
    [InlineData("Bgra32")]
    public void CropAndRedoKeepEveryChannelWithoutAFrameSizedManagedArray(string formatName) => StaTestHost.Run(() =>
    {
        PixelFormat format = formatName switch { "Bgr24" => PixelFormats.Bgr24, "Bgr32" => PixelFormats.Bgr32, _ => PixelFormats.Bgra32 };
        const int width = 1031, height = 740;
        int channels = format.BitsPerPixel / 8;
        byte[] pixels = new byte[width * height * channels];
        new Random(23).NextBytes(pixels);
        var bitmap = BitmapSource.Create(width, height, 96, 96, format, null, pixels, width * channels);
        bitmap.Freeze();
        using var host = EditorWindowHost.Create(bitmap);
        host.Window.ConfirmClose = () => EditorCloseChoice.DontSave;
        var surface = Field<AnnotationEditorSurface>(host.Editor, "_surface");
        var controller = Controller(host.Editor);
        const int w = 1001, h = 701;
        long start = GC.GetAllocatedBytesForCurrentThread();
        host.Editor.ApplyCrop(new RectD(7, 9, w, h));
        long used = GC.GetAllocatedBytesForCurrentThread() - start;
        Check();
        Assert.True(controller.PerformUndo());
        Assert.True(controller.PerformRedo());
        Check();
        Assert.True(used < w * h * 4, $"Allocated {used} bytes during crop");
        void Check()
        {
            var actual = new byte[w * h * 4];
            surface.Frame.Bitmap.CopyPixels(actual, w * 4, 0);
            var expected = new byte[actual.Length];
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = ((y + 9) * width + x + 7) * channels, j = (y * w + x) * 4;
                pixels.AsSpan(i, 3).CopyTo(expected.AsSpan(j));
                expected[j+3] = format == PixelFormats.Bgra32 ? pixels[i+3] : (byte)255;
            }
            Assert.True(expected.AsSpan().SequenceEqual(actual));
        }
    });

    [Fact]
    public void ScaledDecodedFrameCanBeFlattenedOnAnotherSta() => StaTestHost.Run(() =>
    {
        var encoded = ImageCodec.EncodePng(Solid(240, 180, 77));
        var picture = ImageCodec.TryDecodePng(encoded)!;
        Assert.True(picture.IsFrozen);
        var page = Solid(120, 90, 0);
        var doc = AnnotationDocument.CreateFor(120, 90);
        doc.Add(new ImageAnnotation
        {
            Rect = new RectD(0, 0, 120, 90), AssetFileName = "paste.png", SourceWidth = 240, SourceHeight = 180,
        });
        var rendered = StaThreadTask.RunAsync(() => CaptureCommitService.Flatten(page, doc,
            new Dictionary<string, BitmapSource> { ["paste.png"] = picture }), "Test scaled paste")
            .GetAwaiter().GetResult();
        var pixel = new byte[4];
        rendered.CopyPixels(new Int32Rect(60, 45, 1, 1), pixel, 4, 0);
        Assert.Equal(new byte[] { 77, 77, 77, 255 }, pixel);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReducedLinesMatchTheHighQualityScreenAndBaseRemainsExact(bool export) => StaTestHost.Run(() =>
    {
        const int w = 2400, h = 96;
        byte[] bytes = new byte[w * h * 4];
        for (int i = 0; i < bytes.Length; i += 4)
        {
            bytes[i] = bytes[i+1] = bytes[i+2] = (byte)(i % 12 == 0 ? 0 : 255);
            bytes[i+3] = 255;
        }
        var source = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, bytes, w * 4);
        source.Freeze();
        var doc = new AnnotationDocument();
        var renderer = new AnnotationRenderer(AnnotationImageStore.FromDecoded(
            new Dictionary<string, BitmapSource> { ["lines.png"] = source }));
        var identity = AnnotationFlattener.Flatten(source, doc, renderer);
        var actual = new byte[bytes.Length];
        identity.CopyPixels(actual, w * 4, 0);
        Assert.True(bytes.AsSpan().SequenceEqual(actual));
        doc.Add(new ImageAnnotation { Rect = new RectD(0, 0, 800, 32), AssetFileName = "lines.png", SourceWidth = w, SourceHeight = h });
        var reduced = export ? ImageExportRenderer.Render(source, new ImageExportOptions { LongEdge = 800 }, Colors.Red)
            : AnnotationFlattener.Flatten(Solid(800, 32, 0), doc, renderer);
        var element = new Image { Source = source, Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(element, BitmapScalingMode.HighQuality);
        element.Measure(new Size(800, 32));
        element.Arrange(new Rect(0, 0, 800, 32));
        var expected = new RenderTargetBitmap(800, 32, 96, 96, PixelFormats.Pbgra32);
        expected.Render(element);
        var good = new byte[800 * 32 * 4];
        expected.CopyPixels(good, 800 * 4, 0);
        reduced.CopyPixels(actual, 800 * 4, 0);
        Assert.NotEqual(byte.MaxValue, good[400]);
        Assert.True(good.AsSpan().SequenceEqual(actual.AsSpan(0, good.Length)));
    });
}
