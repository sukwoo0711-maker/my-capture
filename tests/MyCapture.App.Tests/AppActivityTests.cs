using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using MyCapture.App.Capture;
using MyCapture.App.Editing;
using MyCapture.App.Pinning;
using MyCapture.App.Recording;
using MyCapture.App.Settings;
using MyCapture.App.Themes;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// What each kind of work holds back. Every decision that waits for the app to be free answers in every
/// row, so work that is added or moved shows here which decisions it reaches.
/// </summary>
public sealed class AppActivityTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    /// <summary>
    /// memory: idle memory collection. editor: preparing the editor. cleanup: automatic library removal.
    /// exit: leaving the app. welcome: the notice after setup. exit-notice: the unexpected-exit notice.
    /// rating, card-rating: the Store rating, and its line on the capture card. The rest is what the
    /// capture guard is told.
    /// </summary>
    [Theory]
    [InlineData("nothing", "")]
    [InlineData("shutting down", "memory")]
    [InlineData("preparing to exit", "memory editor cleanup rating card-rating AppExiting")]
    [InlineData("installing an update", "memory editor cleanup rating card-rating AppUpdating")]
    [InlineData("selecting", "memory editor cleanup exit welcome exit-notice rating card-rating Selecting")]
    [InlineData("opening the editor", "memory editor exit-notice rating EditorOpening")]
    [InlineData("editing a capture", "memory editor exit-notice rating card-rating EditorOpen")]
    [InlineData("counting down", "memory editor cleanup exit welcome exit-notice rating card-rating Countdown")]
    [InlineData("taking a frame", "memory editor cleanup exit welcome exit-notice rating card-rating CaptureStarting")]
    [InlineData("scrolling", "memory editor cleanup exit welcome exit-notice rating card-rating ScrollingCapture")]
    [InlineData("reading text", "memory editor")]
    [InlineData("saving a capture", "memory editor cleanup welcome")]
    [InlineData("reading a source", "memory")]
    [InlineData("recovering edits", "cleanup")]
    [InlineData("recording", "memory editor welcome exit-notice rating card-rating RecordingActive")]
    [InlineData("completing a recording", "editor exit-notice RecordingActive")]
    [InlineData("editing a recording", "memory editor welcome rating card-rating RecordingCanCaptureStill")]
    [InlineData("pasting to the screen", "memory cleanup exit rating card-rating")]
    [InlineData("uploading", "memory cleanup exit")]
    [InlineData("recognizing text", "memory")]
    [InlineData("indexing", "memory")]
    [InlineData("putting off indexing", "")]
    [InlineData("using a pin", "memory")]
    [InlineData("showing the card", "rating")]
    [InlineData("choosing a shortcut", "rating card-rating")]
    public void EachKindOfWorkHoldsBackTheSameDecisions(string work, string held) => WithApp(app =>
    {
        TaskCompletionSource? unfinished = Begin(app, work);
        Assert.Equal(held, Held(app, unfinished));
    });

    /// <summary>A new activity that no decision waits for was left out of the rows it belongs in.</summary>
    [Fact]
    public void EveryActivityHoldsSomethingBack()
    {
        AppActivity waited = typeof(HeldBackBy).GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .Aggregate(AppActivity.None, (all, row) => all | (AppActivity)(int)row.GetRawConstantValue()!);
        Assert.Equal(Enum.GetValues<AppActivity>().Aggregate((all, one) => all | one), waited);
    }

    [Fact]
    public void AWindowOnScreenHoldsBackMemoryAndAnEditorOrHelpAlsoTheRating() => WithApp(app =>
    {
        PropertyInfo list = typeof(Application).GetProperty("WindowsInternal", Private)!;
        MethodInfo add = typeof(WindowCollection).GetMethod("Add", Private)!;
        foreach ((Window window, string held) in new (Window, string)[]
        {
            (new Window(), "memory"),
            (new ShortcutHelpWindow(), "memory rating card-rating"),
        })
        {
            ModernWindowChrome.SetEnabled(window, false);
            FluidMotion.SetWindowEntrance(window, false);
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -30_000;
            window.Top = -30_000;
            window.ShowActivated = false;
            window.ShowInTaskbar = false;
            add.Invoke(list.GetValue(app), [window]);
            Assert.Equal("", Held(app));
            window.Show();
            Assert.Equal(held, Held(app));
            window.Hide();
            Assert.Equal("", Held(app));
            window.Close();
        }
    });

    /// <returns>Work that exit waits for instead of refusing: finished before the exit answer is read.</returns>
    private static TaskCompletionSource? Begin(App app, string work)
    {
        var overlay = (CaptureOverlayCoordinator)New(typeof(CaptureOverlayCoordinator));
        var recorder = (RegionRecordingCoordinator)New(typeof(RegionRecordingCoordinator));
        TaskCompletionSource? unfinished = null;
        void Unfinished(string field) => Set(app, field, (unfinished = new TaskCompletionSource()).Task);
        switch (work)
        {
            case "nothing": break;
            case "shutting down": Set(app, "_shutdownRequested", true); break;
            case "preparing to exit": Set(app, "_preparingExit", true); break;
            case "installing an update": Set(app, "_storeInstallationPending", true); break;
            case "selecting": SetNew(overlay, "_preparation"); break;
            case "opening the editor": Set(overlay, "_isOpeningEditor", true); break;
            case "editing a capture":
                var window = New(typeof(AnnotationEditorWindow));
                SetNew(window, "_editor");
                Set(overlay, "_activeEditor", window);
                break;
            case "counting down": Set(overlay, "_countingDown", 1); break;
            case "taking a frame": Set(app, "_preparingAdvancedCapture", true); break;
            case "scrolling": Set(app, "_scrollCancellation", new CancellationTokenSource()); break;
            case "reading text": Set(app, "_textCaptureCancellation", new CancellationTokenSource()); break;
            case "saving a capture": Unfinished("_capturePersistenceTask"); break;
            case "reading a source": Unfinished("_sourceBackfillTask"); break;
            case "recovering edits": Unfinished("_initialEditRecoveryTask"); break;
            case "recording": Set(recorder, "_finishing", true); break;
            case "completing a recording": Set(recorder, "_completionInProgress", true); break;
            case "editing a recording": SetNew(recorder, "_editor"); break;
            case "pasting to the screen":
                var opening = new PinPasteQueue(_ => new TaskCompletionSource().Task);
                _ = opening.PressAsync();
                Set(app, "_pasteToScreen", opening);
                break;
            case "uploading": Set(app, "_gitHubUploadInFlight", true); break;
            case "recognizing text": Set(app, "_ocrMemoryBusy", true); break;
            case "indexing": Set(app, "_indexingRunning", true); break;
            case "putting off indexing": Set(app, "_indexingRunning", true); Set(app, "_indexingDeferred", true); break;
            case "using a pin":
                object pins = New(typeof(PinManager));
                Set(pins, "_pendingEncodes", 1);
                Set(app, "_pins", pins);
                break;
            case "showing the card": SetNew(app, "_quickAccess"); break;
            case "choosing a shortcut": ChooseShortcut((HotkeyRecorder)New(typeof(HotkeyRecorder))); break;
            default: throw new ArgumentOutOfRangeException(nameof(work), work, null);
        }
        Set(app, "_overlay", overlay);
        Set(app, "_recorder", recorder);
        return unfinished;
    }

    private static string Held(App app, TaskCompletionSource? unfinished = null)
    {
        var held = new List<string>();
        void Add(bool busy, string decision) { if (busy) held.Add(decision); }
        Add(!Ask(app, "CanReclaimIdleMemory"), "memory");
        Add(Ask(app, "EditorPrewarmBusy"), "editor");
        Add(!Ask(app, "CanAutomaticallyRemoveCapture", Guid.NewGuid()), "cleanup");
        Task<bool> exit = Call<Task<bool>>(app, "PreparePendingCaptureForExitAsync");
        int answer = held.Count;
        Add(Ask(app, "get_IsWelcomeCaptureInProgress"), "welcome");
        Add(Ask(app, "UnexpectedExitCaptureActive"), "exit-notice");
        Add(Ask(app, "IsStoreRatingDeferred"), "rating");
        Add(Ask(app, "IsStoreRatingDeferredOnCard"), "card-rating");
        CaptureGuardState guard = Call<CaptureGuardState>(app, "ReadCaptureGuardState");
        foreach (PropertyInfo part in typeof(CaptureGuardState).GetProperties(Private).Where(part => part.PropertyType == typeof(bool)))
            Add((bool)part.GetValue(guard)!, part.Name);

        if (unfinished is not null)
        {
            WindowDetectOverlayTests.Pump();
            Assert.False(exit.IsCompleted);
            unfinished.SetResult();
        }
        if (!PinHistoryTestSupport.Await(exit)) held.Insert(answer, "exit");
        return string.Join(' ', held);
    }

    private static void WithApp(Action<App> body) => StaTestHost.Run(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        HotkeyRecorder? choosing = HotkeyRecorder.Active;
        try
        {
            var app = (App)New(typeof(App));
            typeof(DispatcherObject).GetField("_dispatcher", Private)!.SetValue(app, Dispatcher.CurrentDispatcher);
            foreach (string task in new[] { "_capturePersistenceTask", "_sourceBackfillTask", "_initialEditRecoveryTask", "_initialLibraryRecoveryTask", "_combinedSaves" })
                Set(app, task, Task.CompletedTask);
            Set(app, "_libraryRecoveryReady", true);
            body(app);
        }
        finally { ChooseShortcut(choosing); }
    });

    private static void ChooseShortcut(HotkeyRecorder? recorder) =>
        typeof(HotkeyRecorder).GetProperty(nameof(HotkeyRecorder.Active), BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, recorder);

    private static bool Ask(App app, string decision, params object[] arguments) => Call<bool>(app, decision, arguments);

    private static T Call<T>(App app, string method, params object[] arguments) =>
        (T)typeof(App).GetMethod(method, Private)!.Invoke(app, arguments)!;

    private static object New(Type type) => RuntimeHelpers.GetUninitializedObject(type);

    private static void SetNew(object owner, string field) =>
        Set(owner, field, New(owner.GetType().GetField(field, Private)!.FieldType));

    private static void Set(object owner, string field, object value) =>
        owner.GetType().GetField(field, Private)!.SetValue(owner, value);
}
