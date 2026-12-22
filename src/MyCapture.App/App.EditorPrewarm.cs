using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;

namespace MyCapture.App;

public partial class App
{
    private EditorPrewarmScheduler? _editorPrewarm;
    private EditorPrewarmGalleryGate? _editorPrewarmGallery;
    private DispatcherTimer? _editorPrewarmRetry;
    private bool _imageEditorOpened;
    private bool _editorPrewarmEnded;

    private void StartEditorPrewarm()
    {
        _editorPrewarm ??= new EditorPrewarmScheduler(
            action => Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, action),
            EditorPrewarmBusy,
            EditorPrewarmStopped,
            RetryEditorPrewarmLater,
            () => _ = WarmEditorAtIdleAsync());
        _editorPrewarm.SetGalleryVisible(_editorPrewarmGallery?.IsVisible == true);
        // Independent of the selector callback: its early return must not lose this work.
        // A separate idle turn still lets the selector queue its reader prewarm first.
        _libraryFirstPageTiming?.Queued("editor-prewarm-request");
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(RequestEditorPrewarm));
    }

    private bool EditorPrewarmBusy() =>
        _overlay?.IsActive == true || _recorder?.IsActive == true || _recorder?.HasRecordingSession == true
        || _preparingAdvancedCapture || _overlay?.IsCountingDown == true || _scrollCancellation is not null
        || _textCaptureCancellation is not null || !_capturePersistenceTask.IsCompleted
        || _preparingExit || _storeInstallationPending;

    private bool EditorPrewarmStopped() =>
        _imageEditorOpened || _shutdownRequested || Dispatcher.HasShutdownStarted
        || s_residentProbe?.Has("no-editor-prewarm") == true;

    private async Task WarmEditorAtIdleAsync()
    {
        try
        {
            using var timing = _libraryFirstPageTiming?.Begin("editor-prewarm");
            if (await AnnotationEditorPrewarm.RunAtIdleAsync(() =>
                EditorPrewarmStopped() || EditorPrewarmBusy() || _editorPrewarmGallery?.IsVisible == true))
                timing?.Complete();
            else
            {
                _editorPrewarm?.Interrupted();
                return;
            }
        }
        catch (Exception ex) { _log?.LogDebug(ex, "Image editor prewarm failed"); }
        _editorPrewarmEnded = true;
        RequestLibraryPrewarm();
    }

    private void RequestEditorPrewarm()
    {
        _editorPrewarmRetry?.Stop();
        if (_shutdownRequested || Dispatcher.HasShutdownStarted) return;
        _editorPrewarm?.Request();
    }

    private void RetryEditorPrewarmLater()
    {
        if (_editorPrewarmRetry is null)
        {
            _editorPrewarmRetry = new DispatcherTimer(DispatcherPriority.ApplicationIdle, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(250),
            };
            _editorPrewarmRetry.Tick += (_, _) => RequestEditorPrewarm();
        }
        _editorPrewarmRetry.Start();
    }

    private void ObserveEditorPrewarmWindow(Window window)
    {
        if (window is GalleryWindow)
        {
            _editorPrewarmGallery ??= new EditorPrewarmGalleryGate(
                visible => _editorPrewarm?.SetGalleryVisible(visible),
                () => _editorPrewarmRetry?.Stop(),
                RequestEditorPrewarm);
            _editorPrewarmGallery.Observe(window);
            return;
        }
        if (window is not AnnotationEditorWindow) return;
        _imageEditorOpened = true;
        _editorPrewarmRetry?.Stop();
        _editorPrewarm?.EditorOpened();
    }
}
