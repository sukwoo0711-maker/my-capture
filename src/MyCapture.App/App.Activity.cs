using MyCapture.App.Settings;

namespace MyCapture.App;

public partial class App
{
    /// <summary>
    /// Which of <paramref name="parts"/> the app is in the middle of. Every decision that waits for the app to
    /// be free reads it here; <see cref="HeldBackBy"/> says what each of them waits for.
    /// </summary>
    private AppActivity ReadActivity(AppActivity parts)
    {
        AppActivity now = AppActivity.None;
        void Add(bool active, AppActivity part) { if (active) now |= part; }

        Add(_shutdownRequested, AppActivity.ShuttingDown);
        Add(_preparingExit, AppActivity.PreparingExit);
        Add(_storeInstallationPending, AppActivity.HeldForInstallation);
        Add(_overlay?.IsActive == true, AppActivity.CaptureSession);
        Add(_overlay?.IsSelecting == true, AppActivity.Selecting);
        Add(_overlay?.CurrentEditor is not null, AppActivity.CaptureEditor);
        Add(_overlay?.IsCountingDown == true, AppActivity.Countdown);
        Add(_preparingAdvancedCapture, AppActivity.TakingFrame);
        Add(_scrollCancellation is not null, AppActivity.ScrollingCapture);
        Add(_textCaptureCancellation is not null, AppActivity.TextCapture);
        Add(_capturePersistenceTask is { IsCompleted: false }, AppActivity.SavingCapture);
        Add(_sourceBackfillTask is { IsCompleted: false }, AppActivity.ReadingSource);
        Add(_recorder?.IsActive == true, AppActivity.Recorder);
        Add(_recorder?.HasRecordingSession == true, AppActivity.RecordingSession);
        Add(_pasteToScreenInFlight, AppActivity.PastingToScreen);
        Add(_gitHubUploadInFlight, AppActivity.Uploading);
        Add(_ocrMemoryBusy, AppActivity.RecognizingText);
        Add(_indexingRunning && !_indexingDeferred, AppActivity.Indexing);
        Add(_initialEditRecoveryTask is { IsCompleted: false }, AppActivity.RecoveringEdits);
        Add(_quickAccess is not null, AppActivity.CaptureCard);
        Add(HotkeyRecorder.Active is not null, AppActivity.ChoosingShortcut);
        // The only one that takes more than reading a field: it asks every open pin.
        if ((parts & AppActivity.UsingPin) != 0) Add(_pins?.IsInteractionActive == true, AppActivity.UsingPin);
        return now & parts;
    }

    private bool IsBusy(AppActivity parts) => ReadActivity(parts) != AppActivity.None;
}
