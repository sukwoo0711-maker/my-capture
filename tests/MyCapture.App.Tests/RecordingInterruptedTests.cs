using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Recording;
using MyCapture.Core.Localization;
using MyCapture.Core.Primitives;
using MyCapture.Core.Queue;
using MyCapture.Core.Recording;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;
using MyCapture.Platform.Imaging;
using MyCapture.Platform.Recording;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// A recording cannot be made again, so one that fails after its first frame keeps the part before
/// the failure: it reaches the library once and the editor says that the rest is missing.
/// </summary>
public sealed class RecordingInterruptedTests
{
    private static readonly RectD Region = new(0, 0, 64, 48);

    [Fact]
    public void AnEncoderFailureAfterSomeFramesReturnsThePartBeforeIt()
    {
        var sink = new FailingSink(new CountingSink(64, 48), failingFrame: 4);
        using var recorder = new RegionRecorder(SyntheticGrabber(), _ => sink, NullLogger.Instance);

        recorder.Start(Region, "interrupted.mp4", new RecordingSettings { FrameRate = RecordingFrameRate.Fps30 });
        WaitForCaptureEnd(recorder);
        TimeSpan elapsed = recorder.RecordedElapsed;
        RecordingResult result = recorder.Stop();

        Assert.True(result.Interrupted);
        Assert.Equal(3, result.EmittedFrames);
        Assert.True(sink.Completed);
        Assert.True(recorder.HasRecordedFrames);
        // The time of the failed frame is not in the file.
        Assert.InRange(result.DurationMs, sink.LastWrittenMs, sink.LastWrittenMs + 1000d / 30 + 0.001);
        // The clock stopped with the capture instead of counting on until the user noticed.
        Assert.Equal(elapsed, recorder.RecordedElapsed);
        // A second stop still reports that nothing is running.
        Assert.Throws<InvalidOperationException>(() => recorder.Stop());
    }

    [Fact]
    public void AFinalisationFailureStillHandsOverTheRecordedFile()
    {
        var sink = new CountingSink(64, 48) { OnComplete = () => throw new IOException("synthetic disk full") };
        using var recorder = new RegionRecorder(SyntheticGrabber(), _ => sink, NullLogger.Instance);

        recorder.Start(Region, "unfinished.mp4", new RecordingSettings { FrameRate = RecordingFrameRate.Fps30 });
        Assert.True(SpinWait.SpinUntil(() => sink.Count >= 3, RecordingTestTimeouts.CaptureThread));
        RecordingResult result = recorder.Stop();

        // The library decodes the file before it publishes it, so the recorder does not decide.
        Assert.True(result.Interrupted);
        Assert.Equal(sink.Count, result.EmittedFrames);
    }

    [Fact]
    public void AFailureBeforeTheFirstFrameIsStillAFailedRecording()
    {
        var sink = new FailingSink(new CountingSink(64, 48), failingFrame: 1);
        using var recorder = new RegionRecorder(SyntheticGrabber(), _ => sink, NullLogger.Instance);

        recorder.Start(Region, "failed.mp4", new RecordingSettings { FrameRate = RecordingFrameRate.Fps30 });
        WaitForCaptureEnd(recorder);

        Assert.IsType<IOException>(Assert.Throws<InvalidOperationException>(() => recorder.Stop()).InnerException);
        Assert.False(recorder.HasRecordedFrames);
    }

    [Theory]
    [InlineData("encoder")]
    [InlineData("capture")]
    public async Task AFailureMidwayAddsTheRecordedPartToTheLibraryOnce(string fault)
    {
        string root = OwnedTestDirectory.Create("mc-recording-interrupted-");
        try
        {
            AppPaths paths = AppPaths.CreateForRoot(root);
            var queue = new CaptureQueue(paths, new QueueSettings(), NullLogger<CaptureQueue>.Instance);
            queue.Load();
            var removed = new List<string>();
            var library = new VideoLibraryService(queue, paths, NullLogger<VideoLibraryService>.Instance,
                recoverableRemovalForTest: path => { removed.Add(path); File.Delete(path); });
            VideoCaptureWriteSession session = library.BeginCapture(expectedFrameRate: 15);
            int grabbed = 0;
            using var recorder = new RegionRecorder(
                SyntheticGrabber(() =>
                {
                    if (fault == "capture" && ++grabbed == 9) throw new InvalidOperationException("synthetic capture failure");
                }),
                options => fault == "encoder"
                    ? new FailingSink(new MediaFoundationVideoEncoder(options, NullLogger.Instance), failingFrame: 9)
                    : new MediaFoundationVideoEncoder(options, NullLogger.Instance),
                NullLogger.Instance);

            recorder.Start(new RectD(0, 0, 160, 90), session.StagingOutputPath,
                new RecordingSettings { FrameRate = RecordingFrameRate.Fps15 });
            WaitForCaptureEnd(recorder);
            RecordingResult result = recorder.Stop();
            Assert.True(result.Interrupted);
            Assert.Equal(8, result.EmittedFrames);

            VideoLibraryItem item = await library.CompleteCaptureAsync(session, result);
            session.Dispose();

            Assert.True(item.Recording.Interrupted);
            Assert.Equal(item.Record.Id, Assert.Single(queue.Records).Id);
            Assert.Equal(8, item.Record.FrameCount);
            Assert.InRange(item.Record.DurationMs, 1, result.DurationMs + 250);
            Assert.True(File.Exists(library.SourcePath(item.Record)));
            Assert.DoesNotContain(removed, path => path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase));
            // Opened again from the library it is an ordinary clip.
            Assert.False(library.Load(item.Record).Recording.Interrupted);
        }
        finally
        {
            OwnedTestDirectory.Delete(root);
        }
    }

    /// <summary>
    /// A finished recording whose picture cannot be made is in the library at once with a placeholder. It was
    /// reported as not saved, and stayed out of the library until the next start, although its file was there.
    /// </summary>
    [Fact]
    public async Task ARecordingWhoseThumbnailCannotBeMadeIsSaved()
    {
        string root = OwnedTestDirectory.Create("mc-recording-thumbnail-");
        try
        {
            AppPaths paths = AppPaths.CreateForRoot(root);
            var queue = new CaptureQueue(paths, new QueueSettings(), NullLogger<CaptureQueue>.Instance);
            queue.Load();
            var library = new VideoLibraryService(queue, paths, NullLogger<VideoLibraryService>.Instance,
                recoverableRemovalForTest: File.Delete);
            VideoCaptureWriteSession session = library.BeginCapture(expectedFrameRate: 10);
            FrameIndexClip.Encode(session.StagingOutputPath, 320, 180, 10, FrameIndexClip.Constant(10, 10));
            // The check of the finished file passes; the decoder that makes the picture then gets nothing.
            library.CaptureCompletionProbeForTest = (path, _) =>
            {
                File.WriteAllBytes(path, File.ReadAllBytes(path)[..64]);
                return new VideoMediaInfo(320, 180, 1_000);
            };

            VideoLibraryItem item = await library.CompleteCaptureAsync(session,
                new RecordingResult(session.StagingOutputPath, 1_000, 10, 10, 320, 180));
            session.Dispose();

            Assert.Equal(item.Record.Id, Assert.Single(queue.Records).Id);
            Assert.False(library.IsBusy(item.Record.Id));
            Assert.True(File.Exists(library.SourcePath(item.Record)));
            var placeholder = ImageCodec.TryLoad(queue.GetFilePath(item.Record, CaptureFileNames.Thumbnail));
            Assert.NotNull(placeholder);
            Assert.Equal(320.0 / 180, (double)placeholder.PixelWidth / placeholder.PixelHeight, 1);
        }
        finally
        {
            OwnedTestDirectory.Delete(root);
        }
    }

    [Fact]
    public void ARecordingAcrossADisplayEdgeKnowsThatTheCompatibleCaptureTookOver() => StaTestHost.Run(() =>
    {
        RectD primary = MonitorEnumerator.GetPrimary().Bounds;
        var sink = new CountingSink(64, 48);
        using var recorder = new RegionRecorder(
            new RegionFrameGrabber(NewEngine(), includeCursor: false, backend: RecordingCaptureBackend.WindowsGraphicsCapture),
            _ => sink, NullLogger.Instance);
        recorder.Start(new RectD(primary.Left - 16, primary.Top + 16, 64, 48), "unused.mp4",
            new RecordingSettings { FrameRate = RecordingFrameRate.Fps15 });
        Assert.True(SpinWait.SpinUntil(() => sink.Count >= 2, RecordingTestTimeouts.CaptureThread));
        Assert.True(recorder.Stop().CaptureFellBack);
    });

    /// <summary>Frames that went missing after Windows.Graphics.Capture gave way to GDI say why.</summary>
    [Theory]
    [InlineData(15, false, "끊긴 프레임 15 (50.0%)")]
    [InlineData(15, true, "끊긴 프레임 15 (50.0%) · 호환 모드로 바뀌어 녹화됨")]
    [InlineData(30, true, "끊긴 프레임 없음")]
    public void DroppedFramesNameTheCompatibleCaptureThatTookOver(int frames, bool fellBack, string expected) => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        string root = OwnedTestDirectory.Create("mc-recording-fallback-");
        try
        {
            string clip = Path.Combine(root, "clip.mp4");
            File.WriteAllBytes(clip, [0, 1, 2, 3]);
            var recording = new RecordingResult(clip, 1_000, 30, frames, 320, 180) { CaptureFellBack = fellBack };
            var editor = new VideoEditorWindow(recording, AppPaths.CreateForRoot(root), NullLoggerFactory.Instance,
                VideoEditDocument.CreateFor(320, 180, 1_000));
            try
            {
                Assert.Equal(expected, typeof(VideoEditorWindow)
                    .GetMethod("RecordingHealth", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, null));
            }
            finally { editor.Close(); }
        }
        finally
        {
            OwnedTestDirectory.WaitForMediaFilesReleased(root);
            OwnedTestDirectory.Delete(root);
        }
    });

    [Fact]
    public void AGdiCopyThatFailsForAWhileRepeatsTheLastFrameInsteadOfEndingTheRecording()
    {
        int copies = 0;
        var sink = new CountingSink(64, 48);
        using var recorder = new RegionRecorder(
            GdiGrabber(() =>
            {
                // A locked desktop: BitBlt fails until the user unlocks it.
                if (Interlocked.Increment(ref copies) is >= 3 and <= 6) throw new InvalidOperationException("BitBlt failed");
            }),
            _ => sink,
            NullLogger.Instance);

        recorder.Start(Region, "locked.mp4", new RecordingSettings { FrameRate = RecordingFrameRate.Fps30 });
        Assert.True(SpinWait.SpinUntil(() => sink.Count >= 9, RecordingTestTimeouts.CaptureThread));
        RecordingResult result = recorder.Stop();

        Assert.False(result.Interrupted);
        Assert.Equal(sink.Count, result.EmittedFrames);
        // The failed copies kept the picture of the last good one.
        Assert.All(sink.Checksums.Skip(2).Take(4), checksum => Assert.Equal(sink.Checksums[1], checksum));
        Assert.Equal([false, false, true, true, true, true, false, false, false], sink.Repeats.Take(9));
    }

    [Fact]
    public void AGdiCopyThatFailsBeforeTheFirstFrameEndsTheRecordingWithItsReason()
    {
        using var recorder = new RegionRecorder(
            GdiGrabber(() => throw new InvalidOperationException("BitBlt failed")),
            _ => new CountingSink(64, 48),
            NullLogger.Instance);

        recorder.Start(Region, "no-frame.mp4", new RecordingSettings { FrameRate = RecordingFrameRate.Fps30 });
        WaitForCaptureEnd(recorder);

        Assert.Equal("BitBlt failed", Assert.Throws<InvalidOperationException>(() => recorder.Stop()).InnerException!.Message);
    }

    [Fact]
    public void ClosingTheBarAfterTheCaptureDiedKeepsTheRecordedPart() => StaTestHost.Run(() =>
    {
        // The bar notices a dead capture thread on its next timer tick; the application can close
        // it before that. The part that was recorded must survive for startup recovery.
        var sink = new FailingSink(new CountingSink(64, 48), failingFrame: 4);
        var recorder = new RegionRecorder(SyntheticGrabber(), _ => sink, NullLogger.Instance);
        var window = new RecordingControlWindow(
            new RectD(100, 100, 320, 240),
            new RecordingSettings { UseStartDelay = false, FrameRate = RecordingFrameRate.Fps30 },
            () => recorder,
            () => "unused.mp4",
            NullLogger<RecordingControlWindow>.Instance) { ShowActivated = false };
        window.Show();
        typeof(RecordingControlWindow).GetMethod("OnPrimaryClicked", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(window, null);
        WaitForCaptureEnd(recorder);

        window.Close();

        Assert.True(window.FinalizedOnClose);
    });

    [Theory]
    [InlineData("ko-KR", "녹화가 중간에 멈춰 앞부분만 저장했습니다.")]
    [InlineData("en-US", "The recording stopped early, so only the first part was saved.")]
    public void TheNoticeIsWrittenInBothLanguages(string culture, string expected)
    {
        using var language = UiText.UseLanguage(culture);
        Assert.Equal(expected, UiText.Get("RecordingStatus_Interrupted"));
    }

    [Fact]
    public void TheEditorSaysThatOnlyTheFirstPartWasSaved() => StaTestHost.Run(() =>
    {
        // The status is written from a media callback, which has the language of the process.
        string expected = UiText.Get("RecordingStatus_Interrupted");
        string root = OwnedTestDirectory.Create("mc-recording-interrupted-editor-");
        VideoEditorWindow? editor = null;
        try
        {
            string clip = Path.Combine(root, "clip.mp4");
            FrameIndexClip.Encode(clip, 320, 180, 30, FrameIndexClip.Constant(15, 30));
            double durationMs = MediaFoundationVideoFrameReader.ReadContainerDurationMs(clip);
            // The missing end matters more than the frames dropped before it.
            var recording = new RecordingResult(clip, durationMs, 60, 15, 320, 180) { Interrupted = true };
            Assert.True(recording.DroppedFrames > 0);
            editor = new VideoEditorWindow(recording, AppPaths.CreateForRoot(root), NullLoggerFactory.Instance,
                VideoEditDocument.CreateFor(320, 180, durationMs))
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -10000, Top = -10000, Width = 920, Height = 680,
                ShowActivated = false, ShowInTaskbar = false,
            };
            editor.Show();
            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            while (!editor.IsMediaReadyForTest && !editor.HasMediaFailedForTest && DateTime.UtcNow < deadline)
                RangePatternClip.Pump(TimeSpan.FromMilliseconds(20));
            Assert.True(editor.IsMediaReadyForTest);

            var status = (TextBlock)typeof(VideoEditorWindow)
                .GetField("_statusLabel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(editor)!;
            Assert.Equal(expected, status.Text);
            Assert.Equal(expected, status.ToolTip);
            // The colour is on these words alone, so the next status keeps its own.
            Assert.NotEqual(status.Foreground, Assert.IsType<Run>(Assert.Single(status.Inlines)).Foreground);
            status.Text = "다음 상태";
            Assert.Equal(status.Foreground, Assert.IsType<Run>(Assert.Single(status.Inlines)).Foreground);
        }
        finally
        {
            editor?.Close();
            OwnedTestDirectory.WaitForMediaFilesReleased(root);
            OwnedTestDirectory.Delete(root);
        }
    });

    private static void WaitForCaptureEnd(RegionRecorder recorder) =>
        Assert.True(SpinWait.SpinUntil(() => !recorder.IsRecording, RecordingTestTimeouts.CaptureThread));

    private static RegionFrameGrabber SyntheticGrabber(Action? beforeFrame = null)
    {
        byte shade = 0;
        return new RegionFrameGrabber(NewEngine(), includeCursor: false)
        {
            CaptureFrameForTest = buffer =>
            {
                beforeFrame?.Invoke();
                Array.Fill(buffer, shade += 8);
            },
        };
    }

    private static RegionFrameGrabber GdiGrabber(Action beforeCopy) =>
        new(NewEngine(), includeCursor: false, backend: RecordingCaptureBackend.Gdi) { BeforeGdiCopyForTest = beforeCopy };

    private static ScreenCaptureEngine NewEngine() => new(NullLogger<ScreenCaptureEngine>.Instance);

    /// <summary>Accepts every frame and remembers how many there were and what they looked like.</summary>
    private sealed class CountingSink(int width, int height) : IVideoEncoder
    {
        private readonly List<int> _checksums = [];
        private readonly List<bool> _repeats = [];

        public int Width => width;

        public int Height => height;

        internal Action? OnComplete { get; init; }

        internal int Count { get { lock (_checksums) return _checksums.Count; } }

        internal int[] Checksums { get { lock (_checksums) return [.. _checksums]; } }

        internal bool[] Repeats { get { lock (_checksums) return [.. _repeats]; } }

        public void WriteFrame(in EncoderFrame frame)
        {
            var hash = new HashCode();
            hash.AddBytes(frame.Pixels.AsSpan(0, frame.Stride * frame.Height));
            lock (_checksums)
            {
                _checksums.Add(hash.ToHashCode());
                _repeats.Add(frame.RepeatsPrevious);
            }
        }

        public void Complete() => OnComplete?.Invoke();

        public void Dispose()
        {
        }
    }

    /// <summary>Passes frames on until the given one, which fails the way a driver error does.</summary>
    private sealed class FailingSink(IVideoEncoder inner, int failingFrame) : IVideoEncoder
    {
        private int _frames;

        public int Width => inner.Width;

        public int Height => inner.Height;

        internal bool Completed { get; private set; }

        internal double LastWrittenMs { get; private set; }

        public void WriteFrame(in EncoderFrame frame)
        {
            if (++_frames >= failingFrame) throw new IOException("synthetic encoder failure");
            inner.WriteFrame(frame);
            LastWrittenMs = frame.TimestampMs;
        }

        public void Complete()
        {
            inner.Complete();
            Completed = true;
        }

        public void Dispose() => inner.Dispose();
    }
}
