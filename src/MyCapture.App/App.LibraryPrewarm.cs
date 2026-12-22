using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;

namespace MyCapture.App;

public partial class App
{
    private EditorPrewarmScheduler? _libraryPrewarm;

    /// <summary>
    /// Prepares the library window when the pointer settles on the tray icon, a moment before the click that
    /// opens it. Prepared with the app, it made every capture carry its memory whether it was ever opened or
    /// not. A visit that meets work is dropped: the next one asks again, so nothing polls.
    /// </summary>
    private void RequestLibraryPrewarm()
    {
        _libraryPrewarm ??= new EditorPrewarmScheduler(
            action => Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, action),
            EditorPrewarmBusy,
            LibraryPrewarmStopped,
            static () => { },
            () => _ = WarmLibraryAtIdleAsync());
        _libraryPrewarm.Request();
    }

    // The gate exists once the library has been on screen.
    private bool LibraryPrewarmStopped() =>
        _editorPrewarmGallery is not null || _shutdownRequested || Dispatcher.HasShutdownStarted;

    private async Task WarmLibraryAtIdleAsync()
    {
        try
        {
            // The pointer may leave again. What the preparation left behind then goes at the next quiet moment,
            // not in the next capture.
            if (await GalleryPrewarm.RunAtIdleAsync(EnsureGalleryWindow, () => LibraryPrewarmStopped() || EditorPrewarmBusy()))
                ScheduleIdleMemoryReclamation();
            else _libraryPrewarm?.Interrupted();
        }
        catch (Exception ex) { _log?.LogDebug(ex, "Library prewarm failed"); }
    }
}
