using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Recording;
using MyCapture.Core.Recording;
using MyCapture.Platform.Recording;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class GifExportEngineTests
{
    private static readonly GifEngineOptions SoftwareFourThreads = new() { PreferHardwareDecode = false, WorkerThreads = 4 };

    [Fact]
    public void AreaScaler_KeepsFlatColoursAndAveragesCoveredPixels()
    {
        byte[] flat = Solid(7, 5, 10, 200, 90);
        byte[] flatScaled = BgraFrameScaler.Downscale(flat, 7, 5, 28, 3, 2);
        for (int offset = 0; offset < flatScaled.Length; offset += 4)
        {
            Assert.Equal([10, 200, 90, 255], flatScaled[offset..(offset + 4)]);
        }

        // 4x2 -> 2x1: each output pixel is the exact mean of a 2x2 block.
        byte[] blocks =
        [
            0, 0, 0, 0, 100, 100, 100, 0, 10, 20, 30, 0, 30, 40, 50, 0,
            200, 200, 200, 0, 100, 100, 100, 0, 50, 60, 70, 0, 70, 80, 90, 0,
        ];
        byte[] halved = BgraFrameScaler.Downscale(blocks, 4, 2, 16, 2, 1);
        Assert.Equal([100, 100, 100, 255, 40, 50, 60, 255], halved);

        // A 3 -> 2 reduction weights the shared middle pixel by half for both outputs.
        byte[] row = [0, 0, 0, 0, 90, 90, 90, 0, 180, 180, 180, 0];
        byte[] twoThirds = BgraFrameScaler.Downscale(row, 3, 1, 12, 2, 1);
        Assert.Equal([30, 30, 30, 255, 150, 150, 150, 255], twoThirds);

        Assert.All(BgraFrameScaler.Contributions(1920, 640), cell => Assert.Equal(4096, cell.Weights.Sum()));
        Assert.Throws<ArgumentOutOfRangeException>(() => BgraFrameScaler.Downscale(flat, 7, 5, 28, 8, 5));
    }

    [Fact]
    public void BypassedFrame_EncodesIdenticallyToComposedFrame() => RunSta(() =>
    {
        const int width = 64;
        const int height = 36;
        byte[] noise = Noise(width, height, seed: 7, alpha: 0);
        var request = new VideoFrameRenderRequest("unused.mp4", 0, 1000, 10, width, height, width, height, [], []);
        var layers = new Dictionary<Guid, BitmapSource>();
        Assert.True(VideoFrameRenderPipeline.CanBypassComposition(request, layers, width, height, 500));

        var compositor = new VideoFrameCompositor(width, height);
        BitmapSource composed = compositor.Compose(request, layers, noise, width, height, width * 4, 500);
        byte[] composedPixels = Pixels(composed);
        for (int offset = 0; offset < noise.Length; offset += 4)
        {
            Assert.Equal(noise[offset..(offset + 3)], composedPixels[offset..(offset + 3)]);
            Assert.Equal(255, composedPixels[offset + 3]);
        }

        VideoFrameCompositor? unused = null;
        byte[] bypassed = GifExportEngine.ComposeOutputFrame(
            new GifSourceFrame(noise, width, height, width * 4), request, layers, 500, ref unused);
        Assert.Null(unused);
        Assert.Equal(composedPixels, bypassed);

        // The writer encodes every image from BGRA32, so the composed bitmap and the bypassed
        // pixels give the same GIF bytes.
        Assert.Equal(WriteSingleFrame(width, height, writer => writer.AddFrame(composed, 10)),
            WriteSingleFrame(width, height, writer => writer.AddFrame(bypassed, width * 4, 10)));
    });

    [Fact]
    public void LayerFrame_ComposesExactlyLikeTheExistingRenderer() => RunSta(() =>
    {
        const int width = 160;
        const int height = 90;
        byte[] noise = Noise(width, height, seed: 3, alpha: 0);
        var overlay = new TimedTextOverlay { Text = "LAYER", StartMs = 0, EndMs = 1000, Placement = VideoTextPlacement.Bottom };
        var layer = new FrameEditLayer { StartMs = 0, EndMs = 1000, OverlayPngBase64 = RedSquarePng(40, 40), Bounds = new(0.5, 0.1, 0.25, 0.25) };
        var request = new VideoFrameRenderRequest("unused.mp4", 0, 1000, 10, width, height, 320, 180, [overlay], [layer]);
        IReadOnlyDictionary<Guid, BitmapSource> bitmaps = FrameEditLayerRenderer.Decode([layer]);
        Assert.False(VideoFrameRenderPipeline.CanBypassComposition(request, bitmaps, width, height, 500));
        Assert.True(VideoFrameRenderPipeline.CanBypassComposition(request, bitmaps, width, height, 1000));

        BitmapSource source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, noise, width * 4);
        BitmapSource expected = VideoFrameRenderPipeline.RenderFrame(
            source, width, height, 320, 180, [overlay], [layer], bitmaps, 500);
        var compositor = new VideoFrameCompositor(width, height);
        BitmapSource actual = compositor.Compose(request, bitmaps, noise, width, height, width * 4, 500);
        Assert.Equal(Pixels(expected), Pixels(actual));

        VideoFrameCompositor? workerCompositor = null;
        byte[] composedPixels = GifExportEngine.ComposeOutputFrame(
            new GifSourceFrame(noise, width, height, width * 4), request, bitmaps, 500, ref workerCompositor);
        Assert.NotNull(workerCompositor);
        Assert.Equal(Pixels(expected), composedPixels);
    });

    [Theory]
    [InlineData(960, 1.0, (int)GifImageEncoder.Wic)]
    [InlineData(480, 2.0, (int)GifImageEncoder.Wic)]
    [InlineData(960, 1.0, (int)GifImageEncoder.Screen)]
    [InlineData(480, 2.0, (int)GifImageEncoder.Screen)]
    public void ParallelEngine_MatchesTheSequentialPipelineByteForByte(int preset, double speed, int imageEncoder) => RunSta(() =>
    {
        var encoder = (GifImageEncoder)imageEncoder;
        string root = OwnedTestDirectory.Create("mycapture-gif-engine-");
        try
        {
            RecordingResult recording = EncodeMovingClip(Path.Combine(root, "source.mp4"), 320, 180, 10, 12);
            VideoEditDocument document = EditedDocument(recording);
            GifExportQuality quality = preset == 960 ? GifExportQuality.Standard : GifExportQuality.Smallest;

            // With the original software RGB converter the only differences left are parallel
            // encoding, per-frame composition bypass and worker composition: none may change a byte.
            byte[] legacy = LegacySequentialGif(recording, document, quality, speed, encoder);
            if (encoder == GifImageEncoder.Wic)
            {
                // The original pipeline encoded with WPF; the direct WIC encoder writes the same file.
                Assert.Equal(LegacySequentialGif(recording, document, quality, speed, GifImageEncoder.Wpf), legacy);
            }

            foreach (int threads in new[] { 1, 4 })
            {
                string path = Path.Combine(root, $"engine-{threads}.gif");
                int frames = AnimatedGifExporter.ExportCore(
                    recording, document, path, null, default, speed, quality, null,
                    new GifEngineOptions { PreferHardwareDecode = false, DecodeNv12 = false, WorkerThreads = threads, Encoder = encoder },
                    NullLogger.Instance, out GifRenderStatistics statistics);
                Assert.Equal("software", statistics.FrameSource);
                Assert.Equal(threads, statistics.WorkerThreads);
                Assert.Equal(legacy, File.ReadAllBytes(path));
                Assert.Equal(statistics.Frames, frames);
                Assert.Equal(DecodeFrameCount(path), statistics.Images);
                Assert.InRange(statistics.Images, 1, frames);

                // Frames without text or layer were encoded on the workers, layered ones were not.
                Assert.InRange(statistics.PreEncodedImages, 1, frames - 1);
                Assert.Equal(statistics.WorkerEncodes, statistics.PreEncodedImages);
            }

            // Encoding everything on the calling thread, or WIC's bytes with WPF, changes nothing.
            var onCaller = new List<(string Name, GifEngineOptions Options)>
            {
                ("caller", new GifEngineOptions { EncodeOnWorkers = false, Encoder = encoder }),
            };
            if (encoder == GifImageEncoder.Wic)
            {
                onCaller.Add(("wpf", new GifEngineOptions { Encoder = GifImageEncoder.Wpf }));
            }

            foreach ((string name, GifEngineOptions options) in onCaller)
            {
                string path = Path.Combine(root, $"engine-{name}.gif");
                _ = AnimatedGifExporter.ExportCore(
                    recording, document, path, null, default, speed, quality, null,
                    options, NullLogger.Instance, out GifRenderStatistics statistics);
                Assert.Equal(legacy, File.ReadAllBytes(path));
                Assert.Equal(0, statistics.PreEncodedImages);
                Assert.Equal(0, statistics.WorkerEncodes);
            }

            // The production default — GPU decode when available, NV12 read back and converted
            // on the workers — reproduces the original bytes as well.
            string production = Path.Combine(root, "production.gif");
            if (encoder == GifEngineOptions.Default.Encoder)
            {
                _ = AnimatedGifExporter.Export(recording, document, production, playbackSpeed: speed, quality: quality);
            }
            else
            {
                _ = AnimatedGifExporter.ExportCore(
                    recording, document, production, null, default, speed, quality, null,
                    new GifEngineOptions { Encoder = encoder }, NullLogger.Instance, out _);
            }

            Assert.Equal(legacy, File.ReadAllBytes(production));
        }
        finally
        {
            OwnedTestDirectory.Delete(root);
        }
    });

    /// <summary>
    /// Regression for an intermittent mismatch and native heap corruption (0xC0000374): when
    /// composition and GIF encoding ran on several STA worker threads, roughly one export in 600
    /// under load produced a different palette for a frame or crashed the process. WPF imaging
    /// now stays on the calling thread and only WPF-free conversion runs in parallel. Every frame
    /// carries a frame layer and some carry text; repeated four-worker exports must equal a
    /// single-worker export byte for byte. Set MYCAPTURE_GIF_STRESS=1 for a 300-export run.
    /// </summary>
    [Theory]
    [InlineData((int)GifImageEncoder.Wic)]
    [InlineData((int)GifImageEncoder.Screen)]
    public void ParallelEngine_RepeatedLayerExportsStayByteIdentical(int imageEncoder) => RunSta(() =>
    {
        var encoder = (GifImageEncoder)imageEncoder;
        string root = OwnedTestDirectory.Create("mycapture-gif-determinism-");
        try
        {
            RecordingResult recording = EncodeMovingClip(Path.Combine(root, "source.mp4"), 320, 180, 10, 12);
            VideoEditDocument document = VideoEditDocument.CreateFor(recording.Width, recording.Height, recording.DurationMs);
            document.FrameEditLayers.Add(new FrameEditLayer
            {
                StartMs = 0,
                EndMs = recording.DurationMs,
                OverlayPngBase64 = RedSquarePng(40, 40),
                Bounds = new(0.55, 0.1, 0.25, 0.25),
            });
            document.TextOverlays.Add(new TimedTextOverlay { Text = "LAYER", StartMs = 300, EndMs = 900 });
            var single = new GifEngineOptions { PreferHardwareDecode = false, DecodeNv12 = false, WorkerThreads = 1, Encoder = encoder };
            var parallel = single with { WorkerThreads = 4 };
            string referencePath = Path.Combine(root, "single.gif");
            _ = AnimatedGifExporter.ExportCore(
                recording, document, referencePath, null, default, 1.0, GifExportQuality.Smallest, null,
                single, NullLogger.Instance, out _);
            byte[] reference = File.ReadAllBytes(referencePath);
            Assert.Equal(reference, LegacySequentialGif(recording, document, GifExportQuality.Smallest, 1.0, encoder));

            int exports = Environment.GetEnvironmentVariable("MYCAPTURE_GIF_STRESS") == "1" ? 300 : 12;
            string path = Path.Combine(root, "parallel.gif");
            for (int export = 0; export < exports; export++)
            {
                _ = AnimatedGifExporter.ExportCore(
                    recording, document, path, null, default, 1.0, GifExportQuality.Smallest, null,
                    parallel, NullLogger.Instance, out _);
                Assert.True(
                    reference.AsSpan().SequenceEqual(File.ReadAllBytes(path)),
                    $"Parallel export {export + 1} of {exports} differed from the single-thread export.");
            }
        }
        finally
        {
            OwnedTestDirectory.Delete(root);
        }
    });

    /// <summary>
    /// Worker encoding over cached frames, where every source buffer is known: frames with
    /// nothing drawn over them are encoded on the workers except repeats the writer will merge,
    /// a texted frame is composed and encoded on the calling thread, and the file equals the one
    /// encoded there, by WPF for the platform codec.
    /// </summary>
    [Theory]
    [InlineData((int)GifFrameDifferencing.ErrorBounded, 4, 3, (int)GifImageEncoder.Wic)]
    [InlineData((int)GifFrameDifferencing.MergeIdentical, 4, 3, (int)GifImageEncoder.Wic)]
    [InlineData((int)GifFrameDifferencing.None, 7, 7, (int)GifImageEncoder.Wic)]
    [InlineData((int)GifFrameDifferencing.ErrorBounded, 4, 3, (int)GifImageEncoder.Screen)]
    [InlineData((int)GifFrameDifferencing.MergeIdentical, 4, 3, (int)GifImageEncoder.Screen)]
    [InlineData((int)GifFrameDifferencing.None, 7, 7, (int)GifImageEncoder.Screen)]
    public void CachedFrames_WorkersEncodeOnlyFramesTheWriterWillWrite(int differencing, int workerEncodes, int preEncoded, int imageEncoder) => RunSta(() =>
    {
        var mode = (GifFrameDifferencing)differencing;
        var encoder = (GifImageEncoder)imageEncoder;
        const int width = 96;
        const int height = 54;
        string root = OwnedTestDirectory.Create("mycapture-gif-candidates-");
        try
        {
            // Never opened: every frame comes from the decoded cache.
            string source = Path.Combine(root, "placeholder.mp4");
            File.WriteAllBytes(source, [0]);
            byte[] a = Noise(width, height, seed: 1, alpha: 255);
            byte[] b = Noise(width, height, seed: 2, alpha: 255);
            byte[] c = Noise(width, height, seed: 3, alpha: 255);
            byte[] bgrx = (byte[])b.Clone();
            for (int offset = 3; offset < bgrx.Length; offset += 4)
            {
                bgrx[offset] = 0;
            }

            GifSourceFrame[] frames =
            [
                Opaque(a),                  // 0 encoded
                Opaque(a),                  // 1 same buffer: skipped, merges
                Opaque((byte[])a.Clone()),  // 2 equal copy: skipped, merges
                Opaque(b),                  // 3 encoded
                new(bgrx, width, height, width * 4), // 4 other source, same output: encoded, merges
                Opaque(c),                  // 5 texted: composed and encoded on the calling thread
                Opaque(c),                  // 6 encoded (differs from the texted frame)
                Opaque((byte[])c.Clone()),  // 7 equal copy: skipped, merges
            ];
            double[] times = Enumerable.Range(0, frames.Length).Select(index => index * 100.0).ToArray();
            var overlay = new TimedTextOverlay { Text = "TEXT", StartMs = 500, EndMs = 600, Placement = VideoTextPlacement.Center };
            var plan = new GifRenderPlan(
                new VideoFrameRenderRequest(source, 0, 800, 10, width, height, width, height, [overlay], []),
                width,
                height,
                times,
                Enumerable.Repeat(10, frames.Length).ToArray());

            GifEngineOptions onCaller = encoder == GifImageEncoder.Wic
                ? new GifEngineOptions { Encoder = GifImageEncoder.Wpf, WorkerThreads = 1 }
                : new GifEngineOptions { Encoder = encoder, WorkerThreads = 1, EncodeOnWorkers = false };
            byte[] reference = RenderCached(onCaller, out GifRenderStatistics caller);
            Assert.Equal(0, caller.WorkerEncodes);
            foreach (int threads in new[] { 1, 4 })
            {
                byte[] actual = RenderCached(new GifEngineOptions { Encoder = encoder, WorkerThreads = threads }, out GifRenderStatistics statistics);
                Assert.Equal("cache-decoded", statistics.FrameSource);
                Assert.Equal(reference, actual);
                Assert.Equal(workerEncodes, statistics.WorkerEncodes);
                Assert.Equal(preEncoded, statistics.PreEncodedImages);
                Assert.Equal(caller.Images, statistics.Images);
            }

            byte[] RenderCached(GifEngineOptions options, out GifRenderStatistics statistics)
            {
                var cache = new GifFrameCache(decodedBudgetBytes: 64L * 1024 * 1024, encodedBudgetBytes: 0);
                cache.StoreDecoded(width, height, times, frames);
                using var stream = new MemoryStream();
                using (var writer = new AnimatedGifWriter(stream, width, height, 10, 0, leaveOpen: true, mode, options.Encoder))
                {
                    statistics = GifExportEngine.Render(plan, writer, cache, options with { Differencing = mode }, NullLogger.Instance, null, default);
                    writer.Complete();
                }

                return stream.ToArray();
            }
        }
        finally
        {
            OwnedTestDirectory.Delete(root);
        }

        static GifSourceFrame Opaque(byte[] pixels) => new(pixels, width, height, width * 4, Opaque: true);
    });

    /// <summary>
    /// Repeated production exports with the GIF encodes running on four pixel workers while the
    /// calling thread composes text and layer frames with WPF must equal the WPF-encoded file
    /// byte for byte. Set MYCAPTURE_GIF_STRESS=1 for a 1,000-export run.
    /// </summary>
    [Fact]
    public void ParallelEngine_WorkerEncodedExportsMatchTheWpfPathUnderRepetition() => AssertRepeatedExportsMatch(
        new GifEngineOptions { PreferHardwareDecode = false, WorkerThreads = 1, Encoder = GifImageEncoder.Wpf },
        new GifEngineOptions { WorkerThreads = 4, Encoder = GifImageEncoder.Wic });

    /// <summary>The same for the default encoder, against its exports made on the calling thread alone.</summary>
    [Fact]
    public void ParallelEngine_DefaultExportsMatchTheCallersThreadUnderRepetition() => AssertRepeatedExportsMatch(
        new GifEngineOptions { PreferHardwareDecode = false, WorkerThreads = 1, EncodeOnWorkers = false },
        new GifEngineOptions { WorkerThreads = 4 });

    private static void AssertRepeatedExportsMatch(GifEngineOptions onCaller, GifEngineOptions onWorkers) => BenchmarkSta.Run(() =>
    {
        string root = OwnedTestDirectory.Create("mycapture-gif-worker-encode-");
        try
        {
            RecordingResult recording = EncodeMovingClip(Path.Combine(root, "source.mp4"), 640, 360, 10, 12);
            VideoEditDocument document = EditedDocument(recording);
            string referencePath = Path.Combine(root, "reference.gif");
            _ = AnimatedGifExporter.ExportCore(
                recording, document, referencePath, null, default, 1.0, GifExportQuality.Standard, null,
                onCaller, NullLogger.Instance, out _);
            byte[] reference = File.ReadAllBytes(referencePath);

            int exports = Environment.GetEnvironmentVariable("MYCAPTURE_GIF_STRESS") == "1" ? 1_000 : 6;
            string path = Path.Combine(root, "workers.gif");
            int workerEncodes = 0;
            for (int export = 0; export < exports; export++)
            {
                _ = AnimatedGifExporter.ExportCore(
                    recording, document, path, null, default, 1.0, GifExportQuality.Standard, null,
                    onWorkers, NullLogger.Instance, out GifRenderStatistics statistics);
                Assert.True(
                    reference.AsSpan().SequenceEqual(File.ReadAllBytes(path)),
                    $"Worker-encoded export {export + 1} of {exports} differed from the {onCaller.Encoder} export of the calling thread.");
                Assert.True(statistics.PreEncodedImages > 0, "No image was encoded on the pixel workers.");
                workerEncodes += statistics.WorkerEncodes;
            }

            Assert.Equal(0, WicGifFrameEncoder.Failures);
            Assert.Equal(0, GifScreenQuantizer.Failures);
            Assert.True(workerEncodes >= exports, $"{workerEncodes} worker encodes in {exports} exports.");
        }
        finally
        {
            OwnedTestDirectory.Delete(root);
        }
    });

    [Fact]
    public void SameSourceFrame_ComparesLayoutAndPixels()
    {
        byte[] pixels = [1, 2, 3, 4, 5, 6, 7, 8];
        var frame = new GifSourceFrame(pixels, 2, 1, 8, Opaque: true);
        Assert.True(GifExportEngine.SameSourceFrame(frame, frame));
        Assert.True(GifExportEngine.SameSourceFrame(frame, frame with { Pixels = (byte[])pixels.Clone() }));
        Assert.False(GifExportEngine.SameSourceFrame(frame, frame with { Pixels = [1, 2, 3, 4, 5, 6, 7, 9] }));
        Assert.False(GifExportEngine.SameSourceFrame(frame, frame with { Opaque = false }));
        Assert.False(GifExportEngine.SameSourceFrame(frame, frame with { Width = 1, Stride = 8 }));
        Assert.False(GifExportEngine.SameSourceFrame(frame, frame with { Format = DecodedVideoPixelFormat.Nv12 }));
        Assert.False(GifExportEngine.SameSourceFrame(frame, frame with { Yuv = new VideoYuvEncoding(true, false) }));
    }

    [Fact]
    public void Engine_KeepsWpfWorkOnTheCallingStaThread()
    {
        string root = OwnedTestDirectory.Create("mycapture-gif-sta-");
        try
        {
            RecordingResult recording = EncodeMovingClip(Path.Combine(root, "source.mp4"), 160, 90, 10, 3);
            VideoEditDocument document = VideoEditDocument.CreateFor(160, 90, recording.DurationMs);
            string destination = Path.Combine(root, "mta.gif");
            Exception? failure = null;
            var thread = WpfTestThread.Create(() =>
            {
                try
                {
                    _ = AnimatedGifExporter.Export(recording, document, destination);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
            thread.Join();
            Assert.IsType<InvalidOperationException>(failure);
            Assert.False(File.Exists(destination));
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
            Assert.Equal(0, GifExportEngine.LiveWorkerThreads);
        }
        finally
        {
            OwnedTestDirectory.Delete(root);
        }
    }

    [Fact]
    public void Nv12Engine_GivesIdenticalGifsForHardwareAndSoftwareDecode() => RunSta(() =>
    {
        string root = OwnedTestDirectory.Create("mycapture-gif-nv12-");
        try
        {
            RecordingResult recording = EncodeMovingClip(Path.Combine(root, "source.mp4"), 1280, 720, 30, 15);
            VideoEditDocument document = EditedDocument(recording);
            string hardware = Path.Combine(root, "hardware.gif");
            string software = Path.Combine(root, "software.gif");
            _ = AnimatedGifExporter.ExportCore(
                recording, document, hardware, null, default, 1.0, GifExportQuality.Compact, null,
                GifEngineOptions.Default, NullLogger.Instance, out GifRenderStatistics hardwareRun);
            _ = AnimatedGifExporter.ExportCore(
                recording, document, software, null, default, 1.0, GifExportQuality.Compact, null,
                SoftwareFourThreads, NullLogger.Instance, out GifRenderStatistics softwareRun);
            Assert.Contains(hardwareRun.FrameSource, new[] { "hardware", "software" });
            Assert.Equal("software", softwareRun.FrameSource);
            Assert.Equal(File.ReadAllBytes(software), File.ReadAllBytes(hardware));
        }
        finally
        {
            OwnedTestDirectory.Delete(root);
        }
    });

    [Theory]
    [InlineData(320, 180)]
    [InlineData(1280, 720)]
    public void Nv12Converter_MatchesTheSoftwareColourConverter(int width, int height)
    {
        string root = OwnedTestDirectory.Create("mycapture-nv12-colour-");
        try
        {
            string source = Path.Combine(root, "source.mp4");
            _ = EncodeMovingClip(source, width, height, 10, 6);
            using var rgb = new MediaFoundationVideoFrameReader(source);
            using var software = new MediaFoundationVideoFrameReader(
                source, new MediaFoundationVideoFrameReaderOptions { OutputFormat = DecodedVideoPixelFormat.Nv12 });
            using var hardware = new MediaFoundationVideoFrameReader(
                source,
                new MediaFoundationVideoFrameReaderOptions { PreferHardwareDecode = true, OutputFormat = DecodedVideoPixelFormat.Nv12 });
            Assert.Equal(DecodedVideoPixelFormat.Nv12, software.OutputFormat);
            Assert.Equal(height >= 720, software.YuvEncoding.Bt709);
            for (int index = 0; index < 6; index++)
            {
                DecodedVideoFrame expected = rgb.ReadFrameAt(index * 100.0);
                DecodedVideoFrame nv12 = software.ReadFrameAt(index * 100.0);
                DecodedVideoFrame gpu = hardware.ReadFrameAt(index * 100.0);
                Assert.Equal(DecodedVideoPixelFormat.Nv12, nv12.Format);
                Assert.Equal((width, height, width), (nv12.Width, nv12.Height, nv12.Stride));
                Assert.Equal((width * height) + (width * height / 2), nv12.Pixels.Length);

                // H.264 decoding is bit-exact, so GPU and CPU decode agree byte for byte.
                Assert.Equal(nv12.Pixels, gpu.Pixels);
                // The integer converter reproduces the Media Foundation software converter exactly.
                byte[] converted = Nv12FrameConverter.ToBgra(nv12.Pixels, width, height, software.YuvEncoding, width, height);
                double difference = MeanAbsoluteDifference(expected.Pixels, converted);
                Assert.True(difference == 0, $"NV12 conversion drifted from the system converter by {difference:F4} at frame {index}.");

                // The fused 2x path equals full-size conversion followed by a 2x area average.
                byte[] halved = Nv12FrameConverter.ToBgra(nv12.Pixels, width, height, software.YuvEncoding, width / 2, height / 2);
                Assert.Equal(BgraFrameScaler.Downscale(converted, width, height, width * 4, width / 2, height / 2), halved);
            }
        }
        finally
        {
            OwnedTestDirectory.Delete(root);
        }
    }

    [Fact]
    public void Nv12Converter_UsesStudioRangeMatricesAndAveragesWhenHalving()
    {
        Assert.Equal(new Nv12FrameConverter.Coefficients(16, 298, 459, 55, 136, 541), Nv12FrameConverter.Coefficients.For(new VideoYuvEncoding(true, false)));
        Assert.Equal(new Nv12FrameConverter.Coefficients(16, 298, 409, 100, 208, 516), Nv12FrameConverter.Coefficients.For(new VideoYuvEncoding(false, false)));

        // Studio-range black, white and BT.709 / BT.601 primaries.
        Assert.Equal([0, 0, 0, 255], Convert1x1(16, 128, 128, bt709: true));
        Assert.Equal([255, 255, 255, 255], Convert1x1(235, 128, 128, bt709: true));
        AssertNear([0, 0, 255], Convert1x1(63, 102, 240, bt709: true));
        AssertNear([0, 0, 255], Convert1x1(81, 90, 240, bt709: false));
        AssertNear([255, 0, 0], Convert1x1(41, 240, 110, bt709: false));

        // A 4x2 frame halves to 2x1: the luma of each 2x2 block is averaged with its chroma pair.
        byte[] nv12 = [16, 16, 235, 235, 16, 16, 235, 235, 128, 128, 128, 128];
        byte[] halved = Nv12FrameConverter.ToBgra(nv12, 4, 2, new VideoYuvEncoding(true, false), 2, 1);
        Assert.Equal([0, 0, 0, 255, 255, 255, 255, 255], halved);
        byte[] mixed = [16, 235, 16, 235, 235, 16, 235, 16, 128, 128, 128, 128];
        byte[] grey = Nv12FrameConverter.ToBgra(mixed, 4, 2, new VideoYuvEncoding(false, false), 2, 1);
        Assert.All(grey.Where((_, index) => index % 4 != 3), channel => Assert.InRange(channel, 127, 128));

        static byte[] Convert1x1(byte y, byte u, byte v, bool bt709) =>
            Nv12FrameConverter.ToBgra([y, y, y, y, u, v], 2, 2, new VideoYuvEncoding(bt709, false), 2, 2)[..4];

        static void AssertNear(byte[] expectedBgr, byte[] actual)
        {
            for (int channel = 0; channel < 3; channel++)
            {
                Assert.InRange(actual[channel], Math.Max(0, expectedBgr[channel] - 2), Math.Min(255, expectedBgr[channel] + 2));
            }
        }
    }

    [Fact]
    public void Session_ReusesFramesAcrossPresetsAndMatchesOneShotExports() => RunSta(() =>
    {
        string root = OwnedTestDirectory.Create("mycapture-gif-session-");
        try
        {
            RecordingResult recording = EncodeMovingClip(Path.Combine(root, "source.mp4"), 1280, 720, 30, 30);
            VideoEditDocument document = EditedDocument(recording);
            using var session = new GifExportSession(recording, document);
            var steps = new (GifExportQuality Quality, double Speed, string ExpectedSource)[]
            {
                (GifExportQuality.Standard, 1.0, "decode"),
                (GifExportQuality.Compact, 1.0, "cache-decoded"),
                (GifExportQuality.Smallest, 1.0, "cache-decoded"),
                (GifExportQuality.Standard, 2.0, "cache-encoded"),
                (GifExportQuality.Standard, 1.0, "cache-encoded"),
            };

            for (int step = 0; step < steps.Length; step++)
            {
                (GifExportQuality quality, double speed, string expected) = steps[step];
                string viaSession = Path.Combine(root, $"session-{step}.gif");
                string oneShot = Path.Combine(root, $"oneshot-{step}.gif");
                int frames = session.Export(viaSession, quality, speed);
                GifRenderStatistics statistics = session.LastStatistics!;
                if (expected == "decode")
                {
                    Assert.Contains(statistics.FrameSource, new[] { "hardware", "software" });
                    Assert.True(statistics.DecodedFrames > 0);
                }
                else
                {
                    Assert.Equal(expected, statistics.FrameSource);
                    Assert.Equal(0, statistics.DecodedFrames);
                }

                _ = AnimatedGifExporter.Export(recording, document, oneShot, playbackSpeed: speed, quality: quality);
                Assert.Equal(File.ReadAllBytes(oneShot), File.ReadAllBytes(viaSession));
                GifFrameSchedule schedule = AnimatedGifExporter.BuildFrameSchedule(
                    document.NormalizeFor(recording.Width, recording.Height, recording.DurationMs), speed, quality.FramesPerSecond);
                Assert.Equal(schedule.SourceTimesMs.Count, frames);
                (int width, int height) = AnimatedGifExporter.FitWithin(recording.Width, recording.Height, quality.LongEdge);
                AssertGifShape(viaSession, width, height, schedule.FrameDelaysCentiseconds);
            }

            Assert.True(session.Cache.DecodedBytes > 0);
            Assert.True(session.Cache.EncodedBytes > 0);
        }
        finally
        {
            OwnedTestDirectory.Delete(root);
        }
    });

    [Fact]
    public void Session_DropsCacheWhenSourceChangesAndRespectsBudgets() => RunSta(() =>
    {
        string root = OwnedTestDirectory.Create("mycapture-gif-session-");
        try
        {
            string source = Path.Combine(root, "source.mp4");
            RecordingResult recording = EncodeMovingClip(source, 640, 360, 10, 10);
            VideoEditDocument document = VideoEditDocument.CreateFor(640, 360, recording.DurationMs);

            using (var session = new GifExportSession(recording, document))
            {
                _ = session.Export(Path.Combine(root, "a.gif"));
                _ = session.Export(Path.Combine(root, "b.gif"), GifExportQuality.Smallest);
                Assert.Equal("cache-decoded", session.LastStatistics!.FrameSource);

                File.SetLastWriteTimeUtc(source, File.GetLastWriteTimeUtc(source).AddMinutes(1));
                _ = session.Export(Path.Combine(root, "c.gif"), GifExportQuality.Smallest);
                Assert.True(session.LastStatistics!.DecodedFrames > 0, "A rewritten source must not reuse cached frames.");
            }

            using (var tiny = new GifExportSession(recording, document, decodedBudgetBytes: 1))
            {
                _ = tiny.Export(Path.Combine(root, "d.gif"));
                Assert.Equal(0, tiny.Cache.DecodedBytes);

                // A 640x360 source gives Standard and Compact the same 640x360 10 fps output,
                // so the encoded tier serves Compact without decoding.
                _ = tiny.Export(Path.Combine(root, "e.gif"), GifExportQuality.Compact);
                Assert.Equal("cache-encoded", tiny.LastStatistics!.FrameSource);

                _ = tiny.Export(Path.Combine(root, "f.gif"), GifExportQuality.Smallest);
                Assert.True(tiny.LastStatistics!.DecodedFrames > 0, "Frames over the decoded budget are decoded again.");
                _ = tiny.Export(Path.Combine(root, "g.gif"), GifExportQuality.Smallest, playbackSpeed: 2.0);
                Assert.Equal("cache-encoded", tiny.LastStatistics!.FrameSource);
            }

            using (var noEncoded = new GifExportSession(recording, document, encodedBudgetBytes: 0))
            {
                _ = noEncoded.Export(Path.Combine(root, "h1.gif"));
                _ = noEncoded.Export(Path.Combine(root, "h2.gif"), playbackSpeed: 2.0);
                Assert.Equal("cache-decoded", noEncoded.LastStatistics!.FrameSource);
                Assert.Equal(0, noEncoded.Cache.EncodedBytes);
            }

            var closed = new GifExportSession(recording, document);
            closed.Dispose();
            Assert.Throws<ObjectDisposedException>(() => closed.Export(Path.Combine(root, "i.gif")));
            Assert.Equal(0, closed.Cache.DecodedBytes);
        }
        finally
        {
            OwnedTestDirectory.Delete(root);
        }
    });

    [Fact]
    public void Cancellation_StopsWorkersAndLeavesNoPartialFile() => RunSta(() =>
    {
        string root = OwnedTestDirectory.Create("mycapture-gif-cancel-");
        try
        {
            RecordingResult recording = EncodeMovingClip(Path.Combine(root, "source.mp4"), 640, 360, 10, 20);
            VideoEditDocument document = VideoEditDocument.CreateFor(640, 360, recording.DurationMs);
            using var cancellation = new CancellationTokenSource();
            var progress = new InlineProgress(report =>
            {
                if (report.CompletedFrames == 3)
                {
                    cancellation.Cancel();
                }
            });
            string destination = Path.Combine(root, "cancelled.gif");
            Assert.ThrowsAny<OperationCanceledException>(() => AnimatedGifExporter.ExportCore(
                recording, document, destination, progress, cancellation.Token, 1.0, null, null,
                SoftwareFourThreads, NullLogger.Instance, out _));
            Assert.False(File.Exists(destination));
            Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));
            Assert.Equal(0, GifExportEngine.LiveWorkerThreads);
        }
        finally
        {
            OwnedTestDirectory.Delete(root);
        }
    });

    [Fact]
    public void RawTrimRender_BypassesOnlyTextFreeFramesWithoutChangingPixels() => RunSta(() =>
    {
        string root = OwnedTestDirectory.Create("mycapture-raw-bypass-");
        try
        {
            RecordingResult recording = EncodeMovingClip(Path.Combine(root, "source.mp4"), 160, 90, 10, 10);
            var overlay = new TimedTextOverlay { Text = "TEXT", StartMs = 200, EndMs = 500, Placement = VideoTextPlacement.Center };
            var request = new VideoFrameRenderRequest(recording.OutputPath, 0, 1000, 10, 160, 90, 160, 90, [overlay], []);
            double[] times = Enumerable.Range(0, 10).Select(index => index * 100.0).ToArray();

            var composedOnly = new byte[10][];
            _ = VideoFrameRenderPipeline.RenderScheduled(request, times, (frame, index) => composedOnly[index] = Pixels(frame));

            var mixed = new byte[10][];
            var raw = new bool[10];
            _ = VideoFrameRenderPipeline.RenderScheduled(
                request,
                times,
                (frame, index) => mixed[index] = Pixels(frame),
                acceptRawFrame: (decoded, index) =>
                {
                    raw[index] = true;
                    mixed[index] = (byte[])decoded.Pixels.Clone();
                });

            Assert.Equal([true, true, false, false, false, true, true, true, true, true], raw);
            for (int index = 0; index < 10; index++)
            {
                for (int offset = 0; offset < mixed[index].Length; offset += 4)
                {
                    Assert.Equal(composedOnly[index][offset..(offset + 3)], mixed[index][offset..(offset + 3)]);
                }
            }
        }
        finally
        {
            OwnedTestDirectory.Delete(root);
        }
    });

    [Fact]
    public void HardwareReader_MatchesSoftwareColoursOrFallsBackWithReason()
    {
        string root = OwnedTestDirectory.Create("mycapture-hw-reader-");
        try
        {
            string source = Path.Combine(root, "source.mp4");
            _ = EncodeMovingClip(source, 320, 180, 10, 10);
            using var software = new MediaFoundationVideoFrameReader(source);
            using var hardware = new MediaFoundationVideoFrameReader(
                source,
                new MediaFoundationVideoFrameReaderOptions { PreferHardwareDecode = true });
            Assert.False(software.IsHardwareAccelerated);
            Assert.Null(software.HardwareFallbackReason);
            Assert.True(hardware.IsHardwareAccelerated || hardware.HardwareFallbackReason is not null);
            Assert.Equal((software.Width, software.Height), (hardware.Width, hardware.Height));
            for (int index = 0; index < 10; index++)
            {
                DecodedVideoFrame expected = software.ReadFrameAt(index * 100.0);
                DecodedVideoFrame actual = hardware.ReadFrameAt(index * 100.0);
                Assert.Equal(expected.TimestampMs, actual.TimestampMs, 3);
                Assert.Equal((expected.Width, expected.Height, expected.Stride), (actual.Width, actual.Height, actual.Stride));
                Assert.True(
                    MeanAbsoluteDifference(expected.Pixels, actual.Pixels) < 1.5,
                    $"Hardware decode colours drifted at frame {index}.");
            }
        }
        finally
        {
            OwnedTestDirectory.Delete(root);
        }
    }

    [Fact]
    public void HardwareReader_GpuResizeFillsTheWholeFrameWithoutShift()
    {
        string root = OwnedTestDirectory.Create("mycapture-hw-resize-");
        try
        {
            string source = Path.Combine(root, "source.mp4");
            _ = EncodeMovingClip(source, 1280, 720, 10, 5);
            using var software = new MediaFoundationVideoFrameReader(source);
            using var resized = new MediaFoundationVideoFrameReader(
                source,
                new MediaFoundationVideoFrameReaderOptions { PreferHardwareDecode = true, OutputWidth = 640, OutputHeight = 360 });
            DecodedVideoFrame full = software.ReadFrameAt(200);
            DecodedVideoFrame small = resized.ReadFrameAt(200);
            if (!resized.IsHardwareAccelerated)
            {
                Assert.NotNull(resized.HardwareFallbackReason);
                Assert.Equal((1280, 720), (small.Width, small.Height));
                return;
            }

            Assert.Equal((640, 360, 640 * 4), (small.Width, small.Height, small.Stride));
            byte[] reference = BgraFrameScaler.Downscale(full.Pixels, full.Width, full.Height, full.Stride, 640, 360);
            Assert.True(MeanAbsoluteDifference(reference, small.Pixels) < 8, "GPU resize did not match the source geometry.");
            for (int row = 0; row < 360; row += 359)
            {
                // A letterbox or a stretched coded height would darken or shift the edge rows.
                double edge = MeanAbsoluteDifference(
                    reference.AsSpan(row * 2560, 2560).ToArray(),
                    small.Pixels.AsSpan(row * 2560, 2560).ToArray());
                Assert.True(edge < 12, $"Row {row} differs by {edge:F1} after the GPU resize.");
            }
        }
        finally
        {
            OwnedTestDirectory.Delete(root);
        }
    }

    [Fact]
    public void OutputPixelAspect_MapsTheDisplayRectangleOntoTheWholeFrame()
    {
        Assert.Equal((1UL << 32) | 1, MediaFoundationVideoFrameReader.OutputPixelAspect(1, 1, 1920, 1080, 960, 540));
        Assert.Equal((2049UL << 32) | 2048, MediaFoundationVideoFrameReader.OutputPixelAspect(1, 1, 1366, 768, 960, 540));
        Assert.Equal((2UL << 32) | 1, MediaFoundationVideoFrameReader.OutputPixelAspect(2, 1, 640, 360, 320, 180));
        Assert.Equal(44, MediaFoundationD3D11DeviceManager.NativeTextureDescriptionSize);
        Assert.Equal(16, MediaFoundationD3D11DeviceManager.NativeMappedSubresourceSize);
        Assert.True(GifExportEngine.IsOrderedSubset([0, 200, 400], [0, 100, 200, 300, 400]));
        Assert.False(GifExportEngine.IsOrderedSubset([0, 250], [0, 100, 200, 300]));
    }

    internal static byte[] LegacySequentialGif(
        RecordingResult recording,
        VideoEditDocument document,
        GifExportQuality quality,
        double speed,
        GifImageEncoder encoder)
    {
        VideoEditDocument normalized = document.NormalizeFor(recording.Width, recording.Height, recording.DurationMs);
        GifFrameSchedule schedule = AnimatedGifExporter.BuildFrameSchedule(normalized, speed, quality.FramesPerSecond);
        (int width, int height) = AnimatedGifExporter.FitWithin(recording.Width, recording.Height, quality.LongEdge);
        using var stream = new MemoryStream();
        using (var writer = new AnimatedGifWriter(stream, width, height, 10, 0, leaveOpen: true, encoder: encoder))
        {
            _ = VideoFrameRenderPipeline.RenderScheduled(
                new VideoFrameRenderRequest(
                    recording.OutputPath,
                    normalized.TrimInMs,
                    normalized.TrimOutMs,
                    quality.FramesPerSecond,
                    width,
                    height,
                    recording.Width,
                    recording.Height,
                    schedule.QuantizedTextOverlays,
                    schedule.QuantizedFrameEditLayers),
                schedule.SourceTimesMs,
                (frame, index) => writer.AddFrame(frame, schedule.FrameDelaysCentiseconds[index]));
            writer.Complete();
        }

        return stream.ToArray();
    }

    private static VideoEditDocument EditedDocument(RecordingResult recording)
    {
        VideoEditDocument document = VideoEditDocument.CreateFor(recording.Width, recording.Height, recording.DurationMs);
        document.TextOverlays.Add(new TimedTextOverlay
        {
            Text = "GIF ENGINE",
            StartMs = 230,
            EndMs = 610,
            Placement = VideoTextPlacement.Bottom,
        });
        document.FrameEditLayers.Add(new FrameEditLayer
        {
            StartMs = 400,
            EndMs = 800,
            OverlayPngBase64 = RedSquarePng(40, 40),
            Bounds = new(0.55, 0.1, 0.25, 0.25),
        });
        return document;
    }

    private static RecordingResult EncodeMovingClip(string path, int width, int height, int fps, int frames)
    {
        var options = new VideoEncoderOptions(path, width, height, fps, VideoEncoderOptions.DeriveBitrate(width, height, fps));
        using (var encoder = new MediaFoundationVideoEncoder(options, NullLogger.Instance))
        {
            int stride = width * 4;
            byte[] pixels = new byte[stride * height];
            for (int frame = 0; frame < frames; frame++)
            {
                GifExportEngineBenchmarkTests.PaintDocumentFrame(pixels, width, height, frame * 4);
                encoder.WriteFrame(new EncoderFrame(pixels, width, height, stride, frame * 1000.0 / fps));
            }

            encoder.Complete();
        }

        return new RecordingResult(path, frames * 1000.0 / fps, fps, frames, width, height);
    }

    /// <summary>
    /// Canvas size, and image delays that partition the schedule: identical frames merge into
    /// one image whose delay is the sum of theirs, so the playback length never changes.
    /// </summary>
    private static void AssertGifShape(string path, int width, int height, IReadOnlyList<int> delays)
    {
        GifExportEngineBenchmarkTests.GifShape shape = GifExportEngineBenchmarkTests.ReadShape(File.ReadAllBytes(path));
        Assert.Equal((width, height), (shape.Width, shape.Height));
        int[] found = shape.Delays.Split(',').Select(int.Parse).ToArray();
        AssertMergedDelays(delays, found);
        Assert.Equal(found.Length, DecodeFrameCount(path));
    }

    internal static void AssertMergedDelays(IReadOnlyList<int> scheduled, IReadOnlyList<int> written)
    {
        Assert.Equal(scheduled.Sum(), written.Sum());
        int next = 0;
        foreach (int delay in written)
        {
            int sum = 0;
            do
            {
                Assert.True(next < scheduled.Count, "The GIF holds images longer than the schedule.");
                sum += scheduled[next++];
            }
            while (sum < delay);
            Assert.True(sum == delay, $"Image delay {delay} does not end on a scheduled frame boundary.");
        }

        Assert.Equal(scheduled.Count, next);
    }

    private static byte[] WriteSingleFrame(int width, int height, Action<AnimatedGifWriter> add)
    {
        using var stream = new MemoryStream();
        using (var writer = new AnimatedGifWriter(stream, width, height, 10, 0, leaveOpen: true))
        {
            add(writer);
            writer.Complete();
        }

        return stream.ToArray();
    }

    private static int DecodeFrameCount(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return new GifBitmapDecoder(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand).Frames.Count;
    }

    private static double MeanAbsoluteDifference(byte[] expected, byte[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        long sum = 0;
        long count = 0;
        for (int offset = 0; offset < expected.Length; offset += 4)
        {
            for (int channel = 0; channel < 3; channel++)
            {
                sum += Math.Abs(expected[offset + channel] - actual[offset + channel]);
                count++;
            }
        }

        return sum / (double)count;
    }

    private static byte[] Pixels(BitmapSource source)
    {
        BitmapSource bgra = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        byte[] pixels = new byte[bgra.PixelWidth * bgra.PixelHeight * 4];
        bgra.CopyPixels(pixels, bgra.PixelWidth * 4, 0);
        return pixels;
    }

    private static byte[] Solid(int width, int height, byte b, byte g, byte r)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int offset = 0; offset < pixels.Length; offset += 4)
        {
            pixels[offset] = b;
            pixels[offset + 1] = g;
            pixels[offset + 2] = r;
        }

        return pixels;
    }

    private static byte[] Noise(int width, int height, int seed, byte alpha)
    {
        var random = new Random(seed);
        byte[] pixels = new byte[width * height * 4];
        random.NextBytes(pixels);
        for (int offset = 3; offset < pixels.Length; offset += 4)
        {
            pixels[offset] = alpha;
        }

        return pixels;
    }

    private static string RedSquarePng(int width, int height)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int y = 8; y < height - 8; y++)
        {
            for (int x = 8; x < width - 8; x++)
            {
                int offset = ((y * width) + x) * 4;
                pixels[offset + 2] = 255;
                pixels[offset + 3] = 255;
            }
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return Convert.ToBase64String(stream.ToArray());
    }

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = WpfTestThread.Create(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromMinutes(3));
        Assert.False(thread.IsAlive, "STA test timed out");
        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException("STA body threw: " + failure);
        }
    }

    /// <summary>Reports synchronously on the export thread, unlike <see cref="Progress{T}"/>.</summary>
    private sealed class InlineProgress(Action<VideoFrameRenderProgress> report) : IProgress<VideoFrameRenderProgress>
    {
        public void Report(VideoFrameRenderProgress value) => report(value);
    }
}
