namespace MyCapture.App.Editing;

/// <summary>Dispatcher-owned, one-shot startup work that survives a busy first idle turn.</summary>
internal sealed class EditorPrewarmScheduler(
    Action<Action> postIdle,
    Func<bool> isBusy,
    Func<bool> shouldStop,
    Action retryLater,
    Action prewarm)
{
    private bool _queued;
    private bool _finished;
    private bool _attempted;
    private bool _galleryVisible;

    internal void Request()
    {
        if (_finished || _attempted || _queued || _galleryVisible) return;
        _queued = true;
        postIdle(TryRun);
    }

    internal void EditorOpened() => _finished = true;

    // Only an explicit interruption reopens the one-shot gate. A successful, failed
    // or still running prewarm must never create a second hidden editor.
    internal void Interrupted()
    {
        if (!_attempted || _finished || shouldStop()) return;
        _attempted = false;
        if (_galleryVisible) return; // Gallery hide/close will request again.
        if (isBusy()) retryLater();
        else Request();
    }

    // The host requests again on Hide/Closed. A visible gallery does not poll.
    internal void SetGalleryVisible(bool visible) => _galleryVisible = visible;

    private void TryRun()
    {
        _queued = false;
        if (_finished) return;
        if (shouldStop())
        {
            _finished = true;
            return;
        }
        // Recheck after queueing: the gallery can open before this idle turn.
        if (_galleryVisible) return;
        if (isBusy())
        {
            // A flow-end event can retry immediately. The host's delayed fallback covers
            // asynchronous capture completion without spinning the idle queue while busy.
            retryLater();
            return;
        }
        // Consume before calling out: an exception or reentrant request must not repeat it.
        _attempted = true;
        prewarm();
    }
}
