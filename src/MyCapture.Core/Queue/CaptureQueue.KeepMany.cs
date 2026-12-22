namespace MyCapture.Core.Queue;

public sealed partial class CaptureQueue
{
    /// <summary>
    /// Keeps or releases several captures as one change: one ordered job with a single index snapshot,
    /// and one step to undo. Returns how many changed; a failed write changes none.
    /// </summary>
    public async Task<int> SetLibraryPinsAsync(IEnumerable<Guid> ids, bool kept, CancellationToken cancellationToken = default)
    {
        Guid[] selected = ids.Distinct().ToArray();
        await _batchTagMutationGate.WaitAsync(cancellationToken);
        var leases = new List<IDisposable>();
        try
        {
            using CaptureWriteReservation reservation = await ReservePublicationAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var records = new List<CaptureRecord>();
            foreach (Guid id in selected)
            {
                if (Find(id) is not { } record || IsRemovalPending(id) || record.IsManuallyPinned == kept) continue;
                leases.Add(AcquireEvictionLease(id));
                records.Add(record);
            }
            if (records.Count == 0) return 0;
            MetadataState[] before = records.Select(record => new MetadataState(record.Id, Pin: !kept)).ToArray();
            MetadataState[] after = records.Select(record => new MetadataState(record.Id, Pin: kept)).ToArray();
            DateTimeOffset[] times = records.Select(record => record.UpdatedAt).ToArray();
            DateTimeOffset now = DateTimeOffset.Now;
            for (int i = 0; i < records.Count; i++)
            {
                after[i].Apply(records[i]);
                records[i].UpdatedAt = now;
            }
            try { await PublishMetadataBatchAsync(records, reservation); }
            catch
            {
                for (int i = 0; i < records.Count; i++)
                {
                    before[i].Apply(records[i]);
                    if (records[i].UpdatedAt == now) records[i].UpdatedAt = times[i];
                }
                await CorrectMetadataBatchAsync(records);
                throw;
            }
            LibraryUndo.Record(LibraryUndoKind.Pin, () => RestoreMetadataAsync(before, after));
            UpdatePinPressureFlag();
            return records.Count;
        }
        finally
        {
            foreach (IDisposable lease in leases) lease.Dispose();
            _batchTagMutationGate.Release();
        }
    }
}
