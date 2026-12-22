using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Gallery;
using MyCapture.Core.Localization;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Platform.Shell;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class RecoverableLibraryServiceTests
{
    [Fact]
    public async Task SuccessfulDelete_RestartsAndRestoresCompleteCaptureAndRetention()
    {
        var fixture = new Fixture();
        Assert.True(fixture.Queue.Remove(fixture.Record.Id));
        Assert.False(Directory.Exists(fixture.Original));
        var restarted = new RecoverableLibraryService(fixture.Queue, fixture.Paths, fixture.Trash, NullLogger.Instance);
        var entry = Assert.Single(restarted.RecentDeleted());
        await restarted.RestoreAsync(entry.Token);
        Assert.Equal("original pixels", File.ReadAllText(Path.Combine(fixture.Original, CaptureFileNames.Original)));
        Assert.Equal("annotation layer", File.ReadAllText(Path.Combine(fixture.Original, "annotation.json")));
        Assert.Equal(fixture.Record.Id, Assert.Single(fixture.Queue.Records).Id);
        Assert.NotNull(fixture.Queue.Find(fixture.Record.Id)!.RetentionStartedAt);
        Assert.Empty(restarted.RecentDeleted());
    }

    [Fact]
    public void RecycleFailure_PreservesOriginalAndNormalIndex()
    {
        var fixture = new Fixture(); fixture.Trash.FailRecycle = true;
        Assert.False(fixture.Queue.Remove(fixture.Record.Id));
        Assert.True(Directory.Exists(fixture.Original));
        Assert.NotNull(fixture.Queue.Find(fixture.Record.Id));
        Assert.Empty(fixture.Service.RecentDeleted());
    }

    [Fact]
    public void IntentWriteFailure_NeverCallsShell()
    {
        var fixture = new Fixture();
        fixture.Service.BeforeJournalWriteForTest = _ => throw new IOException("intent unavailable");
        Assert.False(fixture.Queue.Remove(fixture.Record.Id));
        Assert.Equal(0, fixture.Trash.Moves);
        Assert.True(Directory.Exists(fixture.Original));
    }

    [Fact]
    public void ReceiptWriteFailure_RollsBackAlreadyMovedDirectory()
    {
        var fixture = new Fixture();
        fixture.Service.BeforeJournalWriteForTest = phase => { if (phase == "recycled") throw new IOException("receipt unavailable"); };
        Assert.False(fixture.Queue.Remove(fixture.Record.Id));
        Assert.True(Directory.Exists(fixture.Original));
        Assert.NotNull(fixture.Queue.Find(fixture.Record.Id));
        Assert.Equal(1, fixture.Trash.Restores);
    }

    [Fact]
    public async Task ReceiptAndRollbackFailure_IntentSupportsRecoveryAfterRestart_WithoutPhantomIndex()
    {
        var fixture = new Fixture(); fixture.Trash.FailRestore = true;
        fixture.Service.BeforeJournalWriteForTest = phase => { if (phase == "recycled") throw new IOException("receipt unavailable"); };
        Assert.True(fixture.Queue.Remove(fixture.Record.Id));
        Assert.Null(fixture.Queue.Find(fixture.Record.Id));
        fixture.Trash.FailRestore = false;
        var restarted = new RecoverableLibraryService(fixture.Queue, fixture.Paths, fixture.Trash, NullLogger.Instance);
        await restarted.RestoreAsync(Assert.Single(restarted.RecentDeleted()).Token);
        Assert.True(Directory.Exists(fixture.Original));
        Assert.NotNull(fixture.Queue.Find(fixture.Record.Id));
    }

    [Fact]
    public void ReceiptWriteAndPostRestoreFailure_PreservesVerifiedOriginalAndNormalIndex()
    {
        var fixture = new Fixture(); fixture.Trash.FailAfterRestore = true;
        fixture.Service.BeforeJournalWriteForTest = phase => { if (phase == "recycled") throw new IOException("receipt unavailable"); };
        Assert.False(fixture.Queue.Remove(fixture.Record.Id));
        Assert.NotNull(fixture.Queue.Find(fixture.Record.Id));
        Assert.Equal("original pixels", File.ReadAllText(Path.Combine(fixture.Original, CaptureFileNames.Original)));
        Assert.Empty(fixture.Service.RecentDeleted());
    }

    [Fact]
    public async Task RestoreCollision_PreservesConflictingOriginalAndRecycledCapture()
    {
        var fixture = new Fixture(); Assert.True(fixture.Queue.Remove(fixture.Record.Id));
        var entry = Assert.Single(fixture.Service.RecentDeleted());
        Directory.CreateDirectory(fixture.Original);
        File.WriteAllText(Path.Combine(fixture.Original, "collision.txt"), "preserve this");
        await Assert.ThrowsAsync<IOException>(() => fixture.Service.RestoreAsync(entry.Token));
        Assert.Equal("preserve this", File.ReadAllText(Path.Combine(fixture.Original, "collision.txt")));
        Assert.Single(fixture.Service.RecentDeleted());
        Assert.Null(fixture.Queue.Find(fixture.Record.Id));
        Assert.True(Directory.Exists(fixture.Trash.Receipt!.RecycledPath));
    }

    [Fact]
    public async Task RestoreInterruptedAfterShellMove_ReconcilesIndexOnStartup()
    {
        var fixture = new Fixture(); Assert.True(fixture.Queue.Remove(fixture.Record.Id));
        fixture.Trash.RestoreDirectory(fixture.Trash.Receipt!);
        var restarted = new RecoverableLibraryService(fixture.Queue, fixture.Paths, fixture.Trash, NullLogger.Instance);
        await restarted.RecoverInterruptedRestoresAsync();
        Assert.NotNull(fixture.Queue.Find(fixture.Record.Id));
        Assert.Empty(restarted.RecentDeleted());
    }

    [Fact]
    public async Task AutomaticRetention_MovesToTheRecycleBinOffTheOwnerWithoutARestoreEntry()
    {
        var fixture = new Fixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.Service.BeforePermanentDeleteForTest = _ => { entered.TrySetResult(); Assert.True(release.Wait(TimeSpan.FromSeconds(5))); };
        CaptureBatchRemovalResult? completed = null;
        fixture.Service.ConnectAutomaticMaintenance(completed: result => completed = result);
        Assert.Equal(0, fixture.Queue.ExpireHistory(DateTimeOffset.Now));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // The capture stays listed until its files have left, and another one is saved meanwhile.
        Assert.NotNull(fixture.Queue.Find(fixture.Record.Id));
        CaptureRecord saved = fixture.AddRecord(0);
        release.Set();
        await fixture.Service.MaintenanceCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(saved.Id, Assert.Single(fixture.Queue.Records).Id);
        Assert.False(Directory.Exists(fixture.Original));
        Assert.Equal("original pixels", File.ReadAllText(Path.Combine(fixture.Trash.Receipt!.RecycledPath, CaptureFileNames.Original)));
        Assert.Equal((1, 1), (fixture.Trash.RecycleBatches, fixture.Trash.Moves));
        Assert.Empty(fixture.Service.RecentDeleted());
        Assert.Equal(1, completed!.RemovedCount);
        Assert.Equal(0, completed.CleanupPendingCount);
        Assert.Empty(fixture.JournalFiles());
    }

    [Fact]
    public async Task AutomaticCleanup_ThatCannotMoveTheFiles_KeepsTheCaptureListedForTheNextTime()
    {
        var fixture = new Fixture();
        CaptureBatchRemovalResult? completed = null;
        fixture.Service.ConnectAutomaticMaintenance(completed: result => completed = result);
        using (new FileStream(Path.Combine(fixture.Original, CaptureFileNames.Original), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(0, fixture.Queue.ExpireHistory(DateTimeOffset.Now));
            await fixture.Service.MaintenanceCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal((1, 0), (fixture.Trash.RecycleBatches, fixture.Trash.Moves));
        Assert.Equal((0, 0), (completed!.RemovedCount, completed.CleanupPendingCount));
        Assert.NotNull(fixture.Queue.Find(fixture.Record.Id));
        Assert.NotNull(fixture.Reload().Find(fixture.Record.Id));

        // The program that held the file has closed it.
        fixture.Queue.ExpireHistory(DateTimeOffset.Now);
        await fixture.Service.MaintenanceCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(fixture.Queue.Records);
        Assert.Equal((2, 1), (fixture.Trash.RecycleBatches, fixture.Trash.Moves));
    }

    [Fact]
    public async Task AutomaticCleanup_WithoutARecycleBin_KeepsTheCapturesAndTriesThemOnce()
    {
        var fixture = new Fixture(); fixture.Trash.RecycleUnavailable = true;
        CaptureRecord[] extra = fixture.AddRecords(CaptureQueue.AutomaticRemovalBatch + 5, age: 20);
        fixture.Service.ConnectAutomaticMaintenance();
        fixture.Queue.ExpireHistory(DateTimeOffset.Now);
        await fixture.Service.MaintenanceCompletion.WaitAsync(TimeSpan.FromSeconds(5));

        // Nothing is destroyed without a question and nothing becomes a folder the library does not show.
        Assert.Equal(extra.Length + 1, fixture.Queue.Count);
        Assert.All(fixture.Queue.Records, record => Assert.True(File.Exists(fixture.Queue.GetFilePath(record, CaptureFileNames.Original))));
        Assert.Equal((1, 0), (fixture.Trash.RecycleBatches, fixture.Trash.Moves));

        // The captures saved afterwards do not ask Windows for the same ones again.
        fixture.AddRecord(0);
        fixture.Queue.ExpireHistory(DateTimeOffset.Now);
        await fixture.Service.MaintenanceCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, fixture.Trash.RecycleBatches);
    }

    [Fact]
    public async Task AutomaticCleanup_RefusedForOneCapture_StillMovesTheOthers()
    {
        var fixture = new Fixture();
        CaptureRecord[] extra = fixture.AddRecords(3, age: 20);
        fixture.Trash.Refused.Add(fixture.Original); // larger than the Recycle Bin
        fixture.Service.ConnectAutomaticMaintenance();
        fixture.Queue.ExpireHistory(DateTimeOffset.Now);
        await fixture.Service.MaintenanceCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(fixture.Record.Id, Assert.Single(fixture.Queue.Records).Id);
        Assert.Equal((1, extra.Length), (fixture.Trash.RecycleBatches, fixture.Trash.Moves));
        Assert.Equal(fixture.Record.Id, Assert.Single(fixture.Reload().Records).Id);
    }

    [Fact]
    public async Task AutomaticCleanup_GoesOnStepByStepUntilTheItemCapHolds()
    {
        var fixture = new Fixture();
        CaptureRecord[] extra = fixture.AddRecords(2 * CaptureQueue.AutomaticRemovalBatch, age: 20);
        CaptureRecord newest = fixture.AddRecord(0);
        fixture.Service.ConnectAutomaticMaintenance();
        fixture.Queue.UpdateLimits(new QueueSettings { MaxItems = 1 });
        await fixture.Service.MaintenanceCompletion.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(newest.Id, Assert.Single(fixture.Queue.Records).Id);
        Assert.Equal((3, extra.Length + 1), (fixture.Trash.RecycleBatches, fixture.Trash.Moves));
    }

    [Fact]
    public async Task AutomaticCleanup_WhileTheCaptureDriveIsAway_KeepsTheRecords()
    {
        var fixture = new Fixture();
        fixture.Service.ConnectAutomaticMaintenance();
        string away = fixture.Paths.CapturesRoot + "-away";
        Directory.Move(fixture.Paths.CapturesRoot, away);
        fixture.Queue.ExpireHistory(DateTimeOffset.Now);
        await fixture.Service.MaintenanceCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(fixture.Queue.Find(fixture.Record.Id));
        Directory.Move(away, fixture.Paths.CapturesRoot);
        Assert.NotNull(fixture.Reload().Find(fixture.Record.Id));
    }

    [Fact]
    public async Task StartupUnresolvedIntent_UsesBackgroundLookup_AndKeepsDeletedRecordRecoverable()
    {
        var fixture = new Fixture(); fixture.Trash.FailRestore = true;
        fixture.Service.BeforeJournalWriteForTest = phase => { if (phase == "recycled") throw new IOException("receipt unavailable"); };
        Assert.True(fixture.Queue.Remove(fixture.Record.Id));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.Trash.BeforeFind = () => { entered.TrySetResult(); Assert.True(release.Wait(TimeSpan.FromSeconds(5))); throw new IOException("bounded lookup unavailable"); };
        var restarted = new RecoverableLibraryService(fixture.Queue, fixture.Paths, fixture.Trash, NullLogger.Instance);
        Task recovery = restarted.RecoverInterruptedRestoresAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(restarted.RecentDeleted());
        Assert.Null(fixture.Queue.Find(fixture.Record.Id));
        release.Set();
        await recovery.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(restarted.RecentDeleted());
        Assert.True(Directory.Exists(fixture.Trash.Receipt!.RecycledPath));
    }

    [Fact]
    public async Task CaptureAddedDuringDelayedAutomaticDeletion_DrainsFreshCapacityAfterCompletion()
    {
        var fixture = new Fixture();
        var middle = fixture.AddRecord(2);
        string middleDirectory = fixture.Queue.GetDirectory(middle);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int deletions = 0;
        fixture.Service.BeforePermanentDeleteForTest = _ =>
        {
            if (Interlocked.Increment(ref deletions) == 1) { entered.TrySetResult(); Assert.True(release.Wait(TimeSpan.FromSeconds(5))); }
        };
        fixture.Service.ConnectAutomaticMaintenance();
        fixture.Queue.UpdateLimits(new QueueSettings { MaxItems = 1 });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var newest = fixture.AddRecord(0);
        release.Set();
        await fixture.Service.MaintenanceCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(newest.Id, Assert.Single(fixture.Queue.Records).Id);
        Assert.Null(fixture.Queue.Find(middle.Id));
        Assert.False(Directory.Exists(fixture.Original));
        Assert.False(Directory.Exists(middleDirectory));
        Assert.Equal(2, deletions);
        Assert.Equal(2, fixture.Trash.Moves);
    }

    [Fact]
    public async Task UserDelete_WhenWindowsCannotRecycle_KeepsTheCaptureAndReportsIt()
    {
        var fixture = new Fixture(); fixture.Trash.RecycleUnavailable = true;
        CaptureBatchRemovalResult result = await fixture.Queue.RemoveManyAsync([fixture.Record.Id]);
        Assert.Equal(0, result.RemovedCount);
        Assert.Equal(fixture.Record.Id, Assert.Single(result.RecycleUnavailableIds));
        Assert.NotNull(fixture.Queue.Find(fixture.Record.Id));
        Assert.Equal("original pixels", File.ReadAllText(Path.Combine(fixture.Original, CaptureFileNames.Original)));
        Assert.Empty(fixture.JournalFiles()); // a refused attempt leaves no journal behind
        Assert.Empty(fixture.Service.RecentDeleted());
    }

    [Fact]
    public async Task OnlyRefusedCapturesAreAskedAbout_AndOnlyAnAnswerDeletesThem()
    {
        var prompts = new List<int>();
        var deleted = new List<Guid>();
        Task<CaptureBatchRemovalResult> Delete(IReadOnlyList<Guid> ids) { deleted.AddRange(ids); return Task.FromResult(new CaptureBatchRemovalResult(ids.Count, 0)); }
        Assert.Null(await LibraryPermanentDeletion.ResolveAsync([], count => { prompts.Add(count); return true; }, Delete));
        Assert.Empty(prompts);
        Guid[] refused = [Guid.NewGuid(), Guid.NewGuid()];
        Assert.Null(await LibraryPermanentDeletion.ResolveAsync(refused, count => { prompts.Add(count); return false; }, Delete));
        Assert.Equal([2], prompts);
        Assert.Empty(deleted);
        Assert.Equal(2, (await LibraryPermanentDeletion.ResolveAsync(refused, count => { prompts.Add(count); return true; }, Delete))!.RemovedCount);
        Assert.Equal([2, 2], prompts);
        Assert.Equal(refused, deleted);
    }

    [Fact]
    public async Task ConfirmedPermanentDeletion_RemovesTheFilesAndTheRecord()
    {
        var fixture = new Fixture(); fixture.Trash.RecycleUnavailable = true;
        CaptureRecord kept = fixture.AddRecord(1);
        CaptureBatchRemovalResult refused = await fixture.Queue.RemoveManyAsync([fixture.Record.Id]);
        CaptureBatchRemovalResult result = await fixture.Queue.RemoveManyPermanentlyAsync(refused.RecycleUnavailableIds);
        Assert.Equal((1, 0), (result.RemovedCount, result.CleanupPendingCount));
        Assert.False(Directory.Exists(fixture.Original));
        Assert.Equal(kept.Id, Assert.Single(fixture.Queue.Records).Id);
        Assert.Equal(kept.Id, Assert.Single(fixture.Reload().Records).Id);
        Assert.Equal(0, fixture.Trash.Moves);
        // Undo has nothing to offer for it.
        Assert.Empty(fixture.JournalFiles());
        Assert.Empty(fixture.Service.RecentDeleted());
    }

    [Fact]
    public async Task ConfirmedPermanentDeletion_OfACaptureInUse_LeavesAllOfItAndSaysSo()
    {
        var fixture = new Fixture(); fixture.Trash.RecycleUnavailable = true;
        string[] files = Directory.GetFiles(fixture.Original).Order().ToArray();
        string inUse = files[^1]; // the others would already be gone if files went one by one
        using (new FileStream(inUse, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Equal(0, (await fixture.Queue.RemoveManyPermanentlyAsync([fixture.Record.Id])).RemovedCount);
        Assert.NotNull(fixture.Queue.Find(fixture.Record.Id));
        Assert.Equal(files, Directory.GetFiles(fixture.Original).Order());
        Assert.Equal(1, (await fixture.Queue.RemoveManyPermanentlyAsync([fixture.Record.Id])).RemovedCount);
        Assert.False(Directory.Exists(fixture.Original));
    }

    [Fact]
    public async Task FolderDelete_WhenWindowsCannotRecycle_RemovesTheFolderOnceConfirmed()
    {
        var fixture = new Fixture(); fixture.Trash.RecycleUnavailable = true;
        CaptureFolder folder = await fixture.Queue.CreateFolderAsync("Fixture folder");
        await fixture.Queue.MoveCapturesAsync([fixture.Record.Id], folder.Id);
        var scope = CaptureFolderScope.ForFolder(folder.Id);
        CaptureFolderDeletionResult refused = await fixture.Queue.DeleteFolderScopeAsync(scope);
        Assert.Equal(0, refused.RemovedFolders);
        Assert.Equal(fixture.Record.Id, Assert.Single(refused.RecycleUnavailableIds));
        Assert.NotNull(fixture.Queue.FindFolder(folder.Id));
        CaptureFolderDeletionResult permanent = await fixture.Queue.DeleteFolderScopeAsync(scope,
            id => refused.RecycleUnavailableIds.Contains(id), permanent: true);
        Assert.Equal((1, 1), (permanent.RemovedFolders, permanent.RemovedCaptures));
        Assert.Null(fixture.Queue.FindFolder(folder.Id));
        Assert.False(Directory.Exists(fixture.Original));
        Assert.Equal(0, fixture.Trash.Moves);
    }

    [Fact]
    public async Task Journal_KeepsNoOcrTextLinksTitlesOrSourceDetails_AndRestoreRecoversThemFromTheCapture()
    {
        var fixture = new Fixture();
        fixture.Record.OcrText = "secret recognised text"; fixture.Record.OcrLanguage = "ko";
        fixture.Record.SourcePageUrl = "https://example.invalid/private-page";
        fixture.Record.SourceWindowTitle = "Private window title";
        fixture.Record.SetSourceDetails(MyCapture.Core.Capture.CaptureSourceDetails.Create("Fixture App", @"C:\Fixture\app.exe", @"C:\Fixture\Private"));
        fixture.Record.Tags = "private-tag"; fixture.Record.Title = "Visible title";
        fixture.Queue.SaveRecordMetaOrThrow(fixture.Record); fixture.Queue.Save();
        Assert.True(fixture.Queue.Remove(fixture.Record.Id));
        string journal = string.Join("\n", fixture.JournalFiles().Select(File.ReadAllText));
        foreach (string secret in new[] { "secret recognised text", "example.invalid", "Private window title", "app.exe", "Fixture App", "private-tag" })
            Assert.DoesNotContain(secret, journal);
        var entry = Assert.Single(fixture.Service.RecentDeleted());
        Assert.Equal("Visible title", entry.Record.Title);
        await fixture.Service.RestoreAsync(entry.Token);
        CaptureRecord restored = fixture.Queue.Find(fixture.Record.Id)!;
        Assert.Equal("secret recognised text", restored.OcrText);
        Assert.Equal("https://example.invalid/private-page", restored.SourcePageUrl);
        Assert.Equal("Private window title", restored.SourceWindowTitle);
        Assert.Empty(fixture.JournalFiles()); // a completed restore leaves nothing behind
    }

    [Fact]
    public async Task JournalFromAnEarlierBuild_IsMinimisedAtStartupAndStillRestores()
    {
        var fixture = new Fixture(); Assert.True(fixture.Queue.Remove(fixture.Record.Id));
        var entry = Assert.Single(fixture.Service.RecentDeleted());
        string intent = Path.Combine(fixture.Paths.DataRoot, "deleted-captures", $"{entry.Token:N}.intent.json");
        CaptureRecord legacy = entry.Record; legacy.OcrText = "legacy recognised text"; legacy.SourcePageUrl = "https://example.invalid/legacy";
        File.WriteAllText(intent, System.Text.Json.JsonSerializer.Serialize(entry with { Record = legacy }));
        await fixture.Service.RecoverInterruptedRestoresAsync();
        string journal = File.ReadAllText(intent);
        Assert.DoesNotContain("legacy recognised text", journal);
        Assert.DoesNotContain("example.invalid", journal);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(intent)!, "*.bak"));
        await fixture.Service.RestoreAsync(Assert.Single(fixture.Service.RecentDeleted()).Token);
        Assert.NotNull(fixture.Queue.Find(fixture.Record.Id));
    }

    [Fact]
    public async Task EmptiedRecycleBinItem_IsHiddenAndItsJournalPurgedAtStartup()
    {
        var fixture = new Fixture(); Assert.True(fixture.Queue.Remove(fixture.Record.Id));
        Assert.Single(fixture.Service.RecentDeleted());
        global::MyCapture.Core.Storage.OwnedFileRemoval.DeleteDirectory(fixture.Trash.Receipt!.RecycledPath, recursive: true); // the user emptied the bin
        Assert.Empty(fixture.Service.RecentDeleted());
        await fixture.Service.RecoverInterruptedRestoresAsync();
        Assert.Empty(fixture.JournalFiles());
    }

    [Fact]
    public void Journal_KeepsOnlyTheNewestEntriesUpToItsCapacity()
    {
        var fixture = new Fixture(); fixture.Service.JournalCapacity = 2;
        var records = new[] { fixture.Record, fixture.AddRecord(3), fixture.AddRecord(2), fixture.AddRecord(1) };
        foreach (CaptureRecord record in records) Assert.True(fixture.Queue.Remove(record.Id));
        var remaining = fixture.Service.RecentDeleted();
        Assert.Equal(2, remaining.Count);
        Assert.Equal(new[] { records[3].Id, records[2].Id }, remaining.Select(entry => entry.Record.Id).ToArray());
        Assert.Equal(2, fixture.JournalFiles().Count(file => file.EndsWith(".intent.json", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // An index that does not name its folder, as 6.6.0 wrote it: the load itself takes the capture back.
    public async Task CompletedMarkerCannotHideOriginal_WhenIndexRollbackWasInterrupted(bool indexNamesItsFolder)
    {
        var fixture = new Fixture();
        if (indexNamesItsFolder) fixture.Queue.Load();
        Assert.True(fixture.Queue.Remove(fixture.Record.Id));
        var entry = Assert.Single(fixture.Service.RecentDeleted());
        fixture.Trash.RestoreDirectory(fixture.Trash.Receipt!);
        File.WriteAllText(Path.Combine(fixture.Paths.DataRoot, "deleted-captures", $"{entry.Token:N}.restored.json"),
            System.Text.Json.JsonSerializer.Serialize(new { RestoredAt = DateTimeOffset.UtcNow }));
        fixture.Queue.Load();
        Assert.Equal(indexNamesItsFolder, fixture.Queue.Find(fixture.Record.Id) is null);
        await fixture.Service.RecoverInterruptedRestoresAsync();
        Assert.Equal(fixture.Record.Id, Assert.Single(fixture.Queue.Records).Id);
        Assert.Equal("original pixels", File.ReadAllText(Path.Combine(fixture.Original, CaptureFileNames.Original)));
    }

    [Fact]
    public async Task PartialCompletionMarkerDoesNotHideRecycledItem()
    {
        var fixture = new Fixture(); Assert.True(fixture.Queue.Remove(fixture.Record.Id));
        var entry = Assert.Single(fixture.Service.RecentDeleted());
        File.WriteAllText(Path.Combine(fixture.Paths.DataRoot, "deleted-captures", $"{entry.Token:N}.restored.json"), "{");
        Assert.Single(await fixture.Service.RecentDeletedAsync());
        await fixture.Service.RestoreAsync(entry.Token);
        Assert.NotNull(fixture.Queue.Find(fixture.Record.Id));
        Assert.Empty(await fixture.Service.RecentDeletedAsync());
    }

    [Fact]
    public async Task BatchDelete_MovesWithOneShellOperation_ReportsProgress_AndUndoRestoresWithOne()
    {
        var fixture = new Fixture();
        fixture.Queue.PrepareRemovals = fixture.Service.PrepareRemovals;
        CaptureRecord[] records = [fixture.Record, fixture.AddRecord(3), fixture.AddRecord(2), fixture.AddRecord(1)];
        string[] originals = records.Select(fixture.Queue.GetDirectory).ToArray();
        var retired = new List<string[]>();
        fixture.Service.BeforeRetiredFolderDeleteForTest = folder => retired.Add(Directory.GetFiles(folder));
        var reported = new List<int>();
        Guid batch = Guid.NewGuid();
        Task<CaptureBatchRemovalResult> move;
        // The scope ends as soon as the call returns, as in the library window; the removal worker still sees it.
        using (fixture.Service.BeginBatch(batch, moved => { lock (reported) reported.Add(moved); }))
            move = fixture.Queue.RemoveManyAsync(records.Select(record => record.Id));
        Assert.Equal(4, (await move).RemovedCount);
        Assert.Equal((1, 0), (fixture.Trash.RecycleBatches, fixture.Trash.Attempts));
        Assert.Equal(new[] { 1, 2, 3, 4 }, reported);
        Assert.All(originals, path => Assert.False(Directory.Exists(path)));
        IReadOnlyList<DeletedLibraryCapture> deleted = fixture.Service.RecentDeleted();
        Assert.Equal(4, deleted.Count);
        Assert.All(deleted, entry => Assert.Equal(batch, entry.Batch));
        Assert.Empty(retired);

        Assert.Equal(new LibraryBatchRestoreResult(4, 0), await fixture.Service.RestoreBatchAsync(batch));
        Assert.Equal((1, 0), (fixture.Trash.RestoreBatches, fixture.Trash.Restores));
        Assert.All(originals, path => Assert.True(File.Exists(Path.Combine(path, CaptureFileNames.Original))));
        Assert.Equal(4, fixture.Queue.Count);
        Assert.Empty(fixture.JournalFiles());
        // Every finished journal (intent, receipt and completion marker) left in one folder.
        Assert.Equal(12, Assert.Single(retired).Length);
    }

    [Fact]
    public async Task BatchDelete_KeepsTheJournalWithinItsCapacity_WithOneRetirement()
    {
        var fixture = new Fixture(); fixture.Service.JournalCapacity = 2;
        fixture.Queue.PrepareRemovals = fixture.Service.PrepareRemovals;
        CaptureRecord[] records = [fixture.Record, fixture.AddRecord(3), fixture.AddRecord(2), fixture.AddRecord(1)];
        var retired = new List<string[]>();
        fixture.Service.BeforeRetiredFolderDeleteForTest = folder => retired.Add(Directory.GetFiles(folder));
        Assert.Equal(4, (await fixture.Queue.RemoveManyAsync(records.Select(record => record.Id))).RemovedCount);
        Assert.Equal(2, fixture.Service.RecentDeleted().Count);
        Assert.Equal(2, fixture.JournalFiles().Count(file => file.EndsWith(".intent.json", StringComparison.Ordinal)));
        // The two oldest intents and their receipts, together.
        Assert.Equal(4, Assert.Single(retired).Length);
    }

    [Fact]
    public async Task BatchDelete_KeepsTheCaptureWindowsRefused_AndMovesTheRest()
    {
        var fixture = new Fixture();
        fixture.Queue.PrepareRemovals = fixture.Service.PrepareRemovals;
        CaptureRecord moved = fixture.AddRecord(1);
        fixture.Trash.Refused.Add(fixture.Original);
        CaptureBatchRemovalResult result = await fixture.Queue.RemoveManyAsync([fixture.Record.Id, moved.Id]);
        Assert.Equal(1, result.RemovedCount);
        Assert.Equal(fixture.Record.Id, Assert.Single(result.RecycleUnavailableIds));
        Assert.NotNull(fixture.Queue.Find(fixture.Record.Id));
        Assert.Null(fixture.Queue.Find(moved.Id));
        Assert.Equal("original pixels", File.ReadAllText(Path.Combine(fixture.Original, CaptureFileNames.Original)));
        Assert.Equal(moved.Id, Assert.Single(fixture.Service.RecentDeleted()).Record.Id); // the refusal left no restore entry
        Assert.Equal(1, fixture.Trash.RecycleBatches);
    }

    [Fact]
    public async Task BatchDelete_ReceiptFailure_PutsThatCaptureBackAndMovesTheRest()
    {
        var fixture = new Fixture();
        fixture.Queue.PrepareRemovals = fixture.Service.PrepareRemovals;
        CaptureRecord other = fixture.AddRecord(1);
        int receipts = 0;
        fixture.Service.BeforeJournalWriteForTest = phase =>
        {
            if (phase == "recycled" && ++receipts == 1) throw new IOException("receipt unavailable");
        };
        CaptureBatchRemovalResult result = await fixture.Queue.RemoveManyAsync([fixture.Record.Id, other.Id]);
        Assert.Equal(1, result.RemovedCount);
        Assert.Equal(1, fixture.Trash.Restores);
        CaptureRecord kept = Assert.Single(fixture.Queue.Records);
        Assert.True(File.Exists(Path.Combine(fixture.Queue.GetDirectory(kept), CaptureFileNames.Original)));
        Assert.NotEqual(kept.Id, Assert.Single(fixture.Service.RecentDeleted()).Record.Id);
    }

    private sealed class Fixture
    {
        public string[] JournalFiles() => Directory.GetFiles(Path.Combine(Paths.DataRoot, "deleted-captures"));
        public AppPaths Paths { get; } = AppPaths.CreateForRoot(TestRecycleBin.CreateTempSubdirectory("mc-library-trash-").FullName);
        public CaptureQueue Queue { get; }
        public CaptureRecord Record { get; } = NewRecord(40);
        public FakeTrash Trash { get; }
        public RecoverableLibraryService Service { get; }
        public string Original { get; }
        public Fixture()
        {
            Queue = new CaptureQueue(Paths, new QueueSettings(), NullLogger<CaptureQueue>.Instance);
            Queue.Add(Record); Original = Queue.GetDirectory(Record); Directory.CreateDirectory(Original);
            File.WriteAllText(Path.Combine(Original, CaptureFileNames.Original), "original pixels");
            File.WriteAllText(Path.Combine(Original, "annotation.json"), "annotation layer");
            Queue.SaveRecordMetaOrThrow(Record); Queue.Save();
            Trash = new FakeTrash(Path.Combine(Paths.DataRoot, "fake-trash"));
            Service = new RecoverableLibraryService(Queue, Paths, Trash, NullLogger.Instance);
            Queue.PrepareRemoval = Service.PrepareRemoval;
        }
        public CaptureRecord AddRecord(int age) => AddRecords(1, age)[0];
        public CaptureRecord[] AddRecords(int count, int age)
        {
            var records = new CaptureRecord[count];
            for (int index = 0; index < count; index++)
            {
                CaptureRecord record = records[index] = NewRecord(age);
                Queue.Add(record);
                string path = Queue.GetDirectory(record); Directory.CreateDirectory(path);
                File.WriteAllText(Path.Combine(path, CaptureFileNames.Original), "owned additional pixels");
                Queue.SaveRecordMetaOrThrow(record);
            }
            Queue.Save();
            return records;
        }
        private static CaptureRecord NewRecord(int age) => new()
        {
            Id = Guid.NewGuid(), Width = 4, Height = 4, TotalBytes = 25, CreatedAt = DateTimeOffset.Now.AddDays(-age),
        };
        /// <summary>The library as the next start reads it.</summary>
        public CaptureQueue Reload()
        {
            var reloaded = new CaptureQueue(Paths, new QueueSettings(), NullLogger<CaptureQueue>.Instance);
            reloaded.Load();
            return reloaded;
        }
    }
    internal sealed class FakeTrash(string root) : IRecoverableTrash
    {
        private readonly WindowsRecycleBin _identity = new();
        public bool FailRecycle { get; set; }
        public bool RecycleUnavailable { get; set; }
        public bool FailRestore { get; set; }
        public bool FailAfterRestore { get; set; }
        public Action? BeforeRecycle { get; set; }
        public Action? BeforeFind { get; set; }
        public int Attempts { get; private set; }
        public int Moves { get; private set; }
        public int Restores { get; private set; }
        public RecycledPathReceipt? Receipt { get; private set; }
        public string GetIdentity(string path) => _identity.GetIdentity(path);
        /// <summary>Calls of the batch methods; each stands for one Shell operation.</summary>
        public int RecycleBatches { get; private set; }
        public int RestoreBatches { get; private set; }
        /// <summary>Paths a batch move refuses, as Windows refuses an item it cannot recycle.</summary>
        public HashSet<string> Refused { get; } = new(StringComparer.OrdinalIgnoreCase);
        public RecycledPathReceipt RecycleDirectory(string path)
        {
            Attempts++;
            BeforeRecycle?.Invoke();
            if (FailRecycle) throw new IOException("recycle unavailable");
            if (RecycleUnavailable) throw new RecycleBinUnavailableException();
            return Move(path);
        }
        public IReadOnlyList<RecycleOutcome> RecycleDirectories(IReadOnlyList<string> paths, Action<int>? progress = null)
        {
            RecycleBatches++;
            BeforeRecycle?.Invoke();
            if (FailRecycle) throw new IOException("recycle unavailable");
            var outcomes = new RecycleOutcome[paths.Count];
            for (int index = 0; index < paths.Count; index++)
            {
                string path = paths[index];
                outcomes[index] = RecycleUnavailable || Refused.Contains(path)
                    ? new RecycleOutcome(path, null, new RecycleBinUnavailableException())
                    : new RecycleOutcome(path, Move(path), null);
                progress?.Invoke(index + 1);
            }
            return outcomes;
        }
        public IReadOnlyList<Exception?> RestoreDirectories(IReadOnlyList<RecycledPathReceipt> receipts)
        {
            RestoreBatches++;
            var failures = new Exception?[receipts.Count];
            for (int index = 0; index < receipts.Count; index++)
            {
                RecycledPathReceipt receipt = receipts[index];
                if (FailRestore || Directory.Exists(receipt.OriginalPath)) failures[index] = new IOException("restore unavailable or collision");
                else Directory.Move(receipt.RecycledPath, receipt.OriginalPath);
            }
            return failures;
        }
        private RecycledPathReceipt Move(string path)
        {
            Directory.CreateDirectory(root);
            string target = Path.Combine(root, Guid.NewGuid().ToString("N"));
            string identity = GetIdentity(path); Directory.Move(path, target); Moves++;
            return Receipt = new(path, target, identity, "fixture-shell-id", true);
        }
        public void RestoreDirectory(RecycledPathReceipt receipt)
        {
            if (FailRestore || Directory.Exists(receipt.OriginalPath)) throw new IOException("restore unavailable or collision");
            Directory.Move(receipt.RecycledPath, receipt.OriginalPath); Restores++;
            if (FailAfterRestore) throw new IOException("post-restore metadata unavailable");
        }
        public RecycledPathReceipt? FindRecycledDirectory(string originalPath, string identity)
        {
            BeforeFind?.Invoke();
            return Receipt is { } receipt && receipt.Identity == identity && Directory.Exists(receipt.RecycledPath) ? receipt : null;
        }
    }
}
