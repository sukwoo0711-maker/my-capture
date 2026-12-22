using Microsoft.Extensions.Logging;

namespace MyCapture.Core.Queue;

public sealed partial class CaptureQueue
{
    // A capture saved meanwhile waits behind one batch at most.
    private const int StoredTextBatch = 16;

    /// <summary>How many captures keep the text recognised in them.</summary>
    public int CountStoredText() => _records.Count(record => record.HasOcrText);

    /// <summary>
    /// Deletes the text recognised in the captures from the index, from each capture's metadata and from
    /// the previous copy kept beside both (<c>.bak</c>). The background writer does it a few captures at a
    /// time. A capture whose metadata cannot be written keeps its text and stays in
    /// <see cref="CountStoredText"/>, and so do the captures not reached yet when the app closes. Returns
    /// how many captures no longer keep text.
    /// </summary>
    public async Task<int> DeleteStoredTextAsync(CancellationToken cancellationToken = default)
    {
        int deleted = 0;
        var kept = new HashSet<Guid>();
        while (await DeleteStoredTextBatchAsync(kept, cancellationToken) is { } batch) deleted += batch;
        // The previous copy of the index still names the text of the last batch.
        await SaveAsync();
        return deleted;
    }

    /// <returns>Null when no capture is left to clear.</returns>
    private async Task<int?> DeleteStoredTextBatchAsync(HashSet<Guid> kept, CancellationToken cancellationToken)
    {
        using CaptureWriteReservation reservation = await ReservePublicationAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        CaptureRecord[] records = _records
            .Where(record => record.HasOcrText && !kept.Contains(record.Id) && !IsRemovalPending(record.Id))
            .Take(StoredTextBatch).ToArray();
        if (records.Length == 0) return null;
        IDisposable[] leases = Array.ConvertAll(records, record => AcquireEvictionLease(record.Id));
        try
        {
            OcrState[] before = Array.ConvertAll(records, record =>
                new OcrState(record.OcrText, record.OcrLanguage, record.OcrQuality, record.OcrContentRevision));
            foreach (CaptureRecord record in records)
                (record.OcrText, record.OcrLanguage, record.OcrQuality, record.OcrContentRevision) = default(OcrState);
            long[] stamps = Array.ConvertAll(records, record => record.OcrWriteStamp);
            var unwritten = new Dictionary<string, Exception>(StringComparer.Ordinal);
            DetachedWrite[] metadata;
            Task publication;
            lock (_writeGate)
            {
                metadata = Array.ConvertAll(records, DetachedMetaWrite);
                // Twice: the first write makes the text the previous copy, and the second replaces that.
                publication = EnqueuePublication(reservation, [.. metadata, .. metadata, .. DetachedIndexWrites()], writeFile: Write);
            }
            bool indexed = false;
            try
            {
                await publication;
                indexed = true;
            }
            finally
            {
                for (int index = 0; index < records.Length; index++)
                {
                    if (indexed && !unwritten.ContainsKey(metadata[index].Path)) continue;
                    kept.Add(records[index].Id);
                    if (unwritten.TryGetValue(metadata[index].Path, out Exception? failure))
                        _log.LogWarning(failure, "Could not delete the recognised text of capture {Id}", records[index].Id);
                    // Text recognised or cleared again meanwhile is newer than this.
                    if (records[index].OcrWriteStamp == stamps[index])
                        (records[index].OcrText, records[index].OcrLanguage, records[index].OcrQuality,
                            records[index].OcrContentRevision) = before[index];
                }
            }
            return records.Length - unwritten.Count;

            void Write(string path, ReadOnlyMemory<byte> content)
            {
                // One capture in use elsewhere does not keep the text of the others. A failed index stops all.
                try { WritePublicationBytes(path, content); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && metadata.Any(file => file.Path == path))
                {
                    unwritten[path] = ex;
                }
            }
        }
        finally
        {
            foreach (IDisposable lease in leases) lease.Dispose();
        }
    }
}
