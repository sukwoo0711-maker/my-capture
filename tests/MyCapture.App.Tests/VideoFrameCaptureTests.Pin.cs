using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.App.Pinning;
using MyCapture.App.Recording;
using MyCapture.App.Themes;
using MyCapture.Core.Capture;
using MyCapture.Core.Localization;
using MyCapture.Core.Queue;
using MyCapture.Platform.Imaging;
using Xunit;

namespace MyCapture.App.Tests;

public sealed partial class VideoFrameCaptureTests
{
    /// <summary>
    /// A saved frame goes from the video straight onto the screen: the picture the library keeps, linked to its
    /// item there, without closing the editor or finding the card first.
    /// </summary>
    [Fact]
    public Task ASavedFrameIsPinnedFromEitherVideoWindow() => Run(nameof(ASavedFrameIsPinnedFromEitherVideoWindow), () =>
    {
        using var fixture = new Fixture();
        Task written = Task.CompletedTask;
        BitmapSource shown = Solid(32, 18, Colors.SteelBlue);
        var service = new VideoFrameCaptureService(fixture.Queue, Store,
            (_, _) => Task.FromResult(new VideoFrameCapturePixels(shown, 10)));
        var pins = new List<(BitmapSource Image, CaptureProvenance Provenance, PinCaptureLink Link)>();
        GalleryVideoPlayerWindow player = fixture.Player(service);
        VideoEditorWindow editor = fixture.Editor(service);
        try
        {
            Button playerPin = Field<Button>(player, "_pinFrameButton"), editorPin = Field<Button>(editor, "_pinSavedFrameButton");
            Assert.NotNull(Wait(editor.SaveCurrentFrameAsync()));
            Assert.Equal(Visibility.Collapsed, editorPin.Visibility); // There are no pins to open here.
            service.PinImage = (image, provenance, link) => pins.Add((image, provenance, link));

            CaptureRecord first = Wait(player.SaveCurrentFrameAsync())!;
            CaptureRecord second = Wait(editor.SaveCurrentFrameAsync())!;
            foreach ((Button button, CaptureRecord saved) in new[] { (playerPin, first), (editorPin, second) })
            {
                Assert.Equal(Visibility.Visible, button.Visibility);
                Assert.Equal("핀으로 띄우기", button.Content);
                pins.Clear();
                Click(button, () => pins.Count == 1);
                Assert.Equal(new PinCaptureLink(saved.Id, saved.ContentRevision), pins[0].Link);
                Assert.Equal(CaptureProvenance.FromRecord(saved), pins[0].Provenance);
                Assert.True(pins[0].Image.IsFrozen);
                Assert.Equal(Pixels(shown), Pixels(pins[0].Image));
            }

            // The saved picture has been removed since: the line says so and nothing is pinned.
            pins.Clear();
            foreach (CaptureRecord saved in new[] { first, second })
                File.Move(fixture.Queue.GetFilePath(saved, CaptureFileNames.Rendered), fixture.Queue.GetFilePath(saved, CaptureFileNames.Rendered) + ".gone");
            string failed = UiText.Get("Gallery.FloatFailed");
            Click(playerPin, () => KoreanWordWrap.Strip(Field<TextBlock>(player, "_status").Text) == failed);
            Click(editorPin, () => Field<TextBlock>(editor, "_statusLabel").Text == failed);
            Assert.Empty(pins);

            // The next frame starts without the last one's buttons.
            var hold = new TaskCompletionSource();
            written = hold.Task;
            Task<CaptureRecord?> next = editor.SaveCurrentFrameAsync();
            Assert.Equal(Visibility.Collapsed, editorPin.Visibility);
            hold.SetResult();
            Assert.NotNull(Wait(next));
            Assert.Equal(Visibility.Visible, editorPin.Visibility);
        }
        finally { player.Close(); editor.Close(); }

        async Task<CaptureRecord> Store(CaptureRecord record, BitmapSource bitmap)
        {
            await written;
            if (string.IsNullOrEmpty(record.RelativeDirectory))
                record.RelativeDirectory = CaptureQueue.BuildRelativeDirectory(record.Id, record.CreatedAt);
            Directory.CreateDirectory(fixture.Queue.GetDirectory(record));
            File.WriteAllBytes(fixture.Queue.GetFilePath(record, CaptureFileNames.Rendered), ImageCodec.EncodePng(bitmap));
            fixture.Queue.Add(record);
            return record;
        }

        static void Click(Button button, Func<bool> done)
        {
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Wait(Settled());

            async Task Settled()
            {
                while (!done() || !button.IsEnabled) await Task.Delay(10);
            }
        }
    });
}
