using Microsoft.Extensions.Logging;
using MyCapture.App.Capture;
using MyCapture.App.Editing;
using MyCapture.Core.Queue;
using MyCapture.Platform.Display;
using System.Windows.Threading;

namespace MyCapture.App;

public partial class App
{
    private async Task SaveEditorScreenCaptureAsync(CaptureSelectionCompletedEventArgs selection)
    {
        IDisposable? pendingReceipt = null;
        bool sessionReleased = false;
        try
        {
            if (_settings?.General.PlayCaptureSound == true) CaptureShutterSound.Play();
            CaptureDelivery delivery = BeginCaptureDelivery(selection, preserveEditor: true);
            CaptureRecord? record = null;
            try
            {
                if (_persistence is null || _commit is null)
                    throw new InvalidOperationException("Capture persistence is unavailable.");
                // This capture has no edit session. Protect it while the copy or the posted
                // receipt waits, including when persistence releases its own lease on return.
                pendingReceipt = _queue?.AcquireEvictionLease(delivery.Pending.Id);
                record = await _persistence.PersistPendingOriginalAsync(delivery.Pending, selection.SelectedBitmap, png: delivery.Png,
                    lateSource: delivery.LateSource);
            }
            catch (Exception error)
            {
                _overlay?.FailSelectionWrite();
                ReportCaptureSaveFailure(delivery.First, error, preserveEditor: true);
            }

            if (record is not null) _lastCapture = record.Id;
            bool receiptTaken = delivery.First is { } first && record is not null && BindQuickAccessFirst(first, record);
            bool receiptDue = record is not null && _services is not null && !receiptTaken;
            if (receiptDue) _latestReceipt = record!.Id;
            if (delivery.LateSource is { } lateSource)
                _sourceBackfillTask = Task.WhenAll(_sourceBackfillTask,
                    BackfillLateSourceAsync(delivery.Pending, published: record is not null, lateSource));
            RecordManualCaptureRegion(selection);
            try { _tray?.SetCaptureCount(_queue?.Count ?? 0); }
            catch (Exception error) { _log?.LogWarning(error, "Could not update tray count"); }
            // As in OnCaptureSelectionCompletedAsync: the next capture waits for the save, not for the copy.
            if (record is not null && selection.PracticeTarget is null)
            {
                sessionReleased = true;
                RestoreTrayAfterCapture();
                selection.Saved?.Invoke();
            }

            CaptureCopyResult copied = await CompleteCaptureCopyAsync(delivery, record, opensCaptureEditor: false, cardFollows: receiptDue);
            // Counted like any still capture; this path never opens a pin.
            bool delivered = record is not null && copied != CaptureCopyResult.Failed;
            RecordStoreRatingCapture(delivered, practice: selection.PracticeTarget is not null, pinRequested: false);
            ResolveStoreRatingCapture(delivery.First, delivered);
            PublishPracticeCapture(selection, record?.Id);
            if (record is null) return;

            if (delivery.Turn == _captureTurn) _overlay?.CurrentEditor?.ShowCaptureBlocked(copied.ReceiptText());
            if (receiptDue)
            {
                MonitorInfo monitor = selection.Frame.Monitor ?? MonitorEnumerator.GetFromCursor();
                IDisposable? receiptLease = pendingReceipt;
                // The selector and its persistence transition finish before the fallback receipt is shown.
                // A practice capture's card carries no rating invitation, as on the card-first path.
                _ = Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
                {
                    try
                    {
                        if (_latestReceipt != record.Id || _preparingAdvancedCapture || _overlay?.IsSelecting == true) return;
                        ShowQuickAccess(record, selection.SelectedBitmap, monitor, copied, preserveEditor: true,
                            practice: selection.PracticeTarget is not null);
                    }
                    finally { receiptLease?.Dispose(); }
                }));
                pendingReceipt = null;
            }
            _log?.LogInformation("Captured editor screen as a separate library record {RecordId}", record.Id);
        }
        finally
        {
            pendingReceipt?.Dispose();
            // A newer capture may already own the tray icon.
            if (!sessionReleased) RestoreTrayAfterCapture();
        }
    }
}
