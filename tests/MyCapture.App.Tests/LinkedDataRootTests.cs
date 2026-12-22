using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Gallery;
using MyCapture.Core.Pin;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Platform.Shell;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// A user profile or a data folder moved to another drive leaves a junction behind. The app installs
/// there, so it has to start there too. A link below its data root is refused as before.
/// </summary>
public sealed class LinkedDataRootTests : IDisposable
{
    private readonly string _profile = OwnedTestDirectory.Create("mc-linked-profile-");
    private readonly string _moved = OwnedTestDirectory.Create("mc-moved-profile-");
    private readonly List<string> _links = [];

    [Theory]
    [InlineData("MyCapture")] // the profile moved
    [InlineData("")]          // only the app's own folder moved
    public async Task TheLibraryItsUndoDraftsAndPinsWorkBehindAJunction(string below)
    {
        string link = Link("Roaming", _moved);
        AppPaths paths = AppPaths.CreateForRoot(Path.Combine(link, below));
        paths.EnsureCreated();
        var queue = new CaptureQueue(paths, new QueueSettings(), NullLogger<CaptureQueue>.Instance);
        var trash = new RecoverableLibraryServiceTests.FakeTrash(Path.Combine(paths.DataRoot, "fake-trash"));
        // Each of these used to end the start of the app, or its deletions and drafts.
        var service = new RecoverableLibraryService(queue, paths, trash, NullLogger.Instance);
        queue.PrepareRemoval = service.PrepareRemoval;
        queue.Load();
        var record = new CaptureRecord { Width = 4, Height = 4, TotalBytes = 25 };
        queue.Add(record);
        string directory = queue.GetDirectory(record);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, CaptureFileNames.Original), "original pixels");
        queue.SaveRecordMetaOrThrow(record);
        queue.Save();

        // The Recycle Bin checks the same path before it moves anything.
        Assert.NotEmpty(new WindowsRecycleBin().GetIdentity(directory));
        Assert.Equal(1, (await queue.RemoveManyAsync([record.Id])).RemovedCount);
        await service.RestoreAsync(Assert.Single(service.RecentDeleted()).Token);
        Assert.Equal("original pixels", File.ReadAllText(Path.Combine(
            _moved, below, "captures", record.RelativeDirectory, CaptureFileNames.Original)));

        var drafts = new EditDraftStore(Path.Combine(paths.DataRoot, "edit-drafts"));
        var session = Guid.NewGuid();
        await drafts.WriteAsync(session, 1, "image", "document", [], new Dictionary<string, byte[]>(), () => true);
        Assert.Equal(session, Assert.Single(drafts.ReadAvailable()).Draft.SessionId);
        await drafts.RetireAsync(session);
        Assert.Empty(drafts.ReadAvailable());
        _ = new PinSessionStore(paths.PinSessionRoot, NullLogger.Instance);

        var reloaded = new CaptureQueue(paths, new QueueSettings(), NullLogger<CaptureQueue>.Instance);
        reloaded.Load();
        Assert.Equal(record.Id, Assert.Single(reloaded.Records).Id);
    }

    [Fact]
    public void EveryRootTheAppWritesToIsTheRealFolder()
    {
        string link = Link("Roaming", _moved);
        AppPaths paths = AppPaths.CreateForRoot(Path.Combine(link, "not", "there yet"));
        string real = Path.Combine(_moved, "not", "there yet");
        Assert.Equal((real, Path.Combine(real, "captures"), Path.Combine(real, "ocr-models"), Path.Combine(real, "translation-models")),
            (paths.DataRoot, paths.CapturesRoot, paths.OcrModelsRoot, paths.TranslationModelsRoot));
        Assert.False(Directory.Exists(real));
        // The folder for saved copies keeps the name the user gave it.
        Assert.Equal(Path.Combine(link, "Pictures"), paths.WithQuickSaveRoot(Path.Combine(link, "Pictures")).QuickSaveRoot);
        // A chosen captures folder that is a link itself.
        Assert.Equal(_moved, paths.WithCapturesRoot(link).CapturesRoot);
        Assert.Equal(_moved, paths.WithAvailableCapturesRoot(link, out Exception? failure).CapturesRoot);
        Assert.Null(failure);
    }

    [Fact]
    public void ARootWithoutLinks_OrBehindOneThatLeadsNowhere_StaysAsItIs()
    {
        string plain = Path.Combine(_profile, "Data", "captures");
        AppPaths paths = AppPaths.CreateForRoot(_profile);
        Assert.Equal(plain, paths.WithCapturesRoot(plain).CapturesRoot);

        string gone = Path.Combine(_moved, "unplugged");
        Directory.CreateDirectory(gone);
        string behind = Path.Combine(Link("dangling", gone), "captures");
        Directory.Delete(gone);
        try
        {
            Assert.Equal(behind, paths.WithCapturesRoot(behind).CapturesRoot);
            // The start goes on with the default folder, as for any other folder that cannot be opened.
            Assert.Same(paths, paths.WithAvailableCapturesRoot(behind, out Exception? failure));
            Assert.NotNull(failure);
        }
        finally { Directory.CreateDirectory(gone); } // Dispose removes only a link that leads somewhere.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALinkBelowTheDataRootIsStillRefused(bool behindAJunction)
    {
        string root = behindAJunction ? Link("Roaming", _moved) : _moved;
        AppPaths paths = AppPaths.CreateForRoot(Path.Combine(root, "MyCapture"));
        paths.EnsureCreated();
        string outside = Path.Combine(_profile, "outside");
        Directory.CreateDirectory(Path.Combine(outside, "capture"));
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep");
        foreach (string name in new[] { "deleted-captures", "edit-drafts", "pins" })
            Link(Path.Combine(paths.DataRoot, name), outside);
        var queue = new CaptureQueue(paths, new QueueSettings(), NullLogger<CaptureQueue>.Instance);
        var record = new CaptureRecord();
        queue.Add(record);
        string month = Path.GetDirectoryName(queue.GetDirectory(record))!;
        Link(month, outside);

        Assert.Throws<IOException>(() => new RecoverableLibraryService(queue, paths,
            new RecoverableLibraryServiceTests.FakeTrash(Path.Combine(_profile, "trash")), NullLogger.Instance));
        await Assert.ThrowsAsync<IOException>(() => new EditDraftStore(Path.Combine(paths.DataRoot, "edit-drafts"))
            .WriteAsync(Guid.NewGuid(), 1, "image", "document", [], new Dictionary<string, byte[]>(), () => true));
        Assert.Throws<IOException>(() => new PinSessionStore(paths.PinSessionRoot, NullLogger.Instance));
        Assert.ThrowsAny<Exception>(() => queue.GetDirectory(record));
        Assert.Throws<IOException>(() => new WindowsRecycleBin().GetIdentity(Path.Combine(month, "capture")));
        Assert.Equal(["capture", "keep.txt"], Directory.EnumerateFileSystemEntries(outside).Select(Path.GetFileName).Order());
    }

    private string Link(string link, string target)
    {
        link = Path.Combine(_profile, link);
        UpdatePathsTests.CreateJunction(link, target);
        _links.Add(link);
        return link;
    }

    public void Dispose()
    {
        // The links first, and without what they lead to.
        foreach (string link in Enumerable.Reverse(_links))
            if (new DirectoryInfo(link).Exists) TestRecycleBin.DeleteDirectory(link);
        OwnedTestDirectory.Delete(_profile);
        OwnedTestDirectory.Delete(_moved);
    }
}
