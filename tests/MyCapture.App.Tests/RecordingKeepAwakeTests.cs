using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.Core.Primitives;
using MyCapture.Core.Recording;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Interop;
using MyCapture.Platform.Recording;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// The PC and its display stay on while frames are recorded and only then: a pause, a stop, a
/// failure and a close give the power settings back.
/// </summary>
public sealed class RecordingKeepAwakeTests
{
    [Fact]
    public void ThePcStaysAwakeOnlyWhileFramesAreRecorded()
    {
        var requests = new Requests();
        var sink = new Sink();
        using var recorder = NewRecorder(sink, requests);

        Assert.Empty(requests.All);
        Start(recorder);
        requests.WaitFor(true);
        Assert.True(recorder.Pause());
        requests.WaitFor(true, false);
        Assert.True(recorder.Resume());
        requests.WaitFor(true, false, true);
        _ = recorder.Stop();

        Assert.Equal([true, false, true, false], requests.All);
        // A request belongs to the thread that made it, so all of them came from the capture thread.
        Assert.Single(requests.Threads.Distinct());
        Assert.NotEqual(Environment.CurrentManagedThreadId, requests.Threads[0]);
    }

    [Fact]
    public void StoppingWhilePausedLeavesNoRequest()
    {
        var requests = new Requests();
        using var recorder = NewRecorder(new Sink(), requests);
        Start(recorder);
        requests.WaitFor(true);
        Assert.True(recorder.Pause());
        Assert.True(recorder.WaitUntilCaptureParked(RecordingTestTimeouts.CaptureThread));
        _ = recorder.Stop();

        Assert.Equal([true, false], requests.All);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void AFailedRecordingLeavesNoRequest(int failingFrame)
    {
        var requests = new Requests();
        using var recorder = NewRecorder(new Sink { FailingFrame = failingFrame }, requests);
        Start(recorder);
        Assert.True(SpinWait.SpinUntil(() => !recorder.IsRecording, RecordingTestTimeouts.CaptureThread));

        Assert.Equal([true, false], requests.All);
    }

    [Fact]
    public void ARecordingWithoutAnyFrameNeverAsks()
    {
        var requests = new Requests();
        using var recorder = new RegionRecorder(NewGrabber(), _ => throw new IOException("no encoder"), NullLogger.Instance)
        {
            RequestAwake = requests.Add,
        };
        Start(recorder);
        Assert.True(SpinWait.SpinUntil(() => !recorder.IsRecording, RecordingTestTimeouts.CaptureThread));

        Assert.Empty(requests.All);
    }

    [Fact]
    public void DisposingARunningRecorderLeavesNoRequest()
    {
        var requests = new Requests();
        var recorder = NewRecorder(new Sink(), requests);
        Start(recorder);
        requests.WaitFor(true);

        recorder.Dispose();

        requests.WaitFor(true, false);
    }

    [Fact]
    public void TheRealRequestReachesWindowsAndIsGivenBack()
    {
        const uint both = NativeMethods.ES_SYSTEM_REQUIRED | NativeMethods.ES_DISPLAY_REQUIRED;
        uint during = 0, after = both;
        var thread = new Thread(() =>
        {
            using var recorder = new RegionRecorder(NewGrabber(), _ => new Sink(), NullLogger.Instance);
            recorder.RequestAwake(true);
            // Setting a state returns the previous one, which is the only way to read it.
            during = NativeMethods.SetThreadExecutionState(
                NativeMethods.ES_CONTINUOUS | NativeMethods.ES_SYSTEM_REQUIRED | NativeMethods.ES_DISPLAY_REQUIRED);
            recorder.RequestAwake(false);
            after = NativeMethods.SetThreadExecutionState(NativeMethods.ES_CONTINUOUS);
        });
        thread.Start();
        thread.Join();

        Assert.Equal(both, during & both);
        Assert.Equal(0u, after & both);
    }

    private static void Start(RegionRecorder recorder) =>
        recorder.Start(new RectD(0, 0, 64, 48), "unused.mp4", new RecordingSettings { FrameRate = RecordingFrameRate.Fps30 });

    private static RegionFrameGrabber NewGrabber() =>
        new(new ScreenCaptureEngine(NullLogger<ScreenCaptureEngine>.Instance), includeCursor: false) { CaptureFrameForTest = _ => { } };

    private static RegionRecorder NewRecorder(Sink sink, Requests requests) =>
        new(NewGrabber(), _ => sink, NullLogger.Instance) { RequestAwake = requests.Add };

    private sealed class Requests
    {
        private readonly List<(bool Awake, int Thread)> _requests = [];

        internal bool[] All { get { lock (_requests) return [.. _requests.Select(request => request.Awake)]; } }

        internal int[] Threads { get { lock (_requests) return [.. _requests.Select(request => request.Thread)]; } }

        internal void Add(bool awake)
        {
            lock (_requests) _requests.Add((awake, Environment.CurrentManagedThreadId));
        }

        internal void WaitFor(params bool[] expected) =>
            Assert.True(SpinWait.SpinUntil(() => All.SequenceEqual(expected), RecordingTestTimeouts.CaptureThread),
                string.Join(", ", All));
    }

    private sealed class Sink : IVideoEncoder
    {
        private int _frames;

        internal int FailingFrame { get; init; } = int.MaxValue;

        public int Width => 64;

        public int Height => 48;

        public void WriteFrame(in EncoderFrame frame)
        {
            if (++_frames >= FailingFrame) throw new IOException("synthetic encoder failure");
        }

        public void Complete()
        {
        }

        public void Dispose()
        {
        }
    }
}
