using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Editing;
using MyCapture.App.Pinning;
using MyCapture.Core.Capture;
using MyCapture.Core.Pin;
using MyCapture.Core.Settings;
using MyCapture.Platform.Imaging;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class ClipboardImageServiceTests
{
    [Fact]
    public void SynthesizedClipboardFormatRequiresTheExactRecentCopyToken()
    {
        var token = Guid.NewGuid().ToString("N");
        var bytes = System.Text.Encoding.ASCII.GetBytes(token);
        byte[] wrapped = [0, 0xff, 0, .. bytes, 0x0b];
        Assert.True(ClipboardAvailability.ContainsCopyToken(wrapped, token));
        Assert.False(ClipboardAvailability.ContainsCopyToken(wrapped, Guid.NewGuid().ToString("N")));
        Assert.False(ClipboardAvailability.ContainsCopyToken(bytes.AsSpan(1), token));
        Assert.False(ClipboardAvailability.ContainsCopyToken([.. bytes, .. new byte[512]], token));
        Assert.False(ClipboardAvailability.SameImage(0, 0));
        Assert.True(ClipboardAvailability.SameImage(42, 42));
        Assert.False(ClipboardAvailability.SameImage(42, 43));
    }

    [Theory]
    [InlineData(1920, 1080, false, true)]
    [InlineData(3840, 2160, false, false)]
    [InlineData(3840, 2160, true, true)]
    [InlineData(7680, 2160, true, false)]
    [InlineData(1, 32768, true, false)]
    [InlineData(int.MaxValue, 1, true, false)]
    [InlineData(1, 0, true, false)]
    public void CaptureDibRespectsProcessMemoryLimit(int width, int height, bool is64Bit, bool expected) =>
        Assert.Equal(expected, ClipboardImageService.FitsCaptureDib(width, height, is64Bit));

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 4)]
    [InlineData(3, 7)]
    [InlineData(4, 6)]
    [InlineData(333, 11)]
    public async Task OpaqueCaptureRetainsPngTokenAndBottomUpDib(int width, int height)
    {
        Assert.True(ClipboardWriter.IsTestOverrideInstalled);
        const string url = "https://example.com/opaque";
        byte[] input = new byte[width * height * 4];
        new Random(42).NextBytes(input);
        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, input, width * 4);
        image.Freeze();
        var provenance = CaptureProvenance.Create(appName: "Opaque");
        var entry = new ClipboardCapture(Guid.NewGuid(), 17);
        var png = new CapturePng(image, url);
        Assert.True(await ClipboardImageService.CopyCaptureAsync(
            Task.FromResult(image), url, provenance, null, png, entry.Publish));
        Assert.Equal(entry, ClipboardCapture.Current);
        var write = Assert.IsType<RecordingClipboard.ClipboardWrite>(RecordingClipboard.LastWrite);
        Assert.True(write.Copy);
        Assert.Equal(ImageCodec.EncodePng(image, url), Assert.IsType<byte[]>(write.Formats["PNG"]));
        string token = Assert.IsType<string>(write.Formats[ClipboardProvenance.Format]);
        Assert.Same(provenance, ClipboardProvenance.Resolve(token));
        byte[] dib = Assert.IsType<byte[]>(write.Formats[DataFormats.Dib]);
        int stride = width * 4;
        Assert.Equal(40 + height * stride, dib.Length);
        Assert.Equal(40, BitConverter.ToInt32(dib));
        Assert.Equal(width, BitConverter.ToInt32(dib, 4));
        Assert.Equal(height, BitConverter.ToInt32(dib, 8));
        Assert.Equal(1, BitConverter.ToInt16(dib, 12));
        Assert.Equal(32, BitConverter.ToInt16(dib, 14));
        Assert.Equal(0, BitConverter.ToInt32(dib, 16));
        Assert.Equal(height * stride, BitConverter.ToInt32(dib, 20));
        for (int y = 0; y < height; y++)
        {
            int row = 40 + stride * (height - y - 1);
            for (int x = 0; x < width; x++)
            {
                Assert.True(input.AsSpan((y * width + x) * 4, 3).SequenceEqual(dib.AsSpan(row + x * 4, 3)));
                Assert.Equal((byte)255, dib[row + x * 4 + 3]);
            }
        }
    }

    [Fact]
    public async Task AlphaCaptureKeepsItsFlattenedLegacyBitmap()
    {
        BitmapSource image = Image();
        Assert.True(await ClipboardImageService.CopyCaptureAsync(Task.FromResult(image), null, null, null, null));
        var formats = RecordingClipboard.LastWrite!.Formats;
        Assert.False(formats.ContainsKey(DataFormats.Dib));
        var bitmap = Assert.IsAssignableFrom<BitmapSource>(formats[DataFormats.Bitmap]);
        byte[] opaque = new byte[image.PixelWidth * image.PixelHeight * 4];
        bitmap.CopyPixels(opaque, image.PixelWidth * 4, 0);
        Assert.All(opaque, channel => Assert.Equal((byte)255, channel));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CaptureQueuedBehindASlowPinCopyWinsUnlessAnExternalCopyFollows(bool externalCopy)
    {
        Assert.True(ClipboardWriter.IsTestOverrideInstalled);
        var timeout = TimeSpan.FromSeconds(10);
        using var release = new ManualResetEventSlim();
        var encoding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var render = new TaskCompletionSource<BitmapSource>(TaskCreationOptions.RunContinuationsAsynchronously);
        var image = Image();
        const string url = "https://example.com/new-capture";
        Task<bool> pin = ClipboardImageService.CopyImageWithTextAsync(Image(), null, "older pin", null,
            encodePng: (bitmap, source) =>
            {
                encoding.SetResult();
                if (!release.Wait(timeout)) throw new TimeoutException();
                return ImageCodec.EncodePng(bitmap, source);
            });
        Task<bool> capture;
        try
        {
            await encoding.Task.WaitAsync(timeout);
            capture = ClipboardImageService.CopyCaptureAsync(render.Task, url, null, null, null);
        }
        finally { release.Set(); }

        RecordingClipboard.ClipboardWrite? external = null;
        try
        {
            Assert.True(await pin.WaitAsync(timeout));
            Assert.Equal("older pin", RecordingClipboard.LastWrite!.Formats[DataFormats.UnicodeText]);
            if (externalCopy)
            {
                ClipboardWriter.SetText("external clipboard update");
                external = RecordingClipboard.LastWrite;
            }
        }
        finally { render.SetResult(image); }

        Assert.Equal(!externalCopy, await capture.WaitAsync(timeout));
        if (externalCopy) Assert.Same(external, RecordingClipboard.LastWrite);
        else Assert.Equal(ImageCodec.EncodePng(image, url), Assert.IsType<byte[]>(RecordingClipboard.LastWrite!.Formats["PNG"]));
    }

    [Fact]
    public async Task CacheReusesOnlyImageAndUrlWhileEveryWriteGetsCurrentTextAndSourceToken()
    {
        using var cache = new ClipboardImageService.PngCache();
        BitmapSource image = Image();
        int encodes = 0;
        var pngs = new List<byte[]>();
        var tokens = new List<string>();
        for (int copy = 0; copy < 2; copy++)
        {
            string text = $"exact\t{copy}\r\n";
            CaptureProvenance source = CaptureProvenance.Create(appName: $"Source {copy}");
            int writes = 0;
            Assert.True(await ClipboardImageService.CopyImageWithTextAsync(image, "https://example.com/one", text, data =>
            {
                writes++;
                Assert.Equal(ApartmentState.STA, Thread.CurrentThread.GetApartmentState());
                Assert.Equal(text, data.GetData(DataFormats.UnicodeText, autoConvert: false));
                var legacy = Assert.IsAssignableFrom<BitmapSource>(data.GetData(DataFormats.Bitmap, autoConvert: false));
                byte[] legacyPixels = new byte[image.PixelWidth * image.PixelHeight * 4];
                legacy.CopyPixels(legacyPixels, image.PixelWidth * 4, 0);
                Assert.All(legacyPixels, channel => Assert.Equal((byte)255, channel));
                using var bytes = new MemoryStream();
                Assert.IsAssignableFrom<Stream>(data.GetData("PNG", autoConvert: false)).CopyTo(bytes);
                pngs.Add(bytes.ToArray());
                BitmapSource png = Assert.IsAssignableFrom<BitmapSource>(ImageCodec.TryDecodePng(pngs[^1]));
                byte[] pngPixels = new byte[legacyPixels.Length];
                png.CopyPixels(pngPixels, image.PixelWidth * 4, 0);
                Assert.All(pngPixels, channel => Assert.Equal((byte)0, channel));
                tokens.Add(Assert.IsType<string>(data.GetData(ClipboardProvenance.Format, autoConvert: false)));
            }, source, encodePng: Encode, pngCache: cache));
            Assert.Equal(1, writes);
            Assert.Equal(source, ClipboardProvenance.Resolve(tokens[^1]));
        }
        Assert.Equal(1, encodes);
        Assert.Equal(pngs[0], pngs[1]);
        Assert.NotEqual(tokens[0], tokens[1]);
        Assert.Equal(pngs[0].Length, cache.ByteCount);

        Assert.True(await ClipboardImageService.CopyImageWithTextAsync(image, "https://example.com/two", null,
            data =>
            {
                using var bytes = new MemoryStream();
                Assert.IsAssignableFrom<Stream>(data.GetData("PNG", autoConvert: false)).CopyTo(bytes);
                Assert.Equal("https://example.com/two", PngSourceUrlMetadata.TryReadSourceUrl(bytes.ToArray()));
                Assert.False(data.GetDataPresent(DataFormats.UnicodeText, autoConvert: false));
                Assert.False(data.GetDataPresent(ClipboardProvenance.Format, autoConvert: false));
            }, encodePng: Encode, pngCache: cache));
        Assert.Equal(2, encodes);
        Assert.True(await ClipboardImageService.CopyImageWithTextAsync(Image(), "https://example.com/two", null,
            _ => { }, encodePng: Encode, pngCache: cache));
        Assert.Equal(3, encodes);

        byte[] Encode(BitmapSource bitmap, string? url)
        {
            encodes++;
            return ImageCodec.EncodePng(bitmap, url);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClearOrCloseDuringEncodingDoesNotRetainTheCompletedPayload(bool dispose)
    {
        using var cache = new ClipboardImageService.PngCache();
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int writes = 0;
        Task<bool> copy = ClipboardImageService.CopyImageWithTextAsync(Image(), null, "source", _ => writes++,
            encodePng: (image, url) =>
            {
                started.SetResult();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                return ImageCodec.EncodePng(image, url);
            }, pngCache: cache);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (dispose) cache.Dispose();
            else cache.Clear();
            Assert.Equal(0, cache.ByteCount);
        }
        finally { release.Set(); }
        Assert.True(await copy.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, writes);
        Assert.Equal(0, cache.ByteCount);
    }

    [Fact]
    public async Task FailedEncodingCanRetryAndCacheDoesNotChangeCopyInvocationOrder()
    {
        using var cache = new ClipboardImageService.PngCache();
        BitmapSource image = Image();
        Assert.False(await ClipboardImageService.CopyImageWithTextAsync(image, null, null,
            _ => throw new InvalidOperationException("No write expected"),
            encodePng: (_, _) => throw new IOException("Encode failed"), pngCache: cache));
        Assert.Equal(0, cache.ByteCount);

        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new List<string>();
        Task<bool> first = ClipboardImageService.CopyImageWithTextAsync(image, null, "first",
            _ => writes.Add("first"), encodePng: (bitmap, url) =>
            {
                started.SetResult();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                return ImageCodec.EncodePng(bitmap, url);
            }, pngCache: cache);
        Task<bool>? selected = null;
        Task<bool>? repeated = null;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            selected = ClipboardImageService.RunCopySerializedAsync(() =>
            {
                writes.Add("selected");
                return Task.FromResult(true);
            });
            repeated = ClipboardImageService.CopyImageWithTextAsync(image, null, "repeat", _ => writes.Add("repeat"),
                encodePng: (_, _) => throw new InvalidOperationException("Cache hit must skip encoding"), pngCache: cache);
            Assert.Empty(writes);
        }
        finally { release.Set(); }
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(await selected!.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(await repeated!.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(["first", "selected", "repeat"], writes);
    }

    [Fact]
    public void ManagerForwardsThePinsOwnCacheAndClosingReleasesIt() => StaTestHost.Run(() =>
    {
        ClipboardImageService.PngCache? forwarded = null;
        var manager = new PinManager(() => new PinSettings(), null,
            (image, url, text, source, cache) =>
            {
                forwarded = cache;
                cache!.GetOrEncode(image, url, ImageCodec.EncodePng);
                return Task.FromResult(true);
            }, _ => Task.FromResult(true), NullLogger.Instance);
        PinWindow pin = manager.PinImage(Image());
        try
        {
            var copyItem = pin.ContextMenu!.Items.OfType<System.Windows.Controls.MenuItem>()
                .Single(item => item.InputGestureText == "Ctrl+C");
            copyItem.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
            Assert.Same(pin.ClipboardCache, forwarded);
            Assert.True(pin.ClipboardCache.ByteCount > 0);
            pin.Close();
            Assert.Equal(0, pin.ClipboardCache.ByteCount);
        }
        finally { manager.CloseAllForExit(); }
    });

    private static BitmapSource Image()
    {
        var image = BitmapSource.Create(32, 24, 96, 96, PixelFormats.Bgra32, null, new byte[32 * 24 * 4], 32 * 4);
        image.Freeze();
        return image;
    }

    [Fact]
    public void RerenderingThePinDropsTheOldPng() => StaTestHost.Run(() =>
    {
        PinContent content = PinContent.FromText(ClipboardTextRenderer.Render("rendered text", false), "rendered text", false);
        var pin = new PinWindow(content,
            new PinViewState(content.LayoutWidthDip, content.LayoutHeightDip, 1, 1, 0.1), -10000, -10000, () => new PinSettings());
        try
        {
            BitmapSource original = pin.PinnedContent.Image;
            pin.ClipboardCache.GetOrEncode(original, null, ImageCodec.EncodePng);
            Assert.True(pin.ClipboardCache.ByteCount > 0);
            pin.RerenderForDisplayScale(2);
            Assert.NotSame(original, pin.PinnedContent.Image);
            Assert.Equal(0, pin.ClipboardCache.ByteCount);
        }
        finally { pin.Close(); }
    });
}
