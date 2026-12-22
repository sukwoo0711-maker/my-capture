using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Editing;
using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Platform.Imaging;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>A capture nobody has edited is one PNG: original.png and rendered.png are two names of it.</summary>
public sealed class SharedPictureTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUneditedCaptureIsStoredAndCountedOnce(bool asynchronous) => StaTestHost.Run(() =>
    {
        using var library = new Library();
        CaptureRecord record = library.Save(Image(20), asynchronous);

        Assert.True(library.IsShared(record));
        Assert.Equal(library.Read(record, CaptureFileNames.Original), library.Read(record, CaptureFileNames.Rendered));
        Assert.Equal(library.Length(record, CaptureFileNames.Original, CaptureFileNames.Layers, CaptureFileNames.Thumbnail),
            record.TotalBytes);
    });

    [Fact]
    public void EditingGivesTheRenderAFileOfItsOwnAndLeavesTheOriginal() => StaTestHost.Run(() =>
    {
        using var library = new Library();
        CaptureRecord record = library.Save(Image(20));
        byte[] original = library.Read(record, CaptureFileNames.Original);

        library.Persistence.Finalize(record, Image(90), Annotated(), new Dictionary<string, BitmapSource>());

        Assert.False(library.IsShared(record));
        Assert.Equal(original, library.Read(record, CaptureFileNames.Original));
        Assert.Equal(ImageCodec.EncodePng(Image(90)), library.Read(record, CaptureFileNames.Rendered));
        Assert.Equal(library.Length(record, CaptureFileNames.Original, CaptureFileNames.Rendered,
            CaptureFileNames.Layers, CaptureFileNames.Thumbnail), record.TotalBytes);
    });

    [Fact]
    public void ReplacingTheOriginalReplacesOnlyTheOriginal() => StaTestHost.Run(() =>
    {
        using var library = new Library();
        CaptureRecord record = library.Save(Image(20));

        library.Persistence.Finalize(record, Image(90), Annotated(), new Dictionary<string, BitmapSource>(),
            replacementOriginal: Image(150));

        Assert.Equal(ImageCodec.EncodePng(Image(150)), library.Read(record, CaptureFileNames.Original));
        Assert.Equal(ImageCodec.EncodePng(Image(90)), library.Read(record, CaptureFileNames.Rendered));
    });

    /// <summary>The first try left rendered.png as a second name of a picture that the next try replaces.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)] // the drive stopped giving second names in between
    public void ARetryNeverWritesThroughTheSharedFile(bool canLink) => StaTestHost.Run(() =>
    {
        using var library = new Library();
        CaptureRecord record = CapturePersistenceService.CreatePendingRecord(Image(20), 1, "", "");
        library.Persistence.BeforeRecordMetadataCommit = _ => throw new IOException("injected publication failure");
        Assert.Throws<IOException>(() => library.Persistence.PersistPendingOriginalAsync(record, Image(20)).GetAwaiter().GetResult());
        Assert.True(library.IsShared(record));

        library.Persistence.BeforeRecordMetadataCommit = null;
        if (!canLink) library.Persistence.LinkFile = (_, _) => false;
        library.Persistence.PersistPendingOriginalAsync(record, Image(20)).GetAwaiter().GetResult();

        byte[] expected = ImageCodec.EncodePng(Image(20));
        Assert.Equal(expected, library.Read(record, CaptureFileNames.Original));
        Assert.Equal(expected, library.Read(record, CaptureFileNames.Rendered));
        Assert.Equal(canLink, library.IsShared(record));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WhereAFileHasOneName_BothPicturesAreWrittenAndCounted(bool addressArrivesLate) => StaTestHost.Run(() =>
    {
        const string url = "https://example.com/page";
        using var library = new Library();
        library.Persistence.LinkFile = (_, _) => false;
        CaptureRecord record = library.Save(Image(20));
        if (addressArrivesLate)
            Assert.True(library.Persistence.BackfillSourceAsync(record, url, new("Edge", ""), "").GetAwaiter().GetResult());

        Assert.False(library.IsShared(record));
        byte[] expected = addressArrivesLate ? ImageCodec.EncodePng(Image(20), url) : ImageCodec.EncodePng(Image(20));
        Assert.Equal(expected, library.Read(record, CaptureFileNames.Original));
        Assert.Equal(expected, library.Read(record, CaptureFileNames.Rendered));
        Assert.Equal(library.Length(record, CaptureFileNames.Original, CaptureFileNames.Rendered,
            CaptureFileNames.Layers, CaptureFileNames.Thumbnail), record.TotalBytes);
    });

    [Fact]
    public void AnAddressThatCannotBeSharedLeavesTwoCompletePictures() => StaTestHost.Run(() =>
    {
        const string url = "https://example.com/page";
        using var library = new Library();
        CaptureRecord record = library.Save(Image(20));
        library.Persistence.LinkFile = (_, _) => false; // from now on

        Assert.True(library.Persistence.BackfillSourceAsync(record, url, new("Edge", ""), "").GetAwaiter().GetResult());

        Assert.False(library.IsShared(record));
        foreach (string name in new[] { CaptureFileNames.Original, CaptureFileNames.Rendered })
            Assert.Equal(ImageCodec.EncodePng(Image(20), url), library.Read(record, name));
        Assert.Equal(library.Length(record, CaptureFileNames.Original, CaptureFileNames.Rendered,
            CaptureFileNames.Layers, CaptureFileNames.Thumbnail), record.TotalBytes);
    });

    private static AnnotationDocument Annotated()
    {
        AnnotationDocument document = AnnotationDocument.CreateFor(48, 32);
        document.Add(new RectangleAnnotation { Rect = new RectD(4, 4, 30, 20), Stroke = ColorRgba.FromRgb(0xEF, 0x44, 0x44), StrokeThickness = 2 });
        return document;
    }

    private static BitmapSource Image(byte level)
    {
        byte[] pixels = new byte[48 * 32 * 4];
        for (int offset = 0; offset < pixels.Length; offset += 4)
            (pixels[offset], pixels[offset + 1], pixels[offset + 2], pixels[offset + 3]) = (level, (byte)(offset / 4 % 48), (byte)(level + 40), 255);
        BitmapSource image = BitmapSource.Create(48, 32, 96, 96, PixelFormats.Bgra32, null, pixels, 48 * 4);
        image.Freeze();
        return image;
    }

    private sealed class Library : IDisposable
    {
        private readonly string _root = OwnedTestDirectory.Create("mycapture-shared-picture-");
        private readonly CaptureQueue _queue;
        internal CapturePersistenceService Persistence { get; }

        internal Library()
        {
            AppPaths paths = AppPaths.CreateForRoot(_root);
            paths.EnsureCreated();
            var settings = new QueueSettings();
            _queue = new CaptureQueue(paths, settings, NullLogger<CaptureQueue>.Instance);
            Persistence = new CapturePersistenceService(_queue, paths, () => settings, NullLogger<CapturePersistenceService>.Instance);
        }

        internal CaptureRecord Save(BitmapSource image, bool asynchronous = false) => asynchronous
            ? Persistence.PersistOriginalAsync(image, 1, "", "").GetAwaiter().GetResult()
            : Persistence.PersistOriginal(image, 1, "", "");

        internal bool IsShared(CaptureRecord record) => SharedFile.IsSame(
            _queue.GetFilePath(record, CaptureFileNames.Original), _queue.GetFilePath(record, CaptureFileNames.Rendered));

        internal byte[] Read(CaptureRecord record, string name) => File.ReadAllBytes(_queue.GetFilePath(record, name));

        internal long Length(CaptureRecord record, params string[] names) =>
            names.Sum(name => new FileInfo(_queue.GetFilePath(record, name)).Length);

        public void Dispose() => OwnedTestDirectory.Delete(_root);
    }
}
