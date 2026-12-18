using MyCapture.App.Pinning;
using MyCapture.Core.Queue;

namespace MyCapture.App.Editing;

/// <summary>One saved image in this process. Never retain pixels or read another app's clipboard.</summary>
internal sealed record ClipboardCapture(Guid Id, long Revision)
{
    private sealed record Entry(ClipboardCapture Capture, uint Sequence);
    private static readonly object Gate = new();
    private static Entry? _last;

    internal static ClipboardCapture From(CaptureRecord record) => new(record.Id, record.ContentRevision);

    internal static ClipboardCapture? Current => AtVersion(ClipboardWriter.GetVersion());

    internal static ClipboardCapture? AtVersion(uint sequence)
    {
        Entry? last = Volatile.Read(ref _last);
        return last is not null && ClipboardAvailability.SameImage(last.Sequence, sequence) ? last.Capture : null;
    }

    // A clipboard message may arrive before the STA returns from OLE, or before the
    // editor's parallel save completes. Notify the gallery once both are known.
    internal static event Action? Published;

    internal void Publish(uint sequence)
    {
        if (sequence == 0) return;
        lock (Gate)
        {
            if (!ClipboardAvailability.SameImage(sequence, ClipboardWriter.GetVersion())) return;
            Volatile.Write(ref _last, new Entry(this, sequence));
        }
        Published?.Invoke();
    }
}
