using System.Diagnostics;
using MyCapture.Core.Recording;

namespace MyCapture.Platform.Recording;

/// <summary>
/// Session-only capture and one bounded source ring. The video/writer owner never calls a device.
/// Commands invalidate callbacks synchronously; native cancellation and release run on the
/// source's MTA. A stuck driver can outlive the bounded join and remains visible in diagnostics.
/// </summary>
public sealed class RecordingAudioSession : IDisposable
{
    /// <summary>How long the writer waits for packets on their way before it takes a span for silence.</summary>
    public const int CaptureLookbehindMilliseconds = 250;
    /// <summary>What the ring holds while the writer, which also grabs and encodes the picture, is busy.</summary>
    public const int MaximumBufferedSourceFrames = RecordingAudioFormat.SampleRate * 2;
    public const int SourceJoinBudgetMilliseconds = 100;
    // A device that worked this long is opened again at once and without a word. One that fails
    // sooner is unavailable, and is tried again at growing intervals.
    private static readonly TimeSpan SteadyRun = TimeSpan.FromSeconds(1);
    private readonly object _gate = new();
    private readonly RecordingAudioTimeline _timeline;
    private readonly RecordingAudioSourceFactory _factory;
    private readonly TimeProvider _time;
    private readonly Source _source;
    private readonly long _epoch, _frequency;
    private bool _stopping;
    private long _stopTimestamp;
    private long _outputFrames, _silentFrames, _trailingSilentFrames;
    private double _joinWait;

    private sealed class Source(bool enabled)
    {
        public readonly RecordingAudioSourceStateMachine State = new(enabled);
        public readonly RecordingAudioPacketGate Gate = new();
        public readonly float[] Ring = new float[MaximumBufferedSourceFrames * 2];
        public readonly long[] Positions = Enumerable.Repeat(-1L, MaximumBufferedSourceFrames).ToArray();
        public Thread? Thread;
        public CancellationTokenSource? Cancellation;
        public Pipeline? Pipeline;
        public long Opened, Active, Packets, Silent, Rejected, Overflow, TimestampErrors, Failures, Realignments;
        public bool OutputMuted;
        public string? LastFailure;
        public double LastDriftPpm;
        public int PeakPendingCorrectedFrames;
    }

    // Lives on one worker's stack. Commands only invalidate the generation; they never
    // release apartment-bound resamplers underneath a callback that is still returning.
    private sealed class Pipeline : IDisposable
    {
        public MediaFoundationRecordingResampler? Resampler;
        public RecordingAudioDriftEstimator? Drift;
        public RecordingAudioDriftCorrector Corrector = new();
        public long Cursor, ExpectedInputStart, ExpectedDevicePosition;
        private long _runStart;
        public long Generation;
        // A command seals the already accepted input's tail at this generation's boundary.
        // New callbacks remain rejected. Later resume/unmute commands may never widen it.
        public long DrainThroughSample = -1;
        public readonly List<float> PendingCorrected = [];

        /// <summary>Starts a run of uninterrupted sound at the place its first sample was played.</summary>
        public void BeginRun(int sampleRate, long outputSample, long devicePosition)
        {
            Resampler = new(sampleRate);
            Drift = new(sampleRate);
            Corrector = new();
            Cursor = ExpectedInputStart = _runStart = outputSample;
            ExpectedDevicePosition = devicePosition;
        }

        /// <summary>
        /// Whether input goes on where the run has got to. Up to 40 ms, missing frames are filled
        /// with silence and a time stamp that disagrees is only unsteady; the drift correction
        /// evens that out. Beyond it something else was played in between, or nothing was.
        /// </summary>
        public bool Continues(long outputSample, long devicePosition)
        {
            int rate = Resampler!.SampleRate;
            long missing = devicePosition - ExpectedDevicePosition;
            if (missing < 0 || missing > rate / 25) return false;
            double reached = _runStart + Corrector.OutputFrames
                + ((Resampler.InputFrames + missing) * (double)RecordingAudioFormat.SampleRate / rate
                    - Corrector.NextInputPosition) / Drift!.RateRatio;
            return Math.Abs(outputSample - reached) <= RecordingAudioFormat.SampleRate / 25;
        }

        public void EndRun()
        {
            Resampler?.Dispose();
            Resampler = null;
            PendingCorrected.Clear();
        }

        public void Dispose() => EndRun();
    }

    public RecordingAudioSession(long epochTimestamp, long timestampFrequency,
        RecordingAudioSourceFactory? sourceFactory = null, TimeProvider? timeProvider = null,
        bool initiallyPaused = false, bool enabled = true)
    {
        _source = new(enabled);
        _timeline = new(epochTimestamp, timestampFrequency);
        _epoch = epochTimestamp; _frequency = timestampFrequency;
        _time = timeProvider ?? TimeProvider.System;
        _factory = sourceFactory ?? (static () => new WasapiCaptureSource());
        if (initiallyPaused)
        {
            _timeline.TryPause(epochTimestamp);
            _source.State.SetPaused(true);
        }
        StartWorker(_source);
    }

    public long OutputFrames { get { lock (_gate) return _outputFrames; } }

    public void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (_stopping || !_source.State.SetEnabled(enabled)) return;
            Invalidate(_source, RecordingAudioFormat.SampleAt100ns(_timeline.Active100ns(_time.GetTimestamp())));
            StartWorker(_source);
            Monitor.PulseAll(_gate);
        }
    }

    public void Pause(long timestamp)
    {
        lock (_gate)
        {
            if (_stopping || !_timeline.TryPause(timestamp)) return;
            ChangePause(_source, true, RecordingAudioFormat.SampleAt100ns(_timeline.Active100ns(timestamp)));
            Monitor.PulseAll(_gate);
        }
    }

    public void Resume(long timestamp)
    {
        lock (_gate)
        {
            if (_stopping || !_timeline.TryResume(timestamp)) return;
            ChangePause(_source, false, RecordingAudioFormat.SampleAt100ns(_timeline.Active100ns(timestamp)));
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>Closes acceptance immediately and never waits for a native call.</summary>
    public void RequestStop(long timestamp)
    {
        lock (_gate)
        {
            if (_stopping) return;
            _stopping = true;
            _stopTimestamp = timestamp;
            _timeline.End(timestamp);
            _source.State.End();
            Invalidate(_source, RecordingAudioFormat.SampleAt100ns(_timeline.Active100ns(timestamp)));
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>
    /// Returns a block without advancing consumption. The owner commits only after a successful
    /// writer submission. Unavailable/late/no-packet spans are silence, never repeated PCM.
    /// </summary>
    public RecordingAudioBlock RenderNext(long endSample, int maximumFrames = 480)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(endSample);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumFrames);
        lock (_gate)
        {
            int frames = checked((int)Math.Min(Math.Max(0, endSample - _outputFrames), maximumFrames));
            float[] stereo = new float[frames * 2];
            Read(_source, _outputFrames, stereo);
            short[] pcm = new short[frames * 2];
            RecordingAudioMixer.ToPcm16(stereo, pcm);
            return new(_outputFrames, pcm);
        }
    }

    public void Commit(in RecordingAudioBlock block)
    {
        lock (_gate)
        {
            if (block.StartSample != _outputFrames) throw new InvalidOperationException("Audio commits must be contiguous.");
            for (int i = 0; i < block.Samples.Length; i += 2)
            {
                bool silent = block.Samples.Span[i] == 0 && block.Samples.Span[i + 1] == 0;
                if (silent) _silentFrames++;
                _trailingSilentFrames = silent ? _trailingSilentFrames + 1 : 0;
            }
            _outputFrames = block.EndSample;
            _source.Gate.ConsumeThrough(_outputFrames);
        }
    }

    public void JoinSource()
    {
        long started = Stopwatch.GetTimestamp();
        _source.Thread?.Join(SourceJoinBudgetMilliseconds);
        lock (_gate) _joinWait += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }

    public RecordingAudioDiagnostics Snapshot()
    {
        lock (_gate)
        {
            return new(AudioEncoderState.Available, Snapshot(_source),
                _outputFrames, _silentFrames, _joinWait, _source.Thread?.IsAlive == true ? 1 : 0)
            {
                TrailingSilentFrames = _trailingSilentFrames,
                EpochTimestamp = _epoch, TimestampFrequency = _frequency,
                StopElapsed100ns = _timeline.Elapsed100ns(_stopping ? _stopTimestamp : _time.GetTimestamp()),
                ActiveSampleBudget = RecordingAudioFormat.SampleAt100ns(_timeline.Active100ns(_time.GetTimestamp())),
                PaddingFrames = Math.Max(0, _outputFrames - RecordingAudioFormat.SampleAt100ns(_timeline.Active100ns(_time.GetTimestamp()))),
                TrimmedFrames = _stopping ? Math.Max(0, RecordingAudioFormat.SampleAt100ns(_timeline.Active100ns(_time.GetTimestamp())) - _outputFrames) : 0,
                PauseIntervals = _timeline.PauseIntervals.Select(p => new RecordingAudioPauseInterval(p.Start100ns, p.End100ns)).ToArray(),
            };
        }
    }

    public static RecordingAudioDiagnostics InactiveSnapshot(AudioEncoderState state, bool enabled = false) =>
        new(state, new(new(enabled,
            enabled && state == AudioEncoderState.Unavailable ? AudioSourceState.Unavailable : AudioSourceState.Off, 0),
            0, 0, 0, 0, 0, 0, 0, 0, 0, null), 0, 0, 0, 0);

    private static RecordingAudioSourceDiagnostics Snapshot(Source source) => new(source.State.Status,
        source.Opened, source.Active, source.Packets, source.Silent, source.Rejected, source.Overflow,
        source.TimestampErrors, source.Failures, source.LastDriftPpm, source.LastFailure)
    {
        PeakPendingCorrectedFrames = source.PeakPendingCorrectedFrames, Realignments = source.Realignments,
        OutputMuted = source.OutputMuted,
    };

    private void ChangePause(Source source, bool paused, long boundary)
    {
        source.State.SetPaused(paused);
        Invalidate(source, boundary);
    }

    private static void Invalidate(Source source, long boundary, bool preserveAcceptedTail = true)
    {
        if (source.Pipeline is { } pipeline)
        {
            pipeline.DrainThroughSample = preserveAcceptedTail
                && (pipeline.Generation == source.Gate.Generation || pipeline.DrainThroughSample >= 0)
                ? pipeline.DrainThroughSample < 0 ? boundary : Math.Min(pipeline.DrainThroughSample, boundary)
                : -1;
        }
        source.Cancellation?.Cancel();
        source.Gate.BeginGeneration(source.State.Status.Generation);
        for (int i = 0; i < source.Positions.Length; i++)
            if (source.Positions[i] >= boundary) source.Positions[i] = -1;
    }

    private void StartWorker(Source source)
    {
        if (!source.State.Status.Enabled || source.Thread is not null) return;
        if (source.Gate.Generation == 0) source.Gate.BeginGeneration(source.State.Status.Generation);
        source.Thread = new Thread(() => SourceLoop(source))
        { IsBackground = true, Name = "MyCapture.Audio", Priority = ThreadPriority.Normal };
        source.Thread.SetApartmentState(ApartmentState.MTA);
        source.Thread.Start();
    }

    private void SourceLoop(Source source)
    {
        int retryMs = 0;
        while (true)
        {
            long generation, openedAt = 0;
            CancellationTokenSource cancellation;
            Pipeline pipeline;
            lock (_gate)
            {
                while (!_stopping && (!source.State.Status.Enabled || source.State.Status.State == AudioSourceState.Paused))
                    Monitor.Wait(_gate);
                if (_stopping) return;
                if (retryMs > 0)
                {
                    Monitor.Wait(_gate, retryMs);
                    if (_stopping) return;
                    if (!source.State.Status.Enabled || source.State.Status.State == AudioSourceState.Paused) continue;
                }
                if (source.State.Status.State == AudioSourceState.Unavailable)
                {
                    source.State.BeginRestart();
                    Invalidate(source, source.Gate.ConsumedThroughSample, preserveAcceptedTail: false);
                }
                generation = source.State.Status.Generation;
                source.Cancellation = cancellation = new CancellationTokenSource();
                source.Pipeline = pipeline = new Pipeline { Generation = generation };
            }
            IRecordingAudioPacketSource? capture = null;
            try
            {
                cancellation.Token.ThrowIfCancellationRequested();
                capture = _factory();
                lock (_gate) source.Active++;
                cancellation.Token.ThrowIfCancellationRequested();
                capture.Run(packet => Receive(source, pipeline, generation, packet), state =>
                {
                    lock (_gate)
                    {
                        if (state != RecordingAudioSourceEvent.Closed)
                            source.OutputMuted = state == RecordingAudioSourceEvent.OutputMuted;
                        if (state == RecordingAudioSourceEvent.Opened)
                        {
                            source.Opened++;
                            openedAt = _time.GetTimestamp();
                            source.State.TrySetCapturing(generation);
                        }
                    }
                }, cancellation.Token);
                lock (_gate) retryMs = cancellation.IsCancellationRequested || Reopen(source, generation, openedAt) ? 0 : 500;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { retryMs = 0; }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    source.Failures++;
                    source.LastFailure = $"{ex.GetType().Name}: 0x{ex.HResult:X8}";
                    if (WasSteady(openedAt))
                    {
                        Reopen(source, generation, openedAt);
                        retryMs = 0;
                        continue;
                    }
                    // Run may fail and then spend time releasing a native device before this
                    // catch executes. A concurrent Pause/Stop can already have advanced the
                    // public generation and granted a command tail permit. Failure revokes
                    // that permit unconditionally, independently of current session state.
                    pipeline.DrainThroughSample = -1;
                    if (ReferenceEquals(source.Pipeline, pipeline))
                    {
                        for (int i = 0; i < source.Positions.Length; i++)
                            if (source.Positions[i] >= source.Gate.ConsumedThroughSample) source.Positions[i] = -1;
                    }
                    if (generation == source.State.Status.Generation && !_stopping)
                    {
                        // An unavailable callback must never revive its old gate or converter.
                        source.State.BeginRestart();
                        Invalidate(source, source.Gate.ConsumedThroughSample, preserveAcceptedTail: false);
                        source.State.TrySetUnavailable(source.State.Status.Generation);
                    }
                }
                retryMs = retryMs == 0 ? 500 : Math.Min(2_000, retryMs * 2);
            }
            finally
            {
                try { capture?.Dispose(); }
                catch (Exception ex) { lock (_gate) source.LastFailure = $"Dispose: 0x{ex.HResult:X8}"; }
                try { DrainAcceptedTail(source, pipeline); }
                catch (Exception ex)
                {
                    lock (_gate) { source.Failures++; source.LastFailure = $"DSP drain: 0x{ex.HResult:X8}"; }
                }
                try { pipeline.Dispose(); }
                catch (Exception ex) { lock (_gate) source.LastFailure = $"DSP dispose: 0x{ex.HResult:X8}"; }
                lock (_gate)
                {
                    if (capture is not null) source.Active--;
                    if (ReferenceEquals(source.Pipeline, pipeline)) source.Pipeline = null;
                    if (ReferenceEquals(source.Cancellation, cancellation)) source.Cancellation = null;
                }
                cancellation.Dispose();
            }
        }
    }

    private bool WasSteady(long openedAt) => openedAt != 0 && _time.GetElapsedTime(openedAt) >= SteadyRun;

    /// <summary>
    /// The device was unplugged, or the sound moved to another one. What it played until now stays;
    /// the next one is opened under a new generation. Returns whether that may happen at once.
    /// </summary>
    private bool Reopen(Source source, long generation, long openedAt)
    {
        if (!_stopping && generation == source.State.Status.Generation && source.State.BeginRestart())
            Invalidate(source, RecordingAudioFormat.SampleAt100ns(_timeline.Active100ns(_time.GetTimestamp())));
        return WasSteady(openedAt);
    }

    private void Receive(Source source, Pipeline pipeline, long generation, RecordingAudioPacket packet)
    {
        int frames = packet.Stereo.Length / 2;
        long qpc100ns = packet.Qpc100ns;
        bool timed = (packet.Flags & RecordingAudioPacketFlags.TimestampError) == 0;
        IReadOnlyList<RecordingAudioSlice> slices;
        lock (_gate)
        {
            if (_stopping || generation != source.State.Status.Generation
                || source.State.Status.State is AudioSourceState.Off or AudioSourceState.Paused or AudioSourceState.Unavailable)
            { source.Rejected++; return; }
            if (packet.SampleRate is < 8_000 or > 192_000 || packet.Stereo.Length % 2 != 0
                || frames > packet.SampleRate || qpc100ns < 0 || packet.DevicePosition < 0)
                throw new InvalidOperationException("Invalid device PCM format, packet size or position.");
            if (pipeline.Resampler is { } resampler && resampler.SampleRate != packet.SampleRate)
                throw new InvalidOperationException("Device format changed.");
            source.Packets++;
            if ((packet.Flags & RecordingAudioPacketFlags.Silent) != 0) source.Silent++;
            if (!timed)
            {
                // The device could not tell when this was played: just before it arrived, then.
                source.TimestampErrors++;
                qpc100ns = checked((long)((Int128)_time.GetTimestamp() * RecordingAudioFormat.TicksPerSecond / _frequency)
                    - frames * RecordingAudioFormat.TicksPerSecond / packet.SampleRate);
            }
            slices = _timeline.SplitPacket(_timeline.ElapsedFromPacketQpc100ns(qpc100ns), frames, packet.SampleRate);
        }
        // Native DSP work is deliberately outside the command lock: even a stalled MF call
        // cannot delay cancellation, pause or the session's bounded stop join.
        foreach (RecordingAudioSlice slice in slices)
        {
            if (slice.InputFrameCount == 0)
            {
                lock (_gate)
                {
                    if (_stopping || generation != source.State.Status.Generation) { source.Rejected++; return; }
                    Put(source, slice.OutputStartSample, new float[checked((int)slice.OutputFrameCount * 2)]);
                }
                continue;
            }
            // The device's own counters decide what follows what. Its DISCONTINUITY flag does not:
            // it is also set where nothing is missing, and gaps occur without it.
            long firstDeviceFrame = checked(packet.DevicePosition + slice.InputOffsetFrames);
            if (pipeline.Resampler is not null && !pipeline.Continues(slice.OutputStartSample, firstDeviceFrame)
                && !EndRun(source, pipeline, generation)) return;
            if (pipeline.Resampler is null)
                pipeline.BeginRun(packet.SampleRate, slice.OutputStartSample, firstDeviceFrame);
            // The estimator leaves out a reading it cannot use; what follows decides whether the run goes on.
            if (timed) _ = pipeline.Drift!.Observe(firstDeviceFrame,
                qpc100ns + slice.InputOffsetFrames * RecordingAudioFormat.TicksPerSecond / packet.SampleRate);
            // Preserve a dropped packet's interval through both continuous filters as zero PCM;
            // appending the next packet directly compresses time and makes every later signal
            // early by the accumulated gaps.
            long missing = firstDeviceFrame - pipeline.ExpectedDevicePosition;
            if (missing > 0 && !ConvertAndPut(new float[checked((int)missing * 2)], slice.OutputStartSample)) return;
            pipeline.ExpectedInputStart = slice.OutputEndSample;
            pipeline.ExpectedDevicePosition = checked(firstDeviceFrame + slice.InputFrameCount);
            ReadOnlySpan<float> input = packet.Stereo.Span.Slice(slice.InputOffsetFrames * 2, slice.InputFrameCount * 2);
            if (!ConvertAndPut((packet.Flags & RecordingAudioPacketFlags.Silent) != 0 ? new float[input.Length] : input,
                slice.OutputEndSample)) return;
        }

        bool ConvertAndPut(ReadOnlySpan<float> input, long outputEnd)
        {
            float[] nominal = pipeline.Resampler!.Process(input);
            return PublishConverted(source, pipeline, generation, nominal, outputEnd);
        }
    }

    /// <summary>
    /// The next packet was played at another time: many devices deliver nothing between two sounds,
    /// and a glitch or a reset counter looks the same. The run keeps its place to its last sample.
    /// </summary>
    private bool EndRun(Source source, Pipeline pipeline, long generation)
    {
        float[] nominal = pipeline.Resampler!.Process([], drain: true);
        if (!PublishConverted(source, pipeline, generation, nominal, pipeline.ExpectedInputStart, finalDrain: true)) return false;
        pipeline.EndRun();
        lock (_gate) source.Realignments++;
        return true;
    }

    private void DrainAcceptedTail(Source source, Pipeline pipeline)
    {
        long boundary;
        lock (_gate)
        {
            if (pipeline.Resampler is null || pipeline.DrainThroughSample < 0) return;
            boundary = Math.Min(pipeline.DrainThroughSample, pipeline.ExpectedInputStart);
        }
        // Executed only by the source owner, after Run exits and before its DSP is released.
        // MF's bounded output loop may still encounter a stalled native call; the writer's
        // 100 ms join remains the bound and reports a live owner instead of waiting for it.
        float[] nominal = pipeline.Resampler.Process([], drain: true);
        _ = PublishConverted(source, pipeline, pipeline.Generation, nominal, boundary, finalDrain: true);
    }

    private bool PublishConverted(Source source, Pipeline pipeline, long generation,
        ReadOnlySpan<float> nominal, long outputEnd, bool finalDrain = false)
    {
        float[] corrected = new float[RecordingAudioDriftCorrector.MaximumOutputFrames(nominal.Length / 2) * 2];
        int count = pipeline.Corrector.Process(nominal, corrected, pipeline.Drift!.RateRatio);
        for (int index = 0; index < count * 2; index++) pipeline.PendingCorrected.Add(corrected[index]);
        lock (_gate)
        {
            source.LastDriftPpm = pipeline.Drift.PartsPerMillion;
            bool sealedGeneration = _stopping || generation != source.State.Status.Generation;
            if (sealedGeneration)
            {
                // This is output from input accepted before a command, never a new callback.
                // Its fixed generation boundary survives rapid pause/resume or mute/unmute.
                if (!ReferenceEquals(source.Pipeline, pipeline) || pipeline.DrainThroughSample < 0)
                { pipeline.PendingCorrected.Clear(); source.Rejected++; return false; }
                outputEnd = Math.Min(outputEnd, pipeline.DrainThroughSample);
            }
            int allowed = checked((int)Math.Min(pipeline.PendingCorrected.Count / 2, Math.Max(0, outputEnd - pipeline.Cursor)));
            if (allowed > 0)
            {
                Put(source, pipeline.Cursor,
                    System.Runtime.InteropServices.CollectionsMarshal.AsSpan(pipeline.PendingCorrected)[..(allowed * 2)]);
                pipeline.PendingCorrected.RemoveRange(0, allowed * 2);
                pipeline.Cursor += allowed;
            }
            if (sealedGeneration && (finalDrain || pipeline.Cursor >= pipeline.DrainThroughSample))
                pipeline.PendingCorrected.Clear();
            else
            {
                // An estimator's gradual response to a rate change can produce a few samples
                // beyond this packet's cumulative QPC budget. Keep their original positions
                // until the next budget arrives; dropping them creates a growing hole at every
                // packet seam. Only a fixed pause/mute/stop boundary discards the future tail.
                int pendingFrames = pipeline.PendingCorrected.Count / 2;
                if (pendingFrames > MaximumBufferedSourceFrames)
                    throw new InvalidOperationException("Corrected audio exceeded its bounded pending budget.");
                source.PeakPendingCorrectedFrames = Math.Max(source.PeakPendingCorrectedFrames, pendingFrames);
            }
        }
        return true;
    }

    private static void Put(Source source, long start, ReadOnlySpan<float> stereo)
    {
        long consumed = source.Gate.ConsumedThroughSample;
        if (start + stereo.Length / 2 <= consumed) { source.Rejected++; return; }
        for (int i = 0; i < stereo.Length / 2; i++)
        {
            long position = start + i;
            if (position < consumed) continue;
            if (position - consumed >= MaximumBufferedSourceFrames) { source.Overflow++; continue; }
            int index = (int)(position % MaximumBufferedSourceFrames);
            source.Positions[index] = position;
            source.Ring[index * 2] = stereo[i * 2];
            source.Ring[index * 2 + 1] = stereo[i * 2 + 1];
        }
    }

    private static void Read(Source source, long start, Span<float> stereo)
    {
        for (int i = 0; i < stereo.Length / 2; i++)
        {
            long position = start + i;
            int index = (int)(position % MaximumBufferedSourceFrames);
            if (source.Positions[index] != position) continue;
            stereo[i * 2] = source.Ring[index * 2];
            stereo[i * 2 + 1] = source.Ring[index * 2 + 1];
        }
    }

    public void Dispose() { RequestStop(_time.GetTimestamp()); JoinSource(); }
}
