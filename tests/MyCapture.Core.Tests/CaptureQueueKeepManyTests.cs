using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using Xunit;

namespace MyCapture.Core.Tests;

/// <summary>Keeping a selection is one change: one index write and one step to undo.</summary>
public sealed class CaptureQueueKeepManyTests
{
    [Fact]
    public async Task KeepingAHundredCapturesWritesTheIndexOnceAndUndoesInOneStep()
    {
        var (queue, paths) = Queue(100);
        Guid[] ids = queue.Records.Select(record => record.Id).ToArray();
        CaptureRecord already = queue.Find(ids[3])!;
        Assert.Equal(1, await queue.SetLibraryPinsAsync([already.Id], kept: true));
        DateTimeOffset keptAt = already.UpdatedAt;
        int indexWrites = 0;
        queue.BeforePublicationWriteForTest = (path, _) => { if (path == paths.IndexFile) indexWrites++; };

        Assert.Equal(99, await queue.SetLibraryPinsAsync(ids, kept: true));
        Assert.Equal(1, indexWrites);
        Assert.All(queue.Records, record => Assert.True(record.IsManuallyPinned));
        Assert.Equal(keptAt, already.UpdatedAt); // It was kept before, so nothing about it changed.
        Assert.Equal(100, Reload(paths).Records.Count(record => record.IsManuallyPinned));

        Assert.Equal(2, queue.LibraryUndo.Count);
        Assert.Equal(LibraryUndoKind.Pin, await queue.LibraryUndo.UndoAsync());
        Assert.Equal(2, indexWrites);
        Assert.Same(already, Assert.Single(queue.Records, record => record.IsManuallyPinned));
        Assert.Equal(already.Id, Assert.Single(Reload(paths).Records, record => record.IsManuallyPinned).Id);

        Assert.Equal(0, await queue.SetLibraryPinsAsync([already.Id, Guid.NewGuid()], kept: true));
        Assert.Equal(1, queue.LibraryUndo.Count);
        Assert.Equal(2, indexWrites);
    }

    [Fact]
    public async Task AFailedWriteKeepsNone()
    {
        var (queue, paths) = Queue(5);
        await queue.SetLibraryPinsAsync([queue.Records[0].Id], kept: true);
        DateTimeOffset[] times = queue.Records.Select(record => record.UpdatedAt).ToArray();
        int writes = 0;
        queue.BeforePublicationWriteForTest = (path, _) =>
        { if (path == paths.IndexFile && ++writes == 1) throw new IOException("Injected failure"); };
        await Assert.ThrowsAsync<IOException>(() =>
            queue.SetLibraryPinsAsync(queue.Records.Select(record => record.Id), kept: true));
        Assert.Equal(queue.Records[0].Id, Assert.Single(queue.Records, record => record.IsManuallyPinned).Id);
        Assert.Equal(times, queue.Records.Select(record => record.UpdatedAt));
        Assert.Equal(queue.Records[0].Id, Assert.Single(Reload(paths).Records, record => record.IsManuallyPinned).Id);
        Assert.Equal(1, queue.LibraryUndo.Count);
    }

    private static (CaptureQueue Queue, AppPaths Paths) Queue(int count)
    {
        AppPaths paths = AppPaths.CreateForRoot(TestRecycleBin.CreateTempSubdirectory("mc-keep-many-").FullName);
        paths.EnsureCreated();
        CaptureQueue queue = Reload(paths, load: false);
        DateTimeOffset now = DateTimeOffset.Now;
        for (int index = 0; index < count; index++)
        {
            var record = new CaptureRecord { Title = $"Capture {index}", Width = 2, Height = 2, CreatedAt = now.AddMinutes(-index), UpdatedAt = now.AddMinutes(-index) };
            record.RelativeDirectory = CaptureQueue.BuildRelativeDirectory(record.Id, record.CreatedAt);
            Directory.CreateDirectory(queue.GetDirectory(record));
            File.WriteAllBytes(queue.GetFilePath(record, CaptureFileNames.Original), [1]); // Loading drops a record without its image.
            queue.Add(record);
        }
        queue.Save();
        return (queue, paths);
    }

    private static CaptureQueue Reload(AppPaths paths, bool load = true)
    {
        var queue = new CaptureQueue(paths, new QueueSettings { MaxItems = 1000 }, NullLogger<CaptureQueue>.Instance);
        if (load) queue.Load();
        return queue;
    }
}
