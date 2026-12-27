using System.Buffers;
using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using MyCapture.Core.Serialization;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;

namespace MyCapture.Core.Queue;

/// <summary>
/// Serialised form of the index file.
/// </summary>
internal sealed class CaptureIndexFile
{
    // Import provenance is additive: 4.1.5 can read schema 2 and ignore these optional fields.
    public int SchemaVersion { get; set; } = 2;

    public List<CaptureRecord> Records { get; set; } = [];

    /// <summary>
    /// The captures folder these records are in. 6.6.0 and earlier neither write nor keep it, so an
    /// index they saved makes the next start look through the folder once.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CapturesRoot { get; set; }

    /// <summary>The drive and directory that path led to, see <see cref="DirectoryIdentity"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CapturesRootIdentity { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CaptureFolderState? FolderState { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? SavedSearches { get; set; }
}

/// <summary>
/// Reports an eviction so the caller can delete the backing files.
/// </summary>
public sealed record CaptureEvictedEventArgs(CaptureRecord Record, string Reason);

public sealed record CaptureBatchRemovalResult(int RemovedCount, int CleanupPendingCount)
{
    /// <summary>Captures kept because Windows could not move them to the Recycle Bin.
    /// They are removed only by a separately confirmed permanent deletion.</summary>
    public IReadOnlyList<Guid> RecycleUnavailableIds { get; init; } = [];
}

/// <summary>
/// The persistent capture queue.
/// </summary>
/// <remarks>
/// <para>
/// Neither Snipaste nor AlCapture retains a re-openable history across restarts;
/// this type is the product's central differentiator. It keeps a bounded, ordered set
/// of captures alive between sessions, and every capture stays re-editable because
/// its annotation layer is stored beside it.
/// </para>
/// <para>
/// Ordering is newest-created-first for gallery display. Eviction uses least-recent activity
/// (<see cref="CaptureRecord.UpdatedAt"/>) so a capture the user just re-edited is not the one
/// that disappears when the item cap is reached.
/// </para>
/// <para>
/// Eviction is enforced on insert against the item cap only; the image retention period removes
/// captures by age. Total bytes never select a capture for removal: the library keeps captures by
/// count and age and removes the oldest first, however much disk they use.
/// <see cref="QueueSettings.MaxBytes"/> stays in the settings file for older versions and is not read here.
/// </para>
/// <para>
/// Pinned records are never evicted. If pins alone exceed the item cap the queue stops
/// evicting rather than breaking the user's explicit instruction, and reports the
/// condition so the UI can say so.
/// </para>
/// </remarks>
public sealed partial class CaptureQueue
{
    private static readonly JsonSerializerOptions SerializerOptions = JsonDefaults.Compact;

    private static readonly JsonSerializerOptions MetaSerializerOptions = JsonDefaults.Readable;

    // The writer settings JsonSerializer derives from these options for SerializeToUtf8Bytes, so the
    // index and the metadata keep their bytes (EveryEntryPoint_WritesTheBytesOfTheStringWriter holds this).
    private static readonly JsonWriterOptions IndexWriterOptions = WriterOptions(SerializerOptions);

    private static readonly JsonWriterOptions MetaWriterOptions = WriterOptions(MetaSerializerOptions);

    // Up to this many OCR characters, escaped (six bytes each at most) with the writer's three-times
    // look-ahead, the metadata fits a buffer of SmallMetaBytes.
    private const int SmallMetaOcrChars = 100;

    private const int SmallMetaBytes = 4 * 1024;

    private readonly AppPaths _paths;
    private readonly ILogger<CaptureQueue> _log;
    private readonly BatchRecordCollection _records = [];
    private readonly Lock _writeGate = new();
    private readonly SemaphoreSlim _publicationSlots = new(8, 8);
    private Task _publicationTail = Task.CompletedTask;
    // The last queued job while it is nothing but new captures, so that the next one can still join it.
    private NewCaptureGroup? _newCaptures;
    // Length of the index last written or loaded; sizes the next index buffer (#221).
    private int _lastIndexLength;
    // The copy each record had in its last publication, reused while the record's values are the
    // same, so a publication copies only the records that changed (#221). Under _writeGate.
    private readonly Dictionary<CaptureRecord, CaptureRecord> _publicationCopies = new(ReferenceEqualityComparer.Instance);
    internal Action<string, string>? BeforePublicationWriteForTest { get; set; }

    /// <summary>Called on the writer thread when another program holds the file being replaced, before the wait.</summary>
    internal Action<string>? PublicationRetriedForTest { get; set; }

    /// <summary>
    /// Called on the writer thread right after it serializes the index, with the bytes that thread
    /// allocated for it and the index length: the allocation contract of #221.
    /// </summary>
    internal Action<long, int>? IndexSerializedForTest { get; set; }

    /// <summary>The same for each metadata file the writer serializes.</summary>
    internal Action<long, int>? MetaSerializedForTest { get; set; }
    private readonly object _evictionLeaseGate = new();
    private readonly Dictionary<Guid, int> _evictionLeaseCounts = [];
    private int _evictionSuspensionCount;

    private QueueSettings _limits;
    private long _totalBytes;

    public CaptureQueue(AppPaths paths, QueueSettings limits, ILogger<CaptureQueue> log)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _log = log ?? throw new ArgumentNullException(nameof(log));

        Records = new ReadOnlyObservableCollection<CaptureRecord>(_records);
        SavedSearches = new(_savedSearches);
    }

    /// <summary>
    /// Retained captures, newest first.
    /// </summary>
    public ReadOnlyObservableCollection<CaptureRecord> Records { get; }

    public int Count => _records.Count;

    public long TotalBytes => _totalBytes;

    public int HistoryCount => _records.Count(record => record.FolderId is null);
    public long HistoryBytes => _records.Where(record => record.FolderId is null)
        .Aggregate(0L, (sum, record) => SaturatingAdd(sum, record.TotalBytes));
    public long FolderBytes => _records.Where(record => record.FolderId is not null)
        .Aggregate(0L, (sum, record) => SaturatingAdd(sum, record.TotalBytes));

    /// <summary>
    /// Folder size above which the library notes that folder items are never removed automatically:
    /// 5 GiB, the storage figure new installations were shown before the byte cap was removed.
    /// </summary>
    public const long LargeFolderStorageBytes = 5L * 1024 * 1024 * 1024;

    /// <summary>Information only: removal never looks at bytes, and folder items are never removed automatically.</summary>
    public bool IsFolderStorageLarge => FolderBytes > LargeFolderStorageBytes;

    /// <summary>
    /// True when pinned records plus the protected current capture exceed the item cap,
    /// so eviction can no longer bring the queue back within it without data loss.
    /// </summary>
    public bool IsOverCapacityDueToPins { get; private set; }

    /// <summary>
    /// Raised for each evicted record. The handler is responsible for deleting files.
    /// </summary>
    /// <remarks>
    /// File deletion is not performed here so that the queue stays a pure in-memory
    /// index with one serialisation concern, and so a deletion failure cannot leave
    /// the index and the filesystem disagreeing about what exists.
    /// </remarks>
    public event EventHandler<CaptureEvictedEventArgs>? Evicted;

    /// <summary>
    /// Temporarily excludes a record from capacity eviction while an editor or persistence
    /// transaction owns it. Leases are reference-counted so a window-level edit lease and a
    /// short finalisation lease can safely overlap.
    /// </summary>
    public IDisposable AcquireEvictionLease(Guid id)
    {
        lock (_evictionLeaseGate)
        {
            if (_removalReservations.Contains(id)) throw new IOException("The capture is being moved to the Recycle Bin.");
            _evictionLeaseCounts.TryGetValue(id, out int count);
            _evictionLeaseCounts[id] = checked(count + 1);
        }

        return new EvictionLease(this, id);
    }

    /// <summary>
    /// Defers all capacity eviction until the returned scope is disposed. Startup uses this
    /// while crash journals are recovered so an over-capacity load cannot delete a record's
    /// rollback files before persistence has inspected them.
    /// </summary>
    public IDisposable SuspendEviction()
    {
        _ = Interlocked.Increment(ref _evictionSuspensionCount);
        return new EvictionSuspension(this);
    }

    public void UpdateLimits(QueueSettings limits)
    {
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        if (_folderStateActivated && _limits.DefaultCaptureFolderId is { } folderId && FindFolder(folderId) is null)
            _limits.DefaultCaptureFolderId = null;
        EnforceLimits();
        if (_folderStateActivated) Save();
    }

    /// <summary>Expires managed history in creation order. Pins and active editors retain ownership.
    /// Explicit exports live outside the managed capture directories and are never visited.</summary>
    public int ExpireHistory(DateTimeOffset now)
    {
        if (Volatile.Read(ref _evictionSuspensionCount) > 0)
        {
            return 0;
        }

        TimeSpan ttl = CaptureRetention.TimeToLive(_limits);
        CaptureRecord[] expired = _records
            .Where(record => record.IsImage && record.RetentionReference <= now - ttl
                             && !record.IsPinned && record.FolderId is null && !IsEvictionLeased(record.Id))
            .OrderBy(record => record.RetentionReference)
            .ToArray();
        if (PrepareRemoval is not null && ScheduleAutomaticRemoval is not null)
        {
            if (expired.Length > 0) ScheduleAutomaticRemoval(expired.Select(record => record.Id).ToArray(), "retention-age");
            return 0; // The asynchronous transaction publishes its actual completed count.
        }
        foreach (CaptureRecord record in expired)
        {
            if (PrepareRemoval is not null)
            {
                TryRemoveRecoverably(record, "retention-age");
                continue;
            }
            _records.Remove(record);
            _totalBytes = Math.Max(0, _totalBytes - record.TotalBytes);
            Evicted?.Invoke(this, new CaptureEvictedEventArgs(record, "retention-age"));
        }

        if (expired.Length > 0)
        {
            UpdatePinPressureFlag();
            Save();
        }
        return expired.Count(record => Find(record.Id) is null);
    }

    /// <summary>
    /// Loads the index, falling back to rebuilding it from the capture directories.
    /// </summary>
    public void Load()
    {
        EnsureMigrationCanLoad();
        _paths.EnsureCreated();
        AtomicFile.CleanUpTemp(_paths.IndexFile);
        RemoveExpiredIndexCopy();

        CaptureIndexFile? acceptedIndex = null;
        string? text = AtomicFile.ReadAllTextWithRecovery(
            _paths.IndexFile,
            candidate =>
            {
                if (!TryParseIndex(candidate, out CaptureIndexFile? parsed)) return false;
                acceptedIndex = parsed;
                return true;
            },
            out bool fromBackup);

        string? folderIdentity = DirectoryIdentity.TryRead(_paths.CapturesRoot);
        List<CaptureRecord> records;
        CaptureFolderState? loadedFolderState = null;
        int listedCount = 0;
        bool folderMayHoldMore = false;
        bool folderRead;
        RestoreSavedSearches(null);

        if (text is not null && acceptedIndex is { } index)
        {
            // Hangul takes three bytes a character, so the byte count sizes the first index buffer.
            Volatile.Write(ref _lastIndexLength, Encoding.UTF8.GetByteCount(text));
            records = index.Records;
            loadedFolderState = index.FolderState;
            RestoreSavedSearches(index.SavedSearches);
            listedCount = records.Count;
            HashSet<Guid> indexedIds = records.Select(record => record.Id).ToHashSet();
            // A v1 build did not understand video records and could rewrite index.json without
            // them. On the first v2 load, merge every durable meta sidecar once, and do the same
            // when the index may not list what this folder holds; every other load keeps the fast
            // pending-only startup path.
            folderMayHoldMore = FolderMayHoldMore(index, folderIdentity);
            bool addUnlisted = folderMayHoldMore || fromBackup || index.SchemaVersion == 1;
            foreach (CaptureRecord recovered in RebuildFromDisk(
                         out folderRead, pendingOnly: !addUnlisted, addUnlisted ? StaysClosed(records) : null))
            {
                if (indexedIds.Add(recovered.Id))
                {
                    records.Add(recovered);
                    if (folderMayHoldMore) continue; // counted together below
                    _log.LogWarning(
                        "Recovered unindexed capture {Id} from its durable sidecar",
                        recovered.Id);
                }
            }
        }
        else
        {
            if (File.Exists(_paths.IndexFile))
            {
                _log.LogWarning("Capture index unreadable; rebuilding from capture directories");
            }

            records = RebuildFromDisk(out folderRead);
        }

        // Drop records whose files are gone. This happens when a user clears the
        // capture folder by hand, and a phantom entry produces a broken thumbnail
        // that looks like data loss.
        // The checks only read each record's stored path and the file system, so they run in
        // parallel; the warnings, and any failure, follow afterwards in record order.
        ParallelOutcome<bool?>[] present = ParallelFileScan.InspectEach(records, record =>
        {
            if (!TryResolveDirectory(record, out string directory))
            {
                return (bool?)null;
            }

            string primaryFile = record.IsVideo
                ? CaptureFileNames.VideoSource
                : CaptureFileNames.Original;
            return File.Exists(Path.Combine(directory, primaryFile));
        });
        var kept = new List<CaptureRecord>(records.Count);
        var returned = new List<CaptureRecord>();
        int missing = 0;
        for (int i = 0; i < records.Count; i++)
        {
            bool? exists = present[i].GetValue();
            if (exists is null)
            {
                _log.LogWarning(
                    "Dropped capture {Id} because its storage path escaped the captures root",
                    records[i].Id);
            }

            if (exists is true)
            {
                kept.Add(records[i]);
                if (folderMayHoldMore && i >= listedCount) returned.Add(records[i]);
            }
            else if (i < listedCount)
            {
                missing++;
            }
        }

        if (missing > 0) KeepIndexOfMissingCaptures(text!, missing);
        bool complete = folderRead && missing == 0;
        _listedFolder = complete ? _paths.CapturesRoot : null;
        _listedFolderIdentity = complete ? folderIdentity : null;

        records = kept
            .OrderByDescending(r => r.CreatedAt)
            .ToList();

        RestoreFolderState(loadedFolderState, records);
        _records.Clear();
        foreach (CaptureRecord record in records)
        {
            _records.Add(record);
        }
        // Copies of the records this load replaced would only hold their text alive.
        lock (_writeGate) _publicationCopies.Clear();
        KeepReturnedCaptures(returned);

        RecalculateTotalBytes();
        ResumeAfterMigrationLoad();
        EnforceLimits();

        _log.LogInformation(
            "Capture queue loaded: {Count} records, {Megabytes:0.0} MB",
            _records.Count,
            _totalBytes / 1024.0 / 1024.0);
    }

    /// <summary>
    /// Inserts <paramref name="record"/> at the head and enforces the caps.
    /// </summary>
    public void Add(CaptureRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (string.IsNullOrEmpty(record.RelativeDirectory))
        {
            record.RelativeDirectory = BuildRelativeDirectory(record.Id, record.CreatedAt);
        }

        if (!TryResolveDirectory(record, out _))
        {
            throw new ArgumentException(
                "The capture directory must be a descendant of the configured captures root.",
                nameof(record));
        }

        PrepareNewCaptureFolder(record);
        _records.Insert(0, record);
        _totalBytes += record.TotalBytes;

        EnforceLimits();
    }

    public bool Remove(Guid id)
    {
        CaptureRecord? record = Find(id);
        if (record is null || IsEvictionLeased(id))
        {
            return false;
        }

        if (PrepareRemoval is not null) return TryRemoveRecoverably(record, "manual");

        _records.Remove(record);
        _totalBytes -= record.TotalBytes;
        if (_totalBytes < 0)
        {
            _totalBytes = 0;
        }

        Evicted?.Invoke(this, new CaptureEvictedEventArgs(record, "manual"));
        UpdatePinPressureFlag();
        return true;
    }

    /// <summary>
    /// Owner-context batch removal with one collection reset and one durable index write.
    /// Admission precedes readiness/lease validation. Manual removal includes pins and videos.
    /// Only this API delivers Evicted on the disk worker, after index durability; handlers must
    /// not touch UI. The existing synchronous Remove contract is unchanged.
    /// </summary>
    public async Task<CaptureBatchRemovalResult> RemoveManyAsync(IEnumerable<Guid> ids, Func<Guid, bool>? canRemove = null,
        CancellationToken cancellationToken = default)
    {
        if (PrepareRemoval is not null)
            return await RemoveManyRecoverablyAsync(ids, canRemove, cancellationToken);
        Guid[] requested = ids.Distinct().ToArray();
        using CaptureWriteReservation reservation = await ReservePublicationAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        List<CaptureRecord> removed;
        lock (_evictionLeaseGate)
        {
            removed = _records.Where(r => requested.Contains(r.Id)
                && !_evictionLeaseCounts.ContainsKey(r.Id) && (canRemove?.Invoke(r.Id) ?? true)).ToList();
            if (removed.Count == 0) return new(0, 0);
            _records.ReplaceWith(_records.Except(removed).ToArray());
            _totalBytes = Math.Max(0, _totalBytes - removed.Sum(r => r.TotalBytes));
            UpdatePinPressureFlag();
        }
        Task publication;
        int cleanupPending = 0;
        lock (_writeGate)
        {
            publication = EnqueuePublication(reservation, DetachedIndexWrites(), () =>
            {
                foreach (CaptureRecord record in removed)
                {
                    try
                    {
                        // Revalidate ownership/reparse boundaries immediately before the handler.
                        if (!TryResolveDirectory(record, out _)) { cleanupPending++; continue; }
                        Evicted?.Invoke(this, new CaptureEvictedEventArgs(record, "manual-batch"));
                        if (!TryResolveDirectory(record, out string directory) || Directory.Exists(directory)) cleanupPending++;
                    }
                    catch (Exception ex)
                    {
                        cleanupPending++;
                        _log.LogWarning(ex, "Could not clean up removed capture {Id}", record.Id);
                    }
                }
            });
        }
        try { await publication; }
        catch (Exception originalFailure)
        {
            // Restore only this operation's missing records. Adds/edits that happened while
            // disk was pending survive; a corrective FIFO snapshot follows any newer saves.
            CaptureRecord[] restore = removed.Where(r => Find(r.Id) is null).ToArray();
            _records.ReplaceWith(_records.Concat(restore).OrderByDescending(r => r.CreatedAt).ToArray());
            _totalBytes += restore.Sum(r => r.TotalBytes);
            UpdatePinPressureFlag();
            Task correction;
            lock (_writeGate)
                correction = EnqueuePublication(null, DetachedIndexWrites());
            try { await correction; }
            catch (Exception correctionFailure)
            {
                throw new AggregateException("Batch deletion and its corrective index write both failed; files were retained.",
                    originalFailure, correctionFailure);
            }
            throw;
        }
        return new(removed.Count, cleanupPending);
    }

    private sealed class BatchRecordCollection : ObservableCollection<CaptureRecord>
    {
        internal void ReplaceWith(IReadOnlyList<CaptureRecord> records)
        {
            Items.Clear();
            foreach (CaptureRecord record in records) Items.Add(record);
            OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(
                System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
        }
    }

    public CaptureRecord? Find(Guid id) => _records.FirstOrDefault(r => r.Id == id);

    public bool TogglePin(Guid id)
    {
        if (IsRemovalPending(id)) throw new IOException("The capture is being moved to the Recycle Bin.");
        CaptureRecord? record = Find(id);
        if (record is null)
        {
            return false;
        }

        bool pinned = !record.IsManuallyPinned;
        if (record.FolderId is not null) record.FolderPinBeforeAssignment = pinned;
        else record.IsPinned = pinned;
        record.UpdatedAt = DateTimeOffset.Now;

        // Unpinning can make the queue evictable again.
        EnforceLimits();
        return pinned;
    }

    /// <summary>
    /// Records that a capture's files changed size, keeping the byte total accurate.
    /// </summary>
    public void UpdateByteCount(Guid id, long newTotalBytes)
    {
        CaptureRecord? record = Find(id);
        if (record is null)
        {
            return;
        }

        _totalBytes += newTotalBytes - record.TotalBytes;
        record.TotalBytes = Math.Max(0, newTotalBytes);
        record.UpdatedAt = DateTimeOffset.Now;

        if (_totalBytes < 0)
        {
            _totalBytes = 0;
        }

        EnforceLimits();
    }

    /// <summary>
    /// Persists the index atomically.
    /// </summary>
    public void Save() =>
        // The writer never needs this gate or the caller dispatcher. This is also the exit drain.
        SaveAsync().GetAwaiter().GetResult();

    /// <summary>
    /// The non-blocking form of <see cref="Save"/>: the same index snapshot, copied now on the
    /// calling owner context, joins the same FIFO writer behind every earlier publication, which
    /// serializes it. Await the task before relying on durability; it faults with the
    /// serialization or write failure.
    /// </summary>
    /// <remarks>
    /// Like <see cref="Save"/> it bypasses the reservation pool, and a later <see cref="Save"/>
    /// (the exit drain) still waits for it.
    /// </remarks>
    public Task SaveAsync()
    {
        lock (_writeGate)
            return EnqueuePublication(null, DetachedIndexWrites());
    }

    /// <summary>
    /// Writes the per-capture metadata copy used to rebuild a lost index.
    /// </summary>
    public void SaveRecordMeta(CaptureRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        try
        {
            SaveRecordMetaOrThrow(record);
        }
        catch (IOException ex)
        {
            // Recovery metadata is best-effort. Failing to write it must not fail the
            // capture the user just took.
            _log.LogWarning(ex, "Could not write recovery metadata for {Id}", record.Id);
        }
        catch (UnauthorizedAccessException ex)
        {
            _log.LogWarning(ex, "Could not write recovery metadata for {Id}", record.Id);
        }
    }

    /// <summary>
    /// Writes recovery metadata and propagates persistence failures. Crash-recovery protocols
    /// use this strict form so they never delete a pending marker/journal unless both meta and
    /// index durably name the same generation.
    /// </summary>
    public void SaveRecordMetaOrThrow(CaptureRecord record) =>
        SaveRecordMetaOrThrowAsync(record).GetAwaiter().GetResult();

    /// <summary>
    /// The non-blocking form of <see cref="SaveRecordMetaOrThrow"/>: the record is copied now on
    /// the calling owner context and its write joins the same FIFO writer. Awaiting the task gives
    /// the same strict guarantee; it faults with the serialization or write failure.
    /// </summary>
    public Task SaveRecordMetaOrThrowAsync(CaptureRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        lock (_writeGate)
            return EnqueuePublication(null, [DetachedMetaWrite(record)]);
    }

    /// <summary>
    /// The non-blocking form of <see cref="SaveRecordMeta"/>: best-effort, so a write failure is
    /// logged, never thrown.
    /// </summary>
    public async Task SaveRecordMetaAsync(CaptureRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        try
        {
            await SaveRecordMetaOrThrowAsync(record).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            _log.LogWarning(ex, "Could not write recovery metadata for {Id}", record.Id);
        }
        catch (UnauthorizedAccessException ex)
        {
            _log.LogWarning(ex, "Could not write recovery metadata for {Id}", record.Id);
        }
    }

    /// <summary>
    /// Waits for capacity before a caller mutates or serializes owner-thread records. After
    /// awaiting, revalidate the record and generation on its owner context before publication.
    /// </summary>
    public async Task<CaptureWriteReservation> ReservePublicationAsync(CancellationToken cancellationToken = default)
    {
        await _publicationSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new CaptureWriteReservation(_publicationSlots);
    }

    /// <summary>
    /// Copies the record and the index on the calling owner thread, then serializes and durably
    /// writes metadata and index as one ordered job. Hold an eviction lease until completion.
    /// No mutable record reaches the writer: it serializes detached copies taken at this call.
    /// </summary>
    public Task PublishRecordAsync(CaptureRecord record, CaptureWriteReservation reservation)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        return PublishRecord(record, reservation);
    }

    /// <summary>
    /// Completes the first publication of a newly captured image. The pending sidecar
    /// is also the staged metadata file. Keep its discoverable name until the index is
    /// durable, then give it its final name within the same serialized writer job.
    /// </summary>
    /// <remarks>
    /// Writing the index takes most of a publication. New captures that wait for the writer one right
    /// after the other therefore share the last index, which names them all. The task still completes
    /// only after the capture's own metadata and an index that names it are durable.
    /// </remarks>
    public Task PublishPendingOriginalAsync(CaptureRecord record, CaptureWriteReservation reservation)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(reservation);
        lock (_writeGate)
        {
            ThrowWhileMigrating();
            var capture = new NewCapture(GetFilePath(record, CaptureFileNames.OriginalPending),
                DetachedMetaWrite(record), DetachedIndexWrites(), reservation);
            reservation.Accept(_publicationSlots);
            if (_newCaptures?.TryAdd(capture) != true)
            {
                var group = new NewCaptureGroup(capture);
                EnqueueJob(() => PublishNewCaptures(group.Start()));
                _newCaptures = group;
            }
            return capture.Published;
        }
    }

    // On the writer thread.
    private void PublishNewCaptures(NewCapture[] captures)
    {
        bool together = false;
        if (captures.Length > 1)
        {
            try
            {
                WriteNewCaptures(captures);
                together = true;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Could not publish {Count} new captures together; publishing each one alone", captures.Length);
            }
        }
        // One that waited for nobody, or a write that failed: every capture gets an index and a result of its own.
        foreach (NewCapture capture in captures)
        {
            capture.Finish(() =>
            {
                if (!together) WriteNewCaptures([capture]);
                capture.Promote();
            });
        }
    }

    // Serializes every file before it writes any, and the index of the last capture after all metadata.
    private void WriteNewCaptures(NewCapture[] captures)
    {
        foreach (NewCapture capture in captures) capture.Stage();
        (string Path, ReadOnlyMemory<byte> Content)[] index =
            Array.ConvertAll(captures[^1].Index, file => (file.Path, file.Serialize()));
        foreach (NewCapture capture in captures) capture.WriteMetadata(BeforePublicationWriteForTest);
        foreach ((string path, ReadOnlyMemory<byte> content) in index) WritePublicationBytes(path, content);
    }

    /// <summary>New captures queued one right after the other, until the writer starts on them.</summary>
    private sealed class NewCaptureGroup(NewCapture first)
    {
        private readonly List<NewCapture> _captures = [first];
        private bool _started;

        internal bool TryAdd(NewCapture capture)
        {
            lock (_captures)
            {
                if (!_started) _captures.Add(capture);
                return !_started;
            }
        }

        internal NewCapture[] Start()
        {
            lock (_captures)
            {
                _started = true;
                NewCapture[] captures = [.. _captures];
                _captures.Clear(); // The queue keeps this group until its next job, and every capture holds an index.
                return captures;
            }
        }
    }

    /// <summary>The first publication of a capture: what it writes, as of the call, and how it ended.</summary>
    private sealed class NewCapture(string pending, DetachedWrite meta, DetachedWrite[] index, CaptureWriteReservation reservation)
    {
        private readonly TaskCompletionSource _published = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ReadOnlyMemory<byte> _staged;

        internal DetachedWrite[] Index => index;
        internal Task Published => _published.Task;

        internal void Stage() => _staged = meta.Serialize();

        internal void WriteMetadata(Action<string, string>? observe)
        {
            observe?.Invoke(meta.Path, System.Text.Encoding.UTF8.GetString(_staged.Span));
            // An atomic update preserves either the provisional JSON or the complete
            // record. Both are understood by Load's pending-only recovery pass.
            if (File.Exists(meta.Path) || (File.GetAttributes(pending) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The new capture's metadata destination is not available.");
            AtomicFile.WritePendingMetadata(pending, _staged.Span);
        }

        internal void Promote()
        {
            // A failed or conflicting save must not promote unrelated bytes or
            // overwrite metadata that appeared during publication of the index.
            var file = new FileInfo(pending);
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length != _staged.Length
                || !_staged.Span.SequenceEqual(File.ReadAllBytes(pending)))
                throw new IOException("The pending capture metadata was replaced.");
            File.Move(pending, meta.Path);
        }

        internal void Finish(Action publish)
        {
            Exception? failure = null;
            try { publish(); }
            catch (Exception ex) { failure = ex; }
            reservation.Complete();
            if (failure is null) _published.SetResult();
            else _published.SetException(failure);
        }
    }

    private Task PublishRecord(CaptureRecord record, CaptureWriteReservation? reservation)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (_writeGate)
            return EnqueuePublication(reservation, [DetachedMetaWrite(record), .. DetachedIndexWrites()]);
    }

    /// <summary>
    /// One file of a queued job whose bytes the writer produces from a detached snapshot. The
    /// owner thread then pays for copying records, not for serializing a large OCR index (#221).
    /// </summary>
    private readonly record struct DetachedWrite(string Path, Func<ReadOnlyMemory<byte>> Serialize);

    /// <summary>
    /// On the writer thread. Each job runs on a new thread whose array pool and cached JSON writer
    /// start empty, so SerializeToUtf8Bytes grew a pooled buffer from 16 KB to the index size and
    /// then copied it out: 3.5 to 4.5 index lengths a job. One buffer sized from the last index takes
    /// about one; the job writes it as it is and drops it, since no field holds it.
    /// </summary>
    private ReadOnlyMemory<byte> SerializeIndex(CaptureIndexFile index)
    {
        Action<long, int>? observe = IndexSerializedForTest;
        long before = observe is null ? 0 : GC.GetAllocatedBytesForCurrentThread();
        var buffer = new ArrayBufferWriter<byte>(IndexBufferSize(Volatile.Read(ref _lastIndexLength)));
        using (var writer = new Utf8JsonWriter(buffer, IndexWriterOptions))
            JsonSerializer.Serialize(writer, index, SerializerOptions);
        Volatile.Write(ref _lastIndexLength, buffer.WrittenCount);
        observe?.Invoke(GC.GetAllocatedBytesForCurrentThread() - before, buffer.WrittenCount);
        return buffer.WrittenMemory;
    }

    // Room for an index as long as the last one, plus headroom for growth and for Utf8JsonWriter,
    // which wants three times a string's length free before it writes the string.
    private static int IndexBufferSize(int lastLength) =>
        (int)Math.Min(Array.MaxLength, Math.Max(16 * 1024, lastLength + lastLength / 32L + 4 * 1024));

    // Under _writeGate on the owner context: the path is validated and the record copied now.
    private DetachedWrite DetachedMetaWrite(CaptureRecord record)
    {
        string path = GetFilePath(record, CaptureFileNames.Meta);
        CaptureRecord copy = PublicationCopy(record);
        return new(path, () => SerializeMeta(copy));
    }

    /// <summary>
    /// On the writer thread. SerializeToUtf8Bytes rents its first buffer, 16 KB, from the array pool,
    /// which starts empty on each job's new thread, so every job allocated it anew for about 1 KB of
    /// metadata while a record has little or no OCR text (#221). The metadata starts in 4 KB then and
    /// in 16 KB otherwise; the buffer grows as SerializeToUtf8Bytes's does, by doubling or to what the
    /// writer asks for, and the bytes are copied out once, as it copies them.
    /// </summary>
    private byte[] SerializeMeta(CaptureRecord copy)
    {
        Action<long, int>? observe = MetaSerializedForTest;
        long before = observe is null ? 0 : GC.GetAllocatedBytesForCurrentThread();
        var buffer = new ArrayBufferWriter<byte>((copy.OcrText?.Length ?? 0) <= SmallMetaOcrChars ? SmallMetaBytes : 16 * 1024);
        using (var writer = new Utf8JsonWriter(buffer, MetaWriterOptions))
            JsonSerializer.Serialize(writer, copy, MetaSerializerOptions);
        byte[] bytes = buffer.WrittenSpan.ToArray();
        observe?.Invoke(GC.GetAllocatedBytesForCurrentThread() - before, bytes.Length);
        return bytes;
    }

    private static JsonWriterOptions WriterOptions(JsonSerializerOptions options) => new()
    {
        Encoder = options.Encoder,
        Indented = options.WriteIndented,
        IndentCharacter = options.IndentCharacter,
        IndentSize = options.IndentSize,
        NewLine = options.NewLine,
        MaxDepth = options.MaxDepth == 0 ? 64 : options.MaxDepth,
        SkipValidation = true,
    };

    // Under _writeGate on the owner context. A queued job only reads its copies, so jobs can share
    // the copy of a record that did not change between them.
    private CaptureRecord PublicationCopy(CaptureRecord record)
    {
        if (_publicationCopies.TryGetValue(record, out CaptureRecord? copy) && record.HasSameValuesAs(copy)) return copy;
        copy = record.CloneForPublication();
        _publicationCopies[record] = copy;
        return copy;
    }

    internal int PublicationCopyCountForTest
    {
        get { lock (_writeGate) return _publicationCopies.Count; }
    }

    // Called only under _writeGate with snapshots no other code can change. The writer serializes
    // every file before writing any, as the owner thread used to, so a serializer failure still
    // leaves every file untouched and faults only this job. A failed predecessor does not poison
    // later writes: each caller observes its own failure, and recovery may publish next.
    private Task EnqueuePublication(CaptureWriteReservation? reservation, DetachedWrite[] files,
        Action? afterDurableWrite = null, Action<string, ReadOnlyMemory<byte>>? writeFile = null)
    {
        ThrowWhileMigrating();
        // Synchronous owner saves bypass the async pool: slots can belong to awaiters whose
        // continuations still need that owner thread. Waiting for those slots here deadlocks.
        reservation?.Accept(_publicationSlots);
        return EnqueueJob(() =>
        {
            try
            {
                (string Path, ReadOnlyMemory<byte> Content)[] contents =
                    Array.ConvertAll(files, file => (file.Path, file.Serialize()));
                foreach ((string path, ReadOnlyMemory<byte> content) in contents)
                    (writeFile ?? WritePublicationBytes)(path, content);
                afterDurableWrite?.Invoke();
            }
            finally { reservation?.Complete(); }
        });
    }

    private void WritePublicationBytes(string path, ReadOnlyMemory<byte> content)
    {
        // Keep the existing correctness seam without re-creating strings in normal runs.
        if (BeforePublicationWriteForTest is { } observe)
            observe(path, System.Text.Encoding.UTF8.GetString(content.Span));
        // Any of these files can be rewritten while a scanner still reads the version written just before.
        AtomicFile.WriteLibraryFile(path, content.Span,
            PublicationRetriedForTest is { } retried ? () => retried(path) : null);
    }

    private void ThrowWhileMigrating()
    {
        if (_migrationPublicationBlocked) throw new IOException("Complete migration recovery before saving the library.");
    }

    // Under _writeGate, as every publication.
    private Task EnqueueJob(Action job)
    {
        // A capture that comes later must not go before this job: its index would name more captures
        // than the one this job writes over it.
        _newCaptures = null;
        // Each job runs on its own thread (LongRunning), not a thread-pool worker. Owner-thread
        // Save() blocks until the job finishes, and the pool starts with one worker per CPU: on a
        // 2-core PC, two blocked or long pool items made the job wait seconds for thread
        // injection. Jobs still run one at a time because each continues the previous tail.
        return _publicationTail = _publicationTail.ContinueWith(_ => job(),
            CancellationToken.None, TaskContinuationOptions.LongRunning, TaskScheduler.Default);
    }

    public string GetDirectory(CaptureRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!TryResolveDirectory(record, out string directory))
        {
            throw new InvalidDataException(
                $"Capture {record.Id} has a directory outside the configured captures root.");
        }

        return directory;
    }

    public string GetFilePath(CaptureRecord record, string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (Path.IsPathRooted(fileName)
            || !string.Equals(fileName, Path.GetFileName(fileName), StringComparison.Ordinal)
            || fileName is "." or ".."
            || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException("A capture file name cannot contain a directory.", nameof(fileName));
        }

        return Path.Combine(GetDirectory(record), fileName);
    }

    public static string BuildRelativeDirectory(Guid id, DateTimeOffset createdAt) =>
        Path.Combine(
            createdAt.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture),
            id.ToString("N", System.Globalization.CultureInfo.InvariantCulture));

    private bool TryResolveDirectory(CaptureRecord record, out string directory)
    {
        directory = string.Empty;
        string relative = record.RelativeDirectory;
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative))
        {
            return false;
        }

        try
        {
            string root = Path.GetFullPath(_paths.CapturesRoot);
            string rootPrefix = Path.EndsInDirectorySeparator(root)
                ? root
                : root + Path.DirectorySeparatorChar;
            string candidate = Path.GetFullPath(Path.Combine(root, relative));
            // Path.Combine preserves the exact configured root prefix for legitimate relative
            // paths. An ordinal comparison also keeps a case-sensitive NTFS sibling named only
            // by different casing from masquerading as the configured root.
            if (!candidate.StartsWith(rootPrefix, StringComparison.Ordinal)
                || ContainsReparsePointBelowRoot(root, candidate))
            {
                return false;
            }

            directory = candidate;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException
                                   or NotSupportedException
                                   or IOException
                                   or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool ContainsReparsePointBelowRoot(string root, string candidate)
    {
        string relative = Path.GetRelativePath(root, candidate);
        string current = root;
        foreach (string segment in relative.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);

            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (FileNotFoundException)
            {
                // Once a component does not exist, no deeper component can exist either.
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                return false;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }
        }

        return false;
    }

    private void EnforceLimits()
    {
        if (_automaticLeaseReleaseDepth > 0) return;
        if (Volatile.Read(ref _evictionSuspensionCount) > 0)
        {
            return;
        }

        if (PrepareRemoval is not null && ScheduleAutomaticRemoval is not null)
        {
            CaptureRecord[] plan = CapacityCandidates(10_000);
            if (plan.Length > 0) ScheduleAutomaticRemoval(Array.ConvertAll(plan, record => record.Id), "capacity");
            UpdatePinPressureFlag();
            return;
        }

        // Walk from the oldest end, skipping pinned records.
        int guard = 0;
        var failed = new HashSet<Guid>();
        while (IsOverCapacity() && guard++ < 10_000)
        {
            // This path invokes user callbacks after each record. Re-read the live queue each time.
            CaptureRecord? victim = CapacityCandidates(1, record => !failed.Contains(record.Id)).FirstOrDefault();
            if (victim is null)
            {
                // Everything remaining is pinned. Stop rather than violating an
                // explicit user instruction, and let the UI report the condition.
                break;
            }

            const string reason = "item-limit";

            if (PrepareRemoval is not null)
            {
                if (!TryRemoveRecoverably(victim, reason)) failed.Add(victim.Id);
                continue;
            }

            _records.Remove(victim);
            _totalBytes -= victim.TotalBytes;
            if (_totalBytes < 0)
            {
                _totalBytes = 0;
            }

            _log.LogInformation(
                "Evicting capture {Id} from {CreatedAt:u} ({Reason})",
                victim.Id,
                victim.CreatedAt,
                reason);

            Evicted?.Invoke(this, new CaptureEvictedEventArgs(victim, reason));
        }

        UpdatePinPressureFlag();
    }

    // Only the item count: bytes never make the library over capacity.
    private bool IsOverCapacity() => HistoryCount > _limits.MaxItems;

    private void UpdatePinPressureFlag()
    {
        int pinnedCount = 0;
        foreach (CaptureRecord record in _records)
        {
            if (record.IsPinned && record.FolderId is null)
            {
                pinnedCount++;
            }
        }

        int retainedCount = pinnedCount;
        CaptureRecord? current = _records.FirstOrDefault(record => record.FolderId is null);
        if (current is not null && !current.IsPinned)
        {
            retainedCount++;
        }

        // A short edit/recovery lease can defer eviction too, but it is intentionally absent
        // from this projection: otherwise a transient operation would show a lasting pin
        // warning. The newest unpinned item is included because the queue explicitly protects
        // the capture the user just made from vanishing behind older pins.
        IsOverCapacityDueToPins = IsOverCapacity()
                                  && pinnedCount > 0
                                  && retainedCount > _limits.MaxItems;
    }

    private static long SaturatingAdd(long left, long right) =>
        left > long.MaxValue - Math.Max(0, right) ? long.MaxValue : left + Math.Max(0, right);

    // Select once per scheduling pass or publication reservation, never once per victim.
    // The oldest activity wins, with creation time and finally gallery order breaking ties.
    private CaptureRecord[] CapacityCandidates(int maximum, Func<CaptureRecord, bool>? allowed = null)
    {
        int take = Math.Min(maximum, HistoryCount - _limits.MaxItems);
        if (take <= 0) return [];
        CaptureRecord? newest = null, oldest = null;
        int eligible = 0;
        List<CaptureRecord>? candidates = take == 1 ? null : new();
        foreach (CaptureRecord record in _records)
        {
            if (record.FolderId is not null) continue;
            newest ??= record;
            if (record.IsPinned || IsEvictionLeased(record.Id) || (allowed is not null && !allowed(record))) continue;
            eligible++;
            if (candidates is not null) candidates.Add(record);
            else if (oldest is null || record.EvictionReference < oldest.EvictionReference
                || (record.EvictionReference == oldest.EvictionReference && record.CreatedAt < oldest.CreatedAt))
                oldest = record;
        }

        // The only available capture stays if it is the newest. An older capture
        // explicitly unpinned to relieve pressure is still eligible.
        if (candidates is null)
            return oldest is null || (eligible == 1 && ReferenceEquals(oldest, newest)) ? [] : [oldest];

        CaptureRecord[] selected = candidates.OrderBy(record => record.EvictionReference)
            .ThenBy(record => record.CreatedAt).Take(take).ToArray();
        if (selected.Length > 0 && selected.Length == eligible && ReferenceEquals(selected[^1], newest))
            return selected[..^1];
        return selected;
    }

    private bool IsEvictionLeased(Guid id)
    {
        lock (_evictionLeaseGate)
        {
            return _evictionLeaseCounts.ContainsKey(id);
        }
    }

    private void ReleaseEvictionLease(Guid id)
    {
        lock (_evictionLeaseGate)
        {
            if (!_evictionLeaseCounts.TryGetValue(id, out int count))
            {
                return;
            }

            if (count <= 1)
            {
                _evictionLeaseCounts.Remove(id);
            }
            else
            {
                _evictionLeaseCounts[id] = count - 1;
            }
        }

        EnforceLimits();
    }

    private void ReleaseEvictionSuspension()
    {
        int remaining = Interlocked.Decrement(ref _evictionSuspensionCount);
        if (remaining < 0)
        {
            _ = Interlocked.Exchange(ref _evictionSuspensionCount, 0);
            throw new InvalidOperationException("Capture queue eviction suspension was released too many times.");
        }

        if (remaining == 0)
        {
            EnforceLimits();
        }
    }

    private sealed class EvictionLease(CaptureQueue owner, Guid id) : IDisposable
    {
        private CaptureQueue? _owner = owner;

        public void Dispose()
        {
            CaptureQueue? current = Interlocked.Exchange(ref _owner, null);
            current?.ReleaseEvictionLease(id);
        }
    }

    private sealed class EvictionSuspension(CaptureQueue owner) : IDisposable
    {
        private CaptureQueue? _owner = owner;

        public void Dispose()
        {
            CaptureQueue? current = Interlocked.Exchange(ref _owner, null);
            current?.ReleaseEvictionSuspension();
        }
    }

    private void RecalculateTotalBytes()
    {
        long total = 0;
        foreach (CaptureRecord record in _records)
        {
            total += record.TotalBytes;
        }

        _totalBytes = total;
    }

    private static bool TryParseIndex(string text, out CaptureIndexFile? index)
    {
        index = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        try
        {
            index = JsonSerializer.Deserialize<CaptureIndexFile>(text, SerializerOptions);
            if (index is null
                || index.SchemaVersion is not (1 or 2 or 3)
                || index.Records is null)
            {
                index = null;
                return false;
            }

            var ids = new HashSet<Guid>();
            foreach (CaptureRecord? record in index.Records)
            {
                if (record is null || !IsValidIndexedRecord(record) || !ids.Add(record.Id))
                {
                    index = null;
                    return false;
                }
            }

            // Missing optional import fields retain their null defaults, including after an
            // older app saves the index. Hash those records lazily on a matching-size import.
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsValidIndexedRecord(CaptureRecord record)
    {
        bool videoValuesValid = record.IsVideo
            ? double.IsFinite(record.DurationMs)
              && record.DurationMs > 0
              && record.FrameRate is >= 1 and <= 120
              && record.FrameCount > 0
            : double.IsFinite(record.DurationMs)
              && record.DurationMs >= 0
              && record.FrameRate >= 0
              && record.FrameCount >= 0;
        return record.Id != Guid.Empty
            && Enum.IsDefined(record.MediaKind)
            && record.ContentRevision >= 0
            && record.Width is >= 1 and <= 65_535
            && record.Height is >= 1 and <= 65_535
            && videoValuesValid
            && double.IsFinite(record.DpiScale)
            && record.DpiScale is > 0 and <= 16
            && record.TotalBytes >= 0
            && (record.OcrContentRevision is null || record.OcrContentRevision >= 0)
            && record.SourceMonitor is not null
            && record.SourceWindowTitle is not null
            && record.Title is not null
            && IsSafeRelativeDirectory(record.RelativeDirectory);
    }

    private static bool IsSafeRelativeDirectory(string? relativeDirectory)
    {
        if (string.IsNullOrWhiteSpace(relativeDirectory)
            || Path.IsPathRooted(relativeDirectory)
            || relativeDirectory.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            return false;
        }

        string[] segments = relativeDirectory.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        return segments.Length > 0
            && segments.All(segment => segment is not "." and not "..");
    }

    /// <summary>
    /// Reconstructs the index by walking the capture tree for <c>meta.json</c> files.
    /// </summary>
    /// <remarks>
    /// This is why each capture carries a metadata copy. Without it, an unreadable
    /// index would mean the user's entire history becomes a folder of anonymous PNGs.
    /// </remarks>
    /// <param name="complete">False when a directory or a file could not be read.</param>
    /// <param name="staysClosed">Metadata files that need no look; they are not opened.</param>
    private List<CaptureRecord> RebuildFromDisk(
        out bool complete, bool pendingOnly = false, Predicate<string>? staysClosed = null)
    {
        var recovered = new Dictionary<Guid, CaptureRecord>();
        complete = false;

        if (!Directory.Exists(_paths.CapturesRoot))
        {
            return [];
        }

        var sidecarFiles = new List<string>();
        try
        {
            // Pending first, committed metadata second: if both exist after a crash just before
            // marker cleanup, the fully committed meta record wins for the same ID. One walk
            // finds every name, each in the order its own recursive walk would find it.
            string[] sidecarNames = pendingOnly
                ? [CaptureFileNames.OriginalPending, CaptureFileNames.VideoPending]
                : [CaptureFileNames.OriginalPending, CaptureFileNames.VideoPending, CaptureFileNames.Meta];
            foreach (IReadOnlyList<string> found in ParallelFileScan.FindFiles(
                         // AppPaths canonicalizes the local capture root; the filenames are fixed
                         // private sidecars and reparse points are excluded from the walk.
                         // codeql[cs/path-injection]
                         _paths.CapturesRoot, sidecarNames))
            {
                sidecarFiles.AddRange(found);
            }
        }
        catch (IOException ex)
        {
            _log.LogWarning(ex, "Could not enumerate capture directories during index rebuild");
            return [];
        }
        catch (UnauthorizedAccessException ex)
        {
            _log.LogWarning(ex, "Access denied enumerating capture directories during index rebuild");
            return [];
        }

        complete = true;
        if (staysClosed is not null) sidecarFiles.RemoveAll(staysClosed);
        // A folder that lost its whole list has every file read here, on the way to the first window.
        ParallelOutcome<CaptureRecord?>[] read = ParallelFileScan.InspectEach(sidecarFiles, static metaPath =>
            JsonSerializer.Deserialize<CaptureRecord>(File.ReadAllText(metaPath), SerializerOptions));
        for (int i = 0; i < sidecarFiles.Count; i++)
        {
            string metaPath = sidecarFiles[i];
            MetadataReadForTest?.Invoke(metaPath);
            try
            {
                CaptureRecord? record = read[i].GetValue();
                if (record is null)
                {
                    continue;
                }

                // Trust the location on disk over the stored path: the folder may have
                // been moved.
                string? directory = Path.GetDirectoryName(metaPath);
                if (directory is not null)
                {
                    record.RelativeDirectory = Path.GetRelativePath(_paths.CapturesRoot, directory);
                }

                if (!IsValidIndexedRecord(record))
                {
                    if (directory is null || record.MediaKind != CaptureMediaKind.Image
                        || Path.GetFileName(metaPath) != CaptureFileNames.OriginalPending
                        || !TryRecoverDimensions(directory, record) || !IsValidIndexedRecord(record))
                    {
                        _log.LogWarning("Skipped invalid recovery metadata for {Id}", record.Id);
                        continue;
                    }
                }

                recovered[record.Id] = record;
            }
            catch (JsonException)
            {
                // One unreadable sidecar costs one capture, not the rebuild.
            }
            catch (IOException)
            {
                complete = false; // locked or offline now; the next start reads it again
            }
            catch (UnauthorizedAccessException)
            {
                complete = false;
            }
        }

        _log.LogInformation("Discovered {Count} capture recovery sidecar record(s)", recovered.Count);
        return recovered.Values.ToList();
    }

    // A pending PNG can outlive an incomplete size field. The persistence service still
    // decodes and checks the complete original before it commits any recovered pixels.
    private static bool TryRecoverDimensions(string directory, CaptureRecord record)
    {
        if (record.Width is >= 1 and <= 65_535 && record.Height is >= 1 and <= 65_535) return false;
        using var stream = File.OpenRead(Path.Combine(directory, CaptureFileNames.Original));
        Span<byte> header = stackalloc byte[24];
        stream.ReadExactly(header);
        ReadOnlySpan<byte> prefix = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82];
        if (!header.StartsWith(prefix)) return false;
        record.Width = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header[16..]);
        record.Height = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header[20..]);
        return true;
    }
}
