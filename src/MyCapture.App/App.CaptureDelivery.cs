using Microsoft.Extensions.Logging;
using MyCapture.App.Capture;
using MyCapture.App.Diagnostics;
using MyCapture.App.Editing;
using MyCapture.App.Pinning;
using MyCapture.Core.Capture;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Platform.Display;
using MyCapture.Platform.Shell;

namespace MyCapture.App;

public partial class App
{
    /// <summary>
    /// Runs one still capture's delivery and returns what its session waits for: the capture in the library
    /// (<see cref="CaptureSelectionCompletedEventArgs.Saved"/>), or the whole delivery when nothing was saved.
    /// Copies keep their order without the session (CopyGate and the request number in ClipboardImageService).
    /// </summary>
    private Task DeliverCaptureAsync(CaptureSelectionCompletedEventArgs selection,
        Func<CaptureSelectionCompletedEventArgs, Task> deliver)
    {
        var saved = new TaskCompletionSource();
        selection.Saved = () => saved.TrySetResult();
        Task delivery = ObserveCaptureDeliveryAsync(deliver(selection), saved.Task);
        // An earlier capture can still wait for its copy; exit and idle work wait for both.
        _capturePersistenceTask = _capturePersistenceTask.IsCompleted
            ? delivery : Task.WhenAll(_capturePersistenceTask, delivery);
        return Task.WhenAny(saved.Task, delivery).Unwrap();
    }

    private async Task ObserveCaptureDeliveryAsync(Task delivery, Task saved)
    {
        await Task.WhenAny(saved, delivery);
        bool copyOutlivesSession = !delivery.IsCompleted;
        try { await ObserveMemoryWorkAsync(delivery); }
        catch (Exception error) when (saved.IsCompleted && error is not OutOfMemoryException)
        {
            // The session went on once the capture was saved, so its own failure handling no longer sees this.
            _log?.LogError(error, "Could not finish reporting a saved capture");
        }

        // What waits for a capture's end was asked when its session ended, before this copy reported.
        if (!copyOutlivesSession || _overlay?.IsActive == true) return;
        _storeRating?.NotifyFlowEnded();
        RequestLibraryMaintenance();
    }

    /// <summary>The same independent copy, receipt and failure delivery for both still-capture paths.</summary>
    private CaptureDelivery BeginCaptureDelivery(CaptureSelectionCompletedEventArgs selection, bool preserveEditor = false)
    {
        Task<CaptureSelectionSource>? lateSource = selection.PendingSource;
        CaptureSelectionSource source = lateSource is { IsCompletedSuccessfully: true } ready
            ? ready.Result : new CaptureSelectionSource(selection.SourceTitle, selection.SourcePageUrl, selection.SourceDetails);
        if (lateSource?.IsCompleted == true) lateSource = null;
        CaptureRecord pending = CapturePersistenceService.CreatePendingRecord(selection.SelectedBitmap,
            selection.Frame.DpiScale, selection.SourceTitle, selection.Frame.Monitor?.DeviceName ?? string.Empty,
            initialRenderShowsSourceWindowTitle: _settings?.Export.ShowSourceWindowTitle == true,
            sourcePageUrl: source.PageUrl, sourceDetails: source.Details);
        if (pending.SourcePageUrl.Length > 0) pending.Tags = UiText.Get("Capture.WebpageTag");
        var png = new CapturePng(selection.SelectedBitmap, pending.SourcePageUrl,
            pending.InitialRenderShowsSourceWindowTitle == true ? pending.SourceWindowTitle : null);
        // Start before persistence; a failed disk write must not discard the clipboard result.
        Task<CaptureCopyResult>? copy = _commit?.CopyCapturedRegionAsync(selection.SelectedBitmap, selection.SourceTitle,
            pending.InitialRenderShowsSourceWindowTitle, pending.SourcePageUrl,
            CaptureProvenance.FromRecord(pending), CaptureSelectionProvenance.Pending(selection), png,
            ClipboardCapture.From(pending).Publish);
        // A selector F3 pin shows the pin instead of the card.
        QuickAccessFirst? first = copy is not null && !selection.PinRequested ? ShowQuickAccessFirst(selection, copy, preserveEditor) : null;
        return new CaptureDelivery(pending, lateSource, copy, first, png, _captureTurn);
    }

    /// <summary>
    /// Opens the pin of a capture taken with F3 on the turn after the selector closed, with the capture's own
    /// identity: the library item being saved is this pin's item, and a source still being read reaches the
    /// open pin (<see cref="PinContent.PendingProvenance"/>).
    /// </summary>
    private async Task PinCapturedRegionAsync(CaptureSelectionCompletedEventArgs selection, CaptureDelivery delivery,
        RegionHistoryEntry? source)
    {
        if (_commit is null) return;
        try
        {
            Task<System.Windows.Media.Imaging.BitmapSource> rendering = _commit.RenderCapturedImageAsync(selection.SelectedBitmap,
                selection.SourceTitle, delivery.Pending.InitialRenderShowsSourceWindowTitle, delivery.Png);
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Send);
            var image = await rendering;
            var region = new Core.Primitives.RectD(selection.Frame.ScreenBounds.Left + selection.BitmapRegion.Left,
                selection.Frame.ScreenBounds.Top + selection.BitmapRegion.Top,
                selection.BitmapRegion.Width, selection.BitmapRegion.Height);
            (_pins ?? throw new InvalidOperationException("Pinning is unavailable.")).PinImageAtRegion(image,
                CaptureProvenance.FromRecord(delivery.Pending), region, PinCaptureLink.From(delivery.Pending), source,
                delivery.LateSource is null ? null : CaptureSelectionProvenance.Pending(selection));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _log?.LogWarning(error, "Could not pin the selected capture");
            NotifyPinFailed();
        }
    }

    private void ReportCaptureSaveFailure(QuickAccessFirst? first, Exception error, bool preserveEditor = false)
    {
        _log?.LogError(error, "Could not persist the captured original");
        string title = UiText.Get("Text_4033027EAEDB");
        string message = LibrarySaveFailureMessage(preserveEditor ? AfterCaptureAction.QuickAccess
            : _settings?.General.AfterCapture ?? AfterCaptureAction.Editor, error);
        try
        {
            if (first is null || !ShowQuickAccessFirstFailure(first, title, message))
                ShowCaptureNotice(title, message, TrayBalloonKind.Error);
        }
        catch (Exception noticeError)
        {
            // The independent copy must still be observed when shell feedback itself fails.
            _log?.LogWarning(noticeError, "Could not show library-save failure notification");
        }
    }

    /// <param name="cardFollows">The receipt card shows next and reports a failed copy itself, with its retry.</param>
    private async Task<CaptureCopyResult> CompleteCaptureCopyAsync(CaptureDelivery delivery, CaptureRecord? saved,
        bool opensCaptureEditor, bool cardFollows)
    {
        if (delivery.Copy is null) return CaptureCopyResult.Failed;
        CaptureCopyResult copied = CaptureCopyResult.Failed;
        try
        {
            copied = await delivery.Copy;
            ReceiptTimeline.Mark?.Invoke("copy-resumed");
        }
        catch (Exception error)
        {
            _log?.LogWarning(error, "Automatic region-capture clipboard copy failed unexpectedly");
        }
        if (delivery.First is { } first) ReportCopyToQuickAccessFirst(first, copied);
        // Something the user copied since is still there: nothing to retry, and no failure to report.
        if (copied == CaptureCopyResult.Failed && !cardFollows && delivery.First is not { CopyFailureShown: true, SaveFailed: false })
        {
            // Point to the editor only when it opens with this capture; a preserved editor belongs to an
            // older image. A saved capture without one is copied again from the library.
            string message = UiText.Get(opensCaptureEditor
                ? saved is null ? "Text_4048C8E18C61" : "Text_9E0860CEAEC2"
                : saved is null ? "Capture.CopyFailedRecapture" : "Capture.CopyFailedLibrary");
            try
            {
                if (delivery.Turn == _captureTurn) ShowCaptureNotice(UiText.Get("Text_422F61DDCB7C"), message, TrayBalloonKind.Warning);
                // The newer capture has the screen, and its own copy takes the clipboard next.
                else _log?.LogInformation("Automatic copy of an earlier capture failed after a newer capture had started");
            }
            catch (Exception error) { _log?.LogWarning(error, "Could not show automatic clipboard failure notification"); }
        }
        return copied;
    }

    private void RecordManualCaptureRegion(CaptureSelectionCompletedEventArgs selection)
    {
        // Full-screen/window/scroll selections have synthetic bounds and opt out explicitly.
        if (!selection.RecordForRepeat || _lastRegions is null) return;
        try
        {
            var region = new Core.Primitives.RectD(selection.Frame.ScreenBounds.Left + selection.BitmapRegion.Left,
                selection.Frame.ScreenBounds.Top + selection.BitmapRegion.Top,
                selection.BitmapRegion.Width, selection.BitmapRegion.Height).ToPixelBounds();
            MonitorInfo? monitor = selection.Frame.Monitor ?? MonitorEnumerator.GetAll().FirstOrDefault(candidate =>
                region.Left >= candidate.Bounds.Left && region.Top >= candidate.Bounds.Top
                && region.Right <= candidate.Bounds.Right && region.Bottom <= candidate.Bounds.Bottom);
            _lastRegions.Record(monitor is null ? RegionHistoryEntry.Legacy(region)
                : new RegionHistoryEntry(region, monitor.DeviceName, monitor.Bounds, monitor.Dpi));
        }
        catch (Exception error) { _log?.LogWarning(error, "Could not update capture region history"); }
    }

    private sealed record CaptureDelivery(CaptureRecord Pending, Task<CaptureSelectionSource>? LateSource,
        Task<CaptureCopyResult>? Copy, QuickAccessFirst? First, CapturePng Png, int Turn);
}
