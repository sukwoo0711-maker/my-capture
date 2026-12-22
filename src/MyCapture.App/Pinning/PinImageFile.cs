using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Gallery;
using MyCapture.App.Themes;

namespace MyCapture.App.Pinning;

/// <summary>Reads the image file a copy in Explorer names, for a pin that shows it.</summary>
internal static class PinImageFile
{
    // The library's limit. A pin keeps its picture decoded for as long as it is open.
    private const long MaxPixels = 100_000_000;
    private const long MaxBytes = 256L * 1024 * 1024;

    // A file on a computer that does not answer must not hold the pin key for as long as Windows tries.
    private static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(10);

    internal static bool IsSupported(string path) => Path.GetExtension(path).ToLowerInvariant()
        is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp" or ".tif" or ".tiff";

    /// <summary>The first picture in the file, decoded on another thread.</summary>
    /// <exception cref="NotSupportedException">The file is gone, damaged, too large or not readable in time.</exception>
    internal static async Task<BitmapSource> ReadAsync(string path, Func<string, BitmapSource>? decode = null, TimeSpan? limit = null)
    {
        Task<BitmapSource> read = Task.Run(() => (decode ?? Decode)(path));
        try
        {
            return await read.WaitAsync(limit ?? ReadLimit).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or NotSupportedException or FormatException or ArgumentException
                                       or InvalidDataException or InvalidOperationException or OverflowException or COMException
                                       or FileNotFoundException or DirectoryNotFoundException)
        {
            _ = read.ContinueWith(static late => _ = late.Exception, TaskScheduler.Default); // Observed when it ends too late.
            throw UserFacingError.Mark(new NotSupportedException(UiText.Get("Pin_ImageFileFailed"), ex));
        }
    }

    private static BitmapSource Decode(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length > MaxBytes) throw new InvalidDataException("The image file is too large.");
        var decoder = BitmapDecoder.Create(file, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
        BitmapFrame frame = decoder.Frames[0];
        if ((long)frame.PixelWidth * frame.PixelHeight > MaxPixels) throw new InvalidDataException("The image has too many pixels.");
        BitmapSource upright = decoder is JpegBitmapDecoder ? GalleryImportService.OrientJpeg(frame) : frame;
        // The pixels a capture has, decoded while the file is open.
        var picture = new CachedBitmap(new FormatConvertedBitmap(upright,
            ClipboardImageReader.CanCarryAlpha(upright.Format) ? PixelFormats.Bgra32 : PixelFormats.Bgr32, null, 0),
            BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        picture.Freeze();
        return picture;
    }
}
