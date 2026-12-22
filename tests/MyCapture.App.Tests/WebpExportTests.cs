using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using MyCapture.App.Editing;
using MyCapture.App.Threading;
using MyCapture.Core.Localization;
using MyCapture.Core.Settings;
using MyCapture.Platform.Imaging;
using SkiaSharp;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>WebP copies from "Export image": pixels, transparency, size search, limits and metadata.</summary>
public sealed class WebpExportTests
{
    private const string Url = "https://example.com/page?a=1&b=<2>";
    private static readonly ImageExportOptions Webp = new() { Format = ImageExportFormat.Webp };

    // Blue, green, red, alpha: saturated and unequal channels, so a swapped order cannot pass.
    private static readonly byte[][] Colors4 =
        [[230, 40, 20, 255], [20, 200, 60, 255], [30, 50, 220, 255], [200, 140, 90, 255]];

    [Fact]
    public async Task AnOpaqueCaptureKeepsItsColorsAndStaysOpaqueWhateverItsFourthByte() => await StaThreadTask.RunAsync(() =>
    {
        BitmapSource source = Blocks(PixelFormats.Bgr32, Colors4.Select(c => new byte[] { c[0], c[1], c[2], 0 }).ToArray());
        ImageExportResult result = Encode(source, Webp);
        Assert.Equal(".webp", result.Extension);
        Assert.Equal(90, result.WebpQuality);
        Assert.False(result.PreservedTransparency);
        Assert.Equal((256, 64), (result.PixelWidth, result.PixelHeight));
        // No profile, XMP or EXIF, and no alpha plane for an opaque picture.
        Assert.Equal(["VP8 "], Chunks(result.Bytes).Select(c => c.Name).ToArray());
        AssertBlocks(result.Bytes, Colors4);
        return true;
    });

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task TransparentAndHalfTransparentPixelsSurvive(bool premultiplied) => await StaThreadTask.RunAsync(() =>
    {
        byte[][] colors = [[230, 40, 20, 0], [20, 200, 60, 128], [30, 50, 220, 255], [200, 140, 90, 64]];
        BitmapSource source = Blocks(PixelFormats.Bgra32, colors);
        if (premultiplied) source = new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
        source.Freeze();
        ImageExportResult result = Encode(source, Webp);
        Assert.Equal((256, 64), (result.PixelWidth, result.PixelHeight));
        Assert.Equal(["VP8X", "ALPH", "VP8 "], Chunks(result.Bytes).Select(c => c.Name).ToArray());
        AssertBlocks(result.Bytes, colors);
        return true;
    });

    [Fact]
    public async Task StyledCopyKeepsItsTransparentMargin() => await StaThreadTask.RunAsync(() =>
    {
        BitmapSource source = Blocks(PixelFormats.Bgra32, Colors4);
        ImageExportResult result = Encode(source, Webp with { Margin = 16 });
        using SKBitmap decoded = Decode(result.Bytes);
        Assert.Equal((288, 96), (decoded.Width, decoded.Height));
        Assert.Equal(0, decoded.GetPixel(2, 2).Alpha);
        SKColor center = decoded.GetPixel(16 + 32, 16 + 32);
        Assert.InRange(center.Blue, 224, 236);
        Assert.InRange(center.Red, 14, 26);
        return true;
    });

    [Theory]
    [InlineData(20)] [InlineData(50)] [InlineData(80)]
    public async Task ASizeTargetPicksTheQualityThatMeetsIt(int reduction) => await StaThreadTask.RunAsync(() =>
    {
        BitmapSource source = Noise(320, 240);
        byte[] png = ImageCodec.EncodePng(source);
        ImageExportResult plain = ImageExportEncoder.Encode(source, png, Webp, Colors.Red, null);
        ImageExportResult result = ImageExportEncoder.Encode(source, png, Webp with { ReductionPercent = reduction }, Colors.Red, null);
        Assert.True(result.TargetReached);
        long target = png.LongLength * (100 - reduction) / 100;
        Assert.True(result.Bytes.LongLength <= target);
        // The default quality stays when it already fits.
        if (plain.Bytes.LongLength <= target) Assert.Equal(plain.Bytes, result.Bytes);
        else Assert.True(result.WebpQuality < 90);
        return true;
    });

    [Fact]
    public void TheQualitySearchStopsWhenCancelledAndTriesAtMostSevenTimes()
    {
        using var cancellation = new CancellationTokenSource();
        int attempts = 0;
        Assert.Throws<OperationCanceledException>(() => ImageExportEncoder.SearchQuality(
            _ => { if (++attempts == 2) cancellation.Cancel(); return new byte[1000]; }, 90, 1000, 50, cancellation.Token));
        Assert.Equal(2, attempts);
        for (int fits = 0; fits <= 90; fits++)
        {
            attempts = 0;
            (byte[] bytes, int quality) = ImageExportEncoder.SearchQuality(
                q => { attempts++; return new byte[q <= fits ? 100 + q : 900]; }, 90, 1000, 50, default);
            Assert.InRange(attempts, 1, 8);
            if (fits > 0) { Assert.Equal(fits, quality); Assert.Equal(100 + fits, bytes.Length); }
        }
    }

    [Fact]
    public async Task ASideLongerThanTheFormatAllowsIsRefusedWithItsReason() => await StaThreadTask.RunAsync(() =>
    {
        foreach (string language in new[] { "ko-KR", "en-US" })
        {
            using var scope = UiText.UseLanguage(language);
            foreach ((int width, int height, ImageExportOptions options) in new[]
            {
                (16384, 1, Webp), (1, 16384, Webp), (16380, 1, Webp with { Margin = 2 }),
            })
            {
                var error = Assert.Throws<NotSupportedException>(() => Encode(Flat(width, height), options));
                Assert.Equal(UiText.Get("ExportOptions.WebpTooLarge"), MyCapture.App.Themes.ThemedDialog.RecoveryMessage(error));
                Assert.Contains("16,383", error.Message);
            }
        }
        ImageExportResult widest = Encode(Flat(16383, 1), Webp);
        using (SKBitmap decoded = Decode(widest.Bytes)) Assert.Equal((16383, 1), (decoded.Width, decoded.Height));
        Assert.Equal(2560, Encode(Flat(16384, 8), Webp with { LongEdge = 2560 }).PixelWidth);
        return true;
    });

    [Theory]
    [InlineData(false, "")] [InlineData(true, "")] [InlineData(true, "x")]
    public async Task TheSourceAddressIsAnXmpChunkOnlyWhenAskedFor(bool transparent, string tail) => await StaThreadTask.RunAsync(() =>
    {
        string url = Url + tail;
        byte[][] colors = transparent ? [[230, 40, 20, 0], Colors4[1], Colors4[2], Colors4[3]] : Colors4;
        BitmapSource source = Blocks(PixelFormats.Bgra32, colors);
        byte[] png = ImageCodec.EncodePng(source, url);

        ImageExportResult without = ImageExportEncoder.Encode(source, png, Webp, Colors.Red, url);
        Assert.Equal(transparent ? ["VP8X", "ALPH", "VP8 "] : ["VP8 "], Chunks(without.Bytes).Select(c => c.Name).ToArray());
        Assert.DoesNotContain("example.com", Encoding.UTF8.GetString(without.Bytes));

        ImageExportResult with = ImageExportEncoder.Encode(source, png, Webp with { IncludeSourceUrl = true }, Colors.Red, null);
        List<(string Name, byte[] Data)> chunks = Chunks(with.Bytes);
        Assert.Equal(transparent ? ["VP8X", "ALPH", "VP8 ", "XMP "] : ["VP8X", "VP8 ", "XMP "], chunks.Select(c => c.Name).ToArray());
        byte[] header = chunks[0].Data;
        Assert.Equal(10, header.Length);
        Assert.Equal(transparent ? 0x14 : 0x04, header[0]);
        Assert.Equal(255, header[4] | header[5] << 8 | header[6] << 16);
        Assert.Equal(63, header[7] | header[8] << 8 | header[9] << 16);
        XNamespace dc = "http://purl.org/dc/elements/1.1/";
        XDocument xmp = XDocument.Parse(Encoding.UTF8.GetString(chunks[^1].Data));
        Assert.Equal(url, xmp.Descendants(dc + "source").Single().Value);
        Assert.Equal(0, with.Bytes.Length % 2);
        AssertBlocks(with.Bytes, colors);
        return true;
    });

    [Fact]
    public async Task ADecodedPictureFromAnotherThreadEncodesOnAWorker()
    {
        BitmapSource frame = await StaThreadTask.RunAsync(() =>
        {
            using var stream = new MemoryStream(ImageCodec.EncodePng(Blocks(PixelFormats.Bgra32, Colors4)));
            BitmapSource decoded = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            decoded.Freeze();
            return decoded;
        });
        byte[] png = await StaThreadTask.RunAsync(() => ImageCodec.EncodePng(Blocks(PixelFormats.Bgra32, Colors4)));
        ImageExportResult result = await Task.Run(() => ImageExportEncoder.Encode(frame, png, Webp, Colors.Red, null));
        AssertBlocks(result.Bytes, Colors4);
    }

    [Fact]
    public async Task TheDialogPreviewsStagesAndNamesAWebpFile() => await StaThreadTask.RunAsync(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var dialog = new ImageReductionExportDialog(Noise(800, 400), "capture.png", options: Webp);
        ImageExportResult? staged = null;
        string? file = null;
        dialog.CreateStage = result =>
        {
            staged = result;
            OwnedImageExportStage stage = OwnedImageExportStage.Create(result);
            file = stage.FilePath;
            Assert.Equal(result.Bytes, File.ReadAllBytes(file));
            return stage;
        };
        try
        {
            Task update = dialog.UpdatePreviewAsync();
            var frame = new DispatcherFrame();
            _ = update.ContinueWith(_ => frame.Continue = false, TaskScheduler.FromCurrentSynchronizationContext());
            Dispatcher.PushFrame(frame);
            update.GetAwaiter().GetResult();
            Assert.True(dialog.CanExport, dialog.ResultTextForTest);
            Assert.Equal(".webp", staged!.Extension);
            Assert.EndsWith(".webp", file);
            Assert.Contains(".webp", dialog.ResultTextForTest);
            Assert.Equal(640, dialog.PreviewForTest!.PixelWidth);
            Assert.Equal(320, dialog.PreviewForTest!.PixelHeight);
        }
        finally { dialog.Close(); }
        // The prepared file is removed off this thread.
        Assert.True(SpinWait.SpinUntil(() => !File.Exists(file), TimeSpan.FromSeconds(10)));
        return true;
    });

    [Theory]
    [InlineData("ko-KR", "자동 · PNG/JPEG", "WebP", "WebP 이미지 (*.webp)|*.webp", "자동 형식과 WebP는 투명도를 유지")]
    [InlineData("en-US", "Automatic · PNG/JPEG", "WebP", "WebP image (*.webp)|*.webp", "Automatic and WebP preserve transparency")]
    public void TheFormatListEndsWithWebp(string language, string automatic, string webp, string filter, string description) => StaTestHost.Run(() =>
    {
        using var scope = UiText.UseLanguage(language);
        var panel = new ImageExportOptionsPanel(Webp, full: true);
        ComboBox format = panel.Children.OfType<ComboBox>().ElementAt(1);
        Assert.Equal([automatic, "PNG", "JPEG", webp], format.Items.Cast<string>().ToArray());
        Assert.Equal(3, format.SelectedIndex);
        Assert.Equal(ImageExportFormat.Webp, panel.Read().Format);
        panel.Apply(new() { Format = ImageExportFormat.Jpeg });
        Assert.Equal(ImageExportFormat.Jpeg, panel.Read().Format);
        Assert.Equal(filter, ImageReductionExportDialog.SaveFilter(".webp"));
        Assert.Contains(description, UiText.Get("ExportReduction_Description"));
    });

    /// <summary>Runs in its own process, so no other test has loaded SkiaSharp first.</summary>
    [Fact]
    public Task OnlyAWebpExportLoadsSkia() => SettingsThemePreviewTests.RunIsolated(nameof(OnlyAWebpExportLoadsSkia), () =>
    {
        static bool Loaded() => Process.GetCurrentProcess().Modules.Cast<ProcessModule>()
            .Any(module => module.ModuleName.Equals("libSkiaSharp.dll", StringComparison.OrdinalIgnoreCase));
        BitmapSource source = Noise(64, 48);
        byte[] png = ImageCodec.EncodePng(source);
        _ = new ImageExportOptionsPanel(Webp, full: true);
        foreach (ImageExportFormat format in new[] { ImageExportFormat.Automatic, ImageExportFormat.Png, ImageExportFormat.Jpeg })
        {
            ImageExportResult result = ImageExportEncoder.Encode(source, png, new() { Format = format, ReductionPercent = 40 }, Colors.Red, Url);
            _ = ImageReductionExportDialog.CreatePreview(result, 64, 48);
        }
        _ = ImageExportEncoder.EncodePngCopy(source, Webp, Url);
        Assert.False(Loaded());
        _ = ImageExportEncoder.Encode(source, png, Webp, Colors.Red, null);
        Assert.True(Loaded());
    }, typeof(WebpExportTests));

    private static ImageExportResult Encode(BitmapSource source, ImageExportOptions options) =>
        ImageExportEncoder.Encode(source, ImageCodec.EncodePng(source), options, Colors.Red, null);

    /// <summary>Four 64 × 64 blocks of the given BGRA values.</summary>
    private static BitmapSource Blocks(PixelFormat format, byte[][] colors)
    {
        byte[] pixels = new byte[256 * 64 * 4];
        for (int y = 0; y < 64; y++)
        for (int x = 0; x < 256; x++)
            colors[x / 64].CopyTo(pixels, (y * 256 + x) * 4);
        BitmapSource image = BitmapSource.Create(256, 64, 96, 96, format, null, pixels, 1024);
        image.Freeze();
        return image;
    }

    private static BitmapSource Flat(int width, int height)
    {
        byte[] pixels = new byte[width * height * 4];
        Array.Fill(pixels, (byte)200);
        BitmapSource image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4);
        image.Freeze();
        return image;
    }

    private static BitmapSource Noise(int width, int height)
    {
        byte[] pixels = new byte[width * height * 4];
        new Random(97).NextBytes(pixels);
        for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        BitmapSource image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        image.Freeze();
        return image;
    }

    private static SKBitmap Decode(byte[] bytes)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        Assert.Equal(SKEncodedImageFormat.Webp, codec.EncodedFormat);
        return SKBitmap.Decode(codec, new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
    }

    // Alpha is stored without loss; lossy color may move a few levels. Invisible color is free.
    private static void AssertBlocks(byte[] bytes, byte[][] colors)
    {
        using SKBitmap decoded = Decode(bytes);
        for (int block = 0; block < colors.Length; block++)
        {
            SKColor pixel = decoded.GetPixel(block * 64 + 32, 32);
            byte[] expected = colors[block];
            Assert.Equal(expected[3], pixel.Alpha);
            if (expected[3] == 0) continue;
            Assert.InRange(pixel.Blue - expected[0], -6, 6);
            Assert.InRange(pixel.Green - expected[1], -6, 6);
            Assert.InRange(pixel.Red - expected[2], -6, 6);
        }
    }

    private static List<(string Name, byte[] Data)> Chunks(byte[] webp)
    {
        Assert.Equal("RIFF", Encoding.ASCII.GetString(webp, 0, 4));
        Assert.Equal("WEBP", Encoding.ASCII.GetString(webp, 8, 4));
        Assert.Equal(webp.Length - 8, BinaryPrimitives.ReadInt32LittleEndian(webp.AsSpan(4)));
        var chunks = new List<(string, byte[])>();
        for (int offset = 12; offset < webp.Length;)
        {
            int length = BinaryPrimitives.ReadInt32LittleEndian(webp.AsSpan(offset + 4));
            chunks.Add((Encoding.ASCII.GetString(webp, offset, 4), webp.AsSpan(offset + 8, length).ToArray()));
            if ((length & 1) != 0) Assert.Equal(0, webp[offset + 8 + length]);
            offset += 8 + length + (length & 1);
        }
        return chunks;
    }
}
