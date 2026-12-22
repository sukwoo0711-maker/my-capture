using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.App.Recording;
using MyCapture.Core.Localization;
using MyCapture.Core.Recording;
using MyCapture.Platform.Recording;
using MyCapture.Tests;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// The export dialog's copy: the file these settings make goes to the clipboard without anyone choosing a
/// place for it, and one that has been made already is not made again.
/// </summary>
public sealed class ExportFileCopyTests
{
    [Fact]
    public async Task FilesAreCopiedTogetherAndNeverMoved()
    {
        string folder = OwnedTestDirectory.Create("file-copy-");
        try
        {
            string first = Path.Combine(folder, "first.mp4"), second = Path.Combine(folder, "second.gif");
            File.WriteAllText(first, "1");
            long writes = RecordingClipboard.WriteCount;
            Assert.False(await ClipboardImageService.CopyFilesAsync([first, second]), "One of the files does not exist.");
            Assert.False(await ClipboardImageService.CopyFilesAsync([]));
            Assert.Equal(writes, RecordingClipboard.WriteCount);

            File.WriteAllText(second, "2");
            Assert.True(await ClipboardImageService.CopyFilesAsync([first, second]));
            RecordingClipboard.ClipboardWrite write = RecordingClipboard.LastWrite!;
            Assert.True(write.Copy, "The files must stay on the clipboard after the app has closed.");
            Assert.Equal([first, second], (string[])write.Formats[DataFormats.FileDrop]!);
            Assert.Equal(BitConverter.GetBytes((int)DragDropEffects.Copy),
                (byte[])write.Formats[GalleryDragExportService.PreferredDropEffectFormat]!);
        }
        finally { OwnedTestDirectory.Delete(folder); }
    }

    [Theory]
    [InlineData(false, ".mp4")]
    [InlineData(true, ".gif")]
    public void CopyingMakesTheFileOnceWithoutAskingWhere(bool gif, string extension) => WithFolder(folder =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        RecordingResult recording = Record(folder);
        string copies = Path.Combine(folder, "copies");
        VideoExportDialog dialog = Dialog(recording, gif);
        try
        {
            dialog.CopyFolderForTest = copies;
            dialog.DestinationChooserForTest = () => throw new InvalidOperationException("A copy asks for no destination.");
            long writes = RecordingClipboard.WriteCount;
            Finish(dialog.CopyAsync());

            string file = Assert.Single(Directory.GetFiles(copies));
            Assert.Matches(@"^MyCapture_\d{8}_\d{6}\" + extension + "$", Path.GetFileName(file));
            Assert.Equal(writes + 1, RecordingClipboard.WriteCount);
            Assert.Equal([file], (string[])RecordingClipboard.LastWrite!.Formats[DataFormats.FileDrop]!);
            Assert.Equal($"복사됨 · {Path.GetFileName(file)} · {VideoExportDialog.FormatSize(new FileInfo(file).Length)}", dialog.StatusText);
            Assert.True(HandedOutFile.IsOwn(File.GetAttributes(file)), "The cleanup must know the copy as the app's own.");
            DateTime made = File.GetLastWriteTimeUtc(file);

            // With nothing changed the same file is copied again; another setting makes another file.
            Finish(dialog.CopyAsync());
            Assert.Equal(writes + 2, RecordingClipboard.WriteCount);
            Assert.Equal([file], Directory.GetFiles(copies));
            Assert.Equal(made, File.GetLastWriteTimeUtc(file));

            if (gif) dialog.QualityIndex = 2; else dialog.SizePresetIndex = 1;
            Finish(dialog.CopyAsync());
            Assert.Equal(2, Directory.GetFiles(copies).Length);
            Assert.NotEqual(file, Assert.Single((string[])RecordingClipboard.LastWrite!.Formats[DataFormats.FileDrop]!));
        }
        finally { dialog.Close(); }
    });

    [Fact]
    public void AfterExportingTheExportedFileIsTheOneCopied() => WithFolder(folder =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        RecordingResult recording = Record(folder);
        string destination = Path.Combine(folder, "shared.mp4"), copies = Path.Combine(folder, "copies");
        VideoExportDialog dialog = Dialog(recording, gif: false);
        try
        {
            dialog.CopyFolderForTest = copies;
            dialog.DestinationChooserForTest = () => destination;
            Finish(dialog.ExportAsync());
            Assert.Equal("저장됨 · shared.mp4", dialog.StatusText);
            Assert.False(HandedOutFile.IsOwn(File.GetAttributes(destination)), "The user's own file stays an ordinary one.");

            Finish(dialog.CopyAsync());
            Assert.Equal([destination], (string[])RecordingClipboard.LastWrite!.Formats[DataFormats.FileDrop]!);
            Assert.False(Directory.Exists(copies));

            // Someone removed it: the copy is made anew instead of naming a file that is gone.
            File.Move(destination, destination + ".gone");
            Finish(dialog.CopyAsync());
            Assert.Equal(Directory.GetFiles(copies), (string[])RecordingClipboard.LastWrite!.Formats[DataFormats.FileDrop]!);
        }
        finally { dialog.Close(); }
    });

    [Fact]
    public void ACopiedExportGetsANameOfItsOwnAndOldOnesAreRemoved() => WithFolder(folder =>
    {
        string root = Path.Combine(folder, "DragExports");
        var now = new DateTimeOffset(2026, 12, 22, 14, 30, 5, TimeSpan.FromHours(9));
        string first = GalleryExportFiles.Reserve(root, ".gif", now);
        Assert.Equal(Path.Combine(root, "MyCapture_20261222_143005.gif"), first);
        File.WriteAllText(first, "new");
        File.SetLastWriteTimeUtc(first, now.UtcDateTime);
        Assert.Equal("MyCapture_20261222_143005-02.gif", Path.GetFileName(GalleryExportFiles.Reserve(root, ".gif", now)));

        foreach (string name in new[] { "MyCapture_a.gif", "MyCapture_b.mp4", "MyCapture_c.png", ".export-d.gif", "MyCapture_e.txt", "notes.gif" })
        {
            File.WriteAllText(Path.Combine(root, name), "old");
            HandedOutFile.MarkOwn(Path.Combine(root, name));
            File.SetLastWriteTimeUtc(Path.Combine(root, name), now.UtcDateTime.AddDays(-3));
        }

        Assert.Equal("MyCapture_20261222_143005.mp4", Path.GetFileName(GalleryExportFiles.Reserve(root, ".mp4", now)));
        Assert.Equal(["MyCapture_20261222_143005.gif", "MyCapture_e.txt", "notes.gif"],
            Directory.GetFiles(root).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    });

    private static RecordingResult Record(string folder)
    {
        string path = Path.Combine(folder, "recording.mp4");
        FrameIndexClip.Encode(path, 320, 180, 30, FrameIndexClip.Constant(30, 45), recording: true);
        return new RecordingResult(path, 1_500, 30, 45, 320, 180);
    }

    private static VideoExportDialog Dialog(RecordingResult recording, bool gif) =>
        new(recording, VideoEditDocument.CreateFor(recording.Width, recording.Height, recording.DurationMs), NullLoggerFactory.Instance, gif)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10_000,
            Top = -10_000,
            ShowActivated = false,
            ShowInTaskbar = false,
        };

    private static void WithFolder(Action<string> body) => StaTestHost.Run(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        string folder = OwnedTestDirectory.Create("export-file-copy-");
        try { body(folder); }
        finally { OwnedTestDirectory.Delete(folder); }
    });

    private static void Finish(Task task)
    {
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        var timeout = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromSeconds(20) };
        timeout.Tick += (_, _) => frame.Continue = false;
        timeout.Start();
        Dispatcher.PushFrame(frame);
        timeout.Stop();
        Assert.True(task.IsCompleted, "The copy did not finish in time.");
        task.GetAwaiter().GetResult();
    }
}
