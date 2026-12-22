using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.Ocr;
using Xunit;
using Xunit.Abstractions;

namespace MyCapture.App.Tests;

public sealed class OcrTileTests(ITestOutputHelper output)
{
    [Fact]
    public async Task LongScroll_KeepsNativePixelsAndEveryRowOnceIncludingClippedEdges()
    {
        const int width = 360, height = 15000;
        var origins = new List<(int Top, int Bottom)>();
        var reader = new Reader(image =>
        {
            int top = Origin(image), bottom = top + image.PixelHeight;
            origins.Add((top, bottom));
            var lines = new List<RecognizedLine>();
            for (int row = 0; row < height - 18; row += 24)
            {
                // One full line is visible only in the preceding overlap. Its neighbor misses it.
                if (origins.Count > 1 && row == (origins[^2].Bottom - 48) / 24 * 24) continue;
                int start = Math.Max(top, row), end = Math.Min(bottom, row + 18);
                if (start >= end) continue;
                string text = end - start < 18 ? "cut" : "same";
                lines.Add(new(text, [new(text, new OcrRect(20, start - top, 52, end - start))]));
            }
            return new RecognizedText("en-US", lines) { TextAngle = top == 0 ? 1 : -3 };
        });

        OcrResult result = await Service(reader).RecognizeAsync(
            OcrRequest.FromBitmap(Ramp(width, height), searchRotatedOrientations: false));

        Assert.Equal(OcrStatus.Success, result.Status);
        Assert.True(origins.Count > 1);
        Assert.Equal(0, origins[0].Top);
        Assert.Equal(height, origins[^1].Bottom);
        Assert.All(origins, band => Assert.InRange(band.Bottom - band.Top, 1, 4096));
        Assert.All(origins.Zip(origins.Skip(1)), pair => Assert.True(pair.First.Bottom > pair.Second.Top));
        Assert.Equal(-3d, result.TextAngle);
        Assert.Equal(height / 24, result.Lines.Count);
        Assert.Equal(height / 24, result.Text.Split('\n').Length);
        for (int row = 0; row < result.Lines.Count; row++)
        {
            OcrLine line = result.Lines[row];
            Assert.Equal("same", line.Text);
            Assert.Equal(new OcrRect(20, row * 24, 52, 18), line.Bounds);
            Assert.Equal(line.Bounds, Assert.Single(line.Words).Bounds);
        }
    }

    [Fact]
    public async Task WideCapture_ReassemblesWordsInTheOverlapInReadingOrder()
    {
        const int width = 12500;
        var reader = new Reader(image =>
        {
            int left = Origin(image), right = left + image.PixelWidth;
            var words = new List<RecognizedWord>();
            for (int x = 0; x <= width - 40; x += 50)
            {
                int start = Math.Max(left, x), end = Math.Min(right, x + 40);
                if (start < end)
                    words.Add(new(end - start < 40 ? "cut" : $"word{x}", new OcrRect(start - left, 10, end - start, 16)));
            }
            return new RecognizedText("en-US", [new("", words)]);
        });
        OcrResult result = await Service(reader).RecognizeAsync(
            OcrRequest.FromBitmap(Ramp(width, 360), searchRotatedOrientations: false));

        OcrLine line = Assert.Single(result.Lines);
        Assert.Equal(width / 50, line.Words.Count);
        for (int column = 0; column < line.Words.Count; column++)
            Assert.Equal(new OcrWord($"word{column * 50}", new OcrRect(column * 50, 10, 40, 16)), line.Words[column]);
    }

    [Theory]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwx")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmno_________")]
    public async Task IdentifierWiderThanBothMargins_RejoinsTheCommonSubstring(string token)
    {
        var reader = new Reader(image =>
        {
            int left = Origin(image);
            int start = Math.Max(1180, left), end = Math.Min(1380, left + image.PixelWidth);
            string part = token[((start - 1180) / 4)..((end - 1180) / 4)];
            return new RecognizedText("en-US", [new(part, [new(part, new OcrRect(start - left, 10, end - start, 16))])]);
        }, limit: 1536);
        OcrResult result = await Service(reader).RecognizeAsync(
            OcrRequest.FromBitmap(Ramp(2560, 360), searchRotatedOrientations: false));

        Assert.Equal(token, result.Text);
        Assert.Equal(new OcrWord(token, new OcrRect(1180, 10, 200, 16)), Assert.Single(Assert.Single(result.Lines).Words));
    }

    [Fact]
    public async Task SidewaysScan_MapsTheWinningStripBackToTheOriginalAxes()
    {
        var reader = new Reader(image =>
        {
            const int y = 12000;
            int top = Origin(image);
            if (image.PixelWidth != 360 || top > y || top + image.PixelHeight < y + 18)
                return new RecognizedText("en-US", []);
            return new RecognizedText("en-US", [new("word", [new("word", new OcrRect(20, y - top, 52, 18))])])
                { TextAngle = 4 };
        });
        OcrResult result = await Service(reader).RecognizeAsync(OcrRequest.FromBitmap(Ramp(15000, 360)));

        Assert.Equal(90, result.ReadingOrientation.ClockwiseDegrees);
        Assert.Equal(-86d, result.TextAngle);
        Assert.Equal(new OcrRect(12000, 288, 18, 52), Assert.Single(result.Lines).Bounds);
    }

    [Fact]
    public async Task CancellationAfterFirstStrip_StopsBeforeTheNextCopy()
    {
        using var stop = new CancellationTokenSource();
        int calls = 0;
        var reader = new Reader(image =>
        {
            calls++;
            stop.Cancel();
            return new RecognizedText("en-US", []);
        });
        OcrResult result = await Service(reader).RecognizeAsync(
            OcrRequest.FromBitmap(Ramp(360, 15000), searchRotatedOrientations: false), stop.Token);

        Assert.Equal(OcrStatus.Cancelled, result.Status);
        Assert.Equal(1, calls);
    }

    [Ocr410WindowsEngineTheory]
    [InlineData(15000)]
    public void InstalledWindowsEngine_ReadsTheFirstAndLastLinesOfAScroll(int height) => StaTestHost.Run(() =>
    {
        const int width = 360, pitch = 50;
        const string text = "123456";
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, pitch));
            dc.DrawText(new FormattedText(text, CultureInfo.GetCultureInfo("en-US"),
                FlowDirection.LeftToRight, new Typeface("Segoe UI"), 20, Brushes.Black, 1), new Point(20, 10));
        }
        var line = new RenderTargetBitmap(width, pitch, 96, 96, PixelFormats.Pbgra32);
        line.Render(visual);
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y += pitch) line.CopyPixels(pixels, width * 4, y * width * 4);
        BitmapSource scroll = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, pixels, width * 4);
        scroll.Freeze();
        var service = new WindowsOcrService(NullLogger<WindowsOcrService>.Instance);
        var request = OcrRequest.FromBitmap(scroll, preferredLanguages: ["en-US"], searchRotatedOrientations: false);
        OcrResult Read() => service.RecognizeAsync(request).GetAwaiter().GetResult();
        OcrResult result = Read();
        var times = new List<double>();
        for (int i = 0; i < 3; i++)
        {
            result = Read();
            times.Add(result.Elapsed.TotalMilliseconds);
        }
        string truth = string.Concat(Enumerable.Repeat(text, height / pitch));
        int edits = OcrCommercialCorpusData.EditDistance(truth, result.Text.Replace("\n", ""));
        output.WriteLine($"{width}x{height}, lines={result.Lines.Count}, edits={edits}/{truth.Length}, median={times.Order().ElementAt(1):F1} ms");
        int[] rows = result.Lines.Select(line => (int)((line.Bounds.Y + line.Bounds.Height / 2) / pitch)).ToArray();
        output.WriteLine($"Missing rows: {string.Join(",", Enumerable.Range(0, height / pitch).Except(rows))}; duplicate rows: {string.Join(",", rows.GroupBy(row => row).Where(group => group.Count() > 1).Select(group => group.Key))}");
        Assert.Equal(OcrStatus.Success, result.Status);
        Assert.True(result.Lines[0].Bounds.Y < pitch);
        Assert.True(result.Lines[^1].Bounds.Bottom > height - pitch);
        Assert.Equal(height / pitch, result.Lines.Count);
    });

    [NeuralOcrLiveFact]
    public void InstalledDetector_ReplacesTheBundledSessionWithoutWaitingForIdle()
    {
        string root = OwnedTestDirectory.Create("ocr-switch-");
        try
        {
            var paths = NeuralOcrEngineLiveTests.CopyModelsToIsolatedProfile(
                Environment.GetEnvironmentVariable(NeuralOcrLiveFactAttribute.ModelsVariable)!, root);
            string detector = Path.Combine(paths.OcrModelsRoot, OcrModelCatalog.Detection.FileName);
            bool canUpgrade = File.Exists(detector);
            if (canUpgrade) File.Move(detector, detector + ".download");
            using var http = new HttpClient(new NoDownload());
            var store = new OcrModelStore(paths, http, NullLogger.Instance);
            var loaded = new List<string>();
            using var engine = new NeuralOcrEngine(store, NullLogger<NeuralOcrEngine>.Instance,
                wholeSessionInitializing: (_, det, _, _, _) => loaded.Add(det));
            engine.ModelVerificationTask.GetAwaiter().GetResult();
            Assert.True(engine.TryInitialize());
            Assert.NotEqual(detector, Assert.Single(loaded));
            if (canUpgrade) File.Move(detector + ".download", detector);
            Assert.True(engine.TryInitialize());
            Assert.True(engine.TryInitialize());
            Assert.Equal(canUpgrade ? 2 : 1, loaded.Count);
            if (canUpgrade) Assert.Equal(detector, loaded[^1]);
            output.WriteLine($"Detector session reuse verified, upgrade available={canUpgrade}.");
        }
        finally { OwnedTestDirectory.Delete(root); }
    }

    [NeuralOcrLiveFact]
    public void LargeCapture_DetectsBothTablesInSeparateRegions() => DetectTables(dense: false);

    [NeuralOcrLiveFact]
    public void DenseCapture_DetectsTablesAcrossTheEntireScreen() => DetectTables(dense: true);

    private void DetectTables(bool dense)
    {
        string root = OwnedTestDirectory.Create("ocr-tiles-");
        try
        {
            var paths = NeuralOcrEngineLiveTests.CopyModelsToIsolatedProfile(
                Environment.GetEnvironmentVariable(NeuralOcrLiveFactAttribute.ModelsVariable)!, root);
            using var http = new HttpClient(new NoDownload());
            var store = new OcrModelStore(paths, http, NullLogger.Instance);
            int calls = 0;
            CancellationTokenSource? cancelAfterFirst = null;
            using var engine = new NeuralOcrEngine(store, NullLogger<NeuralOcrEngine>.Instance,
                wholeResultObserved: _ => { calls++; cancelAfterFirst?.Cancel(); });
            engine.ModelVerificationTask.GetAwaiter().GetResult();
            Assert.True(engine.TryInitialize());
            StaTestHost.Run(() =>
            {
                var visual = new DrawingVisual();
                var (table, expected) = Ocr410Fixture.Table();
                Point[] origins = dense
                    ? [.. Enumerable.Range(0, 20).Select(i => new Point(40 + i % 4 * 640, i / 4 * 288))]
                    : [new Point(30, 30), new Point(1940, 1070)];
                using (DrawingContext dc = visual.RenderOpen())
                {
                    dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, 2560, 1440));
                    foreach (Point origin in origins) dc.DrawImage(table, new Rect(origin, new Size(560, 300)));
                }
                var capture = new RenderTargetBitmap(2560, 1440, 96, 96, PixelFormats.Pbgra32);
                capture.Render(visual);
                capture.Freeze();
                var request = OcrRequest.FromBitmap(capture, enhanceContrast: true, useNeuralModel: true);
                OcrResult Read() => engine.RecognizeAsync(request, CancellationToken.None).GetAwaiter().GetResult();
                OcrResult result = Read();
                var times = new List<double>();
                for (int i = 0; i < 3; i++)
                {
                    calls = 0;
                    var watch = Stopwatch.StartNew();
                    result = Read();
                    times.Add(watch.Elapsed.TotalMilliseconds);
                }
                string truth = string.Concat(expected.Lines.SelectMany(line => line.Words).Select(word => word.Text.Replace(" ", "")));
                int TableIndex(OcrLine line) => dense
                    ? Math.Clamp((int)((line.Bounds.Y + line.Bounds.Height / 2) / 288), 0, 4) * 4
                        + Math.Clamp((int)((line.Bounds.X + line.Bounds.Width / 2) / 640), 0, 3)
                    : line.Bounds.Y < 720 ? 0 : 1;
                string observed = string.Concat(result.Lines.OrderBy(TableIndex)
                    .ThenBy(line => (int)((line.Bounds.Y + line.Bounds.Height / 2 - origins[TableIndex(line)].Y - 20) / 60))
                    .ThenBy(line => line.Bounds.X)
                    .Select(line => line.Text.Replace(" ", "")));
                int edits = OcrCommercialCorpusData.EditDistance(string.Concat(Enumerable.Repeat(truth, origins.Length)), observed);
                output.WriteLine($"2560x1440, tables={origins.Length}, detects={calls}, lines={result.Lines.Count}, edits={edits}/{origins.Length * truth.Length}, median={times.Order().ElementAt(1):F1} ms");
                Assert.Equal(OcrStatus.Success, result.Status);
                Assert.True(calls > 1);
                Assert.Equal(origins.Length, result.Lines.Select(TableIndex).Distinct().Count());
                Assert.Contains(result.Lines, line => line.Bounds.Right < 640 && line.Bounds.Bottom < 360);
                Assert.Contains(result.Lines, line => line.Bounds.X > 1900 && line.Bounds.Y > 1000);
                if (dense)
                {
                    output.WriteLine("All table regions verified before fixture cleanup.");
                    return;
                }

                calls = 0;
                using var stop = new CancellationTokenSource();
                cancelAfterFirst = stop;
                Assert.ThrowsAny<OperationCanceledException>(() =>
                    engine.RecognizeAsync(request, stop.Token).GetAwaiter().GetResult());
                Assert.Equal(1, calls);
                output.WriteLine("Both tables located and cancellation verified before fixture cleanup.");
            });
        }
        finally { OwnedTestDirectory.Delete(root); }
    }

    private static WindowsOcrService Service(IOcrRecognizer reader) =>
        new(reader, _ => null, _ => null, NullLogger.Instance);

    // Store the source offset in the pixels, independent of the service's crop implementation.
    private static BitmapSource Ramp(int width, int height)
    {
        int[] pixels = new int[width * height];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
            pixels[y * width + x] = width > height ? x : y;
        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4);
        image.Freeze();
        return image;
    }

    private static int Origin(BitmapSource image)
    {
        int[] pixel = [0];
        image.CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, 4, 0);
        return pixel[0] & 0xffffff;
    }

    private sealed class Reader(Func<BitmapSource, RecognizedText> read, int limit = 10000) : IOcrRecognizer
    {
        public bool IsAvailable => true;
        public IReadOnlyList<string> SupportedLanguages => ["en-US"];
        public int MaxImageDimension => limit;
        public Task<RecognizedText?> RecognizeAsync(BitmapSource preparedBitmap,
            string? languageTag, CancellationToken cancellationToken) =>
            Task.FromResult<RecognizedText?>(read(preparedBitmap));
    }

    private sealed class NoDownload : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) => throw new InvalidOperationException("Unexpected model download.");
    }
}
