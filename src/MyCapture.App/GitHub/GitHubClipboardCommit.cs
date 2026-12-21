using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Editing;
using MyCapture.Platform.Imaging;
using MyCapture.App.Threading;

namespace MyCapture.App.GitHub;

internal static class GitHubClipboardCommit
{
    // Compare and write under the same clipboard lock, including after the STA queue wait.
    internal static Task<bool> CopyUrlAsync(string url, uint expectedVersion) =>
        ClipboardImageService.RunCopySerializedAsync(() => StaThreadTask.RunAsync(
            () => ClipboardWriter.TrySetTextAtVersion(url, expectedVersion),
            "MyCapture attachment URL writer"));

    internal static async Task<uint> CopyImageAsync(BitmapSource image, string? sourceUrl, uint expectedVersion)
    {
        uint written = 0;
        await ClipboardImageService.RunCopySerializedAsync(() => StaThreadTask.RunAsync(() =>
        {
            if (GetVersion() != expectedVersion) return false;
            var png = ImageCodec.EncodePng(image, sourceUrl);
            BitmapSource opaque = ImageCodec.HasAlpha(image) ? ImageCodec.FlattenOnto(image, Colors.White) : image;
            if (opaque.Format != PixelFormats.Bgr32)
                opaque = new FormatConvertedBitmap(opaque, PixelFormats.Bgr32, null, 0);
            using var dib = ClipboardImageService.CreateCaptureDib(opaque);
            written = ClipboardWriter.TrySetPngAtVersion(png, dib?.ToArray(), expectedVersion);
            return written != 0;
        }, "MyCapture attachment image writer"));
        return written;
    }

    internal static uint GetVersion() => ClipboardWriter.GetVersion();
}
