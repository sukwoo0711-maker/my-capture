using System.Text.Json;
using Microsoft.Extensions.Logging;
using MyCapture.Core.Storage;

namespace MyCapture.Core.Queue;

/// <remarks>
/// The index names each capture by a path below the captures folder, so a start with another folder
/// finds none of them and drops them from the list. The index therefore says which folder it lists.
/// A start with another folder, with an index that does not say (6.6.0 and earlier), or up to 30 days
/// after captures were dropped adds the captures the folder holds and the index does not list. It opens
/// only their metadata; every other start opens none.
/// </remarks>
public sealed partial class CaptureQueue
{
    private static readonly TimeSpan DroppedIndexLifetime = TimeSpan.FromDays(30);

    // What the next index says about its folder. Null while this start could not account for every
    // capture, so that the next start looks through the folder again. Load sets both.
    private string? _listedFolder;
    private string? _listedFolderIdentity;

    /// <summary>Sees every metadata file a start reads back from the captures folder.</summary>
    internal Action<string>? MetadataReadForTest { get; set; }

    // The last index that listed captures whose files a start did not find.
    private string DroppedIndexFile => Path.Combine(_paths.DataRoot, "index.before-missing.json");

    private bool FolderMayHoldMore(CaptureIndexFile index, string? folderIdentity) =>
        !string.Equals(index.CapturesRoot, _paths.CapturesRoot, StringComparison.OrdinalIgnoreCase)
        || index.CapturesRootIdentity is not null && folderIdentity is not null
            && index.CapturesRootIdentity != folderIdentity
        || File.Exists(DroppedIndexFile);

    /// <summary>
    /// The metadata a start leaves closed, spelled as the folder walk spells it: that of the listed
    /// captures, and what an import put into the folder that a later start still finishes or takes back.
    /// </summary>
    private Predicate<string> StaysClosed(IEnumerable<CaptureRecord> records)
    {
        HashSet<string> listed = records
            .Select(record => Path.Join(_paths.CapturesRoot, record.RelativeDirectory, CaptureFileNames.Meta))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        string[] unfinished = [];
        try { unfinished = LegacyLibraryMigrationService.UnfinishedImportFolders(_paths); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { _log.LogWarning(ex, "Could not look for unfinished imports"); }
        return path => listed.Contains(path)
            || unfinished.Any(folder => path.StartsWith(folder, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Keeps the captures a start added from the folder. They return to their dates. When automatic
    /// cleanup would move any of them, or listed captures in their place, to the Recycle Bin at once,
    /// they all go into one library folder instead: cleanup never touches folders.
    /// </summary>
    private void KeepReturnedCaptures(IReadOnlyList<CaptureRecord> returned)
    {
        if (returned.Count == 0) return;
        _log.LogWarning("Added {Count} capture(s) that the captures folder holds and the index did not list", returned.Count);

        DateTimeOffset now = DateTimeOffset.Now;
        DateTimeOffset expired = now - CaptureRetention.TimeToLive(_limits);
        CaptureRecord[] loose = returned.Where(record => record.FolderId is null).OrderBy(record => record.CreatedAt).ToArray();
        if (loose.Length == 0 || !IsOverCapacity() && !loose.Any(record =>
                record.IsImage && !record.IsPinned && record.RetentionReference <= expired)) return;

        string name = UiText.Get("Folder410.Returned");
        var today = DateOnly.FromDateTime(now.DateTime);
        CaptureFolder? folder = _folders.FirstOrDefault(item => item.ParentId is null && item.CreatedDate == today
            && string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        if (folder is null)
        {
            if (_folders.Count >= CaptureFolderNaming.MaximumFolders) return;
            folder = new CaptureFolder { Name = name, CreatedAt = now };
            _folders.Add(folder);
        }
        _folderStateActivated = true;
        foreach (CaptureRecord record in loose) AssignToFolder(record, folder);
    }

    /// <summary>
    /// Copies the index before the next save forgets the captures this start did not find. The copy has no
    /// recognised text: it is outside what <see cref="DeleteStoredTextAsync"/> clears, and a capture that
    /// returns brings its text in its own metadata.
    /// </summary>
    private void KeepIndexOfMissingCaptures(string text, int missing)
    {
        if (!TryParseIndex(text, out CaptureIndexFile? copy)) return;
        foreach (CaptureRecord record in copy!.Records)
            (record.OcrText, record.OcrLanguage, record.OcrQuality, record.OcrContentRevision) = default(OcrState);
        _log.LogWarning("Dropped {Count} capture(s) whose files are missing; the index that listed them is kept for {Days} days",
            missing, (int)DroppedIndexLifetime.TotalDays);
        try { AtomicFile.WriteExportBytes(DroppedIndexFile, JsonSerializer.SerializeToUtf8Bytes(copy, SerializerOptions)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { _log.LogWarning(ex, "Could not keep the index of the missing captures"); }
    }

    // The copy still names captures the user deletes later, so it does not stay for good.
    private void RemoveExpiredIndexCopy()
    {
        try
        {
            var copy = new FileInfo(DroppedIndexFile);
            if (copy.Exists && copy.LastWriteTimeUtc < DateTime.UtcNow - DroppedIndexLifetime) copy.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { _log.LogWarning(ex, "Could not remove the expired index copy"); }
    }
}
