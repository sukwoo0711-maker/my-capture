using System.IO;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using MyCapture.App.Gallery;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Ocr;

namespace MyCapture.App.Ocr;

/// <summary>Progress of a batch OCR indexing pass.</summary>
/// <param name="Processed">Records attempted so far this pass.</param>
/// <param name="Total">Records that needed indexing when the pass started.</param>
/// <param name="Indexed">Records whose current image generation was indexed this pass.</param>
public readonly record struct OcrIndexingProgress(int Processed, int Total, int Indexed)
{
    public double Fraction => Total <= 0 ? 1.0 : (double)Processed / Total;
}

/// <summary>Outcome of a batch OCR indexing pass.</summary>
public enum OcrIndexingOutcome
{
    /// <summary>Every targeted record was processed.</summary>
    Completed,

    /// <summary>The pass was cancelled partway.</summary>
    Cancelled,

    /// <summary>The OS OCR engine is unavailable (no language pack), so nothing was attempted.</summary>
    Unavailable,

    /// <summary>Nothing needed indexing.</summary>
    NothingToDo,

    /// <summary>Automatic work yielded to capture, recording or battery saver.</summary>
    Deferred,
}

/// <summary>
/// Makes the <em>whole</em> persistent capture queue full-text searchable by recognising and
/// caching OCR text for every capture that does not yet have it.
/// </summary>
/// <remarks>
/// <para>
/// This is the piece that turns "search a past capture by the text inside it" from a
/// per-capture manual action into a property of the entire history — the product's one
/// genuine lock-in candidate. Without it, only captures the user happened to OCR by hand are
/// findable, which the external review correctly identified as the gap that made the moat a
/// claim rather than a feature.
/// </para>
/// <para>
/// Deliberately gentle so it never competes with the capture hotkey on a weak PC: it runs one
/// record at a time on a background task, yields between records, honours cancellation, and
/// stops immediately if the OS engine is unavailable. Bounded batches write each indexed result to its record, its
/// recovery metadata, and the on-disk index exactly like a manual OCR — surviving restart.
/// </para>
/// </remarks>
public sealed class OcrIndexingService
{
    private readonly GalleryController _gallery;
    private readonly IOcrService _ocr;
    private readonly Func<CaptureRecord, string> _directoryResolver;
    private readonly Func<OcrSettings> _settings;
    private readonly ILogger<OcrIndexingService> _log;
    private readonly Dispatcher? _mutationDispatcher;
    private const int BatchSize = 8;
    private readonly Dictionary<Guid, (long Revision, long Modified, long Until)> _retry = [];
    private readonly SemaphoreSlim _indexingGate = new(1, 1);

    internal Func<Task<bool>>? ShouldDeferAutomaticPass { get; init; }

    /// <summary>Test-only observation point executed immediately before the dispatcher-owned cache mutation.</summary>
    internal Action? BeforeCacheOcrForTest { get; set; }

    public OcrIndexingService(
        GalleryController gallery,
        IOcrService ocr,
        Func<CaptureRecord, string> directoryResolver,
        Func<OcrSettings> settings,
        ILogger<OcrIndexingService> log,
        Dispatcher? mutationDispatcher = null)
    {
        _gallery = gallery ?? throw new ArgumentNullException(nameof(gallery));
        _ocr = ocr ?? throw new ArgumentNullException(nameof(ocr));
        _directoryResolver = directoryResolver ?? throw new ArgumentNullException(nameof(directoryResolver));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _mutationDispatcher = mutationDispatcher;
    }

    /// <summary>Whether the OS OCR engine can run at all (a language pack is installed).</summary>
    public bool IsAvailable => _ocr.IsAvailable;

    /// <summary>Current full-text search coverage of still images in the queue.</summary>
    public OcrCoverage Coverage =>
        CaptureTextSearch.MeasureCoverage(_gallery.Records.Where(record => record.IsImage));

    /// <summary>
    /// Recognises and caches OCR text for every capture that lacks it.
    /// </summary>
    /// <param name="progress">Optional progress sink, invoked after each record.</param>
    /// <param name="cancellationToken">Stops the pass; already-indexed records are kept.</param>
    public Task<OcrIndexingOutcome> IndexMissingAsync(
        IProgress<OcrIndexingProgress>? progress = null, CancellationToken cancellationToken = default) =>
        IndexMissingAsync(false, progress, cancellationToken);

    // Only automatic passes back off after transient failures. A manual request always retries.
    internal async Task<OcrIndexingOutcome> IndexMissingAsync(bool automatic,
        IProgress<OcrIndexingProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        try
        {
            await _indexingGate.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return OcrIndexingOutcome.Cancelled;
        }
        try
        {
            if (!StoresText) return OcrIndexingOutcome.NothingToDo;
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var activity = _gallery.Queue.Activities.Start(LibraryActivityKind.Ocr, cancellation.Cancel);
            _pass = cancellation;
            try { return await IndexMissingCoreAsync(new ActivityProgress(activity, progress), cancellation.Token, automatic); }
            finally { _pass = null; }
        }
        finally
        {
            _indexingGate.Release();
        }
    }

    /// <summary>
    /// Whether recognised text may be kept with the captures. While it may not, no pass recognises
    /// anything: neither the automatic one, nor the one after an import, nor one the user asks for.
    /// </summary>
    internal bool StoresText => _settings().CacheResults;

    private CancellationTokenSource? _pass;

    /// <summary>Ends the running pass, if any, without storing what it recognised since its last write.</summary>
    internal void StopPass() => _pass?.Cancel();

    private sealed class ActivityProgress(LibraryActivityScope activity, IProgress<OcrIndexingProgress>? downstream)
        : IProgress<OcrIndexingProgress>
    {
        public void Report(OcrIndexingProgress value)
        {
            activity.Report(value.Processed, value.Total);
            downstream?.Report(value);
        }
    }

    /// <summary>Stops admission of OCR metadata writers while a library publication owns the queue.</summary>
    internal async Task<IDisposable> AcquireIdleLeaseAsync(CancellationToken cancellationToken = default)
    {
        await _indexingGate.WaitAsync(cancellationToken);
        return new IndexingLease(_indexingGate);
    }

    private sealed class IndexingLease(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;
        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }

    private async Task<OcrIndexingOutcome> IndexMissingCoreAsync(
        IProgress<OcrIndexingProgress>? progress,
        CancellationToken cancellationToken, bool automatic)
    {
        if (!_ocr.IsAvailable)
        {
            _log.LogInformation("OCR indexing skipped: no OS OCR engine (language pack) available");
            return OcrIndexingOutcome.Unavailable;
        }

        IReadOnlyList<CaptureRecord> work = _gallery
            .RecordsMissingOcr()
            .Where(record => record.IsImage)
            .ToList();
        if (work.Count == 0)
        {
            return OcrIndexingOutcome.NothingToDo;
        }

        progress?.Report(new OcrIndexingProgress(0, work.Count, 0));
        OcrSettings settings = _settings();
        int processed = 0;
        int indexed = 0;

        _log.LogInformation("OCR indexing started for {Count} capture(s)", work.Count);

        var pending = new List<OcrCacheEntry>(BatchSize);
        long lastFlush = Environment.TickCount64;
        if (_retry.Count != 0)
        {
            var current = work.Select(record => record.Id).ToHashSet();
            foreach (Guid key in _retry.Keys.Where(id => !current.Contains(id)).ToArray()) _retry.Remove(key);
        }

        async Task FlushAsync()
        {
            if (pending.Count == 0) return;
            OcrCacheEntry[] batch = [.. pending];
            pending.Clear();
            Task<int> Publish()
            {
                BeforeCacheOcrForTest?.Invoke();
                return _gallery.Queue.CacheMissingOcrAsync(batch, cancellationToken);
            }
            try
            {
                // Admission, revision checks and mutation all belong to the same owner.
                indexed += _mutationDispatcher is null || _mutationDispatcher.CheckAccess()
                    ? await Publish()
                    : await _mutationDispatcher.InvokeAsync(Publish, DispatcherPriority.Background, cancellationToken)
                        .Task.Unwrap().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException ||
                ex is AggregateException aggregate && aggregate.Flatten().InnerExceptions
                    .All(error => error is IOException or UnauthorizedAccessException))
            {
                _log.LogWarning(ex, "Could not persist {Count} OCR results", batch.Length);
            }
            lastFlush = Environment.TickCount64;
        }

        try
        {
            foreach (CaptureRecord record in work)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (automatic && ShouldDeferAutomaticPass is { } defer && await defer().ConfigureAwait(false))
                {
                    // Publish the completed generation and release the activity and gate.
                    // A later pass will re-read the queue, including captures made meanwhile.
                    await FlushAsync().ConfigureAwait(false);
                    return OcrIndexingOutcome.Deferred;
                }
                cancellationToken.ThrowIfCancellationRequested();
                Guid id = record.Id;
                long revision = record.ContentRevision;
                string? imagePath = ResolveImagePath(record);
                long modified = 0;
                if (imagePath is not null && _retry.ContainsKey(id))
                {
                    try { modified = File.GetLastWriteTimeUtc(imagePath).Ticks; }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { modified = -1; }
                }
                bool coolingDown = _retry.TryGetValue(id, out var retry) && retry.Revision == revision
                    && (retry.Modified == 0 || retry.Modified == modified) && retry.Until > Environment.TickCount64;
                if (imagePath is not null && !(automatic && coolingDown))
                {
                    try
                    {
                        OcrRequest request = OcrRequestFactory.FromFile(imagePath, settings, searchRotatedOrientations: false);
                        OcrResult result = await _ocr.RecognizeAsync(request, cancellationToken).ConfigureAwait(false);
                        if (result.Status == OcrStatus.Cancelled) return OcrIndexingOutcome.Cancelled;
                        if (result.Status == OcrStatus.Unavailable)
                        {
                            await FlushAsync().ConfigureAwait(false);
                            progress?.Report(new(processed, work.Count, indexed));
                            return OcrIndexingOutcome.Unavailable;
                        }
                        if (result.Status == OcrStatus.NoText || result.Status == OcrStatus.Success && result.HasText)
                        {
                            _retry.Remove(id);
                            pending.Add(new(id, revision, result.Status == OcrStatus.NoText ? string.Empty : result.Text,
                                result.LanguageTag, OcrQualityProfile.FromUpscale(request.UpscaleFactor)));
                        }
                        else _retry[id] = (revision, File.GetLastWriteTimeUtc(imagePath).Ticks, Environment.TickCount64 + 30_000);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _retry[id] = (revision, modified, Environment.TickCount64 + 10_000);
                        _log.LogWarning(ex, "OCR indexing could not read image for {Id}", id);
                    }
                }
                processed++;
                if (pending.Count >= BatchSize || processed == work.Count || Environment.TickCount64 - lastFlush >= 400)
                    await FlushAsync().ConfigureAwait(false);
                progress?.Report(new(processed, work.Count, indexed));
                await Task.Yield();
            }
        }
        catch (OperationCanceledException)
        {
            return OcrIndexingOutcome.Cancelled;
        }

        _log.LogInformation("OCR indexing finished: {Indexed}/{Total} current generations indexed", indexed, work.Count);
        return OcrIndexingOutcome.Completed;
    }

    private string? ResolveImagePath(CaptureRecord record)
    {
        if (!record.IsImage)
        {
            return null;
        }

        string dir = _directoryResolver(record);
        if (string.IsNullOrEmpty(dir))
        {
            return null;
        }

        // Prefer the rendered (annotated) image so recognised text matches what the user sees;
        // fall back to the original when there are no annotations.
        string rendered = Path.Combine(dir, CaptureFileNames.Rendered);
        if (File.Exists(rendered))
        {
            return rendered;
        }

        string original = Path.Combine(dir, CaptureFileNames.Original);
        return File.Exists(original) ? original : null;
    }
}
