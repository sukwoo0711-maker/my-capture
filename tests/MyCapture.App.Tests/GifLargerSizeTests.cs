using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Recording;
using MyCapture.Core.Localization;
using MyCapture.Core.Recording;
using MyCapture.Platform.Recording;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// The GIF sizes above the 960 px presets: the recording's own size and 1280 px, for the text that
/// 960 px makes too small. They are offered only when the recording has the pixels, are never the
/// default and are written at the size their name says.
/// </summary>
public sealed class GifLargerSizeTests
{
    [Theory]
    [InlineData(320, 180)]
    [InlineData(960, 540)]
    [InlineData(1100, 700, 1100)]
    [InlineData(1280, 720, 1280)]
    [InlineData(1920, 1080, 1920, 1280)]
    [InlineData(1080, 1920, 1920, 1280)]
    [InlineData(3440, 1440, 3440, 1280)]
    public void ASizeIsOfferedOnlyWhenTheRecordingHasIt(int width, int height, params int[] expected)
    {
        IReadOnlyList<GifExportQuality> sizes = GifExportQuality.LargerSizes(width, height);

        Assert.Equal(expected, sizes.Select(size => size.LongEdge));
        Assert.All(sizes, size =>
        {
            size.Validate();
            Assert.Equal(GifExportQuality.Standard.FramesPerSecond, size.FramesPerSecond);
            Assert.True(size.LongEdge > GifSharePolicy.Presets.Max(preset => preset.LongEdge));
        });
        if (expected.Length > 0)
        {
            // The first is the recording as it is.
            Assert.Equal((width, height), AnimatedGifExporter.FitWithin(width, height, sizes[0].LongEdge));
        }
    }

    [Theory]
    [InlineData("ko-KR", "원본 크기 · 1920px", "크게 · 1280px", "표준 · 960px")]
    [InlineData("en-US", "Original · 1920 px", "Large · 1280 px", "Standard · 960 px")]
    public void TheDialogListsThemAboveThePresetsAndStillStartsAtTheStandardSize(string language, string original, string large, string standard) =>
        StaTestHost.Run(() =>
        {
            using var scope = UiText.UseLanguage(language);
            var recording = new RecordingResult(Path.Combine(AppContext.BaseDirectory, "never-read-larger-gif.mp4"), 1_000, 30, 30, 1920, 1080);
            var dialog = Dialog(recording);
            try
            {
                ComboBox size = GifDialogLayoutTests.Combo(dialog, UiText.Get("MediaExport_GifPreset"));

                Assert.Equal(2 + GifSharePolicy.Presets.Count, size.Items.Count);
                Assert.Equal([original, large, standard], size.Items.Cast<object>().Take(3).Select(item => item.ToString()));
                Assert.Equal(0, dialog.QualityIndex);
                Assert.Equal(standard, size.SelectedItem.ToString());

                size.SelectedIndex = 0;
                Assert.True(dialog.QualityIndex < 0);
                Assert.Equal(10, dialog.EffectiveFrameRate);
                dialog.QualityIndex = 3;
                Assert.Equal(5, dialog.EffectiveFrameRate);
            }
            finally { dialog.Close(); }
        });

    /// <summary>
    /// A chosen size is measured and written as it is, whether it is made at once or from the frames a
    /// dialog kept, and the presets keep the bytes they always had.
    /// </summary>
    [Fact]
    public void EachSizeIsWrittenAtItsOwnPixelsAndTheSameBytesFromASession() => WithRecording((folder, recording) =>
    {
        VideoEditDocument document = VideoEditDocument.CreateFor(recording.Width, recording.Height, recording.DurationMs);
        using var session = new GifExportSession(recording, document);
        IReadOnlyList<GifExportQuality> sizes = GifExportQuality.LargerSizes(recording.Width, recording.Height);
        var expected = new Dictionary<int, (int, int)> { [1400] = (1400, 300), [1280] = (1280, 274), [960] = (960, 206) };
        foreach (GifExportQuality quality in (GifExportQuality[])[GifExportQuality.Standard, .. sizes, sizes[1], GifExportQuality.Standard])
        {
            string once = Path.Combine(folder, "once.gif");
            string kept = Path.Combine(folder, "kept.gif");
            _ = AnimatedGifExporter.Export(recording, document, once, quality: quality);
            _ = session.Export(kept, quality);

            GifExportEngineBenchmarkTests.GifShape shape = GifExportEngineBenchmarkTests.ReadShape(File.ReadAllBytes(once));
            Assert.Equal(expected[quality.LongEdge], (shape.Width, shape.Height));
            Assert.Equal(100, shape.Delays.Split(',').Sum(int.Parse));
            Assert.True(File.ReadAllBytes(once).AsSpan().SequenceEqual(File.ReadAllBytes(kept)), $"{quality.LongEdge} px");
        }

        Assert.Equal("cache-encoded", session.LastStatistics!.FrameSource);
    });

    [Fact]
    public void AChosenSizeThatFitsIsKeptUntilTheDestinationRefusesIt() => WithRecording((folder, recording) =>
    {
        using var scope = UiText.UseLanguage("ko-KR");
        var dialog = Dialog(recording);
        bool closed = false;
        dialog.Closed += (_, _) => closed = true;
        try
        {
            dialog.Show();
            PumpUntil(() => dialog.HasMeasuredResult);
            Assert.Equal(GifExportQuality.Standard, dialog.Recommendation!.Quality);
            ComboBox size = GifDialogLayoutTests.Combo(dialog, "GIF 크기");

            size.SelectedIndex = 0;
            PumpUntil(() => dialog.HasMeasuredResult);
            Assert.Equal(1400, ((GifPreviewSample)Field(dialog, "_sample")).Frames.PixelWidth);
            Assert.Equal(GifRecommendationKind.CurrentFits, dialog.Recommendation!.Kind);
            Assert.Equal(1400, dialog.Recommendation.Quality.LongEdge);

            // X takes at most 1280 x 1080, whatever the file weighs.
            dialog.ShareTargetIndex = 2;
            Assert.Equal(GifRecommendationKind.SwitchPreset, dialog.Recommendation!.Kind);
            Assert.Equal(GifExportQuality.Standard, dialog.Recommendation.Quality);
            string help = AutomationProperties.GetHelpText((TextBlock)Field(dialog, "_advice"));
            Assert.Contains("현재 크기는 공유 대상이 받는 크기(1280 × 1080px)를 넘습니다.", help, StringComparison.Ordinal);
            size.SelectedIndex = 1;
            PumpUntil(() => dialog.HasMeasuredResult);
            Assert.Equal(GifRecommendationKind.CurrentFits, dialog.Recommendation!.Kind);

            dialog.ShareTargetIndex = GifSharePolicy.DefaultTargetIndex;
            size.SelectedIndex = 0;
            PumpUntil(() => dialog.HasMeasuredResult);
            string destination = Path.Combine(folder, "original.gif");
            dialog.DestinationChooserForTest = () => destination;
            Task export = dialog.ExportAsync();
            PumpUntil(() => export.IsCompleted);
            GifExportEngineBenchmarkTests.GifShape shape = GifExportEngineBenchmarkTests.ReadShape(File.ReadAllBytes(destination));
            Assert.Equal((1400, 300), (shape.Width, shape.Height));
        }
        finally
        {
            dialog.Close();
            PumpUntil(() => closed);
        }
    });

    /// <summary>
    /// The size of a recording's own pixels is estimated from as much of its middle as a preset's,
    /// although the preview can only show a part of that.
    /// </summary>
    [Theory]
    [InlineData(1280, 720, 3_000)]
    [InlineData(1920, 1080, 2_900)]
    [InlineData(2560, 1440, 1_500)]
    [InlineData(3440, 1440, 1_000)]
    [InlineData(3840, 2160, 500)]
    [InlineData(4096, 2304, 400)]
    [InlineData(7680, 4320, 100)]
    public void TheMiddleIsMeasuredForThreeSecondsHoweverLittleOfItCanBeShown(int width, int height, double shownMs)
    {
        GifSampleWindow shown = GifPreviewSampling.Plan(0, 20_000, 1, 0.5, 10, width, height);
        Assert.Equal(shownMs, shown.DurationMs);
        Assert.False(shown.CoversWholeRange);

        IReadOnlyList<GifSampleWindow> measured = GifPreviewSampling.PlanRefinement(0, 20_000, shown, GifPreviewSampling.MinimumSourceMs);
        GifSampleWindow[] middle = [shown, .. measured.Where(segment => segment.StartMs >= shown.EndMs && segment.EndMs < 19_000)];
        Assert.InRange(middle.Sum(segment => segment.DurationMs), 2_900, 3_000);
        Assert.All(middle.Zip(middle.Skip(1)), pair => Assert.Equal(pair.First.EndMs, pair.Second.StartMs));
        Assert.Contains(new GifSampleWindow(0, 1_000, false), measured);
        Assert.Contains(new GifSampleWindow(19_000, 20_000, false), measured);
        // Near the end there is no room for more, and nothing is measured twice.
        GifSampleWindow late = GifPreviewSampling.Plan(0, 20_000, 1, 1, 10, width, height);
        Assert.All(GifPreviewSampling.PlanRefinement(0, 20_000, late, GifPreviewSampling.MinimumSourceMs),
            segment => Assert.True(segment.EndMs <= late.StartMs));
    }

    [Theory]
    [InlineData(10_000_000, 1920)]
    [InlineData(5_000_000, 3440)]
    public void AnExportOverItsLimitIsFittedFromALargerSizeToo(long target, int longEdge)
    {
        long limit = GifShareFit.UpperLimit(target);
        double scale = limit * 3.0 / Math.Pow(longEdge, 1.7);
        var start = new GifExportQuality("원본", longEdge, 10);
        long Encode(GifExportQuality quality) => (long)(Math.Pow(quality.LongEdge, 1.7) * scale * quality.FramesPerSecond / 10);

        GifShareFitResult result = GifShareFit.Fit(start, Encode(start), target, Encode, longEdge);

        Assert.True(result.Fits);
        Assert.Equal(10, result.Quality.FramesPerSecond);
        Assert.InRange(result.Bytes, limit * GifShareFit.EnoughFill, limit);
        Assert.InRange(result.Encodes, 2, 4);
    }

    private static object Field(object owner, string name) =>
        owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;

    private static VideoExportDialog Dialog(RecordingResult recording) => new(
        recording, VideoEditDocument.CreateFor(recording.Width, recording.Height, recording.DurationMs), NullLoggerFactory.Instance, gif: true)
    {
        WindowStartupLocation = WindowStartupLocation.Manual,
        Left = -10_000,
        Top = -10_000,
        ShowActivated = false,
        ShowInTaskbar = false,
    };

    /// <summary>One second of 1400 x 900 at 10 fps.</summary>
    private static void WithRecording(Action<string, RecordingResult> body) => StaTestHost.Run(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        string folder = OwnedTestDirectory.Create("gif-larger-size-");
        try
        {
            string path = Path.Combine(folder, "recording.mp4");
            FrameIndexClip.Encode(path, 1400, 300, 10, FrameIndexClip.Constant(10, 10));
            body(folder, new RecordingResult(path, 1_000, 10, 10, 1400, 300));
        }
        finally { OwnedTestDirectory.Delete(folder); }
    });

    private static void PumpUntil(Func<bool> done)
    {
        var frame = new DispatcherFrame();
        var limit = System.Diagnostics.Stopwatch.StartNew();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) => { if (done() || limit.Elapsed > TimeSpan.FromSeconds(30)) frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
        Assert.True(done(), "The dialog did not settle in time.");
    }
}
