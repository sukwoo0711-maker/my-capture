using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using Xunit;

namespace MyCapture.Core.Tests;

/// <summary>Deleting the recognised text leaves none of it on disk, the previous copies included.</summary>
public sealed class CaptureQueueStoredTextTests
{
    private const string Text = "RecognisedSecret";

    [Fact]
    public async Task DeletingTheTextLeavesNoneInAnyFile()
    {
        var (queue, paths) = await Queue(captures: 18, withoutText: 2); // More than one batch.
        Assert.Equal(18, queue.CountStoredText());
        Assert.Equal(["index.json", "index.json.bak", "meta.json", "meta.json.bak"], FilesWithText(paths));

        Assert.Equal(18, await queue.DeleteStoredTextAsync());
        Assert.Equal(0, queue.CountStoredText());
        Assert.Empty(FilesWithText(paths));

        // Everything else about the captures stays. What had text can be recognised again; what was
        // recognised as having none is not looked at again.
        CaptureQueue reloaded = Reload(paths);
        static IEnumerable<(Guid, string, DateTimeOffset)> Known(CaptureQueue library) =>
            library.Records.OrderBy(record => record.Id).Select(record => (record.Id, record.Title, record.UpdatedAt));
        Assert.Equal(Known(queue), Known(reloaded));
        Assert.Equal(0, reloaded.CountStoredText());
        Assert.Equal(2, reloaded.Records.Count(record => record.HasCurrentOcrIndex));
        Assert.Equal(0, await reloaded.DeleteStoredTextAsync());
    }

    [Fact]
    public async Task OneCaptureInUseDoesNotKeepTheTextOfTheOthers()
    {
        var (queue, paths) = await Queue(captures: 20);
        CaptureRecord used = queue.Records[4];
        using (new FileStream(queue.GetFilePath(used, CaptureFileNames.Meta), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(19, await queue.DeleteStoredTextAsync());
        Assert.Equal(1, queue.CountStoredText());
        Assert.Contains(Text, used.OcrText, StringComparison.Ordinal);
        Assert.Equal(used.Id, Assert.Single(Reload(paths).Records, record => record.HasOcrText).Id);

        Assert.Equal(1, await queue.DeleteStoredTextAsync());
        Assert.Empty(FilesWithText(paths));
    }

    [Fact]
    public async Task AnIndexThatCannotBeWrittenKeepsTheTextFindable()
    {
        var (queue, paths) = await Queue(captures: 3);
        queue.BeforePublicationWriteForTest = (path, _) =>
        { if (path == paths.IndexFile) throw new IOException("Injected failure"); };
        await Assert.ThrowsAsync<IOException>(() => queue.DeleteStoredTextAsync());
        Assert.Equal(3, queue.CountStoredText());
        Assert.Equal(3, Reload(paths).CountStoredText());

        queue.BeforePublicationWriteForTest = null;
        Assert.Equal(3, await queue.DeleteStoredTextAsync());
        Assert.Empty(FilesWithText(paths));
    }

    [Fact]
    public async Task StoppingKeepsTheTextThatIsLeft()
    {
        var (queue, paths) = await Queue(captures: 20);
        using var stop = new CancellationTokenSource();
        queue.BeforePublicationWriteForTest = (path, _) => { if (path == paths.IndexFile) stop.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queue.DeleteStoredTextAsync(stop.Token));
        int left = queue.CountStoredText();
        Assert.InRange(left, 1, 19);
        Assert.Equal(left, Reload(paths).CountStoredText());
    }

    /// <summary>The names of the files anywhere under the library that contain the recognised text.</summary>
    private static string[] FilesWithText(AppPaths paths) =>
        Directory.EnumerateFiles(paths.DataRoot, "*", SearchOption.AllDirectories)
            .Where(file => File.ReadAllText(file).Contains(Text, StringComparison.Ordinal))
            .Select(file => Path.GetFileName(file)).Distinct().Order(StringComparer.Ordinal).ToArray();

    private static async Task<(CaptureQueue Queue, AppPaths Paths)> Queue(int captures, int withoutText = 0)
    {
        AppPaths paths = AppPaths.CreateForRoot(TestRecycleBin.CreateTempSubdirectory("mc-stored-text-").FullName);
        paths.EnsureCreated();
        CaptureQueue queue = Reload(paths, load: false);
        DateTimeOffset now = DateTimeOffset.Now;
        for (int index = 0; index < captures + withoutText; index++)
        {
            var record = new CaptureRecord { Title = $"Capture {index}", Width = 2, Height = 2, CreatedAt = now.AddMinutes(-index), UpdatedAt = now.AddMinutes(-index) };
            record.RelativeDirectory = CaptureQueue.BuildRelativeDirectory(record.Id, record.CreatedAt);
            Directory.CreateDirectory(queue.GetDirectory(record));
            File.WriteAllBytes(queue.GetFilePath(record, CaptureFileNames.Original), [1]); // Loading drops a record without its image.
            queue.Add(record);
        }
        await queue.CacheMissingOcrAsync(queue.Records.Select((record, index) => new OcrCacheEntry(record.Id, record.ContentRevision,
            index < captures ? $"{Text} {index}" : string.Empty, "en-US", OcrQuality.Fast)).ToArray());
        // Written once more, so the previous copies hold the text too.
        foreach (CaptureRecord record in queue.Records) queue.SaveRecordMetaOrThrow(record);
        await queue.SaveAsync();
        return (queue, paths);
    }

    private static CaptureQueue Reload(AppPaths paths, bool load = true)
    {
        var queue = new CaptureQueue(paths, new QueueSettings { MaxItems = 1000 }, NullLogger<CaptureQueue>.Instance);
        if (load) queue.Load();
        return queue;
    }
}
