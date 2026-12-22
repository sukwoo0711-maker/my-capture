using System.IO;
using System.Windows.Media.Imaging;
using MyCapture.App.Capture;
using MyCapture.App.Gallery;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Queue;
using MyCapture.Tests;
using Xunit;
using Shell = MyCapture.App.Tests.QuickAccessCardFirstTests.Shell;

namespace MyCapture.App.Tests;

/// <summary>The file a drag out of the card carries, and what the card says when the drag came too late.</summary>
public sealed class QuickAccessDragTests : KoreanCaptionTest
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AButtonReleasedBeforeTheFileWasReadyIsToldToDragAgain(bool cardAfterSave) => StaTestHost.Run(() =>
    {
        using var shell = new Shell { ShowsCardAfterSave = cardAfterSave };
        shell.Wait(shell.Select());
        shell.RunIdleTurns();
        QuickAccessWindow card = Assert.IsType<QuickAccessWindow>(shell.Card);
        BitmapSource shown = Assert.IsAssignableFrom<BitmapSource>(card.PreviewForTest.Source);
        var dragged = new List<string>();
        bool held = false;
        card.StartFileDrag = path => { dragged.Add(path); return held; };

        shell.Wait(card.DragPreviewAsync());
        // Nothing was dropped, so the line neither claims a result nor calls it a failure.
        Assert.Equal(("파일이 준비되었습니다 · 다시 끌어서 놓기", FeedbackKind.Result, true, false), card.StatusForTest);
        Assert.False(card.IsPending);
        // The saved file was copied, not decoded and encoded again: a decoded one replaces the preview.
        Assert.Same(shown, card.PreviewForTest.Source);

        held = true;
        shell.Wait(card.DragPreviewAsync());
        Assert.Equal(dragged[0], dragged[1]);
        Assert.Equal((UiText.Get("QuickAccess.Ready"), FeedbackKind.Confirmation, true, false), card.StatusForTest);

        // The program that got the file may write to it, so the next drag carries another.
        shell.Wait(card.DragPreviewAsync());
        Assert.NotEqual(dragged[1], dragged[2]);
    });

    [Fact]
    public void ADragCarriesTheSavedFileUnderItsNameAndKeepsItOnlyWhileTheCaptureIsTheSame() => StaTestHost.Run(() =>
    {
        string root = OwnedTestDirectory.Create("mycapture-card-drag-");
        try
        {
            using var shell = new Shell();
            shell.Wait(shell.Select());
            CaptureRecord record = Assert.Single(shell.Queue.Records);
            byte[] saved = File.ReadAllBytes(shell.Queue.GetFilePath(record, CaptureFileNames.Rendered));
            int renders = 0;
            QuickAccessImageActions actions = Actions(shell, root, () => { renders++; return shell.Selection.SelectedBitmap; }, () => record);

            string first = Drag(shell, actions, began: false);
            Assert.Equal(saved, File.ReadAllBytes(first));
            Assert.Equal(first, Drag(shell, actions, began: false));

            // An edit saved since, or a new name, makes the waiting file the wrong one.
            record.ContentRevision++;
            string edited = Drag(shell, actions, began: false);
            Assert.NotEqual(first, edited);
            record.Title = "Weekly report";
            string named = Drag(shell, actions, began: false);
            Assert.Equal("Weekly report.png", Path.GetFileName(named));
            Assert.Equal(saved, File.ReadAllBytes(named));

            // A file cleaned up meanwhile is made again.
            File.Delete(named);
            Assert.Equal(saved, File.ReadAllBytes(Drag(shell, actions, began: true)));
            Assert.Equal(0, renders);
        }
        finally { OwnedTestDirectory.Delete(root); }
    });

    [Fact]
    public void AnImageOpenInTheEditorIsStillDrawnForEveryDrag() => StaTestHost.Run(() =>
    {
        string root = OwnedTestDirectory.Create("mycapture-card-drag-");
        try
        {
            using var shell = new Shell();
            shell.Wait(shell.Select());
            int renders = 0;
            QuickAccessImageActions actions = Actions(shell, root, () => { renders++; return shell.Selection.SelectedBitmap; }, () => null);
            string first = Drag(shell, actions, began: false);
            Assert.NotEqual(first, Drag(shell, actions, began: true));
            Assert.Equal(2, renders);
        }
        finally { OwnedTestDirectory.Delete(root); }
    });

    private static QuickAccessImageActions Actions(Shell shell, string root, Func<BitmapSource> render, Func<CaptureRecord?> saved) =>
        new(() => Task.FromResult(render()), _ => Task.FromResult(true), _ => { }, _ => Task.FromResult(true),
            exportService: new GalleryDragExportService(shell.Queue, root), savedCapture: saved);

    private static string Drag(Shell shell, QuickAccessImageActions actions, bool began)
    {
        string? path = null;
        Assert.Equal(began, shell.Wait(actions.DragAsync(made => { path = made; return began; })));
        return Assert.IsType<string>(path);
    }
}
