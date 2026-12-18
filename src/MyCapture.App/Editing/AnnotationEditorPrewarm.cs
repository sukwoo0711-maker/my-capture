using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;

namespace MyCapture.App.Editing;

/// <summary>
/// Builds the image editor once, off screen, while the resident app is idle after launch, so the
/// first editor after a capture does not pay first-use costs: the editor's code, the command bar's
/// and inspector's templates, icons and fonts, and the first layout and drawing of its surface.
/// </summary>
/// <remarks>
/// An unshown host supplies the real window's resource and sizing inputs, without an HWND,
/// draft session, preference write or clipboard access. It is closed after off-screen drawing.
/// </remarks>
internal static class AnnotationEditorPrewarm
{
    private const int ImageWidth = 64, ImageHeight = 36;

    /// <summary>The editor's opening size on a common display (DIPs), so the command bar lays out fully.</summary>
    private static readonly Size Viewport = new(1000, 640);

    internal static void Run()
    {
        foreach (Action step in Steps()) step();
    }

    // A capture or a real editor can arrive between any two sizing passes. Finish
    // only the current pass, then leave the remaining work to the real editor.
    internal static async Task<bool> RunAtIdleAsync(Func<bool> shouldStop)
    {
        foreach (Action step in Steps())
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (shouldStop()) return false;
            step();
        }
        return true;
    }

    private static IEnumerable<Action> Steps()
    {
        BitmapSource bitmap = BitmapSource.Create(ImageWidth, ImageHeight, 96, 96, PixelFormats.Bgr32, null,
            new byte[ImageWidth * ImageHeight * 4], ImageWidth * 4);
        bitmap.Freeze();
        var region = new RectD(0, 0, ImageWidth, ImageHeight);
        IReadOnlyList<MonitorInfo> monitors = MonitorEnumerator.GetAll();
        AnnotationEditorWindow? host = null;
        try
        {
            yield return () =>
            {
                Application? application = Application.Current;
                Window? mainWindow = application?.MainWindow;
                try
                {
                    host = AnnotationEditorWindow.CreatePrewarmHost(new FrozenFrame(bitmap, region, null, 0),
                        region, bitmap, monitors, CaptureProvenance.None, deferSizing: true);
                }
                finally
                {
                    // WPF assigns its first constructed Window as MainWindow even without Show.
                    // Restore it immediately, before input can open a real window.
                    if (application is not null && (host is null || ReferenceEquals(application.MainWindow, host)))
                        application.MainWindow = mainWindow;
                }
            };
            AnnotationEditorWindow prepared = host!;
            foreach (Action step in prepared.PrewarmSizingSteps(monitors)) yield return step;
            yield return () =>
            {
                prepared.Editor.Measure(Viewport);
                prepared.Editor.Arrange(new Rect(Viewport));
            };
            yield return () =>
            {
                var target = new RenderTargetBitmap((int)Viewport.Width, (int)Viewport.Height, 96, 96, PixelFormats.Pbgra32);
                target.Render(prepared.Editor);
            };
            // A source chip has a separate exact chrome key. Reuse the same tree to measure
            // it: a second full editor otherwise survives the resident app's first GC while
            // WPF's finalizable layout resources are being released.
            foreach (Action step in prepared.PrewarmSizingSteps(monitors, CaptureProvenance.Create(appName: "MyCapture")))
                yield return step;
        }
        finally
        {
            host?.Close();
        }
    }
}
