using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using MyCapture.App.Capture;
using MyCapture.App.Gallery;
using MyCapture.Core.Queue;
using MyCapture.Platform.Shell;

namespace MyCapture.App;

/// <summary>
/// Deleting a capture from its card. As in the library, it moves to the Recycle Bin without a
/// question, and the answer offers Undo.
/// </summary>
public partial class App
{
    /// <summary>
    /// A card's hold on its capture: the library's cleanup leaves the capture alone while the card is
    /// open. The hold keeps a deletion away too, so the card lets go of it to delete the capture itself.
    /// </summary>
    private sealed class CardCaptureLease(CaptureQueue queue, Guid id) : IDisposable
    {
        private IDisposable? _lease = queue.AcquireEvictionLease(id);
        private bool _closed;

        internal void Release()
        {
            _lease?.Dispose();
            _lease = null;
        }

        /// <summary>The capture stayed; its card, when still open, holds it again.</summary>
        internal void Retake()
        {
            if (!_closed) _lease ??= queue.AcquireEvictionLease(id);
        }

        public void Dispose()
        {
            _closed = true;
            Release();
        }
    }

    /// <summary>
    /// Moves a card's capture to the Recycle Bin and offers Undo in the card's corner. The clipboard
    /// and the pins made from the capture keep their image.
    /// </summary>
    private async Task<CaptureDeletionResult> DeleteCaptureFromCardAsync(CaptureRecord record, CardCaptureLease hold, QuickAccessWindow? card)
    {
        CaptureDeletionResult result = CaptureDeletionResult.InUse;
        try { return result = await RecycleCaptureAsync(record, hold, card); }
        finally
        {
            // A card closed meanwhile can no longer say that its capture stayed.
            if (result != CaptureDeletionResult.Deleted && card is not { IsOpen: true })
                ShowCommandNotice(UiText.Get("QuickAccess.Delete"), result == CaptureDeletionResult.RecycleBinUnavailable
                    ? LibraryPermanentDeletion.KeptStatus(1) : UiText.Get("QuickAccess.DeleteKept"), TrayBalloonKind.Warning);
        }
    }

    private async Task<CaptureDeletionResult> RecycleCaptureAsync(CaptureRecord record, CardCaptureLease hold, QuickAccessWindow? card)
    {
        // Without the recovery journal there would be no way back.
        if (_queue is not { } queue || _commit is not { } commit || _persistence is not { } persistence
            || _libraryRecovery is not { } recovery)
            throw new InvalidOperationException("The capture library is unavailable.");
        int turn = _captureTurn;
        // A page address still being written into the image files holds the capture for a moment.
        await persistence.WaitForSourceBackfillAsync(record.Id);
        bool CanRemove(Guid id) => !commit.IsRecordBusy(id);
        Guid batch = Guid.NewGuid();
        CaptureBatchRemovalResult result;
        hold.Release();
        try
        {
            Task<CaptureBatchRemovalResult> move;
            // The batch tag flows into the removal worker with the call.
            using (recovery.BeginBatch(batch)) move = queue.RemoveManyAsync([record.Id], CanRemove);
            result = await move;
            _ = await LibraryPermanentDeletion.ResolveAsync(result.RecycleUnavailableIds,
                count => card is { IsOpen: true } && LibraryPermanentDeletion.Confirm(card, count),
                remaining => queue.RemoveManyPermanentlyAsync(remaining, CanRemove));
        }
        finally
        {
            if (queue.Find(record.Id) is not null) hold.Retake();
        }

        if (queue.Find(record.Id) is not null)
            return result.RecycleUnavailableIds.Count > 0 ? CaptureDeletionResult.RecycleBinUnavailable : CaptureDeletionResult.InUse;
        ShowLibraryChange();
        if (result.RemovedCount > 0) OfferCaptureUndo(queue, recovery, record.Id, batch, turn);
        return CaptureDeletionResult.Deleted;
    }

    private void OfferCaptureUndo(CaptureQueue queue, RecoverableLibraryService recovery, Guid id, Guid batch, int turn)
    {
        Task<LibraryUndoResult>? undone = null;
        // The notification and the library's Ctrl+Z undo the same deletion: the second finds it done and
        // goes on to the change before it.
        async Task<LibraryUndoResult> UndoAsync()
        {
            if (undone is not null && await undone != LibraryUndoResult.RetryableFailure) return LibraryUndoResult.Invalidated;
            return await (undone = RestoreAsync());
        }

        async Task<LibraryUndoResult> RestoreAsync()
        {
            // An open library reports the result on its status line, like a deletion of its own.
            if (_galleryWindow is { IsVisible: true } gallery)
                return await gallery.UndoDeleteAsync(batch) ? LibraryUndoResult.Restored : LibraryUndoResult.RetryableFailure;
            LibraryBatchRestoreResult result = await recovery.RestoreBatchAsync(batch);
            return result.Failed > 0 ? LibraryUndoResult.RetryableFailure
                : result.Restored > 0 ? LibraryUndoResult.Restored : LibraryUndoResult.Invalidated;
        }

        queue.LibraryUndo.Record(LibraryUndoKind.Delete, UndoAsync);
        // Below the turn in which the card starts to leave, so the notification takes the corner it frees.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            // A newer capture has the corner; the library still undoes this deletion.
            if (turn != _captureTurn) return;
            _shellPresenter?.ShowActionNotification(UiText.Get("QuickAccess.Deleted"), UiText.Get("QuickAccess.DeletedDetail"),
                UiText.Get("LibraryUndo_Action"), () => _ = UndoCardDeletionAsync(id, UndoAsync), answersCommand: true);
        }));
    }

    /// <summary>Brings the capture back, and its card with it.</summary>
    private async Task UndoCardDeletionAsync(Guid id, Func<Task<LibraryUndoResult>> undo)
    {
        int turn = _captureTurn;
        LibraryUndoResult result;
        try { result = await undo(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _log?.LogWarning(error, "Could not restore a capture deleted from its card");
            result = LibraryUndoResult.RetryableFailure;
        }

        if (result == LibraryUndoResult.RetryableFailure)
        {
            ShowCommandNotice(UiText.Get("LibraryUndo_ActionName"), UiText.Get("LibraryRecovery_Failed"), TrayBalloonKind.Warning);
            return;
        }
        ShowLibraryChange();
        // Restoring makes a new record of the same capture. A capture taken meanwhile has the corner.
        if (turn == _captureTurn && _queue?.Find(id) is { } restored) await ShowSavedCaptureCardAsync(restored);
    }

    private void ShowLibraryChange()
    {
        _galleryWindow?.RefreshFromQueue();
        if (_tray?.IsInitialized == true) _tray.SetCaptureCount(_queue?.Count ?? 0);
    }
}
