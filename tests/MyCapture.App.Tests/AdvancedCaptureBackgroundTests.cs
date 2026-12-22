using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Capture;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;
using MyCapture.Tests;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// The full-screen, window and previous-region commands read the screen on another thread, so pins and editors
/// keep answering while tens of megabytes are copied. What they capture, and in which order, stays the same.
/// </summary>
public sealed class AdvancedCaptureBackgroundTests
{
    [Theory]
    [InlineData("screen")]
    [InlineData("window")]
    [InlineData("repeat")]
    public void TheDispatcherAnswersWhileTheScreenIsRead(string mode) => StaTestHost.Run(() =>
    {
        int dispatcher = Environment.CurrentManagedThreadId;
        using var reading = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var screen = new Screen
        {
            OnRead = () =>
            {
                reading.Set();
                Assert.True(finish.Wait(TimeSpan.FromSeconds(10)));
            },
        };
        Task<CaptureOutcome> capture = Start(mode, screen);
        Assert.True(reading.Wait(TimeSpan.FromSeconds(10)));
        Assert.False(capture.IsCompleted);
        Assert.Null(screen.Selection);
        finish.Set();
        Assert.Equal(CaptureOutcomeKind.Completed, PinHistoryTestSupport.Await(capture).Kind);
        Assert.NotEqual(dispatcher, screen.ReadOn);
        Assert.Equal(dispatcher, screen.OpenedOn);
    });

    [Theory]
    [InlineData("screen")]
    [InlineData("window")]
    [InlineData("repeat")]
    public void TheSameIsCapturedInTheSameOrderAsWithoutTheThread(string mode) => StaTestHost.Run(() =>
    {
        var before = new Screen();
        Assert.Equal(CaptureOutcomeKind.Completed, (mode switch
        {
            "screen" => Service(before).CaptureFullScreen(),
            "window" => Service(before).CaptureWindow(),
            _ => Service(before).RepeatLastRegion(),
        }).Kind);
        var now = new Screen();
        Assert.Equal(CaptureOutcomeKind.Completed, PinHistoryTestSupport.Await(Start(mode, now)).Kind);

        Assert.Equal(before.Events, now.Events);
        AdvancedSelection expected = before.Selection!, actual = now.Selection!;
        Assert.Equal(expected.Frame.ScreenBounds, actual.Frame.ScreenBounds);
        Assert.Equal((expected.Region, expected.SourceTitle), (actual.Region, actual.SourceTitle));
        CaptureSelectionSource source = SourceOf(actual);
        Assert.Equal(mode == "screen" ? CaptureSelectionSource.Empty : new CaptureSelectionSource("A document", Screen.Page.Url,
            new CaptureSourceDetails("Notes", @"C:\Notes\notes.exe")), source);
        Assert.Equal(SourceOf(expected), source);
    });

    [Theory]
    [InlineData("window")]
    [InlineData("repeat")]
    public void AWindowThatMovedWhileTheScreenWasReadNamesNoPageOrApplication(string mode) => StaTestHost.Run(() =>
    {
        var screen = new Screen();
        screen.OnRead = () => screen.Window = screen.Window with { ScreenBounds = new RectD(10, 0, 300, 200) };
        Assert.Equal(CaptureOutcomeKind.Completed, PinHistoryTestSupport.Await(Start(mode, screen)).Kind);
        Assert.Equal(new CaptureSelectionSource("A document", "", CaptureSourceDetails.Empty), SourceOf(screen.Selection!));
    });

    [Theory]
    [InlineData("screen")]
    [InlineData("window")]
    [InlineData("repeat")]
    public void AReadThatFailsOpensNothingAndSaysSo(string mode) => StaTestHost.Run(() =>
    {
        var screen = new Screen { OnRead = () => throw new InvalidOperationException("Synthetic read failure") };
        Assert.Equal(CaptureOutcomeKind.Failed, PinHistoryTestSupport.Await(Start(mode, screen)).Kind);
        Assert.Null(screen.Selection);
    });

    // Details read by the time the capture opens come with it; the others follow.
    private static CaptureSelectionSource SourceOf(AdvancedSelection selection) => selection.PendingSource is { } pending
        ? PinHistoryTestSupport.Await(pending)
        : new CaptureSelectionSource(selection.SourceTitle, selection.SourcePageUrl, selection.SourceDetails ?? CaptureSourceDetails.Empty);

    // As a shortcut starts it: inside a dispatcher operation.
    private static Task<CaptureOutcome> Start(string mode, Screen screen) => Dispatcher.CurrentDispatcher.Invoke(() => mode switch
    {
        "screen" => Service(screen).CaptureFullScreenAsync(),
        "window" => Service(screen).CaptureWindowAsync(),
        _ => Service(screen).RepeatLastRegionAsync(),
    });

    private static AdvancedCaptureService Service(Screen screen)
    {
        var history = new LastRegionStore(() => 10);
        history.Record(new RegionHistoryEntry(new RectD(100, 80, 120, 80), string.Empty, new RectD(0, 0, 300, 200), 96));
        return new AdvancedCaptureService(screen, history, new NoScroll(), NullLogger.Instance);
    }

    private sealed class NoScroll : IScrollInputSink
    {
        public bool ScrollDown(IntPtr targetWindow, PointD screenPoint, int notches) => false;
    }

    private sealed class Screen : IAdvancedCaptureEnvironment
    {
        internal static readonly BrowserDocumentSnapshot Page = new(42, "A document", "document-1", "https://example.com/document");
        private readonly List<string> _events = [];

        internal Action? OnRead { get; set; }
        internal WindowUnderCursor Window { get; set; } = new(new IntPtr(7), new RectD(0, 0, 300, 200), "A document", ProcessId: 42);
        internal AdvancedSelection? Selection { get; private set; }
        internal int ReadOn { get; private set; }
        internal int OpenedOn { get; private set; }
        /// <summary>What happened up to the opened capture; the confirming reads follow at their own time.</summary>
        internal string[] Events { get; private set; } = [];

        public bool CanOpenEditor => true;
        public PointD CursorPosition => new(150, 120);
        public WindowUnderCursor? WindowAt(PointD screenPoint) => Window;
        public RectD? ResolveRepeatRegion(RegionHistoryEntry entry) => entry.ScreenRegion;

        public BrowserDocumentSnapshot? ReadSourceDocument(WindowUnderCursor? window) => Page;
        public WindowSourceSnapshot? ReadWindowSource(WindowUnderCursor? window) => new(42, "Notes", @"C:\Notes\notes.exe", "");

        public FrozenFrame CaptureMonitorUnderCursor() => Read("monitor", new RectD(0, 0, 300, 200));
        public FrozenFrame CaptureScreenRegion(RectD screenBounds) => Read("region", screenBounds);
        public BitmapSource CaptureRegion(RectD screenBounds) => throw new NotSupportedException();

        public bool OpenEditor(AdvancedSelection selection)
        {
            Note("editor");
            OpenedOn = Environment.CurrentManagedThreadId;
            Selection = selection;
            lock (_events) Events = [.. _events];
            return true;
        }

        private FrozenFrame Read(string what, RectD bounds)
        {
            Note(what);
            ReadOn = Environment.CurrentManagedThreadId;
            OnRead?.Invoke();
            int width = (int)bounds.Width, height = (int)bounds.Height;
            BitmapSource bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, new byte[width * height * 4], width * 4);
            bitmap.Freeze();
            return new FrozenFrame(bitmap, bounds, null, 0);
        }

        private void Note(string what)
        {
            lock (_events) _events.Add(what);
        }
    }
}
