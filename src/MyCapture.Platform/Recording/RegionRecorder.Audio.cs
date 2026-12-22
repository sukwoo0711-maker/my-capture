using Microsoft.Extensions.Logging;
using MyCapture.Core.Recording;

namespace MyCapture.Platform.Recording;

/// <summary>
/// The recorder's optional sound. A silent recording creates none of it - no device, thread,
/// buffer or second stream - and every method here returns at once.
/// </summary>
/// <remarks>
/// The capture thread writes both streams. Each frame goes to the encoder as soon as it is
/// grabbed, exactly as in a silent recording, and the sound follows a little later, when packets
/// that were still on their way have arrived. The file writer interleaves the two.
/// </remarks>
public sealed partial class RegionRecorder
{
    private readonly RecordingAudioSourceFactory? _audioSourceFactory;
    private RecordingAudioSession? _audio;
    private AudioEncoderState _audioEncoderState;
    private bool _audioRequested, _systemAudioEnabled;
    private long _lastVideoTimestamp100ns = -1;
    private long _frameDuration100ns;

    public RecordingAudioDiagnostics AudioDiagnostics =>
        (_audio?.Snapshot() ?? RecordingAudioSession.InactiveSnapshot(_audioEncoderState, _systemAudioEnabled)) with
        {
            LastVideoTimestamp100ns = Interlocked.Read(ref _lastVideoTimestamp100ns),
        };

    /// <summary>Turns the sound of a recording that started with it off and on; never adds it to a silent one.</summary>
    public bool SetSystemAudio(bool enabled)
    {
        lock (_pauseGate)
        {
            if (_stopRequested || !_audioRequested) return false;
            _systemAudioEnabled = enabled;
            _audio?.SetEnabled(enabled);
            return true;
        }
    }

    private void ResetAudio(bool requested)
    {
        _audio = null;
        _audioEncoderState = AudioEncoderState.Disabled;
        _audioRequested = _systemAudioEnabled = requested;
        Interlocked.Exchange(ref _lastVideoTimestamp100ns, -1);
    }

    private void ReadAudioState(VideoEncoderOptions options) =>
        _audioEncoderState = options.Audio is null ? AudioEncoderState.Disabled
            : _encoder is IAudioVideoEncoder encoder ? encoder.AudioState : AudioEncoderState.Unavailable;

    /// <summary>
    /// For an encoder that takes the place of one opened ahead of the start, when the first frame is
    /// already there: sound that only one of the two can write starts or ends here.
    /// </summary>
    private void ReadReplacedAudioState(VideoEncoderOptions options)
    {
        ReadAudioState(options);
        RecordingAudioSession? unwritable = null;
        lock (_pauseGate)
        {
            if (_audioEncoderState != AudioEncoderState.Available) (unwritable, _audio) = (_audio, null);
            else if (_audio is null) StartAudio(Interlocked.Read(ref _recordingStarted), options.Fps);
        }
        unwritable?.Dispose();
    }

    /// <summary>Called at the first frame with the pause gate held, so both streams start at its time.</summary>
    private void StartAudio(long epoch, int fps)
    {
        if (_audioEncoderState != AudioEncoderState.Available) return;
        _frameDuration100ns = RecordingAudioFormat.TicksPerSecond / fps;
        _audio = new RecordingAudioSession(epoch, _time.TimestampFrequency, _audioSourceFactory, _time,
            initiallyPaused: _pauses.IsPaused || _stopRequested, enabled: _systemAudioEnabled);
        if (_stopRequested) _audio.RequestStop(epoch);
    }

    private void WriteReadyAudio()
    {
        if (_audio is null) return;
        long arrived100ns = (long)(ActiveElapsedMs() * 10_000)
            - RecordingAudioSession.CaptureLookbehindMilliseconds * 10_000L;
        // Never past the picture written so far: the last frame decides where the file ends.
        WriteAudioThrough(Math.Min(arrived100ns, VideoEnd100ns));
    }

    /// <summary>
    /// Ends both streams together after the session has stopped listening. The last frame lasts
    /// one frame interval; whatever it lasts beyond the stop is silence.
    /// </summary>
    private void FinishAudio()
    {
        if (_audio is null) return;
        _audio.JoinSource();
        WriteAudioThrough(VideoEnd100ns);
    }

    /// <summary>A recording that broke off keeps the sound that belongs to the picture already written.</summary>
    private void TryFinishAudioAfterFailure()
    {
        if (_audio is null) return;
        try
        {
            _audio.RequestStop(_time.GetTimestamp());
            FinishAudio();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "The sound of a failed recording could not be finished");
        }
    }

    private long VideoEnd100ns => _lastVideoTimestamp100ns < 0 ? 0 : _lastVideoTimestamp100ns + _frameDuration100ns;

    private void WriteAudioThrough(long time100ns)
    {
        long end = RecordingAudioFormat.SampleAt100ns(Math.Max(0, time100ns));
        while (_audio!.OutputFrames < end)
        {
            RecordingAudioBlock block = _audio.RenderNext(end);
            ((IAudioVideoEncoder)_encoder!).WriteAudio(block);
            _audio.Commit(block);
        }
    }
}
