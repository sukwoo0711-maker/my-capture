using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Capture;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.Core.Annotations;
using MyCapture.Core.Capture;
using MyCapture.Core.Localization;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Platform.Imaging;
using MyCapture.Tests;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// A capture saved before its page and application were read receives them afterwards, exactly as an
/// immediate save would have stored them, and never resurrects a capture deleted in the meantime.
/// </summary>
public sealed class CaptureSourceBackfillTests
{
    private const string Url = "https://example.com/pull/313?view=split#review";
    private const string Tag = "웹페이지";
    private static readonly CaptureSourceDetails Edge = new("Microsoft Edge", @"C:\Edge\msedge.exe");

    [Fact]
    public void LateSourceReachesRecordMetadataIndexAndBothImages() => StaTestHost.Run(() =>
    {
        using var library = new Library();
        CaptureRecord record = library.SaveWithoutSource();
        long bytesBefore = record.TotalBytes;
        long added = PngSourceUrlMetadata.WithSourceUrl(File.ReadAllBytes(
            library.Queue.GetFilePath(record, CaptureFileNames.Original)), Url).Length
            - new FileInfo(library.Queue.GetFilePath(record, CaptureFileNames.Original)).Length;
        int persisted = 0;
        library.Persistence.ImagePersisted += (_, _) => persisted++;

        Assert.True(library.Persistence.BackfillSourceAsync(record, Url, Edge, Tag).GetAwaiter().GetResult());

        Assert.Equal(Url, record.SourcePageUrl);
        Assert.Equal(Edge, record.SourceDetails);
        Assert.Equal(Tag, record.Tags);
        Assert.Equal(1, persisted);
        Assert.False(library.Persistence.IsBusy(record.Id));
        CaptureRecord reloaded = Assert.Single(library.Reload().Records);
        Assert.Equal(Url, reloaded.SourcePageUrl);
        Assert.Equal(Edge, reloaded.SourceDetails);
        Assert.Equal(Tag, reloaded.Tags);
        CaptureRecord meta = JsonSerializer.Deserialize<CaptureRecord>(
            File.ReadAllText(library.Queue.GetFilePath(record, CaptureFileNames.Meta)),
            MyCapture.Core.Serialization.JsonDefaults.Readable)!;
        Assert.Equal(Url, meta.SourcePageUrl);
        Assert.Equal(Edge, meta.SourceDetails);

        foreach (string name in new[] { CaptureFileNames.Original, CaptureFileNames.Rendered })
        {
            string path = library.Queue.GetFilePath(record, name);
            byte[] png = File.ReadAllBytes(path);
            // Same bytes as a save that knew the page: the link only, never the application.
            Assert.Equal(Url, PngSourceUrlMetadata.TryReadSourceUrl(png));
            Assert.False(png.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Edge.AppPath)) >= 0);
            Assert.NotNull(ImageCodec.TryLoad(path));
            Assert.False(File.Exists(path + AtomicFile.BackupSuffix));
        }

        // One picture under both names before the link is added, and one after it.
        Assert.True(MyCapture.Core.Storage.SharedFile.IsSame(library.Queue.GetFilePath(record, CaptureFileNames.Original),
            library.Queue.GetFilePath(record, CaptureFileNames.Rendered)));
        Assert.Equal(added, record.TotalBytes - bytesBefore);
    });

    [Fact]
    public void LateSourceNeverReplacesDetailsTheCaptureAlreadyHas() => StaTestHost.Run(() =>
    {
        using var library = new Library();
        CaptureRecord record = library.SaveWithoutSource(sourcePageUrl: "https://example.org/known");
        record.Tags = "내 태그";
        Assert.False(library.Persistence.BackfillSourceAsync(record, Url, Edge, Tag).GetAwaiter().GetResult());
        Assert.Equal("https://example.org/known", record.SourcePageUrl);
        Assert.True(record.SourceDetails.IsEmpty);

        CaptureRecord tagged = library.SaveWithoutSource();
        tagged.Tags = "내 태그";
        Assert.True(library.Persistence.BackfillSourceAsync(tagged, Url, Edge, Tag).GetAwaiter().GetResult());
        Assert.Equal("내 태그", tagged.Tags); // Tags the user typed meanwhile are kept.

        CaptureRecord empty = library.SaveWithoutSource();
        Assert.False(library.Persistence.BackfillSourceAsync(empty, "", CaptureSourceDetails.Empty, Tag).GetAwaiter().GetResult());
        Assert.Empty(empty.Tags);
    });

    [Fact]
    public void CaptureDeletedBeforeItsSourceArrivesIsNeverWrittenAgain() => StaTestHost.Run(() =>
    {
        using var library = new Library();
        CaptureRecord record = library.SaveWithoutSource();
        string directory = library.Queue.GetDirectory(record);
        Assert.True(library.Queue.Remove(record.Id));
        library.Queue.Save();
        Assert.False(Directory.Exists(directory));

        Assert.False(library.Persistence.BackfillSourceAsync(record, Url, Edge, Tag).GetAwaiter().GetResult());

        Assert.False(Directory.Exists(directory));
        Assert.Null(library.Queue.Find(record.Id));
        Assert.Empty(library.Reload().Records);
    });

    [Fact]
    public void UnsavedCaptureKeepsTheLateSourceInMemoryForItsOwnLaterSave() => StaTestHost.Run(() =>
    {
        using var library = new Library();
        BitmapSource bitmap = Bitmap();
        CaptureRecord pending = CapturePersistenceService.CreatePendingRecord(bitmap, 1, "Docs", "DISPLAY1");
        Assert.True(library.Persistence.BackfillSourceAsync(pending, Url, Edge, Tag, unpublished: true)
            .GetAwaiter().GetResult());
        Assert.False(Directory.Exists(library.Queue.GetDirectory(pending)));
        Assert.Equal(Url, pending.SourcePageUrl);

        // The retry that saves it writes the page exactly as a direct save does.
        library.Persistence.PersistPendingOriginalAsync(pending, bitmap).GetAwaiter().GetResult();
        Assert.Equal(Url, PngSourceUrlMetadata.TryReadSourceUrl(
            File.ReadAllBytes(library.Queue.GetFilePath(pending, CaptureFileNames.Original))));
        Assert.Equal(Edge, Assert.Single(library.Reload().Records).SourceDetails);
    });

    [Fact]
    public void EditorSaveStartedDuringTheBackfillWaitsForItAndKeepsThePage() => StaTestHost.Run(() =>
    {
        using var library = new Library();
        CaptureRecord record = library.SaveWithoutSource();
        Task<bool> backfill = library.Persistence.BackfillSourceAsync(record, Url, Edge, Tag);
        // The backfill owns the capture's write slot while it embeds the link in the images.
        Assert.True(library.Persistence.IsWriteInProgress(record.Id) || backfill.IsCompleted);
        BitmapSource edited = Bitmap(0x20);
        library.Persistence.FinalizeAsync(record, edited, AnnotationDocument.CreateFor(edited.PixelWidth, edited.PixelHeight),
            new Dictionary<string, BitmapSource>()).GetAwaiter().GetResult();

        Assert.True(backfill.GetAwaiter().GetResult());
        Assert.Equal(1, record.ContentRevision);
        Assert.Equal(Url, PngSourceUrlMetadata.TryReadSourceUrl(
            File.ReadAllBytes(library.Queue.GetFilePath(record, CaptureFileNames.Rendered))));
        Assert.Equal(Url, Assert.Single(library.Reload().Records).SourcePageUrl);
    });

    /// <summary>One capture takes one publication when its source was read before its files were finished.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SourceReadWhileTheFilesAreWrittenGoesOutWithTheFirstPublication(bool webpage) => StaTestHost.Run(() =>
    {
        using var library = new Library();
        string url = webpage ? Url : string.Empty;
        var read = new TaskCompletionSource<CaptureSelectionSource>(TaskCreationOptions.RunContinuationsAsynchronously);
        library.Persistence.OriginalStageCompleted = (_, stage, _) =>
        {
            if (stage == "rendered") read.SetResult(new CaptureSelectionSource("Docs", url, Edge));
        };
        int persisted = 0;
        library.Persistence.ImagePersisted += (_, _) => persisted++;
        List<string> writes = library.ObservePublications();
        BitmapSource bitmap = Bitmap();
        CaptureRecord record = CapturePersistenceService.CreatePendingRecord(bitmap, 1, "Docs", "DISPLAY1");
        library.Persistence.PersistPendingOriginalAsync(record, bitmap, lateSource: read.Task).GetAwaiter().GetResult();
        // The capture handler still offers the same read afterwards.
        Assert.False(library.Persistence.BackfillSourceAsync(record, url, Edge, Tag, imagesLater: true).GetAwaiter().GetResult());

        Assert.Single(writes, path => path == library.Paths.IndexFile);
        Assert.Single(writes, path => Path.GetFileName(path) == CaptureFileNames.Meta);
        Assert.Equal(1, persisted);
        CaptureRecord reloaded = Assert.Single(library.Reload().Records);
        Assert.Equal(url, reloaded.SourcePageUrl);
        Assert.Equal(Edge, reloaded.SourceDetails);
        Assert.Equal(webpage ? UiText.Get("Capture.WebpageTag") : string.Empty, reloaded.Tags);
        // Only a page belongs in the image files, and they were written before it was known.
        Assert.Equal(webpage, library.Persistence.HasUnlinkedImages);
    });

    [Fact]
    public void SourceReadAfterTheSaveIsPublishedOnceAndItsImagesWaitForAQuietMoment() => StaTestHost.Run(() =>
    {
        using var library = new Library();
        CaptureRecord record = library.SaveWithoutSource();
        string[] images = [.. new[] { CaptureFileNames.Original, CaptureFileNames.Rendered }.Select(name => library.Queue.GetFilePath(record, name))];
        byte[][] before = [.. images.Select(File.ReadAllBytes)];
        long bytes = record.TotalBytes;
        List<string> writes = library.ObservePublications();

        Assert.True(library.Persistence.BackfillSourceAsync(record, Url, Edge, Tag, imagesLater: true).GetAwaiter().GetResult());
        Assert.Single(writes, path => path == library.Paths.IndexFile);
        Assert.Equal(Url, Assert.Single(library.Reload().Records).SourcePageUrl);
        // The next capture is still being taken: neither PNG is touched.
        library.Persistence.LinkImagesAsync(() => false).GetAwaiter().GetResult();
        Assert.True(library.Persistence.HasUnlinkedImages);
        Assert.Equal(before, images.Select(File.ReadAllBytes));

        int persisted = 0;
        library.Persistence.ImagePersisted += (_, _) => persisted++;
        library.Persistence.LinkImagesAsync(() => true).GetAwaiter().GetResult();
        byte[][] linked = [.. before.Select(png => PngSourceUrlMetadata.WithSourceUrl(png, Url))];
        Assert.Equal(linked, images.Select(File.ReadAllBytes));
        Assert.False(library.Persistence.HasUnlinkedImages);
        Assert.False(library.Persistence.IsBusy(record.Id));
        // One picture under both names, before the page is in it and after.
        Assert.True(MyCapture.Core.Storage.SharedFile.IsSame(images[0], images[1]));
        Assert.Equal(bytes + linked[0].Length - before[0].Length, record.TotalBytes);
        Assert.Equal(record.TotalBytes, Assert.Single(library.Reload().Records).TotalBytes);
        Assert.Equal(0, persisted); // Nothing the library shows changed.

        writes.Clear();
        library.Persistence.LinkImagesAsync(() => true).GetAwaiter().GetResult();
        Assert.Empty(writes);
    });

    [Fact]
    public void CopiesThatLeaveBeforeTheImagesCarryThePageCarryIt() => StaTestHost.Run(() =>
    {
        using var library = new Library();
        CaptureRecord record = library.SaveWithoutSource();
        string rendered = library.Queue.GetFilePath(record, CaptureFileNames.Rendered);
        byte[] before = File.ReadAllBytes(rendered);
        Assert.True(library.Persistence.BackfillSourceAsync(record, Url, Edge, Tag, imagesLater: true).GetAwaiter().GetResult());

        var exporter = new GalleryDragExportService(library.Queue, Path.Combine(library.Root, "staging"));
        byte[] linked = PngSourceUrlMetadata.WithSourceUrl(before, Url);
        Assert.NotEqual(before.Length, linked.Length);
        Assert.Equal(linked, File.ReadAllBytes(exporter.PrepareExport(record)));
        Assert.Equal(linked, File.ReadAllBytes(exporter.PrepareOpenWithAsync(record).GetAwaiter().GetResult()));
        record.Title = "Release notes"; // A named capture leaves through the folder export.
        Assert.Equal(linked, File.ReadAllBytes(exporter.PrepareExport(record)));
        Assert.Equal(before, File.ReadAllBytes(rendered));

        // The copies were the file the library holds later, which then leaves as it is.
        library.Persistence.LinkImagesAsync(() => true).GetAwaiter().GetResult();
        Assert.Equal(linked, File.ReadAllBytes(rendered));
        Assert.Equal(linked, File.ReadAllBytes(exporter.PrepareExport(record)));
    });

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    [InlineData(33)]
    [InlineData(4096)]
    [InlineData(-1)]
    public void ThePageChangesNoOtherCopiedFile(int length) => StaTestHost.Run(() =>
    {
        using var library = new Library();
        // A recording (no PNG at all), or a PNG that already has a page of its own.
        byte[] content = length < 0 ? ImageCodec.EncodePng(Bitmap(), "https://example.org/known")
            : [.. Enumerable.Range(0, length).Select(index => (byte)(index * 31))];
        string source = Path.Combine(library.Root, "source.bin");
        File.WriteAllBytes(source, content);
        string copy = Path.Combine(library.Root, "copy.bin");
        GalleryExportFiles.Copy(source, copy, CancellationToken.None, pageUrl: Url);
        Assert.Equal(content, File.ReadAllBytes(copy));
    });

    [Fact]
    public void EditorSaveStartedWhileItsImagesAreLinkedWaitsForThem() => StaTestHost.Run(() =>
    {
        using var library = new Library();
        CaptureRecord record = library.SaveWithoutSource();
        Assert.True(library.Persistence.BackfillSourceAsync(record, Url, Edge, Tag, imagesLater: true).GetAwaiter().GetResult());
        var linking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        library.Persistence.BeforeOriginalRewriteForTest = _ => { linking.SetResult(); return resume.Task; };
        Task link = library.Persistence.LinkImagesAsync(() => true);
        Assert.True(linking.Task.Wait(TimeSpan.FromSeconds(10)));
        BitmapSource edited = Bitmap(0x20);
        Task save = library.Persistence.FinalizeAsync(record, edited,
            AnnotationDocument.CreateFor(edited.PixelWidth, edited.PixelHeight), new Dictionary<string, BitmapSource>());
        Assert.False(save.IsCompleted);
        resume.SetResult();
        link.GetAwaiter().GetResult();
        save.GetAwaiter().GetResult();

        Assert.Equal(1, record.ContentRevision);
        foreach (string name in new[] { CaptureFileNames.Original, CaptureFileNames.Rendered })
            Assert.Equal(Url, PngSourceUrlMetadata.TryReadSourceUrl(library.Queue.GetFilePath(record, name)));
    });

    private static BitmapSource Bitmap(byte value = 0x7A)
    {
        byte[] pixels = Enumerable.Repeat(value, 12 * 8 * 4).ToArray();
        BitmapSource bitmap = BitmapSource.Create(12, 8, 96, 96, PixelFormats.Bgra32, null, pixels, 12 * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private sealed class Library : IDisposable
    {
        private readonly string _root = TestRecycleBin.CreateTempSubdirectory("mycapture-backfill-").FullName;
        private readonly AppPaths _paths;
        private readonly AppSettings _settings = new();

        internal Library()
        {
            _paths = AppPaths.CreateForRoot(_root);
            Queue = new CaptureQueue(_paths, _settings.Queue, NullLogger<CaptureQueue>.Instance);
            // As the app does: a removed capture's folder is deleted.
            Queue.Evicted += (_, e) =>
            {
                string directory = Queue.GetDirectory(e.Record);
                if (Directory.Exists(directory)) global::MyCapture.Core.Storage.OwnedFileRemoval.DeleteDirectory(directory, recursive: true);
            };
            Persistence = new CapturePersistenceService(Queue, _paths, () => _settings.Queue,
                NullLogger<CapturePersistenceService>.Instance);
        }

        internal CaptureQueue Queue { get; }

        internal CapturePersistenceService Persistence { get; }

        internal AppPaths Paths => _paths;

        internal string Root => _root;

        /// <summary>The metadata and index files written from now on, in order.</summary>
        internal List<string> ObservePublications()
        {
            var writes = new List<string>();
            Queue.BeforePublicationWriteForTest = (path, _) => { lock (writes) writes.Add(path); };
            return writes;
        }

        internal CaptureRecord SaveWithoutSource(string sourcePageUrl = "")
        {
            BitmapSource bitmap = Bitmap();
            CaptureRecord record = CapturePersistenceService.CreatePendingRecord(bitmap, 1, "Docs", "DISPLAY1",
                sourcePageUrl: sourcePageUrl);
            return Persistence.PersistPendingOriginalAsync(record, bitmap).GetAwaiter().GetResult();
        }

        internal CaptureQueue Reload()
        {
            var reloaded = new CaptureQueue(_paths, _settings.Queue, NullLogger<CaptureQueue>.Instance);
            reloaded.Load();
            return reloaded;
        }

        public void Dispose() => TestRecycleBin.DeleteDirectory(_root, recursive: true);
    }
}
