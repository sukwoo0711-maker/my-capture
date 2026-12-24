using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using MyCapture.App.Capture;
using MyCapture.App.Diagnostics;
using MyCapture.App.Editing;
using MyCapture.App.Store;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Platform.Display;
using MyCapture.Platform.Shell;

namespace MyCapture.App;

/// <summary>
/// Card first: a still capture's quick access card shows on the dispatcher turn after the automatic
/// copy reports, while the capture may still be saved, instead of after both.
/// </summary>
/// <remarks>
/// <para>
/// The card says the capture is on the clipboard, so a paste right after it appears must paste this
/// capture: it waits for the copy, at most <see cref="QuickAccessFirstCopyWait"/>. Meanwhile the lifted
/// capture holds still where it was taken. A copy still running after that (a very large capture) gets
/// its card anyway, whose status says 복사 중… until the copy reports.
/// </para>
/// <para>
/// The card shows the captured image and takes the flight as before. Its actions that need the saved
/// capture (edit, pin, save, library, copy, copy text, dragging the preview) stay disabled until the
/// save succeeds; then the record, the latest receipt, the card's eviction lease and its actions are
/// bound (<see cref="BindQuickAccessFirst"/>), at once when the save finished while the card waited.
/// </para>
/// <para>
/// A failed save turns the card on screen into the failure, with today's reason, instead of the
/// notification; the recovery editor still opens. A failed copy is the card's own failure to retry
/// with C, unless the card cannot retry it (no saved capture, or the card is gone): then today's
/// notification names where to retry. A copy that left something copied since on the clipboard is not a
/// failure: the card says what was kept and closes as usual. Capture counts, the Store rating record, the
/// first-use tip and the welcome announcement still count only once the save and copy have reported.
/// </para>
/// </remarks>
public partial class App
{
    /// <summary>
    /// Test-only: the card shows after the save and copy, the ordering before card first, so the
    /// receipt probe can compare both in one build. Off in the product.
    /// </summary>
    internal bool ShowsCardAfterSaveForTest { get; set; }

    /// <summary>The longest the card shown first waits for the automatic copy before it shows anyway.</summary>
    internal static readonly TimeSpan QuickAccessFirstCopyWait = TimeSpan.FromSeconds(1);

    /// <summary>Test-only: replaces <see cref="QuickAccessFirstCopyWait"/>; zero shows the card on the turn after the lift.</summary>
    internal TimeSpan? QuickAccessFirstCopyWaitForTest { get; set; }

    /// <summary>Test hook: each notification the still capture handler shows, with its title and message.</summary>
    internal Action<string, string>? CaptureNoticeForTest { get; set; }

    private QuickAccessFirst? _quickAccessFirst;

    /// <summary>
    /// A notification from the still capture handler: a failed save or copy no card reports. It answers the
    /// capture the user just took, whose session is still open or whose editor is opening, so it shows then too.
    /// </summary>
    private void ShowCaptureNotice(string title, string message, TrayBalloonKind kind)
    {
        CaptureNoticeForTest?.Invoke(title, message);
        ShowCommandNotice(title, message, kind);
    }

    /// <summary>
    /// Schedules the card of a capture that will show one, on the turn after its copy reports; null when
    /// the capture shows no card first (another mode, a text capture, no library).
    /// </summary>
    private QuickAccessFirst? ShowQuickAccessFirst(CaptureSelectionCompletedEventArgs e, Task<CaptureCopyResult> copy, bool preserveEditor = false)
    {
        CancelQuickAccessFirst();
        // The conditions of the card after the save (ShowQuickAccess); a scrolling capture shows it without a flight.
        if (ShowsCardAfterSaveForTest || _services is null || _queue is null || _commit is null || e.TextCapture
            || (!preserveEditor && _settings?.General.AfterCapture != AfterCaptureAction.QuickAccess)) return null;
        var first = new QuickAccessFirst(e.SelectedBitmap, e.Frame.Monitor ?? MonitorEnumerator.GetFromCursor())
            { PreserveEditor = preserveEditor, Practice = e.PracticeTarget is not null };
        _quickAccessFirst = first;
        ScheduleQuickAccessFirstCard(first, copy);
        ReceiptTimeline.Mark?.Invoke("card-first-scheduled");
        return first;
    }

    /// <summary>
    /// Posts the card at the lift's priority once the copy has reported, or once it has run for
    /// <see cref="QuickAccessFirstCopyWait"/>: the card then shows before the save's and the copy's own
    /// continuations (Normal priority), and after the lift when the copy has already reported.
    /// </summary>
    private void ScheduleQuickAccessFirstCard(QuickAccessFirst first, Task<CaptureCopyResult> copy)
    {
        void Post() => _ = Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => ShowQuickAccessFirstCard(first, copy)));

        TimeSpan wait = QuickAccessFirstCopyWaitForTest
            ?? (s_residentProbe?.Has("no-copy-wait") == true ? TimeSpan.Zero : QuickAccessFirstCopyWait);
        if (copy.IsCompleted || wait <= TimeSpan.Zero)
        {
            Post();
            return;
        }

        var deadline = new CancellationTokenSource();
        _ = Task.WhenAny(copy, Task.Delay(wait, deadline.Token)).ContinueWith(_ =>
        {
            ReceiptTimeline.Mark?.Invoke(copy.IsCompleted ? "card-copy-done" : "card-copy-wait-over");
            deadline.Cancel();
            deadline.Dispose();
            Post();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void ShowQuickAccessFirstCard(QuickAccessFirst first, Task<CaptureCopyResult> copy)
    {
        if (first.Phase != QuickAccessFirstPhase.Scheduled) return;
        first.Phase = QuickAccessFirstPhase.NotShown;
        // As ShowQuickAccess: never over a selector, or while an advanced capture takes its frame.
        if (!ReferenceEquals(_quickAccessFirst, first) || _settings is null || _preparingAdvancedCapture
            || _overlay?.IsSelecting == true) return;
        ReceiptTimeline.Mark?.Invoke("card-op-start");
        // The newer card replaces the older one at once, without its exit.
        _quickAccess?.CloseNow();
        CaptureFlight? flight = _captureFlight is { } lifted && ReferenceEquals(lifted.Image, first.Image) ? lifted : null;
        QuickAccessWindow? card = null;
        // Decided before the card is built, so an invitation is on the card from its first appearance. A
        // save or copy already known to have failed offers none, rather than one withdrawn as the card shows.
        bool pendingCapture = !first.RatingOutcomeRecorded;
        bool copyFailed = copy.IsCompleted && !(copy.IsCompletedSuccessfully && copy.Result != CaptureCopyResult.Failed);
        bool failedAlready = first.SaveFailed || first.DeferredSaveFailure is not null || copyFailed;
        // The start-at-sign-in question comes before the rating invitation and takes its place.
        bool asksStartup = !failedAlready && OfferStartAtSignInOnCard(first.Practice);
        StoreRatingCoordinator.CardOffer? invitation = failedAlready || asksStartup
            ? null : OfferStoreRatingOnCard(first.Practice, pendingCapture);
        if (pendingCapture) first.PendingRatingOffer = invitation;
        try
        {
            // Made waiting for the copy even when it has finished; its result reaches the card as it
            // shows, before the first frame. A card made at 복사됨 kept about 5 MB more per capture
            // through captures in a row (resident probe capture-30: 583 against 421 MB after 30).
            card = QuickAccessWindow.ForPendingCapture(first.Image, copiedToClipboard: null, first.Monitor,
                _settings.General.FirstCaptureTipShown ? null : UiText.Get("Onboard_FirstCaptureTip"), _receiptKeyboard);
            if (invitation is not null) AttachStoreRatingInvitation(card, invitation);
            if (asksStartup) AttachStartAtSignInQuestion(card);
            ReceiptTimeline.Mark?.Invoke("card-constructed");
            QuickAccessWindow shown = card;
            // A notification already in the corner moves above the card instead of under it.
            shown.Placed += () => _shellPresenter?.RefitNotification();
            shown.Closed += (_, _) =>
            {
                _overlay?.NoteForegroundDismissal(shown.IsCaptureExcluded);
                first.Lease?.Dispose();
                first.Lease = null;
                first.Card = null;
                if (ReferenceEquals(_quickAccessFirst, first)) _quickAccessFirst = null;
                if (ReferenceEquals(_quickAccess, shown)) _quickAccess = null;
                if (first.SavedRecord is { } saved) ShowSavedLocationAfterCard(shown, saved);
                else first.ClosedWithoutDestination = !shown.ChoseLibraryEditOrPin && !shown.WasReplaced && !shown.HasCaptureFailed;
                _storeRating?.NotifyFlowEnded();
            };
            _quickAccess = shown;
            first.Card = shown;
            first.Phase = QuickAccessFirstPhase.Shown;
            // The lifted capture flies into this card; without one the card uses its usual entrance.
            flight?.Land(shown);
            ReceiptTimeline.Mark?.Invoke("card-show");
            shown.Show();
            if (invitation is not null) _storeRating?.NoteCardOfferShown(invitation);
            if (asksStartup) _startAtSignInQuestion!.NoteShown();
            ReceiptTimeline.Mark?.Invoke("card-shown");
            if (first.DeferredSaveFailure is { } failure)
            {
                first.DeferredSaveFailure = null;
                // The card takes over what the notice said while the card waited for its turn.
                if (ShowQuickAccessFirstFailure(first, failure.Title, failure.Message)) _shellPresenter?.DismissNotice();
            }
            // At once when the copy has finished, as the card waits for it (ScheduleQuickAccessFirstCard).
            _ = ObserveQuickAccessFirstCopyAsync(first, copy);
        }
        catch (Exception ex)
        {
            flight?.Finish();
            // An invitation on a card that never showed is not counted.
            if (invitation is not null && card is not { IsVisible: true }) WithdrawStoreRatingCardOffer(invitation, card);
            if (asksStartup && card is not { IsVisible: true }) _startAtSignInQuestion!.Withdraw();
            // The card then shows the usual way once the capture is saved and copied.
            first.Phase = QuickAccessFirstPhase.NotShown;
            first.Card = null;
            if (card is not null && ReferenceEquals(_quickAccess, card)) _quickAccess = null;
            _log?.LogWarning(ex, "Could not show the optional capture receipt");
        }
    }

    private async Task ObserveQuickAccessFirstCopyAsync(QuickAccessFirst first, Task<CaptureCopyResult> copy)
    {
        CaptureCopyResult copied;
        try
        {
            copied = await copy;
        }
        catch (Exception)
        {
            // The capture handler logs an unexpected copy failure.
            copied = CaptureCopyResult.Failed;
        }

        ReportCopyToQuickAccessFirst(first, copied);
    }

    /// <summary>
    /// The automatic copy's result reaches the card shown first, once: from the copy itself when it
    /// finishes after the card showed, or from the capture handler, whichever comes first.
    /// </summary>
    private void ReportCopyToQuickAccessFirst(QuickAccessFirst first, CaptureCopyResult copied)
    {
        bool failed = copied == CaptureCopyResult.Failed;
        if (failed && first.Card is not { IsOpen: true } && first.PendingRatingOffer is { } offer)
            WithdrawStoreRatingCardOffer(offer, first.Card);
        if (first.CopyReported || first.Card is not { IsOpen: true } card || !ReferenceEquals(_quickAccess, card)) return;
        // Without its saved capture the card cannot retry the copy; the notification names the editor's retry.
        if (failed && first.SaveFailed) return;
        first.CopyReported = true;
        first.CopyFailureShown = failed;
        if (copied == CaptureCopyResult.KeptNewer) card.ReportKeptCopy();
        else card.ReportInitialCopy(!failed);
        ReceiptTimeline.Mark?.Invoke("card-copy-reported");
    }

    /// <summary>
    /// The save failed: the card on screen shows <paramref name="title"/> and the reason. False when no
    /// card shows it (its turn has not come, or it is gone), so the notification does.
    /// </summary>
    private bool ShowQuickAccessFirstFailure(QuickAccessFirst first, string title, string message)
    {
        first.SaveFailed = true;
        if (first.Card is not { IsOpen: true } && first.PendingRatingOffer is { } offer)
            WithdrawStoreRatingCardOffer(offer, first.Card);
        if (first.PreserveEditor && first.Phase == QuickAccessFirstPhase.Scheduled)
        {
            // This path keeps another editor, so retain this new image's pending card even
            // when storage fails before the next dispatcher turn can display it.
            first.DeferredSaveFailure = (title, message);
            return false; // The usual failure notice is still delivered immediately.
        }
        // A card whose turn has not come does not show at all.
        if (first.Phase == QuickAccessFirstPhase.Scheduled) first.Phase = QuickAccessFirstPhase.Cancelled;
        if (first.Phase != QuickAccessFirstPhase.Shown || first.Card is not { IsOpen: true } card
            || !ReferenceEquals(_quickAccess, card)) return false;
        card.ShowCaptureFailure(title, message);
        ReceiptTimeline.Mark?.Invoke("card-failed");
        return true;
    }

    /// <summary>
    /// The save succeeded: the card shown first can act on <paramref name="record"/> from now on. True
    /// when the card-first path has dealt with the receipt (bound, or dropped because the card was
    /// closed or replaced); false when no card showed first, so the receipt shows the usual way.
    /// </summary>
    private bool BindQuickAccessFirst(QuickAccessFirst first, CaptureRecord record)
    {
        switch (first.Phase)
        {
            case QuickAccessFirstPhase.Scheduled:
                // Its turn, once the copy reports, has not come yet: the card shows the usual way once saved and copied.
                first.Phase = QuickAccessFirstPhase.Cancelled;
                return false;
            case QuickAccessFirstPhase.NotShown:
                return false;
            case QuickAccessFirstPhase.Cancelled:
                // A newer capture has taken its place.
                return true;
        }

        first.SavedRecord = record;
        // A pending card can close before durability is known. Only the successful save can
        // now answer that dismissal; a selector or another receipt still drops the notice.
        if (first.ClosedWithoutDestination)
        {
            first.ClosedWithoutDestination = false;
            ShowSavedLocationReceipt(record.Id);
        }
        // Closed by the user or replaced: the capture is saved, and no other card shows for it.
        if (first.Card is not { IsOpen: true } card || !ReferenceEquals(_quickAccessFirst, first)
            || !ReferenceEquals(_quickAccess, card) || _queue is null || _settings is null) return true;
        _latestReceipt = record.Id;
        first.Lease = new CardCaptureLease(_queue, record.Id);
        try
        {
            card.BindCapture(CreateQuickAccessActions(record, () => first.Card, first.Lease));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            first.Lease.Dispose();
            first.Lease = null;
            _log?.LogWarning(ex, "Could not bind the saved capture to its receipt");
            return true;
        }

        ReceiptTimeline.Mark?.Invoke("card-bound");
        if (FirstUseTips.ShowCaptureOnce(_settings.General, () => { })) SaveFirstUseTips();
        return true;
    }

    /// <summary>A newer capture or a capture command takes the card's place; one not yet shown never shows.</summary>
    private void CancelQuickAccessFirst()
    {
        if (_quickAccessFirst is { Phase: QuickAccessFirstPhase.Scheduled } scheduled) scheduled.Phase = QuickAccessFirstPhase.Cancelled;
        _quickAccessFirst = null;
    }

    // A queued region can acquire its desktop while the previous save drains. Stop
    // the decorative window immediately; the pending card still reports that save
    // (including a failure) until the queued selector actually owns the screen.
    private void DismissPendingReceiptForQueuedRegion()
    {
        _pendingLift = null;
        _captureFlight?.Finish();
        _captureFlight = null;
    }

    /// <summary>
    /// A capture command arriving while this capture is still being saved waits for it, or is refused
    /// (<see cref="CaptureBlock.EditorOpening"/>: the earlier capture is about to appear in front). Its card,
    /// shown first, is already in front or about to be: it stays until the command goes on, or as the answer.
    /// </summary>
    private bool IsQuickAccessFirstAnsweringCapture() =>
        _quickAccessFirst is { } first
        && (first.Phase == QuickAccessFirstPhase.Scheduled
            || first.Phase == QuickAccessFirstPhase.Shown && first.Card is { IsOpen: true } card && ReferenceEquals(_quickAccess, card))
        && ReadCaptureGuardState().EditorOpening;

    private enum QuickAccessFirstPhase
    {
        /// <summary>Its turn, once the copy reports (or has run for <see cref="QuickAccessFirstCopyWait"/>), has not come yet.</summary>
        Scheduled,

        /// <summary>The card is on screen, or was until closed or replaced.</summary>
        Shown,

        /// <summary>Its turn came but the card could not show; the receipt shows the usual way.</summary>
        NotShown,

        /// <summary>Replaced before its turn: it never shows.</summary>
        Cancelled,
    }

    /// <summary>One still capture whose card shows first, until its save and copy have reported.</summary>
    private sealed class QuickAccessFirst(BitmapSource image, MonitorInfo monitor)
    {
        internal BitmapSource Image { get; } = image;

        internal MonitorInfo Monitor { get; } = monitor;

        internal QuickAccessFirstPhase Phase { get; set; }

        internal bool PreserveEditor { get; init; }

        /// <summary>A capture the practice window asked for: its card never carries the rating invitation.</summary>
        internal bool Practice { get; init; }

        /// <summary>This capture's outcome has reached the rating coordinator.</summary>
        internal bool RatingOutcomeRecorded { get; set; }

        /// <summary>The offer that counted this capture in advance, until its outcome is known.</summary>
        internal StoreRatingCoordinator.CardOffer? PendingRatingOffer { get; set; }

        internal (string Title, string Message)? DeferredSaveFailure { get; set; }

        internal QuickAccessWindow? Card { get; set; }

        internal CaptureRecord? SavedRecord { get; set; }

        internal bool ClosedWithoutDestination { get; set; }

        /// <summary>Keeps the saved capture in the library while its card can act on it.</summary>
        internal CardCaptureLease? Lease { get; set; }

        internal bool SaveFailed { get; set; }

        internal bool CopyReported { get; set; }

        /// <summary>The card showed the copy failure, with C to retry.</summary>
        internal bool CopyFailureShown { get; set; }
    }
}
