using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Gallery;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using Xunit;
using ComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace MyCapture.App.Tests;

/// <summary>
/// A drag starts before its files exist, and the files a target took outlive the drop. The targets here
/// ask through COM, as File Explorer, browsers and messengers do.
/// </summary>
public sealed class GalleryDragDeliveryTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void FilesATargetTookStayForTheCleanup_WhateverTheCaptureIsCalledOrFiledUnder(bool titled, bool inFolder) =>
        WithLibrary((queue, staging) =>
        {
            CaptureRecord record = Add(queue, titled ? "Decision" : null);
            if (inFolder)
            {
                CaptureFolder folder = queue.CreateFolderAsync("Review").GetAwaiter().GetResult();
                queue.MoveCapturesAsync([record.Id], folder.Id).GetAwaiter().GetResult();
            }
            byte[] expected = File.ReadAllBytes(queue.GetFilePath(record, CaptureFileNames.Rendered));
            var service = new GalleryDragExportService(queue, staging);
            GalleryDragExportService.PreparedDrag drag = service.BeginBatch([record]);

            string path = Assert.Single(ReadDropFiles(Offer(drag)));
            Assert.False(queue.Remove(record.Id));
            drag.Dispose();

            // A browser or messenger opens the file only now, after the drop has returned.
            Assert.Equal(expected, File.ReadAllBytes(path));
            service.CleanupExpiredBestEffort(DateTimeOffset.UtcNow.AddDays(-2));
            Assert.True(File.Exists(path));
            string entry = Assert.Single(Directory.EnumerateFileSystemEntries(staging));
            if (Directory.Exists(entry)) Directory.SetLastWriteTimeUtc(entry, DateTime.UtcNow.AddDays(-3));
            else File.SetLastWriteTimeUtc(entry, DateTime.UtcNow.AddDays(-3));
            service.CleanupExpiredBestEffort(DateTimeOffset.UtcNow.AddDays(-2));
            Assert.Empty(Directory.EnumerateFileSystemEntries(staging));
            Assert.True(queue.Remove(record.Id));
        });

    [Theory]
    [InlineData(null)]
    [InlineData("Decision")]
    public void OnlyTheRequestForTheFilesWaitsForTheCopy(string? title) => WithLibrary((queue, staging) =>
    {
        CaptureRecord record = Add(queue, title);
        using var written = new ManualResetEventSlim();
        var service = new GalleryDragExportService(queue, staging) { StagedFileForTest = _ => written.Wait() };
        var payload = new GalleryFolderDragPayload(Guid.NewGuid(), [record.Id], null);

        GalleryDragExportService.PreparedDrag drag = service.BeginBatch([record]);
        DataObject data = GalleryDragExportService.DeferFiles(GalleryWindow.CreateCaptureDragData([], payload), drag);
        Assert.False(Directory.Exists(staging)); // The drag exists; nothing has been written for it.
        _ = drag.StartCopying();
        // Lets a request that wrongly waits end, so that the assertion below reports it.
        using var timeout = new Timer(_ => written.Set(), null, 20_000, Timeout.Infinite);

        Assert.True(data.GetDataPresent(DataFormats.FileDrop));
        Assert.Contains(DataFormats.FileDrop, data.GetFormats());
        Assert.Same(payload, data.GetData(GalleryFolderDragPayload.Format, false));
        FORMATETC files = FileDropFormat();
        Assert.Equal(0, ((ComDataObject)data).QueryGetData(ref files));
        Assert.Equal((int)DragDropEffects.Copy, ReadPreferredEffect(data));
        Assert.False(written.IsSet);

        using var finish = new Timer(_ => written.Set(), null, 200, Timeout.Infinite);
        string path = Assert.Single(ReadDropFiles(data));
        Assert.True(written.IsSet);
        Assert.Equal(200, new FileInfo(path).Length);
        Assert.Equal([path], Assert.IsType<string[]>(data.GetData(DataFormats.FileDrop))); // Asked again: same files.
        drag.Dispose();
    });

    [Theory]
    [InlineData(null)]
    [InlineData("Decision")]
    public void ADragNobodyTook_LeavesNoFileAndNoProtection(string? title) => WithLibrary((queue, staging) =>
    {
        CaptureRecord first = Add(queue, title), second = Add(queue, title);
        var service = new GalleryDragExportService(queue, staging);

        GalleryDragExportService.PreparedDrag inside = service.BeginBatch([first, second]);
        inside.CloseAsync().GetAwaiter().GetResult();
        Assert.False(Directory.Exists(staging)); // Moved between folders: no copy was ever made.

        GalleryDragExportService.PreparedDrag cancelled = service.BeginBatch([first, second]);
        cancelled.StartCopying().GetAwaiter().GetResult();
        Assert.Equal(2, cancelled.Paths.Count);
        cancelled.CloseAsync().GetAwaiter().GetResult();
        Assert.Empty(Directory.EnumerateFileSystemEntries(staging));
        Assert.Null(cancelled.Failure);
        Assert.True(queue.Remove(first.Id));
        Assert.True(queue.Remove(second.Id));
    });

    [Theory]
    [InlineData(null)]
    [InlineData("Decision")]
    public void FilesReadInPassing_GoWhenNothingIsDropped(string? title) => WithLibrary((queue, staging) =>
    {
        CaptureRecord record = Add(queue, title);
        var service = new GalleryDragExportService(queue, staging);
        GalleryDragExportService.PreparedDrag drag = service.BeginBatch([record]);
        DataObject data = Offer(drag);
        Assert.True(File.Exists(Assert.Single(ReadDropFiles(data)))); // A browser asks as soon as the pointer enters it.

        drag.MarkUnused(); // Then the user presses Esc.
        drag.CloseAsync().GetAwaiter().GetResult();

        Assert.Empty(Directory.EnumerateFileSystemEntries(staging));
        Assert.ThrowsAny<Exception>(() => ReadDropFiles(data)); // A late request gets nothing, not the path of a removed file.
        Assert.Empty(Directory.EnumerateFileSystemEntries(staging));
        Assert.Null(drag.Failure);
        Assert.True(queue.Remove(record.Id));
    });

    [Fact]
    public void ATargetThatTakesTheDropFirst_GetsTheFilesAfterwards() => WithLibrary((queue, staging) =>
    {
        CaptureRecord record = Add(queue, "Decision");
        var service = new GalleryDragExportService(queue, staging);
        GalleryDragExportService.PreparedDrag drag = service.BeginBatch([record]);
        DataObject data = Offer(drag);

        drag.MarkPublished(); // The drop was accepted, but nobody has asked for the files yet.
        drag.CloseAsync().GetAwaiter().GetResult();

        Assert.True(queue.Remove(record.Id));
        string path = Assert.Single(ReadDropFiles(data));
        Assert.Equal("Decision.png", Path.GetFileName(path));
        Assert.Equal(200, new FileInfo(path).Length);
    });

    [Theory]
    [InlineData(null)]
    [InlineData("Decision")]
    public void ACopyThatFails_RefusesTheRequestAndKeepsTheReason(string? title) => WithLibrary((queue, staging) =>
    {
        CaptureRecord record = Add(queue, title);
        TestRecycleBin.DeleteFile(queue.GetFilePath(record, CaptureFileNames.Rendered));
        var service = new GalleryDragExportService(queue, staging);
        GalleryDragExportService.PreparedDrag drag = service.BeginBatch([record]);

        Assert.ThrowsAny<Exception>(() => ReadDropFiles(Offer(drag)));
        Assert.IsAssignableFrom<IOException>(drag.Failure);
        drag.CloseAsync().GetAwaiter().GetResult();
        Assert.True(!Directory.Exists(staging) || !Directory.EnumerateFileSystemEntries(staging).Any());
        Assert.True(queue.Remove(record.Id));
    });

    [Theory]
    [InlineData(null)]
    [InlineData("Decision")]
    public void ACaptureChangedDuringTheDrag_IsNotHandedOver(string? title) => WithLibrary((queue, staging) =>
    {
        CaptureRecord record = Add(queue, title);
        var service = new GalleryDragExportService(queue, staging);
        GalleryDragExportService.PreparedDrag drag = service.BeginBatch([record]);
        drag.StartCopying().GetAwaiter().GetResult();
        record.ContentRevision++;

        Assert.ThrowsAny<Exception>(() => ReadDropFiles(Offer(drag)));
        Assert.IsType<InvalidOperationException>(drag.Failure);
        drag.CloseAsync().GetAwaiter().GetResult();
        Assert.Empty(Directory.EnumerateFileSystemEntries(staging));
    });

    private static void WithLibrary(Action<CaptureQueue, string> body)
    {
        string root = OwnedTestDirectory.Create("MyCapture-drag-delivery-");
        try
        {
            var queue = new CaptureQueue(AppPaths.CreateForRoot(root), new QueueSettings(), NullLogger<CaptureQueue>.Instance);
            StaTestHost.Run(() => body(queue, Path.Combine(root, "staging")));
        }
        finally { OwnedTestDirectory.Delete(root); }
    }

    private static CaptureRecord Add(CaptureQueue queue, string? title)
    {
        var record = new CaptureRecord { Id = Guid.NewGuid(), Title = title ?? string.Empty, CreatedAt = DateTimeOffset.Now };
        queue.Add(record);
        Directory.CreateDirectory(queue.GetDirectory(record));
        byte[] bytes = new byte[200];
        Random.Shared.NextBytes(bytes);
        File.WriteAllBytes(queue.GetFilePath(record, CaptureFileNames.Rendered), bytes);
        return record;
    }

    private static DataObject Offer(GalleryDragExportService.PreparedDrag drag) =>
        GalleryDragExportService.DeferFiles(GalleryDragExportService.CreateFileDropData([]), drag);

    private static FORMATETC FileDropFormat() => new()
    { cfFormat = 15 /* CF_HDROP */, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_HGLOBAL };

    private static string[] ReadDropFiles(DataObject data)
    {
        FORMATETC format = FileDropFormat();
        ((ComDataObject)data).GetData(ref format, out STGMEDIUM medium);
        try
        {
            uint count = DragQueryFileW(medium.unionmember, uint.MaxValue, null, 0);
            return Enumerable.Range(0, (int)count).Select(index =>
            {
                var name = new StringBuilder((int)DragQueryFileW(medium.unionmember, (uint)index, null, 0) + 1);
                _ = DragQueryFileW(medium.unionmember, (uint)index, name, (uint)name.Capacity);
                return name.ToString();
            }).ToArray();
        }
        finally { ReleaseStgMedium(ref medium); }
    }

    private static int ReadPreferredEffect(DataObject data)
    {
        FORMATETC format = FileDropFormat();
        format.cfFormat = (short)DataFormats.GetDataFormat(GalleryDragExportService.PreferredDropEffectFormat).Id;
        ((ComDataObject)data).GetData(ref format, out STGMEDIUM medium);
        try
        {
            IntPtr value = GlobalLock(medium.unionmember);
            try { return Marshal.ReadInt32(value); }
            finally { _ = GlobalUnlock(medium.unionmember); }
        }
        finally { ReleaseStgMedium(ref medium); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint DragQueryFileW(IntPtr drop, uint index, StringBuilder? name, uint length);
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr memory);
}

/// <summary>Batches as their earlier tests ask for them: with the copies already written.</summary>
internal static class GalleryDragTestSupport
{
    internal static async Task<GalleryDragExportService.PreparedDrag> PrepareBatchAsync(
        this GalleryDragExportService service, IReadOnlyList<CaptureRecord> records, CancellationToken cancellationToken)
    {
        GalleryDragExportService.PreparedDrag drag = service.BeginBatch(records);
        Task? closing = null;
        try
        {
            using CancellationTokenRegistration end = cancellationToken.Register(() => closing = drag.CloseAsync());
            _ = await drag.StartCopying();
            cancellationToken.ThrowIfCancellationRequested();
            return drag;
        }
        catch
        {
            await (closing ?? drag.CloseAsync());
            throw;
        }
    }
}
