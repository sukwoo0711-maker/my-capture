using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.App.Pinning;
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
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnchangedDoneCopiesWithoutRewritingUnlessTheTitleChanged(bool showTitle) => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        var image = Image(32, 800, 320, opaqueScreen: true);
        var record = CapturePersistenceService.CreatePendingRecord(image, 1, "Editor window", "");
        fixture.Persistence.PersistPendingOriginalAsync(record, image).GetAwaiter().GetResult();
        using var session = fixture.Commit.BeginEditSession(record);
        record.OcrText = "preserved";
        long generation = record.ContentRevision;
        var path = fixture.Queue.GetFilePath(record, CaptureFileNames.Rendered);
        var stamp = File.GetLastWriteTimeUtc(path);
        var bounds = new RectD(0, 0, 800, 320);
        var result = new AnnotationEditingResult(new AnnotationSourceMetadata(bounds, null, 0), bounds, image,
            AnnotationDocument.CreateFor(800, 320), EditorCommitAction.Done, new Dictionary<string, BitmapSource>(),
            new Dictionary<string, string>(), sourceWindowTitle: record.SourceWindowTitle, showSourceWindowTitle: showTitle)
        {
            UnchangedSavedCapture = new ClipboardCapture(record.Id, generation),
        };
        Assert.True(fixture.Commit.CommitAsync(record, result, session).GetAwaiter().GetResult());
        Assert.Equal(generation + (showTitle ? 1 : 0), record.ContentRevision);
        var copied = ImageCodec.TryDecodePng(Assert.IsType<byte[]>(RecordingClipboard.LastWrite!.Formats["PNG"]));
        Assert.Equal(Pixels(ImageCodec.TryDecodePng(fixture.Read(record, CaptureFileNames.Rendered))!), Pixels(copied!));
        if (!showTitle)
        {
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
            Assert.Equal("preserved", record.OcrText);
        }
        output.WriteLine($"Verified clipboard pixels and generation {generation} -> {record.ContentRevision}, showTitle={showTitle}.");
    });

    private const string Url = "https://example.com/one";

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(1921, 1079)]
    [InlineData(3840, 2160)]
    public void OpaqueScreenPngPreservesEveryPixelAndSharesOnePublishedFile(int width, int height) => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int i = (y * width + x) * 4;
            pixels[i] = (byte)(x / 8 * 23 + y / 16 * 37);
            pixels[i + 1] = (byte)(x / 17 - y);
            pixels[i + 2] = (byte)(x ^ (y / 4));
            pixels[i + 3] = (byte)(x * 19 + y); // ignored BGRX padding
        }
        BitmapSource image = BitmapSource.Create(width, height, 120, 144, PixelFormats.Bgr32, null, pixels, width * 4);
        image.Freeze();
        if (!Environment.Is64BitProcess && width == 3840)
        {
            Assert.False(ScreenPngEncoder.Supports(image));
            return;
        }
        Assert.True(ScreenPngEncoder.Supports(image));
        var record = CapturePersistenceService.CreatePendingRecord(image, 1, "", "", sourcePageUrl: Url);
        var png = new CapturePng(image, Url);
        Task<CaptureCopyResult> copying = fixture.Commit.CopyCapturedRegionAsync(image, sourcePageUrl: Url, png: png);
        Task<CaptureRecord> saving = fixture.Persistence.PersistPendingOriginalAsync(record, image, png: png);
        Assert.Equal(CaptureCopyResult.Copied, copying.GetAwaiter().GetResult());
        Assert.Same(record, saving.GetAwaiter().GetResult());
        byte[] encoded = png.Encode(image, Url);
        Assert.Same(encoded, png.Encode(image, Url));
        Assert.True(encoded.AsSpan().SequenceEqual(fixture.Read(record, CaptureFileNames.Original)));
        Assert.True(encoded.AsSpan().SequenceEqual(fixture.Read(record, CaptureFileNames.Rendered)));
        Assert.True(encoded.AsSpan().SequenceEqual(Assert.IsType<byte[]>(RecordingClipboard.LastWrite!.Formats["PNG"])));
        Assert.Equal(Url, PngSourceUrlMetadata.TryReadSourceUrl(encoded));
        AssertPngChecksums(encoded);
        BitmapSource decoded = Assert.IsAssignableFrom<BitmapSource>(ImageCodec.TryDecodePng(encoded));
        Assert.Equal(width, decoded.PixelWidth);
        Assert.Equal(height, decoded.PixelHeight);
        Assert.InRange(Math.Abs(decoded.DpiX - image.DpiX), 0, 0.02);
        Assert.InRange(Math.Abs(decoded.DpiY - image.DpiY), 0, 0.02);
        for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        Assert.True(pixels.AsSpan().SequenceEqual(Pixels(decoded)));
        int wicSize = ImageCodec.EncodePng(image, Url).Length;
        output.WriteLine($"{width}x{height}: screen={encoded.Length}, WIC={wicSize}");
        Assert.True(encoded.Length <= wicSize * 2 + width * height / 80);
    });

    [Fact]
    public void ScreenPngLeavesAlphaFramesTransformsAndMutablePixelsToWic() => StaTestHost.Run(() =>
    {
        BitmapSource alpha = Image(42, 1280, 900, transparent: true);
        BitmapSource opaque = Image(42, 1280, 900, opaqueScreen: true);
        var crop = new CroppedBitmap(opaque, new Int32Rect(0, 0, 1240, 880));
        crop.Freeze();
        var frame = BitmapFrame.Create(opaque);
        frame.Freeze();
        BitmapSource mutable = BitmapSource.Create(1280, 900, 96, 96, PixelFormats.Bgr32, null,
            new byte[1280 * 900 * 4], 1280 * 4);
        foreach (BitmapSource excluded in new[] { alpha, crop, frame, mutable, Image(1, opaqueScreen: true) })
        {
            Assert.False(ScreenPngEncoder.Supports(excluded));
            Assert.True(ImageCodec.EncodePng(excluded, Url).AsSpan().SequenceEqual(new CapturePng(excluded, Url).Encode(excluded, Url)));
        }
    });

    private static void AssertPngChecksums(byte[] png)
    {
        int offset = 8;
        while (offset < png.Length)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(offset));
            uint crc = uint.MaxValue;
            foreach (byte b in png.AsSpan(offset + 4, length + 4))
            {
                crc ^= b;
                for (int bit = 0; bit < 8; bit++)
                    crc = (crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ 0xEDB88320u;
            }
            Assert.Equal(~crc, BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset + length + 8)));
            offset += length + 12;
        }
        Assert.Equal(png.Length, offset);
    }

    [Theory]
    [InlineData(nameof(EditorCommitAction.Done))]
    [InlineData(nameof(EditorCommitAction.QuickSave))]
    [InlineData(nameof(EditorCommitAction.SaveAs))]
    [InlineData(nameof(EditorCommitAction.Pin))]
    public void EditorSharesOnlyTheUnmodifiedRenderWithinOneCommit(string name) => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        var action = Enum.Parse<EditorCommitAction>(name);
        BitmapSource image = Image(27, 1000, 320, transparent: true);
        var record = CapturePersistenceService.CreatePendingRecord(image, 1, "", "", sourcePageUrl: Url);
        fixture.Persistence.PersistPendingOriginalAsync(record, image).GetAwaiter().GetResult();
        byte[] original = fixture.Read(record, CaptureFileNames.Original);
        int caller = Environment.CurrentManagedThreadId, count = 0;
        byte[]? encoded = null;
        fixture.Commit.EncodeEditedPng = (bitmap, url) =>
        {
            Assert.NotEqual(caller, Environment.CurrentManagedThreadId);
            Interlocked.Increment(ref count);
            // Mark this encoder's bytes so an independent default encode cannot pass.
            return encoded = PngSourceUrlMetadata.WithSourceUrl(ImageCodec.EncodePng(bitmap, url), url);
        };
        string export = Path.Combine(fixture.Commit.ExportLocation.QuickSaveDirectory, "smaller.png");
        fixture.Commit.ExportOptionsPrompt = _ => new ImageExportOptions { LongEdge = 800, IncludeSourceUrl = false };
        fixture.Commit.SaveAsPrompt = _ => export;
        string? quick = null;
        fixture.Commit.QuickSaved += path => quick = path;
        SavedCaptureImage? pin = null;
        fixture.Commit.PinImage = (saved, _) => pin = saved;
        var bounds = new RectD(0, 0, image.PixelWidth, image.PixelHeight);
        var document = AnnotationDocument.CreateFor(image.PixelWidth, image.PixelHeight);
        var layer = new RectangleAnnotation { Rect = new RectD(4, 4, 32, 18) };
        document.Add(layer);
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            if (attempt == 2) layer.Rect = new RectD(6, 10, 32, 24);
            var result = new AnnotationEditingResult(new AnnotationSourceMetadata(bounds, null, 0), bounds, image,
                document, action, new Dictionary<string, BitmapSource>(), new Dictionary<string, string>());
            Assert.True(fixture.Commit.CommitAsync(record, result).GetAwaiter().GetResult());
            Assert.Equal(attempt, count);
            Assert.True(result.SaveCompleted);
            Assert.Equal(original, fixture.Read(record, CaptureFileNames.Original));
            byte[] rendered = fixture.Read(record, CaptureFileNames.Rendered);
            Assert.Equal(encoded, rendered);
            Assert.Equal(rendered, Assert.IsType<byte[]>(RecordingClipboard.LastWrite!.Formats["PNG"]));
            Assert.Equal(Url, PngSourceUrlMetadata.TryReadSourceUrl(rendered));
            Assert.Equal(0, Pixels(ImageCodec.TryDecodePng(rendered)!)[3]);
            if (action == EditorCommitAction.QuickSave) Assert.Equal(rendered, File.ReadAllBytes(quick!));
            if (action == EditorCommitAction.Pin) Assert.Same(result.SavedImage, pin);
            if (action == EditorCommitAction.SaveAs)
            {
                byte[] smaller = File.ReadAllBytes(export);
                Assert.Equal(string.Empty, PngSourceUrlMetadata.TryReadSourceUrl(smaller));
                Assert.Equal(800, ImageCodec.TryDecodePng(smaller)!.PixelWidth);
                Assert.Equal(1000, ImageCodec.TryDecodePng(rendered)!.PixelWidth);
                export = Path.Combine(fixture.Commit.ExportLocation.QuickSaveDirectory, "smaller2.png");
            }
        }
    });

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
        Task<CaptureCopyResult> copying = fixture.Commit.CopyCapturedRegionAsync(image, "Source", showTitle, Url,
            png: png, copiedToClipboard: ClipboardCapture.From(pending).Publish);
        Task<CaptureRecord> saving = fixture.Persistence.PersistPendingOriginalAsync(pending, image, png: png);
        Assert.Equal(CaptureCopyResult.Copied, copying.GetAwaiter().GetResult());
        Assert.Same(pending, saving.GetAwaiter().GetResult());
        Assert.Equal(writes + 1, RecordingClipboard.WriteCount);
        Assert.Equal(ClipboardCapture.From(pending), ClipboardCapture.Current);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScreenThumbnailOverlapsPngButPublishesLastEvenAfterFallback(bool failPreparation) => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        BitmapSource image = Image(27, 960, 540, opaqueScreen: true);
        var record = CapturePersistenceService.CreatePendingRecord(image, 1, "", "");
        using var prepared = new ManualResetEventSlim();
        fixture.Persistence.ParallelThumbnailReadyForTest = () =>
        {
            prepared.Set();
            if (failPreparation) throw new InvalidOperationException("fixture thumbnail");
        };
        bool Exists(string name) => File.Exists(fixture.Queue.GetFilePath(record, name));
        var png = new CapturePng(image, "", encoder: (bitmap, url) =>
        {
            Assert.True(prepared.Wait(TimeSpan.FromSeconds(10)));
            Assert.True(Exists(CaptureFileNames.OriginalPending));
            Assert.False(Exists(CaptureFileNames.Original));
            Assert.False(Exists(CaptureFileNames.Thumbnail));
            return ImageCodec.EncodePng(bitmap, url);
        });
        byte[] expected = ImageCodec.EncodeJpeg(ImageCodec.CreateThumbnail(image, 320), ImageCodec.ThumbnailJpegQuality);
        fixture.Persistence.BeforeRecordMetadataCommit = _ =>
        {
            Assert.Equal(expected, fixture.Read(record, CaptureFileNames.Thumbnail));
            // rendered.png is original.png under a second name.
            string[] files = [CaptureFileNames.Original, CaptureFileNames.Layers, CaptureFileNames.Thumbnail];
            Assert.Equal(files.Sum(name => new FileInfo(fixture.Queue.GetFilePath(record, name)).Length), record.TotalBytes);
        };
        fixture.Persistence.PersistPendingOriginalAsync(record, image, png: png).GetAwaiter().GetResult();
        Assert.Same(record, Assert.Single(fixture.Queue.Records));
    });

    [Fact]
    public void FailedOriginalObservesThumbnailFailureAndReleasesTheWorkerForRetry() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        BitmapSource image = Image(27, 960, 540, opaqueScreen: true);
        var record = CapturePersistenceService.CreatePendingRecord(image, 1, "", "");
        int preparations = 0;
        fixture.Persistence.ParallelThumbnailReadyForTest = () =>
        {
            if (Interlocked.Increment(ref preparations) == 1)
                throw new InvalidOperationException("fixture thumbnail");
        };
        var png = new CapturePng(image, "", encoder: (_, _) => throw new IOException("fixture original"));
        var error = Assert.Throws<IOException>(() => fixture.Persistence
            .PersistPendingOriginalAsync(record, image, png: png).GetAwaiter().GetResult());
        Assert.Equal("fixture original", error.Message);
        Assert.Equal(1, preparations);
        Assert.False(File.Exists(fixture.Queue.GetFilePath(record, CaptureFileNames.Thumbnail)));
        fixture.Persistence.PersistPendingOriginalAsync(record, image, png: new CapturePng(image, ""))
            .GetAwaiter().GetResult();
        Assert.Equal(2, preparations);
        Assert.Same(record, Assert.Single(fixture.Queue.Records));
    });

    [Fact]
    public void TitlesAlternateRendersAlphaAndSmallImagesKeepTheirSerialThumbnail() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        int preparations = 0;
        fixture.Persistence.ParallelThumbnailReadyForTest = () => Interlocked.Increment(ref preparations);
        BitmapSource screen = Image(31, 960, 540, opaqueScreen: true);
        BitmapSource alpha = Image(63, 960, 540, transparent: true);
        Save(screen, title: true);
        Save(screen, rendered: alpha);
        Save(alpha);
        Save(Image(31, 160, 90, opaqueScreen: true));
        Assert.Equal(0, preparations);

        void Save(BitmapSource original, bool title = false, BitmapSource? rendered = null)
        {
            var record = CapturePersistenceService.CreatePendingRecord(original, 1, "Source", "", title);
            var png = new CapturePng(original, "", title ? "Source" : null);
            fixture.Persistence.PersistPendingOriginalAsync(record, original, rendered, png).GetAwaiter().GetResult();
            BitmapSource source = rendered ?? (title ? CapturePng.RenderTitle(original, "Source", png) : original);
            byte[] expected = ImageCodec.EncodeJpeg(ImageCodec.CreateThumbnail(source, 320), ImageCodec.ThumbnailJpegQuality);
            Assert.Equal(expected, fixture.Read(record, CaptureFileNames.Thumbnail));
        }
    });

    [Fact]
    public void RepinningAPngKeepsItsCopyIdentityButDoesNotLinkItsEditor() => StaTestHost.Run(() =>
    {
        BitmapSource image = Image(31, 80, 60);
        var source = new ClipboardCapture(Guid.NewGuid(), 5);
        Assert.True(ClipboardImageService.CopyImageWithProvenanceAsync(image, null, null,
            copied: source.Publish).GetAwaiter().GetResult());
        byte[] png = Assert.IsType<byte[]>(RecordingClipboard.LastWrite!.Formats["PNG"]);
        var input = ClipboardImageReader.CapturedAttempt.Content(png, null, ClipboardWriter.GetVersion());
        var read = ClipboardImageReader.CompletePinAttemptAsync(input, _ => image,
            (_, _) => throw new InvalidOperationException(), _ => throw new InvalidOperationException()).GetAwaiter().GetResult();
        var pin = Assert.IsType<PinContent>(read.Content).WithProvenance(Core.Capture.CaptureProvenance.None);
        Assert.Null(pin.CaptureLink);
        Assert.Equal(source, pin.CopiedFrom);
        ClipboardWriter.SetText("other");
        Assert.Null(ClipboardCapture.Current);
        Assert.True(ClipboardImageService.CopyImageWithProvenanceAsync(pin.Image, null, null,
            copied: pin.OnClipboardCopy).GetAwaiter().GetResult());
        Assert.Equal(source, ClipboardCapture.Current);
    });

    [Fact]
    public void ClipboardCaptureTracksOnlySavedRevisionsAndNeverReclaimsANewerWrite() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        BitmapSource image = Image(31, 160, 90);
        CaptureRecord record = fixture.Persistence.PersistOriginal(image, 1, "", "");
        var bounds = new RectD(0, 0, image.PixelWidth, image.PixelHeight);
        AnnotationEditingResult Result(EditorCommitAction action, ClipboardCapture? retry = null) =>
            new(new AnnotationSourceMetadata(bounds, null, 0), bounds, image,
                AnnotationDocument.CreateFor(image.PixelWidth, image.PixelHeight), action,
                new Dictionary<string, BitmapSource>(), new Dictionary<string, string>()) { UnchangedSavedCapture = retry };

        var saved = Result(EditorCommitAction.Done);
        Assert.True(fixture.Commit.CommitAsync(record, saved).GetAwaiter().GetResult());
        Assert.Equal(new ClipboardCapture(record.Id, saved.SavedImage!.Revision), ClipboardCapture.Current);
        uint firstWrite = ClipboardWriter.GetVersion();

        // A failed encode leaves the previously copied capture untouched.
        var another = new ClipboardCapture(Guid.NewGuid(), 0);
        Assert.False(ClipboardImageService.CopyImageWithTextAsync(image, null, null, null,
            encodePng: (_, _) => throw new IOException("encoder"), copied: another.Publish).GetAwaiter().GetResult());
        Assert.Equal(ClipboardCapture.From(record), ClipboardCapture.Current);

        var retry = ClipboardCapture.From(record);
        Assert.True(fixture.Commit.CommitAsync(record, Result(EditorCommitAction.CopyToClipboard, retry)).GetAwaiter().GetResult());
        Assert.Equal(retry, ClipboardCapture.Current);
        var stale = retry with { Revision = retry.Revision - 1 };
        Assert.True(fixture.Commit.CommitAsync(record, Result(EditorCommitAction.CopyToClipboard, stale)).GetAwaiter().GetResult());
        Assert.Null(ClipboardCapture.Current);

        // Ctrl+C in an unfinished editor is not the saved library revision.
        Assert.True(fixture.Commit.CommitAsync(record, Result(EditorCommitAction.CopyToClipboard)).GetAwaiter().GetResult());
        Assert.Null(ClipboardCapture.Current);
        Assert.True(ClipboardImageService.CopyImageWithProvenanceAsync(image, null, null,
            copied: another.Publish).GetAwaiter().GetResult());
        ClipboardCapture.From(record).Publish(firstWrite);
        Assert.Equal(another, ClipboardCapture.Current);
        ClipboardWriter.SetText("unrelated");
        Assert.Null(ClipboardCapture.Current);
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
        Task<CaptureCopyResult> copying = fixture.Commit.CopyCapturedRegionAsync(image, sourcePageUrl: Url, png: png);
        var pending = CapturePersistenceService.CreatePendingRecord(image, 1, "", "", sourcePageUrl: Url);
        try
        {
            Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
            ClipboardWriter.SetText("newer fixture data");
        }
        finally { release.Set(); }
        Assert.Equal(CaptureCopyResult.KeptNewer, copying.GetAwaiter().GetResult());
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
        Assert.Equal(CaptureCopyResult.Failed, fixture.Commit.CopyCapturedRegionAsync(image, sourcePageUrl: Url, png: png).GetAwaiter().GetResult());
        fixture.Persistence.BeforeRecordMetadataCommit = _ => throw new IOException("fixture metadata");
        Task<CaptureCopyResult> copying = fixture.Commit.CopyCapturedRegionAsync(image, sourcePageUrl: Url, png: png);
        Assert.Throws<IOException>(() => fixture.Persistence.PersistPendingOriginalAsync(pending, image, png: png).GetAwaiter().GetResult());
        Assert.Equal(CaptureCopyResult.Copied, copying.GetAwaiter().GetResult());
        Assert.Equal(2, calls);
        Assert.Equal(fixture.Read(pending, CaptureFileNames.Original),
            Assert.IsType<byte[]>(RecordingClipboard.LastWrite!.Formats["PNG"]));
        fixture.Persistence.BeforeRecordMetadataCommit = null;
        fixture.Persistence.PersistPendingOriginalAsync(pending, image).GetAwaiter().GetResult();
        Assert.Same(pending, Assert.Single(fixture.Queue.Records));
    });

    [Fact]
    public async Task ExternalCopyWhileTenCapturesWaitForAnOlderRenderWinsOverTheWholeBacklog()
    {
        Assert.True(ClipboardWriter.IsTestOverrideInstalled);
        var delayed = new TaskCompletionSource<BitmapSource>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> first = ClipboardImageService.CopyCaptureAsync(delayed.Task, null, null, null, null);
        Task<bool>[] backlog = Enumerable.Range(1, 9).Select(index => ClipboardImageService.CopyCaptureAsync(
            Task.FromResult(Image((byte)index)), null, null, null, null)).ToArray();
        ClipboardWriter.SetText("external copy after the last request");
        var external = RecordingClipboard.LastWrite;
        delayed.SetResult(Image(0));
        Assert.False(await first);
        foreach (var copy in backlog) Assert.False(await copy);
        Assert.Same(external, RecordingClipboard.LastWrite);
        Assert.True(await ClipboardImageService.CopyCaptureAsync(Task.FromResult(Image(10)), null, null, null, null));
        Assert.NotSame(external, RecordingClipboard.LastWrite);
    }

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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CombinedCaptureReopensEditableOrRetainsTheFullImageOnLayerFailure(bool fail) => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        var sources = new[] { Image(20), Image(140), Image(238) };
        Assert.True(ImageCombineLayout.TryCreate(sources,
            new ImageCombineOptions(ImageArrangement.Grid, 2, 8, null, true), out var layout));
        var result = layout.RenderAsync(true).GetAwaiter().GetResult();
        CaptureRecord? published = null;
        if (fail) fixture.Persistence.EncodeAssetPng = _ => throw new IOException("Injected asset failure");
        var save = App.PersistCombinedAsync(fixture.Persistence, fixture.Queue, result, record => published = record);
        if (fail) Assert.Throws<IOException>(() => { save.GetAwaiter().GetResult(); });
        else Assert.Same(save.GetAwaiter().GetResult(), published);
        Assert.NotNull(published);
        Assert.Equal(1, fixture.Queue.Count);
        Assert.Equal(Pixels(result.Image), Pixels(ImageCodec.TryDecodePng(fixture.Read(published, CaptureFileNames.Rendered))!));
        var loaded = fixture.Load(published);
        Assert.Equal(fail ? 0 : 3, loaded.AssetBitmaps.Count);
        Assert.Equal(fail ? 0 : 3, loaded.Document.Items.OfType<ImageAnnotation>().Count());
        Assert.Equal(Pixels(fail ? result.Image : result.Background),
            Pixels(ImageCodec.TryDecodePng(fixture.Read(published, CaptureFileNames.Original))!));
    });

    private static BitmapSource Image(byte value, int width = 48, int height = 32, bool transparent = false,
        bool opaqueScreen = false)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = value;
            pixels[i + 1] = (byte)(i / 4);
            pixels[i + 2] = (byte)(i / 4 / width);
            pixels[i + 3] = transparent && i == 0 ? (byte)0 : (byte)255;
        }
        BitmapSource image = BitmapSource.Create(width, height, 96, 96,
            opaqueScreen ? PixelFormats.Bgr32 : PixelFormats.Bgra32, null, pixels, width * 4);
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
            settings.Export.QuickSaveDirectoryOverride = _root;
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
