using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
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
/// A recording that a crash or a power failure cuts off keeps everything up to its last moment, and
/// one that cannot be opened at all is kept and reported once instead of staying invisible.
/// </summary>
public sealed class RecordingCrashRecoveryTests : IDisposable
{
    private readonly string _root = OwnedTestDirectory.Create("mc-recording-crash-");
    private readonly AppPaths _paths;

    public RecordingCrashRecoveryTests() => _paths = AppPaths.CreateForRoot(Path.Combine(_root, "data"));

    public void Dispose() => OwnedTestDirectory.Delete(_root);

    [Fact]
    public void AFinishedRecordingOpensAndSeeksAsAnOrdinaryOneDoes()
    {
        string plain = Path.Combine(_root, "plain.mp4");
        string recording = Path.Combine(_root, "recording.mp4");
        // A dropped frame every now and then, as a busy PC leaves it.
        double[] times = [.. FrameIndexClip.Constant(30, 100).Where((_, index) => index % 9 != 5)];
        FrameIndexClip.Encode(plain, 320, 180, 30, times);
        FrameIndexClip.Encode(recording, 320, 180, 30, times, recording: true);

        Assert.Equal(["ftyp", "uuid", "mdat", "moov"], TopLevelBoxes(File.ReadAllBytes(plain)));
        Assert.Equal(["ftyp", "uuid", "mdat", "moov"], TopLevelBoxes(File.ReadAllBytes(recording)));
        using (FileStream expected = File.OpenRead(plain))
        using (FileStream actual = File.OpenRead(recording))
        {
            Assert.Equal(
                Mp4VideoTrackDuration.ReadMilliseconds(expected)!.Value,
                Mp4VideoTrackDuration.ReadMilliseconds(actual)!.Value,
                tolerance: 0.1);
        }

        Assert.Equal(Decode(plain), Decode(recording));
        // Jumping back and forth lands on the same frames.
        using var one = new MediaFoundationVideoFrameReader(plain);
        using var other = new MediaFoundationVideoFrameReader(recording);
        Assert.Equal(one.DurationMs, other.DurationMs, tolerance: 0.1);
        foreach (double time in new[] { 2500.0, 40, 3200, 1100 })
        {
            Assert.Equal(Index(one.ReadFrameAt(time)), Index(other.ReadFrameAt(time)));
            Assert.Equal(one.LastSeekLandingMs, other.LastSeekLandingMs);
        }
    }

    [Fact]
    public void TheRecorderWritesFilesThatSurviveAnInterruption()
    {
        VideoEncoderOptions? used = null;
        var grabber = new RegionFrameGrabber(new ScreenCaptureEngine(NullLogger<ScreenCaptureEngine>.Instance), includeCursor: false)
        {
            CaptureFrameForTest = _ => { },
        };
        using var recorder = new RegionRecorder(grabber, options => { used = options; return new Sink(); }, NullLogger.Instance);

        recorder.Start(new RectD(0, 0, 64, 48), "recording.mp4", new RecordingSettings { FrameRate = RecordingFrameRate.Fps30 });
        Assert.True(SpinWait.SpinUntil(() => recorder.HasRecordedFrames, RecordingTestTimeouts.CaptureThread));
        recorder.Stop();

        Assert.True(used!.SurvivesInterruption);
    }

    [Fact]
    public void ARecordingCutOffByACrashReachesTheLibraryUpToItsLastMoments()
    {
        const int Frames = 90;
        CaptureRecord abandoned = LeaveInterruptedRecording(FrameIndexClip.Constant(30, Frames));

        VideoLibraryService library = Restart(out CaptureQueue queue);

        CaptureRecord recovered = Assert.Single(queue.Records);
        Assert.Equal(abandoned.Id, recovered.Id);
        Assert.Equal((320, 180), (recovered.Width, recovered.Height));
        Assert.Equal(1, library.RecoveredRecordings);
        Assert.Empty(library.UnopenableRecordings);
        Assert.False(library.IsBusy(recovered.Id));
        string source = library.SourcePath(recovered);
        Assert.Equal(["ftyp", "uuid", "mdat", "moov"], TopLevelBoxes(File.ReadAllBytes(source)));
        int[] frames = Decode(source);
        // Only what the encoder had not written yet is missing: less than a second.
        Assert.InRange(frames.Length, Frames - 30, Frames);
        Assert.Equal(Enumerable.Range(0, frames.Length), frames);
        Assert.Equal(frames.Length * 1000.0 / 30, recovered.DurationMs, tolerance: 1);
        // The next start has nothing left to recover or to tell.
        Assert.Equal(0, Restart(out _).RecoveredRecordings);
    }

    [Fact]
    public void AStartThatRecoversARecordingDoesNotWaitForItsOwnThread()
    {
        LeaveInterruptedRecording(FrameIndexClip.Constant(30, 30));
        int recovered = 0;
        Exception? failure = null;
        // The application opens its library within an operation of its UI dispatcher.
        var start = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                recovered = Restart(out _).RecoveredRecordings;
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        {
            IsBackground = true,
        };
        start.SetApartmentState(ApartmentState.STA);
        start.Start();

        Assert.True(start.Join(TimeSpan.FromSeconds(60)), "The start waited for a continuation on its own thread.");
        Assert.Null(failure);
        Assert.Equal(1, recovered);
    }

    [Fact]
    public void ARecordingAnEarlierVersionCouldNotFinishIsKeptAndReportedOnce()
    {
        CaptureRecord abandoned = LeaveInterruptedRecording(FrameIndexClip.Constant(30, 30), recording: false);
        string writing = WritingPath(abandoned);
        byte[] bytes = File.ReadAllBytes(writing);
        int opened = 0;

        VideoLibraryService library = Restart(out CaptureQueue queue, probe: _ => { opened++; throw new InvalidOperationException(); });

        Assert.Empty(queue.Records);
        Assert.Equal(bytes, File.ReadAllBytes(writing));
        Assert.True(library.IsBusy(abandoned.Id));
        // The missing index is plain to see; the decoder does not have to try at every start.
        Assert.Equal(0, opened);
        UnopenableRecording reported = Assert.Single(library.UnopenableRecordings);
        Assert.Equal(Path.GetDirectoryName(writing), reported.Directory);
        Assert.Equal(abandoned.CreatedAt, reported.RecordedAt);
        Assert.Equal(bytes.Length, reported.Bytes);

        library.MarkUnopenableTold(library.UnopenableRecordings);
        library = Restart(out queue);
        Assert.Empty(library.UnopenableRecordings);
        Assert.Empty(queue.Records);
        Assert.Equal(bytes, File.ReadAllBytes(writing));
    }

    [Fact]
    public async Task ARecordingTheDecoderRejectsIsKeptReportedAndStillOpensLater()
    {
        var queue = NewQueue();
        var library = new VideoLibraryService(queue, _paths, NullLogger<VideoLibraryService>.Instance, recoverableRemovalForTest: Refuse);
        VideoCaptureWriteSession session = library.BeginCapture();
        FrameIndexClip.Encode(session.StagingOutputPath, 320, 180, 30, FrameIndexClip.Constant(30, 30), recording: true);
        library.CaptureCompletionProbeForTest = (_, _) =>
            throw new InvalidDataException("The decoded video ends before its container duration.");

        await Assert.ThrowsAsync<InvalidDataException>(() => library.CompleteCaptureAsync(
            session, new RecordingResult(session.StagingOutputPath, 1000, 30, 30, 320, 180)));
        session.Dispose();

        Assert.True(session.IsRetainedForRecovery);
        Assert.True(File.Exists(session.StagingOutputPath));

        // The next start cannot open it either: nothing is thrown away, and the user hears of it.
        VideoLibraryService next = Restart(out CaptureQueue nextQueue, _ => throw new InvalidDataException("rejected"));
        Assert.Empty(nextQueue.Records);
        Assert.Equal(session.Record.CreatedAt, Assert.Single(next.UnopenableRecordings).RecordedAt);
        Assert.True(File.Exists(session.StagingOutputPath));

        // A start on which the decoder works still puts it into the library.
        VideoLibraryService later = Restart(out CaptureQueue laterQueue);
        Assert.Equal(session.Record.Id, Assert.Single(laterQueue.Records).Id);
        Assert.Empty(later.UnopenableRecordings);

        static void Refuse(string path)
        {
            if (path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The recording was removed.");
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARecordingTheEncoderCouldNotIndexStillReachesTheLibrary(bool finalized)
    {
        const int Frames = 60;
        CaptureQueue queue = NewQueue();
        var library = new VideoLibraryService(queue, _paths, NullLogger<VideoLibraryService>.Instance,
            recoverableRemovalForTest: RemoveInFixture);
        VideoCaptureWriteSession session = library.BeginCapture();
        string writing = session.StagingOutputPath;
        // Another program keeps the file from being changed just when the encoder is done with it,
        // or the disk was too full to finish it at all.
        string encoding = finalized ? writing : Path.Combine(_root, "encoding.mp4");
        FrameIndexClip.Encode(encoding, 320, 180, 30, FrameIndexClip.Constant(30, Frames), recording: true, beforeComplete: () =>
        {
            if (finalized) File.SetAttributes(writing, FileAttributes.ReadOnly);
            else File.WriteAllBytes(writing, Snapshot(encoding));
        });
        Assert.Contains("moof", TopLevelBoxes(File.ReadAllBytes(writing)));
        File.SetAttributes(writing, FileAttributes.Normal);

        VideoLibraryItem item = await library.CompleteCaptureAsync(
            session, new RecordingResult(writing, 2000, 30, Frames, 320, 180));

        AssertWholeUpTo(library.SourcePath(item.Record), item.Record, finalized ? Frames : Frames - 30, Frames);
    }

    [Fact]
    public async Task AFinishedRecordingThatNobodyMayChangeIsSavedWithItsFragments()
    {
        const int Frames = 60;
        CaptureQueue queue = NewQueue();
        var library = new VideoLibraryService(queue, _paths, NullLogger<VideoLibraryService>.Instance,
            recoverableRemovalForTest: RemoveInFixture);
        VideoCaptureWriteSession session = library.BeginCapture();
        string writing = session.StagingOutputPath;
        FrameIndexClip.Encode(writing, 320, 180, 30, FrameIndexClip.Constant(30, Frames), recording: true,
            beforeComplete: () => File.SetAttributes(writing, FileAttributes.ReadOnly));

        VideoLibraryItem item = await library.CompleteCaptureAsync(
            session, new RecordingResult(writing, 2000, 30, Frames, 320, 180));

        string source = library.SourcePath(item.Record);
        File.SetAttributes(source, FileAttributes.Normal);
        Assert.Contains("moof", TopLevelBoxes(File.ReadAllBytes(source)));
        Assert.Equal(Enumerable.Range(0, Frames), Decode(source));
        Assert.Equal(2000, item.Record.DurationMs, tolerance: 1);
    }

    [Fact]
    public async Task AnUnfinishedRecordingThatNobodyMayChangeYetWaitsForTheNextStart()
    {
        const int Frames = 60;
        CaptureQueue queue = NewQueue();
        var library = new VideoLibraryService(queue, _paths, NullLogger<VideoLibraryService>.Instance,
            recoverableRemovalForTest: RemoveInFixture);
        VideoCaptureWriteSession session = library.BeginCapture();
        string writing = session.StagingOutputPath;
        string encoding = Path.Combine(_root, "encoding.mp4");
        FrameIndexClip.Encode(encoding, 320, 180, 30, FrameIndexClip.Constant(30, Frames), recording: true,
            beforeComplete: () => File.WriteAllBytes(writing, Snapshot(encoding)));
        File.SetAttributes(writing, FileAttributes.ReadOnly);

        // Without an index Media Foundation cannot tell how long it is.
        await Assert.ThrowsAsync<InvalidDataException>(() => library.CompleteCaptureAsync(
            session, new RecordingResult(writing, 2000, 30, Frames, 320, 180)));
        session.Dispose();

        Assert.True(session.IsRetainedForRecovery);
        Assert.Empty(queue.Records);
        File.SetAttributes(writing, FileAttributes.Normal);
        VideoLibraryService next = Restart(out queue);
        CaptureRecord recovered = Assert.Single(queue.Records);
        Assert.Equal(1, next.RecoveredRecordings);
        AssertWholeUpTo(next.SourcePath(recovered), recovered, Frames - 30, Frames);
    }

    /// <summary>An ordinary MP4 whose frames run from the first one on without a gap.</summary>
    private static void AssertWholeUpTo(string source, CaptureRecord record, int least, int most)
    {
        Assert.Equal(["ftyp", "uuid", "mdat", "moov"], TopLevelBoxes(File.ReadAllBytes(source)));
        int[] frames = Decode(source);
        Assert.InRange(frames.Length, least, most);
        Assert.Equal(Enumerable.Range(0, frames.Length), frames);
        Assert.Equal(frames.Length * 1000.0 / 30, record.DurationMs, tolerance: 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARecordingThatStoppedBeforeItsFirstFramesLeavesNothingBehind(bool restarted)
    {
        var queue = NewQueue();
        var library = new VideoLibraryService(queue, _paths, NullLogger<VideoLibraryService>.Instance,
            recoverableRemovalForTest: RemoveInFixture);
        VideoCaptureWriteSession session = library.BeginCapture();
        // Everything the encoder writes in front of its first fragment.
        string complete = Path.Combine(_root, "complete.mp4");
        byte[]? started = null;
        FrameIndexClip.Encode(complete, 320, 180, 30, FrameIndexClip.Constant(30, 40), recording: true,
            beforeComplete: () => started = Snapshot(complete));
        File.WriteAllBytes(session.StagingOutputPath, started!.AsSpan(0, Find(started!, "moof")).ToArray());

        if (restarted)
        {
            VideoLibraryService next = Restart(out queue);
            Assert.Empty(next.UnopenableRecordings);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => library.CompleteCaptureAsync(session,
                new RecordingResult(session.StagingOutputPath, 100, 30, 2, 320, 180) { Interrupted = true }));
            session.Dispose();
            Assert.False(session.IsRetainedForRecovery);
        }

        Assert.Empty(queue.Records);
        Assert.False(Directory.Exists(Path.GetDirectoryName(session.StagingOutputPath)));
    }

    [Theory]
    [InlineData("ko-KR", "close")]
    [InlineData("en-US", "close")]
    [InlineData("ko-KR", "delete")]
    [InlineData("ko-KR", "exit")]
    public void TheNoticeNamesTheRecordingAndIsShownOnce(string language, string answer) => StaTestHost.Run(() =>
    {
        using IDisposable scope = UiText.UseLanguage(language);
        CaptureRecord abandoned = LeaveInterruptedRecording(FrameIndexClip.Constant(30, 30), recording: false);
        string folder = Path.GetDirectoryName(WritingPath(abandoned))!;
        VideoLibraryService library = Restart(out _);
        long bytes = Assert.Single(library.UnopenableRecordings).Bytes;
        var opened = new List<string>();
        var removed = new List<string>();
        Action<string> previousOpen = ThemedDialog.OpenFolder;
        bool exiting = false, busy = true;
        ThemedDialog? shown = null;
        try
        {
            ThemedDialog.OpenFolder = opened.Add;
            Task<ThemedDialog?> offer = UnopenableRecordingNotice.OfferAsync(
                library, () => Task.CompletedTask, () => exiting, () => busy, dialog => { shown = dialog; Show(dialog); },
                folders => { removed.AddRange(folders); return Task.CompletedTask; },
                waitForChange: () => { Assert.Null(shown); busy = false; return Task.CompletedTask; });
            PumpUntil(() => offer.IsCompleted);
            Assert.Same(shown, offer.GetAwaiter().GetResult());

            string text = string.Join("\n", Panel(shown!).Children.OfType<TextBlock>().Select(block => KoreanWordWrap.Strip(block.Text)));
            Assert.Contains(UiText.Format("RecordingUnopenable_Title", 1), text, StringComparison.Ordinal);
            Assert.Contains(abandoned.CreatedAt.ToLocalTime().ToString(UiText.Get("EditRecovery_TimeFormat"), UiText.Culture)
                + " · " + VideoExportDialog.FormatSize(bytes), text, StringComparison.Ordinal);
            Button[] buttons = [.. Panel(shown!).Children.OfType<WrapPanel>().Single().Children.OfType<Button>()];
            Assert.Equal([UiText.Get("Storage_OpenFolder"), UiText.Get("LibrarySelection_Delete"), UiText.Get("Dialog.Close")],
                buttons.Select(SurfaceShortcutHintTests.PrimaryCaption));
            Assert.True(buttons[2].IsDefault && buttons[2].IsCancel);

            // Looking at the file leaves the question on screen.
            Click(buttons[0]);
            Assert.Equal([folder], opened);
            Assert.True(shown!.IsVisible);

            if (answer == "exit")
            {
                exiting = true;
                shown.Close();
            }
            else
            {
                Click(buttons[answer == "delete" ? 1 : 2]);
            }

            Assert.False(shown.IsVisible);
            Assert.Equal(answer == "delete" ? [folder] : [], removed);
        }
        finally
        {
            shown?.Close();
            ThemedDialog.OpenFolder = previousOpen;
        }

        // An exit does not answer the notice, so the next start shows it again.
        string marker = Path.Combine(folder, ".video-unopenable-told");
        if (answer != "exit") PumpUntil(() => File.Exists(marker));
        Assert.Equal(answer == "exit" ? 1 : 0, Restart(out _).UnopenableRecordings.Count);
    });

    [Fact]
    public async Task RemovedRecordingsGoToTheRecycleBinAndAreDeletedForGoodOnlyWhenTheUserAgrees()
    {
        string[] folders = [.. Enumerable.Range(0, 3).Select(index => Path.Combine(_root, "recording" + index))];
        foreach (string folder in folders)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "recording.mp4"), "pixels");
        }

        var trash = new Trash(Path.Combine(_root, "trash")) { Unavailable = { folders[1] } };
        var asked = new List<int>();
        Assert.False(await RecordingRemoval.RemoveAsync(folders[..2], trash, count => { asked.Add(count); return false; }));
        Assert.Equal([1], asked);
        Assert.False(Directory.Exists(folders[0]));
        Assert.True(Directory.Exists(folders[1]));

        Assert.True(await RecordingRemoval.RemoveAsync([folders[1]], trash, _ => true));
        Assert.False(Directory.Exists(folders[1]));
        Assert.Equal([folders[0]], trash.Moved);

        trash.InUse.Add(folders[2]);
        await Assert.ThrowsAsync<IOException>(() => RecordingRemoval.RemoveAsync([folders[2]], trash, _ => throw new InvalidOperationException()));
        Assert.True(Directory.Exists(folders[2]));
    }

    /// <summary>
    /// What a killed process leaves: the pending record and the file exactly as it was on disk while
    /// the encoder still had it open.
    /// </summary>
    private CaptureRecord LeaveInterruptedRecording(IReadOnlyList<double> times, bool recording = true)
    {
        var library = new VideoLibraryService(NewQueue(), _paths, NullLogger<VideoLibraryService>.Instance);
        VideoCaptureWriteSession session = library.BeginCapture();
        string encoding = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".mp4");
        byte[]? left = null;
        FrameIndexClip.Encode(encoding, 320, 180, 30, times, recording, beforeComplete: () => left = Snapshot(encoding));
        File.WriteAllBytes(session.StagingOutputPath, left!);
        return session.Record;
    }

    /// <summary>Reads the file while the encoder writes it, once at least one part of it is there.</summary>
    private static byte[] Snapshot(string path)
    {
        byte[] bytes = [];
        // The encoder works on its own threads; wait until it has caught up with the frames.
        Assert.True(SpinWait.SpinUntil(() =>
        {
            int before = bytes.Length;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            Thread.Sleep(200);
            return bytes.Length > 1000 && bytes.Length == before;
        }, TimeSpan.FromSeconds(20)), "The encoder wrote nothing.");
        Assert.DoesNotContain("moov", TopLevelBoxes(bytes).SkipWhile(type => type != "mdat"));
        return bytes;
    }

    private void RemoveInFixture(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path);
        else File.Delete(path);
    }

    private VideoLibraryService Restart(out CaptureQueue queue, Func<string, VideoMediaInfo>? probe = null)
    {
        queue = NewQueue();
        return new VideoLibraryService(queue, _paths, NullLogger<VideoLibraryService>.Instance, probe, RemoveInFixture);
    }

    private CaptureQueue NewQueue()
    {
        var queue = new CaptureQueue(_paths, new QueueSettings { MaxItems = 20 }, NullLogger<CaptureQueue>.Instance);
        queue.Load();
        return queue;
    }

    private string WritingPath(CaptureRecord record) =>
        Path.Combine(_paths.CapturesRoot, record.RelativeDirectory, CaptureFileNames.VideoWriting);

    private static int[] Decode(string path)
    {
        using var reader = new MediaFoundationVideoFrameReader(path);
        var frames = new List<int>();
        for (double time = 0; time < reader.DurationMs - 1; time += 1000.0 / 30)
        {
            frames.Add(Index(reader.ReadFrameAt(time + 1)));
        }

        return [.. frames];
    }

    private static int Index(DecodedVideoFrame frame) => FrameIndexClip.Read(frame.Pixels, frame.Width, frame.Height, frame.Stride);

    internal static List<string> TopLevelBoxes(byte[] file)
    {
        var types = new List<string>();
        for (long at = 0; at + 8 <= file.Length;)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan((int)at));
            if (size == 1) size = BinaryPrimitives.ReadInt64BigEndian(file.AsSpan((int)at + 8));
            types.Add(Encoding.ASCII.GetString(file, (int)at + 4, 4));
            if (size < 8) break;
            at += size;
        }

        return types;
    }

    private static int Find(byte[] file, string type) => file.AsSpan().IndexOf(Encoding.ASCII.GetBytes(type)) - 4;

    private static StackPanel Panel(ThemedDialog dialog) => (StackPanel)((ScrollViewer)dialog.Content).Content;

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Show(Window dialog)
    {
        Ocr410Fixture.LoadTheme(dialog);
        FluidMotion.SetWindowEntrance(dialog, false);
        dialog.WindowStartupLocation = WindowStartupLocation.Manual;
        dialog.Left = dialog.Top = -10000;
        dialog.ShowActivated = dialog.ShowInTaskbar = false;
        dialog.Show();
        dialog.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(dialog.UpdateLayout));
    }

    private static void PumpUntil(Func<bool> condition)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10), "The notice flow did not get there.");
            Ocr410Fixture.Pump();
        }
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

    private sealed class Trash(string root) : IRecoverableTrash
    {
        public List<string> Moved { get; } = [];

        public HashSet<string> Unavailable { get; } = [];

        public HashSet<string> InUse { get; } = [];

        public string GetIdentity(string path) => path;

        public RecycledPathReceipt RecycleDirectory(string path)
        {
            if (Unavailable.Contains(path)) throw new RecycleBinUnavailableException();
            if (InUse.Contains(path)) throw new IOException("in use");
            Directory.CreateDirectory(root);
            string target = Path.Combine(root, Moved.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Directory.Move(path, target);
            Moved.Add(path);
            return new(path, target, path, "fixture", true);
        }

        public void RestoreDirectory(RecycledPathReceipt receipt) => throw new NotSupportedException();

        public RecycledPathReceipt? FindRecycledDirectory(string originalPath, string identity) => null;
    }
}
