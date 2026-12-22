using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Recording;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Primitives;
using MyCapture.Core.Queue;
using MyCapture.Core.Recording;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Recording;
using MyCapture.Platform.Shell;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// A recording made by mistake can be thrown away from the bar, the stop guidance names the keys that
/// work wherever the keyboard is, and the countdown can be skipped.
/// </summary>
public sealed class RecordingDiscardTests
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public void ADiscardedRecordingGoesToTheRecycleBinAndNotIntoTheLibrary() => StaTestHost.Run(() =>
    {
        using var library = new Library();
        RegionRecordingCoordinator coordinator = library.NewCoordinator();
        int ended = 0, saved = 0;
        coordinator.SessionEnded += (_, _) => ended++;
        coordinator.RecordingSaved = _ => saved++;
        typeof(RegionRecordingCoordinator).GetMethod("OpenControls", Flags)!.Invoke(coordinator, [new RectD(100, 100, 64, 48)]);
        RecordingControlWindow controls = Field<RecordingControlWindow>(coordinator, "_controls");
        // Nothing to throw away yet, only something to cancel.
        Assert.DoesNotContain(controls.CreateMoreMenu().Items.OfType<MenuItem>(), IsDiscard);
        RegionRecorder? recorder = null;
        bool? pausedWhileAsking = null;
        controls.ConfirmDiscard = elapsed =>
        {
            pausedWhileAsking = recorder!.IsPaused;
            Assert.True(elapsed > TimeSpan.Zero);
            return true;
        };
        Click(controls.PrimaryButtonForTest);
        PumpUntil(() => controls.CanCaptureStill, RecordingTestTimeouts.CaptureThread);
        recorder = Field<RegionRecorder>(controls, "_recorder");
        string folder = Assert.Single(Directory.GetFiles(
            library.Paths.CapturesRoot, CaptureFileNames.VideoPending, SearchOption.AllDirectories));
        folder = Path.GetDirectoryName(folder)!;

        Discard(controls);
        PumpUntil(() => !coordinator.IsActive);

        // The question itself is not recorded.
        Assert.True(pausedWhileAsking);
        Assert.Equal(1, ended);
        Assert.Equal(0, saved);
        Assert.False(coordinator.HasRecordingSession);
        Assert.Empty(library.Queue.Records);
        Assert.False(Directory.Exists(folder));
        Assert.Equal([folder], library.Trash.Moved);

        // Restored from the Recycle Bin, it is a recording again at the next start.
        Directory.Move(library.Trash.Target, folder);
        var queue = library.NewQueue();
        _ = new VideoLibraryService(queue, library.Paths, NullLogger<VideoLibraryService>.Instance, recoverableRemovalForTest: File.Delete);
        Assert.Equal((64, 48), (Assert.Single(queue.Records).Width, queue.Records[0].Height));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void KeepingTheRecordingGoesOnAsItWas(bool pausedBefore) => WithRecorder((window, recorder, results) =>
    {
        if (pausedBefore)
        {
            Assert.True(window.TogglePause());
            PumpUntil(() => window.IsPaused && !window.IsPauseTransitionPending);
        }

        window.ConfirmDiscard = _ => { Assert.True(recorder.IsPaused); return false; };
        Discard(window);
        PumpUntil(() => !Field<bool>(window, "_askingToDiscard") && !window.IsPauseTransitionPending);

        Assert.True(window.IsRecording);
        Assert.Equal(pausedBefore, window.IsPaused);
        Assert.Equal(pausedBefore, recorder.IsPaused);
        window.RequestStop();
        PumpUntil(() => results.Count > 0);
        Assert.Equal(["saved"], results);
    });

    [Fact]
    public void AStopThatArrivesDuringTheQuestionStillSavesTheRecording() => WithRecorder((window, _, results) =>
    {
        // The shortcut that finishes a recording works while the dialog is open.
        window.ConfirmDiscard = _ => { window.RequestStop(); return true; };
        Discard(window);
        PumpUntil(() => results.Count > 0);

        Assert.Equal(["saved"], results);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARecordingThatCannotBeRemovedCanStillBeSaved(bool unavailable)
    {
        using var library = new Library();
        VideoLibraryService service = library.NewService();
        VideoCaptureWriteSession session = service.BeginCapture();
        FrameIndexClip.Encode(session.StagingOutputPath, 64, 48, 30, FrameIndexClip.Constant(30, 10), recording: true);
        library.Trash.Unavailable = unavailable;
        library.Trash.InUse = !unavailable;

        // Without a Recycle Bin the user decides whether it is deleted for good.
        if (unavailable) Assert.False(await service.DiscardCaptureAsync(session, library.Trash, _ => false));
        else await Assert.ThrowsAsync<IOException>(() => service.DiscardCaptureAsync(session, library.Trash, _ => true));

        VideoLibraryItem item = await service.CompleteCaptureAsync(
            session, new RecordingResult(session.StagingOutputPath, 333, 30, 10, 64, 48));
        Assert.Same(item.Record, Assert.Single(library.Queue.Records));
    }

    [Fact]
    public async Task WithoutARecycleBinTheRecordingIsDeletedOnlyAfterTheUserAgrees()
    {
        using var library = new Library();
        VideoLibraryService service = library.NewService();
        VideoCaptureWriteSession session = service.BeginCapture();
        File.WriteAllText(session.StagingOutputPath, "pixels");
        library.Trash.Unavailable = true;

        Assert.True(await service.DiscardCaptureAsync(session, library.Trash, count => count == 1));

        Assert.False(Directory.Exists(Path.GetDirectoryName(session.StagingOutputPath)));
        // The session is over: leaving it does not look for the file again.
        session.Dispose();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CompleteCaptureAsync(
            session, new RecordingResult(session.StagingOutputPath, 333, 30, 10, 64, 48)));
    }

    [Theory]
    [InlineData("ko-KR", "Ctrl+Shift+X", "중지 단추나 Ctrl+Shift+X 키를 누르면 녹화를 끝냅니다.")]
    [InlineData("en-US", "Ctrl+Shift+X", "Select Stop or press Ctrl+Shift+X to finish the recording.")]
    [InlineData("ko-KR", "Ctrl+Alt+R", "중지 단추나 Ctrl+Alt+R 키를 누르면 녹화를 끝냅니다.")]
    [InlineData("ko-KR", "", "중지 단추를 누르면 녹화를 끝냅니다.")]
    [InlineData("en-US", "", "Select Stop to finish the recording.")]
    public void TheStopGuidanceNamesTheUsersOwnShortcut(string language, string shortcut, string help) => StaTestHost.Run(() =>
    {
        using IDisposable scope = UiText.UseLanguage(language);
        var window = NewWindow(() => throw new InvalidOperationException("No recorder in this presentation test."));
        // The bar reads the application's settings, so a changed shortcut shows without more wiring.
        Assert.Equal(new HotkeySettings().RecordRegion, window.ReadStopHotkey());
        window.ReadStopHotkey = () => shortcut switch
        {
            "" => Hotkey.None,
            "Ctrl+Alt+R" => new Hotkey(HotkeyModifiers.Control | HotkeyModifiers.Alt, 'R'),
            _ => new HotkeySettings().RecordRegion,
        };
        try
        {
            TextBlock status = Field<TextBlock>(window, "_statusText");
            window.PreviewRecordingForTest(paused: false, TimeSpan.FromSeconds(3));
            Assert.Equal(help, AutomationProperties.GetHelpText(window.PrimaryButtonForTest));
            Assert.Equal(UiText.Get("Text_74C6AEBB2B6D") + "\n" + help, window.PrimaryButtonForTest.ToolTip);
            Assert.Equal(help, AutomationProperties.GetHelpText(status));

            window.PreviewRecordingForTest(paused: true, TimeSpan.FromSeconds(3));
            Assert.Equal(UiText.Format("RecordingPause_StatusHelp", help), AutomationProperties.GetHelpText(status));
            // Esc goes to the recorded app whenever that has the keyboard.
            Assert.DoesNotContain("Esc", AutomationProperties.GetHelpText(status), StringComparison.Ordinal);
        }
        finally { window.CompleteAndClose(); }
    });

    [Theory]
    [InlineData("ko-KR", "바로 시작", "지연 후 녹화")]
    [InlineData("en-US", "Start now", "Record after delay")]
    public void TheCountdownCanBeSkippedButNotByADoubleClick(string language, string startNow, string ready) => StaTestHost.Run(() =>
    {
        using IDisposable scope = UiText.UseLanguage(language);
        int started = 0;
        // The failing factory ends the attempt right where a recording would begin.
        var window = NewWindow(() => { started++; throw new IOException("synthetic start"); }, delay: true);
        window.StartNowAfter = TimeSpan.FromMinutes(1);
        Button primary = window.PrimaryButtonForTest;
        try
        {
            Assert.Equal(ready, RecordingControlWindow.ButtonLabel(primary));
            Click(primary);
            Assert.Equal(startNow, RecordingControlWindow.ButtonLabel(primary));
            Assert.Equal(startNow, AutomationProperties.GetName(primary));
            Assert.True(primary.IsEnabled);
            Click(primary);
            Assert.Equal(0, started);
            Assert.NotNull(Field<DispatcherTimer?>(window, "_countdownTimer"));

            window.StartNowAfter = TimeSpan.Zero;
            Click(primary);
            Assert.Equal(1, started);
            Assert.Null(Field<DispatcherTimer?>(window, "_countdownTimer"));
            // The start failed, so the bar offers it again.
            Assert.Equal(ready, RecordingControlWindow.ButtonLabel(primary));
            Assert.True(primary.IsEnabled);
        }
        finally { window.CompleteAndClose(); }
    });

    [Fact]
    public void AHeldEnterKeyDoesNotSkipTheCountdown() => StaTestHost.Run(() =>
    {
        int started = 0;
        var window = NewWindow(() => { started++; throw new IOException("synthetic start"); }, delay: true);
        window.StartNowAfter = TimeSpan.Zero;
        window.Show();
        try
        {
            foreach (UIElement target in new UIElement[] { window, window.PrimaryButtonForTest })
            {
                Click(window.PrimaryButtonForTest);
                Assert.True(Press(target, repeat: true));
                Assert.Equal(0, started);
                Assert.NotNull(Field<DispatcherTimer?>(window, "_countdownTimer"));
                typeof(RecordingControlWindow).GetMethod("StopCountdown", Flags)!.Invoke(window, null);
            }

            // Pressing it again is a decision.
            Click(window.PrimaryButtonForTest);
            Assert.True(Press(window, repeat: false));
            Assert.Equal(1, started);
        }
        finally { window.CompleteAndClose(); }
    });

    private static void WithRecorder(Action<RecordingControlWindow, RegionRecorder, List<string>> body) => StaTestHost.Run(() =>
    {
        SynchronizationContext? previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var grabber = new RegionFrameGrabber(new ScreenCaptureEngine(NullLogger<ScreenCaptureEngine>.Instance), includeCursor: false)
        {
            CaptureFrameForTest = _ => { },
        };
        using var recorder = new RegionRecorder(grabber, _ => new Sink(), NullLogger.Instance);
        RecordingControlWindow window = NewWindow(() => recorder);
        var results = new List<string>();
        window.RecordingFinished += (_, _) => results.Add("saved");
        window.RecordingDiscarded += (_, _) => results.Add("discarded");
        window.Failed += (_, args) => results.Add(args.Exception.ToString());
        try
        {
            Click(window.PrimaryButtonForTest);
            PumpUntil(() => window.CanCaptureStill, RecordingTestTimeouts.CaptureThread);
            body(window, recorder, results);
        }
        finally
        {
            window.CompleteAndClose();
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    });

    private static RecordingControlWindow NewWindow(Func<RegionRecorder> recorder, bool delay = false) => new(
        new RectD(100, 100, 64, 48),
        new RecordingSettings { UseStartDelay = delay, StartDelaySeconds = 60, IncludeCursor = false },
        recorder, () => "unused.mp4", NullLogger.Instance)
    {
        ShowActivated = false,
    };

    private static void Discard(RecordingControlWindow window)
    {
        MenuItem command = window.CreateMoreMenu().Items.OfType<MenuItem>().Single(IsDiscard);
        Assert.True(command.IsEnabled);
        // After the separator, away from the two display options.
        Assert.IsType<Separator>(((ContextMenu)command.Parent).Items[^2]);
        command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    private static bool IsDiscard(MenuItem item) => Equals(item.Header, UiText.Get("RecordingDiscard_Command"));

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    /// <summary>Raises the key the way the keyboard does: the preview first, then the key unless that handled it.</summary>
    private static bool Press(UIElement target, bool repeat)
    {
        HwndSource source = (HwndSource)PresentationSource.FromVisual((System.Windows.Media.Visual)target)!;
        foreach (RoutedEvent routed in new[] { Keyboard.PreviewKeyDownEvent, Keyboard.KeyDownEvent })
        {
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Enter) { RoutedEvent = routed };
            if (repeat) typeof(KeyEventArgs).GetMethod("SetRepeat", Flags)!.Invoke(args, [true]);
            Assert.Equal(repeat, args.IsRepeat);
            target.RaiseEvent(args);
            if (args.Handled) return true;
        }

        return false;
    }

    private static T Field<T>(object owner, string name) => (T)owner.GetType().GetField(name, Flags)!.GetValue(owner)!;

    private static void PumpUntil(Func<bool> predicate, TimeSpan? timeout = null)
    {
        var watch = Stopwatch.StartNew();
        while (!predicate() && watch.Elapsed < (timeout ?? TimeSpan.FromSeconds(15)))
        {
            SyntheticCaptureFixture.Pump(10);
        }

        Assert.True(predicate(), "The recording bar did not reach the expected state.");
    }

    /// <summary>A private library whose Recycle Bin is a folder beside it.</summary>
    private sealed class Library : IDisposable
    {
        private readonly string _root = OwnedTestDirectory.Create("mc-recording-discard-");
        private readonly SynchronizationContext? _previous = SynchronizationContext.Current;

        internal Library()
        {
            Paths = AppPaths.CreateForRoot(Path.Combine(_root, "data"));
            Queue = NewQueue();
            Trash = new Trash(Path.Combine(_root, "trash"));
        }

        internal AppPaths Paths { get; }

        internal CaptureQueue Queue { get; }

        internal Trash Trash { get; }

        internal CaptureQueue NewQueue()
        {
            var queue = new CaptureQueue(Paths, new QueueSettings(), NullLogger<CaptureQueue>.Instance);
            queue.Load();
            return queue;
        }

        internal VideoLibraryService NewService() =>
            new(Queue, Paths, NullLogger<VideoLibraryService>.Instance, recoverableRemovalForTest: File.Delete);

        /// <summary>The real recorder and encoder, fed with a plain picture instead of the desktop.</summary>
        internal RegionRecordingCoordinator NewCoordinator()
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            return new RegionRecordingCoordinator(
                new ScreenCaptureEngine(NullLogger<ScreenCaptureEngine>.Instance), Paths,
                () => new RecordingSettings { UseStartDelay = false, FrameRate = RecordingFrameRate.Fps15, IncludeCursor = false },
                NullLoggerFactory.Instance, NewService())
            {
                RecycleBin = Trash,
                SyntheticRecordingFrame = (pixels, _, _, _) => Array.Fill(pixels, (byte)0x80),
            };
        }

        public void Dispose()
        {
            SynchronizationContext.SetSynchronizationContext(_previous);
            OwnedTestDirectory.Delete(_root);
        }
    }

    private sealed class Trash(string root) : IRecoverableTrash
    {
        internal bool Unavailable { get; set; }

        internal bool InUse { get; set; }

        internal List<string> Moved { get; } = [];

        internal string Target => Path.Combine(root, "item");

        public string GetIdentity(string path) => path;

        public RecycledPathReceipt RecycleDirectory(string path)
        {
            if (Unavailable) throw new RecycleBinUnavailableException();
            if (InUse) throw new IOException("in use");
            Directory.CreateDirectory(root);
            Directory.Move(path, Target);
            Moved.Add(path);
            return new(path, Target, path, "fixture", true);
        }

        public void RestoreDirectory(RecycledPathReceipt receipt) => throw new NotSupportedException();

        public RecycledPathReceipt? FindRecycledDirectory(string originalPath, string identity) => null;
    }

    private sealed class Sink : IVideoEncoder
    {
        public int Width => 64;

        public int Height => 48;

        public void WriteFrame(in EncoderFrame frame)
        {
        }

        public void Complete()
        {
        }

        public void Dispose()
        {
        }
    }
}
