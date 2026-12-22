using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;

namespace MyCapture.App;

public partial class App
{
    private EditorPrewarmScheduler? _libraryPrewarm;

    /// <summary>
    /// Prepares the library window once the image editor's turn is over. Building it holds this thread for a
    /// moment, so it waits, like a memory collection, until nothing of the app is in use. A request that meets
    /// work is dropped: every flow that ends asks again (see <see cref="ReclaimIdleMemory"/>), so nothing polls.
    /// </summary>
    private void RequestLibraryPrewarm()
    {
        if (!_editorPrewarmEnded && !EditorPrewarmStopped()) return;
        _libraryPrewarm ??= new EditorPrewarmScheduler(
            action => Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, action),
            () => !CanReclaimIdleMemory(),
            LibraryPrewarmStopped,
            static () => { },
            () => _ = WarmLibraryAtIdleAsync());
        _libraryPrewarm.Request();
    }

    // The gate exists once the library has been on screen. The first-page probe measures an unprepared open.
    private bool LibraryPrewarmStopped() =>
        _editorPrewarmGallery is not null || _shutdownRequested || Dispatcher.HasShutdownStarted
        || s_residentProbe is { } probe && (probe.LibraryFirstPage || probe.Has("no-library-prewarm"));

    private async Task WarmLibraryAtIdleAsync()
    {
        try
        {
            // What the preparation left behind goes at the next quiet moment, not in the first capture: the
            // picture taken there has WPF ask for a collection that would carry all of it.
            if (await GalleryPrewarm.RunAtIdleAsync(EnsureGalleryWindow, () => LibraryPrewarmStopped() || !CanReclaimIdleMemory()))
                ScheduleIdleMemoryReclamation();
            else _libraryPrewarm?.Interrupted();
        }
        catch (Exception ex) { _log?.LogDebug(ex, "Library prewarm failed"); }
    }
}
