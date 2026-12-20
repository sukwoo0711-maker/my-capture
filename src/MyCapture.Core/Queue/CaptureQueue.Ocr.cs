using MyCapture.Core.Settings;

namespace MyCapture.Core.Queue;

public readonly record struct OcrCacheEntry(
    Guid Id, long Revision, string Text, string? Language, OcrQuality Quality);

public sealed partial class CaptureQueue
{
    /// <summary>Set by the persistence owner for unresolved journals and in-flight image writes.</summary>
    public Func<Guid, bool>? IsOcrBlocked { get; set; }

    // Only automatic indexing uses this path. A manual OCR completed while recognition
    // was running wins, even if it used the same generation and language.
    public async Task<int> CacheMissingOcrAsync(IReadOnlyList<OcrCacheEntry> entries,
        CancellationToken cancellationToken = default)
    {
        if (entries.Count == 0) return 0;
        using var reservation = await ReservePublicationAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var leases = new List<IDisposable>();
        var updates = new List<(CaptureRecord Record, OcrCacheEntry Entry, OcrState Before, long Stamp)>();
        var seen = new HashSet<Guid>();
        try
        {
            foreach (var entry in entries)
            {
                CaptureRecord? record = Find(entry.Id);
                if (record is null || !record.IsImage || record.HasCurrentOcrIndex
                    || record.ContentRevision != entry.Revision || !seen.Add(entry.Id)
                    || IsRemovalPending(entry.Id) || IsOcrBlocked?.Invoke(entry.Id) == true) continue;
                leases.Add(AcquireEvictionLease(entry.Id));
                updates.Add((record, entry, new(record.OcrText, record.OcrLanguage,
                    record.OcrQuality, record.OcrContentRevision), unchecked(record.OcrWriteStamp + 1)));
            }
            if (updates.Count == 0) return 0;
            foreach (var (record, entry, _, _) in updates)
            {
                record.OcrText = entry.Text;
                record.OcrLanguage = entry.Language;
                record.OcrQuality = entry.Quality;
                record.OcrContentRevision = entry.Revision;
            }

            try
            {
                await PublishMetadataBatchAsync(updates.Select(update => update.Record), reservation);
            }
            catch (Exception publicationError)
            {
                // A queued save can have observed these fields. Restore only our own
                // generation, leaving newer edits/manual recognition and other fields alone.
                var restore = new List<CaptureRecord>();
                foreach (var (record, entry, before, stamp) in updates)
                {
                    if (record.OcrWriteStamp != stamp || record.ContentRevision != entry.Revision || record.OcrContentRevision != entry.Revision
                        || record.OcrText != entry.Text || record.OcrLanguage != entry.Language
                        || record.OcrQuality != entry.Quality) continue;
                    (record.OcrText, record.OcrLanguage, record.OcrQuality, record.OcrContentRevision) = before;
                    restore.Add(record);
                }
                try { await CorrectMetadataBatchAsync(restore); }
                catch (Exception repairError)
                {
                    throw new AggregateException("OCR publication and repair failed.", publicationError, repairError);
                }
                throw;
            }
            return updates.Count;
        }
        finally
        {
            foreach (var lease in leases) lease.Dispose();
        }
    }

    private readonly record struct OcrState(string? Text, string? Language, OcrQuality? Quality, long? Revision);
}
