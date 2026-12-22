using System.IO;
using System.Reflection;
using System.Windows.Threading;
using MyCapture.App.Capture;
using MyCapture.Core.Capture;
using MyCapture.Core.Queue;
using MyCapture.Platform.Imaging;
using Xunit;
using Shell = MyCapture.App.Tests.QuickAccessCardFirstTests.Shell;

namespace MyCapture.App.Tests;

/// <summary>
/// A page that is read while its capture is being saved is part of the first save, card and all; the image
/// files take it once no capture, recording or save is running.
/// </summary>
public sealed class LateSourceImageTests
{
    private const string Page = "https://example.com/spec";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheCaptureHandlerSavesThePageAtOnceAndLinksTheImagesWhenQuiet(bool overAnEditor) => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        var read = new TaskCompletionSource<CaptureSelectionSource>(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.Persistence.OriginalStageCompleted = (_, stage, _) =>
        {
            if (stage == "rendered") read.TrySetResult(new CaptureSelectionSource("Specification", Page, CaptureSourceDetails.Empty));
        };
        int indexWrites = 0;
        shell.Queue.BeforePublicationWriteForTest = (path, _) => { if (path == shell.Paths.IndexFile) Interlocked.Increment(ref indexWrites); };
        var selection = new CaptureSelectionCompletedEventArgs(shell.Frame, shell.Region, shell.Selection.SelectedBitmap,
            shell.Selection.SourceTitle, recordForRepeat: false) { PendingSource = read.Task };

        shell.Wait(overAnEditor ? shell.SelectSeparate(selection) : shell.Select(selection));
        shell.Wait(shell.SourceBackfill);
        CaptureRecord record = Assert.Single(shell.Queue.Records);
        Assert.Equal(Page, record.SourcePageUrl);
        Assert.Equal(1, indexWrites);
        string rendered = shell.Queue.GetFilePath(record, CaptureFileNames.Rendered);
        Assert.Empty(PngSourceUrlMetadata.TryReadSourceUrl(rendered));

        // The delay runs from the latest capture; a tick during the next one leaves the files alone and tries again.
        shell.RunIdleTurns();
        Assert.True(LinkTimer(shell) is { IsEnabled: true });
        shell.SetBusy("_preparingAdvancedCapture", true);
        shell.Wait(Link(shell));
        Assert.Empty(PngSourceUrlMetadata.TryReadSourceUrl(rendered));
        Assert.True(LinkTimer(shell)!.IsEnabled);

        shell.SetBusy("_preparingAdvancedCapture", false);
        shell.Wait(Link(shell));
        Assert.Equal(Page, PngSourceUrlMetadata.TryReadSourceUrl(rendered));
        Assert.Equal(Page, PngSourceUrlMetadata.TryReadSourceUrl(shell.Queue.GetFilePath(record, CaptureFileNames.Original)));
        Assert.False(LinkTimer(shell)!.IsEnabled);
    });

    private static Task Link(Shell shell) => (Task)typeof(App)
        .GetMethod("LinkImagesAtIdleAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(shell.App, null)!;

    private static DispatcherTimer? LinkTimer(Shell shell) => (DispatcherTimer?)typeof(App)
        .GetField("_imageLinkTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(shell.App);
}
