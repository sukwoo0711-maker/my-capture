using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Recording;
using MyCapture.Core.Localization;
using MyCapture.Core.Recording;
using MyCapture.Platform.Recording;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// Exporting a recording nobody edited gives the recording itself, not a second encode of it; one
/// edit or a smaller size is enough to encode, so that no edit is ever left out of the file.
/// </summary>
public sealed class VideoExportCopyTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    [Fact]
    public void AnUneditedRecordingIsExportedByteForByte() => WithFolder(folder =>
    {
        RecordingResult recording = Record(folder, frames: 45);
        byte[] source = File.ReadAllBytes(recording.OutputPath);
        string destination = Path.Combine(folder, "exported.mp4");
        File.WriteAllText(destination, "an older export");
        VideoExportDialog dialog = Dialog(recording, Untouched(recording));
        try
        {
            dialog.DestinationChooserForTest = () => destination;
            Task export = dialog.ExportAsync();
            Assert.True(dialog.IsProgressVisible);
            PumpUntil(() => export.IsCompleted);

            Assert.Equal(destination, dialog.SavedPath);
            Assert.True(File.ReadAllBytes(destination).AsSpan().SequenceEqual(source), "The export must be the recording's own bytes.");
            Assert.True(File.ReadAllBytes(recording.OutputPath).AsSpan().SequenceEqual(source));
            Assert.Empty(Directory.GetFiles(folder, ".export-*"));
        }
        finally { dialog.Close(); }
    });

    public static TheoryData<string> Edits => ["trim start", "trim end", "removed range", "split", "text", "layer", "size"];

    [Theory]
    [MemberData(nameof(Edits))]
    public void AnyEditOrASmallerSizeIsEncoded(string edit)
    {
        VideoEditDocument document = VideoEditDocument.CreateFor(320, 180, 2_000);
        Assert.True(SourceVideoCopy.Applies(document, 0), "Without an edit the export is the recording.");
        int reduction = 0;
        switch (edit)
        {
            case "trim start": document.TrimInMs = 100; break;
            case "trim end": document.TrimOutMs = 1_900; break;
            case "removed range": document.RemovedRanges.Add(new VideoTimeRange(500, 900)); break;
            case "split": document.SplitPoints.Add(1_000); break;
            case "text": document.TextOverlays.Add(new TimedTextOverlay { StartMs = 0, EndMs = 500, Text = "note" }); break;
            case "layer": document.FrameEditLayers.Add(new FrameEditLayer { StartMs = 0, EndMs = 500 }); break;
            default: reduction = 1; break;
        }

        Assert.False(SourceVideoCopy.Applies(document, reduction));
    }

    [Fact]
    public void AnEditIsInTheExportedFile() => WithFolder(folder =>
    {
        RecordingResult recording = Record(folder, frames: 45);
        VideoEditDocument document = Untouched(recording);
        document.TrimInMs = 500;
        string destination = Path.Combine(folder, "exported.mp4");
        VideoExportDialog dialog = Dialog(recording, document);
        try
        {
            dialog.DestinationChooserForTest = () => destination;
            Task export = dialog.ExportAsync();
            PumpUntil(() => export.IsCompleted);

            Assert.Equal(destination, dialog.SavedPath);
            Assert.InRange(VideoFrameRenderPipeline.Probe(destination).DurationMs, 990, 1_010);
        }
        finally { dialog.Close(); }
    });

    [Fact]
    public void ACopyStopsAtTheChunkItWasCancelledIn() => WithFolder(folder =>
    {
        string source = Path.Combine(folder, "long.mp4");
        File.WriteAllBytes(source, new byte[5 << 20]);
        string destination = Path.Combine(folder, "copy.mp4");
        using var cancellation = new CancellationTokenSource();
        var reports = new List<VideoFrameRenderProgress>();
        var progress = new Recorder(report =>
        {
            reports.Add(report);
            if (reports.Count == 2) cancellation.Cancel();
        });

        Assert.Throws<OperationCanceledException>(() => SourceVideoCopy.Copy(
            source, destination, 100, 10_000, NullLogger.Instance, progress, cancellation.Token));

        Assert.Equal([20, 40], reports.Select(report => report.CompletedFrames));
        Assert.All(reports, report => Assert.Equal(100, report.TotalFrames));
        // Neither file is held any more, so the export can remove what it had written.
        File.Move(destination, destination + ".gone");
        File.Move(source, source + ".gone");
    });

    /// <summary>
    /// A recording whose index could not be joined when it ended plays in this app; what leaves the
    /// app is an ordinary MP4 with the same frames.
    /// </summary>
    [Fact]
    public void ARecordingLeftInFragmentsIsExportedAsAnOrdinaryMp4() => WithFolder(folder =>
    {
        string source = Path.Combine(folder, "fragments.mp4");
        // A file nobody may change keeps its fragments, as one another program holds does.
        FrameIndexClip.Encode(source, 320, 180, 30, FrameIndexClip.Constant(30, 45), recording: true,
            beforeComplete: () => File.SetAttributes(source, FileAttributes.ReadOnly));
        Assert.Contains("moof", RecordingCrashRecoveryTests.TopLevelBoxes(File.ReadAllBytes(source)));
        string destination = Path.Combine(folder, "copy.mp4");

        SourceVideoCopy.Copy(source, destination, 45, 1_500, NullLogger.Instance, null, CancellationToken.None);

        File.SetAttributes(source, FileAttributes.Normal);
        Assert.DoesNotContain("moof", RecordingCrashRecoveryTests.TopLevelBoxes(File.ReadAllBytes(destination)));
        Assert.Contains("moof", RecordingCrashRecoveryTests.TopLevelBoxes(File.ReadAllBytes(source)));
        Assert.Equal(FileAttributes.None, File.GetAttributes(destination) & FileAttributes.ReadOnly);
        VideoMediaInfo info = VideoFrameRenderPipeline.Probe(destination);
        Assert.InRange(info.DurationMs, 1_499, 1_501);
    });

    /// <summary>The summary promises the size of the file that is copied; a smaller size stays an estimate below it.</summary>
    [Fact]
    public void TheSummaryShowsTheSizeOfTheFileThatIsCopied() => WithFolder(folder =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        RecordingResult recording = Record(folder, frames: 45);
        // A still screen's recording is far below the standard bitrate the estimate assumes.
        string size = VideoExportDialog.FormatSize(new FileInfo(recording.OutputPath).Length);
        VideoExportDialog dialog = Dialog(recording, Untouched(recording));
        dialog.SourcePreviewRendererForTest = token => Task.FromCanceled<System.Windows.Media.Imaging.BitmapSource>(new CancellationToken(true));
        bool closed = false;
        dialog.Closed += (_, _) => closed = true;
        try
        {
            Assert.StartsWith("예상 크기 약", dialog.EstimateText, StringComparison.Ordinal);
            dialog.Show();
            PumpUntil(() => dialog.EstimateText == $"크기 {size} · 0:01.500 · 320 × 180");

            dialog.SizePresetIndex = 1;
            Assert.StartsWith("예상 크기 약", dialog.EstimateText, StringComparison.Ordinal);
            Assert.True(EstimatedBytes(dialog) <= new FileInfo(recording.OutputPath).Length);
            dialog.SizePresetIndex = 0;
            Assert.StartsWith($"크기 {size}", dialog.EstimateText, StringComparison.Ordinal);
        }
        finally
        {
            dialog.Close();
            PumpUntil(() => closed);
        }
    });

    private static double EstimatedBytes(VideoExportDialog dialog)
    {
        string size = dialog.EstimateText["예상 크기 약 ".Length..].Split(' ')[0];
        double number = double.Parse(size[..^2], System.Globalization.CultureInfo.InvariantCulture);
        return number * (size.EndsWith("MB", StringComparison.Ordinal) ? 1_000_000 : 1_000);
    }

    private static RecordingResult Record(string folder, int frames)
    {
        string path = Path.Combine(folder, "recording.mp4");
        FrameIndexClip.Encode(path, 320, 180, 30, FrameIndexClip.Constant(30, frames), recording: true);
        return new RecordingResult(path, frames * 1000.0 / 30, 30, frames, 320, 180);
    }

    private static VideoEditDocument Untouched(RecordingResult recording) =>
        VideoEditDocument.CreateFor(recording.Width, recording.Height, recording.DurationMs);

    private sealed class Recorder(Action<VideoFrameRenderProgress> report) : IProgress<VideoFrameRenderProgress>
    {
        public void Report(VideoFrameRenderProgress value) => report(value);
    }

    private static VideoExportDialog Dialog(RecordingResult recording, VideoEditDocument document) =>
        new(recording, document, NullLoggerFactory.Instance, gif: false)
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
        string folder = OwnedTestDirectory.Create("video-export-copy-");
        try { body(folder); }
        finally { OwnedTestDirectory.Delete(folder); }
    });

    private static void PumpUntil(Func<bool> done)
    {
        var frame = new DispatcherFrame();
        var limit = System.Diagnostics.Stopwatch.StartNew();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) => { if (done() || limit.Elapsed > Limit) frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
        Assert.True(done(), "The export did not settle in time.");
    }
}
