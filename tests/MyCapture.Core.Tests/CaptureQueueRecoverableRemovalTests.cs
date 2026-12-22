using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using Xunit;

namespace MyCapture.Core.Tests;

public sealed class CaptureQueueRecoverableRemovalTests
{
    private static CaptureQueue CreateQueue(QueueSettings? settings = null) => new(
        AppPaths.CreateForRoot(TestRecycleBin.CreateTempSubdirectory("mc-removal-queue-").FullName),
        settings ?? new QueueSettings(), NullLogger<CaptureQueue>.Instance);
    private static CaptureRecord Record(int age) => new()
    { Id = Guid.NewGuid(), TotalBytes = 10, CreatedAt = DateTimeOffset.Now.AddDays(-age), UpdatedAt = DateTimeOffset.Now.AddDays(-age) };

    [Fact]
    public void RejectedManualMove_PreservesRecordBytesAndDurableIndex()
    {
        var queue = CreateQueue();
        var record = Record(1); queue.Add(record); queue.Save();
        queue.PrepareRemoval = (_, _) => null;
        Assert.False(queue.Remove(record.Id));
        Assert.Same(record, queue.Find(record.Id));
        Assert.Equal(10, queue.TotalBytes);
    }

    [Fact]
    public void FailedCapacityMoves_AttemptEachVictimOnce_KeepNewestAndFailedRecords()
    {
        var queue = CreateQueue(new QueueSettings { MaxItems = 1 });
        var attempts = new Dictionary<Guid, int>();
        queue.PrepareRemoval = (record, _) => { attempts[record.Id] = attempts.GetValueOrDefault(record.Id) + 1; return null; };
        var oldest = Record(3); var middle = Record(2); var newest = Record(1);
        queue.Add(oldest); queue.Add(middle); attempts.Clear(); queue.Add(newest);
        Assert.Equal(3, queue.Count);
        Assert.Equal(2, attempts.Count);
        Assert.All(attempts.Values, count => Assert.Equal(1, count));
        Assert.False(attempts.ContainsKey(newest.Id));
    }

    [Fact]
    public void FailedExpiryMoves_RemainAvailableAndReportZeroRemoved()
    {
        var queue = CreateQueue(); var first = Record(40); var second = Record(35);
        queue.Add(first); queue.Add(second);
        queue.PrepareRemoval = (_, _) => throw new IOException("recycling unavailable");
        Assert.Equal(0, queue.ExpireHistory(DateTimeOffset.Now.AddYears(1)));
        Assert.Equal(2, queue.Count);
        Assert.Equal(20, queue.TotalBytes);
    }

    [Theory]
    [InlineData("capacity", true)]
    [InlineData("retention-age", true)]
    [InlineData("item-limit", true)]
    // Total bytes no longer remove captures, so the former byte-cap reason is not an automatic one.
    [InlineData("byte-limit", false)]
    [InlineData(CaptureQueue.ManualPermanentReason, false)]
    [InlineData("manual", false)]
    [InlineData("manual-batch", false)]
    public void OnlyTheItemCapAndTheRetentionPeriodRemoveWithoutARequest(string reason, bool automatic) =>
        Assert.Equal(automatic, CaptureQueue.IsAutomaticRemovalReason(reason));

    [Theory]
    [InlineData("capacity")]
    [InlineData("retention-age")]
    public async Task AutomaticRemoval_TakesTheOldestInLimitedSteps(string reason)
    {
        const int kept = 3, extra = CaptureQueue.AutomaticRemovalBatch + 10;
        var queue = CreateQueue(new QueueSettings { MaxItems = reason == "capacity" ? kept : 1000 });
        queue.PrepareRemoval = (_, _) => new Transaction();
        CaptureRecord[] records = Enumerable.Range(0, extra + kept)
            .Select(index => Record(reason == "capacity" || index < extra ? extra + 60 - index : 0)).ToArray();
        using (queue.SuspendEviction())
        {
            // The newest first, so the order of the list is not the order of age.
            foreach (CaptureRecord record in records.Reverse()) queue.Add(record);
            queue.ScheduleAutomaticRemoval = (_, _) => { };
        }

        Guid[] ids = records.Select(record => record.Id).ToArray();
        Assert.Equal(CaptureQueue.AutomaticRemovalBatch, (await queue.RemoveAutomaticallyAsync(ids, reason)).RemovedCount);
        Assert.Equal(records.Skip(CaptureQueue.AutomaticRemovalBatch).Select(record => record.Id).Order(), queue.Records.Select(record => record.Id).Order());
        Assert.Equal(10, (await queue.RemoveAutomaticallyAsync(ids, reason)).RemovedCount);
        Assert.Equal(records.Skip(extra).Select(record => record.Id).Order(), queue.Records.Select(record => record.Id).Order());
        Assert.Equal(0, (await queue.RemoveAutomaticallyAsync(ids, reason)).RemovedCount);
    }

    private static CaptureRecord LargeRecord(int minutesOld) => new()
    {
        Id = Guid.NewGuid(), TotalBytes = 1L << 30,
        CreatedAt = DateTimeOffset.Now.AddMinutes(-minutesOld), UpdatedAt = DateTimeOffset.Now.AddMinutes(-minutesOld),
    };

    [Theory]
    [InlineData(2L * 1024 * 1024 * 1024, true)]
    [InlineData(2L * 1024 * 1024 * 1024, false)]
    [InlineData(5L * 1024 * 1024 * 1024, true)]
    [InlineData(5L * 1024 * 1024 * 1024, false)]
    public async Task TotalBytesOverTheFormerDefaultCaps_ScheduleAndRemoveNothingWithinTheItemCap(long formerCap, bool scheduled)
    {
        // 2 GiB and 5 GiB were the byte caps existing and new installations saved before.
        var queue = CreateQueue(new QueueSettings { MaxItems = 8, MaxBytes = formerCap });
        var prepared = new List<Guid>();
        var schedules = new List<string>();
        queue.PrepareRemoval = (record, _) => { prepared.Add(record.Id); return new Transaction(); };
        if (scheduled) queue.ScheduleAutomaticRemoval = (_, reason) => schedules.Add(reason);
        CaptureRecord[] records = Enumerable.Range(0, 8).Select(index => LargeRecord(minutesOld: 8 - index)).ToArray();
        foreach (CaptureRecord record in records) queue.Add(record);

        queue.RequestAutomaticMaintenance();
        // A capacity request re-checks the cap when it runs, so even a stale request selects nothing.
        CaptureBatchRemovalResult result = await queue.RemoveAutomaticallyAsync(records.Select(record => record.Id), "capacity");

        Assert.Empty(schedules);
        Assert.Empty(prepared);
        Assert.Equal(0, result.RemovedCount);
        Assert.Equal(8, queue.Count);
        Assert.Equal(8L << 30, queue.TotalBytes);
        Assert.True(queue.TotalBytes > formerCap);
        Assert.False(queue.IsOverCapacityDueToPins);
    }

    [Fact]
    public async Task ItemCap_SchedulesAndRemovesOnlyTheOldestOverTheCap_HoweverManyBytesStay()
    {
        var queue = CreateQueue(new QueueSettings { MaxItems = 3, MaxBytes = 2L * 1024 * 1024 * 1024 });
        var schedules = new List<(Guid[] Ids, string Reason)>();
        var prepared = new List<string>();
        queue.PrepareRemoval = (_, reason) => { prepared.Add(reason); return new Transaction(); };
        queue.ScheduleAutomaticRemoval = (ids, reason) => schedules.Add((ids.ToArray(), reason));
        CaptureRecord[] records = Enumerable.Range(0, 6).Select(index => LargeRecord(minutesOld: 6 - index)).ToArray();
        using (queue.SuspendEviction())
            foreach (CaptureRecord record in records) queue.Add(record);

        // Releasing the suspension checks the limits once: the three oldest are over the item cap of 3.
        (Guid[] ids, string reason) = Assert.Single(schedules);
        Assert.Equal("capacity", reason);
        Assert.Equal(new[] { records[0].Id, records[1].Id, records[2].Id }.Order(), ids.Order());
        CaptureBatchRemovalResult result = await queue.RemoveAutomaticallyAsync(ids, "capacity");

        Assert.Equal(3, result.RemovedCount);
        Assert.Equal(["capacity", "capacity", "capacity"], prepared);
        Assert.Equal(new[] { records[5].Id, records[4].Id, records[3].Id }, queue.Records.Select(record => record.Id));
        // 3 GiB stay, over the former 2 GiB cap.
        Assert.Equal(3L << 30, queue.TotalBytes);
    }

    [Fact]
    public async Task PermanentRemoval_CompletesOnlyAfterTheIndexStopsNamingTheCapture()
    {
        var queue = CreateQueue(); var record = Record(1); queue.Add(record); queue.Save();
        var transaction = new Transaction();
        string? reason = null;
        queue.PrepareRemoval = (_, removalReason) => { reason = removalReason; return transaction; };
        bool indexDroppedFirst = false;
        transaction.OnComplete = () => indexDroppedFirst = queue.Find(record.Id) is null;
        var result = await queue.RemoveManyPermanentlyAsync([record.Id]);
        Assert.Equal(CaptureQueue.ManualPermanentReason, reason);
        Assert.Equal(1, result.RemovedCount);
        Assert.Equal(0, result.CleanupPendingCount);
        Assert.Equal(1, transaction.Completions);
        Assert.True(indexDroppedFirst);
        transaction.CompleteResult = false;
        var second = Record(2); queue.Add(second);
        Assert.Equal(1, (await queue.RemoveManyPermanentlyAsync([second.Id])).CleanupPendingCount);
    }

    [Fact]
    public async Task RecycleUnavailable_KeepsTheRecordAndReportsItsId()
    {
        var queue = CreateQueue(); var kept = Record(1); var moved = Record(2);
        queue.Add(kept); queue.Add(moved);
        queue.PrepareRemoval = (record, _) => record.Id == kept.Id ? throw new RecycleBinUnavailableException() : new Transaction();
        var result = await queue.RemoveManyAsync([kept.Id, moved.Id]);
        Assert.Equal(1, result.RemovedCount);
        Assert.Equal(kept.Id, Assert.Single(result.RecycleUnavailableIds));
        Assert.Same(kept, queue.Find(kept.Id));
        Assert.Null(queue.Find(moved.Id));
    }

    [Fact]
    public async Task Batch_PartialMoveSuccess_RemovesOnlyAcknowledgedRecords()
    {
        var queue = CreateQueue(); var first = Record(1); var second = Record(2);
        queue.Add(first); queue.Add(second);
        queue.PrepareRemoval = (record, _) => record.Id == first.Id ? new Transaction() : null;
        var result = await queue.RemoveManyAsync([first.Id, second.Id, first.Id]);
        Assert.Equal(1, result.RemovedCount);
        Assert.Equal(0, result.CleanupPendingCount);
        Assert.Null(queue.Find(first.Id));
        Assert.Same(second, queue.Find(second.Id));
        Assert.Equal(10, queue.TotalBytes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedBatchIndexWrite_RestoresOnlyFilesSuccessfullyRolledBack(bool rollbackSucceeds)
    {
        var queue = CreateQueue(); var record = Record(1); queue.Add(record); queue.Save();
        var transaction = new Transaction(rollbackSucceeds);
        queue.PrepareRemoval = (_, _) => transaction;
        int writes = 0;
        queue.BeforePublicationWriteForTest = (_, _) => { if (++writes == 1) throw new IOException("synthetic index failure"); };
        await Assert.ThrowsAsync<IOException>(() => queue.RemoveManyAsync([record.Id]));
        Assert.Equal(1, transaction.Rollbacks);
        Assert.Equal(rollbackSucceeds, queue.Find(record.Id) is not null);
        Assert.Equal(rollbackSucceeds ? 10 : 0, queue.TotalBytes);
        Assert.True(writes >= 2); // corrective snapshot also became durable
    }

    [Fact]
    public async Task Batch_LeasedAndBusyRecordsNeverEnterShellPreparation()
    {
        var queue = CreateQueue(); var first = Record(1); var second = Record(2);
        queue.Add(first); queue.Add(second);
        using IDisposable lease = queue.AcquireEvictionLease(first.Id);
        queue.PrepareRemoval = (_, _) => throw new InvalidOperationException("must not enter Shell");
        var result = await queue.RemoveManyAsync([first.Id, second.Id], id => id != second.Id);
        Assert.Equal(0, result.RemovedCount);
        Assert.Equal(2, queue.Count);
    }

    [Fact]
    public async Task CapacityScheduling_ReturnsWithoutShell_AndRevalidatesPinOwnership()
    {
        var queue = CreateQueue(); var oldest = Record(3); var middle = Record(2); var newest = Record(1);
        queue.Add(oldest); queue.Add(middle); queue.Add(newest);
        IReadOnlyList<Guid> scheduled = [];
        int calls = 0;
        queue.PrepareRemoval = (_, _) => { calls++; return new Transaction(); };
        queue.ScheduleAutomaticRemoval = (ids, _) => scheduled = ids;
        queue.UpdateLimits(new QueueSettings { MaxItems = 1 });
        Assert.Equal(0, calls);
        Assert.Equal(3, queue.Count);
        Assert.Contains(oldest.Id, scheduled);
        oldest.IsPinned = true;
        var result = await queue.RemoveAutomaticallyAsync(scheduled, "capacity");
        Assert.Equal(1, result.RemovedCount);
        Assert.Same(oldest, queue.Find(oldest.Id));
        Assert.Same(newest, queue.Find(newest.Id));
        Assert.Null(queue.Find(middle.Id));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task AutomaticExpiry_RevalidatesRefreshedRetention_AndBusyCapture()
    {
        var queue = CreateQueue(); var first = Record(40); var second = Record(40); var third = Record(40);
        queue.Add(first); queue.Add(second); queue.Add(third);
        IReadOnlyList<Guid> scheduled = [];
        var prepared = new List<Guid>();
        queue.PrepareRemoval = (record, _) => { prepared.Add(record.Id); return new Transaction(); };
        queue.ScheduleAutomaticRemoval = (ids, _) => scheduled = ids;
        Assert.Equal(0, queue.ExpireHistory(DateTimeOffset.Now));
        Assert.Empty(prepared);
        first.RetentionStartedAt = DateTimeOffset.Now;
        var result = await queue.RemoveAutomaticallyAsync(scheduled, "retention-age", id => id != second.Id);
        Assert.Equal(1, result.RemovedCount);
        Assert.Equal([third.Id], prepared);
        Assert.NotNull(queue.Find(first.Id));
        Assert.NotNull(queue.Find(second.Id));
    }

    [Fact]
    public async Task BatchRollbackException_DoesNotPreventOtherRestoresOrCorrectivePublication()
    {
        var queue = CreateQueue(); var first = Record(1); var second = Record(2); queue.Add(first); queue.Add(second); queue.Save();
        queue.PrepareRemoval = (record, _) => record.Id == first.Id ? new ThrowingRollback() : new Transaction();
        int writes = 0;
        queue.BeforePublicationWriteForTest = (_, _) => { if (++writes == 1) throw new IOException("synthetic index failure"); };
        await Assert.ThrowsAsync<IOException>(() => queue.RemoveManyAsync([first.Id, second.Id]));
        Assert.Null(queue.Find(first.Id));
        Assert.Same(second, queue.Find(second.Id));
        Assert.True(writes >= 2);
    }

    [Fact]
    public async Task PendingRemoval_ExclusivelyOwnsEveryCandidate_UntilShellAndIndexFinish()
    {
        var queue = CreateQueue(); var first = Record(1); var second = Record(2);
        queue.Add(first); queue.Add(second);
        var folder = await queue.CreateFolderAsync("owned folder");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        queue.PrepareRemoval = (_, _) => { entered.TrySetResult(); Assert.True(release.Wait(TimeSpan.FromSeconds(5))); return null; };
        Task<CaptureBatchRemovalResult> removal = queue.RemoveManyAsync([first.Id, second.Id]);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task drain = queue.WaitForPendingRemovalsAsync();
        Assert.False(drain.IsCompleted);
        Assert.True(queue.IsRemovalPending(first.Id));
        Assert.True(queue.IsRemovalPending(second.Id));
        Assert.Throws<IOException>(() => queue.AcquireEvictionLease(second.Id));
        Assert.Throws<IOException>(() => queue.TogglePin(second.Id));
        Assert.Equal(0, await queue.MoveCapturesAsync([second.Id], folder.Id));
        Assert.Null(second.FolderId);
        release.Set();
        await removal.WaitAsync(TimeSpan.FromSeconds(5));
        await drain.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(queue.IsRemovalPending(first.Id));
        Assert.False(queue.IsRemovalPending(second.Id));
        using IDisposable newEditorLease = queue.AcquireEvictionLease(second.Id);
    }

    [Fact]
    public async Task BatchPreparation_PreparesEveryCandidateInOneCall_AndKeepsWhatItDidNotAdmit()
    {
        var queue = CreateQueue();
        var moved = Record(1); var refused = Record(2); var failed = Record(3); var unanswered = Record(4);
        foreach (CaptureRecord record in new[] { moved, refused, failed, unanswered }) queue.Add(record);
        queue.PrepareRemoval = (_, _) => throw new InvalidOperationException("a batch must not be prepared one record at a time");
        var calls = new List<(Guid[] Ids, string Reason)>();
        queue.PrepareRemovals = (records, reason) =>
        {
            calls.Add((records.Select(record => record.Id).ToArray(), reason));
            return records.Select(record =>
                record.Id == moved.Id ? new CaptureRemovalAdmission(new Transaction())
                : record.Id == refused.Id ? new CaptureRemovalAdmission(null, new RecycleBinUnavailableException())
                : record.Id == failed.Id ? new CaptureRemovalAdmission(null, new IOException("synthetic journal failure"))
                : default).ToArray();
        };
        var result = await queue.RemoveManyAsync([moved.Id, refused.Id, failed.Id, unanswered.Id]);
        var call = Assert.Single(calls);
        Assert.Equal("manual-batch", call.Reason);
        Assert.Equal(new[] { moved.Id, refused.Id, failed.Id, unanswered.Id }.Order(), call.Ids.Order());
        Assert.Equal(1, result.RemovedCount);
        Assert.Equal(refused.Id, Assert.Single(result.RecycleUnavailableIds));
        Assert.Null(queue.Find(moved.Id));
        Assert.Same(refused, queue.Find(refused.Id));
        Assert.Same(failed, queue.Find(failed.Id));
        Assert.Same(unanswered, queue.Find(unanswered.Id));
        Assert.Equal(30, queue.TotalBytes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BatchPreparation_ThatFailsOrAnswersShort_KeepsEveryUnansweredRecord(bool throws)
    {
        var queue = CreateQueue(); var first = Record(1); var second = Record(2);
        queue.Add(first); queue.Add(second);
        queue.PrepareRemoval = (_, _) => new Transaction();
        queue.PrepareRemovals = (_, _) =>
        {
            if (throws) throw new IOException("synthetic Shell failure");
            return [];
        };
        var result = await queue.RemoveManyAsync([first.Id, second.Id]);
        Assert.Equal(0, result.RemovedCount);
        Assert.Empty(result.RecycleUnavailableIds);
        Assert.Equal(2, queue.Count);
    }

    [Fact]
    public async Task SingleCandidate_IsPreparedOnItsOwn()
    {
        var queue = CreateQueue(); var record = Record(1); queue.Add(record);
        int single = 0;
        queue.PrepareRemoval = (_, _) => { single++; return new Transaction(); };
        queue.PrepareRemovals = (_, _) => throw new InvalidOperationException("one record needs no batch");
        Assert.Equal(1, (await queue.RemoveManyAsync([record.Id])).RemovedCount);
        Assert.Equal(1, single);
    }

    private sealed class ThrowingRollback : ICaptureRemovalTransaction
    {
        public bool Rollback() => throw new IOException("synthetic unavailable restore");
    }

    private sealed class Transaction(bool success = true) : ICaptureRemovalTransaction
    {
        public int Rollbacks { get; private set; }
        public int Completions { get; private set; }
        public bool CompleteResult { get; set; } = true;
        public Action? OnComplete { get; set; }
        public bool Rollback() { Rollbacks++; return success; }
        public bool Complete() { Completions++; OnComplete?.Invoke(); return CompleteResult; }
    }
}
