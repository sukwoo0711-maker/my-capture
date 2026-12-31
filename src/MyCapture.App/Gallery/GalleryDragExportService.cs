using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using MyCapture.Platform.Imaging;
using MyCapture.Core.Queue;

namespace MyCapture.App.Gallery;

/// <summary>
/// Stages shell-ready PNG/MP4 copies. Batch disk work runs off the owner thread while eviction
/// leases protect the records; batches no target took are removed as soon as their gesture ends.
/// </summary>
internal sealed partial class GalleryDragExportService
{
    internal const string PreferredDropEffectFormat = "Preferred DropEffect";
    internal static readonly TimeSpan DefaultRetention = TimeSpan.FromDays(2);

    private readonly CaptureQueue? _queue;
    private CaptureQueue Queue => _queue ?? throw new InvalidOperationException("This exporter has no capture queue.");
    private readonly string _stagingRoot;
    private readonly Func<DateTimeOffset> _clock;

    internal GalleryDragExportService(
        CaptureQueue queue,
        string? stagingRoot = null,
        Func<DateTimeOffset>? clock = null)
        : this(stagingRoot, clock)
    {
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
    }

    internal GalleryDragExportService(string? stagingRoot = null, Func<DateTimeOffset>? clock = null)
    {
        _stagingRoot = stagingRoot is null
            ? GalleryExportFiles.Child(GalleryExportFiles.Child(DefaultTemporaryRoot(), "MyCapture"), "DragExports")
            : Path.GetFullPath(stagingRoot);
        _clock = clock ?? (() => DateTimeOffset.Now);
    }

    // Drop targets open these files from another process. The Store build stages them in its
    // real TempState so a virtualized temp write can never hand Explorer a path it cannot see.
    private static string DefaultTemporaryRoot() =>
        MyCapture.Core.Platform.AppPackage.TryGetDataFolders(out _, out _, out string temporary)
            ? temporary
            : Path.GetTempPath();

    internal string StagingRoot => _stagingRoot;

    internal static string BuildBaseFileName(DateTimeOffset timestamp) =>
        $"MyCapture_{timestamp:yyyyMMdd_HHmmss}.png";

    internal static string BuildBaseFileName(DateTimeOffset timestamp, CaptureMediaKind mediaKind) =>
        $"MyCapture_{timestamp:yyyyMMdd_HHmmss}" +
        (mediaKind == CaptureMediaKind.Video ? ".mp4" : ".png");

    /// <summary>
    /// Returns a shell-ready media path. Images are copied to a unique temporary PNG; videos use
    /// their immutable/current MP4 directly so a large recording cannot stall drag initiation.
    /// Same-second image exports are suffixed <c>-02</c>, <c>-03</c>, and so on.
    /// </summary>
    internal string PrepareExport(CaptureRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.FolderId is not null || !string.IsNullOrWhiteSpace(record.Title))
            return new GalleryFolderExportService(Queue, _stagingRoot, _clock).PrepareSingle(record);
        return StageSource(ResolveSource(record), record.IsVideo, _clock(), CancellationToken.None);
    }

    internal string PrepareExport(BitmapSource image, string? sourceUrl = null)
    {
        byte[] png = ImageCodec.EncodePng(image, sourceUrl);
        return Stage(_clock(), false, null, path => GalleryExportFiles.Write(path, png));
    }

    /// <summary>A program may save back to this file, so even a video must leave as a copy.</summary>
    internal async Task<string> PrepareOpenWithAsync(CaptureRecord record)
    {
        if (Queue.Find(record.Id) != record) throw new InvalidOperationException("Capture is no longer available.");
        if (record.FolderId is not null || !string.IsNullOrWhiteSpace(record.Title))
            return await new GalleryFolderExportService(Queue, _stagingRoot, _clock).PreparePersistentSingleAsync(record);
        using IDisposable lease = Queue.AcquireEvictionLease(record.Id);
        ExportSource source = ResolveSource(record);
        DateTimeOffset timestamp = _clock();
        return await Task.Run(() => StageSource(source, record.IsVideo, timestamp, CancellationToken.None, stageVideo: true));
    }

    /// <summary>A capture's file, and the page a copy of its PNG has to carry.</summary>
    private readonly record struct ExportSource(string Path, string PageUrl);

    private ExportSource ResolveSource(CaptureRecord record)
    {
        string sourcePath;
        if (record.IsVideo)
        {
            string rendered = Queue.GetFilePath(record, CaptureFileNames.VideoRendered);
            sourcePath = File.Exists(rendered)
                ? rendered
                : Queue.GetFilePath(record, CaptureFileNames.VideoSource);
        }
        else
        {
            sourcePath = Queue.GetFilePath(record, CaptureFileNames.Rendered);
        }
        return new ExportSource(sourcePath, record.SourcePageUrl);
    }

    private string StageSource(ExportSource source, bool isVideo, DateTimeOffset timestamp, CancellationToken cancellationToken,
        bool stageVideo = false, string? uniqueSuffix = null)
    {
        string sourcePath = source.Path;
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException("The gallery media is unavailable.", sourcePath);
        }

        if (isVideo && !stageVideo)
        {
            GalleryExportFiles.ValidateSource(sourcePath);
            return Path.GetFullPath(sourcePath);
        }

        return Stage(timestamp, isVideo, uniqueSuffix,
            path => GalleryExportFiles.Copy(sourcePath, path, cancellationToken, durable: false, pageUrl: source.PageUrl));
    }

    private string Stage(DateTimeOffset timestamp, bool isVideo, string? uniqueSuffix, Action<string> write)
    {
        if (uniqueSuffix is null) CleanupExpiredBestEffort(_clock() - DefaultRetention);

        string baseName = BuildBaseFileName(timestamp, isVideo ? CaptureMediaKind.Video : CaptureMediaKind.Image);
        string stem = Path.GetFileNameWithoutExtension(baseName) + uniqueSuffix;
        string extension = Path.GetExtension(baseName);
        baseName = stem + extension;

        for (int sequence = 1; sequence <= 9_999; sequence++)
        {
            string fileName = sequence == 1
                ? baseName
                : $"{stem}-{sequence:00}{extension}";
            string destination = GalleryExportFiles.Child(_stagingRoot, fileName);

            try
            {
                write(destination);
                HandedOutFile.MarkOwn(destination);
                return destination;
            }
            catch (IOException error) when (GalleryExportFiles.IsNameCollision(error))
            {
                // Another drag already owns this timestamp/suffix. Continue with the next one.
            }
        }

        throw new IOException("Could not allocate a unique drag-export filename.");
    }

    internal static DataObject CreateFileDropData(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        return CreateFileDropData([filePath]);
    }

    internal static DataObject CreateFileDropData(IReadOnlyList<string> filePaths)
    {
        var data = new DataObject();
        data.SetData(DataFormats.FileDrop, filePaths.Select(Path.GetFullPath).ToArray());

        // CFSTR_PREFERREDDROPEFFECT/DROPEFFECT_COPY tells Explorer and the desktop that the queue
        // file must be copied, never moved away from MyCapture's staging area.
        data.SetData(
            PreferredDropEffectFormat,
            new MemoryStream(BitConverter.GetBytes((int)DragDropEffects.Copy), writable: false));
        return data;
    }

    /// <summary>
    /// Resolves immutable paths and acquires leases on the owner. Nothing is copied yet, so a drag can
    /// start at once; the copies are written when <see cref="PreparedDrag.StartCopying"/> is called.
    /// </summary>
    internal PreparedDrag BeginBatch(IReadOnlyList<CaptureRecord> records)
    {
        if (records.Any(record => record.FolderId is not null || !string.IsNullOrWhiteSpace(record.Title)))
        {
            GalleryFolderExportService exporter = CreateFolderExporter();
            return exporter.BeginDrag(exporter.BuildCapturePlan(records));
        }

        var leases = new List<IDisposable>();
        try
        {
            var plans = records.Select(record =>
            {
                if (Queue.Find(record.Id) != record) throw new InvalidOperationException("Capture is no longer available.");
                leases.Add(Queue.AcquireEvictionLease(record.Id));
                return (Record: record, Revision: record.ContentRevision, Source: ResolveSource(record), Timestamp: _clock());
            }).ToArray();
            string batchId = Guid.NewGuid().ToString("N");
            var paths = new List<string>();
            return new PreparedDrag(
                cancellationToken =>
                {
                    for (int index = 0; index < plans.Length; index++)
                    {
                        var plan = plans[index];
                        paths.Add(StageSource(plan.Source, plan.Record.IsVideo, plan.Timestamp,
                            cancellationToken, stageVideo: true, uniqueSuffix: $"-{batchId}-{index + 1}"));
                        StagedFileForTest?.Invoke(paths.Count);
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    return paths.ToArray();
                },
                discard: () => { foreach (string path in paths) GalleryExportFiles.RemoveCopyBestEffort(path); },
                isCurrent: () => plans.All(plan => Queue.Find(plan.Record.Id) == plan.Record
                    && plan.Record.ContentRevision == plan.Revision),
                leases);
        }
        catch
        {
            foreach (IDisposable lease in leases) lease.Dispose();
            throw;
        }
    }

    /// <summary>Whole folders leave from the same staging area, which the Store build must not virtualize.</summary>
    internal GalleryFolderExportService CreateFolderExporter() =>
        new(Queue, _stagingRoot, _clock) { StagedFileForTest = StagedFileForTest };

    /// <summary>Ends a drag, then removes copies past their retention, where neither can hold up a gesture.</summary>
    internal async Task EndDragAsync(PreparedDrag drag)
    {
        await drag.CloseAsync();
        DateTimeOffset cutoff = _clock() - DefaultRetention;
        await Task.Run(() => CleanupExpiredBestEffort(cutoff));
    }

    internal Action<int>? StagedFileForTest { get; set; }

    internal DragDropEffects BeginDrag(DependencyObject dragSource, CaptureRecord record)
    {
        ArgumentNullException.ThrowIfNull(dragSource);
        using IDisposable evictionLease = Queue.AcquireEvictionLease(record.Id);
        string stagedPath = PrepareExport(record);
        DataObject data = CreateFileDropData(stagedPath);
        return DragDrop.DoDragDrop(dragSource, data, DragDropEffects.Copy);
    }

    internal void CleanupExpiredBestEffort(DateTimeOffset cutoff) => GalleryExportFiles.Cleanup(_stagingRoot, cutoff);
}
