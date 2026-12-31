using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Recording;
using MyCapture.Core.Primitives;
using MyCapture.Core.Queue;
using MyCapture.Core.Recording;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Recording;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// The capture session and the encoder are opened while the user still looks at the region, so the
/// recording starts at once. Until then nothing is captured, and what is not used leaves no file.
/// </summary>
public sealed class RecordingPreparationTests
{
    private static readonly RectD Region = new(0, 0, 64, 48);

    [Fact]
    public void APreparedRecordingStartsWithTheEncoderThatIsAlreadyOpen()
    {
        var time = new ManualTime();
        var encoders = new Encoders();
        int captures = 0;
        var awake = new List<bool>();
        var grabber = NewGrabber(() => Interlocked.Increment(ref captures));
        using var recorder = new RegionRecorder(grabber, encoders.Create, NullLogger.Instance, time)
        {
            RequestAwake = value => { lock (awake) awake.Add(value); },
        };

        recorder.Prepare(Region, "prepared.mp4", Settings());
        Encoder encoder = encoders.WaitFor(1);
        // It may take the user a while to start.
        time.Advance(60_000);
        Thread.Sleep(100);

        Assert.False(recorder.IsRecording);
        Assert.False(recorder.IsReady);
        Assert.False(recorder.HasRecordedFrames);
        Assert.False(recorder.Pause());
        Assert.Equal(TimeSpan.Zero, recorder.RecordedElapsed);
        Assert.Throws<InvalidOperationException>(() => recorder.Stop());
        Assert.Equal(0, Volatile.Read(ref captures));
        lock (awake) Assert.Empty(awake);

        recorder.Start(Region, "prepared.mp4", Settings());
        encoder.WaitForFrames(1);
        Assert.True(recorder.IsRecording);
        time.Advance(100);
        encoder.WaitForFrames(2);
        RecordingResult result = recorder.Stop();

        Assert.Same(encoder, Assert.Single(encoders.Created));
        Assert.Equal([0d, 100d], encoder.Timestamps);
        Assert.Equal(100, result.DurationMs);
        Assert.False(result.Interrupted);
        Assert.True(encoder.Completed);
    }

    [Theory]
    [InlineData("region")]
    [InlineData("file")]
    [InlineData("frame rate")]
    public void AnythingElseIsOpenedOnlyAfterThePreparedFileIsFree(string different)
    {
        var encoders = new Encoders();
        using var recorder = new RegionRecorder(NewGrabber(), encoders.Create, NullLogger.Instance);
        recorder.Prepare(Region, "prepared.mp4", Settings());
        Encoder prepared = encoders.WaitFor(1);

        recorder.Start(
            different == "region" ? new RectD(10, 10, 32, 32) : Region,
            different == "file" ? "other.mp4" : "prepared.mp4",
            different == "frame rate" ? new RecordingSettings { FrameRate = RecordingFrameRate.Fps60 } : Settings());
        Encoder used = encoders.WaitFor(2);
        used.WaitForFrames(1);
        _ = recorder.Stop();

        Assert.True(used.OthersWereClosed);
        Assert.True(prepared.Disposed);
        Assert.False(prepared.Completed);
        Assert.Empty(prepared.Timestamps);
        Assert.Equal(different == "region" ? (32, 32) : (64, 48), (used.Options.Width, used.Options.Height));
        Assert.Equal(different == "file" ? "other.mp4" : "prepared.mp4", used.Options.OutputPath);
        Assert.Equal(different == "frame rate" ? 60 : 10, used.Options.Fps);
        Assert.True(used.Completed);
    }

    [Fact]
    public void AStartDuringThePreparationWaitsForTheSameEncoder()
    {
        using var opening = new ManualResetEventSlim();
        using var open = new ManualResetEventSlim();
        var encoders = new Encoders
        {
            BeforeCreate = _ => { opening.Set(); Assert.True(open.Wait(RecordingTestTimeouts.CaptureThread)); },
        };
        using var recorder = new RegionRecorder(NewGrabber(), encoders.Create, NullLogger.Instance);
        recorder.Prepare(Region, "prepared.mp4", Settings());
        Assert.True(opening.Wait(RecordingTestTimeouts.CaptureThread));

        recorder.Start(Region, "prepared.mp4", Settings());

        Assert.True(recorder.IsRecording);
        Assert.False(recorder.IsReady);
        open.Set();
        encoders.WaitFor(1).WaitForFrames(1);
        _ = recorder.Stop();
        Assert.Single(encoders.Created);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APreparationThatFailedIsRepeatedByTheStart(bool failsAgain)
    {
        var encoders = new Encoders
        {
            BeforeCreate = attempt => { if (attempt == 1 || failsAgain) throw new IOException("no encoder"); },
        };
        using var recorder = new RegionRecorder(NewGrabber(), encoders.Create, NullLogger.Instance);
        recorder.Prepare(Region, "prepared.mp4", Settings());
        Assert.True(SpinWait.SpinUntil(() => encoders.Attempts == 1, RecordingTestTimeouts.CaptureThread));

        recorder.Start(Region, "prepared.mp4", Settings());

        if (failsAgain)
        {
            Exception reported = Assert.Throws<InvalidOperationException>(() => recorder.Stop());
            Assert.IsType<IOException>(reported.InnerException);
        }
        else
        {
            encoders.WaitFor(1).WaitForFrames(1);
            Assert.True(recorder.Stop().EmittedFrames > 0);
        }

        Assert.Equal(2, encoders.Attempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StartingBeforeThePreparedEncoderFailsStillGetsOneNewAttempt(bool failsAgain)
    {
        using var opening = new ManualResetEventSlim();
        using var finishOpening = new ManualResetEventSlim();
        var encoders = new Encoders
        {
            BeforeCreate = attempt =>
            {
                if (attempt == 1)
                {
                    opening.Set();
                    Assert.True(finishOpening.Wait(RecordingTestTimeouts.CaptureThread));
                    throw new IOException("preparation failed");
                }

                if (failsAgain) throw new IOException("start failed");
            },
        };
        using var recorder = new RegionRecorder(NewGrabber(), encoders.Create, NullLogger.Instance);
        recorder.Prepare(Region, "prepared.mp4", Settings());
        try
        {
            Assert.True(opening.Wait(RecordingTestTimeouts.CaptureThread));
            recorder.Start(Region, "prepared.mp4", Settings());
            Assert.True(recorder.IsRecording);
            Assert.False(recorder.HasRecordedFrames);
        }
        finally
        {
            finishOpening.Set();
        }

        // Even an immediate stop must keep the first frame if the second open succeeds.
        if (failsAgain)
        {
            var failure = Assert.Throws<InvalidOperationException>(() => recorder.Stop());
            Assert.Equal("start failed", Assert.IsType<IOException>(failure.InnerException).Message);
        }
        else
        {
            Assert.True(recorder.Stop().EmittedFrames > 0);
            Assert.True(Assert.Single(encoders.Created).Completed);
        }

        Assert.Equal(2, encoders.Attempts);
    }

    [Fact]
    public void AnEncoderThatDiedWhileItWaitedIsReplacedAtTheFirstFrame()
    {
        var time = new ManualTime();
        var encoders = new Encoders();
        using var recorder = new RegionRecorder(NewGrabber(), encoders.Create, NullLogger.Instance, time);
        recorder.Prepare(Region, "prepared.mp4", Settings());
        Encoder dead = encoders.WaitFor(1);
        // The PC slept, or the display driver restarted.
        dead.Dead = true;

        recorder.Start(Region, "prepared.mp4", Settings());
        Encoder used = encoders.WaitFor(2);
        used.WaitForFrames(1);
        time.Advance(100);
        used.WaitForFrames(2);
        RecordingResult result = recorder.Stop();

        Assert.True(dead.Disposed);
        Assert.True(used.OthersWereClosed);
        Assert.Equal([0d, 100d], used.Timestamps);
        Assert.Equal(2, result.EmittedFrames);
        Assert.False(result.Interrupted);
    }

    [Fact]
    public void AnUnusedPreparationLetsGoOfTheFile()
    {
        string root = OwnedTestDirectory.Create("mc-recording-prepared-");
        try
        {
            string output = Path.Combine(root, "prepared.mp4");
            var recorder = new RegionRecorder(
                NewGrabber(),
                options => new MediaFoundationVideoEncoder(options, NullLogger<MediaFoundationVideoEncoder>.Instance),
                NullLogger.Instance);
            recorder.Prepare(Region, output, Settings());
            Assert.True(SpinWait.SpinUntil(() => File.Exists(output), RecordingTestTimeouts.CaptureThread));

            recorder.Dispose();

            File.Delete(output);
            Assert.Empty(Directory.GetFiles(root));
        }
        finally
        {
            OwnedTestDirectory.Delete(root);
        }
    }

    [Fact]
    public void TheBarPreparesItsRegionAgainAfterAMoveAndStartsWithIt() => WithBar((bar, encoders) =>
    {
        bar.Show();
        PumpUntil(() => encoders.Created.Count == 1);
        Encoder first = encoders.Created[0];
        Assert.False(bar.IsRecording);

        // Two quick steps open it once more, not twice.
        Nudge(bar);
        Nudge(bar);
        PumpUntil(() => encoders.Created.Count == 2);
        Assert.True(first.Disposed);
        Assert.True(encoders.Created[1].OthersWereClosed);

        Click(bar.PrimaryButtonForTest);
        PumpUntil(() => bar.CanCaptureStill);
        Assert.Equal(2, encoders.Created.Count);
        Assert.NotEmpty(encoders.Created[1].Timestamps);
        Assert.Empty(first.Timestamps);
    });

    [Fact]
    public void AStartRightAfterAMoveRecordsTheNewRegion() => WithBar((bar, encoders) =>
    {
        bar.Show();
        PumpUntil(() => encoders.Created.Count == 1);

        Nudge(bar);
        Click(bar.PrimaryButtonForTest);
        PumpUntil(() => bar.CanCaptureStill);

        Assert.Equal(2, encoders.Created.Count);
        Assert.True(encoders.Created[1].OthersWereClosed);
        Assert.NotEmpty(encoders.Created[1].Timestamps);
        // The preparation that the move had scheduled is not opened beside the recording.
        SyntheticCaptureFixture.Pump(500);
        Assert.Equal(2, encoders.Created.Count);
    });

    [Fact]
    public void TheBarPreparesAgainForTheOtherSoundChoice() => WithBar((bar, encoders) =>
    {
        bar.Show();
        PumpUntil(() => encoders.Created.Count == 1);
        Assert.Null(encoders.Created[0].Options.Audio);

        Assert.True(bar.SetSystemAudio(true));
        PumpUntil(() => encoders.Created.Count == 2);
        Assert.True(encoders.Created[0].Disposed);
        Assert.True(encoders.Created[1].OthersWereClosed);
        Assert.NotNull(encoders.Created[1].Options.Audio);

        // Settings report the choice the bar has just made; what is open stays as it is.
        bar.RefreshSystemAudio(true);
        Click(bar.PrimaryButtonForTest);
        PumpUntil(() => bar.CanCaptureStill);
        Assert.Equal(2, encoders.Created.Count);
        Assert.NotEmpty(encoders.Created[1].Timestamps);
    });

    [Fact]
    public void ABarThatCannotPrepareStillStarts() => WithBar((bar, encoders) =>
    {
        bar.Show();
        PumpUntil(() => encoders.Attempts == 1);

        Click(bar.PrimaryButtonForTest);
        PumpUntil(() => bar.CanCaptureStill);

        Assert.NotEmpty(Assert.Single(encoders.Created).Timestamps);
    }, attempt => { if (attempt == 1) throw new IOException("busy"); });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACancelledBarLeavesNoFileBehind(bool whileOpening) => StaTestHost.Run(() =>
    {
        SynchronizationContext? previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        string root = OwnedTestDirectory.Create("mc-recording-prepared-");
        try
        {
            AppPaths paths = AppPaths.CreateForRoot(Path.Combine(root, "data"));
            var queue = new CaptureQueue(paths, new QueueSettings(), NullLogger<CaptureQueue>.Instance);
            queue.Load();
            var coordinator = new RegionRecordingCoordinator(
                new ScreenCaptureEngine(NullLogger<ScreenCaptureEngine>.Instance), paths,
                () => new RecordingSettings { IncludeCursor = false },
                NullLoggerFactory.Instance,
                new VideoLibraryService(queue, paths, NullLogger<VideoLibraryService>.Instance, recoverableRemovalForTest: Remove))
            {
                SyntheticRecordingFrame = (pixels, _, _, _) => Array.Fill(pixels, (byte)0x80),
            };
            typeof(RegionRecordingCoordinator).GetMethod("OpenControls", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(coordinator, [new RectD(100, 100, 64, 48)]);
            var bar = Field<RecordingControlWindow>(coordinator, "_controls");
            PumpUntil(() => Field<RegionRecorder>(bar, "_preparedRecorder") is not null);
            string pending = Assert.Single(Directory.GetFiles(paths.CapturesRoot, CaptureFileNames.VideoPending, SearchOption.AllDirectories));
            string writing = Path.Combine(Path.GetDirectoryName(pending)!, CaptureFileNames.VideoWriting);
            if (!whileOpening) PumpUntil(() => File.Exists(writing));

            Click(bar.CancelButtonForTest);

            PumpUntil(() => !Directory.Exists(Path.GetDirectoryName(writing)));
            Assert.False(coordinator.IsActive);
            Assert.Empty(queue.Records);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            OwnedTestDirectory.Delete(root);
        }
    });

    private static void Remove(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path);
        else File.Delete(path);
    }

    private static void WithBar(Action<RecordingControlWindow, Encoders> body, Action<int>? beforeCreate = null) => StaTestHost.Run(() =>
    {
        SynchronizationContext? previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var encoders = new Encoders { BeforeCreate = beforeCreate };
        Exception? failure = null;
        var bar = new RecordingControlWindow(
            new RectD(200, 200, 320, 240),
            new RecordingSettings { UseStartDelay = false, IncludeCursor = false },
            () => new RegionRecorder(NewGrabber(), encoders.Create, NullLogger.Instance),
            () => "prepared.mp4",
            NullLogger.Instance)
        {
            ShowActivated = false,
        };
        bar.Failed += (_, args) => failure = args.Exception;
        try
        {
            body(bar, encoders);
        }
        finally
        {
            bar.CompleteAndClose();
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        Assert.Null(failure);
        Assert.All(encoders.Created, encoder => Assert.True(encoder.Disposed));
    });

    /// <summary>What an arrow key does to a focused region.</summary>
    private static void Nudge(RecordingControlWindow bar) =>
        typeof(RecordingControlWindow).GetMethod("NudgeRegion", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(bar, [1d, 0d]);

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static T Field<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;

    private static void PumpUntil(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < RecordingTestTimeouts.CaptureThread) SyntheticCaptureFixture.Pump(10);
        Assert.True(condition(), "The recording bar did not reach the expected state.");
    }

    private static RecordingSettings Settings() => new() { FrameRate = RecordingFrameRate.Fps10 };

    private static RegionFrameGrabber NewGrabber(Action? captured = null) =>
        new(new ScreenCaptureEngine(NullLogger<ScreenCaptureEngine>.Instance), includeCursor: false)
        {
            CaptureFrameForTest = _ => captured?.Invoke(),
        };

    private sealed class ManualTime : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerDay;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        internal void Advance(int milliseconds) => Interlocked.Add(ref _ticks, milliseconds * TimeSpan.TicksPerMillisecond);
    }

    private sealed class Encoders
    {
        private readonly List<Encoder> _created = [];
        private int _attempts;

        /// <summary>Runs before the encoder of the given attempt exists.</summary>
        internal Action<int>? BeforeCreate { get; init; }

        internal int Attempts => Volatile.Read(ref _attempts);

        internal IReadOnlyList<Encoder> Created { get { lock (_created) return [.. _created]; } }

        internal IVideoEncoder Create(VideoEncoderOptions options)
        {
            BeforeCreate?.Invoke(Interlocked.Increment(ref _attempts));
            lock (_created)
            {
                var encoder = new Encoder(options, othersWereClosed: _created.All(other => other.Disposed));
                _created.Add(encoder);
                return encoder;
            }
        }

        internal Encoder WaitFor(int count)
        {
            Assert.True(SpinWait.SpinUntil(() => Created.Count >= count, RecordingTestTimeouts.CaptureThread));
            return Created[count - 1];
        }
    }

    private sealed class Encoder(VideoEncoderOptions options, bool othersWereClosed) : IVideoEncoder
    {
        private readonly List<double> _timestamps = [];

        internal VideoEncoderOptions Options => options;

        /// <summary>Two encoders never have the output file open at the same time.</summary>
        internal bool OthersWereClosed => othersWereClosed;

        internal volatile bool Dead;

        internal volatile bool Completed;

        internal volatile bool Disposed;

        internal double[] Timestamps { get { lock (_timestamps) return [.. _timestamps]; } }

        public int Width => options.Width;

        public int Height => options.Height;

        public void WriteFrame(in EncoderFrame frame)
        {
            if (Dead) throw new InvalidOperationException("The device is gone.");
            lock (_timestamps) _timestamps.Add(frame.TimestampMs);
        }

        internal void WaitForFrames(int count) =>
            Assert.True(SpinWait.SpinUntil(() => Timestamps.Length >= count, RecordingTestTimeouts.CaptureThread));

        public void Complete() => Completed = true;

        public void Dispose() => Disposed = true;
    }
}
