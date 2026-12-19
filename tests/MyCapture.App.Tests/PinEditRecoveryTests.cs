using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.App.Pinning;
using MyCapture.Core.Annotations;
using MyCapture.Core.Localization;
using MyCapture.Core.Primitives;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Imaging;
using Xunit;
using static MyCapture.App.Tests.PinHistoryTestSupport;

namespace MyCapture.App.Tests;

public sealed class PinEditRecoveryTests
{
    [Theory]
    [InlineData("ko-KR", "새 핀으로 열기")]
    [InlineData("en-US", "Open as new pin")]
    public void SavedEditOpensOnlyWithExplicitAction(string language, string label) => StaTestHost.Run(() =>
    {
        using var culture = UiText.UseLanguage(language);
        var prompt = App.CreateSavedPinPrompt();
        try
        {
            var scroll = Assert.IsType<ScrollViewer>(prompt.Content);
            var panel = Assert.IsType<StackPanel>(scroll.Content);
            var actions = panel.Children.OfType<Panel>().Last();
            var buttons = actions.Children.OfType<Button>().ToArray();
            Assert.Equal(MessageBoxResult.Cancel, prompt.Result);
            var close = Assert.Single(buttons, button => button.IsCancel);
            Assert.True(close.IsDefault);
            Assert.Equal(UiText.Get("Dialog.Close"), close.Content);
            var open = Assert.Single(buttons, button => !button.IsCancel);
            Assert.False(open.IsDefault);
            Assert.Equal(label, open.Content);
            open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(MessageBoxResult.OK, prompt.Result);
        }
        finally { if (prompt.Result != MessageBoxResult.OK) prompt.Close(); }
    });

    [Theory]
    [InlineData("layers.json")]
    [InlineData("asset-01.png")]
    public void UnreadableLayerFilesKeepThePinsCompletePictureAndLeaveTheOldRecordAlone(string unavailable) =>
        StaTestHost.Run(() =>
        {
            string root = TestRecycleBin.CreateTempSubdirectory("mycapture-pin-recovery-").FullName;
            try
            {
                var settings = new AppSettings();
                AppPaths paths = AppPaths.CreateForRoot(root);
                var queue = new CaptureQueue(paths, settings.Queue, NullLogger<CaptureQueue>.Instance);
                var persistence = new CapturePersistenceService(queue, paths, () => settings.Queue,
                    NullLogger<CapturePersistenceService>.Instance);
                var commit = new CaptureCommitService(persistence, () => settings, () => paths,
                    NullLogger<CaptureCommitService>.Instance, (_, _) => Task.FromResult(true));
                var loader = new GalleryReeditLoader(queue, NullLogger<GalleryReeditLoader>.Instance);
                var original = EditorKeysTests.Solid(64, 48, 0x20);
                var record = persistence.PersistOriginal(original, 1, "", "");
                var document = AnnotationDocument.CreateFor(64, 48);
                document.Add(new ImageAnnotation
                {
                    AssetFileName = "inserted", SourceWidth = 12, SourceHeight = 12,
                    Rect = new RectD(4, 4, 12, 12),
                });
                var assets = new Dictionary<string, BitmapSource> { ["inserted"] = EditorKeysTests.Solid(12, 12, 0xAA) };
                var picture = CaptureCommitService.Flatten(original, document, assets);
                persistence.Finalize(record, picture, document, assets);
                var pin = PinContent.FromImage(picture) with { CaptureLink = PinCaptureLink.From(record) };
                long revision = record.ContentRevision;
                byte[] rendered = File.ReadAllBytes(queue.GetFilePath(record, CaptureFileNames.Rendered));

                PinImageEdit edit;
                using (File.Open(queue.GetFilePath(record, unavailable), FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    var partial = Assert.IsType<GalleryReeditContext>(loader.TryLoad(record, out _));
                    Assert.True(partial.IsPartialRecovery);
                    Assert.Empty(partial.Document.Items);
                    edit = Await(PinImageEdit.OpenAsync(pin, queue, commit, persistence, loader));
                }
                using (edit)
                {
                    Assert.Null(edit.Record);
                    Assert.Null(edit.Context);
                    Assert.False(commit.IsRecordBusy(record.Id));
                    Assert.Single(queue.Records);
                    var bounds = new RectD(0, 0, 64, 48);
                    var result = new AnnotationEditingResult(new FrozenFrame(picture, bounds, null, 0),
                        bounds, picture, AnnotationDocument.CreateFor(64, 48), EditorCommitAction.Done,
                        new Dictionary<string, BitmapSource>(), new Dictionary<string, string>());
                    Assert.True(Await(edit.CommitAsync(result)));
                    Assert.NotEqual(record.Id, edit.Record!.Id);
                    Assert.Equal(2, queue.Count);
                    EqualPixels(picture, ImageCodec.TryLoad(queue.GetFilePath(edit.Record, CaptureFileNames.Original))!);
                    Assert.Equal(revision, record.ContentRevision);
                    Assert.Equal(rendered, File.ReadAllBytes(queue.GetFilePath(record, CaptureFileNames.Rendered)));
                    Assert.Single(loader.TryLoad(record, out _)!.Document.Items);
                }
            }
            finally { TestRecycleBin.DeleteDirectory(root, recursive: true); }
        });
}
