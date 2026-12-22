using MyCapture.Core.Settings;

namespace MyCapture.Core.Queue;

/// <summary>
/// The captures automatic cleanup would move to the Recycle Bin under other library limits.
/// </summary>
/// <param name="OverItemLimit">The oldest captures above the item limit.</param>
/// <param name="PastRetention">The images older than the retention period.</param>
/// <param name="Total">The captures in either group, each counted once.</param>
public readonly record struct CaptureRemovalPreview(int OverItemLimit, int PastRetention, int Total);

public sealed partial class CaptureQueue
{
    /// <summary>
    /// Counts what cleanup would remove if <paramref name="limits"/> were in effect. Reads only:
    /// the limits in use, the records and pending removals stay as they are. A capture that is
    /// open for editing counts, because cleanup takes it as soon as the editor lets go.
    /// </summary>
    public CaptureRemovalPreview PreviewAutomaticRemoval(QueueSettings limits, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(limits);
        var removable = new List<CaptureRecord>();
        int history = 0;
        CaptureRecord? newest = null;
        foreach (CaptureRecord record in _records)
        {
            if (record.FolderId is not null) continue;
            newest ??= record;
            history++;
            if (!record.IsPinned) removable.Add(record);
        }

        int excess = Math.Min(Math.Max(0, history - limits.MaxItems), removable.Count);
        CaptureRecord[] oldest = excess == 0 ? [] : removable.OrderBy(record => record.EvictionReference)
            .ThenBy(record => record.CreatedAt).Take(excess).ToArray();
        // Cleanup never takes the newest capture as its last one; see FindOldestUnpinned.
        if (excess > 0 && ReferenceEquals(oldest[^1], newest)) oldest = oldest[..^1];

        DateTimeOffset cutoff = now - CaptureRetention.TimeToLive(limits);
        var removed = oldest.ToHashSet();
        int expired = 0;
        foreach (CaptureRecord record in removable)
        {
            if (!record.IsImage || record.RetentionReference > cutoff) continue;
            expired++;
            removed.Add(record);
        }
        return new CaptureRemovalPreview(oldest.Length, expired, removed.Count);
    }
}
