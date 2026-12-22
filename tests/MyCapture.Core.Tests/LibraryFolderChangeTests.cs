using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.Core.Localization;
using MyCapture.Core.Queue;
using MyCapture.Core.Serialization;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using Xunit;

namespace MyCapture.Core.Tests;

/// <summary>
/// The index lists captures by a path below the captures folder. Another folder, another drive under
/// the same letter or an older copy of the index must not cost the user the library, and an ordinary
/// start must not pay for that by reading every capture's metadata.
/// </summary>
public sealed class LibraryFolderChangeTests
{
    [Fact]
    public void ChangingTheFolderAndChangingItBack_ListsEveryCaptureAgain()
    {
        using var workspace = new TempWorkspace();
        AppPaths first = workspace.Paths, second = Relocated(workspace, "second");
        CaptureQueue queue = Start(first);
        Guid[] original = [Capture(queue, 3).Id, Capture(queue, 2).Id, Capture(queue, 1).Id];
        queue.Save();

        // Two starts with the other folder: the index and its backup both forget the first one.
        CaptureQueue moved = Start(second);
        Assert.Empty(moved.Records);
        CaptureRecord taken = Capture(moved, 0);
        moved.Save();
        CaptureQueue again = Start(second);
        Assert.Equal(taken.Id, Assert.Single(again.Records).Id);
        again.Save();

        CaptureQueue back = Start(first);
        Assert.Equal(original.Reverse(), back.Records.Select(record => record.Id));
        Assert.Empty(back.Folders);
        Assert.Equal(back.Records.Sum(record => record.TotalBytes), back.TotalBytes);
        back.Save();
        Assert.Equal(taken.Id, Assert.Single(Start(second).Records).Id);
    }

    [Fact]
    public void AListAlreadyEmptiedByAnEarlierVersion_FillsAgainOnTheFirstStart()
    {
        using var workspace = new TempWorkspace();
        CaptureQueue queue = Start(workspace.Paths);
        CaptureRecord kept = Capture(queue, 3), titled = Capture(queue, 2);
        kept.IsPinned = true;
        titled.Title = "회의 표";
        titled.OcrText = "금액 12,000원";
        queue.SaveRecordMetaOrThrow(kept);
        queue.SaveRecordMetaOrThrow(titled);
        // What 6.6.0 leaves after a folder change that was undone: both generations list nothing.
        const string emptied = """{"schemaVersion":2,"records":[]}""";
        File.WriteAllText(workspace.Paths.IndexFile, emptied);
        File.WriteAllText(workspace.Paths.IndexFile + AtomicFile.BackupSuffix, emptied);

        CaptureQueue updated = Start(workspace.Paths);

        Assert.Equal([titled.Id, kept.Id], updated.Records.Select(record => record.Id));
        Assert.True(updated.Find(kept.Id)!.IsPinned);
        Assert.Equal("회의 표", updated.Find(titled.Id)!.Title);
        Assert.Equal("금액 12,000원", updated.Find(titled.Id)!.OcrText);
        updated.Save();
        Assert.Empty(MetadataReadBy(workspace.Paths, out CaptureQueue next));
        Assert.Equal(2, next.Count);
    }

    [Fact]
    public void OnlyTheBackupIndexIsReadable_TheCaptureSavedAfterItIsStillListed()
    {
        using var workspace = new TempWorkspace();
        CaptureQueue queue = Start(workspace.Paths);
        CaptureRecord older = Capture(queue, 2);
        queue.Save();
        CaptureRecord last = Capture(queue, 1);
        queue.Save(); // index.json lists both, the backup only the older one
        File.WriteAllText(workspace.Paths.IndexFile, "{ torn");

        CaptureQueue reloaded = Start(workspace.Paths);

        Assert.Equal([last.Id, older.Id], reloaded.Records.Select(record => record.Id));
    }

    [Fact]
    public void AnOrdinaryStart_AndTheFirstOneAfterAnUpdate_OpenNoListedMetadata()
    {
        using var workspace = new TempWorkspace();
        CaptureQueue queue = Start(workspace.Paths);
        for (int i = 0; i < 5; i++) Capture(queue, i);
        queue.Save();
        Assert.Empty(MetadataReadBy(workspace.Paths, out CaptureQueue ordinary));
        Assert.Equal(5, ordinary.Count);

        // An index from 6.6.0 does not name its folder: the first start looks through it once, but
        // the captures it already lists stay closed. Only the one it does not list is opened.
        CaptureRecord unlisted = Capture(ordinary, 9);
        WriteEarlierIndex(workspace.Paths, ordinary.Records.Where(record => record.Id != unlisted.Id));
        string read = Assert.Single(MetadataReadBy(workspace.Paths, out CaptureQueue updated));
        Assert.Equal(updated.GetFilePath(unlisted, CaptureFileNames.Meta), read);
        Assert.Equal(6, updated.Count);
        updated.Save();
        Assert.Empty(MetadataReadBy(workspace.Paths, out _));
    }

    [Fact]
    public void AnotherDriveUnderTheSamePath_IsNoticedByItsIdentity()
    {
        using var workspace = new TempWorkspace();
        string root = workspace.Paths.CapturesRoot, unplugged = root + "-unplugged", stick = root + "-stick";
        CaptureQueue queue = Start(workspace.Paths);
        CaptureRecord first = Capture(queue, 2), second = Capture(queue, 1);
        queue.Save();

        // The letter now belongs to another, empty drive.
        Directory.Move(root, unplugged);
        CaptureQueue other = Start(workspace.Paths);
        Assert.Empty(other.Records);
        CaptureRecord taken = Capture(other, 0);
        other.Save();
        Start(workspace.Paths).Save();
        // Long after, when the note about the dropped captures is gone, only the identity is left.
        TestRecycleBin.DeleteFile(DroppedIndex(workspace.Paths));
        Start(workspace.Paths).Save();
        Assert.Empty(MetadataReadBy(workspace.Paths, out _));

        Directory.Move(root, stick);
        Directory.Move(unplugged, root);
        CaptureQueue back = Start(workspace.Paths);
        Assert.Equal([second.Id, first.Id], back.Records.Select(record => record.Id));
        Assert.DoesNotContain(back.Records, record => record.Id == taken.Id);
    }

    [Fact]
    public void CapturesCopiedToTheNewFolderLater_AreListedOnTheNextStart()
    {
        using var workspace = new TempWorkspace();
        AppPaths first = workspace.Paths, second = Relocated(workspace, "second");
        CaptureQueue queue = Start(first);
        CaptureRecord a = Capture(queue, 2), b = Capture(queue, 1);
        queue.Save();
        for (int start = 0; start < 3; start++) Start(second).Save();

        foreach (string file in Directory.GetFiles(first.CapturesRoot, "*", SearchOption.AllDirectories))
        {
            string copy = Path.Combine(second.CapturesRoot, Path.GetRelativePath(first.CapturesRoot, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
        }

        Assert.Equal([b.Id, a.Id], Start(second).Records.Select(record => record.Id));
    }

    [Fact]
    public void TheIndexThatListedMissingCaptures_IsKeptForThirtyDays()
    {
        using var workspace = new TempWorkspace();
        CaptureQueue queue = Start(workspace.Paths);
        CaptureRecord lost = Capture(queue, 2), kept = Capture(queue, 1);
        queue.Save();
        string listed = File.ReadAllText(workspace.Paths.IndexFile);
        TestRecycleBin.DeleteDirectory(queue.GetDirectory(lost), recursive: true);

        CaptureQueue reloaded = Start(workspace.Paths);
        Assert.Equal(kept.Id, Assert.Single(reloaded.Records).Id);
        string copy = DroppedIndex(workspace.Paths);
        Assert.Equal(listed, File.ReadAllText(copy));
        reloaded.Save();
        Start(workspace.Paths).Save();
        Assert.Equal(listed, File.ReadAllText(copy)); // a later start with nothing missing keeps it

        File.SetLastWriteTimeUtc(copy, DateTime.UtcNow.AddDays(-31));
        Start(workspace.Paths);
        Assert.False(File.Exists(copy));
    }

    [Fact]
    public void TheIndexThatListedMissingCaptures_IsKeptWithoutRecognisedText()
    {
        using var workspace = new TempWorkspace();
        CaptureQueue queue = Start(workspace.Paths);
        CaptureRecord lost = Capture(queue, 2), kept = Capture(queue, 1);
        lost.Title = "회의 표";
        lost.OcrText = kept.OcrText = "금액 12,000원";
        lost.OcrContentRevision = kept.OcrContentRevision = 0;
        queue.Save();
        Assert.Contains("12,000", File.ReadAllText(workspace.Paths.IndexFile), StringComparison.Ordinal);
        TestRecycleBin.DeleteDirectory(queue.GetDirectory(lost), recursive: true);

        CaptureQueue reloaded = Start(workspace.Paths);

        Assert.Equal("금액 12,000원", Assert.Single(reloaded.Records).OcrText);
        string text = File.ReadAllText(DroppedIndex(workspace.Paths));
        Assert.DoesNotContain("12,000", text, StringComparison.Ordinal);
        List<CaptureRecord> copy = JsonSerializer.Deserialize<EarlierIndex>(text, JsonDefaults.Compact)!.Records;
        Assert.Equal([kept.Id, lost.Id], copy.Select(record => record.Id));
        Assert.Equal("회의 표", copy[1].Title);
        Assert.All(copy, record => Assert.Null(record.OcrContentRevision));
    }

    [Fact]
    public void AMetadataFileThatIsInUse_IsTriedAgainOnTheNextStart()
    {
        using var workspace = new TempWorkspace();
        CaptureQueue queue = Start(workspace.Paths);
        CaptureRecord free = Capture(queue, 2), busy = Capture(queue, 1);
        File.WriteAllText(workspace.Paths.IndexFile, """{"schemaVersion":2,"records":[]}""");

        CaptureQueue interrupted;
        using (File.Open(queue.GetFilePath(busy, CaptureFileNames.Meta), FileMode.Open, FileAccess.Read, FileShare.None))
            interrupted = Start(workspace.Paths);
        Assert.Equal(free.Id, Assert.Single(interrupted.Records).Id);
        interrupted.Save();

        Assert.Equal([busy.Id, free.Id], Start(workspace.Paths).Records.Select(record => record.Id));
    }

    [Theory]
    [InlineData(false)] // beside the listed captures they would exceed the item limit
    [InlineData(true)] // their retention period ended while they were not listed
    public void ReturnedCapturesThatCleanupWouldTake_GoIntoOneFolder_AndNothingIsRemoved(bool expired)
    {
        using var workspace = new TempWorkspace();
        QueueSettings limits = expired
            ? new QueueSettings { MaxItems = 100, ImageRetentionHours = 24 }
            : new QueueSettings { MaxItems = 4, ImageRetentionHours = CaptureRetention.NeverHours };
        CaptureQueue queue = Start(workspace.Paths, limits);
        using IDisposable unlimited = queue.SuspendEviction();
        CaptureRecord[] returned = [Capture(queue, 80), Capture(queue, 70), Capture(queue, 60)];
        CaptureRecord[] listed = [Capture(queue, 2), Capture(queue, 1)];
        WriteEarlierIndex(workspace.Paths, listed);

        var removed = new List<Guid>();
        CaptureQueue updated = Start(workspace.Paths, limits, removed);
        updated.ExpireHistory(DateTimeOffset.Now);

        Assert.Empty(removed);
        Assert.Equal(5, updated.Count);
        CaptureFolder folder = Assert.Single(updated.Folders);
        Assert.Equal(UiText.Get("Folder410.Returned"), folder.Name);
        Assert.Equal(returned.Select(record => record.Id).ToHashSet(),
            updated.RecordsInScope(CaptureFolderScope.ForFolder(folder.Id)).Select(record => record.Id).ToHashSet());
        Assert.Equal(listed.Length, updated.HistoryCount);

        // The folder is ordinary: it is saved with the index and a later start does not make another.
        updated.Save();
        CaptureQueue next = Start(workspace.Paths, limits, removed);
        Assert.Equal(folder.Id, Assert.Single(next.Folders).Id);
        Assert.All(returned, record => Assert.Equal(folder.Id, next.Find(record.Id)!.FolderId));
        Assert.Empty(removed);
    }

    [Fact]
    public void EarlierVersionsReadTheNewIndex_AndTheirSaveCostsNoCapture()
    {
        using var workspace = new TempWorkspace();
        CaptureQueue queue = Start(workspace.Paths);
        CaptureRecord first = Capture(queue, 2), second = Capture(queue, 1);
        queue.Save();
        Assert.Contains("\"capturesRoot\"", File.ReadAllText(workspace.Paths.IndexFile), StringComparison.Ordinal);

        var earlier = JsonSerializer.Deserialize<EarlierIndex>(File.ReadAllBytes(workspace.Paths.IndexFile), JsonDefaults.Compact)!;
        Assert.Equal(2, earlier.SchemaVersion);
        Assert.Equal([second.Id, first.Id], earlier.Records.Select(record => record.Id));
        WriteEarlierIndex(workspace.Paths, earlier.Records);

        Assert.Empty(MetadataReadBy(workspace.Paths, out CaptureQueue returned));
        Assert.Equal([second.Id, first.Id], returned.Records.Select(record => record.Id));
    }

    [Fact]
    public void AFolderThatCannotBeOpened_LeavesTheDefaultOneInUse()
    {
        using var workspace = new TempWorkspace();
        AppPaths defaults = workspace.Paths;
        string file = Path.Combine(workspace.Root, "not-a-folder");
        File.WriteAllText(file, "");
        string missingDrive = MissingDrive() + @"\captures";

        foreach (string unavailable in new[] { Path.Combine(file, "captures"), missingDrive, "C:\\bad\0name" })
        {
            Assert.Same(defaults, defaults.WithAvailableCapturesRoot(unavailable, out Exception? failure));
            Assert.NotNull(failure);
        }

        string available = Path.Combine(workspace.Root, "new", "captures");
        AppPaths relocated = defaults.WithAvailableCapturesRoot(available, out Exception? none);
        Assert.Null(none);
        Assert.Equal(available, relocated.CapturesRoot);
        Assert.True(Directory.Exists(available));
        Assert.Equal(defaults.IndexFile, relocated.IndexFile);
    }

    [Fact]
    public void AnEditedCapturesFolder_NeedsAFullPathOnAConnectedDrive()
    {
        using var language = UiText.UseLanguage("ko-KR");
        using var workspace = new TempWorkspace();
        string drive = MissingDrive();
        var draft = new SettingsDraft(new AppSettings());

        draft.CapturesDirectoryOverride = @"captures\new";
        Assert.Equal("드라이브 문자로 시작하는 전체 경로를 입력하십시오.", FolderError(draft));
        draft.CapturesDirectoryOverride = @"\captures";
        Assert.Equal("드라이브 문자로 시작하는 전체 경로를 입력하십시오.", FolderError(draft));
        draft.CapturesDirectoryOverride = drive.ToLowerInvariant() + @"\captures";
        Assert.Equal($"{drive} 드라이브를 찾을 수 없습니다. 연결된 드라이브의 폴더를 선택하십시오.", FolderError(draft));
        Assert.True(draft.HasErrors);

        foreach (string accepted in new[] { Path.Combine(workspace.Root, "not there yet"), @"\\server\share\captures", "" })
        {
            draft.CapturesDirectoryOverride = accepted;
            Assert.Null(FolderError(draft));
        }
    }

    [Theory]
    [InlineData(null)] // the drive is only unplugged today
    [InlineData(@"captures\old")] // accepted by 6.6.0
    public void ASavedCapturesFolder_DoesNotKeepOtherSettingsFromBeingSaved(string? saved)
    {
        saved ??= MissingDrive() + @"\captures";
        var settings = new AppSettings { Queue = { CapturesDirectoryOverride = saved } };
        var draft = new SettingsDraft(settings);
        Assert.False(draft.HasErrors);

        draft.MaxItems = "500";
        Assert.False(draft.HasErrors);
        AppSettings applied = draft.ToAppSettings();
        Assert.Equal(saved, applied.Queue.CapturesDirectoryOverride);

        // Replacing it is checked; typing the saved folder again is not.
        draft.CapturesDirectoryOverride = "elsewhere";
        Assert.NotNull(FolderError(draft));
        draft.CapturesDirectoryOverride = saved;
        Assert.Null(FolderError(draft));
    }

    [Theory]
    [InlineData("ko-KR", "라이브러리에는 새 폴더의 캡처만 표시합니다. 기존 캡처를 계속 보려면 바꾸기 전에 새 폴더로 복사하십시오.")]
    [InlineData("en-US", "The library shows only the captures in the new folder. To keep seeing existing captures, copy them to the new folder before you change it.")]
    public void TheFolderSetting_SaysWhatTheLibraryWillShow(string culture, string sentence)
    {
        using var language = UiText.UseLanguage(culture);
        Assert.EndsWith(sentence, UiText.Get("Text_B62C5C65821E"), StringComparison.Ordinal);
    }

    private sealed record EarlierIndex(int SchemaVersion, List<CaptureRecord> Records);

    private static string DroppedIndex(AppPaths paths) => Path.Combine(paths.DataRoot, "index.before-missing.json");

    private static AppPaths Relocated(TempWorkspace workspace, string name) =>
        workspace.Paths.WithCapturesRoot(Path.Combine(workspace.Root, name));

    private static string MissingDrive()
    {
        HashSet<char> present = Environment.GetLogicalDrives().Select(drive => char.ToUpperInvariant(drive[0])).ToHashSet();
        return Enumerable.Range('D', 23).Select(letter => (char)letter).Last(letter => !present.Contains(letter)) + ":";
    }

    private static string? FolderError(SettingsDraft draft) =>
        draft.GetErrors(nameof(SettingsDraft.CapturesDirectoryOverride)).Cast<string>().SingleOrDefault();

    private static CaptureQueue Start(AppPaths paths, QueueSettings? limits = null, List<Guid>? removed = null)
    {
        var queue = new CaptureQueue(paths, limits ?? new QueueSettings { ImageRetentionHours = CaptureRetention.NeverHours },
            NullLogger<CaptureQueue>.Instance);
        if (removed is not null) queue.Evicted += (_, args) => removed.Add(args.Record.Id);
        queue.Load();
        return queue;
    }

    private static List<string> MetadataReadBy(AppPaths paths, out CaptureQueue queue)
    {
        var read = new List<string>();
        queue = new CaptureQueue(paths, new QueueSettings { ImageRetentionHours = CaptureRetention.NeverHours },
            NullLogger<CaptureQueue>.Instance) { MetadataReadForTest = read.Add };
        queue.Load();
        return read;
    }

    /// <summary>A capture as the app leaves it on disk: its image and its own metadata copy.</summary>
    private static CaptureRecord Capture(CaptureQueue queue, int hoursAgo)
    {
        DateTimeOffset created = DateTimeOffset.Now.AddHours(-hoursAgo);
        var record = new CaptureRecord { Width = 2, Height = 2, CreatedAt = created, UpdatedAt = created, TotalBytes = 1 };
        queue.Add(record);
        Directory.CreateDirectory(queue.GetDirectory(record));
        File.WriteAllBytes(queue.GetFilePath(record, CaptureFileNames.Original), [0]);
        queue.SaveRecordMetaOrThrow(record);
        return record;
    }

    private static void WriteEarlierIndex(AppPaths paths, IEnumerable<CaptureRecord> records) =>
        File.WriteAllText(paths.IndexFile,
            JsonSerializer.Serialize(new EarlierIndex(2, [.. records]), JsonDefaults.Compact), new UTF8Encoding(false));
}
