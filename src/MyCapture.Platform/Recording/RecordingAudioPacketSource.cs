using MyCapture.Core.Recording;

namespace MyCapture.Platform.Recording;

[Flags]
public enum RecordingAudioPacketFlags { None = 0, Silent = 1, Discontinuity = 2, TimestampError = 4 }

/// <summary>Native-rate, interleaved stereo floats. QPC is in WASAPI's 100 ns units.</summary>
public readonly record struct RecordingAudioPacket(ReadOnlyMemory<float> Stereo, int SampleRate,
    long DevicePosition, long Qpc100ns, RecordingAudioPacketFlags Flags = RecordingAudioPacketFlags.None);

/// <summary>Muted also stands for a volume of zero: some devices record what comes after their volume.</summary>
public enum RecordingAudioSourceEvent { Opened, Closed, OutputMuted, OutputAudible }

/// <summary>
/// Run owns every native object on its calling MTA thread. Cancellation requests release; it
/// must never marshal native release to the UI or video thread. Callbacks borrow their PCM.
/// A source instance is used for one generation, and disposed on that same thread.
/// Run returns before it is cancelled when the sound now comes out of another device or in
/// another format; the session then opens a new source. A device that fails throws.
/// </summary>
public interface IRecordingAudioPacketSource : IDisposable
{
    void Run(Action<RecordingAudioPacket> packet, Action<RecordingAudioSourceEvent> state,
        CancellationToken cancellationToken);
}

public delegate IRecordingAudioPacketSource RecordingAudioSourceFactory();

public sealed record RecordingAudioSourceDiagnostics(RecordingAudioSourceStatus Status,
    long OpenedObjects, long ActiveObjects, long Packets, long SilentPackets, long RejectedPackets,
    long OverflowFrames, long TimestampErrors, long Failures, double DriftPpm, string? LastFailure)
{
    public int PeakPendingCorrectedFrames { get; init; }
    /// <summary>Times the sound was picked up again at a new place, as after a spell without packets.</summary>
    public long Realignments { get; init; }
    /// <summary>The playback device itself is muted, or its volume is zero.</summary>
    public bool OutputMuted { get; init; }
}

public sealed record RecordingAudioDiagnostics(AudioEncoderState EncoderState,
    RecordingAudioSourceDiagnostics System, long OutputFrames, long SilentFrames,
    double SourceJoinWaitMs, int SourceThreadsStillRunning)
{
    public long LastVideoTimestamp100ns { get; init; } = -1;
    public bool AllSilence => OutputFrames > 0 && SilentFrames == OutputFrames;
    /// <summary>Unbroken silence up to the last frame written.</summary>
    public long TrailingSilentFrames { get; init; }
    public long EpochTimestamp { get; init; }
    public long TimestampFrequency { get; init; }
    public long ActiveSampleBudget { get; init; }
    public long StopElapsed100ns { get; init; }
    public long PaddingFrames { get; init; }
    public long TrimmedFrames { get; init; }
    public IReadOnlyList<RecordingAudioPauseInterval> PauseIntervals { get; init; } = [];
}

public readonly record struct RecordingAudioPauseInterval(long Start100ns, long End100ns);
