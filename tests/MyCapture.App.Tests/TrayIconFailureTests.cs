using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Capture;
using MyCapture.App.Editing;
using MyCapture.Core.Primitives;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Interop;
using MyCapture.Platform.Shell;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// The taskbar can refuse the icon at sign-in, while Explorer restarts, or when it is busy. The app
/// starts and captures anyway and the icon comes back later, without asking the taskbar forever.
/// </summary>
public sealed class TrayIconFailureTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public void StartupContinuesWhileTheTaskbarRefusesTheIcon() => WithTray((tray, taskbar) =>
    {
        taskbar.Refuses = true;
        tray.Initialize();
        Assert.True(tray.IsInitialized);
        Assert.False(tray.IsAdded);
        // Everything startup and a capture do with the icon goes on without it.
        tray.SetCaptureCount(3);
        tray.SetState(TrayIconState.Error);
        tray.ShowBalloon("MyCapture", "Notice");
        Assert.Equal(3, tray.CaptureCount);
        Assert.Equal(TrayIconState.Error, tray.State);
    });

    [Fact]
    public void TheIconIsAddedAgainAsItShouldLookByThen() => WithTray((tray, taskbar) =>
    {
        Assert.Equal([1, 2, 4, 8, 16, 32], tray.RetryDelays.Select(delay => delay.TotalSeconds));
        tray.RetryDelays = [.. Enumerable.Repeat(TimeSpan.FromMilliseconds(5), 6)];
        taskbar.Refuses = true;
        tray.Initialize();
        tray.SetState(TrayIconState.Error);
        tray.SetCaptureCount(7);
        PumpUntil(() => taskbar.Adds >= 3);
        taskbar.Refuses = false;
        PumpUntil(() => tray.IsAdded);

        Assert.True(taskbar.HasIcon);
        Assert.Contains("7", taskbar.Tooltip, StringComparison.Ordinal);
        int adds = taskbar.Adds;
        tray.SetState(TrayIconState.Idle);
        Assert.Equal(adds, taskbar.Adds);
        // The waits start over, so the next failure is answered after one second again.
        taskbar.Refuses = true;
        tray.SetState(TrayIconState.Capturing);
        PumpUntil(() => !tray.IsAdded);
        taskbar.Refuses = false;
        PumpUntil(() => tray.IsAdded);
    });

    [Fact]
    public void ATaskbarThatNeverAnswersIsNotAskedForever() => WithTray((tray, taskbar) =>
    {
        tray.RetryDelays = [.. Enumerable.Repeat(TimeSpan.FromMilliseconds(5), 3)];
        taskbar.Refuses = true;
        tray.Initialize();
        PumpUntil(() => taskbar.Adds == 4);
        PumpFor(TimeSpan.FromMilliseconds(150));
        Assert.Equal(4, taskbar.Adds);

        // A change of the icon asks once more.
        taskbar.Refuses = false;
        tray.SetState(TrayIconState.Capturing);
        PumpUntil(() => tray.IsAdded);
        Assert.Equal(5, taskbar.Adds);
    });

    /// <summary>An add that timed out can still arrive; the taskbar then refuses a second one for the same icon.</summary>
    [Fact]
    public void AnIconThatArrivedAfterItsAddTimedOutIsUsed() => WithTray((tray, taskbar) =>
    {
        tray.RetryDelays = [TimeSpan.FromMilliseconds(5)];
        taskbar.AnswersTooLate = true;
        tray.Initialize();
        Assert.False(tray.IsAdded);
        Assert.True(taskbar.HasIcon);
        taskbar.AnswersTooLate = false;
        PumpUntil(() => tray.IsAdded);
        tray.SetCaptureCount(5);
        PumpUntil(() => taskbar.Tooltip.Contains('5', StringComparison.Ordinal));
    });

    /// <summary>The taskbar answers late right after a window comes up; a drag in the selector never waits for it.</summary>
    [Fact]
    public void ABusyTaskbarHoldsNobodyAndEndsWithTheLastState() => WithTray((tray, taskbar) =>
    {
        tray.Initialize();
        using var answer = new ManualResetEventSlim();
        taskbar.Answer = answer;
        var elapsed = Stopwatch.StartNew();
        tray.SetState(TrayIconState.Capturing);
        tray.SetCaptureCount(41);
        tray.SetState(TrayIconState.Busy);
        tray.SetCaptureCount(42);
        tray.SetState(TrayIconState.Idle);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(1), $"The caller waited {elapsed.Elapsed}.");
        PumpFor(TimeSpan.FromMilliseconds(30));
        Assert.Equal(0, taskbar.Changes);

        answer.Set();
        PumpUntil(() => taskbar.Tooltip.Contains("42", StringComparison.Ordinal));
        PumpFor(TimeSpan.FromMilliseconds(30));
        // The change that was on its way, then everything asked for meanwhile in one.
        Assert.Equal(2, taskbar.Changes);
        Assert.Equal(TrayIconState.Idle, tray.State);
        Assert.True(tray.IsAdded);
    });

    /// <summary>A change the old taskbar never answered says nothing about the icon the new one has.</summary>
    [Fact]
    public void AChangeLostWithTheOldTaskbarDoesNotCostTheNewOneItsIcon() => WithTray((tray, taskbar) =>
    {
        tray.Initialize();
        using var answer = new ManualResetEventSlim();
        taskbar.Answer = answer;
        tray.SetCaptureCount(8);
        PumpUntil(() => taskbar.Waiting);
        taskbar.Answer = null;
        Assert.True(tray.PostExplorerRestartDiagnostic());
        PumpUntil(() => tray.IsAdded);
        taskbar.RefusesChanges = true;
        answer.Set();
        PumpFor(TimeSpan.FromMilliseconds(60));
        Assert.True(tray.IsAdded);
        taskbar.RefusesChanges = false;
        tray.SetCaptureCount(9);
        PumpUntil(() => taskbar.Tooltip.Contains('9', StringComparison.Ordinal));
    });

    [Fact]
    public void ANewTaskbarGetsTheIconEvenWhenItRefusesAtFirst() => WithTray((tray, taskbar) =>
    {
        tray.RetryDelays = [.. Enumerable.Repeat(TimeSpan.FromMilliseconds(5), 3)];
        tray.Initialize();
        Assert.True(tray.IsAdded);
        Assert.True(tray.PostExplorerRestartDiagnostic());
        // The message is still in the queue: the new taskbar is not ready when it arrives.
        taskbar.Refuses = true;
        PumpUntil(() => taskbar.Adds >= 2);
        Assert.False(tray.IsAdded);
        taskbar.Refuses = false;
        PumpUntil(() => tray.IsAdded);
        Assert.True(taskbar.HasIcon);
    });

    [Fact]
    public void TheSelectorOpensWhileTheTaskbarRefusesTheIcon() => WithTray((tray, taskbar) =>
    {
        taskbar.Refuses = true;
        tray.Initialize();
        using CaptureOverlayCoordinator coordinator = Coordinator();
        App app = Shell(tray, coordinator);
        int started = 0;
        var shown = new List<(bool Selecting, TrayIconState Icon)>();
        coordinator.SessionStarted += () => started++;
        coordinator.SelectorShown += () => shown.Add((coordinator.IsSelecting, tray.State));
        coordinator.SelectorShown += (Action)Delegate.CreateDelegate(typeof(Action), app,
            typeof(App).GetMethod("OnSelectorShown", Private)!);
        try
        {
            typeof(App).GetMethod("StartSelector", Private)!.Invoke(app, [CaptureSelectorMode.Capture, 0]);
            PumpUntil(() => started == 1);
            PumpUntil(() => tray.State == TrayIconState.Capturing);
            // The selector was already up when the icon had yet to change: it never waits for the taskbar.
            Assert.Equal([(true, TrayIconState.Idle)], shown);
        }
        finally { coordinator.Cancel(); }
    });

    [Fact]
    public void ASelectorThatClosedAtOnceLeavesTheIconAlone() => WithTray((tray, taskbar) =>
    {
        tray.Initialize();
        using CaptureOverlayCoordinator coordinator = Coordinator();
        App app = Shell(tray, coordinator);
        typeof(App).GetMethod("OnSelectorShown", Private)!.Invoke(app, null);
        PumpFor(TimeSpan.FromMilliseconds(30));
        Assert.Equal(TrayIconState.Idle, tray.State);
    });

    [Fact]
    public void ABatchCaptureReleasesItsMarkWhileTheTaskbarRefusesTheIcon() => WithTray((tray, taskbar) =>
    {
        taskbar.Refuses = true;
        tray.Initialize();
        using CaptureOverlayCoordinator coordinator = Coordinator();
        App app = Shell(tray, coordinator);
        Set(app, "_persistence", RuntimeHelpers.GetUninitializedObject(typeof(CapturePersistenceService)));
        Set(app, "_commit", RuntimeHelpers.GetUninitializedObject(typeof(CaptureCommitService)));
        Set(app, "_queue", RuntimeHelpers.GetUninitializedObject(typeof(CaptureQueue)));
        // A frame of another desktop ends the command before its window opens.
        var request = new CaptureSelectorRequest(CaptureSelectorAction.MultipleRegions) { BatchFrame = Frame(left: 8) };
        var run = (Task)typeof(App).GetMethod("RunBatchAsync", Private)!.Invoke(app, [request])!;
        PumpUntil(() => run.IsCompleted);
        Assert.True(run.IsCompletedSuccessfully);
        Assert.False((bool)typeof(App).GetField("_preparingAdvancedCapture", Private)!.GetValue(app)!);
    });

    private sealed class Taskbar
    {
        private readonly object _gate = new();
        private int _adds, _changes;

        internal volatile bool Refuses;
        internal volatile bool RefusesChanges;
        internal volatile bool AnswersTooLate;
        /// <summary>Set: a change waits for it, as Explorer does while it is busy.</summary>
        internal volatile ManualResetEventSlim? Answer;
        internal volatile bool Waiting;
        internal bool HasIcon { get; private set; }
        internal string Tooltip { get; private set; } = string.Empty;
        internal int Adds => Volatile.Read(ref _adds);
        internal int Changes => Volatile.Read(ref _changes);

        internal bool Notify(uint operation, ref NativeMethods.NOTIFYICONDATA data)
        {
            if (operation == NativeMethods.NIM_MODIFY && Answer is { } answer)
            {
                Waiting = true;
                answer.Wait();
            }
            lock (_gate)
            {
                if (operation == NativeMethods.NIM_ADD) _adds++;
                if (Refuses || (RefusesChanges && operation == NativeMethods.NIM_MODIFY)) return false;
                if (operation == NativeMethods.NIM_MODIFY) _changes++;
                bool accepted = operation == NativeMethods.NIM_ADD ? !HasIcon : HasIcon;
                if (operation == NativeMethods.NIM_ADD) HasIcon = true;
                if (operation == NativeMethods.NIM_DELETE) HasIcon = false;
                if ((data.uFlags & NativeMethods.NIF_TIP) != 0) Tooltip = data.szTip;
                return accepted && !AnswersTooLate;
            }
        }
    }

    private static void WithTray(Action<TrayIconService, Taskbar> body) => StaTestHost.Run(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        using var window = new NativeMessageWindow();
        string root = Path.Combine(AppContext.BaseDirectory, "Assets");
        var taskbar = new Taskbar();
        using var tray = new TrayIconService(window,
            new TrayIconAssets(Path.Combine(root, "tray-idle.ico"), Path.Combine(root, "tray-capturing.ico"),
                Path.Combine(root, "tray-busy.ico"), Path.Combine(root, "tray-error.ico")),
            NullLogger<TrayIconService>.Instance) { NotifyShell = taskbar.Notify };
        body(tray, taskbar);
    });

    private static App Shell(TrayIconService tray, CaptureOverlayCoordinator coordinator)
    {
        var app = (App)RuntimeHelpers.GetUninitializedObject(typeof(App));
        typeof(DispatcherObject).GetField("_dispatcher", Private)!.SetValue(app, Dispatcher.CurrentDispatcher);
        var settings = new AppSettings();
        settings.General.PlayCaptureSound = false;
        Set(app, "_settings", settings);
        Set(app, "_tray", tray);
        Set(app, "_overlay", coordinator);
        return app;
    }

    private static CaptureOverlayCoordinator Coordinator() => new(
        new ScreenCaptureEngine(NullLogger<ScreenCaptureEngine>.Instance),
        new WindowCandidateService(NullLogger<WindowCandidateService>.Instance),
        NullLogger<CaptureOverlayCoordinator>.Instance,
        static _ => Frame(),
        static () => new RectD(0, 0, 32, 20),
        static bounds => [new WindowCandidate(new IntPtr(1), bounds, "Synthetic window", ProcessId: 42)])
    {
        ReadWindowSources = null,
        ReadPageUrls = _ => Task.FromResult<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>>(
            new Dictionary<IntPtr, BrowserDocumentSnapshot>()),
        ApplyCaptureExclusion = _ => true,
    };

    private static FrozenFrame Frame(double left = 0)
    {
        BitmapSource image = BitmapSource.Create(32, 20, 96, 96, PixelFormats.Bgr32, null, new byte[32 * 20 * 4], 32 * 4);
        image.Freeze();
        return new FrozenFrame(image, new RectD(left, 0, 32, 20), null, 0);
    }

    private static void Set(App app, string name, object value) => typeof(App).GetField(name, Private)!.SetValue(app, value);

    private static void PumpUntil(Func<bool> condition)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            if (elapsed.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException("The expected state did not arrive.");
            PumpFor(TimeSpan.FromMilliseconds(5));
        }
    }

    private static void PumpFor(TimeSpan time)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = time };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
}
