using MyCapture.Core.Settings;

namespace MyCapture.Core.Queue;

public sealed partial class CaptureQueue
{
    /// <summary>
    /// Takes the saved settings over. Cleanup and an index write follow only when they change what the
    /// library keeps or where new captures go: once, off the calling thread. The task is that write.
    /// </summary>
    public Task ApplyLimitsAsync(QueueSettings limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        QueueSettings previous = _limits;
        // The queue shares this object with the live settings, so it follows them even when nothing it keeps differs.
        _limits = limits;
        if (_folderStateActivated && limits.DefaultCaptureFolderId is { } folderId && FindFolder(folderId) is null)
            limits.DefaultCaptureFolderId = null;
        bool keepsDiffer = limits.MaxItems != previous.MaxItems
            || CaptureRetention.TimeToLive(limits) != CaptureRetention.TimeToLive(previous);
        bool destinationDiffers = limits.DefaultCaptureFolderId != previous.DefaultCaptureFolderId
            || limits.UseCurrentFolderForNewCaptures != previous.UseCurrentFolderForNewCaptures;
        if (!keepsDiffer && !destinationDiffers) return Task.CompletedTask;
        if (keepsDiffer) EnforceLimits();
        return SaveAsync();
    }
}
