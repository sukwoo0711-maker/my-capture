using System.Buffers.Binary;
using System.IO;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Recording;
using MyCapture.App.Threading;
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
/// A recording with sound that breaks off keeps its picture up to the last moment and the sound that
/// belongs to it. The sound reaches the file a little after the picture, so it may end earlier.
/// </summary>
public sealed class RecordingInterruptedAudioTests : IDisposable
{
    private const int Fps = 30, Width = 320, Height = 180, Stride = Width * 4;
    // The longest difference a completed recording may show at its end: one AAC frame.
    private const double CodecFrameMs = 1_024d / 48;

    private readonly string _root = OwnedTestDirectory.Create("mc-recording-sound-crash-");
    private readonly AppPaths _paths;

    public RecordingInterruptedAudioTests() => _paths = AppPaths.CreateForRoot(Path.Combine(_root, "data"));

    public void Dispose() => OwnedTestDirectory.Delete(_root);

    [Theory]
    [InlineData(0)]
    [InlineData(8_000)]
    public void AFinishedRecordingSoundsAsAnOrdinaryOneDoes(short level)
    {
        string plain = Path.Combine(_root, "plain.mp4"), recording = Path.Combine(_root, "recording.mp4");
        Encode(plain, 60, level, trailMs: 40, recording: false);
        Encode(recording, 60, level, trailMs: 40, recording: true);

        Assert.Equal(MediaFoundationVideoFrameReader.ReadSourceInfo(plain).DurationMs,
            MediaFoundationVideoFrameReader.ReadSourceInfo(recording).DurationMs, tolerance: 0.1);
        Assert.Equal(MediaFoundationAudioReader.ReadSourceInfo(plain), MediaFoundationAudioReader.ReadSourceInfo(recording));
        (short[] expected, double expectedEnd) = Listen(plain);
        (short[] actual, double actualEnd) = Listen(recording);
        Assert.Equal(expectedEnd, actualEnd, tolerance: 0.1);
        Assert.Equal(expected, actual);
        new RecordingAudioExpectation(true, 48_000, 2).Validate(recording, 2_000);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8_000)]
    public async Task ACrashKeepsThePictureWhenItsSoundEndsEarlier(short level)
    {
        const int Frames = 90;
        var library = new VideoLibraryService(NewQueue(), _paths, NullLogger<VideoLibraryService>.Instance);
        VideoCaptureWriteSession session = library.BeginCapture();
        string encoding = Path.Combine(_root, "encoding.mp4");
        byte[]? left = null;
        Encode(encoding, Frames, level, trailMs: 400, recording: true, beforeComplete: () => left = Snapshot(encoding));
        // The encoder ends its fragments within a few milliseconds of each other, sometimes with the sound last.
        EndSoundEarlier(left!, codecFrames: 12);
        File.WriteAllBytes(session.StagingOutputPath, left!);

        CaptureQueue queue = NewQueue();
        library = new VideoLibraryService(queue, _paths, NullLogger<VideoLibraryService>.Instance,
            recoverableRemovalForTest: RemoveInFixture);

        Assert.Empty(library.UnopenableRecordings);
        CaptureRecord recovered = Assert.Single(queue.Records);
        Assert.Equal(session.Record.Id, recovered.Id);
        Assert.True(recovered.ExpectedAudio);
        Assert.False(library.IsBusy(recovered.Id));
        string source = library.SourcePath(recovered);
        Assert.InRange(recovered.DurationMs, Frames * 1000d / Fps - 1_000, Frames * 1000d / Fps);
        double soundEnd = Listen(source).EndMs;
        // Earlier than the check for a completed recording allows, and still nearly all of it.
        Assert.Throws<RecordingAudioPreservationException>(() =>
            new RecordingAudioExpectation(true, 48_000, 2).Validate(source, recovered.DurationMs));
        Assert.InRange(soundEnd, recovered.DurationMs - 1_000, recovered.DurationMs - CodecFrameMs - 1);

        // Every later file made from it has sound to the end again: silence where none was left.
        string export = Path.Combine(_root, "export.mp4");
        await StaThreadTask.RunAsync(() => TrimReencoder.Reencode(source, export, 0, recovered.DurationMs,
            library.Load(recovered).Recording,
            options => new MediaFoundationVideoEncoder(options with { AllowHardwareEncoder = false }, NullLogger.Instance),
            NullLogger.Instance, renderOptions: new() { PreferHardwareDecode = false }));
        Assert.InRange(Listen(export).EndMs, recovered.DurationMs - CodecFrameMs, recovered.DurationMs + 1000d / Fps + CodecFrameMs);
    }

    [Fact]
    public async Task ARecordingThatFailsMidwayKeepsItsSound()
    {
        CaptureQueue queue = NewQueue();
        var library = new VideoLibraryService(queue, _paths, NullLogger<VideoLibraryService>.Instance,
            recoverableRemovalForTest: RemoveInFixture);
        VideoCaptureWriteSession session = library.BeginCapture(expectedFrameRate: Fps);
        byte shade = 0;
        var grabber = new RegionFrameGrabber(new ScreenCaptureEngine(NullLogger<ScreenCaptureEngine>.Instance), includeCursor: false)
        {
            CaptureFrameForTest = buffer => Array.Fill(buffer, shade += 8),
        };
        using var recorder = new RegionRecorder(grabber,
            options => new FailingEncoder(new MediaFoundationVideoEncoder(options, NullLogger.Instance), failingFrame: 20),
            NullLogger.Instance, audioSourceFactory: () => new QuietSource());

        recorder.Start(new RectD(0, 0, 160, 90), session.StagingOutputPath,
            new RecordingSettings { FrameRate = RecordingFrameRate.Fps30, RecordSystemAudio = true });
        Assert.True(SpinWait.SpinUntil(() => !recorder.IsRecording, RecordingTestTimeouts.CaptureThread));
        RecordingResult result = recorder.Stop();
        Assert.True(result.Interrupted);
        Assert.Equal(19, result.EmittedFrames);
        // The file says what is left of the sound, not the recorder that failed.
        Assert.Null(result.ExpectedAudio);
        Assert.Equal(0, recorder.AudioDiagnostics.SourceThreadsStillRunning);

        VideoLibraryItem item = await library.CompleteCaptureAsync(session, result);
        session.Dispose();

        Assert.True(item.Recording.Interrupted);
        Assert.True(Assert.Single(queue.Records).ExpectedAudio);
        Assert.InRange(Listen(library.SourcePath(item.Record)).EndMs, item.Record.DurationMs - 1_000, item.Record.DurationMs + 100);
    }

    private static void Encode(string path, int frames, short level, int trailMs, bool recording, Action? beforeComplete = null)
    {
        var options = new VideoEncoderOptions(path, Width, Height, Fps, VideoEncoderOptions.DeriveBitrate(Width, Height, Fps))
        {
            AllowHardwareEncoder = false,
            Audio = new AudioEncoderOptions(),
            SurvivesInterruption = recording,
        };
        using var encoder = new MediaFoundationVideoEncoder(options, NullLogger.Instance);
        Assert.Equal(AudioEncoderState.Available, encoder.AudioState);
        byte[] pixels = new byte[Stride * Height];
        long written = 0;
        for (int index = 0; index < frames; index++)
        {
            // Enough changing detail for the encoder to fill its fragments as a real screen does.
            new Random(index).NextBytes(pixels.AsSpan(0, Stride * 40));
            encoder.WriteFrame(new(pixels, Width, Height, Stride, index * 1000d / Fps));
            WriteThrough((long)((index * 1000d / Fps - trailMs) * 48));
        }

        beforeComplete?.Invoke();
        WriteThrough(frames * 48_000L / Fps);
        encoder.Complete();

        void WriteThrough(long end)
        {
            for (; written < end; written += 480)
            {
                short[] samples = new short[960];
                for (int i = 0; i < samples.Length; i++) samples[i] = (short)(level * Math.Sin((written + (i / 2)) * 0.05));
                encoder.WriteAudio(new RecordingAudioBlock(written, samples));
            }
        }
    }

    /// <summary>Reads the file as a killed process leaves it, once the encoder has caught up.</summary>
    internal static byte[] Snapshot(string path)
    {
        byte[] bytes = [];
        int unchanged = 0;
        Assert.True(SpinWait.SpinUntil(() =>
        {
            int before = bytes.Length;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            Thread.Sleep(200);
            // One quiet moment is not the end: on a busy PC the encoder can pause for longer than that.
            unchanged = bytes.Length > 1000 && bytes.Length == before ? unchanged + 1 : 0;
            return unchanged == 5;
        }, TimeSpan.FromSeconds(20)), "The encoder wrote nothing.");
        return bytes;
    }

    /// <summary>Takes the last <paramref name="codecFrames"/> of the sound out of the last whole fragment.</summary>
    private static void EndSoundEarlier(byte[] file, uint codecFrames)
    {
        int last = -1;
        for (int at = 0, moof = -1; at + 8 <= file.Length; at += checked((int)Read(at)))
        {
            if (Type(at) == "moof") moof = at;
            else if (Type(at) == "mdat" && moof >= 0 && at + Read(at) <= file.Length) last = moof;
        }

        Assert.True(last >= 0, "The encoder wrote no whole fragment.");
        int sounds = 0;
        for (int track = last + 8; track < last + Read(last); track += (int)Read(track))
        {
            if (Type(track) != "traf") continue;
            bool sound = false;
            for (int box = track + 8; box < track + Read(track); box += (int)Read(box))
            {
                // A box is its size, its name, its flags and then the track number or the number of samples.
                if (Type(box) == "tfhd") sound = Read(box + 12) == 2;
                if (Type(box) != "trun" || !sound) continue;
                uint samples = Read(box + 12);
                Assert.True(samples > codecFrames, $"The last fragment has only {samples} codec frames of sound.");
                BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(box + 12), samples - codecFrames);
                sounds++;
            }
        }

        Assert.Equal(1, sounds);

        uint Read(int at) => BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(at));
        string Type(int at) => Encoding.ASCII.GetString(file, at + 4, 4);
    }

    private static (short[] Samples, double EndMs) Listen(string path)
    {
        using var reader = new MediaFoundationAudioReader(path);
        var samples = new List<short>();
        long end = 0;
        while (reader.ReadNext() is { } block)
        {
            samples.AddRange(block.Samples);
            end = block.EndTimestamp100ns;
        }

        return ([.. samples], end / 10_000d);
    }

    private CaptureQueue NewQueue()
    {
        var queue = new CaptureQueue(_paths, new QueueSettings { MaxItems = 20 }, NullLogger<CaptureQueue>.Instance);
        queue.Load();
        return queue;
    }

    private static void RemoveInFixture(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path);
        else File.Delete(path);
    }

    /// <summary>A sound device on which nothing plays: the recorder writes silence.</summary>
    private sealed class QuietSource : IRecordingAudioPacketSource
    {
        public void Run(Action<RecordingAudioPacket> packet, Action<RecordingAudioSourceEvent> state, CancellationToken cancellationToken) =>
            cancellationToken.WaitHandle.WaitOne();

        public void Dispose()
        {
        }
    }

    /// <summary>Passes both streams on until the given frame, which fails the way a driver error does.</summary>
    private sealed class FailingEncoder(MediaFoundationVideoEncoder inner, int failingFrame) : IAudioVideoEncoder
    {
        private int _frames;

        public int Width => inner.Width;

        public int Height => inner.Height;

        public AudioEncoderState AudioState => inner.AudioState;

        public string? AudioUnavailableReason => inner.AudioUnavailableReason;

        public void WriteFrame(in EncoderFrame frame)
        {
            if (++_frames >= failingFrame) throw new IOException("synthetic encoder failure");
            inner.WriteFrame(frame);
        }

        public void WriteAudio(in RecordingAudioBlock block) => inner.WriteAudio(block);

        public void Complete() => inner.Complete();

        public void Dispose() => inner.Dispose();
    }
}
