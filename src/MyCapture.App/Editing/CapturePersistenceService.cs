using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using MyCapture.Core.Diagnostics;
using MyCapture.App.Threading;
using MyCapture.Core.Annotations;
using MyCapture.Core.Queue;
using MyCapture.Core.Serialization;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Platform.Imaging;

namespace MyCapture.App.Editing;

/// <summary>
/// Persists captures into the queue: the original the instant a region is selected, then
/// the annotated result when editing commits.
/// </summary>
/// <remarks>
/// <para>
/// Two-phase on purpose. The moment the user frames a region we write the untouched pixels
/// and index them, so a crash, a power loss, or the user abandoning the editor can never
/// lose the capture they just took — the single promise the product's queue makes. The
/// second phase replaces the rendered PNG with the flattened annotation result, writes the
/// layer document and any image sidecars, refreshes the thumbnail, and re-indexes.
/// </para>
/// <para>
/// Every file write goes through <see cref="AtomicFile"/> / <see cref="ImageCodec"/> so a
/// half-written file can never stand in for a good one, and each phase ends by saving the
/// index and the per-capture recovery metadata as one logical, ordered step.
/// </para>
/// <para>
/// Durable file flushes run on isolated STA workers. An opaque screen capture can also
/// prepare its small gallery JPEG in memory on the thread pool. Queue collection
/// mutation returns to the caller context, keeping WPF state thread-affine while
/// capture-to-editor transitions remain responsive. In <see cref="FinalizeAsync"/> the journal
/// inspection, the staged-file swap, its rollback and the cleanup run on background threads as
/// well, and the metadata and index writes are awaited instead of waited on, so a slow disk
/// never stops the dispatcher. Record and queue changes, and <see cref="ImagePersisted"/>, stay
/// on the caller context in the same order as the synchronous <see cref="Finalize"/>.
/// </para>
/// </remarks>
internal sealed class CapturePersistenceService
{
    private const string FinalizeJournalFileName = ".finalize-journal.json";
    private const string FinalizeCommitMarkerFileName = ".finalize-commit-ready";
    private readonly CaptureQueue _queue;
    private readonly Func<QueueSettings> _queueSettings;
    private readonly ILogger<CapturePersistenceService> _log;
    private readonly ConcurrentDictionary<Guid, byte> _busyRecords = new();
    private readonly object _blockedGate = new();
    private readonly Dictionary<Guid, BlockReason> _blockedReasons = [];
    private readonly Dictionary<Guid, IDisposable> _blockedEvictionLeases = [];
    private readonly ConcurrentDictionary<Guid, int> _activeEditSessions = new();
    private readonly ConcurrentDictionary<Guid, Task> _sourceBackfills = new();
    // Captures whose page the library has and their image files do not have yet (LinkImagesAsync).
    private readonly ConcurrentDictionary<Guid, CaptureRecord> _unlinkedImages = new();
    private int _preparingThumbnail;

    /// <summary>How long a late source waits for a write of its capture (an original, an editor save).</summary>
    internal static readonly TimeSpan SourceBackfillWriteWait = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Test-only fault-injection point invoked immediately before each staged file swap.
    /// Production leaves it unset. It makes transaction rollback independently verifiable
    /// without relying on timing-sensitive antivirus or file-lock behaviour.
    /// </summary>
    internal Action<int, string>? BeforeStagedFileCommit { get; set; }

    /// <summary>
    /// Test-only fault-injection point immediately before protocol-critical meta persistence.
    /// It verifies that original/finalize journals remain live when metadata cannot be written.
    /// </summary>
    internal Action<Guid>? BeforeRecordMetadataCommit { get; set; }
    // Elapsed timestamps only. No window titles, paths, images or recognized text.
    internal Action<Guid, string, long>? OriginalStageCompleted { get; set; }
    private void OriginalStage(Guid id, string stage) =>
        OriginalStageCompleted?.Invoke(id, stage, System.Diagnostics.Stopwatch.GetTimestamp());

    internal Func<CaptureRecord, Task>? BeforeOriginalRewriteForTest { get; set; }

    internal Func<BitmapSource, byte[]> EncodeAssetPng { get; set; } = ImageCodec.EncodePng;

    internal Func<string, string, bool> LinkFile { get; set; } = SharedFile.TryLink;

    /// <summary>
    /// Test-only observer invoked at the start of each file-system step of
    /// <see cref="FinalizeAsync"/> ("scan", "pending", "commit", "rollback", "cleanup"), on the
    /// thread that runs the step. Production leaves it unset. It lets tests prove that the steps
    /// run off the caller's dispatcher and hold one step to show that the dispatcher stays free.
    /// </summary>
    internal Action<string>? FileStepForTest { get; set; }

    internal Action? ParallelThumbnailReadyForTest { get; set; }

    internal CapturePersistenceService(
        CaptureQueue queue,
        AppPaths paths,
        Func<QueueSettings> queueSettings,
        ILogger<CapturePersistenceService> log)
    {
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        ArgumentNullException.ThrowIfNull(paths);
        _queueSettings = queueSettings ?? throw new ArgumentNullException(nameof(queueSettings));
        _log = log ?? throw new ArgumentNullException(nameof(log));

        _queue.IsOcrBlocked = IsWriteInProgress;
        RecoverPendingOriginals();
        RecoverInterruptedTransactions();
    }

    /// <summary>
    /// Writes the untouched selection and indexes it. Returns the created record so the
    /// finalise phase can update the same capture in place.
    /// </summary>
    /// <param name="original">The selected pixels, before any annotation.</param>
    /// <param name="dpiScale">DPI scale of the source monitor; null when it is not known.</param>
    /// <param name="sourceWindowTitle">Foreground window title at capture time.</param>
    /// <param name="sourceMonitor">Source monitor device name, for diagnostics.</param>
    internal CaptureRecord PersistOriginal(
        BitmapSource original,
        double? dpiScale,
        string sourceWindowTitle,
        string sourceMonitor)
    {
        ArgumentNullException.ThrowIfNull(original);

        CaptureRecord record = CreateRecord(original, dpiScale, sourceWindowTitle, sourceMonitor);
        _queue.PrepareNewCaptureFolder(record);
        long bytes = WriteOriginalFiles(record, original);
        CompleteOriginal(record, bytes);
        return record;
    }

    internal async Task<CaptureRecord> PersistOriginalAsync(
        BitmapSource original,
        double? dpiScale,
        string sourceWindowTitle,
        string sourceMonitor)
    {
        ArgumentNullException.ThrowIfNull(original);

        CaptureRecord record = CreatePendingRecord(original, dpiScale, sourceWindowTitle, sourceMonitor);
        return await PersistPendingOriginalAsync(record, original);
    }

    internal static CaptureRecord CreatePendingRecord(BitmapSource original, double? dpiScale,
        string sourceWindowTitle, string sourceMonitor, bool initialRenderShowsSourceWindowTitle = false,
        string sourcePageUrl = "", MyCapture.Core.Capture.CaptureSourceDetails? sourceDetails = null)
    {
        CaptureRecord record = CreateRecord(original, dpiScale, sourceWindowTitle, sourceMonitor,
            initialRenderShowsSourceWindowTitle, sourcePageUrl);
        // Local library metadata only: the PNG writers below receive the page link alone.
        record.SetSourceDetails(sourceDetails);
        return record;
    }

    /// <param name="lateSource">
    /// The page and application still being read when the capture was taken. Read by the time the files are
    /// written, they go out with the first publication; the save never waits for them.
    /// </param>
    internal async Task<CaptureRecord> PersistPendingOriginalAsync(CaptureRecord record, BitmapSource original,
        BitmapSource? initialRendered = null, CapturePng? png = null, Task<Capture.CaptureSelectionSource>? lateSource = null)
    {
        _queue.PrepareNewCaptureFolder(record);
        using IDisposable evictionLease = _queue.AcquireEvictionLease(record.Id);
        if (!_busyRecords.TryAdd(record.Id, 0)) throw new InvalidOperationException("The capture is already being written.");
        try
        {
            // A pending-original retry may already have reached the live queue before a
            // metadata/index failure. Invalidate that existing original before writing again.
            bool existing = _queue.Find(record.Id) is not null;
            if (existing)
            {
                // BeginOriginalChangeAsync itself publishes the invalidated hash.
                // Check ownership before even that first write on a retry.
                string directory = _queue.GetDirectory(record);
                Guid id = record.Id;
                await Task.Run(() => CheckOriginalMetadata(directory, id));
            }
            using IDisposable? originalChange = existing
                ? await _queue.BeginOriginalChangeAsync(record) : null;
            OriginalStage(record.Id, "scheduled");
            long bytes = await StaThreadTask.RunAsync(
                () => WriteOriginalFiles(record, original, initialRendered: initialRendered, png: png),
                "MyCapture original persistence");
            using CaptureWriteReservation reservation = await _queue.ReservePublicationAsync();
            OriginalStage(record.Id, "admitted");
            bool readDuringSave = ApplySourceReadDuringSave(record, lateSource);
            PrepareOriginalPublication(record, bytes);
            BeforeRecordMetadataCommit?.Invoke(record.Id);
            if (existing)
            {
                // Retrying a failed publication may need to replace existing metadata.
                // Retain the ordinary backup and recovery behaviour off the UI thread.
                await _queue.PublishRecordAsync(record, reservation);
                string pending = _queue.GetFilePath(record, CaptureFileNames.OriginalPending);
                Guid id = record.Id;
                await RunFileStepAsync("original-cleanup", () =>
                {
                    ClearOriginalMarker(pending, id);
                    return true;
                });
            }
            else
            {
                await _queue.PublishPendingOriginalAsync(record, reservation);
            }
            OriginalStage(record.Id, "published");
            if (readDuringSave)
            {
                _log.LogInformation("The source of capture {Id} was read during its save", record.Id);
                if (record.SourcePageUrl.Length > 0) _unlinkedImages[record.Id] = record;
            }
            NotifyOriginalPublished(record, bytes);
            ClearBlocked(record.Id, BlockReason.PendingOriginal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MarkBlocked(record.Id, BlockReason.PendingOriginal);
            throw;
        }
        finally { _busyRecords.TryRemove(record.Id, out _); }
        return record;
    }

    /// <summary>
    /// Adds the page and application/folder of a capture that was saved while they were still being
    /// read. Returns whether they were applied. Fields the capture already has are never replaced,
    /// and a capture that left the library meanwhile is never written again.
    /// </summary>
    /// <remarks>
    /// The record, its recovery metadata and the index receive exactly what an immediate selection
    /// would have stored: the page (also embedded in original.png and rendered.png, as a direct save
    /// does), the application and folder (library metadata only, never the image files) and the
    /// webpage tag when the capture has no tags yet. Must run on the queue's owner context. While it
    /// writes, the capture counts as busy and an editor save of it waits for it.
    /// </remarks>
    /// <param name="unpublished">
    /// The capture never reached the library (its original could not be saved). Its fields are then
    /// set in memory only, so a later save of the same capture writes them; nothing is written now.
    /// </param>
    /// <param name="imagesLater">
    /// Leaves the page out of the image files until <see cref="LinkImagesAsync"/>. Rewriting them takes one
    /// more publication and two whole PNGs, which the next captures of a quick series would queue behind.
    /// </param>
    internal async Task<bool> BackfillSourceAsync(CaptureRecord record, string sourcePageUrl,
        MyCapture.Core.Capture.CaptureSourceDetails? sourceDetails, string webpageTag, bool unpublished = false,
        bool imagesLater = false)
    {
        ArgumentNullException.ThrowIfNull(record);
        string url = MyCapture.Core.Capture.SourcePageUrl.Normalize(sourcePageUrl);
        MyCapture.Core.Capture.CaptureSourceDetails details = sourceDetails is null
            ? MyCapture.Core.Capture.CaptureSourceDetails.Empty
            : MyCapture.Core.Capture.CaptureSourceDetails.Create(sourceDetails.AppName, sourceDetails.AppPath,
                sourceDetails.DocumentPath, sourceDetails.AppUserModelId, sourceDetails.DocumentOrigin,
                sourceDetails.DocumentPlace);
        if (url.Length == 0 && details.IsEmpty) return false;

        // An original still being written, or an editor save in flight, finishes first.
        long waitStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        while (_busyRecords.ContainsKey(record.Id))
        {
            if (System.Diagnostics.Stopwatch.GetElapsedTime(waitStarted) > SourceBackfillWriteWait) return false;
            await Task.Delay(25);
        }

        if (!HasNoSource(record)) return false;
        if (unpublished)
        {
            // A failed publication can already have a queue entry. Keep late details
            // in memory for its retry, without publishing a blocked capture.
            ApplySourceFields(record, url, details, webpageTag);
            return true;
        }
        if (IsBlocked(record.Id) || !ReferenceEquals(_queue.Find(record.Id), record)) return false;
        _log.LogInformation("The source of capture {Id} was read after its save", record.Id);
        return await WriteSourceAsync(record, url, images: url.Length > 0 && !imagesLater, () =>
        {
            ApplySourceFields(record, url, details, webpageTag);
            if (url.Length > 0 && imagesLater) _unlinkedImages[record.Id] = record;
        });
    }

    /// <summary>True while the page of a capture is in the library but not in its image files yet.</summary>
    internal bool HasUnlinkedImages => !_unlinkedImages.IsEmpty;

    /// <summary>
    /// Embeds the pages that were read too late for the save in original.png and rendered.png, one capture
    /// at a time while <paramref name="quiet"/> holds; the others keep waiting. Until then the record has the
    /// page, and a file copied out of the library gets it from there (GalleryExportFiles.Copy). Returns whether
    /// any image files were read and written.
    /// </summary>
    internal async Task<bool> LinkImagesAsync(Func<bool> quiet)
    {
        bool linked = false;
        foreach (CaptureRecord record in _unlinkedImages.Values)
        {
            if (!quiet()) break;
            if (_busyRecords.ContainsKey(record.Id) || !_unlinkedImages.TryRemove(record.Id, out _)) continue;
            // Deleted meanwhile, or waiting for a save that writes the page itself.
            if (IsBlocked(record.Id) || !ReferenceEquals(_queue.Find(record.Id), record)) continue;
            if (record.SourcePageUrl is { Length: > 0 } url) linked |= await WriteSourceAsync(record, url, images: true);
        }
        return linked;
    }

    /// <summary>
    /// Publishes late source details as the capture's only writer: <paramref name="images"/> embeds the page
    /// in both image files first, <paramref name="applyFields"/> sets the record's fields.
    /// </summary>
    private async Task<bool> WriteSourceAsync(CaptureRecord record, string url, bool images, Action? applyFields = null)
    {
        IDisposable lease;
        try
        {
            // The lease keeps the capture in the library until its metadata is written.
            lease = _queue.AcquireEvictionLease(record.Id);
        }
        catch (IOException)
        {
            return false; // Being moved to the Recycle Bin.
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_busyRecords.TryAdd(record.Id, 0))
        {
            lease.Dispose();
            return false;
        }

        _sourceBackfills[record.Id] = completion.Task;
        bool applied = false;
        IDisposable? originalChange = null;
        try
        {
            long addedBytes = 0;
            if (images)
            {
                originalChange = await _queue.BeginOriginalChangeAsync(record);
                if (BeforeOriginalRewriteForTest is not null) await BeforeOriginalRewriteForTest(record);
                string directory = _queue.GetDirectory(record);
                addedBytes = await Task.Run(() => AddSourceUrlToImages(directory, url));
            }

            using CaptureWriteReservation reservation = await _queue.ReservePublicationAsync();
            if (!ReferenceEquals(_queue.Find(record.Id), record)) return false;
            applyFields?.Invoke();
            if (addedBytes != 0) _queue.UpdateByteCount(record.Id, record.TotalBytes + addedBytes);
            applied = true;
            await _queue.PublishRecordAsync(record, reservation);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Optional metadata: the capture itself is already safe. When only the metadata write
            // failed, the record keeps the details and its next save writes them. Paths and
            // addresses are never logged.
            _log.LogWarning(ex, "Could not add late source details to capture {Id}", record.Id);
        }
        finally
        {
            originalChange?.Dispose();
            _busyRecords.TryRemove(record.Id, out _);
            _sourceBackfills.TryRemove(record.Id, out _);
            lease.Dispose();
            completion.TrySetResult();
        }

        // The page inside the files changes nothing the library shows.
        if (applied && applyFields is not null) ImagePersisted?.Invoke(this, record);
        return applied;
    }

    private static bool HasNoSource(CaptureRecord record) =>
        string.IsNullOrEmpty(record.SourcePageUrl) && record.SourceDetails.IsEmpty;

    /// <summary>Gives the record a source that was read while its files were written, as a capture that knew it at once.</summary>
    private static bool ApplySourceReadDuringSave(CaptureRecord record, Task<Capture.CaptureSelectionSource>? lateSource)
    {
        if (lateSource is not { IsCompletedSuccessfully: true } || !HasNoSource(record)
            || lateSource.Result is not { HasNoDetails: false } source) return false;
        ApplySourceFields(record, MyCapture.Core.Capture.SourcePageUrl.Normalize(source.PageUrl), source.Details,
            UiText.Get("Capture.WebpageTag"));
        return true;
    }

    private static void ApplySourceFields(CaptureRecord record, string url,
        MyCapture.Core.Capture.CaptureSourceDetails details, string webpageTag)
    {
        record.SourcePageUrl = url;
        record.SetSourceDetails(details);
        // Same rule as a capture whose page was known at once; tags the user typed are kept.
        if (url.Length > 0 && string.IsNullOrEmpty(record.Tags) && !string.IsNullOrEmpty(webpageTag))
            record.Tags = webpageTag;
    }

    /// <summary>
    /// Embeds <paramref name="url"/> in original.png and rendered.png when they do not carry a page
    /// yet, exactly as a save with a known page writes them. Pixels are untouched; each file is
    /// replaced atomically without a backup copy. Returns the bytes added.
    /// </summary>
    private long AddSourceUrlToImages(string directory, string url)
    {
        string original = Path.Combine(directory, CaptureFileNames.Original);
        string rendered = Path.Combine(directory, CaptureFileNames.Rendered);
        long before = ImageBytes(original, rendered);
        bool shared = SharedFile.IsSame(original, rendered);
        foreach (string name in new[] { CaptureFileNames.Original, CaptureFileNames.Rendered })
        {
            // original.png has just left the file both names shared. Its new one serves both again.
            if (shared && name == CaptureFileNames.Rendered && !SharedFile.IsSame(original, rendered)
                && LinkFile(original, rendered)) break;
            string path = Path.Combine(directory, name);
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    if (!File.Exists(path)) break;
                    byte[] png = File.ReadAllBytes(path);
                    if (PngSourceUrlMetadata.TryReadSourceUrl(png).Length != 0) break;
                    byte[] withUrl = PngSourceUrlMetadata.WithSourceUrl(png, url);
                    if (withUrl.Length == png.Length) break;
                    AtomicFile.WriteExportBytes(path, withUrl);
                    break;
                }
                catch (IOException ex) when (attempt < 4)
                {
                    // A reader (thumbnail, drag export) can hold the file for a moment.
                    _log.LogDebug(ex, "Retrying the page link for {File}", name);
                    Thread.Sleep(50);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The record still receives the page; only this file keeps its earlier bytes.
                    _log.LogWarning(ex, "Could not embed the page link in {File}", name);
                    break;
                }
            }
        }

        return ImageBytes(original, rendered) - before;
    }

    /// <summary>What the two pictures take on the drive; one file under both names counts once.</summary>
    private static long ImageBytes(string original, string rendered) =>
        SafeFileLength(original) + (SharedFile.IsSame(original, rendered) ? 0 : SafeFileLength(rendered));

    /// <summary>The late page and application details being written into this capture, if any.</summary>
    internal Task WaitForSourceBackfillAsync(Guid recordId) =>
        _sourceBackfills.TryGetValue(recordId, out Task? backfill) ? backfill : Task.CompletedTask;

    internal bool IsBusy(Guid recordId) =>
        _busyRecords.ContainsKey(recordId)
        || IsBlocked(recordId)
        || _activeEditSessions.ContainsKey(recordId);

    internal bool IsWriteInProgress(Guid recordId) => _busyRecords.ContainsKey(recordId) || IsBlocked(recordId);

    /// <summary>A write of this capture is running now. A capture whose last save failed does not count.</summary>
    internal bool IsSaving(Guid recordId) => _busyRecords.ContainsKey(recordId);

    internal bool HasEditSession(Guid recordId) => _activeEditSessions.ContainsKey(recordId);

    internal IDisposable AcquireEditLease(Guid recordId)
    {
        IDisposable evictionLease = _queue.AcquireEvictionLease(recordId);
        try
        {
            _activeEditSessions.AddOrUpdate(recordId, 1, static (_, count) => checked(count + 1));
            return new EditLease(this, recordId, evictionLease);
        }
        catch
        {
            evictionLease.Dispose();
            throw;
        }
    }

    private void ReleaseEditLease(Guid recordId, IDisposable evictionLease)
    {
        while (_activeEditSessions.TryGetValue(recordId, out int count))
        {
            if (count <= 1)
            {
                if (_activeEditSessions.TryRemove(recordId, out _))
                {
                    break;
                }
            }
            else if (_activeEditSessions.TryUpdate(recordId, count - 1, count))
            {
                break;
            }
        }

        evictionLease.Dispose();
    }

    private static CaptureRecord CreateRecord(
        BitmapSource original,
        double? dpiScale,
        string sourceWindowTitle,
        string sourceMonitor,
        bool initialRenderShowsSourceWindowTitle = false, string sourcePageUrl = "")
    {
        var record = new CaptureRecord
        {
            CreatedAt = DateTimeOffset.Now,
            UpdatedAt = DateTimeOffset.Now,
            Width = original.PixelWidth,
            Height = original.PixelHeight,
            DpiScale = dpiScale is > 0 ? dpiScale.Value : 1.0,
            DpiScaleKnown = dpiScale is > 0,
            SourceWindowTitle = sourceWindowTitle ?? string.Empty,
            SourcePageUrl = MyCapture.Core.Capture.SourcePageUrl.Normalize(sourcePageUrl),
            InitialRenderShowsSourceWindowTitle = initialRenderShowsSourceWindowTitle,
            SourceMonitor = sourceMonitor ?? string.Empty,
        };
        record.RelativeDirectory = CaptureQueue.BuildRelativeDirectory(record.Id, record.CreatedAt);
        return record;
    }

    private static void CheckOriginalMetadata(string directory, Guid id)
    {
        string path = Path.Combine(directory, CaptureFileNames.Meta);
        if (!File.Exists(path)) return;
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
                || JsonSerializer.Deserialize<CaptureRecord>(File.ReadAllBytes(path), JsonDefaults.Readable)?.Id != id)
                throw new IOException("Another file occupies the capture metadata path.");
        }
        catch (JsonException error)
        {
            throw new IOException("The existing capture metadata could not be verified.", error);
        }
    }

    private long WriteOriginalFiles(
        CaptureRecord record,
        BitmapSource original,
        bool createPendingJournal = true,
        bool rewriteOriginal = true,
        BitmapSource? initialRendered = null,
        bool preserveRendered = false,
        CapturePng? png = null)
    {
        string directory = _queue.GetDirectory(record);
        Directory.CreateDirectory(directory);

        OriginalStage(record.Id, "directory");
        Task<byte[]>? thumbnail = png is not null && initialRendered is null
            && record.InitialRenderShowsSourceWindowTitle == false
            ? StartOriginalThumbnail(original) : null;
        long bytes, layerBytes = 0;
        Task<long>? layers = null;
        byte[]? jpeg = null;
        try
        {
            try
            {
                if (createPendingJournal)
                {
                    // Only the in-memory thumbnail can overlap this write. Persist the
                    // recovery record before the first pixel reaches the file system.
                    AtomicFile.WriteAllText(
                        Path.Combine(directory, CaptureFileNames.OriginalPending),
                        JsonSerializer.Serialize(record));
                }

                OriginalStage(record.Id, "journal");
                (bytes, initialRendered) = WriteOriginalAndLayers(record, original, directory, rewriteOriginal,
                    initialRendered, preserveRendered, png, thumbnail is not null, out layers);
            }
            finally
            {
                // Join on the persistence STA even when a PNG or layers write fails. The
                // thumbnail is speculative, so a failure here leaves the serial path intact.
                if (thumbnail is not null)
                {
                    try { jpeg = thumbnail.GetAwaiter().GetResult(); }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        _log.LogDebug(error, "Could not prepare the original thumbnail in parallel");
                    }
                    finally { Volatile.Write(ref _preparingThumbnail, 0); }
                }
            }

            if (jpeg is null || !ReferenceEquals(initialRendered, original))
                bytes += WriteThumbnail(initialRendered, directory);
            else
            {
                AtomicFile.WriteAllBytes(Path.Combine(directory, CaptureFileNames.Thumbnail), jpeg);
                bytes += jpeg.Length;
            }
            OriginalStage(record.Id, "thumbnail");
        }
        finally
        {
            if (layers is not null) layerBytes = layers.GetAwaiter().GetResult();
            OriginalStage(record.Id, "layers");
        }
        return bytes + layerBytes;
    }

    private Task<byte[]>? StartOriginalThumbnail(BitmapSource original)
    {
        // Only detached, opaque screen pixels. Alpha compositing needs the STA, and
        // small captures do not justify scheduling another operation.
        const int minPixels = 512 * 512, maxPixels = 4096 * 2160;
        if (!original.IsFrozen || original.Format != System.Windows.Media.PixelFormats.Bgr32
            || original is BitmapFrame or TransformedBitmap or FormatConvertedBitmap or CroppedBitmap
            || (long)original.PixelWidth * original.PixelHeight is < minPixels or > maxPixels)
            return null;

        int edge = Math.Max(16, _queueSettings().ThumbnailLongEdge);
        if (edge > 512 || Math.Max(original.PixelWidth, original.PixelHeight) <= edge
            || Interlocked.CompareExchange(ref _preparingThumbnail, 1, 0) != 0)
            return null;

        return Task.Run(() =>
        {
            BitmapSource tile = ImageCodec.CreateThumbnail(original, edge);
            byte[] jpeg = ImageCodec.EncodeJpeg(tile, ImageCodec.ThumbnailJpegQuality);
            ParallelThumbnailReadyForTest?.Invoke();
            return jpeg;
        });
    }

    private (long Bytes, BitmapSource Rendered) WriteOriginalAndLayers(CaptureRecord record,
        BitmapSource original, string directory, bool rewriteOriginal, BitmapSource? initialRendered,
        bool preserveRendered, CapturePng? png, bool overlapLayers, out Task<long>? layers)
    {
        layers = null;
        long bytes = 0;

        // original.png — the unmodified capture.
        string originalPath = Path.Combine(directory, CaptureFileNames.Original);
        bytes += rewriteOriginal
            ? png?.Save(original, originalPath, record.SourcePageUrl)
                ?? ImageCodec.SavePng(original, originalPath, record.SourcePageUrl)
            : SafeFileLength(originalPath);

        OriginalStage(record.Id, "original");
        // Only the bounded large-image path overlaps derived writes. No worker can
        // start before the journal and original are durable, or outlive the save.
        if (overlapLayers)
        {
            int width = record.Width, height = record.Height;
            layers = Task.Run(() => WriteEmptyLayers(directory, width, height));
        }
        // rendered.png may include the optional title; original.png remains untouched.
        initialRendered ??= RenderInitialImage(record, original, png);
        string renderedPath = Path.Combine(directory, CaptureFileNames.Rendered);
        if (preserveRendered)
        {
            bytes += SharedFile.IsSame(originalPath, renderedPath) ? 0 : SafeFileLength(renderedPath);
        }
        else if (initialRendered is not null && !ReferenceEquals(initialRendered, original))
        {
            bytes += png?.Save(initialRendered, renderedPath, record.SourcePageUrl)
                ?? ImageCodec.SavePng(initialRendered, renderedPath, record.SourcePageUrl);
        }
        else if (!rewriteOriginal || !LinkFile(originalPath, renderedPath))
        {
            // Normally the picture just written serves both names: it is written, flushed and
            // counted once, and the first edit gives rendered.png a file of its own.
            bytes += png?.Save(original, renderedPath, record.SourcePageUrl)
                ?? ImageCodec.SavePng(original, renderedPath, record.SourcePageUrl);
        }

        OriginalStage(record.Id, "rendered");
        if (layers is null) bytes += WriteEmptyLayers(directory, record.Width, record.Height);
        return (bytes, initialRendered ?? original);
    }

    private static long WriteEmptyLayers(string directory, int width, int height)
    {
        string layersJson = AnnotationDocument.CreateFor(width, height).ToJson();
        AtomicFile.WriteAllText(Path.Combine(directory, CaptureFileNames.Layers), layersJson);
        return ByteLength(layersJson);
    }

    private static BitmapSource RenderInitialImage(CaptureRecord record, BitmapSource original, CapturePng? png)
    {
        if (record.InitialRenderShowsSourceWindowTitle != true || string.IsNullOrWhiteSpace(record.SourceWindowTitle))
            return original;

        return CapturePng.RenderTitle(original, record.SourceWindowTitle, png);
    }

    private void CompleteOriginal(CaptureRecord record, long bytes)
    {
        PrepareOriginalPublication(record, bytes);
        try
        {
            SaveRecordMetaOrThrow(record);
            _queue.Save();
            ClearOriginalMarker(_queue.GetFilePath(record, CaptureFileNames.OriginalPending), record.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MarkBlocked(record.Id, BlockReason.PendingOriginal);
            throw;
        }
        NotifyOriginalPublished(record, bytes);
    }

    private void PrepareOriginalPublication(CaptureRecord record, long bytes)
    {
        CaptureRecord? existing = _queue.Find(record.Id);
        if (existing is not null && !ReferenceEquals(existing, record))
            throw new InvalidOperationException("A different capture already owns this draft identity.");
        record.HasAnnotations = false;
        if (existing is not null)
        {
            _queue.UpdateByteCount(record.Id, bytes);
            return;
        }
        record.TotalBytes = bytes;
        // Metadata precedes the index. The small recovery metadata cost is not tracked.
        _queue.Add(record);
    }

    private static void ClearOriginalMarker(string pendingPath, Guid id)
    {
        TryDeleteFile(pendingPath);
        if (File.Exists(pendingPath))
        {
            throw new IOException(
                $"Capture {id} was saved, but its pending-original marker could not be cleared.");
        }
    }

    private void NotifyOriginalPublished(CaptureRecord record, long bytes)
    {
        _log.LogInformation(
            "Persisted original {Id} ({Width}x{Height}, {Bytes} bytes)",
            record.Id, record.Width, record.Height, bytes);
        ImagePersisted?.Invoke(this, record);
    }

    internal event EventHandler<CaptureRecord>? ImagePersisted;

    private void SaveRecordMetaOrThrow(CaptureRecord record)
    {
        BeforeRecordMetadataCommit?.Invoke(record.Id);
        _queue.SaveRecordMetaOrThrow(record);
    }

    /// <summary>
    /// Replaces the rendered PNG with the flattened annotation result and finalises every
    /// derived file, then re-indexes and updates the tracked byte count.
    /// </summary>
    /// <param name="record">The record returned by <see cref="PersistOriginal"/>.</param>
    /// <param name="flattened">The annotations flattened onto the original at 1:1 pixels.</param>
    /// <param name="document">The annotation layer to persist.</param>
    /// <param name="assetBitmaps">
    /// Decoded, in-memory bitmaps for the image assets used by <paramref name="document"/>,
    /// keyed by their in-session asset name. Only verified library sidecars can be reused.
    /// A moved or missing file never prevents writing the decoded pixels.
    /// </param>
    internal void Finalize(
        CaptureRecord record,
        BitmapSource flattened,
        AnnotationDocument document,
        IReadOnlyDictionary<string, BitmapSource> assetBitmaps,
        long? expectedContentRevision = null,
        BitmapSource? replacementOriginal = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(flattened);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(assetBitmaps);

        if (!_busyRecords.TryAdd(record.Id, 0))
        {
            throw new InvalidOperationException($"Capture {record.Id} is already being finalized.");
        }

        using IDisposable evictionLease = _queue.AcquireEvictionLease(record.Id);

        try
        {
            RecoverRecordTransactions(record);
            ThrowIfPendingTransactionRemains(record);
            EnsureExpectedGeneration(record, expectedContentRevision);
            using IDisposable? originalChange = replacementOriginal is not null
                ? _queue.BeginOriginalChange(record) : null;
            FinalizeFiles files = WriteFinalizeFiles(record, flattened, document, assetBitmaps, replacementOriginal);
            CompleteFinalize(record, files);
            ImagePersisted?.Invoke(this, record);
        }
        finally
        {
            _busyRecords.TryRemove(record.Id, out _);
        }
    }

    /// <summary>
    /// Writes the image-heavy portion on an isolated STA worker and the file transaction
    /// (journal inspection, swaps, rollback, cleanup) on background threads, then updates the
    /// UI-owned record and queue on the caller context and awaits the metadata and index writes
    /// before raising <see cref="ImagePersisted"/>.
    /// </summary>
    /// <remarks>
    /// Same protocol, order and failure handling as <see cref="Finalize"/>. The capture stays
    /// busy and leased for the whole operation, so another save, a source backfill, a removal or
    /// capacity eviction of it waits or is refused exactly as while the image is encoded.
    /// </remarks>
    /// <param name="admitted">
    /// Called on the caller's context once the save has passed its checks (no transaction left
    /// pending, the capture still exists at <paramref name="expectedContentRevision"/>) and starts
    /// writing; a save refused by those checks never calls it.
    /// </param>
    internal async Task FinalizeAsync(
        CaptureRecord record,
        BitmapSource flattened,
        AnnotationDocument document,
        IReadOnlyDictionary<string, BitmapSource> assetBitmaps,
        long? expectedContentRevision = null,
        BitmapSource? replacementOriginal = null,
        Action? admitted = null,
        CapturePng? png = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(flattened);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(assetBitmaps);

        // A late page link being added to this capture's images finishes first (BackfillSourceAsync).
        await WaitForSourceBackfillAsync(record.Id);
        if (!_busyRecords.TryAdd(record.Id, 0))
        {
            throw new InvalidOperationException($"Capture {record.Id} is already being finalized.");
        }

        using IDisposable evictionLease = _queue.AcquireEvictionLease(record.Id);

        try
        {
            await RecoverRecordTransactionsAsync(record);
            await ThrowIfPendingTransactionRemainsAsync(record);
            EnsureExpectedGeneration(record, expectedContentRevision);
            admitted?.Invoke();
            using IDisposable? originalChange = replacementOriginal is not null
                ? await _queue.BeginOriginalChangeAsync(record) : null;
            if (replacementOriginal is not null && BeforeOriginalRewriteForTest is not null)
                await BeforeOriginalRewriteForTest(record);
            FinalizeFiles files = await StaThreadTask.RunAsync(
                () => WriteFinalizeFiles(record, flattened, document, assetBitmaps, replacementOriginal, png),
                "MyCapture capture persistence");
            await CompleteFinalizeAsync(record, files);
            ImagePersisted?.Invoke(this, record);
        }
        finally
        {
            _busyRecords.TryRemove(record.Id, out _);
        }
    }

    internal async Task<BitmapSource?> ReadCurrentRenderAsync(CaptureRecord record, long revision, BitmapSource? unchangedBase)
    {
        await WaitForSourceBackfillAsync(record.Id);
        if (!_busyRecords.TryAdd(record.Id, 0))
            throw new InvalidOperationException($"Capture {record.Id} is already being finalized.");
        try
        {
            await RecoverRecordTransactionsAsync(record);
            await ThrowIfPendingTransactionRemainsAsync(record);
            EnsureExpectedGeneration(record, revision);
            if (unchangedBase is not null) return unchangedBase;
            string path = _queue.GetFilePath(record, CaptureFileNames.Rendered);
            var image = await StaThreadTask.RunAsync(() => ImageCodec.TryLoad(path), "MyCapture saved render");
            EnsureExpectedGeneration(record, revision);
            return image;
        }
        finally { _busyRecords.TryRemove(record.Id, out _); }
    }

    private void EnsureExpectedGeneration(CaptureRecord record, long? expectedContentRevision)
    {
        CaptureRecord? current = _queue.Find(record.Id);
        if (current is null)
        {
            throw new CaptureGenerationConflictException(
                $"Capture {record.Id} was deleted while it was being edited.");
        }

        if (expectedContentRevision is { } expected && current.ContentRevision != expected)
        {
            throw new CaptureGenerationConflictException(
                $"Capture {record.Id} changed after this editor was opened.");
        }
    }

    private FinalizeFiles WriteFinalizeFiles(
        CaptureRecord record,
        BitmapSource flattened,
        AnnotationDocument document,
        IReadOnlyDictionary<string, BitmapSource> assetBitmaps,
        BitmapSource? replacementOriginal,
        CapturePng? png = null)
    {
        string directory = _queue.GetDirectory(record);
        Directory.CreateDirectory(directory);
        string stageDirectory = Path.Combine(directory, $".stage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageDirectory);

        try
        {
            long bytes = 0;

            // Frame stills can change base geometry between attempts. Stage the original
            // with the render/layers so rollback and startup recovery select one generation.
            bytes += replacementOriginal is null
                ? SafeFileLength(Path.Combine(directory, CaptureFileNames.Original))
                : ImageCodec.SavePng(replacementOriginal,
                    Path.Combine(stageDirectory, CaptureFileNames.Original), record.SourcePageUrl);
            bytes += SafeFileLength(Path.Combine(directory, CaptureFileNames.ImportedJpeg));

            // Encode and flush every new generation into a private same-volume directory. The
            // UI thread later swaps these staged files as one non-interleavable commit window.
            CaptureAssetPng assets = CanonicalizeAssets(record, directory, stageDirectory, document, assetBitmaps, ref bytes);

            string renderedPath = Path.Combine(stageDirectory, CaptureFileNames.Rendered);
            bytes += png is null
                ? ImageCodec.SavePng(flattened, renderedPath, record.SourcePageUrl)
                : png.Save(flattened, renderedPath, record.SourcePageUrl);

            document.NormalizeZIndices();
            string layersJson = document.ToJson();
            AtomicFile.WriteAllText(Path.Combine(stageDirectory, CaptureFileNames.Layers), layersJson);
            bytes += ByteLength(layersJson);

            bytes += WriteThumbnail(flattened, stageDirectory);
            return new FinalizeFiles(
                directory,
                stageDirectory,
                assets,
                bytes,
                !document.IsEmpty,
                document.Items.Count,
                replacementOriginal?.PixelWidth,
                replacementOriginal?.PixelHeight);
        }
        catch
        {
            RetireFinalizeStageDirectory(stageDirectory);
            throw;
        }
    }

    private void CompleteFinalize(CaptureRecord record, FinalizeFiles files)
    {
        var commit = new FinalizeCommit(record);
        bool rollbackComplete = false;
        bool commitComplete = false;

        try
        {
            CommitFinalizeFiles(record.Id, files, commit);
            ApplyCommittedGeneration(record, files, commit);
            SaveRecordMetaOrThrow(record);
            _queue.Save();
            LogFinalized(record, files);
            commitComplete = true;
        }
        catch (Exception commitError)
        {
            if (commit.Marked)
            {
                ReportCommittedMetadataPending(record, files, commitError);
                return;
            }

            rollbackComplete = TryRollbackCommittedFiles(commit.Committed, files.StageDirectory);
            RestorePreviousGeneration(record, commit);

            if (rollbackComplete)
            {
                _queue.SaveRecordMeta(record);
                try
                {
                    _queue.Save();
                }
                catch (Exception recoveryError) when (recoveryError is IOException or UnauthorizedAccessException)
                {
                    LogRestoredIndexFailure(record, recoveryError);
                }
            }
            else
            {
                ReportIncompleteRollback(record, files);
            }

            throw CreateFinalizeFailure(record, files, rollbackComplete, commitError);
        }
        finally
        {
            if (commitComplete || rollbackComplete)
            {
                RetireFinalizeStageDirectory(files.StageDirectory);
            }

            SetFinalizeTransactionBlocked(record.Id, HasFinalizeStageDirectory(files.TargetDirectory, record.Id));
        }
    }

    /// <summary>
    /// <see cref="CompleteFinalize"/> with every file-system step on a background thread and the
    /// metadata and index writes awaited. The steps, their order, the durability point and the
    /// rollback are unchanged; the record and queue are touched only between the awaits, on the
    /// caller context.
    /// </summary>
    /// <remarks>
    /// While a step runs the dispatcher stays free. The capture is busy and leased meanwhile, as it
    /// already is while its image is encoded, so no other writer of it can interleave. A crash
    /// inside a step leaves the same journal states that startup recovery already resolves.
    /// </remarks>
    private async Task CompleteFinalizeAsync(CaptureRecord record, FinalizeFiles files)
    {
        var commit = new FinalizeCommit(record);
        Guid recordId = record.Id;
        bool rollbackComplete = false;
        bool commitComplete = false;

        try
        {
            await RunFileStepAsync("commit", () =>
            {
                CommitFinalizeFiles(recordId, files, commit);
                return true;
            });
            ApplyCommittedGeneration(record, files, commit);
            await SaveRecordMetaOrThrowAsync(record);
            await _queue.SaveAsync();
            LogFinalized(record, files);
            commitComplete = true;
        }
        catch (Exception commitError)
        {
            if (commit.Marked)
            {
                ReportCommittedMetadataPending(record, files, commitError);
                return;
            }

            rollbackComplete = await RunFileStepAsync(
                "rollback",
                () => TryRollbackCommittedFiles(commit.Committed, files.StageDirectory));
            RestorePreviousGeneration(record, commit);

            if (rollbackComplete)
            {
                await _queue.SaveRecordMetaAsync(record);
                try
                {
                    await _queue.SaveAsync();
                }
                catch (Exception recoveryError) when (recoveryError is IOException or UnauthorizedAccessException)
                {
                    LogRestoredIndexFailure(record, recoveryError);
                }
            }
            else
            {
                ReportIncompleteRollback(record, files);
            }

            throw CreateFinalizeFailure(record, files, rollbackComplete, commitError);
        }
        finally
        {
            bool retire = commitComplete || rollbackComplete;
            StageProbe remaining = await RunFileStepAsync("cleanup", () =>
            {
                if (retire)
                {
                    RetireFinalizeStageDirectory(files.StageDirectory);
                }

                return ProbeFinalizeStage(files.TargetDirectory);
            });
            SetFinalizeTransactionBlocked(record.Id, ReportStageProbe(record.Id, remaining));
        }
    }

    /// <summary>
    /// The file half of a finalisation commit: flushes the journal, swaps every staged file and
    /// flushes the commit marker, in that order, recording progress in <paramref name="commit"/>.
    /// It reads only values captured on the owner context, so it may run on any thread.
    /// </summary>
    private void CommitFinalizeFiles(Guid recordId, FinalizeFiles files, FinalizeCommit commit)
    {
        string[] stagedPaths = Directory.EnumerateFiles(
                files.StageDirectory,
                "*",
                SearchOption.TopDirectoryOnly)
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        DateTimeOffset committedAt = DateTimeOffset.Now;
        long committedContentRevision = checked(commit.PreviousContentRevision + 1);
        var stagedNames = stagedPaths
            .Select(Path.GetFileName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<FinalizeJournalEntry> journalEntries = stagedPaths.Select(path => new FinalizeJournalEntry
        {
            FileName = Path.GetFileName(path),
            HadPreviousFile = File.Exists(Path.Combine(files.TargetDirectory, Path.GetFileName(path))),
        }).ToList();

        foreach (string existingAsset in Directory.EnumerateFiles(
                     files.TargetDirectory,
                     $"{CaptureFileNames.AssetPrefix}*.png",
                     SearchOption.TopDirectoryOnly))
        {
            string fileName = Path.GetFileName(existingAsset);
            if (CaptureFileNames.IsSafeAssetFileName(fileName) && !stagedNames.Contains(fileName))
            {
                journalEntries.Add(new FinalizeJournalEntry
                {
                    FileName = fileName,
                    HadPreviousFile = true,
                    DeleteTarget = true,
                });
            }
        }

        var journal = new FinalizeJournal
        {
            RecordId = recordId,
            Bytes = files.Bytes,
            HasAnnotations = files.HasAnnotations,
            ItemCount = files.ItemCount,
            UpdatedAt = committedAt,
            ContentRevision = committedContentRevision,
            OriginalWidth = files.OriginalWidth,
            OriginalHeight = files.OriginalHeight,
            Files = journalEntries,
        };

        // The journal is flushed before the first target changes. On startup an absent
        // commit marker means "roll back"; a present marker means every file swap finished
        // and metadata must be rolled forward. This closes the process/power-loss gap that
        // an in-process catch block alone cannot cover.
        AtomicFile.WriteAllText(
            Path.Combine(files.StageDirectory, FinalizeJournalFileName),
            JsonSerializer.Serialize(journal));

        string rollbackDirectory = Path.Combine(files.StageDirectory, ".rollback");
        Directory.CreateDirectory(rollbackDirectory);

        for (int index = 0; index < journal.Files.Count; index++)
        {
            FinalizeJournalEntry entry = journal.Files[index];
            string targetPath = Path.Combine(files.TargetDirectory, entry.FileName);
            BeforeStagedFileCommit?.Invoke(index, targetPath);
            commit.Committed.Add(entry.DeleteTarget
                ? CommitTargetDeletion(targetPath, rollbackDirectory)
                : CommitStagedFile(
                    Path.Combine(files.StageDirectory, entry.FileName),
                    targetPath,
                    rollbackDirectory,
                    entry.HadPreviousFile));
        }

        AtomicFile.WriteAllBytes(
            Path.Combine(files.StageDirectory, FinalizeCommitMarkerFileName),
            [0x4D, 0x43, 0x46, 0x31]); // "MCF1"
        commit.CommittedAt = committedAt;
        commit.CommittedContentRevision = committedContentRevision;
        commit.Marked = true;
    }

    /// <summary>Makes the record and the queue name the generation whose commit marker is durable.</summary>
    private void ApplyCommittedGeneration(CaptureRecord record, FinalizeFiles files, FinalizeCommit commit)
    {
        ApplyOriginalMetadata(record, files.OriginalWidth, files.OriginalHeight);
        record.HasAnnotations = files.HasAnnotations;
        record.UpdatedAt = commit.CommittedAt;
        record.ContentRevision = commit.CommittedContentRevision;
        files.Assets.Publish(record);
        record.OcrText = null;
        record.OcrLanguage = null;
        record.OcrContentRevision = null;

        _queue.UpdateByteCount(record.Id, files.Bytes);
        record.UpdatedAt = commit.CommittedAt;
    }

    /// <summary>
    /// Restores the in-memory queue state after a rollback. Atomic queue/meta writes mean a failed
    /// save leaves the previous on-disk copy recoverable; this keeps the live model in the same
    /// generation as the files just restored.
    /// </summary>
    private void RestorePreviousGeneration(CaptureRecord record, FinalizeCommit commit)
    {
        record.HasAnnotations = commit.PreviousHasAnnotations;
        record.UpdatedAt = commit.PreviousUpdatedAt;
        record.ContentRevision = commit.PreviousContentRevision;
        _queue.UpdateByteCount(record.Id, commit.PreviousTotalBytes);
        record.UpdatedAt = commit.PreviousUpdatedAt;
    }

    private void LogFinalized(CaptureRecord record, FinalizeFiles files) =>
        _log.LogInformation(
            "Finalised capture {Id}: {ItemCount} annotation(s), {Bytes} bytes",
            record.Id, files.ItemCount, files.Bytes);

    /// <summary>
    /// All file swaps are complete and the durable marker makes this generation the winner.
    /// Preserve the journal for startup/next-operation metadata repair; never roll coherent new
    /// files back merely because index persistence was unavailable.
    /// </summary>
    private void ReportCommittedMetadataPending(CaptureRecord record, FinalizeFiles files, Exception commitError)
    {
        _log.LogError(
            commitError,
            "Capture {Id} files committed, but metadata repair is pending in {StageDirectory}",
            record.Id,
            LogText.SingleLine(files.StageDirectory));
        MarkBlocked(record.Id, BlockReason.FinalizeTransaction);
    }

    private void LogRestoredIndexFailure(CaptureRecord record, Exception recoveryError) =>
        _log.LogError(
            recoveryError,
            "Capture {Id} files rolled back, but its restored queue index could not be saved",
            record.Id);

    private void ReportIncompleteRollback(CaptureRecord record, FinalizeFiles files)
    {
        MarkBlocked(record.Id, BlockReason.FinalizeTransaction);
        _log.LogCritical(
            "Capture {Id} finalisation failed and rollback was incomplete; recovery files remain in {StageDirectory}",
            record.Id,
            LogText.SingleLine(files.StageDirectory));
    }

    private static IOException CreateFinalizeFailure(
        CaptureRecord record,
        FinalizeFiles files,
        bool rollbackComplete,
        Exception commitError) =>
        new(
            rollbackComplete
                ? $"Capture {record.Id} finalisation failed; the previous file generation was restored."
                : $"Capture {record.Id} finalisation and rollback failed; recovery files remain in {files.StageDirectory}.",
            commitError);

    private Task SaveRecordMetaOrThrowAsync(CaptureRecord record)
    {
        BeforeRecordMetadataCommit?.Invoke(record.Id);
        return _queue.SaveRecordMetaOrThrowAsync(record);
    }

    /// <summary>
    /// Runs one synchronous file-system step of <see cref="FinalizeAsync"/> on its own background
    /// thread; the awaiting caller resumes on its context (the UI dispatcher).
    /// </summary>
    /// <remarks>
    /// A step touches only paths and values captured beforehand, never the UI-owned record or
    /// queue. Like the queue's publication writer, each step gets a dedicated thread
    /// (LongRunning): a step blocked by a slow disk, an antivirus scan or a cloud-synced folder
    /// then never waits for thread-pool injection on a small PC.
    /// </remarks>
    private Task<T> RunFileStepAsync<T>(string step, Func<T> work) =>
        Task.Factory.StartNew(
            () =>
            {
                FileStepForTest?.Invoke(step);
                return work();
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

    private static CommittedFile CommitStagedFile(
        string stagedPath,
        string targetPath,
        string rollbackDirectory,
        bool hadPreviousFile)
    {
        if (hadPreviousFile)
        {
            if (!File.Exists(targetPath))
            {
                throw new IOException($"Expected finalisation target is missing: {targetPath}");
            }

            string backupPath = Path.Combine(rollbackDirectory, Path.GetFileName(targetPath));
            File.Replace(
                stagedPath,
                targetPath,
                backupPath,
                ignoreMetadataErrors: true);
            return new CommittedFile(targetPath, backupPath, HadPreviousFile: true);
        }

        if (File.Exists(targetPath))
        {
            throw new IOException($"Unexpected finalisation target already exists: {targetPath}");
        }

        File.Move(stagedPath, targetPath);
        return new CommittedFile(targetPath, BackupPath: null, HadPreviousFile: false);
    }

    private static CommittedFile CommitTargetDeletion(string targetPath, string rollbackDirectory)
    {
        if (!File.Exists(targetPath))
        {
            throw new IOException($"Expected obsolete asset is missing: {targetPath}");
        }

        string backupPath = Path.Combine(rollbackDirectory, Path.GetFileName(targetPath));
        File.Move(targetPath, backupPath);
        return new CommittedFile(targetPath, backupPath, HadPreviousFile: true);
    }

    private bool TryRollbackCommittedFiles(
        IReadOnlyList<CommittedFile> committed,
        string stageDirectory)
    {
        bool complete = true;
        string intentDirectory = Path.Combine(stageDirectory, ".rollback-intent");
        Directory.CreateDirectory(intentDirectory);
        for (int index = committed.Count - 1; index >= 0; index--)
        {
            CommittedFile file = committed[index];
            try
            {
                string intentPath = Path.Combine(
                    intentDirectory,
                    Path.GetFileName(file.TargetPath) + ".intent");
                if (!File.Exists(intentPath))
                {
                    AtomicFile.WriteAllBytes(intentPath, [0x4D, 0x43, 0x52, 0x31]); // "MCR1"
                }

                if (!file.HadPreviousFile)
                {
                    if (File.Exists(file.TargetPath))
                    {
                        // This transaction created the file; rolling it back removes it.
                        global::MyCapture.Core.Storage.OwnedFileRemoval.DeleteFile(file.TargetPath);
                    }

                    continue;
                }

                if (file.BackupPath is null || !File.Exists(file.BackupPath))
                {
                    complete = false;
                    _log.LogError(
                        "Rollback source is missing for {TargetPath}; staged recovery retained at {StageDirectory}",
                        LogText.SingleLine(file.TargetPath),
                        LogText.SingleLine(stageDirectory));
                    continue;
                }

                RestoreBackupWithoutConsuming(file.BackupPath, file.TargetPath);
            }
            catch (Exception rollbackError) when (rollbackError is IOException
                                                   or UnauthorizedAccessException
                                                   or ArgumentException
                                                   or NotSupportedException)
            {
                complete = false;
                _log.LogError(
                    rollbackError,
                    "Could not roll back {TargetPath}; staged recovery retained at {StageDirectory}",
                    LogText.SingleLine(file.TargetPath),
                    LogText.SingleLine(stageDirectory));
            }
        }

        return complete;
    }

    private static void RestoreBackupWithoutConsuming(string backupPath, string targetPath)
    {
        string restorePath = $"{backupPath}.{Guid.NewGuid():N}.restore";
        try
        {
            using (var source = new FileStream(
                       backupPath,
                       FileMode.Open,
                       FileAccess.Read,
                       FileShare.Read,
                       bufferSize: 64 * 1024,
                       FileOptions.SequentialScan))
            using (var destination = new FileStream(
                       restorePath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 64 * 1024,
                       FileOptions.WriteThrough))
            {
                source.CopyTo(destination);
                destination.Flush(flushToDisk: true);
            }

            if (File.Exists(targetPath))
            {
                File.Replace(
                    restorePath,
                    targetPath,
                    destinationBackupFileName: null,
                    ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(restorePath, targetPath);
            }
        }
        finally
        {
            TryDeleteFile(restorePath);
        }
    }

    private void RecoverInterruptedTransactions()
    {
        CaptureRecord[] records = _queue.Records.ToArray();
        // Each scan touches only its record's directory, so the scans run in parallel. Applying
        // them stays on the owner context in record order; a record whose directory or scan
        // failed fails here at its turn, as the sequential loop did.
        ParallelOutcome<(string Directory, RecordTransactionScan Scan)>[] scans = ParallelFileScan.InspectEach(
            records,
            record =>
            {
                string targetDirectory = _queue.GetDirectory(record);
                return (targetDirectory, ScanRecordTransactions(targetDirectory));
            });
        for (int i = 0; i < records.Length; i++)
        {
            (string targetDirectory, RecordTransactionScan scan) = scans[i].GetValue();
            ApplyRecordTransactionScan(records[i], targetDirectory, scan);
        }
    }

    private void RecoverPendingOriginals()
    {
        CaptureRecord[] records = _queue.Records.ToArray();
        // Looking for the pending-original marker is pure file-system inspection, so it runs in
        // parallel. A record with a marker is then recovered on the owner context in record
        // order, exactly as before, and a record whose check failed fails here at its turn.
        ParallelOutcome<bool>[] pending = ParallelFileScan.InspectEach(
            records,
            record => File.Exists(Path.Combine(_queue.GetDirectory(record), CaptureFileNames.OriginalPending)));
        for (int i = 0; i < records.Length; i++)
        {
            if (pending[i].GetValue())
            {
                RecoverPendingOriginal(records[i]);
            }
        }
    }

    private void RecoverPendingOriginal(CaptureRecord record)
    {
        string directory = _queue.GetDirectory(record);
        string pendingPath = Path.Combine(directory, CaptureFileNames.OriginalPending);
        if (!File.Exists(pendingPath))
        {
            return;
        }

        using IDisposable evictionLease = _queue.AcquireEvictionLease(record.Id);
        try
        {
            CheckOriginalMetadata(directory, record.Id);
            string originalPath = Path.Combine(directory, CaptureFileNames.Original);
            BitmapSource? original = ImageCodec.TryLoad(originalPath);
            if (original is null)
            {
                MarkBlocked(record.Id, BlockReason.PendingOriginal);
                _log.LogCritical(
                    "Pending original {Id} has no decodable original.png; preserving its recovery files",
                    record.Id);
                return;
            }

            record.Width = original.PixelWidth;
            record.Height = original.PixelHeight;
            // A complete derived image may precede the failed index publication. Keep its
            // pixels (including legacy title badges) instead of drawing another badge.
            BitmapSource? rendered = ImageCodec.TryLoad(Path.Combine(directory, CaptureFileNames.Rendered));
            if (rendered is null || rendered.PixelWidth != original.PixelWidth || rendered.PixelHeight != original.PixelHeight)
                rendered = null;
            // original.png is the durable source for this recovery. Rewriting it would
            // create an untracked full-size .bak beside an otherwise valid 8K capture.
            long bytes = WriteOriginalFiles(
                record,
                original,
                createPendingJournal: false,
                rewriteOriginal: false,
                initialRendered: rendered,
                preserveRendered: rendered is not null);
            record.HasAnnotations = false;
            record.ContentRevision = 0;
            record.OcrText = null;
            record.OcrLanguage = null;
            record.OcrContentRevision = null;
            _queue.UpdateByteCount(record.Id, bytes);
            SaveRecordMetaOrThrow(record);
            _queue.Save();

            // Atomic rewrites of the derived files deliberately retain backups in normal
            // operation. Here the untouched original plus pending marker is the recovery
            // source, so those potentially huge copies are terminal debris. Keep the
            // marker and eviction lease until every one has actually gone.
            bool backupsCleared = TryCleanRecoveredOriginalBackups(directory);
            if (backupsCleared)
            {
                TryDeleteFile(pendingPath);
            }

            if (!backupsCleared || File.Exists(pendingPath))
            {
                MarkBlocked(record.Id, BlockReason.PendingOriginal);
            }
            else
            {
                ClearBlocked(record.Id, BlockReason.PendingOriginal);
            }

            _log.LogWarning(
                "Recovered original capture {Id} that was interrupted before queue indexing completed",
                record.Id);
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or ArgumentException
                                   or NotSupportedException)
        {
            MarkBlocked(record.Id, BlockReason.PendingOriginal);
            _log.LogError(
                ex,
                "Could not recover pending original capture {Id}; preserving its files",
                record.Id);
        }
    }

    private void RecoverRecordTransactions(CaptureRecord record)
    {
        string targetDirectory = _queue.GetDirectory(record);
        ApplyRecordTransactionScan(record, targetDirectory, ScanRecordTransactions(targetDirectory));
    }

    /// <summary>
    /// <see cref="RecoverRecordTransactions"/> with its directory scan on a background thread.
    /// The rare recovery of a left-over journal (after a crash or an incomplete rollback) changes
    /// the record and its metadata, so it still runs on the caller context.
    /// </summary>
    private async Task RecoverRecordTransactionsAsync(CaptureRecord record)
    {
        string targetDirectory = _queue.GetDirectory(record);
        RecordTransactionScan scan = await RunFileStepAsync("scan", () => ScanRecordTransactions(targetDirectory));
        ApplyRecordTransactionScan(record, targetDirectory, scan);
    }

    /// <summary>
    /// The file-system half of <see cref="RecoverRecordTransactions"/>: purges retired
    /// transaction directories and lists the record's stages. When there is none it also probes
    /// what remains, as recovery would right after. Touches only
    /// <paramref name="targetDirectory"/>, so it may run on any thread.
    /// </summary>
    private static RecordTransactionScan ScanRecordTransactions(string targetDirectory)
    {
        if (!Directory.Exists(targetDirectory))
        {
            return new RecordTransactionScan(DirectoryExists: false, [], InspectionError: null, default);
        }

        PurgeRetiredTransactionDirectories(targetDirectory);

        string[] stages;
        try
        {
            stages = Directory.EnumerateDirectories(
                    targetDirectory,
                    ".stage-*",
                    SearchOption.TopDirectoryOnly)
                .Where(IsFinalizeStageDirectory)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new RecordTransactionScan(DirectoryExists: true, [], ex, default);
        }

        return new RecordTransactionScan(
            DirectoryExists: true,
            stages,
            InspectionError: null,
            stages.Length == 0 ? ProbeFinalizeStage(targetDirectory) : default);
    }

    /// <summary>The owner-context half of <see cref="RecoverRecordTransactions"/>.</summary>
    private void ApplyRecordTransactionScan(CaptureRecord record, string targetDirectory, RecordTransactionScan scan)
    {
        if (!scan.DirectoryExists)
        {
            return;
        }

        if (scan.InspectionError is { } inspectionError)
        {
            MarkBlocked(record.Id, BlockReason.FinalizeTransaction);
            _log.LogWarning(inspectionError, "Could not inspect pending finalisation journals for {Id}", record.Id);
            return;
        }

        if (scan.Stages.Length > 1)
        {
            // A normal writer can have only one transaction per record. With multiple marked
            // generations there is no safe filename-only way to infer which payload owns the
            // current targets, so never choose by random GUID ordering.
            MarkBlocked(record.Id, BlockReason.FinalizeTransaction);
            _log.LogCritical(
                "Capture {Id} has {Count} competing finalisation journals; automatic recovery was refused",
                record.Id,
                scan.Stages.Length);
            return;
        }

        StageProbe remaining = scan.RemainingStage;
        foreach (string stageDirectory in scan.Stages)
        {
            RecoverTransaction(record, targetDirectory, stageDirectory);
            remaining = ProbeFinalizeStage(targetDirectory);
        }

        SetFinalizeTransactionBlocked(record.Id, ReportStageProbe(record.Id, remaining));
    }

    private void ThrowIfPendingTransactionRemains(CaptureRecord record)
    {
        string targetDirectory = _queue.GetDirectory(record);
        ThrowIfPendingTransactionRemains(record, ProbeFinalizeStage(targetDirectory));
    }

    private async Task ThrowIfPendingTransactionRemainsAsync(CaptureRecord record)
    {
        string targetDirectory = _queue.GetDirectory(record);
        StageProbe pending = await RunFileStepAsync("pending", () => ProbeFinalizeStage(targetDirectory));
        ThrowIfPendingTransactionRemains(record, pending);
    }

    private void ThrowIfPendingTransactionRemains(CaptureRecord record, StageProbe pending)
    {
        if (ReportStageProbe(record.Id, pending))
        {
            throw new IOException(
                $"Capture {record.Id} has an unresolved finalisation journal; its recovery files were preserved.");
        }
    }

    private bool HasFinalizeStageDirectory(string targetDirectory, Guid recordId) =>
        ReportStageProbe(recordId, ProbeFinalizeStage(targetDirectory));

    /// <summary>
    /// Lists whether a finalisation stage directory remains. A failed listing counts as one, so
    /// the capture stays blocked. Touches only <paramref name="targetDirectory"/>.
    /// </summary>
    private static StageProbe ProbeFinalizeStage(string targetDirectory)
    {
        try
        {
            return new StageProbe(
                Directory.Exists(targetDirectory)
                && Directory.EnumerateDirectories(targetDirectory, ".stage-*", SearchOption.TopDirectoryOnly)
                    .Any(IsFinalizeStageDirectory),
                Error: null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new StageProbe(HasStage: true, ex);
        }
    }

    /// <summary>Applies a probe on the owner context: a failed listing blocks the capture and is logged.</summary>
    private bool ReportStageProbe(Guid recordId, StageProbe probe)
    {
        if (probe.Error is { } error)
        {
            MarkBlocked(recordId, BlockReason.FinalizeTransaction);
            _log.LogError(error, "Could not inspect finalisation state for capture {Id}", recordId);
        }

        return probe.HasStage;
    }

    private void SetFinalizeTransactionBlocked(Guid recordId, bool stageRemains)
    {
        if (stageRemains)
        {
            MarkBlocked(recordId, BlockReason.FinalizeTransaction);
        }
        else
        {
            ClearBlocked(recordId, BlockReason.FinalizeTransaction);
        }
    }

    private bool IsBlocked(Guid recordId)
    {
        lock (_blockedGate)
        {
            return _blockedReasons.ContainsKey(recordId);
        }
    }

    private void MarkBlocked(Guid recordId, BlockReason reason)
    {
        lock (_blockedGate)
        {
            _blockedReasons.TryGetValue(recordId, out BlockReason current);
            _blockedReasons[recordId] = current | reason;
            if (!_blockedEvictionLeases.ContainsKey(recordId))
            {
                _blockedEvictionLeases[recordId] = _queue.AcquireEvictionLease(recordId);
            }
        }
    }

    private void ClearBlocked(Guid recordId, BlockReason reason)
    {
        IDisposable? lease = null;
        lock (_blockedGate)
        {
            if (!_blockedReasons.TryGetValue(recordId, out BlockReason current))
            {
                return;
            }

            BlockReason remaining = current & ~reason;
            if (remaining != BlockReason.None)
            {
                _blockedReasons[recordId] = remaining;
                return;
            }

            _blockedReasons.Remove(recordId);
            if (_blockedEvictionLeases.Remove(recordId, out IDisposable? removed))
            {
                lease = removed;
            }
        }

        // Releasing can enforce queue capacity and raise eviction events. Keep that work
        // outside the persistence lock so event handlers can safely query IsBusy.
        lease?.Dispose();
    }

    private void RecoverTransaction(
        CaptureRecord record,
        string targetDirectory,
        string stageDirectory)
    {
        FinalizeJournal? journal = TryReadJournal(record.Id, stageDirectory);
        if (journal is null)
        {
            // Encoding happens entirely inside the stage before a journal or rollback directory
            // is created. A crash in that precommit phase cannot have touched any target, so the
            // orphan is safe to discard instead of blocking the capture forever.
            if (!Directory.Exists(Path.Combine(stageDirectory, ".rollback"))
                && !File.Exists(Path.Combine(stageDirectory, FinalizeCommitMarkerFileName)))
            {
                if (RetireFinalizeStageDirectory(stageDirectory))
                {
                    _log.LogWarning(
                        "Removed precommit staging files left by interrupted encoding for {Id}",
                        record.Id);
                    return;
                }
            }

            _log.LogCritical(
                "Pending finalisation for {Id} has no valid journal; preserving {StageDirectory} for recovery",
                record.Id,
                stageDirectory);
            return;
        }

        string markerPath = Path.Combine(stageDirectory, FinalizeCommitMarkerFileName);
        if (!File.Exists(markerPath) && journal.ContentRevision <= 0)
        {
            // Journals written before content-generation identities existed cannot
            // distinguish an uncommitted swap from residue left after metadata commit and
            // partial recursive cleanup. Either automatic choice can destroy the only good
            // generation, so preserve the complete protocol for explicit recovery.
            _log.LogCritical(
                "Legacy finalisation journal for {Id} has no generation identity; preserving {StageDirectory}",
                record.Id,
                stageDirectory);
            return;
        }

        if (!File.Exists(markerPath)
            && journal.ContentRevision > 0
            && record.ContentRevision >= journal.ContentRevision)
        {
            // Compatibility with builds that recursively deleted a live .stage directory.
            // If metadata already names this generation (or a newer one), rolling it back
            // would resurrect stale pixels. For the equal generation, require the same
            // complete target invariant as a marked commit before retiring the residue.
            if (record.ContentRevision == journal.ContentRevision
                && !IsCommittedGenerationComplete(journal, targetDirectory, stageDirectory))
            {
                _log.LogCritical(
                    "Finalisation cleanup residue for {Id} does not match its committed metadata; preserving {StageDirectory}",
                    record.Id,
                    stageDirectory);
                return;
            }

            if (record.ContentRevision == journal.ContentRevision)
            {
                string? previousOcrText = record.OcrText;
                string? previousOcrLanguage = record.OcrLanguage;
                long? previousOcrRevision = record.OcrContentRevision;
                try
                {
                    record.OcrText = null;
                    record.OcrLanguage = null;
                    record.OcrContentRevision = null;
                    SaveRecordMetaOrThrow(record);
                    _queue.Save();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    record.OcrText = previousOcrText;
                    record.OcrLanguage = previousOcrLanguage;
                    record.OcrContentRevision = previousOcrRevision;
                    _log.LogError(
                        ex,
                        "Could not invalidate stale OCR while retiring committed cleanup residue for {Id}",
                        record.Id);
                    return;
                }
            }

            if (RetireFinalizeStageDirectory(stageDirectory))
            {
                _log.LogWarning(
                    "Retired finalisation cleanup residue for already committed capture {Id}",
                    record.Id);
            }

            return;
        }

        if (File.Exists(markerPath) && record.ContentRevision > journal.ContentRevision)
        {
            // A marked directory from an older generation can survive legacy cleanup or be
            // restored externally. The durable record already names a newer generation, so
            // applying this journal would roll metadata backward while target names still
            // happen to look complete. Retire only the stale protocol directory.
            if (RetireFinalizeStageDirectory(stageDirectory))
            {
                _log.LogWarning(
                    "Retired stale marked finalisation {JournalRevision} behind capture {Id} revision {RecordRevision}",
                    journal.ContentRevision,
                    record.Id,
                    record.ContentRevision);
            }

            return;
        }

        // Recovery can replace original.png too. An earlier failed rollback may have let
        // an import hash the interim file; invalidate it before choosing the recovered files.
        IDisposable? originalChange;
        try
        {
            originalChange = journal.Files.Any(entry => entry.FileName == CaptureFileNames.Original)
                ? _queue.BeginOriginalChange(record) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogError(ex, "Could not invalidate original hash for {Id}; preserving its recovery files", record.Id);
            return;
        }
        using IDisposable? originalChangeScope = originalChange;

        if (File.Exists(markerPath))
        {
            // A marker is written only after every swap. Validate that invariant before making
            // the in-memory/index metadata match the already committed generation.
            if (!IsCommittedGenerationComplete(journal, targetDirectory, stageDirectory))
            {
                _log.LogCritical(
                    "Committed finalisation journal for {Id} is incomplete; preserving {StageDirectory}",
                    record.Id,
                    stageDirectory);
                return;
            }

            try
            {
                ApplyOriginalMetadata(record, journal.OriginalWidth, journal.OriginalHeight);
                record.HasAnnotations = journal.HasAnnotations;
                record.UpdatedAt = journal.UpdatedAt;
                record.ContentRevision = journal.ContentRevision;
                record.OcrText = null;
                record.OcrLanguage = null;
                record.OcrContentRevision = null;
                _queue.UpdateByteCount(record.Id, journal.Bytes);
                record.UpdatedAt = journal.UpdatedAt;
                SaveRecordMetaOrThrow(record);
                _queue.Save();
                if (RetireFinalizeStageDirectory(stageDirectory))
                {
                    _log.LogWarning(
                        "Recovered committed capture generation {Id} from an interrupted metadata update",
                        record.Id);
                }
                else
                {
                    _log.LogError(
                        "Capture {Id} metadata was recovered, but its transaction directory could not be retired",
                        record.Id);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogError(
                    ex,
                    "Could not finish committed capture generation {Id}; preserving {StageDirectory}",
                    record.Id,
                    stageDirectory);
            }

            return;
        }

        var committed = new List<CommittedFile>();
        string rollbackDirectory = Path.Combine(stageDirectory, ".rollback");
        foreach (FinalizeJournalEntry entry in journal.Files)
        {
            string stagedPath = Path.Combine(stageDirectory, entry.FileName);
            string targetPath = Path.Combine(targetDirectory, entry.FileName);
            string backupPath = Path.Combine(rollbackDirectory, entry.FileName);
            string rollbackIntentPath = Path.Combine(
                stageDirectory,
                ".rollback-intent",
                entry.FileName + ".intent");

            if (File.Exists(rollbackIntentPath))
            {
                if (entry.HadPreviousFile)
                {
                    if (File.Exists(backupPath))
                    {
                        committed.Add(new CommittedFile(targetPath, backupPath, HadPreviousFile: true));
                        continue;
                    }

                    if (File.Exists(targetPath))
                    {
                        // Rollback completed and only best-effort stage cleanup was interrupted.
                        continue;
                    }
                }
                else
                {
                    if (File.Exists(targetPath))
                    {
                        committed.Add(new CommittedFile(targetPath, BackupPath: null, HadPreviousFile: false));
                    }

                    // Missing target is already the desired rolled-back state.
                    continue;
                }

                _log.LogCritical(
                    "Rollback intent for {Id} cannot be completed at {FileName}; preserving {StageDirectory}",
                    record.Id,
                    entry.FileName,
                    stageDirectory);
                return;
            }

            if (entry.DeleteTarget)
            {
                if (File.Exists(backupPath) && !File.Exists(targetPath))
                {
                    committed.Add(new CommittedFile(targetPath, backupPath, HadPreviousFile: true));
                    continue;
                }

                if (!File.Exists(backupPath) && File.Exists(targetPath))
                {
                    continue;
                }

                _log.LogCritical(
                    "Interrupted asset deletion for {Id} is ambiguous at {FileName}; preserving {StageDirectory}",
                    record.Id,
                    entry.FileName,
                    stageDirectory);
                return;
            }

            if (entry.HadPreviousFile)
            {
                if (File.Exists(backupPath))
                {
                    committed.Add(new CommittedFile(targetPath, backupPath, HadPreviousFile: true));
                    continue;
                }

                if (File.Exists(stagedPath) && File.Exists(targetPath))
                {
                    // This entry was never swapped; both the staged new file and previous target
                    // are still present.
                    continue;
                }
            }
            else
            {
                if (!File.Exists(stagedPath) && File.Exists(targetPath))
                {
                    committed.Add(new CommittedFile(targetPath, BackupPath: null, HadPreviousFile: false));
                    continue;
                }

                if (File.Exists(stagedPath) && !File.Exists(targetPath))
                {
                    continue;
                }
            }

            _log.LogCritical(
                "Interrupted finalisation for {Id} is ambiguous at {FileName}; preserving {StageDirectory}",
                record.Id,
                entry.FileName,
                stageDirectory);
            return;
        }

        if (TryRollbackCommittedFiles(committed, stageDirectory))
        {
            if (RetireFinalizeStageDirectory(stageDirectory))
            {
                _log.LogWarning(
                    "Rolled back interrupted capture generation {Id} to its previous complete files",
                    record.Id);
            }
            else
            {
                _log.LogError(
                    "Capture {Id} files were rolled back, but its transaction directory could not be retired",
                    record.Id);
            }
        }
    }

    private static bool IsCommittedGenerationComplete(
        FinalizeJournal journal,
        string targetDirectory,
        string stageDirectory)
    {
        foreach (FinalizeJournalEntry entry in journal.Files)
        {
            string stagedPath = Path.Combine(stageDirectory, entry.FileName);
            string targetPath = Path.Combine(targetDirectory, entry.FileName);
            bool complete = entry.DeleteTarget
                ? !File.Exists(targetPath)
                : !File.Exists(stagedPath) && File.Exists(targetPath);
            if (!complete)
            {
                return false;
            }
        }

        return true;
    }

    private FinalizeJournal? TryReadJournal(Guid expectedRecordId, string stageDirectory)
    {
        string path = Path.Combine(stageDirectory, FinalizeJournalFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            FinalizeJournal? journal = JsonSerializer.Deserialize<FinalizeJournal>(File.ReadAllText(path));
            if (journal is null
                || journal.RecordId != expectedRecordId
                || journal.Files.Count == 0
                || journal.Files.Any(entry => !IsSafeFinalizeFileName(entry.FileName))
                || journal.Files.Any(entry => entry.DeleteTarget
                                              && (!entry.HadPreviousFile
                                                  || !CaptureFileNames.IsSafeAssetFileName(entry.FileName)))
                || journal.Files.Select(entry => entry.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count()
                   != journal.Files.Count)
            {
                return null;
            }

            return journal;
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or JsonException
                                   or NotSupportedException)
        {
            _log.LogError(ex, "Could not read finalisation journal {JournalPath}", path);
            return null;
        }
    }

    private static bool IsFinalizeStageDirectory(string path)
    {
        string name = Path.GetFileName(path);
        const string prefix = ".stage-";
        return name.StartsWith(prefix, StringComparison.Ordinal)
               && Guid.TryParseExact(name[prefix.Length..], "N", out _);
    }

    private static bool IsRetiredFinalizeDirectory(string path)
    {
        string name = Path.GetFileName(path);
        const string prefix = ".cleanup-";
        return name.StartsWith(prefix, StringComparison.Ordinal)
               && Guid.TryParseExact(name[prefix.Length..], "N", out _);
    }

    private static bool IsSafeFinalizeFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)
            || !string.Equals(fileName, Path.GetFileName(fileName), StringComparison.Ordinal))
        {
            return false;
        }

        if (fileName is CaptureFileNames.Original or CaptureFileNames.Rendered or CaptureFileNames.Layers or CaptureFileNames.Thumbnail)
        {
            return true;
        }

        return CaptureFileNames.IsSafeAssetFileName(fileName);
    }

    private static bool TryCleanRecoveredOriginalBackups(string directory)
    {
        string[] recoverableFiles =
        [
            CaptureFileNames.Original,
            CaptureFileNames.Rendered,
            CaptureFileNames.Layers,
            CaptureFileNames.Thumbnail,
            CaptureFileNames.OriginalPending,
        ];

        foreach (string fileName in recoverableFiles)
        {
            TryDeleteFile(Path.Combine(directory, fileName + AtomicFile.BackupSuffix));
        }

        return recoverableFiles.All(fileName =>
            !File.Exists(Path.Combine(directory, fileName + AtomicFile.BackupSuffix)));
    }

    private static void PurgeRetiredTransactionDirectories(string targetDirectory)
    {
        try
        {
            foreach (string cleanupDirectory in Directory.EnumerateDirectories(
                         targetDirectory,
                         ".cleanup-*",
                         SearchOption.TopDirectoryOnly).Where(IsRetiredFinalizeDirectory))
            {
                TryDeleteDirectory(cleanupDirectory);
            }
        }
        catch (IOException)
        {
            // A retired directory is outside the recovery protocol. A lock can delay disk
            // reclamation, but it must never make a coherent capture unavailable.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Atomically removes a terminal transaction from the recovery namespace before any
    /// recursive cleanup. A crash can therefore leave either a complete .stage directory
    /// (recoverable) or a .cleanup directory (disposable), never a partially deleted protocol.
    /// </summary>
    private static bool RetireFinalizeStageDirectory(string stageDirectory)
    {
        if (!Directory.Exists(stageDirectory))
        {
            return true;
        }

        string? parent = Path.GetDirectoryName(stageDirectory);
        if (string.IsNullOrEmpty(parent))
        {
            return false;
        }

        string cleanupDirectory = Path.Combine(parent, $".cleanup-{Guid.NewGuid():N}");
        try
        {
            Directory.Move(stageDirectory, cleanupDirectory);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        TryDeleteDirectory(cleanupDirectory);
        return true;
    }

    /// <summary>
    /// Removes an app-owned transaction directory (.cleanup-*, retired stage) from disk. These
    /// hold superseded copies the transaction already replaced, never the user's capture, so
    /// they are deleted. Nested links are removed without entering their targets.
    /// </summary>
    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory)
                && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0)
            {
                global::MyCapture.Core.Storage.OwnedFileRemoval.DeleteDirectory(directory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            // Markers, and backups the transaction no longer needs, are the app's own files.
            if (File.Exists(path))
            {
                global::MyCapture.Core.Storage.OwnedFileRemoval.DeleteFile(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void ApplyOriginalMetadata(CaptureRecord record, int? width, int? height)
    {
        if (width is not > 0 || height is not > 0) return;
        record.Width = width.Value;
        record.Height = height.Value;
        record.OriginalContentHash = null;
    }

    private readonly record struct FinalizeFiles(
        string TargetDirectory,
        string StageDirectory,
        CaptureAssetPng Assets,
        long Bytes,
        bool HasAnnotations,
        int ItemCount,
        int? OriginalWidth,
        int? OriginalHeight);

    private readonly record struct CommittedFile(
        string TargetPath,
        string? BackupPath,
        bool HadPreviousFile);

    /// <summary>Result of <see cref="ProbeFinalizeStage"/>; a listing error counts as a remaining stage.</summary>
    private readonly record struct StageProbe(bool HasStage, Exception? Error);

    /// <summary>
    /// Result of <see cref="ScanRecordTransactions"/>. <see cref="RemainingStage"/> is probed only
    /// when no stage was listed.
    /// </summary>
    private readonly record struct RecordTransactionScan(
        bool DirectoryExists,
        string[] Stages,
        Exception? InspectionError,
        StageProbe RemainingStage);

    /// <summary>
    /// One finalisation commit: the record's previous values, captured on the owner context
    /// before any file changes, and the progress of the file half. A background file step fills
    /// the progress; the owner reads it only after awaiting that step, which orders the accesses.
    /// </summary>
    private sealed class FinalizeCommit(CaptureRecord record)
    {
        internal bool PreviousHasAnnotations { get; } = record.HasAnnotations;

        internal DateTimeOffset PreviousUpdatedAt { get; } = record.UpdatedAt;

        internal long PreviousContentRevision { get; } = record.ContentRevision;

        internal long PreviousTotalBytes { get; } = record.TotalBytes;

        internal List<CommittedFile> Committed { get; } = [];

        internal DateTimeOffset CommittedAt { get; set; }

        internal long CommittedContentRevision { get; set; }

        /// <summary>The commit marker is durable: every file swap finished.</summary>
        internal bool Marked { get; set; }
    }

    private sealed class FinalizeJournal
    {
        public Guid RecordId { get; set; }

        public long Bytes { get; set; }

        public bool HasAnnotations { get; set; }

        public int ItemCount { get; set; }

        public DateTimeOffset UpdatedAt { get; set; }

        public long ContentRevision { get; set; }

        // Nullable for journals from versions that only replaced rendered/layers.
        public int? OriginalWidth { get; set; }
        public int? OriginalHeight { get; set; }

        public List<FinalizeJournalEntry> Files { get; set; } = [];
    }

    private sealed class FinalizeJournalEntry
    {
        public string FileName { get; set; } = string.Empty;

        public bool HadPreviousFile { get; set; }

        public bool DeleteTarget { get; set; }
    }

    [Flags]
    private enum BlockReason
    {
        None = 0,
        PendingOriginal = 1,
        FinalizeTransaction = 2,
    }

    private sealed class EditLease(
        CapturePersistenceService owner,
        Guid recordId,
        IDisposable evictionLease) : IDisposable
    {
        private CapturePersistenceService? _owner = owner;
        private IDisposable? _evictionLease = evictionLease;

        public void Dispose()
        {
            CapturePersistenceService? current = Interlocked.Exchange(ref _owner, null);
            IDisposable? lease = Interlocked.Exchange(ref _evictionLease, null);
            if (current is not null && lease is not null)
            {
                current.ReleaseEditLease(recordId, lease);
            }
            else
            {
                lease?.Dispose();
            }
        }
    }

    /// <summary>
    /// Copies each used asset's decoded pixels into the capture directory as
    /// <c>asset-XX.png</c> and rewrites the document's references to match.
    /// </summary>
    private CaptureAssetPng CanonicalizeAssets(
        CaptureRecord record,
        string directory,
        string stageDirectory,
        AnnotationDocument document,
        IReadOnlyDictionary<string, BitmapSource> assetBitmaps,
        ref long bytes)
    {
        var assets = new CaptureAssetPng();
        var remap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int index = 1;

        foreach (ImageAnnotation image in document.Items.OfType<ImageAnnotation>())
        {
            string sessionName = image.AssetFileName;
            if (string.IsNullOrEmpty(sessionName))
            {
                continue;
            }

            if (remap.TryGetValue(sessionName, out string? already))
            {
                // The same inserted image used twice shares one sidecar.
                image.AssetFileName = already;
                continue;
            }

            if (!assetBitmaps.TryGetValue(sessionName, out BitmapSource? bitmap))
            {
                // No decoded pixels for this asset (should not happen for a used asset);
                // leave the reference untouched so the item is not silently dropped.
                _log.LogWarning("No in-memory bitmap for asset {Asset}; sidecar not written", sessionName);
                continue;
            }

            string canonicalName =
                $"{CaptureFileNames.AssetPrefix}{index.ToString("D2", System.Globalization.CultureInfo.InvariantCulture)}.png";
            index++;

            bytes += assets.Stage(record, directory, stageDirectory, canonicalName, bitmap, EncodeAssetPng);

            remap[sessionName] = canonicalName;
            image.AssetFileName = canonicalName;
        }
        return assets;
    }

    private long WriteThumbnail(BitmapSource source, string directory)
    {
        int longEdge = Math.Max(16, _queueSettings().ThumbnailLongEdge);
        BitmapSource thumb = ImageCodec.CreateThumbnail(source, longEdge);
        return ImageCodec.SaveJpeg(
            thumb, Path.Combine(directory, CaptureFileNames.Thumbnail), ImageCodec.ThumbnailJpegQuality);
    }

    private static long SafeFileLength(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private static long ByteLength(string text) =>
        System.Text.Encoding.UTF8.GetByteCount(text);
}

/// <summary>
/// Raised when an editor attempts to replace a capture generation that is no longer current.
/// Keeping the editor open is safer than silently overwriting another editor's newer result.
/// </summary>
internal sealed class CaptureGenerationConflictException(string message) : InvalidOperationException(message);
