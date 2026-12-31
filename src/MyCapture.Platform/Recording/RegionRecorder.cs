using System.Diagnostics;
using System.Threading;
using Microsoft.Extensions.Logging;
using MyCapture.Core.Diagnostics;
using MyCapture.Core.Primitives;
using MyCapture.Core.Recording;
using MyCapture.Platform.Interop;

namespace MyCapture.Platform.Recording;

/// <summary>
/// Result of a finished recording.
/// </summary>
/// <param name="OutputPath">Path to the written MP4.</param>
/// <param name="DurationMs">Recorded duration: capture time with every paused span excluded.</param>
/// <param name="Fps">Target frame rate the clip was encoded at.</param>
/// <param name="EmittedFrames">Frames actually written (after any drops).</param>
/// <param name="Width">Frame width.</param>
/// <param name="Height">Frame height.</param>
public sealed record RecordingResult(
    string OutputPath,
    double DurationMs,
    int Fps,
    long EmittedFrames,
    int Width,
    int Height)
{
    public RecordingPerformance? Performance { get; init; }

    public bool? ExpectedAudio { get; init; }
    public RecordingAudioDiagnostics? AudioDiagnostics { get; init; }

    /// <summary>Wall-clock time spent paused. Never part of <see cref="DurationMs"/> or the clip.</summary>
    public double PausedMs { get; init; }

    /// <summary>Number of times the user paused this recording.</summary>
    public int PauseCount { get; init; }

    /// <summary>
    /// True when capture or encoding failed before the user stopped the recording. The file and
    /// every number here describe only the part that was recorded before the failure.
    /// </summary>
    public bool Interrupted { get; init; }

    /// <summary>
    /// True when Windows.Graphics.Capture could not be used, or stopped, and the slower compatible
    /// capture took over without being asked for.
    /// </summary>
    public bool CaptureFellBack { get; init; }

    private RecordingFrameMetrics Metrics => new(DurationMs, Fps, EmittedFrames);

    /// <summary>Frames that should have been produced over the recorded (unpaused) time.</summary>
    public long ExpectedFrames => Metrics.ExpectedFrames;

    /// <summary>Whole frame intervals skipped to keep playback aligned to real time.</summary>
    public long DroppedFrames => Metrics.DroppedFrames;

    /// <summary>Frames actually encoded per second of recorded (unpaused) time.</summary>
    public double EffectiveFps => Metrics.EffectiveFps;

    /// <summary>Ratio of skipped intervals to expected intervals, from 0 to 1.</summary>
    public double DropRate => Metrics.DropRate;
}

/// <summary>Constant-space production timing totals, separate from the recorded duration.</summary>
public sealed record RecordingPerformance(double InitializationMs, double CaptureTotalMs,
    double CaptureMaxMs, double EncodeTotalMs, double EncodeMaxMs, double FinalizationMs)
{
    /// <summary>
    /// True when frames were paced by the high-resolution waitable timer; false when the
    /// recorder fell back to whole-millisecond sleeps on the system timer tick.
    /// </summary>
    public bool HighResolutionTimer { get; init; }
}

/// <summary>
/// Drives the grab → pace → encode loop for a region recording on a dedicated
/// background thread.
/// </summary>
/// <remarks>
/// <para>
/// The loop never runs on the UI thread, so a slow software encoder on a weak PC can
/// never freeze the interface. A <see cref="RecordingClock"/> decides when each frame
/// is due from elapsed wall-clock time; if the encoder falls behind, whole frame
/// intervals are skipped (adaptive frame drop) and the surviving frames keep their
/// true timestamps, so playback stays real-time instead of speeding up. The wait until the
/// next frame uses a per-handle high-resolution timer (<see cref="RecordingFrameDelay"/>), so
/// the cadence no longer depends on whether something else raised the process timer resolution.
/// </para>
/// <para>
/// The encoder is created through a factory so tests inject a fake that only records
/// timestamps, exercising the pacing and stop/finalise contract without Media
/// Foundation. The time source is injectable for the same reason.
/// </para>
/// <para>
/// Pausing stops grabbing and encoding entirely; the encoder simply idles. A
/// <see cref="RecordingPauseTimeline"/> removes every paused span from the timestamps, so
/// the clip continues seamlessly after a resume and its length is the recorded time only.
/// </para>
/// <para>
/// Opening the encoder takes about half a second. <see cref="Prepare"/> does it while the user has
/// not started yet, on the same capture thread, which then waits; <see cref="Start"/> only lets it
/// go on.
/// </para>
/// </remarks>
public sealed partial class RegionRecorder : IDisposable
{
    // Upper bound for one parked wait. Resume and Stop pulse the gate, so this only limits
    // how long a missed pulse could delay the loop.
    private const int PausedWaitMs = 250;

    // Upper bound for one wait between frames, so a stop request is honoured promptly even
    // at low fps.
    private const double MaxFrameWaitMs = 50;

    private readonly RegionFrameGrabber _grabber;
    private readonly Func<VideoEncoderOptions, IVideoEncoder> _encoderFactory;
    private readonly ILogger _log;
    private readonly TimeProvider _time;

    // Guards the pause timeline and the parked flag; the capture thread and the UI thread
    // read the time base inside this lock so the timeline only ever moves forwards.
    private readonly object _pauseGate = new();
    private RecordingPauseTimeline _pauses = new();
    private bool _captureParked;

    private Thread? _thread;
    private VideoEncoderOptions? _options;
    private RectD _region;
    private volatile bool _started;
    private bool _preparationOver;
    private long _startRequestedAt;
    private volatile bool _stopRequested;
    private volatile bool _hasRecordedFrames;
    private IVideoEncoder? _encoder;
    private RecordingResult? _result;
    private Exception? _failure;
    private long _recordingStarted;
    private long _recordingEnded;
    private bool _keepingAwake;

    public bool IsReady => Interlocked.Read(ref _recordingStarted) != 0 && IsRecording && !_stopRequested;

    /// <summary>Recorded time so far, excluding paused spans. Frozen while paused.</summary>
    public TimeSpan RecordedElapsed
    {
        get
        {
            if (Interlocked.Read(ref _recordingStarted) == 0)
            {
                return TimeSpan.Zero;
            }

            lock (_pauseGate)
            {
                long ended = Interlocked.Read(ref _recordingEnded);
                double raw = RawElapsedMs(ended == 0 ? _time.GetTimestamp() : ended);
                return TimeSpan.FromMilliseconds(_pauses.ActiveElapsedMs(raw));
            }
        }
    }

    /// <summary>True between <see cref="Pause"/> and <see cref="Resume"/>.</summary>
    public bool IsPaused
    {
        get
        {
            lock (_pauseGate)
            {
                return _pauses.IsPaused;
            }
        }
    }

    public RegionRecorder(
        RegionFrameGrabber grabber,
        Func<VideoEncoderOptions, IVideoEncoder> encoderFactory,
        ILogger log,
        TimeProvider? timeProvider = null,
        RecordingAudioSourceFactory? audioSourceFactory = null)
    {
        _grabber = grabber ?? throw new ArgumentNullException(nameof(grabber));
        _encoderFactory = encoderFactory ?? throw new ArgumentNullException(nameof(encoderFactory));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _time = timeProvider ?? TimeProvider.System;
        _audioSourceFactory = audioSourceFactory;
    }

    /// <summary>True from <see cref="Start"/> until the capture thread ends; a prepared recorder is not recording.</summary>
    public bool IsRecording => _started && _thread is { IsAlive: true };

    /// <summary>
    /// True once the encoder has accepted a frame of the current recording, until the next start.
    /// From then on the output file holds something the user cannot record again.
    /// </summary>
    public bool HasRecordedFrames => _hasRecordedFrames;

    /// <summary>
    /// Creates the inter-frame delay on the capture thread. Tests substitute the sleep
    /// fallback to prove both paths keep the same contract.
    /// </summary>
    internal Func<RecordingFrameDelay> FrameDelayFactory { get; init; } = static () => RecordingFrameDelay.Create();

    /// <summary>
    /// Asks Windows to keep the PC and its displays on, or drops that request. Called only on the
    /// capture thread, which the request belongs to.
    /// </summary>
    internal Action<bool> RequestAwake { get; init; } = static awake => _ = NativeMethods.SetThreadExecutionState(
        awake
            ? NativeMethods.ES_CONTINUOUS | NativeMethods.ES_SYSTEM_REQUIRED | NativeMethods.ES_DISPLAY_REQUIRED
            : NativeMethods.ES_CONTINUOUS);

    /// <summary>
    /// Pauses capture: no frame is grabbed or encoded until <see cref="Resume"/>, and the
    /// paused span is excluded from the clip timeline and the frame-rate metrics.
    /// </summary>
    /// <returns><see langword="false"/> when not recording, stopping or already paused.</returns>
    public bool Pause()
    {
        lock (_pauseGate)
        {
            long boundary = _time.GetTimestamp();
            if (!IsRecording || _stopRequested || !_pauses.TryPause(RawElapsedMs(boundary)))
            {
                return false;
            }
            _audio?.Pause(boundary);
        }

        _log.LogInformation("Recording paused");
        return true;
    }

    /// <summary>Resumes a paused recording; the next frame continues the clip timeline.</summary>
    /// <returns><see langword="false"/> when the recording is not paused.</returns>
    public bool Resume()
    {
        lock (_pauseGate)
        {
            long boundary = _time.GetTimestamp();
            if (!_pauses.TryResume(RawElapsedMs(boundary)))
            {
                return false;
            }
            _audio?.Resume(boundary);

            _captureParked = false;
            Monitor.PulseAll(_pauseGate);
        }

        _log.LogInformation("Recording resumed");
        return true;
    }

    /// <summary>
    /// Waits until the capture loop has finished any frame already in flight and parked for
    /// the current pause, so nothing drawn afterwards can reach the clip.
    /// </summary>
    /// <returns><see langword="true"/> once parked; <see langword="false"/> on timeout, resume or stop.</returns>
    public bool WaitUntilCaptureParked(TimeSpan timeout)
    {
        long deadline = Environment.TickCount64 + (long)Math.Max(0, timeout.TotalMilliseconds);
        lock (_pauseGate)
        {
            while (!_captureParked)
            {
                long remaining = deadline - Environment.TickCount64;
                if (!_pauses.IsPaused || !IsRecording || remaining <= 0)
                {
                    return false;
                }

                Monitor.Wait(_pauseGate, (int)Math.Min(remaining, 50));
            }

            return true;
        }
    }

    /// <summary>
    /// Opens the capture session and the encoder for a recording that has not started yet, so that
    /// <see cref="Start"/> with the same arguments records at once. Until then nothing is captured
    /// and the PC is not kept awake. A failure is only logged: the start opens both again.
    /// <see cref="Dispose"/> closes them when no recording follows; the output path then holds an
    /// incomplete file.
    /// </summary>
    public void Prepare(RectD screenRegion, string outputPath, RecordingSettings settings) =>
        Open(screenRegion, outputPath, settings, startNow: false);

    /// <summary>
    /// Starts recording: at once with what <see cref="Prepare"/> opened for the same region, file and
    /// settings, otherwise after opening the encoder.
    /// </summary>
    public void Start(RectD screenRegion, string outputPath, RecordingSettings settings)
    {
        if (!TryStartPrepared(screenRegion, outputPath, settings))
        {
            Open(screenRegion, outputPath, settings, startNow: true);
        }

        _log.LogInformation(
            "Recording started: {Width}x{Height} @ {Fps}fps, {Bitrate}bps -> {Path}",
            _grabber.Width,
            _grabber.Height,
            _options!.Fps,
            _options.BitrateBitsPerSecond,
            LogText.SingleLine(outputPath));
    }

    private bool TryStartPrepared(RectD screenRegion, string outputPath, RecordingSettings settings)
    {
        if (_started || _thread is not { IsAlive: true } || _region != screenRegion
            || _options != CreateOptions(outputPath, settings))
        {
            return false;
        }

        lock (_pauseGate)
        {
            if (_preparationOver || _stopRequested)
            {
                return false;
            }

            _startRequestedAt = Stopwatch.GetTimestamp();
            _started = true;
            Monitor.PulseAll(_pauseGate);
            return true;
        }
    }

    private VideoEncoderOptions CreateOptions(string outputPath, RecordingSettings settings) => new(
        outputPath,
        _grabber.Width,
        _grabber.Height,
        settings.TargetFps,
        settings.BitrateBitsPerSecond > 0
            ? settings.BitrateBitsPerSecond
            : VideoEncoderOptions.DeriveBitrate(_grabber.Width, _grabber.Height, settings.TargetFps))
    {
        Audio = settings.RecordSystemAudio ? new AudioEncoderOptions() : null,
        // What was on the screen cannot be recorded again, whatever stops this process.
        SurvivesInterruption = true,
    };

    private void Open(RectD screenRegion, string outputPath, RecordingSettings settings, bool startNow)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        if (IsRecording)
        {
            throw new InvalidOperationException("A recording is already in progress.");
        }

        // Something else was prepared. Its file may be the one to write now.
        Release(Timeout.Infinite);

        Interlocked.Exchange(ref _recordingStarted, 0);
        Interlocked.Exchange(ref _recordingEnded, 0);
        _stopRequested = false;
        _hasRecordedFrames = false;
        _result = null;
        _failure = null;
        ResetAudio(settings.RecordSystemAudio);
        lock (_pauseGate)
        {
            _pauses = new RecordingPauseTimeline();
            _captureParked = false;
        }

        _grabber.Open(screenRegion, startNow);
        VideoEncoderOptions options = CreateOptions(outputPath, settings);
        _options = options;
        _region = screenRegion;
        _startRequestedAt = Stopwatch.GetTimestamp();
        _preparationOver = false;
        _started = startNow;

        // The encoder is created INSIDE the capture thread (see CaptureLoop), not here. The
        // Media Foundation Sink Writer is an apartment-bound COM object: if it is created on
        // the caller's STA UI thread and then used from this background thread, the cross-
        // apartment QueryInterface fails with E_NOINTERFACE the first time a frame is written.
        // Creating and using it on one dedicated MTA thread keeps every COM call in-apartment.
        var clock = new RecordingClock(settings.TargetFps);
        _thread = new Thread(() => CaptureLoop(clock, options))
        {
            IsBackground = true,
            Name = "MyCapture.RegionRecorder",
            // Below-normal keeps the recorder from starving the app being recorded on
            // a single-core-constrained machine.
            Priority = ThreadPriority.BelowNormal,
        };
        // Media Foundation work belongs on an MTA thread; make it explicit rather than
        // relying on the runtime default for a fresh thread.
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    /// <summary>
    /// Signals the loop to stop and blocks until the file is finalised.
    /// </summary>
    /// <remarks>
    /// Throws only when nothing was recorded. A recording that failed after its first frame
    /// returns the part before the failure, marked <see cref="RecordingResult.Interrupted"/>.
    /// </remarks>
    public RecordingResult Stop()
    {
        // Closing the window can stop the recorder while a background stop is already waiting.
        Thread thread = (_started ? _thread : null) ?? throw new InvalidOperationException("No recording is in progress.");
        RequestStopAndWake();
        thread.Join();
        _thread = null;

        if (_failure is not null)
        {
            throw new InvalidOperationException("Recording failed.", _failure);
        }

        return _result ?? throw new InvalidOperationException("Recording produced no result.");
    }

    private void CaptureLoop(RecordingClock clock, VideoEncoderOptions options)
    {
        double initializationMs = 0, captureTotal = 0, captureMax = 0, encodeTotal = 0, encodeMax = 0;
        // Counted after the encoder took the frame; the clock counts a frame when it is claimed.
        long writtenFrames = 0;
        double lastWrittenMs = 0;
        RecordingFrameDelay? delay = null;

        RecordingResult CreateResult(
            (double RecordedMs, double PausedMs, int PauseCount) timeline,
            double finalizationMs,
            bool interrupted) => new(
                options.OutputPath,
                // The call that failed may have blocked for seconds that are not in the file.
                interrupted ? Math.Min(timeline.RecordedMs, lastWrittenMs + clock.FrameIntervalMs) : timeline.RecordedMs,
                options.Fps,
                writtenFrames,
                _grabber.Width,
                _grabber.Height)
            {
                Performance = new RecordingPerformance(initializationMs, captureTotal, captureMax, encodeTotal, encodeMax, finalizationMs)
                {
                    HighResolutionTimer = delay?.IsHighResolution == true,
                },
                CaptureFellBack = _grabber.FallbackReason is not null,
                PausedMs = timeline.PausedMs,
                PauseCount = timeline.PauseCount,
                Interrupted = interrupted,
                // What a recording that broke off still holds is read from its file.
                ExpectedAudio = interrupted ? null : _audioEncoderState == AudioEncoderState.Available,
                AudioDiagnostics = AudioDiagnostics,
            };

        try
        {
            delay = FrameDelayFactory();
            if (!delay.IsHighResolution)
            {
                _log.LogWarning("High-resolution frame timer unavailable; recording paces frames with Thread.Sleep");
            }

            // Create the encoder here, on this MTA capture thread, so the MF Sink Writer's
            // COM objects live in the same apartment that will write every frame.
            bool prepared = !_started;
            try
            {
                _encoder = _encoderFactory(options);
            }
            catch (Exception ex) when (prepared && !GiveUpPreparation())
            {
                // Start claimed this preparation while the encoder was opening. It cannot
                // open a new thread now, so give it its one fresh attempt on this MTA.
                // GiveUpPreparation closes the race with TryStartPrepared under _pauseGate.
                _log.LogWarning(ex, "The encoder failed to open during preparation; retrying for the pending start");
                prepared = false;
                _encoder = _encoderFactory(options);
            }

            ReadAudioState(options);
            if (prepared && !WaitForStart())
            {
                return; // Nobody recorded with it.
            }

            // Always execute one capture iteration after encoder initialisation. H.264 MFT
            // startup can occasionally take longer than a very short recording; if Stop was
            // requested during that startup, finalising with zero samples fails with
            // MF_E_SINK_NO_SAMPLES_PROCESSED (0xC00D4A44). One timestamp-zero frame produces a
            // valid short clip without blocking the UI thread while the encoder warms up.
            // The same rule holds for a pause requested during startup: the loop only parks
            // once that first frame exists.
            while (true)
            {
                if (ParkWhilePaused(clock.EmittedFrames > 0))
                {
                    KeepAwake(false);

                    // Never grab while paused, not even on the way out: a frame taken now would
                    // show the paused period at the timestamp where the recorded span ended.
                    if (_stopRequested)
                    {
                        break;
                    }

                    continue;
                }

                double elapsed = ActiveElapsedMs();
                if (clock.TryClaimFrame(elapsed, out double timestampMs))
                {
                    long phaseStarted = Stopwatch.GetTimestamp();
                    byte[] pixels = _grabber.GrabInto();
                    double captureMs = Stopwatch.GetElapsedTime(phaseStarted).TotalMilliseconds;
                    captureTotal += captureMs;
                    captureMax = Math.Max(captureMax, captureMs);
                    if (clock.EmittedFrames == 1)
                    {
                        // WGC opens asynchronously and the first grab may still wait seconds
                        // for its session/frame. Start the clip only once those pixels exist:
                        // otherwise the next timestamp includes that wait after the zero frame.
                        // A pause requested during startup still starts at zero and parks after
                        // this required first frame; Stop during startup still finalizes it.
                        lock (_pauseGate)
                        {
                            long epoch = _time.GetTimestamp();
                            Interlocked.Exchange(ref _recordingStarted, epoch);
                            StartAudio(epoch, options.Fps);
                        }
                        initializationMs = Stopwatch.GetElapsedTime(_startRequestedAt).TotalMilliseconds;
                    }
                    // Nobody has to touch the PC during a long recording, and a sleeping PC or a
                    // switched-off display would end up in the clip.
                    KeepAwake(true);
                    phaseStarted = Stopwatch.GetTimestamp();
                    var frame = new EncoderFrame(pixels, _grabber.Width, _grabber.Height, _grabber.Stride, timestampMs)
                    {
                        RepeatsPrevious = _grabber.FrameRepeated,
                    };
                    try
                    {
                        _encoder!.WriteFrame(frame);
                    }
                    catch (Exception ex) when (prepared && writtenFrames == 0)
                    {
                        // It has been waiting since the region was chosen. The PC may have slept or
                        // the display driver restarted; the recording starts all the same.
                        _log.LogWarning(ex, "The encoder opened ahead of the recording no longer works; opening it again");
                        prepared = false;
                        _encoder!.Dispose();
                        _encoder = _encoderFactory(options);
                        ReadReplacedAudioState(options);
                        _encoder.WriteFrame(frame);
                    }
                    Interlocked.Exchange(ref _lastVideoTimestamp100ns, (long)(timestampMs * 10_000));
                    writtenFrames++;
                    lastWrittenMs = timestampMs;
                    _hasRecordedFrames = true;
                    double encodeMs = Stopwatch.GetElapsedTime(phaseStarted).TotalMilliseconds;
                    encodeTotal += encodeMs;
                    encodeMax = Math.Max(encodeMax, encodeMs);
                }

                WriteReadyAudio();
                if (_stopRequested)
                {
                    break;
                }

                double wait = clock.MillisecondsUntilNextFrame(ActiveElapsedMs());
                if (wait > 0)
                {
                    delay.Wait(Math.Min(wait, MaxFrameWaitMs));
                }
            }

            (double RecordedMs, double PausedMs, int PauseCount) timeline = EndTimeline();
            FinishAudio();
            long finalizeStarted = Stopwatch.GetTimestamp();
            _encoder!.Complete();
            _result = CreateResult(
                timeline, Stopwatch.GetElapsedTime(finalizeStarted).TotalMilliseconds, interrupted: false);

            _log.LogInformation(
                "Recording finished: {Frames}/{ExpectedFrames} frame(s) over {Duration:0}ms; " +
                "dropped {DroppedFrames} ({DropRate:P1}), effective {EffectiveFps:0.0}fps; " +
                "paused {PauseCount} time(s) for {PausedMs:0}ms",
                _result.EmittedFrames,
                _result.ExpectedFrames,
                _result.DurationMs,
                _result.DroppedFrames,
                _result.DropRate,
                _result.EffectiveFps,
                _result.PauseCount,
                _result.PausedMs);
        }
        catch (Exception ex) when (GiveUpPreparation())
        {
            _log.LogWarning(ex, "Could not open the recording ahead of time; the start tries again");
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Recording loop failed after {Frames} frame(s)", writtenFrames);
            (double RecordedMs, double PausedMs, int PauseCount) timeline = EndTimeline();
            TryFinalizeAfterFailure();
            if (writtenFrames == 0)
            {
                _failure = ex;
            }
            else
            {
                // The recorded part cannot be recorded again. Hand it over even when finalising
                // failed too: the library decodes the file before it publishes anything.
                _result ??= CreateResult(timeline, finalizationMs: 0, interrupted: true);
            }
        }
        finally
        {
            // Dispose the encoder on THIS capture thread (same apartment it was created and
            // used in). Disposing MF COM objects from another thread would repeat the
            // cross-apartment fault. After this the reference is cleared so Dispose()/Stop()
            // on the caller thread never touch apartment-bound COM.
            try
            {
                _encoder?.Dispose();
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Encoder dispose on the capture thread failed");
            }
            finally
            {
                _encoder = null;
                KeepAwake(false);
                lock (_pauseGate)
                {
                    long endedAt = _time.GetTimestamp();
                    _pauses.End(RawElapsedMs(endedAt));
                    Interlocked.CompareExchange(ref _recordingEnded, endedAt, 0);
                    // Release anyone waiting for the loop to park; it never will again.
                    _captureParked = false;
                    Monitor.PulseAll(_pauseGate);
                }

                _grabber.Dispose();
                delay?.Dispose();
            }
        }
    }

    /// <summary>True when nothing has started yet; a start from now on opens everything itself.</summary>
    private bool GiveUpPreparation()
    {
        lock (_pauseGate)
        {
            return _preparationOver = !_started;
        }
    }

    /// <summary>Waits with everything open. False when the recorder is released without a start.</summary>
    private bool WaitForStart()
    {
        lock (_pauseGate)
        {
            while (!_started && !_stopRequested)
            {
                Monitor.Wait(_pauseGate);
            }

            return _started;
        }
    }

    /// <summary>
    /// Parks the loop while a pause is active. Returns <see langword="true"/> when the caller
    /// must not capture this iteration.
    /// </summary>
    private bool ParkWhilePaused(bool firstFrameWritten)
    {
        lock (_pauseGate)
        {
            bool park = firstFrameWritten && _pauses.IsPaused;
            if (_captureParked != park)
            {
                _captureParked = park;
                Monitor.PulseAll(_pauseGate);
            }

            if (park && !_stopRequested)
            {
                // No frame is grabbed or encoded while paused; the encoder idles with its
                // pending samples intact until Resume or Stop pulses the gate.
                Monitor.Wait(_pauseGate, PausedWaitMs);
            }

            return park;
        }
    }

    private void KeepAwake(bool awake)
    {
        if (_keepingAwake == awake)
        {
            return;
        }

        _keepingAwake = awake;
        RequestAwake(awake);
    }

    private double ActiveElapsedMs()
    {
        lock (_pauseGate)
        {
            return _pauses.ActiveElapsedMs(RawElapsedMs(_time.GetTimestamp()));
        }
    }

    /// <summary>
    /// Freezes the recorded timeline at the first call. Stopping while paused closes the open span
    /// here, so the recorded duration ends where the last recorded span ended.
    /// </summary>
    private (double RecordedMs, double PausedMs, int PauseCount) EndTimeline()
    {
        long endedAt = _time.GetTimestamp();
        lock (_pauseGate)
        {
            double rawEnd = RawElapsedMs(endedAt);
            _pauses.End(rawEnd);
            Interlocked.CompareExchange(ref _recordingEnded, endedAt, 0);
            _audio?.RequestStop(endedAt);
            return (_pauses.ActiveElapsedMs(rawEnd), _pauses.PausedMs(rawEnd), _pauses.PauseCount);
        }
    }

    /// <summary>Capture-session time since the first pixels became ready; zero before that.</summary>
    private double RawElapsedMs(long timestamp)
    {
        long started = Interlocked.Read(ref _recordingStarted);
        return started == 0 ? 0 : _time.GetElapsedTime(started, timestamp).TotalMilliseconds;
    }

    private void RequestStopAndWake()
    {
        _stopRequested = true;
        lock (_pauseGate)
        {
            _audio?.RequestStop(_time.GetTimestamp());
            Monitor.PulseAll(_pauseGate);
        }
    }

    private void TryFinalizeAfterFailure()
    {
        TryFinishAudioAfterFailure();
        try
        {
            _encoder?.Complete();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Encoder finalisation after failure also failed");
        }
    }

    /// <summary>
    /// Ends the capture thread. For a recording that was only prepared this waits until its file is
    /// free, which can take as long as opening the encoder did.
    /// </summary>
    public void Dispose() => Release(_started ? 2000 : Timeout.Infinite);

    private void Release(int timeoutMs)
    {
        // The encoder is created, used, completed AND disposed entirely on the capture
        // thread (see CaptureLoop's finally), so this only needs to make sure that
        // thread has finished; touching the MF COM objects from here would cross apartments.
        if (_thread is { IsAlive: true } thread)
        {
            RequestStopAndWake();
            thread.Join(timeoutMs);
        }
    }
}
