using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.Core.Primitives;
using MyCapture.Core.Recording;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Recording;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>Every source is fake. The only native audio work is synthetic-PCM MF conversion.</summary>
public sealed class RecordingAudioCaptureTests
{
    [Theory]
    [InlineData("no endpoint", unchecked((int)0x80070490))]
    [InlineData("unplug", unchecked((int)0x88890004))]
    [InlineData("default changed", unchecked((int)0x88890010))]
    [InlineData("exclusive use", unchecked((int)0x8889000A))]
    [InlineData("format changed", unchecked((int)0x88890008))]
    [InlineData("service missing", unchecked((int)0x88890010))]
    [InlineData("access denied", unchecked((int)0x80070005))]
    [InlineData("timestamp error", unchecked((int)0x80004005))]
    public void SourceFailureIsSilentUntilTheDeviceOpensAgain(string failure, int hresult)
    {
        var clock = new ManualClock();
        var sources = new FakeSources();
        using var session = new RecordingAudioSession(clock.GetTimestamp(), clock.TimestampFrequency, sources.Create, clock);
        sources.Get().Fail(new COMException(failure, hresult));
        Wait(() => session.Snapshot().System.Status.State == AudioSourceState.Unavailable);
        clock.Advance(20);
        RecordingAudioBlock silence = session.RenderNext(960, 960);
        Assert.All(silence.Samples.ToArray(), value => Assert.Equal(0, value));
        session.Commit(silence);
        Assert.Equal(1, session.Snapshot().System.Failures);
        Assert.True(session.Snapshot().System.Status.Enabled);
        // The same recording hears the device again from the moment it opens.
        FakeSource reopened = sources.Get(2);
        reopened.Send(Packet(clock, 960, .4f));
        reopened.Send(Packet(clock, 1_440, .4f));
        reopened.Send(Packet(clock, 1_920, .4f));
        clock.Advance(30);
        RecordingAudioBlock sound = session.RenderNext(1_920, 960);
        Assert.Contains(sound.Samples.ToArray(), value => value > 12_000);
        Assert.All(sound.Samples.ToArray(), value => Assert.InRange(value, (short)0, (short)16_000));
        Assert.Equal(AudioSourceState.Capturing, session.Snapshot().System.Status.State);
        Stop(session, clock);
    }

    [Fact]
    public void SwitchingPauseResumeAndStopInvalidateOldCallbacksAndReleaseObjects()
    {
        var clock = new ManualClock(); var sources = new FakeSources();
        using var session = new RecordingAudioSession(clock.GetTimestamp(), clock.TimestampFrequency,
            sources.Create, clock, enabled: false);
        // Turned off before the first frame: the device is not opened until it is turned on.
        Assert.Equal(AudioSourceState.Off, session.Snapshot().System.Status.State);
        Assert.Equal(0, sources.Count);
        session.SetEnabled(true);
        FakeSource first = sources.Get();
        first.Send(Packet(clock, 0, .5f));
        long firstGeneration = session.Snapshot().System.Status.Generation;
        clock.Advance(5);
        session.SetEnabled(false);
        Wait(() => session.Snapshot().System.ActiveObjects == 0);
        first.ReplayOld(Packet(clock, 480, 1));
        Assert.True(session.Snapshot().System.RejectedPackets > 0);
        session.SetEnabled(true);
        _ = sources.Get(2);
        Assert.True(session.Snapshot().System.Status.Generation > firstGeneration);
        session.Pause(clock.GetTimestamp());
        Wait(() => session.Snapshot().System.ActiveObjects == 0);
        clock.Advance(1_000);
        session.Resume(clock.GetTimestamp());
        _ = sources.Get(3);
        clock.Advance(5);
        Stop(session, clock);
        Assert.Single(session.Snapshot().PauseIntervals);
        Assert.Equal(480, session.Snapshot().ActiveSampleBudget);
        Assert.Equal(10_000_000, session.Snapshot().PauseIntervals[0].End100ns - session.Snapshot().PauseIntervals[0].Start100ns);
    }

    [Fact]
    public void StopWhilePausedAddsNoCaptureAndClosesAtThePauseBoundary()
    {
        var clock = new ManualClock(); var sources = new FakeSources();
        using var session = new RecordingAudioSession(clock.GetTimestamp(), clock.TimestampFrequency, sources.Create, clock);
        _ = sources.Get();
        clock.Advance(7.125);
        session.Pause(clock.GetTimestamp());
        Wait(() => session.Snapshot().System.ActiveObjects == 0);
        int opened = sources.Count;
        clock.Advance(60_000);
        Stop(session, clock);
        Assert.Equal(opened, sources.Count);
        Assert.Equal(342, session.Snapshot().ActiveSampleBudget);
        Assert.Equal(60_000 * 10_000L, session.Snapshot().PauseIntervals[0].End100ns - session.Snapshot().PauseIntervals[0].Start100ns);
    }

    [Fact]
    public void QueueIsBoundedAndCommittedSilenceRejectsLatePcm()
    {
        var clock = new ManualClock(); var sources = new FakeSources();
        using var session = new RecordingAudioSession(clock.GetTimestamp(), clock.TimestampFrequency, sources.Create, clock);
        FakeSource source = sources.Get();
        RecordingAudioBlock silence = session.RenderNext(480);
        Assert.All(silence.Samples.ToArray(), value => Assert.Equal(0, value));
        session.Commit(silence);
        source.Send(Packet(clock, 0, .7f));
        for (int second = 0; second < 3; second++) source.Send(Packet(clock, 480 + second * 48_000L, .7f, frames: 48_000));
        Assert.True(session.Snapshot().System.OverflowFrames > 0);
        RecordingAudioBlock next = session.RenderNext(960);
        Assert.Equal(480, next.StartSample);
        Assert.Equal(480, session.OutputFrames);
        session.Commit(next);
        Assert.Equal(960, session.OutputFrames);
        Stop(session, clock);
    }

    [Fact]
    public void InvalidPacketClosesGenerationAndLateCallbackCannotReviveIt()
    {
        var clock = new ManualClock(); var sources = new FakeSources();
        using var session = new RecordingAudioSession(clock.GetTimestamp(), clock.TimestampFrequency, sources.Create, clock);
        FakeSource source = sources.Get();
        long old = session.Snapshot().System.Status.Generation;
        source.Send(Packet(clock, 0, 1) with { SampleRate = 1 });
        Wait(() => session.Snapshot().System.Status.State == AudioSourceState.Unavailable);
        source.ReplayOld(Packet(clock, 480, 1));
        Assert.True(session.Snapshot().System.Status.Generation > old);
        Assert.Equal(1, session.Snapshot().System.Failures);
        Assert.True(session.Snapshot().System.RejectedPackets > 0);
        Assert.All(session.RenderNext(480).Samples.ToArray(), value => Assert.Equal(0, value));
        Stop(session, clock);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public void MissingPacketsWithoutDiscontinuityKeepEachSignalAtItsQpcPosition(int gapCount)
    {
        var clock = new ManualClock(); var sources = new FakeSources();
        using var session = new RecordingAudioSession(clock.GetTimestamp(), clock.TimestampFrequency, sources.Create, clock);
        FakeSource source = sources.Get();
        source.Send(Packet(clock, 0, .5f));
        for (int gap = 1; gap <= gapCount; gap++)
            source.Send(Packet(clock, gap * 960L, gap % 2 == 1 ? -.5f : .5f));
        // Extra zero input releases any bounded DSP lookahead from the final signal packet.
        long finalSignalEnd = gapCount * 960L + 480;
        source.Send(Packet(clock, finalSignalEnd, 0));
        clock.Advance((finalSignalEnd + 480) / 48d);
        RecordingAudioBlock block = session.RenderNext(finalSignalEnd + 480, checked((int)finalSignalEnd + 480));
        short[] pcm = block.Samples.ToArray();
        for (int gap = 1; gap <= gapCount; gap++)
        {
            int missingCenter = gap * 960 - 240;
            int signalCenter = gap * 960 + 240;
            // Far from the finite FIR seams, each skipped 10 ms is silent and the following
            // packet retains its own sign/amplitude at the original device QPC position.
            Assert.InRange(Math.Abs((int)pcm[missingCenter * 2]), 0, 4);
            Assert.InRange(pcm[signalCenter * 2] * (gap % 2 == 1 ? -1 : 1), 16_200, 16_600);
        }
        session.Commit(block);
        Assert.Equal(finalSignalEnd + 480, session.OutputFrames);
        Assert.Equal(0, session.Snapshot().System.Failures);
        Assert.Equal(0, session.Snapshot().System.TimestampErrors);
        Stop(session, clock);
        Assert.Equal(finalSignalEnd + 480, session.Snapshot().ActiveSampleBudget);
    }

    [Theory]
    [InlineData(4_800, false)] // the device counter stood still while nothing was played
    [InlineData(4_800, true)]
    [InlineData(0, true)] // it started again from zero
    [InlineData(148_800, false)] // it ran on without packets
    public void SoundAfterASpellWithoutPacketsStartsAtItsOwnTime(long resumedPosition, bool discontinuity)
    {
        var clock = new ManualClock(); var sources = new FakeSources();
        using var session = new RecordingAudioSession(clock.GetTimestamp(), clock.TimestampFrequency, sources.Create, clock);
        FakeSource source = sources.Get();
        var pcm = new List<short>();
        for (int packet = 0; packet < 10; packet++) source.Send(Packet(clock, packet * 480, .5f));
        clock.Advance(3_100);
        Drain(3_000 * 48);
        // Many devices deliver nothing between two sounds. The next one begins 3.1 seconds in.
        for (int packet = 0; packet < 10; packet++)
            source.Send(Packet(clock, 3_100 * 48 + packet * 480, -.5f) with
            {
                DevicePosition = resumedPosition + packet * 480,
                Flags = discontinuity && packet == 0 ? RecordingAudioPacketFlags.Discontinuity : RecordingAudioPacketFlags.None,
            });
        clock.Advance(100);
        Stop(session, clock);
        Drain(3_200 * 48);
        Assert.Equal(0, session.Snapshot().System.Failures);
        Assert.Equal(1, session.Snapshot().System.OpenedObjects);
        // Whole on both sides, away from the converter's edges, and silent in between.
        Assert.All(pcm.GetRange(96 * 2, (4_800 - 192) * 2), value => Assert.InRange(value, (short)16_200, (short)16_600));
        Assert.All(pcm.GetRange((4_800 + 96) * 2, (3_000 * 48 - 192) * 2), value => Assert.Equal(0, value));
        Assert.All(pcm.GetRange((3_100 * 48 + 96) * 2, (4_800 - 192) * 2), value => Assert.InRange(value, (short)-16_600, (short)-16_200));

        void Drain(long end)
        {
            while (session.OutputFrames < end)
            {
                RecordingAudioBlock block = session.RenderNext(end);
                pcm.AddRange(block.Samples.ToArray()); session.Commit(block);
            }
        }
    }

    [Theory]
    [InlineData(44_100)]
    [InlineData(48_000)]
    public void UnsteadyTimeStampsLeaveTheSoundWhole(int rate)
    {
        // Device clocks are read a little early or late, by up to 0.3 ms here. That is not a gap.
        var clock = new ManualClock(); var sources = new FakeSources();
        using var session = new RecordingAudioSession(clock.GetTimestamp(), clock.TimestampFrequency, sources.Create, clock);
        FakeSource source = sources.Get();
        var jitter = new Random(7);
        int frames = rate / 100;
        float[] constant = Enumerable.Repeat(.5f, frames * 2).ToArray();
        for (int packet = 0; packet < 150; packet++)
            source.Send(new(constant, rate, packet * frames, clock.Epoch + packet * 100_000L + jitter.Next(-3_000, 3_001)));
        clock.Advance(1_500);
        Stop(session, clock);
        RecordingAudioBlock block = session.RenderNext(72_000, 72_000);
        Assert.Equal(0, session.Snapshot().System.Failures);
        Assert.Equal(0, session.Snapshot().System.OverflowFrames);
        Assert.All(block.Samples.Slice(480 * 2, (72_000 - 960) * 2).ToArray(),
            value => Assert.InRange(value, (short)16_200, (short)16_600));
    }

    [Fact]
    public void PacketsWithoutAUsableTimeStampAreStillHeard()
    {
        var clock = new ManualClock(); var sources = new FakeSources();
        using var session = new RecordingAudioSession(clock.GetTimestamp(), clock.TimestampFrequency, sources.Create, clock);
        FakeSource source = sources.Get();
        for (int packet = 0; packet < 100; packet++)
        {
            clock.Advance(10);
            source.Send(Packet(clock, packet * 480, .5f) with { Qpc100ns = 0, Flags = RecordingAudioPacketFlags.TimestampError });
        }
        Stop(session, clock);
        RecordingAudioBlock block = session.RenderNext(48_000, 48_000);
        Assert.Equal(0, session.Snapshot().System.Failures);
        Assert.Equal(100, session.Snapshot().System.TimestampErrors);
        Assert.All(block.Samples.Slice(96 * 2, (48_000 - 192) * 2).ToArray(),
            value => Assert.InRange(value, (short)16_200, (short)16_600));
    }

    [Fact]
    public void ASlowFrameDoesNotCostAnySound()
    {
        // The writer is the thread that also grabs and encodes the picture.
        var clock = new ManualClock(); var sources = new FakeSources();
        using var session = new RecordingAudioSession(clock.GetTimestamp(), clock.TimestampFrequency, sources.Create, clock);
        FakeSource source = sources.Get();
        for (int packet = 0; packet < 150; packet++) source.Send(Packet(clock, packet * 480, .5f));
        clock.Advance(1_500);
        Stop(session, clock);
        RecordingAudioBlock block = session.RenderNext(72_000, 72_000);
        Assert.Equal(0, session.Snapshot().System.OverflowFrames);
        Assert.All(block.Samples.Slice(96 * 2, (72_000 - 192) * 2).ToArray(),
            value => Assert.InRange(value, (short)16_200, (short)16_600));
    }

    [Fact]
    public void SoundThatArrivesAFifthOfASecondLateIsStillRecorded()
    {
        var clock = new ManualClock(); var sources = new FakeSources();
        var sink = new FakeEncoder(AudioEncoderState.Available);
        using var recorder = NewRecorder(sink, _ => { }, sources.Create, clock: clock);
        recorder.Start(new RectD(0, 0, 32, 24), "unused.mp4", new RecordingSettings { RecordSystemAudio = true });
        FakeSource source = sources.Get();
        clock.Advance(500);
        Wait(() => recorder.AudioDiagnostics.LastVideoTimestamp100ns >= 4_600_000);
        Thread.Sleep(150); // the writer wakes at least every 50 ms and has written what it will
        for (int packet = 0; packet < 20; packet++) source.Send(Packet(clock, 300 * 48 + packet * 480, .5f));
        RecordingResult result = recorder.Stop();
        Assert.Equal(0, result.AudioDiagnostics!.System.RejectedPackets);
        Assert.InRange(sink.LoudFrames, 200 * 48 - 192, 200 * 48);
    }

    [Theory]
    [InlineData(null)] // another default device, or another format
    [InlineData(unchecked((int)0x88890004))] // unplugged
    public void APlaybackDeviceThatChangesIsFollowedAtOnceAndWithoutAMessage(int? failure)
    {
        var clock = new ManualClock(); var sources = new FakeSources();
        using var session = new RecordingAudioSession(clock.GetTimestamp(), clock.TimestampFrequency, sources.Create, clock);
        FakeSource first = sources.Get();
        for (int packet = 0; packet < 200; packet++) first.Send(Packet(clock, packet * 480, .5f));
        clock.Advance(2_000);
        RecordingAudioBlock before = session.RenderNext(72_000, 72_000);
        session.Commit(before);
        long change = Stopwatch.GetTimestamp();
        if (failure is { } hresult) first.Fail(new COMException("unplugged", hresult)); else first.Finish();
        FakeSource second = sources.Get(2);
        Assert.InRange(Stopwatch.GetElapsedTime(change).TotalMilliseconds, 0, 450);
        Assert.Equal(AudioSourceState.Capturing, session.Snapshot().System.Status.State);
        for (int packet = 0; packet < 10; packet++) second.Send(Packet(clock, 96_000 + packet * 480, -.5f) with { DevicePosition = packet * 480 });
        clock.Advance(100);
        Stop(session, clock);
        Assert.Equal(failure is null ? 0 : 1, session.Snapshot().System.Failures);
        // What the first device played until the change is kept as well.
        RecordingAudioBlock after = session.RenderNext(100_800, 28_800);
        short[] pcm = [.. before.Samples.Span, .. after.Samples.Span];
        Assert.All(pcm[(96 * 2)..((96_000 - 96) * 2)], value => Assert.InRange(value, (short)16_200, (short)16_600));
        Assert.All(pcm[((96_000 + 96) * 2)..((100_800 - 96) * 2)], value => Assert.InRange(value, (short)-16_600, (short)-16_200));
    }

    [Fact]
    public void AMutedOutputAndTheSilenceThatFollowsAreReported()
    {
        var clock = new ManualClock(); var sources = new FakeSources();
        using var session = new RecordingAudioSession(clock.GetTimestamp(), clock.TimestampFrequency, sources.Create, clock);
        FakeSource source = sources.Get();
        source.Send(Packet(clock, 0, .5f)); source.Send(Packet(clock, 480, 0)); source.Send(Packet(clock, 960, 0));
        Assert.False(session.Snapshot().System.OutputMuted);
        source.Report(RecordingAudioSourceEvent.OutputMuted);
        Assert.True(session.Snapshot().System.OutputMuted);
        clock.Advance(30);
        session.Commit(session.RenderNext(1_440, 1_440));
        Assert.InRange(session.Snapshot().TrailingSilentFrames, 960 - 96, 960);
        source.Report(RecordingAudioSourceEvent.OutputAudible);
        Assert.False(session.Snapshot().System.OutputMuted);
        source.Report(RecordingAudioSourceEvent.OutputMuted);
        // The next device starts out audible; it says so itself when it is not.
        source.Fail(new COMException("unplug", unchecked((int)0x88890004)));
        _ = sources.Get(2);
        Assert.False(session.Snapshot().System.OutputMuted);
        Stop(session, clock);
    }

    [Fact]
    public void ADeviceThatCannotBeOpenedAgainIsReportedAsUnavailable()
    {
        var clock = new ManualClock(); var sources = new FakeSources();
        using var session = new RecordingAudioSession(clock.GetTimestamp(), clock.TimestampFrequency, sources.Create, clock);
        FakeSource first = sources.Get();
        clock.Advance(2_000);
        first.Fail(new COMException("unplugged", unchecked((int)0x88890004)));
        FakeSource second = sources.Get(2);
        second.Fail(new COMException("no endpoint", unchecked((int)0x80070490)));
        Wait(() => session.Snapshot().System.Status.State == AudioSourceState.Unavailable);
        Assert.Contains("80070490", session.Snapshot().System.LastFailure);
        Assert.True(session.Snapshot().System.Status.Enabled);
        Stop(session, clock);
    }

    [Theory]
    [InlineData(44_100, -500, 137)]
    [InlineData(44_100, 500, 441)]
    [InlineData(48_000, -500, 173)]
    [InlineData(48_000, 500, 480)]
    [InlineData(96_000, -500, 293)]
    [InlineData(96_000, 500, 960)]
    public void NativePacketsDriftAndFractionalPauseKeepTheIntegratedWaveformOnActiveTime(int rate, int ppm, int packetSize)
    {
        const long firstSpan100ns = 1_873_210; // fractional native/output frame boundary
        const long pause100ns = 1_234_567;
        const long secondSpan100ns = 2_631_790;
        double actualRate = rate * (1 + ppm / 1_000_000d);
        var clock = new ManualClock(); var sources = new FakeSources();
        using var session = new RecordingAudioSession(clock.GetTimestamp(), clock.TimestampFrequency, sources.Create, clock);
        var rendered = new List<short>();
        FakeSource first = sources.Get();
        Feed(first, rawStart100ns: 0, activeStart100ns: 0, firstSpan100ns);
        session.Pause(clock.GetTimestamp());
        Wait(() => session.Snapshot().System.ActiveObjects == 0);
        long beforeResumeGeneration = session.Snapshot().System.Status.Generation;
        // A stale source cannot inject this full-scale marker into the resumed timeline.
        first.ReplayOld(new(Enumerable.Repeat(1f, 960).ToArray(), rate, 0,
            clock.Epoch + firstSpan100ns, RecordingAudioPacketFlags.None));
        clock.SetElapsed100ns(firstSpan100ns + pause100ns);
        session.Resume(clock.GetTimestamp());
        FakeSource second = sources.Get(2);
        Assert.True(session.Snapshot().System.Status.Generation > beforeResumeGeneration);
        Feed(second, firstSpan100ns + pause100ns, firstSpan100ns, secondSpan100ns);
        session.RequestStop(clock.GetTimestamp()); session.JoinSource();
        long totalFrames = RecordingAudioFormat.SampleAt100ns(firstSpan100ns + secondSpan100ns);
        Drain(totalFrames);

        Assert.Equal(totalFrames * 2, rendered.Count);
        Assert.Equal(totalFrames, session.Snapshot().ActiveSampleBudget);
        Assert.Equal(firstSpan100ns + pause100ns + secondSpan100ns, session.Snapshot().StopElapsed100ns);
        Assert.Equal(pause100ns, session.Snapshot().PauseIntervals.Single().End100ns
            - session.Snapshot().PauseIntervals.Single().Start100ns);
        Assert.Equal(0, session.Snapshot().System.Failures);
        Assert.Equal(0, session.Snapshot().System.OverflowFrames);
        Assert.True(session.Snapshot().System.RejectedPackets > 0);
        Assert.InRange(session.Snapshot().System.DriftPpm, ppm - 2, ppm + 2);
        Assert.Equal(0, session.Snapshot().System.ActiveObjects);
        Assert.Equal(0, session.Snapshot().SourceThreadsStillRunning);

        double squared = 0; int compared = 0;
        long seam = RecordingAudioFormat.SampleAt100ns(firstSpan100ns);
        for (int frame = 96; frame < totalFrames - 96; frame++)
        {
            // Only FIR start/restart edges are excluded. Every interior sample is compared
            // at its original active-time index; duration-only or periodic-tone checks cannot
            // detect the packet segmentation and pause-position regressions this catches.
            if (Math.Abs(frame - seam) < 96) continue;
            double expected = Signal(frame / 48_000d);
            double actual = rendered[frame * 2] / 32768d;
            squared += Math.Pow(actual - expected, 2); compared++;
            Assert.InRange(actual, -.54, .54);
        }
        Assert.InRange(Math.Sqrt(squared / compared), 0, .025);

        void Feed(FakeSource source, long rawStart100ns, long activeStart100ns, long duration100ns)
        {
            long position = 0;
            // Supply bounded lookahead beyond the command boundary. Pause/Stop must truncate
            // that already-converted PCM, while retaining every sample before the boundary.
            long inputLimit = (long)Math.Ceiling((duration100ns + 200_000) * actualRate / 10_000_000);
            int packetNumber = 0;
            while (position < inputLimit)
            {
                int size = (packetNumber++ % 3) switch { 0 => packetSize, 1 => packetSize + 7, _ => packetSize * 2 - 3 };
                int frames = (int)Math.Min(size, inputLimit - position);
                float[] stereo = new float[frames * 2];
                for (int frame = 0; frame < frames; frame++)
                    stereo[frame * 2] = stereo[frame * 2 + 1] = (float)Signal(activeStart100ns / 10_000_000d
                        + (position + frame) / actualRate);
                long qpc = clock.Epoch + rawStart100ns + (long)Math.Round(position * 10_000_000 / actualRate);
                source.Send(new(stereo, rate, position, qpc));
                position += frames;
                long elapsed = rawStart100ns + Math.Min(duration100ns, (long)Math.Round(position * 10_000_000 / actualRate));
                clock.SetElapsed100ns(elapsed);
                long active = activeStart100ns + elapsed - rawStart100ns;
                Drain(RecordingAudioFormat.SampleAt100ns(Math.Max(0, active - 400_000)));
            }
        }

        void Drain(long end)
        {
            while (session.OutputFrames < end)
            {
                RecordingAudioBlock block = session.RenderNext(end);
                rendered.AddRange(block.Samples.ToArray()); session.Commit(block);
            }
        }

        static double Signal(double seconds) => .3 * Math.Sin(2 * Math.PI * 713 * seconds)
            + .2 * Math.Sin(2 * Math.PI * 1_291 * seconds);
    }

    [Theory]
    [InlineData(44_100)]
    [InlineData(48_000)]
    [InlineData(96_000)]
    public void ImmediateStopWithoutFuturePacketsRetainsTheAcceptedResamplerTail(int rate)
    {
        int nativeFrames = rate / 10;
        float[] native = new float[nativeFrames * 2];
        // A nonzero final 5 ms makes dropping buffered FIR output observable at the end.
        Array.Fill(native, .5f, (nativeFrames - rate / 200) * 2, rate / 200 * 2);
        List<float> expected = [];
        using (var reference = new MediaFoundationRecordingResampler(rate))
        {
            expected.AddRange(reference.Process(native));
            expected.AddRange(reference.Process([], drain: true));
        }
        Assert.InRange(Math.Abs(expected.Count / 2 - 4_800), 0, 1);
        Assert.True(expected.TakeLast(192).Max(Math.Abs) > .1f);
        var clock = new ManualClock(); var sources = new FakeSources();
        using var session = new RecordingAudioSession(clock.GetTimestamp(), clock.TimestampFrequency, sources.Create, clock);
        FakeSource source = sources.Get();
        source.Send(new(native, rate, 0, clock.Epoch));
        clock.Advance(100);
        Stop(session, clock);
        RecordingAudioBlock block = session.RenderNext(4_800, 4_800);
        int comparedEnd = Math.Min(expected.Count, block.Samples.Length);
        for (int index = comparedEnd - 192; index < comparedEnd; index++)
        {
            short referenceSample = RecordingAudioMixer.ToPcm16(expected[index]);
            Assert.InRange(Math.Abs((int)block.Samples.Span[index] - referenceSample), 0, 2);
        }
        session.Commit(block);
        Assert.Equal(4_800, session.Snapshot().OutputFrames);
        Assert.Equal(4_800, session.Snapshot().ActiveSampleBudget);
        Assert.Equal(0, session.Snapshot().PaddingFrames);
    }

    [Theory]
    [InlineData(44_100, true)]
    [InlineData(48_000, true)]
    [InlineData(96_000, true)]
    [InlineData(44_100, false)]
    [InlineData(48_000, false)]
    [InlineData(96_000, false)]
    public void RapidResumeOrUnmutePreservesOnlyTheOldGenerationsFixedTailBoundary(int rate, bool pause)
    {
        const long boundary100ns = 995_000; // 99.5 ms, inside the accepted final packet
        long boundarySample = RecordingAudioFormat.SampleAt100ns(boundary100ns);
        float[] input = Enumerable.Repeat(.5f, rate / 10 * 2).ToArray();
        List<float> expected = [];
        using (var reference = new MediaFoundationRecordingResampler(rate))
        {
            expected.AddRange(reference.Process(input));
            expected.AddRange(reference.Process([], drain: true));
        }
        var clock = new ManualClock(); var sources = new FakeSources();
        using var session = new RecordingAudioSession(clock.GetTimestamp(), clock.TimestampFrequency, sources.Create, clock);
        FakeSource first = sources.Get();
        using var exitEntered = new ManualResetEventSlim(); using var releaseExit = new ManualResetEventSlim();
        first.ExitEntered = exitEntered; first.ReleaseExit = releaseExit;
        try
        {
            first.Send(new(input, rate, 0, clock.Epoch));
            clock.SetElapsed100ns(boundary100ns);
            if (pause) session.Pause(clock.GetTimestamp()); else session.SetEnabled(false);
            Assert.True(exitEntered.Wait(TimeSpan.FromSeconds(5)));
            clock.Advance(50);
            if (pause) session.Resume(clock.GetTimestamp()); else session.SetEnabled(true);
            first.ReplayOld(new(Enumerable.Repeat(1f, 960).ToArray(), rate, rate,
                clock.Epoch + 10_000_000));
            releaseExit.Set();
            _ = sources.Get(2);
            // The new source has supplied nothing. Draining the old source must restore its
            // pre-command FIR tail without resurrecting its post-command samples, even though
            // resume/unmute advanced the current generation before the old owner could drain.
            RecordingAudioBlock block = session.RenderNext(boundarySample + 24, checked((int)boundarySample + 24));
            for (int frame = checked((int)boundarySample) - 96; frame < boundarySample; frame++)
            {
                short target = RecordingAudioMixer.ToPcm16(expected[frame * 2]);
                Assert.InRange(Math.Abs((int)block.Samples.Span[frame * 2] - target), 0, 2);
            }
            for (int frame = (int)boundarySample; frame < boundarySample + 24; frame++)
                Assert.Equal(0, block.Samples.Span[frame * 2]);
            Assert.True(session.Snapshot().System.RejectedPackets > 0);
        }
        finally { releaseExit.Set(); Stop(session, clock); }
    }

    [Fact]
    public void FailedSourceCannotDrainInvalidatedPcmBackIntoTheRing()
    {
        const int rate = 44_100;
        var clock = new ManualClock(); var sources = new FakeSources();
        using var session = new RecordingAudioSession(clock.GetTimestamp(), clock.TimestampFrequency, sources.Create, clock);
        FakeSource source = sources.Get();
        source.Send(new(Enumerable.Repeat(.5f, rate / 10 * 2).ToArray(), rate, 0, clock.Epoch));
        source.Fail(new COMException("device invalidated", unchecked((int)0x88890004)));
        Wait(() => session.Snapshot().System.Status.State == AudioSourceState.Unavailable
            && session.Snapshot().System.ActiveObjects == 0);
        Assert.All(session.RenderNext(4_800, 4_800).Samples.ToArray(), sample => Assert.Equal(0, sample));
        Stop(session, clock);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void FailureBeforeDelayedReleaseCannotAcquireATailPermitFromPauseOrStop(bool pause, bool packetFailure)
    {
        const int rate = 44_100;
        var clock = new ManualClock(); var sources = new FakeSources();
        using var session = new RecordingAudioSession(clock.GetTimestamp(), clock.TimestampFrequency, sources.Create, clock);
        FakeSource source = sources.Get();
        using var exitEntered = new ManualResetEventSlim(); using var releaseExit = new ManualResetEventSlim();
        source.ExitEntered = exitEntered; source.ReleaseExit = releaseExit;
        try
        {
            source.Send(new(Enumerable.Repeat(.5f, rate / 10 * 2).ToArray(), rate, 0, clock.Epoch));
            if (packetFailure) source.Send(new(new float[882], 1, 4_410, clock.Epoch + 1_000_000));
            else source.Fail(new COMException("device release delayed after failure", unchecked((int)0x88890004)));
            Assert.True(exitEntered.Wait(TimeSpan.FromSeconds(5)));
            clock.Advance(100);
            if (pause) session.Pause(clock.GetTimestamp()); else session.RequestStop(clock.GetTimestamp());
            releaseExit.Set();
            Wait(() => session.Snapshot().System.Failures == 1 && session.Snapshot().System.ActiveObjects == 0);
            Assert.Equal(pause ? AudioSourceState.Paused : AudioSourceState.Off, session.Snapshot().System.Status.State);
            Assert.All(session.RenderNext(4_800, 4_800).Samples.ToArray(), value => Assert.Equal(0, value));
        }
        finally { releaseExit.Set(); Stop(session, clock); }
    }

    [Theory]
    [InlineData(44_100)]
    [InlineData(48_000)]
    [InlineData(96_000)]
    public void RateStepDoesNotDiscardCorrectedPcmAtEachPacketBudget(int rate)
    {
        var clock = new ManualClock(); var sources = new FakeSources();
        using var session = new RecordingAudioSession(clock.GetTimestamp(), clock.TimestampFrequency, sources.Create, clock);
        FakeSource source = sources.Get();
        int nativeFrames = rate / 100;
        float[] constant = Enumerable.Repeat(.5f, nativeFrames * 2).ToArray();
        var rendered = new List<short>();
        long position = 0; double elapsed100ns = 0;
        for (int packet = 0; packet < 800; packet++)
        {
            // A realistic device-rate step inside one uninterrupted capture generation.
            // Packet QPC remains continuous; the two-second slope estimator adapts gradually.
            double ratio = packet < 300 ? .9995 : 1.0005;
            source.Send(new(constant, rate, position, clock.Epoch + (long)Math.Round(elapsed100ns)));
            position += nativeFrames;
            elapsed100ns += nativeFrames * 10_000_000d / (rate * ratio);
            clock.SetElapsed100ns((long)Math.Round(elapsed100ns));
            Drain(RecordingAudioFormat.SampleAt100ns(Math.Max(0, (long)Math.Round(elapsed100ns) - 400_000)));
        }
        Stop(session, clock);
        long total = session.Snapshot().ActiveSampleBudget;
        Drain(total);
        Assert.Equal(total * 2, rendered.Count);
        Assert.Equal(0, session.Snapshot().System.Failures);
        Assert.Equal(0, session.Snapshot().System.OverflowFrames);
        Assert.InRange(session.Snapshot().System.DriftPpm, 498, 502);
        Assert.InRange(session.Snapshot().System.PeakPendingCorrectedFrames, 1,
            RecordingAudioSession.MaximumBufferedSourceFrames);
        // Every interior sample must retain the continuous DC signal. This deliberately
        // checks every packet seam, including the whole estimator adaptation window.
        for (int sample = 960 * 2; sample < rendered.Count - 960 * 2; sample++)
            Assert.InRange(rendered[sample], (short)16_200, (short)16_600);

        void Drain(long end)
        {
            while (session.OutputFrames < end)
            {
                RecordingAudioBlock block = session.RenderNext(end);
                rendered.AddRange(block.Samples.ToArray()); session.Commit(block);
            }
        }
    }

    [Fact]
    public void HungOpenDoesNotBlockStopAndRemainingObjectIsReportedUntilReleased()
    {
        var clock = new ManualClock();
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        using var session = new RecordingAudioSession(clock.GetTimestamp(), clock.TimestampFrequency,
            () => new HungSource(entered, release), clock);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        try
        {
            session.RequestStop(clock.GetTimestamp());
            var watch = Stopwatch.StartNew(); session.JoinSource(); watch.Stop();
            Assert.True(watch.ElapsedMilliseconds < 1_000);
            Assert.Equal(1, session.Snapshot().SourceThreadsStillRunning);
            Assert.Equal(1, session.Snapshot().System.ActiveObjects);
            Assert.InRange(session.Snapshot().SourceJoinWaitMs, 0, 1_000);
        }
        finally { release.Set(); }
        Wait(() => session.Snapshot().SourceThreadsStillRunning == 0);
        Assert.Equal(0, session.Snapshot().System.ActiveObjects);
    }

    [Theory]
    [InlineData(false, AudioEncoderState.Available)]
    [InlineData(true, AudioEncoderState.Unavailable)]
    public void SilentStartAndAacFallbackNeverCreateSources(bool requested, AudioEncoderState available)
    {
        var sink = new FakeEncoder(available); VideoEncoderOptions? capturedOptions = null;
        int sourceObjects = 0;
        using var recorder = NewRecorder(sink, options => capturedOptions = options, () =>
        { Interlocked.Increment(ref sourceObjects); throw new InvalidOperationException("No source should be created."); });
        recorder.Start(new RectD(0, 0, 32, 24), "unused.mp4", new RecordingSettings { RecordSystemAudio = requested });
        Wait(() => recorder.IsReady && sink.VideoCount > 0);
        // A recording that started silent refuses sound; one whose encoder has no audio opens no device.
        Assert.Equal(requested, recorder.SetSystemAudio(true));
        RecordingResult result = recorder.Stop();
        Assert.Equal(0, sourceObjects);
        Assert.Equal(requested, capturedOptions!.Audio is not null);
        Assert.False(result.ExpectedAudio);
        Assert.Equal(0, sink.AudioFrames);
        Assert.Equal(0, result.AudioDiagnostics!.System.OpenedObjects);
        Assert.False(recorder.SetSystemAudio(true));
    }

    [Fact]
    public void SoundTurnedOffWhileTheRecorderStartsNeverOpensTheDevice()
    {
        var sink = new FakeEncoder(AudioEncoderState.Available); var sources = new FakeSources();
        using var grabbing = new ManualResetEventSlim(); using var releaseFrame = new ManualResetEventSlim();
        using var recorder = NewRecorder(sink, _ => { }, sources.Create, () => { grabbing.Set(); releaseFrame.Wait(); });
        recorder.Start(new RectD(0, 0, 32, 24), "unused.mp4", new RecordingSettings { RecordSystemAudio = true });
        try
        {
            Assert.True(grabbing.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(recorder.SetSystemAudio(false));
        }
        finally { releaseFrame.Set(); }
        Wait(() => recorder.IsReady && sink.VideoCount >= 2);
        Assert.Equal(0, sources.Count);
        Assert.True(recorder.SetSystemAudio(true));
        _ = sources.Get();
        RecordingResult result = recorder.Stop();
        Assert.True(result.ExpectedAudio);
        Assert.Equal(sink.AudioFrames, result.AudioDiagnostics!.OutputFrames);
    }

    [Fact]
    public void FramesOfARecordingWithSoundReachTheEncoderAtOnceAndUncopied()
    {
        var sink = new FakeEncoder(AudioEncoderState.Available); var sources = new FakeSources();
        int grabbed = 0, held = 0;
        using var recorder = NewRecorder(sink, _ => { }, sources.Create,
            () => { held = Math.Max(held, grabbed - sink.VideoCount); grabbed++; });
        recorder.Start(new RectD(0, 0, 32, 24), "unused.mp4", new RecordingSettings { RecordSystemAudio = true });
        Wait(() => sink.VideoCount >= 10);
        RecordingResult result = recorder.Stop();
        // As in a silent recording: no frame waits for its sound, and none is copied to wait.
        Assert.Equal(0, held);
        Assert.Single(sink.FrameBuffers);
        Assert.Equal(sink.VideoCount, result.EmittedFrames);
        Assert.Equal(sink.AudioFrames, result.AudioDiagnostics!.OutputFrames);
    }

    [Fact]
    public void RecorderFakeAudioHasOrderedStreamsAndExactVideoTailAndPauseAccounting()
    {
        var sink = new FakeEncoder(AudioEncoderState.Available); var sources = new FakeSources();
        using var recorder = NewRecorder(sink, _ => { }, sources.Create);
        recorder.Start(new RectD(0, 0, 32, 24), "unused.mp4", new RecordingSettings { RecordSystemAudio = true });
        Wait(() => recorder.IsReady && sink.VideoCount >= 3);
        Assert.True(recorder.Pause());
        Assert.True(recorder.WaitUntilCaptureParked(TimeSpan.FromSeconds(5)));
        Thread.Sleep(20);
        Assert.True(recorder.Resume());
        Wait(() => sink.VideoCount >= 5);
        RecordingResult result = recorder.Stop();
        RecordingAudioDiagnostics audio = result.AudioDiagnostics!;
        Assert.True(result.ExpectedAudio);
        Assert.Equal(sink.AudioFrames, audio.OutputFrames);
        Assert.Equal(audio.ActiveSampleBudget + audio.PaddingFrames - audio.TrimmedFrames, audio.OutputFrames);
        long rawActive = audio.StopElapsed100ns - audio.PauseIntervals.Sum(p => p.End100ns - p.Start100ns);
        Assert.Equal(RecordingAudioFormat.SampleAt100ns(rawActive), audio.ActiveSampleBudget);
        Assert.Equal(RecordingAudioFormat.SampleAt100ns(audio.LastVideoTimestamp100ns + 10_000_000 / 30), audio.OutputFrames);
        Assert.True(audio.AllSilence);
        Assert.Equal(0, audio.SourceThreadsStillRunning);
        Assert.Equal(0, audio.System.ActiveObjects);
        Assert.True(sink.Completed);
    }

    [Fact]
    public void RecordingThatBreaksOffEndsItsSoundWithTheLastFrameAndClosesTheSource()
    {
        var sink = new FakeEncoder(AudioEncoderState.Available) { FailingFrame = 6 }; var sources = new FakeSources();
        using var recorder = NewRecorder(sink, _ => { }, sources.Create);
        recorder.Start(new RectD(0, 0, 32, 24), "unused.mp4", new RecordingSettings { RecordSystemAudio = true });
        Wait(() => !recorder.IsRecording);
        RecordingResult result = recorder.Stop();
        RecordingAudioDiagnostics audio = result.AudioDiagnostics!;
        Assert.True(result.Interrupted);
        Assert.Equal(6, result.EmittedFrames);
        Assert.True(sink.Completed);
        Assert.Equal(6, sink.VideoCount);
        Assert.Equal(RecordingAudioFormat.SampleAt100ns(audio.LastVideoTimestamp100ns + 10_000_000 / 30), sink.AudioFrames);
        Assert.Equal(0, audio.SourceThreadsStillRunning);
        Assert.Equal(0, audio.System.ActiveObjects);
    }

    [Fact]
    public void ARecordingPreparedWithSoundListensOnlyOnceItStarts()
    {
        var sink = new FakeEncoder(AudioEncoderState.Available); var sources = new FakeSources();
        int opened = 0;
        using var recorder = NewRecorder(sink, _ => Interlocked.Increment(ref opened), sources.Create);
        var settings = new RecordingSettings { RecordSystemAudio = true };
        recorder.Prepare(new RectD(0, 0, 32, 24), "unused.mp4", settings);
        Wait(() => Volatile.Read(ref opened) == 1);
        Thread.Sleep(50);
        Assert.Equal(0, sources.Count);
        Assert.Equal(0, sink.VideoCount);

        recorder.Start(new RectD(0, 0, 32, 24), "unused.mp4", settings);
        _ = sources.Get();
        Wait(() => sink.VideoCount >= 3);
        RecordingResult result = recorder.Stop();

        Assert.Equal(1, opened);
        Assert.True(result.ExpectedAudio);
        Assert.Equal(RecordingAudioFormat.SampleAt100ns(result.AudioDiagnostics!.LastVideoTimestamp100ns + 10_000_000 / 30), sink.AudioFrames);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnotherSoundChoiceThanThePreparedOneOpensTheFileAgain(bool sound)
    {
        var sink = new FakeEncoder(AudioEncoderState.Available); var sources = new FakeSources();
        var opened = new ConcurrentQueue<VideoEncoderOptions>();
        using var recorder = NewRecorder(sink, opened.Enqueue, sources.Create);
        var settings = new RecordingSettings { RecordSystemAudio = !sound };
        recorder.Prepare(new RectD(0, 0, 32, 24), "unused.mp4", settings);
        Wait(() => opened.Count == 1);

        settings.RecordSystemAudio = sound;
        recorder.Start(new RectD(0, 0, 32, 24), "unused.mp4", settings);
        Wait(() => sink.VideoCount >= 3);
        RecordingResult result = recorder.Stop();

        Assert.Equal([!sound, sound], opened.Select(options => options.Audio is not null));
        Assert.Equal(sound, result.ExpectedAudio);
        Assert.Equal(sound, sink.AudioFrames > 0);
        Assert.Equal(sound ? 1 : 0, sources.Count);
    }

    [Theory]
    [InlineData(AudioEncoderState.Available, AudioEncoderState.Unavailable)]
    [InlineData(AudioEncoderState.Unavailable, AudioEncoderState.Available)]
    public void TheEncoderThatReplacesAPreparedOneDecidesAboutTheSound(AudioEncoderState prepared, AudioEncoderState used)
    {
        var dead = new FakeEncoder(prepared) { FailingFrame = 0 }; var sink = new FakeEncoder(used); var sources = new FakeSources();
        var encoders = new ConcurrentQueue<FakeEncoder>([dead, sink]);
        using var recorder = NewRecorder(() => encoders.TryDequeue(out FakeEncoder? next) ? next : throw new InvalidOperationException(),
            _ => { }, sources.Create);
        var settings = new RecordingSettings { RecordSystemAudio = true };
        recorder.Prepare(new RectD(0, 0, 32, 24), "unused.mp4", settings);
        Wait(() => encoders.Count == 1);

        recorder.Start(new RectD(0, 0, 32, 24), "unused.mp4", settings);
        Wait(() => sink.VideoCount >= 3);
        RecordingResult result = recorder.Stop();

        Assert.False(result.Interrupted);
        Assert.Equal(0, dead.VideoCount);
        Assert.Equal(used == AudioEncoderState.Available, result.ExpectedAudio);
        Assert.Equal(used == AudioEncoderState.Available, sink.AudioFrames > 0);
        Assert.Equal(0, dead.AudioFrames);
        Assert.Equal(0, result.AudioDiagnostics!.SourceThreadsStillRunning);
        Assert.Equal(0, result.AudioDiagnostics.System.ActiveObjects);
    }

    private static RegionRecorder NewRecorder(FakeEncoder sink, Action<VideoEncoderOptions> options,
        RecordingAudioSourceFactory factory, Action? beforeFrame = null, TimeProvider? clock = null) =>
        NewRecorder(() => sink, options, factory, beforeFrame, clock);

    private static RegionRecorder NewRecorder(Func<FakeEncoder> sink, Action<VideoEncoderOptions> options,
        RecordingAudioSourceFactory factory, Action? beforeFrame = null, TimeProvider? clock = null)
    {
        // Like the screen, and unlike the one-time synthetic source, it can be opened again after a preparation.
        var grabber = new RegionFrameGrabber(new ScreenCaptureEngine(NullLogger<ScreenCaptureEngine>.Instance), includeCursor: false)
        {
            CaptureFrameForTest = pixels => { beforeFrame?.Invoke(); Array.Fill(pixels, (byte)30); },
        };
        return new(grabber, value => { options(value); return sink(); }, NullLogger.Instance, clock, factory);
    }

    private static RecordingAudioPacket Packet(ManualClock clock, long position, float value, int frames = 480) =>
        new(Enumerable.Repeat(value, frames * 2).ToArray(), 48_000, position,
            clock.Epoch + RecordingAudioFormat.SampleTime100ns(position));
    private static void Stop(RecordingAudioSession session, ManualClock clock)
    {
        session.RequestStop(clock.GetTimestamp()); session.JoinSource();
        Assert.Equal(0, session.Snapshot().SourceThreadsStillRunning);
        Assert.Equal(0, session.Snapshot().System.ActiveObjects);
    }
    private static void Wait(Func<bool> condition) => Assert.True(SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(5)));

    private sealed class ManualClock : TimeProvider
    {
        public long Epoch { get; } = 10_000_000;
        private long _elapsed;
        public override long TimestampFrequency => 10_000_000;
        public override long GetTimestamp() => Epoch + Interlocked.Read(ref _elapsed);
        public void Advance(double milliseconds) => Interlocked.Add(ref _elapsed, (long)Math.Round(milliseconds * 10_000));
        public void SetElapsed100ns(long value) => Interlocked.Exchange(ref _elapsed, value);
    }

    private sealed class FakeSources
    {
        private readonly ConcurrentQueue<FakeSource> _sources = new();
        public IRecordingAudioPacketSource Create() { var source = new FakeSource(); _sources.Enqueue(source); return source; }
        public int Count => _sources.Count;
        public FakeSource Get(int number = 1)
        { Wait(() => Count >= number); FakeSource source = _sources.ToArray()[number - 1]; source.WaitStarted(); return source; }
    }

    private sealed class FakeSource : IRecordingAudioPacketSource
    {
        private readonly BlockingCollection<Action> _commands = new();
        private readonly ManualResetEventSlim _started = new();
        private Action<RecordingAudioPacket>? _callback;
        private Action<RecordingAudioSourceEvent>? _state;
        public ManualResetEventSlim? ExitEntered;
        public ManualResetEventSlim? ReleaseExit;
        public void Run(Action<RecordingAudioPacket> packet, Action<RecordingAudioSourceEvent> state, CancellationToken cancellationToken)
        {
            _callback = packet; _state = state; state(RecordingAudioSourceEvent.Opened); _started.Set();
            try { foreach (Action command in _commands.GetConsumingEnumerable(cancellationToken)) command(); }
            finally
            {
                ExitEntered?.Set(); ReleaseExit?.Wait();
                state(RecordingAudioSourceEvent.Closed);
            }
        }
        public void WaitStarted() => Assert.True(_started.Wait(TimeSpan.FromSeconds(5)));
        public void Send(RecordingAudioPacket packet) => Do(() => _callback!(packet));
        public void Report(RecordingAudioSourceEvent change) => Do(() => _state!(change));
        private void Do(Action action)
        {
            using var complete = new ManualResetEventSlim();
            _commands.Add(() => { try { action(); } finally { complete.Set(); } });
            Assert.True(complete.Wait(TimeSpan.FromSeconds(5)));
        }
        public void Fail(Exception error) => _commands.Add(() => throw error);
        public void Finish() => _commands.CompleteAdding();
        public void ReplayOld(RecordingAudioPacket packet) => _callback!(packet);
        public void Dispose() { _commands.Dispose(); _started.Dispose(); }
    }

    private sealed class HungSource(ManualResetEventSlim entered, ManualResetEventSlim release) : IRecordingAudioPacketSource
    {
        public void Run(Action<RecordingAudioPacket> packet, Action<RecordingAudioSourceEvent> state, CancellationToken cancellationToken)
        { entered.Set(); release.Wait(); }
        public void Dispose() { }
    }

    private sealed class FakeEncoder(AudioEncoderState audioState) : IAudioVideoEncoder
    {
        public AudioEncoderState AudioState => audioState;
        public string? AudioUnavailableReason => null;
        public int Width => 32; public int Height => 24;
        private long _lastFrame100ns = -1, _audioFrames; private int _videoCount;
        public int FailingFrame { get; init; } = -1;
        public int LoudFrames { get; private set; }
        public HashSet<byte[]> FrameBuffers { get; } = new(ReferenceEqualityComparer.Instance);
        public int VideoCount => Volatile.Read(ref _videoCount);
        public long AudioFrames => Interlocked.Read(ref _audioFrames);
        public bool Completed { get; private set; }
        public void WriteFrame(in EncoderFrame frame)
        {
            if (VideoCount == FailingFrame) throw new System.IO.IOException("Injected encoder failure.");
            long time = (long)(frame.TimestampMs * 10_000);
            Assert.True(time > _lastFrame100ns);
            _lastFrame100ns = time;
            FrameBuffers.Add(frame.Pixels);
            Interlocked.Increment(ref _videoCount);
        }
        public void WriteAudio(in RecordingAudioBlock block)
        {
            // The sound follows the picture without gaps and never runs past the frames written so far.
            Assert.Equal(AudioFrames, block.StartSample);
            Assert.InRange(block.EndSample, 1, RecordingAudioFormat.SampleAt100ns(_lastFrame100ns + 10_000_000 / 30));
            for (int i = 0; i < block.Samples.Length; i += 2) if (Math.Abs((int)block.Samples.Span[i]) > 16_000) LoudFrames++;
            Interlocked.Add(ref _audioFrames, block.FrameCount);
        }
        public void Complete() => Completed = true;
        public void Dispose() { }
    }
}
