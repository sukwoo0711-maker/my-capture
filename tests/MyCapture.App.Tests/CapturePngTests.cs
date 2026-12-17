using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Platform.Imaging;
using Xunit;
using Xunit.Abstractions;

namespace MyCapture.App.Tests;

public sealed class CapturePngTests(ITestOutputHelper output)
{
    private const string Url = "https://example.com/one";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutomaticCopyAndLibraryShareOnlyTheSameFrozenPixels(bool showTitle) => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        BitmapSource image = Image(27, 480, 160, transparent: true);
        var pending = CapturePersistenceService.CreatePendingRecord(image, 1, "Source", "monitor", showTitle, Url);
        int encodes = 0;
        int caller = Environment.CurrentManagedThreadId;
        var png = new CapturePng(image, Url, showTitle ? "Source" : null, (bitmap, url) =>
        {
            Assert.NotEqual(caller, Environment.CurrentManagedThreadId);
            Interlocked.Increment(ref encodes);
            byte[] bytes = ImageCodec.EncodePng(bitmap, url);
            // A second harmless text chunk marks this worker's output. Two independent
            // default encodes would otherwise be byte-for-byte identical.
            return PngSourceUrlMetadata.WithSourceUrl(bytes, url);
        });
        long writes = RecordingClipboard.WriteCount;
        Task<bool> copying = fixture.Commit.CopyCapturedRegionAsync(image, "Source", showTitle, Url, png: png);
        Task<CaptureRecord> saving = fixture.Persistence.PersistPendingOriginalAsync(pending, image, png: png);
        Assert.True(copying.GetAwaiter().GetResult());
        Assert.Same(pending, saving.GetAwaiter().GetResult());
        Assert.Equal(writes + 1, RecordingClipboard.WriteCount);
        byte[] original = fixture.Read(pending, CaptureFileNames.Original);
        byte[] rendered = fixture.Read(pending, CaptureFileNames.Rendered);
        byte[] copied = Assert.IsType<byte[]>(RecordingClipboard.LastWrite!.Formats["PNG"]);
        Assert.Equal(Url, PngSourceUrlMetadata.TryReadSourceUrl(copied));
        Assert.Equal(Url, PngSourceUrlMetadata.TryReadSourceUrl(original));
        Assert.Equal(rendered, copied);
        Assert.False(original.AsSpan().SequenceEqual(ImageCodec.EncodePng(image, Url)));
        Assert.Equal(showTitle ? 2 : 1, encodes);
        Assert.Equal(showTitle, !original.AsSpan().SequenceEqual(copied));
        Assert.Equal(0, Pixels(ImageCodec.TryDecodePng(original)!)[3]);
        Assert.Equal("https://example.com/two", PngSourceUrlMetadata.TryReadSourceUrl(
            Task.Run(() => png.Encode(image, "https://example.com/two")).GetAwaiter().GetResult()));
        if (!showTitle)
        {
            Assert.Same(png.Encode(image, Url), png.Encode(image, Url));
            Assert.NotSame(png.Encode(image, Url), new CapturePng(image, Url).Encode(image, Url));
        }
    });

    [Fact]
    public void IdlePngPreparationSkipsUndoAndUnloadedEditorAndUsesTheExactPixels() => StaTestHost.Run(() =>
    {
        var writes = new List<byte[]>();
        var prepared = new InsertedImagePng(image =>
        {
            byte[] png = ImageCodec.EncodePng(image);
            writes.Add(png);
            return png;
        }, () => false);
        var dispatcher = Dispatcher.CurrentDispatcher;
        void WaitForPreparation()
        {
            // Both the initial callback and the continuation after encoding can run at
            // ApplicationIdle. A Background-priority pump would starve the latter.
            var timeout = Stopwatch.StartNew();
            while (prepared.IsPreparing && timeout.Elapsed < TimeSpan.FromSeconds(5))
                dispatcher.Invoke(static () => { }, DispatcherPriority.SystemIdle);
            Assert.False(prepared.IsPreparing);
        }
        BitmapSource first = Image(110), second = Image(180);
        prepared.Schedule("first.png", first, dispatcher);
        prepared.Schedule("second.png", second, dispatcher);
        prepared.KeepOnly(name => name == "second.png");
        Assert.Empty(writes);
        WaitForPreparation();
        Assert.Null(InsertedImagePng.Take(first));
        byte[] bytes = Assert.Single(writes);
        Assert.Same(bytes, InsertedImagePng.Take(second));
        Assert.Equal(ImageCodec.EncodePng(second), bytes);
        Assert.Null(InsertedImagePng.Take(second));
        prepared.Schedule("third.png", first, dispatcher);
        prepared.Clear();
        WaitForPreparation();
        Assert.Null(InsertedImagePng.Take(first));
        Assert.Single(writes);
        var busy = new InsertedImagePng(underPressure: () => true);
        busy.Schedule("fourth.png", first, dispatcher);
        Assert.False(busy.IsPreparing);
    });

    [Fact]
    public void NewerClipboardWriteDuringEncodeWinsButSavingStillCompletes() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        BitmapSource image = Image(79);
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var png = new CapturePng(image, Url, encoder: (bitmap, url) =>
        {
            started.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return ImageCodec.EncodePng(bitmap, url);
        });
        Task<bool> copying = fixture.Commit.CopyCapturedRegionAsync(image, sourcePageUrl: Url, png: png);
        var pending = CapturePersistenceService.CreatePendingRecord(image, 1, "", "", sourcePageUrl: Url);
        try
        {
            Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
            ClipboardWriter.SetText("newer fixture data");
        }
        finally { release.Set(); }
        Assert.False(copying.GetAwaiter().GetResult());
        Assert.Same(pending, fixture.Persistence.PersistPendingOriginalAsync(pending, image, png: png).GetAwaiter().GetResult());
        Assert.Equal("newer fixture data", RecordingClipboard.LastWrite!.Formats[DataFormats.UnicodeText]);
        Assert.Equal(ImageCodec.EncodePng(image, Url), fixture.Read(pending, CaptureFileNames.Original));
    });

    [Fact]
    public void FailedPublicationDoesNotDiscardCopyAndFailedEncodingDoesNotPoisonRetry() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        BitmapSource image = Image(8);
        int calls = 0;
        var png = new CapturePng(image, Url, encoder: (bitmap, url) =>
            ++calls == 1 ? throw new IOException("fixture encoder") : ImageCodec.EncodePng(bitmap, url));
        var pending = CapturePersistenceService.CreatePendingRecord(image, 1, "", "", sourcePageUrl: Url);
        Assert.False(fixture.Commit.CopyCapturedRegionAsync(image, sourcePageUrl: Url, png: png).GetAwaiter().GetResult());
        fixture.Persistence.BeforeRecordMetadataCommit = _ => throw new IOException("fixture metadata");
        Task<bool> copying = fixture.Commit.CopyCapturedRegionAsync(image, sourcePageUrl: Url, png: png);
        Assert.Throws<IOException>(() => fixture.Persistence.PersistPendingOriginalAsync(pending, image, png: png).GetAwaiter().GetResult());
        Assert.True(copying.GetAwaiter().GetResult());
        Assert.Equal(2, calls);
        Assert.Equal(fixture.Read(pending, CaptureFileNames.Original),
            Assert.IsType<byte[]>(RecordingClipboard.LastWrite!.Formats["PNG"]));
        fixture.Persistence.BeforeRecordMetadataCommit = null;
        fixture.Persistence.PersistPendingOriginalAsync(pending, image).GetAwaiter().GetResult();
        Assert.Same(pending, Assert.Single(fixture.Queue.Records));
    });

    [Fact]
    public async Task TitleRenderCannotReverseTheClipboardOrder()
    {
        Assert.True(ClipboardWriter.IsTestOverrideInstalled);
        var delayed = new TaskCompletionSource<BitmapSource>(TaskCreationOptions.RunContinuationsAsynchronously);
        BitmapSource last = Image(6);
        Task<bool> first = ClipboardImageService.CopyCaptureAsync(delayed.Task, null, null, null, null);
        Task<bool> second = ClipboardImageService.CopyCaptureAsync(Task.FromResult(last), Url, null, null, null);
        Assert.False(second.IsCompleted);
        delayed.SetResult(Image(4));
        Assert.True(await first);
        Assert.True(await second);
        Assert.Equal(ImageCodec.EncodePng(last, Url), Assert.IsType<byte[]>(RecordingClipboard.LastWrite!.Formats["PNG"]));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(10)]
    public void OnlyReplacedAssetsEncodeAcrossResavesAndReopen(int count) => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        bool measure = Environment.GetEnvironmentVariable("MYCAPTURE_PNG_PROBE") == "1";
        int w = measure ? 1920 : 160, h = measure ? 1080 : 90;
        BitmapSource original = Image(0, w, h);
        CaptureRecord record = fixture.Persistence.PersistOriginal(original, 1, "", "");
        byte[] untouched = fixture.Read(record, CaptureFileNames.Original);
        var assets = new Dictionary<string, BitmapSource>();
        var document = AnnotationDocument.CreateFor(w, h);
        for (int i = 0; i < count; i++)
        {
            string key = $"image-{i}.png";
            assets.Add(key, Image((byte)(i + 1), w, h));
            document.Add(new ImageAnnotation
            {
                AssetFileName = key, SourceWidth = w, SourceHeight = h,
                Rect = new RectD(i % 5 * w / 5, i / 5 * h / 5, w / 5, h / 5),
            });
        }
        Save("first", count);
        Save("same", 0);
        GalleryReeditContext reopened = fixture.Load(record);
        assets = new(reopened.AssetBitmaps);
        document = reopened.Document;
        string replaced = Assert.IsType<ImageAnnotation>(document.Items[^1]).AssetFileName;
        BitmapSource previous = assets[replaced];
        assets[replaced] = Image(245, w, h);
        Save("one changed after reopen", 1);
        assets[replaced] = previous;
        Save("undo replacement", 1);

        void Save(string phase, int expectedEncodes)
        {
            long before = record.ContentRevision;
            fixture.Encodes = 0;
            long start = Stopwatch.GetTimestamp();
            BitmapSource result = CaptureCommitService.Flatten(original, document, assets);
            fixture.Persistence.FinalizeAsync(record, result, CaptureCommitService.CreatePersistenceSnapshot(document),
                assets, before).GetAwaiter().GetResult();
            output.WriteLine($"{w}x{h}, {count} assets, {phase}, {fixture.Encodes} encodes, {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms");
            Assert.Equal(before + 1, record.ContentRevision);
            Assert.Equal(expectedEncodes, fixture.Encodes);
            Assert.Equal(untouched, fixture.Read(record, CaptureFileNames.Original));
            GalleryReeditContext saved = fixture.Load(record);
            Assert.Equal(count, saved.AssetBitmaps.Count);
            for (int i = 0; i < count; i++)
            {
                var live = Assert.IsType<ImageAnnotation>(document.Items[i]);
                var loaded = Assert.IsType<ImageAnnotation>(saved.Document.Items[i]);
                Assert.Equal(live.Id, loaded.Id);
                Assert.Equal(live.Rect, loaded.Rect);
                Assert.True(Pixels(assets[live.AssetFileName]).AsSpan().SequenceEqual(Pixels(saved.AssetBitmaps[loaded.AssetFileName])));
            }
            BitmapSource flat = CaptureCommitService.Flatten(saved.OriginalBitmap, saved.Document, saved.AssetBitmaps);
            Assert.True(Pixels(result).AsSpan().SequenceEqual(Pixels(flat)));
            Assert.True(Pixels(flat).AsSpan().SequenceEqual(Pixels(ImageCodec.TryDecodePng(fixture.Read(record, CaptureFileNames.Rendered))!)));
        }
    });

    [Fact]
    public void ReorderRollbackAndEditedFilesCannotSubstituteAnotherAsset() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        BitmapSource original = Image(0);
        CaptureRecord record = fixture.Persistence.PersistOriginal(original, 1, "", "");
        var assets = new Dictionary<string, BitmapSource> { ["a"] = Image(1), ["b"] = Image(2) };
        var document = AnnotationDocument.CreateFor(original.PixelWidth, original.PixelHeight);
        foreach (string name in new[] { "a", "b", "a" })
            document.Add(new ImageAnnotation { AssetFileName = name, Rect = new RectD(1, 1, 10, 10) });
        Save(record, 2);
        byte[] first = fixture.Read(record, "asset-01.png");
        byte[] second = fixture.Read(record, "asset-02.png");
        var front = document.Items[0];
        document.Remove(front);
        document.Add(front);
        fixture.Persistence.BeforeStagedFileCommit = (index, _) =>
        {
            if (index == 1) throw new IOException("interrupted swap");
        };
        Assert.Throws<IOException>(() => Save(record, 0));
        Assert.Equal(1, record.ContentRevision);
        Assert.Equal(first, fixture.Read(record, "asset-01.png"));
        fixture.Persistence.BeforeStagedFileCommit = null;
        Save(record, 0);
        Assert.Equal(second, fixture.Read(record, "asset-01.png"));
        Assert.Equal(first, fixture.Read(record, "asset-02.png"));
        byte[] corrupt = (byte[])first.Clone();
        corrupt[corrupt.Length / 2] ^= 1;
        File.WriteAllBytes(fixture.Queue.GetFilePath(record, "asset-02.png"), corrupt);
        Save(record, 1);
        Assert.Equal(first, fixture.Read(record, "asset-02.png"));
        Save(fixture.Persistence.PersistOriginal(original, 1, "", ""), 2);

        void Save(CaptureRecord target, int expectedEncodes)
        {
            fixture.Encodes = 0;
            fixture.Persistence.Finalize(target, CaptureCommitService.Flatten(original, document, assets),
                CaptureCommitService.CreatePersistenceSnapshot(document), assets, target.ContentRevision);
            Assert.Equal(expectedEncodes, fixture.Encodes);
        }
    });

    private static BitmapSource Image(byte value, int width = 48, int height = 32, bool transparent = false)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = value;
            pixels[i + 1] = (byte)(i / 4);
            pixels[i + 2] = (byte)(i / 4 / width);
            pixels[i + 3] = transparent && i == 0 ? (byte)0 : (byte)255;
        }
        BitmapSource image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        image.Freeze();
        return image;
    }

    private static byte[] Pixels(BitmapSource image)
    {
        if (image.Format != PixelFormats.Bgra32)
            image = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        byte[] bytes = new byte[image.PixelWidth * image.PixelHeight * 4];
        image.CopyPixels(bytes, image.PixelWidth * 4, 0);
        return bytes;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = TestRecycleBin.CreateTempSubdirectory("mycapture-png-").FullName;
        internal readonly CaptureQueue Queue;
        internal readonly CapturePersistenceService Persistence;
        internal readonly CaptureCommitService Commit;
        internal int Encodes;

        internal Fixture()
        {
            Assert.True(ClipboardWriter.IsTestOverrideInstalled);
            AppPaths paths = AppPaths.CreateForRoot(_root);
            paths.EnsureCreated();
            var settings = new AppSettings();
            Queue = new CaptureQueue(paths, settings.Queue, NullLogger<CaptureQueue>.Instance);
            Persistence = new CapturePersistenceService(Queue, paths, () => settings.Queue, NullLogger<CapturePersistenceService>.Instance)
            {
                EncodeAssetPng = image => { Encodes++; return ImageCodec.EncodePng(image); },
            };
            Commit = new CaptureCommitService(Persistence, () => settings, () => paths, NullLogger<CaptureCommitService>.Instance);
        }

        internal GalleryReeditContext Load(CaptureRecord record) => Assert.IsType<GalleryReeditContext>(
            new GalleryReeditLoader(Queue, NullLogger<GalleryReeditLoader>.Instance).TryLoad(record, out _));

        internal byte[] Read(CaptureRecord record, string name) => File.ReadAllBytes(Queue.GetFilePath(record, name));

        public void Dispose() => TestRecycleBin.DeleteDirectory(_root, recursive: true);
    }
}
