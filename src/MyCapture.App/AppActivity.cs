namespace MyCapture.App;

/// <summary>What the app can be in the middle of. App.ReadActivity is the one place that finds out.</summary>
[Flags]
internal enum AppActivity
{
    None = 0,

    /// <summary>WPF closes the remaining windows and ends the process.</summary>
    ShuttingDown = 1 << 0,

    /// <summary>Finishing work and asking about open edits before an exit, an update or a library import.</summary>
    PreparingExit = 1 << 1,

    /// <summary>A Store update or a library import holds the app until it finishes.</summary>
    HeldForInstallation = 1 << 2,

    /// <summary>A region capture, from its selector until the editor that opened for it closes.</summary>
    CaptureSession = 1 << 3,

    /// <summary>The selector of a region capture is open or about to open.</summary>
    Selecting = 1 << 4,

    /// <summary>The editor of a region capture is open.</summary>
    CaptureEditor = 1 << 5,
    Countdown = 1 << 6,

    /// <summary>A capture that needs no selector is taking its frames.</summary>
    TakingFrame = 1 << 7,
    ScrollingCapture = 1 << 8,
    TextCapture = 1 << 9,
    SavingCapture = 1 << 10,

    /// <summary>The page or document a saved capture came from is still being read.</summary>
    ReadingSource = 1 << 11,

    /// <summary>The recorder, including the editor of a finished recording.</summary>
    Recorder = 1 << 12,

    /// <summary>A recording is being set up, running or finishing. An editor that is only open does not count.</summary>
    RecordingSession = 1 << 13,
    PastingToScreen = 1 << 14,
    Uploading = 1 << 15,
    RecognizingText = 1 << 16,
    Indexing = 1 << 17,

    /// <summary>Drafts of an earlier run are still being offered.</summary>
    RecoveringEdits = 1 << 18,
    UsingPin = 1 << 19,

    /// <summary>The card of the last capture is on the screen.</summary>
    CaptureCard = 1 << 20,

    /// <summary>A settings field waits for the keys of a new shortcut.</summary>
    ChoosingShortcut = 1 << 21,
}

/// <summary>
/// What each decision waits for. They differ on purpose, and side by side a missing one can be seen:
/// a new activity goes into every row it has to hold back, and into the table of AppActivityTests.
/// </summary>
internal static class HeldBackBy
{
    /// <summary>A capture on its way without a selector on the screen.</summary>
    private const AppActivity OtherCapture = AppActivity.Countdown | AppActivity.TakingFrame | AppActivity.ScrollingCapture;

    /// <summary>Collecting memory stops every thread for a moment.</summary>
    internal const AppActivity IdleMemory = AppActivity.ShuttingDown | AppActivity.PreparingExit | AppActivity.HeldForInstallation
        | AppActivity.CaptureSession | OtherCapture | AppActivity.TextCapture | AppActivity.SavingCapture | AppActivity.ReadingSource
        | AppActivity.Recorder | AppActivity.PastingToScreen | AppActivity.Uploading | AppActivity.RecognizingText
        | AppActivity.Indexing | AppActivity.UsingPin;

    internal const AppActivity EditorPrewarm = AppActivity.PreparingExit | AppActivity.HeldForInstallation
        | AppActivity.CaptureSession | OtherCapture | AppActivity.TextCapture | AppActivity.SavingCapture
        | AppActivity.Recorder | AppActivity.RecordingSession;

    internal const AppActivity AutomaticRemoval = AppActivity.PreparingExit | AppActivity.HeldForInstallation
        | AppActivity.Selecting | OtherCapture | AppActivity.SavingCapture | AppActivity.PastingToScreen | AppActivity.Uploading
        | AppActivity.RecoveringEdits;

    /// <summary>Exit is refused during these; it waits for the saves and asks the editors itself.</summary>
    internal const AppActivity Exit = AppActivity.Selecting | OtherCapture | AppActivity.PastingToScreen | AppActivity.Uploading;

    internal const AppActivity WelcomeNotice = AppActivity.Selecting | OtherCapture | AppActivity.SavingCapture | AppActivity.Recorder;

    /// <summary>What <see cref="Capture.CaptureGuardState"/> takes from the app; the session and the editors add their own.</summary>
    internal const AppActivity CaptureCommand = AppActivity.PreparingExit | AppActivity.HeldForInstallation
        | OtherCapture | AppActivity.RecordingSession;

    /// <summary>The Store rating asked on the capture card itself, whose own capture may still be saving.</summary>
    internal const AppActivity CardStoreRating = AppActivity.PreparingExit | AppActivity.HeldForInstallation
        | AppActivity.Selecting | AppActivity.CaptureEditor | OtherCapture | AppActivity.Recorder | AppActivity.PastingToScreen
        | AppActivity.ChoosingShortcut;

    internal const AppActivity StoreRating = CardStoreRating | AppActivity.CaptureSession | AppActivity.CaptureCard;
}
