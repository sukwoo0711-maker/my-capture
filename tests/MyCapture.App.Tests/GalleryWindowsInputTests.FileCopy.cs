using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MyCapture.App.Gallery;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Queue;
using MyCapture.Tests;
using Xunit;

namespace MyCapture.App.Tests;

public sealed partial class GalleryWindowsInputTests
{
    /// <summary>
    /// Ctrl+C and the menu copy a recording as a file with a name of its own, every selected one together; the
    /// library's own file is never what is handed out. Neither did anything for a recording before.
    /// </summary>
    [Fact]
    public Task CopyingRecordingsPutsTheirFilesOnTheClipboard() =>
        Run(nameof(CopyingRecordingsPutsTheirFilesOnTheClipboard), fixture =>
        {
            using var language = UiText.UseLanguage("ko-KR");
            (GalleryItemViewModel video, GalleryItemViewModel edited) = AddRecordings(fixture);
            Dictionary<Guid, ListBoxItem> cards = fixture.AttachCards([video, edited]);

            fixture.Model.Select(video.Id);
            long writes = RecordingClipboard.WriteCount;
            Assert.True(fixture.Key("OnLibraryItemsKeyDown", cards[video.Id], Key.C, ModifierKeys.Control).Handled);
            WaitUntil(fixture, () => ActionStatus(fixture) == "파일 1개 복사됨");
            Assert.Equal(writes + 1, RecordingClipboard.WriteCount);
            string one = Assert.Single(CopiedFiles());
            Assert.Matches(@"^MyCapture_\d{8}_\d{6}(-\d+)?\.mp4$", Path.GetFileName(one));
            Assert.Equal("recorded", File.ReadAllText(one));

            fixture.Model.Select(edited.Id, control: true);
            ContextMenu menu = fixture.Window.TileMenu;
            menu.PlacementTarget = cards[edited.Id];
            fixture.Window.PrepareTileMenu(menu, edited);
            menu.Measure(new Size(300, double.PositiveInfinity));
            menu.Arrange(new Rect(menu.DesiredSize));
            menu.UpdateLayout();
            fixture.Drain();
            MenuItem copy = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Tag, "CopyFile"));
            Assert.Equal(Visibility.Visible, copy.Visibility);
            Assert.Equal(Visibility.Collapsed, menu.Items.OfType<MenuItem>().Single(item => Equals(item.Tag, "Copy")).Visibility);
            copy.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            WaitUntil(fixture, () => ActionStatus(fixture) == "파일 2개 복사됨");
            // The file is the one a drag gives: the edited render when there is one.
            Assert.Equal(["edited", "recorded"], CopiedFiles().Select(File.ReadAllText).Order());
            Assert.All(CopiedFiles(), path => Assert.False(
                path.StartsWith(Path.GetDirectoryName(fixture.Queue.GetFilePath(video.Record, CaptureFileNames.VideoSource))!, StringComparison.OrdinalIgnoreCase)));
        });

    /// <summary>A repeated key asks for the copy under way; a copy of something else takes its place.</summary>
    [Fact]
    public Task TheNewestCopyOfFilesWinsAndARepeatedOneIsNotMadeTwice() =>
        Run(nameof(TheNewestCopyOfFilesWinsAndARepeatedOneIsNotMadeTwice), fixture =>
        {
            using var language = UiText.UseLanguage("ko-KR");
            (GalleryItemViewModel video, GalleryItemViewModel edited) = AddRecordings(fixture);
            fixture.AttachCards([video, edited]);
            long writes = RecordingClipboard.WriteCount;

            Task first = CopyFiles(fixture, video);
            Assert.True(CopyFiles(fixture, video).IsCompleted, "The same files were asked for twice.");
            WaitUntil(fixture, () => first.IsCompleted);
            Assert.Equal(writes + 1, RecordingClipboard.WriteCount);

            Task older = CopyFiles(fixture, video), newer = CopyFiles(fixture, edited);
            WaitUntil(fixture, () => older.IsCompleted && newer.IsCompleted);
            Assert.Equal(writes + 2, RecordingClipboard.WriteCount);
            Assert.Equal("edited", File.ReadAllText(Assert.Single(CopiedFiles())));
            Assert.Equal("파일 1개 복사됨", ActionStatus(fixture));

            // A recording whose file is gone says so, and what was copied before stays.
            File.Move(fixture.Queue.GetFilePath(video.Record, CaptureFileNames.VideoSource),
                fixture.Queue.GetFilePath(video.Record, CaptureFileNames.VideoSource) + ".gone");
            Task missing = CopyFiles(fixture, video);
            WaitUntil(fixture, () => missing.IsCompleted);
            Assert.Equal("파일을 복사하지 못했습니다. 다시 시도하십시오.", ActionStatus(fixture));
            Assert.Equal(writes + 2, RecordingClipboard.WriteCount);
        });

    /// <summary>The fixture's recording as it was made, and a second one with an edited render.</summary>
    private static (GalleryItemViewModel Video, GalleryItemViewModel Edited) AddRecordings(Fixture fixture)
    {
        var edited = new CaptureRecord
        {
            MediaKind = CaptureMediaKind.Video, CreatedAt = DateTimeOffset.Now.AddDays(-1).AddMinutes(-5),
            RelativeDirectory = Guid.NewGuid().ToString("N"),
        };
        fixture.Queue.Add(edited);
        Write(fixture.Video, CaptureFileNames.VideoSource, "recorded");
        Write(edited, CaptureFileNames.VideoSource, "recorded");
        Write(edited, CaptureFileNames.VideoRendered, "edited");
        fixture.Model.Refresh();
        return (fixture.Model.FindTile(fixture.Video.Id)!, fixture.Model.FindTile(edited.Id)!);

        void Write(CaptureRecord record, string name, string content)
        {
            string path = fixture.Queue.GetFilePath(record, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
    }

    private static Task CopyFiles(Fixture fixture, GalleryItemViewModel tile) =>
        (Task)typeof(GalleryWindow).GetMethod("CopyFilesAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(fixture.Window, [tile, null])!;

    private static string[] CopiedFiles() => (string[])RecordingClipboard.LastWrite!.Formats[DataFormats.FileDrop]!;

    private static string ActionStatus(Fixture fixture) =>
        KoreanWordWrap.Strip(((TextBlock)fixture.Window.FindName("LibraryActionStatus")).Text);

    private static void WaitUntil(Fixture fixture, Func<bool> done)
    {
        DateTime until = DateTime.UtcNow.AddSeconds(15);
        while (!done() && DateTime.UtcNow < until) fixture.Drain();
        Assert.True(done(), $"The copy did not finish; the status line reads \"{ActionStatus(fixture)}\".");
    }
}
