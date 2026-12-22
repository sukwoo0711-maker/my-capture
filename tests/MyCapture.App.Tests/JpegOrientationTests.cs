using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.App.Pinning;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>A photo's camera details turn it upright; damaged ones leave the picture as stored instead of failing.</summary>
public sealed class JpegOrientationTests
{
    [Theory]
    [InlineData("none", 4, 8)]
    [InlineData("byte order", 8, 4)]
    [InlineData("directory", 8, 4)]
    [InlineData("zeros", 8, 4)]
    public void EveryReaderOfAPhotoShowsIt(string damage, int width, int height) => StaTestHost.Run(() =>
    {
        byte[] photo = Photo(damage);

        using (var stream = new MemoryStream(photo))
        {
            // As the import reads it: a decoder that loads everything at once refuses damaged camera details.
            BitmapFrame frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None).Frames[0];
            BitmapSource imported = GalleryImportService.OrientJpeg(frame);
            Assert.Equal((width, height), (imported.PixelWidth, imported.PixelHeight));
        }

        using (var stream = new MemoryStream(photo))
        {
            BitmapSource placed = AnnotationImageStore.DecodeUpright(stream);
            Assert.True(placed.IsFrozen);
            Assert.Equal((width, height), (placed.PixelWidth, placed.PixelHeight));
        }

        string directory = OwnedTestDirectory.Create("jpeg-orientation");
        try
        {
            string path = Path.Combine(directory, "photo.jpg");
            File.WriteAllBytes(path, photo);
            BitmapSource pinned = PinImageFile.ReadAsync(path).GetAwaiter().GetResult();
            Assert.Equal((width, height), (pinned.PixelWidth, pinned.PixelHeight));
        }
        finally { OwnedTestDirectory.Delete(directory); }
    });

    /// <summary>An 8 by 4 photo taken with the camera on its side.</summary>
    private static byte[] Photo(string damage)
    {
        var metadata = new BitmapMetadata("jpg");
        metadata.SetQuery("/app1/ifd/{ushort=274}", (ushort)6);
        var encoder = new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(
            BitmapSource.Create(8, 4, 96, 96, PixelFormats.Bgr24, null, new byte[8 * 4 * 3], 8 * 3), null, metadata, null));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        byte[] bytes = stream.ToArray();
        int header = bytes.AsSpan().IndexOf("Exif\0\0"u8) + 6;
        Assert.True(header > 6);
        switch (damage)
        {
            case "byte order": bytes[header] = 0x41; break;
            case "directory": bytes.AsSpan(header + 4, 4).Fill(0x7F); break;
            case "zeros": bytes.AsSpan(header, 24).Clear(); break;
        }
        return bytes;
    }
}
