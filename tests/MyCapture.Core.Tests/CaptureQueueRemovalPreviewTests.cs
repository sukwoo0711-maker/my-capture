using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using Xunit;

namespace MyCapture.Core.Tests;

/// <summary>The count shown before lower library limits are applied is the count cleanup then removes.</summary>
public sealed class CaptureQueueRemovalPreviewTests
{
    [Fact]
    public async Task ThePreviewCountsExactlyWhatCleanupRemoves()
    {
        AppPaths paths = AppPaths.CreateForRoot(TestRecycleBin.CreateTempSubdirectory("mycapture-removal-preview-").FullName);
        paths.EnsureCreated();
        DateTimeOffset now = DateTimeOffset.Now; // Cleanup reads the clock itself; every age below is a whole hour.
        var random = new Random(20261222);
        int overLimit = 0, expired = 0, both = 0;
        for (int round = 0; round < 150; round++)
        {
            var queue = new CaptureQueue(paths, new QueueSettings { MaxItems = 5000, ImageRetentionHours = CaptureRetention.NeverHours },
                NullLogger<CaptureQueue>.Instance);
            int count = random.Next(0, 26);
            var folder = Guid.NewGuid();
            for (int index = 0; index < count; index++)
            {
                DateTimeOffset created = now.AddHours(-random.Next(0, 400));
                var record = new CaptureRecord { Id = Guid.NewGuid(), CreatedAt = created, UpdatedAt = created.AddHours(random.Next(0, 60)) };
                if (random.Next(6) == 0) record.MediaKind = CaptureMediaKind.Video;
                if (random.Next(5) == 0) record.IsPinned = true;
                if (random.Next(6) == 0) record.FolderId = folder;
                if (random.Next(8) == 0) record.RetentionStartedAt = created.AddHours(random.Next(0, 200));
                queue.Add(record);
            }
            Assert.Equal(count, queue.Count);
            var limits = new QueueSettings { MaxItems = random.Next(1, 26), ImageRetentionHours = random.Next(3) == 0 ? CaptureRetention.NeverHours : random.Next(1, 400) };
            Guid[] before = [.. queue.Records.Select(record => record.Id)];

            CaptureRemovalPreview preview = queue.PreviewAutomaticRemoval(limits, now);

            Assert.Equal(before, queue.Records.Select(record => record.Id)); // Reading changes nothing.
            // Cleanup as the app runs it: planned here, then selected again and recycled as one batch.
            var planned = new List<(IReadOnlyList<Guid> Ids, string Reason)>();
            queue.PrepareRemoval = (_, _) => new Recycled();
            queue.ScheduleAutomaticRemoval = (ids, reason) => planned.Add((ids, reason));
            async Task<int> CleanUpAsync()
            {
                int removed = 0;
                foreach (var (ids, reason) in planned) removed += (await queue.RemoveAutomaticallyAsync(ids, reason)).RemovedCount;
                planned.Clear();
                return removed;
            }
            queue.UpdateLimits(limits);
            Assert.Equal(preview.OverItemLimit, await CleanUpAsync());
            queue.ExpireHistory(now);
            Assert.Equal(preview.Total - preview.OverItemLimit, await CleanUpAsync());
            Assert.Equal(count - preview.Total, queue.Count);
            Assert.InRange(preview.PastRetention, preview.Total - preview.OverItemLimit, preview.Total);
            Assert.Equal(default, queue.PreviewAutomaticRemoval(limits, now)); // Nothing is left to remove.
            if (preview.OverItemLimit > 0) overLimit++;
            if (preview.PastRetention > 0) expired++;
            if (preview.Total < preview.OverItemLimit + preview.PastRetention) both++;
        }
        // The rounds reach every kind of answer.
        Assert.All(new[] { overLimit, expired, both }, rounds => Assert.InRange(rounds, 20, 150));
    }

    [Fact]
    public void CapacityPlan_PreservesStableAgeOrderAndSkipsFoldersPinsAndLeases()
    {
        DirectoryInfo root = TestRecycleBin.CreateTempSubdirectory("mycapture-capacity-plan-");
        var paths = AppPaths.CreateForRoot(root.FullName);
        var queue = new CaptureQueue(paths, new QueueSettings { MaxItems = 5000 }, NullLogger<CaptureQueue>.Instance);
        var created = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var records = Enumerable.Range(0, 256).Select(index => new CaptureRecord
        {
            Id = Guid.NewGuid(),
            CreatedAt = created.AddHours(index / 3),
            UpdatedAt = created.AddHours(100 + index % 4),
            IsPinned = index % 5 == 0,
            FolderId = index % 7 == 0 ? Guid.NewGuid() : null,
        }).ToArray();
        foreach (CaptureRecord record in records) queue.Add(record);
        Guid editing = records[1].Id;
        using var lease = queue.AcquireEvictionLease(editing);
        queue.PrepareRemoval = (_, _) => throw new InvalidOperationException("Scheduling must not touch files");
        IReadOnlyList<Guid> planned = [];
        queue.ScheduleAutomaticRemoval = (ids, reason) =>
        {
            Assert.Equal("capacity", reason);
            planned = ids;
        };
        const int excess = 130;
        Guid[] expected = queue.Records.Where(item => !item.IsPinned && item.FolderId is null && item.Id != editing)
            .OrderBy(item => item.EvictionReference).ThenBy(item => item.CreatedAt)
            .Take(excess).Select(item => item.Id).ToArray();
        queue.UpdateLimits(new QueueSettings { MaxItems = queue.HistoryCount - excess });
        Assert.Equal(expected, planned);
        Assert.Equal(records.Length, queue.Count);
        Assert.Empty(root.EnumerateFileSystemInfos());
    }

    private sealed class Recycled : ICaptureRemovalTransaction
    {
        public bool Rollback() => true;
    }

    [Fact]
    public void KeptCapturesFoldersVideosAndTheNewestCaptureStay()
    {
        AppPaths paths = AppPaths.CreateForRoot(TestRecycleBin.CreateTempSubdirectory("mycapture-removal-preview-").FullName);
        var queue = new CaptureQueue(paths, new QueueSettings { MaxItems = 5000, ImageRetentionHours = CaptureRetention.NeverHours },
            NullLogger<CaptureQueue>.Instance);
        DateTimeOffset now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        CaptureRecord Add(int daysOld)
        {
            var record = new CaptureRecord { Id = Guid.NewGuid(), CreatedAt = now.AddDays(-daysOld), UpdatedAt = now.AddDays(-daysOld) };
            queue.Add(record);
            return record;
        }
        Add(9).IsPinned = true;
        Add(8).FolderId = Guid.NewGuid();
        Add(7).MediaKind = CaptureMediaKind.Video;
        CaptureRecord editing = Add(6);
        Add(0);
        QueueSettings Limits(int items, int hours = CaptureRetention.NeverHours) => new() { MaxItems = items, ImageRetentionHours = hours };

        Assert.Equal(default, queue.PreviewAutomaticRemoval(Limits(4), now)); // The folder does not count.
        Assert.Equal(new CaptureRemovalPreview(1, 0, 1), queue.PreviewAutomaticRemoval(Limits(3), now));
        Assert.Equal(new CaptureRemovalPreview(2, 0, 2), queue.PreviewAutomaticRemoval(Limits(1), now)); // The kept capture and the newest one remain.
        Assert.Equal(new CaptureRemovalPreview(0, 1, 1), queue.PreviewAutomaticRemoval(Limits(4, 24), now)); // Only images expire.
        // A capture open in the editor leaves as soon as it is closed, so the question counts it.
        using (queue.AcquireEvictionLease(editing.Id))
            Assert.Equal(new CaptureRemovalPreview(2, 1, 2), queue.PreviewAutomaticRemoval(Limits(1, 24), now));
    }
}
