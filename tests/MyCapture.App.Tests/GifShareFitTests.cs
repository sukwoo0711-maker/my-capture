using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Recording;
using MyCapture.Core.Localization;
using MyCapture.Core.Recording;
using MyCapture.Platform.Recording;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class GifShareFitTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Theory]
    [InlineData(5_000_000, 4_998_976)]
    [InlineData(10_000_000, 9_998_976)]
    [InlineData(15_000_000, 14_998_500)]
    [InlineData(20_000_000, 19_998_000)]
    public void UpperLimit_IsBelowTheTargetByAtLeastAKilobyteAndOneTenThousandth(long target, long expected)
    {
        Assert.Equal(expected, GifShareFit.UpperLimit(target));
        Assert.True(GifShareFit.UpperLimit(target) < target);
    }

    [Fact]
    public void ShareTargetsAreDecimalMegabytesLikeTheirLabelsAndTheSizeText()
    {
        Assert.Equal([5_000_000L, 10_000_000L, 15_000_000L, 20_000_000L],
            GifSharePolicy.Targets.Where(target => target.Bytes is not null).Select(target => target.Bytes!.Value));
        using var scope = UiText.UseLanguage("ko-KR");
        Assert.Equal("10.0MB", VideoExportDialog.FormatSize(10_000_000));
    }

    [Theory]
    [InlineData(9_999_999, "ko-KR", "9.9MB")]
    [InlineData(9_998_976, "ko-KR", "9.9MB")]
    [InlineData(9_999_999, "en-US", "9.9 MB")]
    [InlineData(999_999, "ko-KR", "999KB")]
    public void FormatSize_CutsInsteadOfRoundingSoAFileUnderALimitNeverReadsAsTheLimit(long bytes, string language, string expected)
    {
        using var scope = UiText.UseLanguage(language);
        Assert.Equal(expected, VideoExportDialog.FormatSize(bytes));
    }

    [Fact]
    public void RecommendationUsesTheUpperLimitNotTheTarget()
    {
        var measurement = GifPresetMeasurement.Of(GifExportQuality.Standard, new GifSegmentSize(9_999_500, 0, 0, 0), 5_000, 0, startsRange: true);
        GifRecommendation advice = GifSharePolicy.Recommend(
            5_000, 1920, 1080, new Dictionary<GifExportQuality, GifPresetMeasurement> { [GifExportQuality.Standard] = measurement },
            GifExportQuality.Standard, 1, GifSharePolicy.Targets[1], 0.01);
        Assert.NotEqual(GifRecommendationKind.CurrentFits, advice.Kind);
    }

    private static double Square(GifExportQuality q) => (double)q.LongEdge * q.LongEdge * q.FramesPerSecond;

    private static readonly Dictionary<string, Func<GifExportQuality, double>> Models = new()
    {
        ["square"] = Square,
        ["nonlinear"] = q => (Math.Pow(q.LongEdge, 1.5) * q.FramesPerSecond * 400) + (q.FramesPerSecond * 30_000),
        ["noisy"] = q => Square(q) * (1 + (0.04 * Math.Sin(q.LongEdge * 0.37))),
    };

    [Theory]
    [InlineData("square", 5_000_000, 1.2)]
    [InlineData("square", 10_000_000, 1.0)]
    [InlineData("square", 10_000_000, 2.5)]
    [InlineData("square", 20_000_000, 1.6)]
    [InlineData("nonlinear", 10_000_000, 1.3)]
    [InlineData("nonlinear", 15_000_000, 2.0)]
    [InlineData("noisy", 10_000_000, 1.5)]
    [InlineData("noisy", 5_000_000, 3.0)]
    public void Fit_KeepsTheFrameRateAndLandsJustUnderTheLimit(string model, long target, double overshoot)
    {
        Func<GifExportQuality, double> shape = Models[model];
        GifExportQuality start = GifExportQuality.Standard;
        double scale = target * overshoot / shape(start);
        int encodes = 0;
        long Encode(GifExportQuality quality)
        {
            encodes++;
            return (long)(shape(quality) * scale);
        }

        long limit = GifShareFit.UpperLimit(target);
        GifShareFitResult result = GifShareFit.Fit(start, Encode(start), target, Encode);
        Assert.True(result.Fits);
        Assert.Equal(start.FramesPerSecond, result.Quality.FramesPerSecond);
        Assert.True(result.Bytes <= limit);
        Assert.InRange((double)result.Bytes / limit, 0.9, 1.0);
        Assert.True(result.Encodes <= GifShareFit.MaximumEncodes);
        Assert.Equal(result.Encodes, encodes);
        Assert.Equal($"{result.Quality.LongEdge} px · {result.Quality.FramesPerSecond} fps", result.Quality.Label);
    }

    [Fact]
    public void Fit_DropsTheFrameRateOnlyBelowTheSmallestPresetEdge()
    {
        GifExportQuality start = GifExportQuality.Standard;
        long limit = GifShareFit.UpperLimit(10_000_000);
        // At 10 fps even the smallest edge is 1.5 times the limit; at 5 fps it is 0.75 times.
        double scale = limit * 1.5 / Square(new GifExportQuality("m", GifShareFit.MinimumLongEdge, 10));
        long Encode(GifExportQuality quality) => (long)(Square(quality) * scale);
        GifShareFitResult result = GifShareFit.Fit(start, Encode(start), 10_000_000, Encode);
        Assert.True(result.Fits);
        Assert.Equal(5, result.Quality.FramesPerSecond);
        Assert.InRange(result.Quality.LongEdge, GifShareFit.MinimumLongEdge, 960);
        Assert.InRange((double)result.Bytes / limit, 0.9, 1.0);
        Assert.True(result.Encodes <= GifShareFit.MaximumEncodes);
    }

    /// <summary>Sixteen more pixels cannot be seen, and each search for them made the whole GIF again.</summary>
    [Theory]
    [InlineData("square", 10_000_000, 2.5)]
    [InlineData("square", 5_000_000, 1.2)]
    [InlineData("nonlinear", 15_000_000, 2.0)]
    [InlineData("noisy", 5_000_000, 3.0)]
    public void Fit_StopsAtTheFirstResultThatNearlyFillsTheLimit(string model, long target, double overshoot)
    {
        double scale = target * overshoot / Models[model](GifExportQuality.Standard);
        long limit = GifShareFit.UpperLimit(target);
        var sizes = new List<long>();
        long Encode(GifExportQuality quality)
        {
            Assert.DoesNotContain(sizes, size => size <= limit && size >= limit * GifShareFit.EnoughFill);
            sizes.Add((long)(Models[model](quality) * scale));
            return sizes[^1];
        }

        GifShareFitResult result = GifShareFit.Fit(GifExportQuality.Standard, (long)(target * overshoot), target, Encode);

        // The last encode is the result, so the file it left is the export.
        Assert.Equal(sizes[^1], result.Bytes);
        Assert.InRange(result.Bytes, limit * GifShareFit.EnoughFill, limit);
        Assert.Equal(sizes.Count + 1, result.Encodes);
    }

    /// <summary>Nothing enlarges a recording, so settings between its own size and the chosen one all make the same GIF.</summary>
    [Theory]
    [InlineData(700, 10)]
    [InlineData(400, 5)]
    public void Fit_StartsFromTheRecordingsOwnSize(int sourceLongEdge, int expectedRate)
    {
        long limit = GifShareFit.UpperLimit(10_000_000);
        double scale = limit * 1.4 / (Math.Min(sourceLongEdge, 960d) * Math.Min(sourceLongEdge, 960d) * 10);
        var edges = new List<int>();
        long Encode(GifExportQuality quality)
        {
            edges.Add(quality.LongEdge);
            double edge = Math.Min(quality.LongEdge, sourceLongEdge);
            return (long)(edge * edge * quality.FramesPerSecond * scale);
        }

        GifShareFitResult result = GifShareFit.Fit(GifExportQuality.Standard, Encode(GifExportQuality.Standard), 10_000_000, Encode, sourceLongEdge);

        Assert.True(result.Fits);
        Assert.Equal(expectedRate, result.Quality.FramesPerSecond);
        Assert.All(edges.Skip(1), edge => Assert.True(edge < Math.Max(sourceLongEdge, GifShareFit.MinimumLongEdge + 1)));
    }

    /// <summary>The size and the rate are chosen apart, so the smallest size can be over at a rate above its preset's.</summary>
    [Theory]
    [InlineData(480, 50, 1.3, 10)]
    [InlineData(480, 25, 1.4, 10)]
    [InlineData(480, 25, 2.2, 5)]
    [InlineData(480, 10, 1.3, 5)]
    public void Fit_LowersTheRateOfTheSmallestSize(int longEdge, int rate, double overshoot, int expectedRate)
    {
        var start = new GifExportQuality("m", longEdge, rate);
        double Shape(GifExportQuality q) => Math.Pow(q.LongEdge, 1.8) * Math.Pow(q.FramesPerSecond, 0.6);
        double scale = 10_000_000 * overshoot / Shape(start);

        GifShareFitResult result = GifShareFit.Fit(start, (long)(Shape(start) * scale), 10_000_000, q => (long)(Shape(q) * scale));

        Assert.True(result.Fits);
        Assert.Equal((longEdge, expectedRate), (result.Quality.LongEdge, result.Quality.FramesPerSecond));
    }

    /// <summary>A few pixels less would blur every line of a recording that fits as it is.</summary>
    [Theory]
    [InlineData(640, 640)]
    [InlineData(650, 960)]
    public void Fit_LeavesARecordingUnscaledWhenItsOwnSizeFitsAtTheLowerRate(int sourceLongEdge, int startLongEdge)
    {
        var start = new GifExportQuality("m", startLongEdge, 50);
        double Shape(GifExportQuality q) => Math.Pow(Math.Min(q.LongEdge, sourceLongEdge), 1.8) * Math.Pow(q.FramesPerSecond, 0.6);
        double scale = 10_000_000 / 0.45 / Shape(start);

        GifShareFitResult result = GifShareFit.Fit(start, (long)(Shape(start) * scale), 10_000_000, q => (long)(Shape(q) * scale), sourceLongEdge);

        Assert.True(result.Fits);
        Assert.Equal((sourceLongEdge, 10), (result.Quality.LongEdge, result.Quality.FramesPerSecond));
    }

    /// <summary>
    /// The sizes of recordings do not follow one law: over the samples a step of the long edge took the
    /// 1.3rd to the 2.4th power and the rate a power of 0.05 to 0.85. Whatever they do, an export
    /// must not be refused while its smallest preset is under the limit.
    /// </summary>
    [Fact]
    public void Fit_NeverRefusesAnExportWhoseSmallestPresetFits()
    {
        var random = new Random(71);
        GifExportQuality[] starts = [new("m", 960, 10), new("m", 640, 10), new("m", 1280, 10), new("m", 1920, 10), new("m", 960, 25), new("m", 960, 50), new("m", 480, 25)];
        int[] sources = [320, 500, 640, 810, 1000, 1366, 1920, 2560];
        int fitted = 0;
        for (int clip = 0; clip < 6_000; clip++)
        {
            GifExportQuality start = starts[random.Next(starts.Length)];
            int source = sources[random.Next(sources.Length)];
            double power = 1.3 + (random.NextDouble() * 1.1), rate = 0.05 + (random.NextDouble() * 0.8);
            double bend = random.NextDouble() * 0.3, wave = random.NextDouble() * 6;
            double Shape(GifExportQuality q)
            {
                double edge = Math.Log(Math.Min(q.LongEdge, source) / 480.0);
                return Math.Exp((power * edge) + (bend * Math.Sin((edge * 5) + wave)) + (0.015 * Math.Sin(q.LongEdge * 1.7))) * Math.Pow(q.FramesPerSecond, rate);
            }

            double over = Shape(start), smallest = Shape(GifExportQuality.Smallest);
            if (smallest * 1.01 >= over) continue;
            const long target = 10_000_000;
            // The limit lies anywhere between the smallest preset and the first encode.
            double scale = target / (smallest * 1.001 * Math.Pow(over / smallest / 1.001, random.NextDouble() * 0.999));
            long limit = GifShareFit.UpperLimit(target), kept = 0;
            var made = new HashSet<(int, int)>();
            long Encode(GifExportQuality q)
            {
                Assert.True(made.Add((q.LongEdge, q.FramesPerSecond)), "The same GIF was made twice.");
                long bytes = (long)(Shape(q) * scale);
                if (bytes <= limit)
                {
                    kept = bytes;
                }

                return bytes;
            }

            GifShareFitResult result = GifShareFit.Fit(start, (long)(over * scale), target, Encode, source);

            Assert.True(result.Fits, $"clip {clip}: {start.LongEdge}@{start.FramesPerSecond} of {source} px, tried {string.Join(", ", made)}");
            // The export keeps the last candidate that fitted.
            Assert.Equal(kept, result.Bytes);
            Assert.InRange(result.Encodes, 2, GifShareFit.MaximumEncodes);
            fitted++;
        }

        Assert.InRange(fitted, 5_000, 6_000);
    }

    [Fact]
    public void Fit_KeepsAnExportThatAlreadyFitsWithoutAnotherEncode()
    {
        GifShareFitResult result = GifShareFit.Fit(GifExportQuality.Compact, 9_000_000, 10_000_000,
            _ => throw new InvalidOperationException("No re-encode expected."));
        Assert.True(result.Fits);
        Assert.Same(GifExportQuality.Compact, result.Quality);
        Assert.Equal(1, result.Encodes);
    }

    [Theory]
    [InlineData(9_998_976, true)]
    [InlineData(9_998_977, false)]
    [InlineData(10_000_000, false)]
    [InlineData(12_000_000, false)]
    public void Fit_TreatsTheBoundarySizesCorrectly(long first, bool keepsStart)
    {
        GifShareFitResult result = GifShareFit.Fit(GifExportQuality.Standard, first, 10_000_000, q => (long)(Square(q) * 0.9));
        Assert.True(result.Fits);
        Assert.True(result.Bytes <= 9_998_976);
        Assert.Equal(keepsStart, result.Encodes == 1);
    }

    [Fact]
    public void Fit_ReportsFailureWhenNoEdgeAndNoRateFits()
    {
        GifShareFitResult result = GifShareFit.Fit(GifExportQuality.Standard, 30_000_000, 10_000_000, _ => 11_000_000);
        Assert.False(result.Fits);
        Assert.True(result.Encodes <= GifShareFit.MaximumEncodes);
    }

    [Fact]
    public void Fit_StaysWithinTheEncodeBudgetOnAnAdversarialModel()
    {
        int encodes = 0;
        long Encode(GifExportQuality quality)
        {
            encodes++;
            return quality.LongEdge >= 600 ? 12_000_000 : 9_000_000;
        }

        GifShareFitResult result = GifShareFit.Fit(GifExportQuality.Standard, 30_000_000, 10_000_000, Encode);
        Assert.True(result.Fits);
        Assert.True(encodes + 1 <= GifShareFit.MaximumEncodes);
    }

    /// <summary>
    /// With the real encoder, a limit that some setting meets always gets a file, down to the size of the smallest one.
    /// Noise is the worst case for a GIF.
    /// </summary>
    [Fact]
    public void RealEncoderResultsStayUnderTheUpperLimit() => RunSta(() =>
    {
        string root = TestRecycleBin.CreateTempSubdirectory("gifshare-").FullName;
        try
        {
            string source = Path.Combine(root, "noise.mp4");
            RecordingResult recording = EncodeNoisyClip(source, 640, 360, 10, 30);
            var document = VideoEditDocument.CreateFor(640, 360, recording.DurationMs);
            using var session = new GifExportSession(recording, document, NullLogger.Instance);
            string current = Path.Combine(root, "fit.gif");
            long Encode(GifExportQuality quality)
            {
                File.Delete(current);
                session.Export(current, quality);
                return new FileInfo(current).Length;
            }

            long standard = Encode(GifExportQuality.Standard), smallest = Encode(GifExportQuality.Smallest);
            Assert.Equal((GifShareFit.MinimumLongEdge, GifSharePolicy.Presets.Min(preset => preset.FramesPerSecond)),
                (GifExportQuality.Smallest.LongEdge, GifExportQuality.Smallest.FramesPerSecond));
            Assert.True(standard > 100_000 && smallest < standard / 2, $"The noisy clip must give sizes worth fitting: {standard} to {smallest}.");
            Assert.False(GifShareFit.Fit(GifExportQuality.Standard, standard, smallest * 9 / 10, Encode).Fits);
            foreach (long target in new[] { standard * 9 / 10, (standard + smallest) / 2, smallest * 101 / 100 })
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                GifShareFitResult result = GifShareFit.Fit(GifExportQuality.Standard, standard, target, Encode);
                Assert.True(result.Fits, $"target {target} result {result.Bytes}");
                long final = Encode(result.Quality);
                output.WriteLine($"GSF target={target} before(Standard)={standard / (double)target:P1} after={final / (double)target:P1} quality={result.Quality.LongEdge}px/{result.Quality.FramesPerSecond}fps encodes={result.Encodes} ms={watch.ElapsedMilliseconds}");
                Assert.True(final <= GifShareFit.UpperLimit(target), $"target {target} file {final}");
                Assert.True(result.Encodes <= GifShareFit.MaximumEncodes);
            }
        }
        finally
        {
            TestRecycleBin.DeleteDirectory(root, recursive: true);
        }
    });

    /// <summary>
    /// The export itself, over its limit: the bar never goes back, the status says what the time is
    /// spent on, no size is made twice and the saved file is the last one that fitted.
    /// </summary>
    [Fact]
    public void AnExportOverItsLimitMovesForwardAndSavesTheCandidateItKept() => RunSta(() =>
    {
        using var scope = UiText.UseLanguage("ko-KR");
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        string root = OwnedTestDirectory.Create("gif-fit-export-");
        try
        {
            // Noise at the highest bitrate stays noise, which no GIF makes small; at 960 px the search has room
            // above the smallest size it may choose.
            RecordingResult recording = EncodeNoisyClip(Path.Combine(root, "noise.mp4"), 960, 540, 10, 14, bitrate: 24_000_000);
            var rendered = new RenderedSizes();
            var dialog = new VideoExportDialog(recording, VideoEditDocument.CreateFor(960, 540, recording.DurationMs), rendered, gif: true);
            string destination = Path.Combine(root, "shared.gif");
            dialog.DestinationChooserForTest = () => destination;
            dialog.ShareTargetIndex = 0;
            long limit = GifShareFit.UpperLimit(GifSharePolicy.Targets[0].Bytes!.Value);
            var values = new List<double>();
            var lines = new List<string>();
            Task export = dialog.ExportAsync();
            object row = Field(dialog, "_progressRow");
            ((ProgressBar)Field(row, "_bar")).ValueChanged += (_, e) => values.Add(e.NewValue);
            var status = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));
            status.AddValueChanged(Field(dialog, "_status"), (_, _) => lines.Add(dialog.StatusText));

            Pump(export);

            Assert.Equal(destination, dialog.SavedPath);
            output.WriteLine($"rendered {string.Join(", ", rendered.Widths)}; saved {new FileInfo(destination).Length:N0} of {limit:N0}");
            Assert.True(rendered.Widths.Count > 1, "The clip must take another encode: " + string.Join(", ", rendered.Widths));
            Assert.Equal(rendered.Widths.Count, rendered.Widths.Distinct().Count());
            Assert.All(rendered.Widths.Skip(1), width => Assert.True(width < 960));
            Assert.InRange(new FileInfo(destination).Length, (long)(limit * 0.9), limit);
            byte[] header = File.ReadAllBytes(destination)[..10];
            Assert.Contains($"가로 {header[6] | (header[7] << 8)}px", dialog.StatusText, StringComparison.Ordinal);
            Assert.All(values.Zip(values.Skip(1)), pair => Assert.True(pair.First <= pair.Second, "The bar went back."));
            int fitting = lines.IndexOf("공유 크기에 맞추는 중");
            Assert.True(fitting > 0, string.Join(" | ", lines.Take(5)));
            // The frames of a single encode are not the export's, so they are not shown any more.
            Assert.DoesNotContain(lines.Skip(fitting), line => line.Contains("/14", StringComparison.Ordinal));
            Assert.Equal(["noise.mp4", "shared.gif"], Directory.GetFiles(root).Select(Path.GetFileName).Order());
            dialog.Close();
        }
        finally { OwnedTestDirectory.Delete(root); }
    });

    private static object Field(object owner, string name) =>
        owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;

    private static void Pump(Task task)
    {
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        var timeout = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromSeconds(60) };
        timeout.Tick += (_, _) => frame.Continue = false;
        timeout.Start();
        Dispatcher.PushFrame(frame);
        timeout.Stop();
        Assert.True(task.IsCompleted, "The export did not finish in a minute.");
        task.GetAwaiter().GetResult();
    }

    /// <summary>Notes the width of every GIF the export makes, from the engine's own log line.</summary>
    private sealed class RenderedSizes : ILoggerFactory, ILogger
    {
        internal List<int> Widths { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Match match = Regex.Match(formatter(state, exception), @"^GIF rendered .* at (\d+)x\d+ from");
            if (!match.Success) return;
            lock (Widths) Widths.Add(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
        }
    }

    private static RecordingResult EncodeNoisyClip(string path, int width, int height, int fps, int frames, int? bitrate = null)
    {
        // The encoder of Windows, for the same clip on every PC: one of a graphics card may keep less of the noise.
        var options = new VideoEncoderOptions(path, width, height, fps, bitrate ?? VideoEncoderOptions.DeriveBitrate(width, height, fps))
        {
            AllowHardwareEncoder = false,
        };
        using (var encoder = new MediaFoundationVideoEncoder(options, NullLogger.Instance))
        {
            int stride = width * 4;
            var pixels = new byte[stride * height];
            for (int index = 0; index < frames; index++)
            {
                var random = new Random(index);
                for (int offset = 0; offset < pixels.Length; offset += 4)
                {
                    pixels[offset] = (byte)(random.Next(0, 256) & 0xE0);
                    pixels[offset + 1] = (byte)(random.Next(0, 256) & 0xE0);
                    pixels[offset + 2] = (byte)(random.Next(0, 256) & 0xE0);
                    pixels[offset + 3] = 255;
                }

                encoder.WriteFrame(new EncoderFrame(pixels, width, height, stride, index * 1000.0 / fps));
            }

            encoder.Complete();
        }

        return new RecordingResult(path, frames * 1000.0 / fps, fps, frames, width, height);
    }

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = WpfTestThread.Create(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new Xunit.Sdk.XunitException($"STA body threw: {failure}");
    }
}
