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
        bool sawCut = false;
        var reader = new Reader(image =>
        {
            int left = Origin(image), right = left + image.PixelWidth;
            var words = new List<RecognizedWord>();
            for (int x = 0; x <= width - 40; x += 50)
            {
                // A cut can fall between two letters, so what is left of a word starts a little inside.
                int start = x < left ? left + 3 : x, end = x + 40 > right ? right - 3 : x + 40;
                if (start >= end) continue;
                sawCut |= end - start < 40;
                words.Add(new(end - start < 40 ? "cut" : $"word{x}", new OcrRect(start - left, 10, end - start, 16)));
            }
            return new RecognizedText("en-US", [new("", words)]);
        }, limit: 3100);
        OcrResult result = await Service(reader).RecognizeAsync(
            OcrRequest.FromBitmap(Ramp(width, 360), searchRotatedOrientations: false));

        Assert.True(sawCut);
        OcrLine line = Assert.Single(result.Lines);
        Assert.Equal(width / 50, line.Words.Count);
        for (int column = 0; column < line.Words.Count; column++)
            Assert.Equal(new OcrWord($"word{column * 50}", new OcrRect(column * 50, 10, 40, 16)), line.Words[column]);
    }

    [Theory]
    [InlineData(1920, 1080, 2)]
    [InlineData(2560, 1440, 3)]
    [InlineData(3840, 2160, 7)]
    [InlineData(7680, 2160, 8)]
    [InlineData(1200, 6000, 5)]
    [InlineData(1537, 40, 1)]
    public void LargeCapture_IsReadInBandsThatCutNoRowInTwo(int width, int height, int bands)
    {
        OcrTile[] tiles = [.. NeuralOcrEngine.Bands(width, height)];

        Assert.Equal(bands, tiles.Length);
        int next = 0;
        foreach (OcrTile tile in tiles)
        {
            Assert.Equal((0, width, 0, width), (tile.Crop.X, tile.Crop.Width, tile.Core.X, tile.Core.Width));
            Assert.Equal(next, tile.Core.Y);
            next += tile.Core.Height;
            // Every row up to 96 pixels tall is whole in one of the two bands that meet at a seam.
            Assert.InRange(tile.Core.Y - tile.Crop.Y, tile.Core.Y == 0 ? 0 : 48, 64);
            Assert.True(tile.Crop.Y + tile.Crop.Height == height
                || tile.Crop.Y + tile.Crop.Height - tile.Core.Y - tile.Core.Height >= 48);
            Assert.True((long)tile.Crop.Width * tile.Crop.Height <= Math.Max(1280 * 1280, 384L * width));
        }
        Assert.Equal(height, next);
    }

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    [InlineData(3840, 2160)]
    [InlineData(7680, 2160)]
    public void TallRow_IsWholeInOneBand(int width, int height)
    {
        int limit = Math.Max(384, 1280 * 1280 / width);
        var random = new Random(width);
        for (int round = 0; round < 500; round++)
        {
            // The rows of a slide, one under another. The boxes of two rows can touch.
            var rows = new List<(int Top, int Bottom)>();
            int y = random.Next(200);
            while (y + random.Next(100, limit) is int bottom && bottom <= height)
            {
                rows.Add((y, bottom));
                y = bottom + random.Next(-20, 200);
            }
            OcrTile[] bands = [.. NeuralOcrEngine.Bands(width, height, rows)];

            Assert.Equal(Enumerable.Range(0, bands.Length).Select(index => bands.Take(index).Sum(band => band.Core.Height)),
                bands.Select(band => band.Core.Y));
            Assert.Equal(height, bands.Sum(band => band.Core.Height));
            Assert.All(bands, band => Assert.InRange(band.Crop.Height, 1, 2 * limit + 64));
            Assert.All(rows, row => Assert.Contains(bands, band =>
                band.Crop.Y <= row.Top && band.Crop.Y + band.Crop.Height >= row.Bottom));
        }
    }

    [Fact]
    public void RowAtTheCut_KeepsItsCellsApartAndEveryWordOnce()
    {
        var upper = new OcrTile(new Int32Rect(0, 0, 1920, 464), new Int32Rect(0, 0, 1920, 400));
        var lower = new OcrTile(new Int32Rect(0, 336, 1920, 464), new Int32Rect(0, 400, 1920, 400));
        var results = new OcrTileResults();
        results.Add(upper,
        [
            // Boxes of one row differ by a pixel or two, so the shared part begins inside this row.
            Cell("합계", 40, 318, 60, 19), Cell("1,284", 300, 316, 60, 18), Cell("87%", 560, 319, 60, 19),
            // Each band finds the center of this cell on its own side of the cut.
            Cell("평균", 40, 391, 60, 17),
            // The lower band reads the first word of this line, but misses the second.
            new OcrLine("최대 642", new OcrRect(300, 410, 320, 18),
                [new OcrWord("최대", new OcrRect(300, 410, 60, 18)), new OcrWord("642", new OcrRect(560, 410, 60, 18))]),
        ]);
        results.Add(lower,
        [
            Cell("평균", 40, 392 - 336, 60, 17), Cell("최대", 300, 410 - 336, 60, 18),
            // The upper edge of this band cuts these cells of the row above.
            Cell("하계", 40, 0, 60, 3), Cell("81%", 560, 0, 60, 4),
        ]);

        Assert.Equal(["합계", "1,284", "87%", "평균", "최대", "642"], results.Finish().Select(line => line.Text));
    }

    [Theory]
    [InlineData(1, "1,284 요약 87% Roadmap|비고")]
    [InlineData(.1, "1,|284|요약|87%|Roadmap|비고")] // The cells of a table.
    public void TallRowReadWordByWord_IsOneLine(double scale, string expected)
    {
        OcrLine Word(string text, double x, double y, double width, double height) =>
            Cell(text, x * scale, y * scale, width * scale, height * scale);
        var results = new OcrTileResults();
        // The boxes the detector gave for a 260-pixel title.
        results.Add(new OcrTile(new Int32Rect(0, 0, 3840, 446), new Int32Rect(0, 0, 3840, 393)),
        [
            Word("요약", 1011, 35, 562, 303), Word("Roadmap", 2248, 56, 1033, 302), Word("1,", 170, 64, 309, 282),
            Word("284", 403, 65, 509, 268), Word("87%", 1682, 67, 465, 253), Word("비고", 3480, 60, 300, 290),
        ]);

        IReadOnlyList<OcrLine> lines = results.Finish();

        Assert.Equal(expected, string.Join("|", lines.Select(line => line.Text)));
        Assert.All(lines, line => Assert.Equal(line.Text, string.Join(" ", line.Words.Select(word => word.Text))));
        Assert.Equal(3281 * scale, lines[^2].Bounds.Right, 3);
    }

    private static OcrLine Cell(string text, double x, double y, double width, double height)
    {
        var bounds = new OcrRect(x, y, width, height);
        return new OcrLine(text, bounds, [new OcrWord(text, bounds)]);
    }

    [Theory]
    [InlineData(4200, 15000)] // A scroll of a window on a 4K monitor.
    [InlineData(9900, 12000)]
    public void OversizedScroll_KeepsItsRowsWholeForWindows(int width, int height) =>
        Assert.All(OcrTile.Split(width, height, 10000, 3200), tile => Assert.Equal((0, width), (tile.Crop.X, tile.Crop.Width)));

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

    /// <summary>Reading a 1920-pixel capture in two halves lost or doubled the middle of 181 of 450 such rows.</summary>
    [NeuralOcrLiveFact]
    public void LongWordAcrossTheMiddleOfAWideCapture_IsReadWhole() => WithEngine(engine =>
    {
        foreach ((string text, string font) in new[]
        {
            (@"C:\Users\sample\AppData\Local\Programs\MyCapture\artifacts\release", "Consolas"),
            ("RegistrationTimestampOffsetCompensationHandlerFactory", "Segoe UI"),
            ("대한민국중소벤처기업부소상공인시장진흥공단지원사업안내", "Malgun Gothic"),
            ("녹화한 영상을 원하는 길이로 자르고 다른 창에서 이어 붙여 저장합니다", "Malgun Gothic"),
        })
        foreach (double part in new[] { .2, .5, .8 })
        {
            BitmapSource capture = Draw(1920, 300, [(text, 960 - Shape(text, font, 16).Width * part, 140)], font, 16);
            string read = Plain(Read(engine, capture).Text);
            int edits = OcrCommercialCorpusData.EditDistance(Plain(text), read);
            output.WriteLine($"{edits} {read}");
            Assert.True(edits <= 1, $"{part:P0}: {read}");
        }
    });

    /// <summary>At the scale small text needs, a title is cut by a band or read word by word in the wrong order.</summary>
    [NeuralOcrLiveFact]
    public void TitlesOnALargeCapture_AreReadWholeAndInOrder() => WithEngine(engine =>
    {
        string[] words = ["분기", "실적", "요약", "2026", "Release", "보고서", "매출", "87%", "Design", "System", "목표", "Roadmap", "Windows"];
        foreach ((int width, int height, int size) in new[] { (1920, 1080, 96), (3840, 2160, 130), (3840, 2160, 260) })
        {
            double pitch = size * 1.6;
            string[] rows = Rows(width, (int)(height / pitch), size, words, seed: 1);
            OcrResult result = Read(engine, Draw(width, height, [.. rows.Select((row, index) => (row, 60d + index % 3 * 40, (index + .1) * pitch))],
                "Malgun Gothic", size));
            string truth = Plain(string.Concat(rows)), read = Plain(result.Text);
            int edits = OcrCommercialCorpusData.EditDistance(truth, read);
            output.WriteLine($"{width}x{height} {size}px: {edits}/{truth.Length}, lines {result.Lines.Count}/{rows.Length}: {read}");
            Assert.True(edits <= Math.Max(1, truth.Length / 50), read);
        }
    });

    /// <summary>The angle model takes some long upright rows for upside-down ones, and such a row was missing.</summary>
    [NeuralOcrLiveFact]
    public void UprightRowTakenForUpsideDown_IsStillRead()
    {
        int turned = 0;
        WithEngine(engine =>
        {
            string[] words = ["녹화한", "표준", "영상을", "길이로", "창에서", "저장합니다", "2026-12-22", "지정", "이어", "1,284,300", "라이브러리에서", "settings"];
            string[] rows = Rows(2560, 24, 30, words, seed: 1);
            OcrResult result = Read(engine, Draw(2560, 1440, [.. rows.Select((row, index) => (row, 60d + index % 5 * 30, index * 60d + 12))],
                "Malgun Gothic", 30));
            output.WriteLine($"{turned} rows were taken for upside-down ones.");
            Assert.True(turned > 0);
            for (int index = 0; index < rows.Length; index++)
            {
                string read = Plain(string.Concat(result.Lines.Where(line => (int)((line.Bounds.Y + line.Bounds.Height / 2) / 60) == index)
                    .Select(line => line.Text)));
                int edits = OcrCommercialCorpusData.EditDistance(Plain(rows[index]), read);
                Assert.True(edits <= Plain(rows[index]).Length / 10, $"{index}: {read}");
            }
        }, raw => turned += raw.TextBlocks.Count(block => block.AngleIndex == 1 && block.AngleScore >= NeuralOcrEngine.CreateOptions().ClsThresh));
    }

    private static void WithEngine(Action<NeuralOcrEngine> body, Action<RapidOcrNet.OcrResult>? observed = null)
    {
        string root = OwnedTestDirectory.Create("ocr-large-");
        try
        {
            var paths = NeuralOcrEngineLiveTests.CopyModelsToIsolatedProfile(
                Environment.GetEnvironmentVariable(NeuralOcrLiveFactAttribute.ModelsVariable)!, root);
            using var http = new HttpClient(new NoDownload());
            var store = new OcrModelStore(paths, http, NullLogger.Instance);
            using var engine = new NeuralOcrEngine(store, NullLogger<NeuralOcrEngine>.Instance, wholeResultObserved: observed);
            engine.ModelVerificationTask.GetAwaiter().GetResult();
            Assert.True(engine.TryInitialize());
            StaTestHost.Run(() => body(engine));
        }
        finally { OwnedTestDirectory.Delete(root); }
    }

    private static OcrResult Read(NeuralOcrEngine engine, BitmapSource capture) => engine.RecognizeAsync(
        OcrRequest.FromBitmap(capture, enhanceContrast: true, useNeuralModel: true), CancellationToken.None).GetAwaiter().GetResult();

    private static FormattedText Shape(string text, string font, double size) => new(text, CultureInfo.GetCultureInfo("ko-KR"),
        FlowDirection.LeftToRight, new Typeface(font), size, Brushes.Black, 1);

    /// <summary>Rows of random words that nearly fill the width.</summary>
    private static string[] Rows(int width, int count, double size, string[] words, int seed)
    {
        var random = new Random(seed);
        return [.. Enumerable.Range(0, count).Select(_ =>
        {
            string row = "";
            while (row + " " + words[random.Next(words.Length)] is string next && Shape(next, "Malgun Gothic", size).Width < width - 260) row = next;
            return row.Trim();
        })];
    }

    private static BitmapSource Draw(int width, int height, (string Text, double X, double Y)[] rows, string font, double size)
    {
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            foreach ((string text, double x, double y) in rows) dc.DrawText(Shape(text, font, size), new Point(Math.Round(x), Math.Round(y)));
        }
        var capture = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        capture.Render(visual);
        capture.Freeze();
        return capture;
    }

    private static string Plain(string text) => string.Concat(text.Where(character => !char.IsWhiteSpace(character)));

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
