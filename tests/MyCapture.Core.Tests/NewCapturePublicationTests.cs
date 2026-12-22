using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.Core.Queue;
using MyCapture.Core.Serialization;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using Xunit;

namespace MyCapture.Core.Tests;

/// <summary>New captures that wait for the writer together share one index, and none of them is lost or early for it.</summary>
public sealed class NewCapturePublicationTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    private readonly TempWorkspace _workspace = new();
    private readonly CaptureQueue _queue;
    private readonly ManualResetEventSlim _writerHeld = new(), _release = new();
    private readonly List<string> _writes = [];
    private Action? _beforeSharedIndex;
    private int _indexes;

    public NewCapturePublicationTests()
    {
        _queue = Open();
        _queue.BeforePublicationWriteForTest = (path, _) =>
        {
            bool index = path == _workspace.Paths.IndexFile;
            _writes.Add(index ? "index" : Path.GetFileName(Path.GetDirectoryName(path))!);
            if (!index) return;
            _indexes++;
            if (_indexes > 1) _beforeSharedIndex?.Invoke();
            else
            {
                _writerHeld.Set();
                if (!_release.Wait(Limit)) throw new TimeoutException();
            }
        };
    }

    [Fact]
    public async Task CapturesThatWaitTogetherShareTheIndexOfTheLast()
    {
        Publication[] waiting = [];
        (bool Done, bool Complete)[] seen = [];
        _beforeSharedIndex = () => seen = [.. waiting.Select(item => (item.Done.IsCompleted,
            File.ReadAllBytes(Pending(item.Record)).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(item.Record, JsonDefaults.Readable))))];
        Publication first = await HoldTheWriterAsync();
        waiting = await PublishAsync(5);
        Assert.DoesNotContain(waiting, item => item.Done.IsCompleted);
        _release.Set();
        await Task.WhenAll(waiting.Select(item => item.Done).Append(first.Done)).WaitAsync(Limit);

        Assert.Equal([Name(first), "index", .. waiting.Select(Name), "index"], _writes);
        // When their index goes down, all their metadata is already complete and nobody has been told anything.
        Assert.Equal(Enumerable.Repeat((false, true), 5), seen);
        Assert.Equal(6, ReadIndex().Count);
        Assert.All(waiting.Append(first), item =>
        {
            Assert.False(File.Exists(Pending(item.Record)));
            Assert.Equal(item.Record.Id, JsonSerializer.Deserialize<CaptureRecord>(File.ReadAllText(Meta(item.Record)), JsonDefaults.Readable)!.Id);
        });
        await AssertEverySlotIsFreeAsync();
    }

    /// <summary>What is on the drive at each moment is put back afterwards and read by the next start.</summary>
    [Theory]
    [InlineData("before the index")]
    [InlineData("after the index")]
    [InlineData("between two names")]
    public async Task AnAppThatEndsDuringASharedPublicationLosesNoCapture(string moment)
    {
        Dictionary<string, byte[]> drive = [];
        if (moment == "before the index") _beforeSharedIndex = () => drive = ReadDrive();
        Publication first = await HoldTheWriterAsync();
        Publication[] waiting = await PublishAsync(5);
        _release.Set();
        await Task.WhenAll(waiting.Select(item => item.Done)).WaitAsync(Limit);
        if (moment != "before the index")
        {
            // The index is down, and the metadata of all or the last three still has its first name.
            foreach (Publication item in waiting.Skip(moment == "after the index" ? 0 : 2)) File.Move(Meta(item.Record), Pending(item.Record));
            drive = ReadDrive();
        }
        foreach (string file in ReadDrive().Keys) File.Delete(file);
        foreach ((string file, byte[] bytes) in drive) File.WriteAllBytes(file, bytes);

        var opened = new List<string>();
        CaptureQueue next = Open(opened);
        Assert.Equal(waiting.Append(first).Select(item => item.Record.Id).Order(), next.Records.Select(record => record.Id).Order());
        Assert.All(next.Records, record => Assert.Equal(25, record.TotalBytes));
        // The ordinary start found them: it opens no metadata that already has its final name.
        Assert.DoesNotContain(opened, file => Path.GetFileName(file) == CaptureFileNames.Meta);
    }

    [Fact]
    public async Task AnotherWriteQueuedInBetweenKeepsItsPlace()
    {
        Publication first = await HoldTheWriterAsync();
        Publication before = Assert.Single(await PublishAsync(1));
        Task save = _queue.SaveAsync(); // Its index does not name the capture that comes after it.
        Publication after = Assert.Single(await PublishAsync(1));
        _release.Set();
        await Task.WhenAll(first.Done, before.Done, save, after.Done).WaitAsync(Limit);

        Assert.Equal([Name(first), "index", Name(before), "index", "index", Name(after), "index"], _writes);
        Assert.Contains(after.Record.Id, ReadIndex());
    }

    [Fact]
    public async Task ACaptureThatCannotBePublishedDoesNotKeepTheOthers()
    {
        await HoldTheWriterAsync();
        Publication[] waiting = await PublishAsync(4);
        File.WriteAllText(Meta(waiting[1].Record), "another program's file");
        _release.Set();
        await Assert.ThrowsAsync<IOException>(() => waiting[1].Done.WaitAsync(Limit));
        await Task.WhenAll(waiting.Where(item => item != waiting[1]).Select(item => item.Done)).WaitAsync(Limit);

        Assert.Equal("another program's file", File.ReadAllText(Meta(waiting[1].Record)));
        Assert.True(File.Exists(Pending(waiting[1].Record)));
        Assert.All(waiting.Where(item => item != waiting[1]), item => Assert.True(File.Exists(Meta(item.Record))));
        await AssertEverySlotIsFreeAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASharedIndexThatFailsIsTriedForEachCaptureAlone(bool stays)
    {
        _beforeSharedIndex = () => { if (stays || _indexes == 2) throw new IOException("no space left"); };
        Publication first = await HoldTheWriterAsync();
        Publication[] waiting = await PublishAsync(3);
        _release.Set();
        await first.Done.WaitAsync(Limit);
        foreach (Publication item in waiting)
        {
            if (stays) Assert.Equal("no space left", (await Assert.ThrowsAsync<IOException>(() => item.Done.WaitAsync(Limit))).Message);
            else await item.Done.WaitAsync(Limit);
        }
        Assert.Equal(1 + 1 + 3, _indexes);
        await AssertEverySlotIsFreeAsync();
        // Either way the next start has all of them.
        Assert.Equal(4, Open().Count);
    }

    private sealed record Publication(CaptureRecord Record, Task Done);

    private async Task<Publication> HoldTheWriterAsync()
    {
        Publication first = Assert.Single(await PublishAsync(1));
        Assert.True(_writerHeld.Wait(Limit));
        return first;
    }

    private async Task<Publication[]> PublishAsync(int count)
    {
        var published = new Publication[count];
        for (int index = 0; index < count; index++)
        {
            var record = new CaptureRecord { Width = 4, Height = 4 };
            _queue.Add(record);
            Directory.CreateDirectory(_queue.GetDirectory(record));
            File.WriteAllText(Pending(record), JsonSerializer.Serialize(record, JsonDefaults.Readable));
            File.WriteAllText(_queue.GetFilePath(record, CaptureFileNames.Original), "original pixels");
            record.TotalBytes = 25;
            CaptureWriteReservation reservation = await _queue.ReservePublicationAsync().WaitAsync(Limit);
            published[index] = new(record, _queue.PublishPendingOriginalAsync(record, reservation));
        }
        return published;
    }

    private async Task AssertEverySlotIsFreeAsync()
    {
        var slots = new List<CaptureWriteReservation>();
        for (int index = 0; index < 8; index++) slots.Add(await _queue.ReservePublicationAsync().WaitAsync(Limit));
        slots.ForEach(slot => slot.Dispose());
    }

    private CaptureQueue Open(List<string>? opened = null)
    {
        var queue = new CaptureQueue(_workspace.Paths, new QueueSettings(), NullLogger<CaptureQueue>.Instance)
        {
            MetadataReadForTest = opened is null ? null : opened.Add,
        };
        queue.Load();
        return queue;
    }

    private Dictionary<string, byte[]> ReadDrive() => Directory
        .EnumerateFiles(_workspace.Root, "*", SearchOption.AllDirectories).ToDictionary(file => file, File.ReadAllBytes);

    private List<Guid> ReadIndex() => [.. JsonSerializer.Deserialize<CaptureIndexFile>(
        File.ReadAllText(_workspace.Paths.IndexFile, Encoding.UTF8), JsonDefaults.Compact)!.Records.Select(record => record.Id)];

    private string Pending(CaptureRecord record) => _queue.GetFilePath(record, CaptureFileNames.OriginalPending);
    private string Meta(CaptureRecord record) => _queue.GetFilePath(record, CaptureFileNames.Meta);
    private string Name(Publication item) => Path.GetFileName(_queue.GetDirectory(item.Record));

    public void Dispose()
    {
        _release.Set();
        _queue.BeforePublicationWriteForTest = null;
        _queue.Save(); // Nothing writes to the folder any more.
        _workspace.Dispose();
        _writerHeld.Dispose();
        _release.Dispose();
    }
}
