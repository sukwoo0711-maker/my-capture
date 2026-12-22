using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Gallery;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class ImageDifferenceTests
{
    private static BitmapSource Image(int width, int height, int? at = null, int color = -1)
    {
        int[] pixels = new int[width * height];
        if (at.HasValue) pixels[at.Value] = color;
        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        image.Freeze();
        return image;
    }

    [Fact]
    public void OddWidthAndStripBoundaryMarkTheExactPixel() => StaTestHost.Run(() =>
    {
        var a = Image(17, 159);
        var b = Image(17, 159, 128 * 17 + 16);
        var difference = ImageDifference.Compare(a, b, default);
        Assert.Equal(1, difference.Count);
        Assert.Equal(new System.Windows.Int32Rect(16, 128, 1, 1), difference.Bounds);
        var pixels = new byte[159 * 3];
        difference.Mask.CopyPixels(pixels, 3, 0);
        Assert.Equal(128, pixels[128 * 3 + 2]);
        Assert.Equal(1, pixels.Count(p => p != 0));
        Assert.Equal(difference.Count, ImageDifference.Compare(b, a, default).Count);
        Assert.Equal(0, ImageDifference.Compare(a, a, default).Count);
    });

    [Fact]
    public void DifferentAspectRatiosCountOnlyTheUnionAndIgnoreHiddenRgb() => StaTestHost.Run(() =>
    {
        var a = Image(5000, 2);
        var b = Image(2, 5000, 1, 0x00FFFFFF);
        var result = ImageDifference.Compare(a, b, default);
        Assert.Equal(19992, result.Count);
        Assert.Equal(2, result.Mask.PixelWidth);
        Assert.Equal(2, result.Mask.PixelHeight);
        Assert.ThrowsAny<OperationCanceledException>(() => ImageDifference.Compare(a, b, new CancellationToken(true)));
    });

    [Theory]
    [InlineData(40, 40, 1, "0.1% 미만")]
    [InlineData(4, 4, 1, "6.3%")]
    [InlineData(4, 4, 8, "50%")]
    [InlineData(40, 40, 1599, "99.9%")]
    [InlineData(4, 4, 16, "100%")]
    public void ShareSaysHowMuchChangedAndNeverRoundsATraceAway(int width, int height, int changed, string expected) => StaTestHost.Run(() =>
    {
        using var language = MyCapture.Core.Localization.UiText.UseLanguage("ko-KR");
        int[] pixels = new int[width * height];
        Array.Fill(pixels, -1, 0, changed);
        var other = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        other.Freeze();
        Assert.Equal(expected, ImageDifference.Compare(Image(width, height), other, default).Share);
    });
}
