using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Capture;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class AdvancedCaptureScrollRepaintTests
{
    [Fact]
    public void TenSettledFrames_VerifyEveryPixelAndWait810InsteadOf1440Milliseconds() => StaTestHost.Run(() =>
    {
        var surface = new Surface(1920, 1080, header: 80) { Position = (step, _) => step * 320 };
        Assert.True(surface.Run(maxFrames: 10).IsCompleted);
        Assert.Equal(9, surface.Scrolls);
        Assert.Equal(27, surface.Samples);
        Assert.Equal(10, surface.Grabs.Count);
        Assert.Equal(9 * 90, surface.Waited);
        Assert.True(surface.Waited < 9 * 160);
        surface.AssertImage(3960);
    });

    [Theory]
    [InlineData(30, 90)]
    [InlineData(120, 160)]
    [InlineData(280, 380)]
    public void RepaintAndEndOfPage_WaitForLateChangesWithoutAnotherInput(int repaint, int expected) =>
        StaTestHost.Run(() =>
        {
            var surface = new Surface { Position = (step, elapsed) => step > 1 || elapsed >= repaint ? 55 : 0 };
            Assert.True(surface.Run().IsCompleted);
            Assert.Equal(2, surface.Scrolls);
            Assert.Equal(expected + 160 + 220, surface.Waited);
            Assert.Equal(380, surface.Grabs[^1]);
            surface.AssertImage(295);
        });

    [Theory]
    [InlineData("animation")]
    [InlineData("repeatedSample")]
    [InlineData("unavailable")]
    [InlineData("racedRepaint")]
    [InlineData("partialPaint")]
    [InlineData("blankTail")]
    [InlineData("movingTail")]
    public void UncertainSamples_KeepConservativeWaitAndDiscardEarlyFrames(string reason) => StaTestHost.Run(() =>
    {
        var surface = new Surface
        {
            Position = (_, elapsed) => reason == "animation" && elapsed < 100 ? elapsed / 2 : 55,
            RepeatedCenter = reason == "repeatedSample",
            FailProbe = reason == "unavailable",
            RaceGrab = reason == "racedRepaint",
            PartialPaint = reason == "partialPaint",
            BlankTail = reason == "blankTail",
            MovingTail = reason == "movingTail",
        };
        Assert.True(surface.Run(maxFrames: 2).IsCompleted);
        Assert.Equal(1, surface.Scrolls);
        Assert.Equal(160, surface.Waited);
        Assert.InRange(surface.Samples, 1, 3);
        Assert.Equal(reason is "racedRepaint" or "partialPaint" ? [0, 90, 160] : [0, 160], surface.Grabs.ToArray());
        surface.AssertImage(295);
    });

    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 4)]
    public void MotionStillInProgressAtDefaultWait_RetriesWithoutAppendingTheIntermediateFrame(
        bool paused, int samples) =>
        StaTestHost.Run(() =>
        {
            var surface = new Surface
            {
                Position = (_, elapsed) => paused && elapsed == 60 ? 15 : Math.Min(96, elapsed / 2),
            };
            Assert.True(surface.Run(maxFrames: 2).IsCompleted);
            Assert.Equal(1, surface.Scrolls);
            Assert.Equal(samples, surface.Samples);
            Assert.Equal([0, 160, 380], surface.Grabs);
            surface.AssertImage(336);
        });

    [Theory]
    [InlineData("jump")]
    [InlineData("input")]
    [InlineData("limit")]
    public void LaterFailure_OnlyOpensVerifiedRows(string reason) => StaTestHost.Run(() =>
    {
        var surface = new Surface
        {
            Position = (step, _) => step == 2 && reason == "jump" ? 1000 : step * 55,
            RejectSecondInput = reason == "input",
        };
        CaptureOutcome result = surface.Run(options: ScrollStitchOptions.Default with
        {
            MaxOutputHeight = reason == "limit" ? 300 : 32760,
        });
        Assert.True(result.IsCompleted);
        Assert.NotEmpty(result.Message);
        Assert.Equal(2, surface.Scrolls);
        surface.AssertImage(295);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Cancel_DuringProbeOrFrameProcessing_SuppressesFurtherInputAndEditor(bool inProbe) =>
        StaTestHost.Run(() =>
        {
            using var cancellation = new CancellationTokenSource();
            var surface = new Surface();
            if (inProbe) surface.OnSample = cancellation.Cancel;
            else surface.OnSecondGrab = () => surface.ScrollDispatcher.BeginInvoke(
                DispatcherPriority.Send, new Action(cancellation.Cancel));
            Assert.Equal(CaptureOutcomeKind.Cancelled, surface.Run(cancellation: cancellation.Token).Kind);
            Assert.Null(surface.Opened);
            Assert.Equal(1, surface.Scrolls);
            Assert.Equal(inProbe ? 1 : 2, surface.Grabs.Count);
        });

    [Fact]
    public void EnterKeepsOnlyVerifiedRowsAndEscapeStillDiscards() => StaTestHost.Run(() =>
    {
        foreach (var mode in new[] { "before", "keep", "cancel" })
        {
            using var finish = new CancellationTokenSource();
            using var cancel = new CancellationTokenSource();
            var surface = new Surface();
            surface.OnSample = () =>
            {
                if (surface.Scrolls != (mode == "before" ? 1 : 2)) return;
                finish.Cancel();
                if (mode == "cancel") cancel.Cancel();
            };
            CaptureOutcome result = surface.Run(cancellation: cancel.Token, finish: finish.Token);
            Assert.Equal(mode == "before" ? 1 : 2, surface.Scrolls);
            Assert.Equal(surface.Scrolls, surface.Grabs.Count);
            if (mode == "keep")
            {
                Assert.True(result.IsCompleted);
                Assert.Empty(result.Message);
                surface.AssertImage(295);
            }
            else
            {
                Assert.Equal(mode == "before" ? CaptureOutcomeKind.NothingToCapture : CaptureOutcomeKind.Cancelled, result.Kind);
                Assert.Null(surface.Opened);
            }
        }
    });

    [Fact]
    public void ViewportBufferIsReusedAndFrozenResultOwnsItsPixels() => StaTestHost.Run(() =>
    {
        var surface = new Surface();
        ScrollFrame first = ScrollFrameBridge.ToScrollFrame(surface.CaptureRegion(surface.Region));
        var stitcher = new ScrollStitcher(first.Width, ScrollStitchOptions.Default);
        stitcher.Append(first);
        BitmapSource snapshot = ScrollFrameBridge.ToBitmap(stitcher);
        surface.ScrollDown(new IntPtr(1), surface.Region.Center, 3);
        ScrollFrame second = ScrollFrameBridge.ToScrollFrame(surface.CaptureRegion(surface.Region), first);
        Assert.Same(first, second);
        Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(second).Kind);
        Assert.True(snapshot.IsFrozen);
        surface.AssertImage(240, snapshot);
    });

    // In-memory surface with a real STA dispatcher and a deterministic repaint clock.
    // The title and sticky rows stay fixed. Every content row has its own RGB identity.
    private sealed class Surface(int width = 320, int height = 240, int header = 24)
        : IAdvancedCaptureEnvironment, ILiveScrollSurface, IScrollInputSink
    {
        private int _elapsed;
        public Dispatcher ScrollDispatcher { get; } = Dispatcher.CurrentDispatcher;
        internal RectD Region { get; } = new(-2100, 25, width, height);
        internal int Waited { get; private set; }
        internal int Scrolls { get; private set; }
        internal int Samples { get; private set; }
        internal List<int> Grabs { get; } = [];
        internal Func<int, int, int> Position { get; init; } = (step, _) => step * 55;
        internal bool RepeatedCenter { get; init; }
        internal bool FailProbe { get; init; }
        internal bool RaceGrab { get; init; }
        internal bool PartialPaint { get; init; }
        internal bool BlankTail { get; init; }
        internal bool MovingTail { get; init; }
        internal bool RejectSecondInput { get; init; }
        internal Action? OnSample { get; set; }
        internal Action? OnSecondGrab { get; set; }
        internal AdvancedSelection? Opened { get; private set; }

        internal CaptureOutcome Run(int maxFrames = 8, ScrollStitchOptions? options = null,
            CancellationToken cancellation = default, CancellationToken finish = default)
        {
            var service = new AdvancedCaptureService(this, new LastRegionStore(() => 10), this,
                NullLogger.Instance, Delay);
            Task<CaptureOutcome> capture = service.CaptureScrollingAsync(new IntPtr(1), Region,
                options ?? ScrollStitchOptions.Default, maxFrames, cancellation, finish: finish);
            var pump = new DispatcherFrame();
            var timeout = new DispatcherTimer(TimeSpan.FromSeconds(15), DispatcherPriority.Send,
                (_, _) => pump.Continue = false, ScrollDispatcher);
            _ = capture.ContinueWith(_ => pump.Continue = false, TaskScheduler.Default);
            Dispatcher.PushFrame(pump);
            timeout.Stop();
            Assert.True(capture.IsCompleted);
            return capture.GetAwaiter().GetResult();
        }

        private Task Delay(TimeSpan delay, CancellationToken token)
        {
            ScrollDispatcher.VerifyAccess();
            token.ThrowIfCancellationRequested();
            Waited += (int)delay.TotalMilliseconds;
            _elapsed += (int)delay.TotalMilliseconds;
            return Task.CompletedTask;
        }

        public bool ScrollDown(IntPtr targetWindow, PointD screenPoint, int notches)
        {
            ScrollDispatcher.VerifyAccess();
            Assert.Equal(new IntPtr(1), targetWindow);
            Assert.Equal(Region.Center, screenPoint);
            Assert.Equal(3, notches);
            _elapsed = 0;
            Scrolls++;
            return Scrolls != 2 || !RejectSecondInput;
        }

        public void CaptureScrollSample(RectD bounds, byte[] pixels, int stride)
        {
            ScrollDispatcher.VerifyAccess();
            Samples++;
            OnSample?.Invoke();
            if (FailProbe) throw new InvalidOperationException("Probe unavailable.");
            Assert.InRange(pixels.Length, 1, 64 * 1024);
            Assert.Equal((int)bounds.Width * 4, stride);
            Fill(pixels, (int)(bounds.Left - Region.Left), (int)(bounds.Top - Region.Top),
                (int)bounds.Width, (int)bounds.Height, Position(Scrolls, _elapsed));
        }

        public BitmapSource CaptureRegion(RectD screenBounds)
        {
            ScrollDispatcher.VerifyAccess();
            Assert.Equal(Region, screenBounds);
            Grabs.Add(_elapsed);
            if (Grabs.Count == 2) OnSecondGrab?.Invoke();
            byte[] pixels = new byte[width * height * 4];
            int offset = Scrolls == 0 ? 0 : Position(Scrolls, _elapsed);
            if (RaceGrab && _elapsed == 90) offset = 36;
            Fill(pixels, 0, 0, width, height, offset);
            // As for a desktop BGRX grab, the high byte has no alpha meaning.
            for (int index = 3; index < pixels.Length; index += 4) pixels[index] = 0;
            if (PartialPaint && _elapsed == 90) pixels.AsSpan(width * 4 * 10, width * 4).Clear();
            var result = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4);
            result.Freeze();
            return result;
        }

        private void Fill(byte[] pixels, int left, int top, int w, int h, int offset)
        {
            for (int y = 0; y < h; y++)
            {
                int sourceRow = top + y < header ? top + y : top + y + offset;
                bool unfinished = _elapsed < 120 && offset > 0 && top + y >= height - offset;
                if (unfinished && MovingTail) sourceRow += _elapsed;
                for (int x = 0; x < w; x++)
                {
                    int column = left + x;
                    int row = RepeatedCenter && Math.Abs(column - width / 2) <= 48 ? sourceRow % 8 : sourceRow;
                    int index = (y * w + x) * 4;
                    pixels[index] = (byte)row;
                    pixels[index + 1] = (byte)(row >> 8);
                    pixels[index + 2] = (byte)(column + row * 37);
                    if (unfinished && BlankTail) pixels.AsSpan(index, 3).Fill(255);
                    pixels[index + 3] = 255;
                }
            }
        }

        internal void AssertImage(int expectedHeight, BitmapSource? bitmap = null)
        {
            bitmap ??= Assert.IsType<AdvancedSelection>(Opened).Frame.Bitmap;
            Assert.Equal(width, bitmap.PixelWidth);
            Assert.Equal(expectedHeight, bitmap.PixelHeight);
            Assert.Equal(PixelFormats.Bgra32, bitmap.Format);
            Assert.True(bitmap.IsFrozen);
            byte[] actual = new byte[width * expectedHeight * 4];
            bitmap.CopyPixels(actual, width * 4, 0);
            byte[] expected = new byte[actual.Length];
            Fill(expected, 0, 0, width, expectedHeight, 0);
            Assert.Equal(expected.Length, expected.AsSpan().CommonPrefixLength(actual));
        }

        public bool OpenEditor(AdvancedSelection selection)
        {
            ScrollDispatcher.VerifyAccess();
            Assert.Null(Opened);
            Opened = selection;
            return true;
        }

        public WindowUnderCursor? WindowAt(PointD point) => null;
        public bool CanOpenEditor => true;
        public PointD CursorPosition => Region.Center;
        public RectD? ResolveRepeatRegion(RegionHistoryEntry entry) => null;
        public FrozenFrame CaptureMonitorUnderCursor() => throw new NotSupportedException();
        public FrozenFrame CaptureScreenRegion(RectD bounds) => throw new NotSupportedException();
    }
}
