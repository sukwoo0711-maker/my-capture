using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.Core.Queue;
using MyCapture.Core.Serialization;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class AsyncCapturePublicationTests
{
    [Fact]
    public void NewOriginal_PromotesTheFinalJournalAfterIndexWriteBeforeNotifying() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        var persistence = fixture.Persistence();
        BitmapSource image = Screen();
        var record = CapturePersistenceService.CreatePendingRecord(image, 1.25, "원본", "DISPLAY1",
            sourcePageUrl: "https://example.com/capture");
        string pending = fixture.Queue.GetFilePath(record, CaptureFileNames.OriginalPending);
        string meta = fixture.Queue.GetFilePath(record, CaptureFileNames.Meta);
        var files = new RecoverableFileRemoval();
        int owner = Environment.CurrentManagedThreadId;
        int notifications = 0;
        string? pendingIdentity = null;
        byte[]? pendingBytes = null;
        fixture.Queue.BeforePublicationWriteForTest = (path, _) =>
        {
            if (path != fixture.Paths.IndexFile) return;
            Assert.False(File.Exists(path));
            Assert.False(File.Exists(meta));
            pendingIdentity = files.GetIdentity(pending);
            pendingBytes = File.ReadAllBytes(pending);
        };
        persistence.ImagePersisted += (_, saved) =>
        {
            notifications++;
            Assert.Equal(owner, Environment.CurrentManagedThreadId);
            Assert.Same(record, saved);
            Assert.True(saved.TotalBytes > 0);
            Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(saved, JsonDefaults.Readable), pendingBytes);
            Assert.False(File.Exists(pending));
            Assert.False(File.Exists(pending + AtomicFile.BackupSuffix));
            Assert.Equal(pendingIdentity, files.GetIdentity(meta));
            Assert.Equal(pendingBytes, File.ReadAllBytes(meta));
            var index = JsonSerializer.Deserialize<CaptureIndexFile>(File.ReadAllBytes(fixture.Paths.IndexFile), JsonDefaults.Compact);
            CaptureRecord indexed = Assert.Single(index!.Records);
            Assert.Equal(saved.Id, indexed.Id);
            Assert.Equal(saved.TotalBytes, indexed.TotalBytes);
            Assert.Equal(saved.SourcePageUrl, indexed.SourcePageUrl);
        };

        Task<CaptureRecord> save = persistence.PersistPendingOriginalAsync(record, image,
            png: new CapturePng(image, record.SourcePageUrl));
        PumpUntil(() => save.IsCompleted);
        Assert.Same(record, save.GetAwaiter().GetResult());
        Assert.Equal(1, notifications);
        Assert.False(persistence.IsBusy(record.Id));
    });

    [Fact]
    public void NewOriginal_IndexFailureMergesFinalJournalIntoValidIndexAndRecoversOnRestart() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        var persistence = fixture.Persistence();
        BitmapSource image = Screen();
        Task<CaptureRecord> first = persistence.PersistOriginalAsync(image, 1, "indexed", "DISPLAY1");
        PumpUntil(() => first.IsCompleted);
        CaptureRecord existing = first.GetAwaiter().GetResult();
        byte[] indexBefore = File.ReadAllBytes(fixture.Paths.IndexFile);
        var record = CapturePersistenceService.CreatePendingRecord(image, 1.5, "pending", "DISPLAY2",
            sourcePageUrl: "https://example.com/recover");
        string pending = fixture.Queue.GetFilePath(record, CaptureFileNames.OriginalPending);
        string meta = fixture.Queue.GetFilePath(record, CaptureFileNames.Meta);
        string original = fixture.Queue.GetFilePath(record, CaptureFileNames.Original);
        int notifications = 0;
        persistence.ImagePersisted += (_, _) => notifications++;
        var failure = new IOException("Injected index write failure");
        fixture.Queue.BeforePublicationWriteForTest = (path, _) =>
        {
            if (path == fixture.Paths.IndexFile) throw failure;
        };
        Task<CaptureRecord> save = persistence.PersistPendingOriginalAsync(record, image,
            png: new CapturePng(image, record.SourcePageUrl));
        PumpUntil(() => save.IsCompleted);
        Assert.Same(failure, Assert.Throws<IOException>(() => save.GetAwaiter().GetResult()));
        Assert.Equal(0, notifications);
        Assert.True(persistence.IsBusy(record.Id));
        Assert.False(fixture.Queue.Remove(record.Id));
        Assert.Equal(indexBefore, File.ReadAllBytes(fixture.Paths.IndexFile));
        Assert.False(File.Exists(meta));
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(record, JsonDefaults.Readable), File.ReadAllBytes(pending));
        byte[] originalPng = File.ReadAllBytes(original);

        var startup = new CaptureQueue(fixture.Paths, new QueueSettings(), NullLogger<CaptureQueue>.Instance);
        using (startup.SuspendEviction())
        {
            startup.Load();
            Assert.Equal(2, startup.Count);
            Assert.NotNull(startup.Find(existing.Id));
            CaptureRecord merged = Assert.IsType<CaptureRecord>(startup.Find(record.Id));
            Assert.Equal(record.TotalBytes, merged.TotalBytes);
            Assert.Equal(record.SourcePageUrl, merged.SourcePageUrl);
            Assert.True(File.Exists(pending));
            var recovery = fixture.Persistence(startup);
            Assert.False(recovery.IsBusy(record.Id));
        }
        Assert.False(File.Exists(pending));
        Assert.Equal(originalPng, File.ReadAllBytes(original));
        Assert.Equal(originalPng, File.ReadAllBytes(startup.GetFilePath(record, CaptureFileNames.Rendered)));
        var reloaded = new CaptureQueue(fixture.Paths, new QueueSettings(), NullLogger<CaptureQueue>.Instance);
        reloaded.Load();
        Assert.Equal(2, reloaded.Count);
        Assert.NotNull(reloaded.Find(existing.Id));
        CaptureRecord repaired = Assert.IsType<CaptureRecord>(reloaded.Find(record.Id));
        Assert.Equal(record.SourcePageUrl, repaired.SourcePageUrl);
        // rendered.png is original.png under a second name, before and after the recovery.
        Assert.True(SharedFile.IsSame(original, reloaded.GetFilePath(repaired, CaptureFileNames.Rendered)));
        string[] artifacts = [CaptureFileNames.Original, CaptureFileNames.Layers, CaptureFileNames.Thumbnail];
        Assert.Equal(artifacts.Sum(name => new FileInfo(reloaded.GetFilePath(repaired, name)).Length), repaired.TotalBytes);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(repaired, JsonDefaults.Readable), File.ReadAllBytes(meta));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NewOriginal_ConcurrentMetaCreationDoesNotOverwriteTheOtherFileOrReportSuccess(bool validOtherRecord) => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        var persistence = fixture.Persistence();
        BitmapSource image = Screen();
        var record = CapturePersistenceService.CreatePendingRecord(image, 1, "collision", "DISPLAY1");
        string pending = fixture.Queue.GetFilePath(record, CaptureFileNames.OriginalPending);
        string meta = fixture.Queue.GetFilePath(record, CaptureFileNames.Meta);
        int notifications = 0;
        persistence.ImagePersisted += (_, _) => notifications++;
        var foreign = CapturePersistenceService.CreatePendingRecord(image, 1, "another capture", "DISPLAY2");
        Assert.NotEqual(record.Id, foreign.Id);
        byte[] external = validOtherRecord
            ? JsonSerializer.SerializeToUtf8Bytes(foreign, JsonDefaults.Readable)
            : "unrelated data"u8.ToArray();
        fixture.Queue.BeforePublicationWriteForTest = (path, _) =>
        {
            if (path != fixture.Paths.IndexFile) return;
            Assert.True(File.Exists(pending));
            using var other = new FileStream(meta, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            other.Write(external);
        };
        Task<CaptureRecord> save = persistence.PersistPendingOriginalAsync(record, image,
            png: new CapturePng(image, record.SourcePageUrl));
        PumpUntil(() => save.IsCompleted);
        Assert.ThrowsAny<IOException>(() => save.GetAwaiter().GetResult());
        Assert.Equal(0, notifications);
        Assert.True(persistence.IsBusy(record.Id));
        Assert.False(fixture.Queue.Remove(record.Id));
        fixture.Queue.BeforePublicationWriteForTest = null;
        Assert.DoesNotContain(record, fixture.Gallery.RecordsMissingOcr());
        var attempt = fixture.Queue.CacheMissingOcrAsync([new(record.Id, 0, "late", "en", OcrQuality.Accurate)]);
        PumpUntil(() => attempt.IsCompleted);
        Assert.Equal(0, attempt.GetAwaiter().GetResult());
        Assert.False(fixture.Gallery.CacheOcr(record.Id, "manual", "en"));
        Assert.Equal(external, File.ReadAllBytes(meta));
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(record, JsonDefaults.Readable), File.ReadAllBytes(pending));
        var index = JsonSerializer.Deserialize<CaptureIndexFile>(File.ReadAllBytes(fixture.Paths.IndexFile), JsonDefaults.Compact);
        Assert.Equal(record.Id, Assert.Single(index!.Records).Id);

        // A retry must detect the real conflict without another injected failure.
        fixture.Queue.BeforePublicationWriteForTest = null;
        const string lateUrl = "https://example.com/late";
        Assert.True(persistence.BackfillSourceAsync(record, lateUrl, null, "", unpublished: true)
            .GetAwaiter().GetResult());
        Assert.Equal(lateUrl, record.SourcePageUrl);
        Assert.Equal(0, notifications);
        AssertUnresolved(fixture.Queue, persistence);
        Task<CaptureRecord> retry = persistence.PersistPendingOriginalAsync(record, image,
            png: new CapturePng(image, record.SourcePageUrl));
        PumpUntil(() => retry.IsCompleted);
        Assert.ThrowsAny<IOException>(() => retry.GetAwaiter().GetResult());
        Assert.Equal(0, notifications);
        AssertUnresolved(fixture.Queue, persistence);

        var restarted = new CaptureQueue(fixture.Paths, new QueueSettings(), NullLogger<CaptureQueue>.Instance);
        CapturePersistenceService recovery;
        using (restarted.SuspendEviction())
        {
            restarted.Load();
            recovery = fixture.Persistence(restarted);
        }
        AssertUnresolved(restarted, recovery);

        void AssertUnresolved(CaptureQueue queue, CapturePersistenceService service)
        {
            Assert.Equal(record.Id, Assert.Single(queue.Records).Id);
            Assert.True(service.IsBusy(record.Id));
            Assert.False(queue.Remove(record.Id));
            Assert.Equal(external, File.ReadAllBytes(meta));
            var journal = JsonSerializer.Deserialize<CaptureRecord>(File.ReadAllBytes(pending), JsonDefaults.Compact);
            Assert.Equal(record.Id, journal!.Id);
        }
    });

    [Fact]
    public void NewOriginal_ChangedJournalDuringIndexWriteIsNeverPromoted() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        var persistence = fixture.Persistence();
        BitmapSource image = Screen();
        var record = CapturePersistenceService.CreatePendingRecord(image, 1, "before", "DISPLAY1");
        string pending = fixture.Queue.GetFilePath(record, CaptureFileNames.OriginalPending);
        string meta = fixture.Queue.GetFilePath(record, CaptureFileNames.Meta);
        int notifications = 0;
        persistence.ImagePersisted += (_, _) => notifications++;
        byte[]? changed = null;
        fixture.Queue.BeforePublicationWriteForTest = (path, _) =>
        {
            if (path != fixture.Paths.IndexFile) return;
            // Keep the file, record ID and byte count identical. Merely checking
            // the journal's existence, identity or length cannot detect this edit.
            byte[] before = File.ReadAllBytes(pending);
            var journal = JsonSerializer.Deserialize<CaptureRecord>(before, JsonDefaults.Readable)!;
            Assert.Equal("before", journal.SourceWindowTitle);
            journal.SourceWindowTitle = "edited";
            byte[] replacement = JsonSerializer.SerializeToUtf8Bytes(journal, JsonDefaults.Readable);
            Assert.Equal(before.Length, replacement.Length);
            File.WriteAllBytes(pending, replacement);
            changed = replacement;
        };

        Task<CaptureRecord> save = persistence.PersistPendingOriginalAsync(record, image,
            png: new CapturePng(image, record.SourcePageUrl));
        PumpUntil(() => save.IsCompleted);
        Assert.ThrowsAny<IOException>(() => save.GetAwaiter().GetResult());
        Assert.NotNull(changed);
        Assert.Equal(0, notifications);
        Assert.True(persistence.IsBusy(record.Id));
        Assert.False(fixture.Queue.Remove(record.Id));
        Assert.False(File.Exists(meta));
        Assert.Equal(changed, File.ReadAllBytes(pending));
    });

    private static BitmapSource Screen()
    {
        var image = BitmapSource.Create(32, 19, 96, 96, PixelFormats.Bgr32, null, new byte[32 * 19 * 4], 32 * 4);
        image.Freeze();
        return image;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Original_WaitsForDurability_ProtectsRecord_AndRetainsMarkerOnFailure(bool fail) => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int owner = Environment.CurrentManagedThreadId;
        int notifiedThread = 0;
        var persistence = new CapturePersistenceService(fixture.Queue, fixture.Paths, () => new QueueSettings(),
            NullLogger<CapturePersistenceService>.Instance);
        persistence.ImagePersisted += (_, _) => notifiedThread = Environment.CurrentManagedThreadId;
        fixture.Queue.BeforePublicationWriteForTest = (_, _) =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            if (fail) throw new IOException("injected publication failure");
        };
        var image = BitmapSource.Create(16, 16, 96, 96, PixelFormats.Bgra32, null, new byte[16 * 16 * 4], 64);
        image.Freeze();
        Task<CaptureRecord> pending = persistence.PersistOriginalAsync(image, 1, "synthetic", "synthetic");
        try
        {
            PumpUntil(() => entered.IsSet);
            CaptureRecord record = Assert.Single(fixture.Queue.Records);
            string marker = fixture.Queue.GetFilePath(record, CaptureFileNames.OriginalPending);
            Assert.True(File.Exists(marker));
            Assert.False(pending.IsCompleted);
            Assert.Equal(0, notifiedThread);
            Assert.True(persistence.IsBusy(record.Id));
            Assert.False(fixture.Queue.Remove(record.Id));
            release.Set();
            PumpUntil(() => pending.IsCompleted);
            if (fail)
            {
                Assert.Throws<IOException>(() => pending.GetAwaiter().GetResult());
                Assert.True(File.Exists(marker));
                Assert.True(persistence.IsBusy(record.Id));
                Assert.Equal(0, notifiedThread);
            }
            else
            {
                Assert.Same(record, pending.GetAwaiter().GetResult());
                Assert.False(File.Exists(marker));
                Assert.False(persistence.IsBusy(record.Id));
                Assert.Equal(owner, notifiedThread);
                Assert.True(File.Exists(fixture.Paths.IndexFile));
            }
        }
        finally { release.Set(); PumpUntil(() => pending.IsCompleted); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Ocr_RechecksRevisionAndExistenceAfterCapacityWait(bool remove) => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        CaptureRecord record = fixture.AddRecord();
        var slots = new List<CaptureWriteReservation>();
        try
        {
            for (int i = 0; i < 8; i++) slots.Add(fixture.Queue.ReservePublicationAsync().GetAwaiter().GetResult());
            Task<bool> pending = fixture.Gallery.CacheOcrAsync(record.Id, "stale", "en", record.ContentRevision);
            Assert.False(pending.IsCompleted);
            if (remove) Assert.True(fixture.Queue.Remove(record.Id));
            else record.ContentRevision++;
            slots[0].Dispose();
            PumpUntil(() => pending.IsCompleted);
            Assert.False(pending.GetAwaiter().GetResult());
            Assert.NotEqual("stale", record.OcrText);
            Assert.False(File.Exists(fixture.Paths.IndexFile));
        }
        finally { foreach (CaptureWriteReservation slot in slots) slot.Dispose(); }
    });

    [Fact]
    public void AcceptedOcr_CannotWriteAfterEviction_AndFinalSaveDrainsIt() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        CaptureRecord record = fixture.AddRecord();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        fixture.Queue.BeforePublicationWriteForTest = (_, _) =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
        };
        Task<bool> pending = fixture.Gallery.CacheOcrAsync(record.Id, "durable", "en", record.ContentRevision);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            Assert.False(fixture.Queue.Remove(record.Id));
            release.Set();
            // Like OnExit, the dispatcher can synchronously drain disk before await continuations run.
            fixture.Queue.Save();
            Assert.True(File.Exists(fixture.Queue.GetFilePath(record, CaptureFileNames.Meta)));
            PumpUntil(() => pending.IsCompleted);
            Assert.True(pending.GetAwaiter().GetResult());
            Assert.True(fixture.Queue.Remove(record.Id));
            TestRecycleBin.DeleteDirectory(fixture.Queue.GetDirectory(record), recursive: true);
            fixture.Queue.Save();
            Assert.False(Directory.Exists(fixture.Queue.GetDirectory(record)));
        }
        finally { release.Set(); PumpUntil(() => pending.IsCompleted); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingFolderRestore_PreservesOnlyManualPin(bool wasPinned) => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        Assert.Same(fixture.Queue.SavedSearches, fixture.Queue.SavedSearches);
        CaptureRecord MissingFolder()
        {
            var record = new CaptureRecord
            {
                Width = 1, Height = 1, FolderId = Guid.NewGuid(), FolderSequence = 7,
                FolderPinBeforeAssignment = wasPinned, IsPinned = true,
            };
            record.RelativeDirectory = CaptureQueue.BuildRelativeDirectory(record.Id, record.CreatedAt);
            Directory.CreateDirectory(fixture.Queue.GetDirectory(record));
            File.WriteAllBytes(fixture.Queue.GetFilePath(record, CaptureFileNames.Original), [1]);
            return record;
        }
        var one = MissingFolder();
        fixture.Queue.RestoreRecord(one);
        var many = MissingFolder();
        var batch = fixture.Queue.RestoreRecordsAsync([many]);
        PumpUntil(() => batch.IsCompleted);
        batch.GetAwaiter().GetResult();
        foreach (var item in new[] { one, many })
        {
            Assert.Same(item, fixture.Queue.Find(item.Id));
            Assert.Equal(wasPinned, item.IsPinned);
            Assert.Null(item.FolderId);
            Assert.Null(item.FolderPinBeforeAssignment);
            Assert.Equal(0, item.FolderSequence);
        }
    });

    [Fact]
    public void IndexingDoesNotRenewRetention() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        CaptureRecord record = fixture.AddRecord();
        DateTimeOffset before = record.UpdatedAt = DateTimeOffset.UtcNow.AddHours(-2);
        Assert.True(fixture.Gallery.CacheOcr(record.Id, "one", "en"));
        Assert.Equal(before, record.UpdatedAt);
        Task<bool> pending = fixture.Gallery.CacheOcrAsync(record.Id, "", "en");
        PumpUntil(() => pending.IsCompleted);
        Assert.True(pending.GetAwaiter().GetResult());
        Assert.Equal(before, record.UpdatedAt);
    });

    [Fact]
    public void RebuildRejectsMalformedCommittedDimensionsButRepairsPendingPng() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        CaptureRecord Write(string name)
        {
            CaptureRecord record = fixture.AddRecord();
            record.Width = -1;
            record.Height = 1;
            Directory.CreateDirectory(fixture.Queue.GetDirectory(record));
            File.WriteAllBytes(fixture.Queue.GetFilePath(record, CaptureFileNames.Original),
                Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
            File.WriteAllBytes(fixture.Queue.GetFilePath(record, name), JsonSerializer.SerializeToUtf8Bytes(record));
            return record;
        }
        CaptureRecord invalid = Write(CaptureFileNames.Meta);
        CaptureRecord pending = Write(CaptureFileNames.OriginalPending);
        fixture.Queue.Load();
        Assert.Null(fixture.Queue.Find(invalid.Id));
        Assert.Equal(1, fixture.Queue.Find(pending.Id)?.Width);
    });

    [Fact]
    public void OcrBatchWritesOneIndexAndPreservesConcurrentManualRecognition() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        var batch = Enumerable.Range(0, 8).Select(i =>
        {
            var r = fixture.AddRecord();
            r.Width = r.Height = 1;
            Directory.CreateDirectory(fixture.Queue.GetDirectory(r));
            File.WriteAllBytes(fixture.Queue.GetFilePath(r, CaptureFileNames.Original), [1]);
            return new OcrCacheEntry(r.Id, r.ContentRevision, $"text{i}", "en", OcrQuality.Accurate);
        }).ToArray();
        var manual = fixture.Queue.Find(batch[0].Id)!;
        manual.OcrText = "manual";
        manual.OcrContentRevision = manual.ContentRevision;
        var stale = fixture.Queue.Find(batch[1].Id)!;
        stale.ContentRevision++;
        int meta = 0, index = 0;
        fixture.Queue.BeforePublicationWriteForTest = (path, _) =>
        {
            if (path == fixture.Paths.IndexFile) index++;
            else meta++;
        };
        var job = fixture.Queue.CacheMissingOcrAsync(batch);
        PumpUntil(() => job.IsCompleted);
        Assert.Equal(6, job.GetAwaiter().GetResult());
        Assert.Equal(6, meta);
        Assert.Equal(1, index);
        fixture.Queue.Load();
        Assert.Equal("manual", fixture.Queue.Find(manual.Id)!.OcrText);
        Assert.False(fixture.Queue.Find(stale.Id)!.HasCurrentOcrIndex);
        Assert.All(batch.Skip(2), entry => Assert.Equal(entry.Text, fixture.Queue.Find(entry.Id)!.OcrText));
    });

    [Fact]
    public void OcrBatchFailureCorrectsSidecarsAndRetainsOtherEdits() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        var record = fixture.AddRecord();
        record.Width = record.Height = 10;
        int writes = 0;
        fixture.Queue.BeforePublicationWriteForTest = (path, _) =>
        {
            if (path == fixture.Paths.IndexFile && ++writes == 1) throw new IOException("index fault");
        };
        var job = fixture.Queue.CacheMissingOcrAsync([new(record.Id, 0, "transient", "en", OcrQuality.Accurate)]);
        record.Title = "edited";
        PumpUntil(() => job.IsCompleted);
        Assert.Throws<IOException>(() => job.GetAwaiter().GetResult());
        Assert.False(record.HasCurrentOcrIndex);
        Assert.Equal("edited", record.Title);
        Assert.Equal(2, writes);
        Assert.DoesNotContain("transient", File.ReadAllText(fixture.Paths.IndexFile));
        Assert.DoesNotContain("transient", File.ReadAllText(fixture.Queue.GetFilePath(record, CaptureFileNames.Meta)));
    });

    [Fact]
    public void IdenticalManualOcrSurvivesFailedAutomaticWrite() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        var record = fixture.AddRecord();
        int writes = 0;
        fixture.Queue.BeforePublicationWriteForTest = (path, _) =>
        {
            if (path == fixture.Paths.IndexFile && ++writes == 1) throw new IOException("batch");
        };
        var job = fixture.Queue.CacheMissingOcrAsync([new(record.Id, 0, "same", "en", OcrQuality.Accurate)]);
        Assert.True(fixture.Gallery.CacheOcr(record.Id, "same", "en", 0, OcrQuality.Accurate));
        PumpUntil(() => job.IsCompleted);
        Assert.Throws<IOException>(() => job.GetAwaiter().GetResult());
        Assert.Equal("same", record.OcrText);
        Assert.Contains("same", File.ReadAllText(fixture.Paths.IndexFile));
    });

    private static void PumpUntil(Func<bool> condition)
    {
        long started = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(15)) throw new TimeoutException();
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
        private readonly string _root = TestRecycleBin.CreateTempSubdirectory("mycapture-publication-tests-").FullName;
        internal Fixture()
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            Paths = AppPaths.CreateForRoot(_root);
            Queue = new CaptureQueue(Paths, new QueueSettings(), NullLogger<CaptureQueue>.Instance);
            Gallery = new GalleryController(Queue, NullLogger<GalleryController>.Instance);
        }
        internal AppPaths Paths { get; }
        internal CaptureQueue Queue { get; }
        internal GalleryController Gallery { get; }
        internal CapturePersistenceService Persistence(CaptureQueue? queue = null) =>
            new(queue ?? Queue, Paths, () => new QueueSettings(), NullLogger<CapturePersistenceService>.Instance);
        internal CaptureRecord AddRecord()
        {
            var record = new CaptureRecord();
            record.RelativeDirectory = CaptureQueue.BuildRelativeDirectory(record.Id, record.CreatedAt);
            Queue.Add(record);
            return record;
        }
        public void Dispose()
        {
            SynchronizationContext.SetSynchronizationContext(_previous);
            TestRecycleBin.DeleteDirectory(_root, recursive: true);
        }
    }
}
