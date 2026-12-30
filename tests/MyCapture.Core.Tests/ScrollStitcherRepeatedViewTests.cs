using MyCapture.Core.Capture;
using Xunit;

namespace MyCapture.Core.Tests;

/// <summary>
/// A page that answers late shows the same view once more before it moves. That view must not be
/// taken for a fixed bar, and must not end the picture early.
/// </summary>
public sealed class ScrollStitcherRepeatedViewTests
{
    private const int Width = 16;
    private const int Height = 400;
    private const int Header = 40;

    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(0, 8, 1)]
    [InlineData(0, 200, 1)]
    [InlineData(0, 300, 3)]
    [InlineData(0, 392, 1)] // Eight rows are in both views.
    [InlineData(Header, 1, 1)]
    [InlineData(Header, 200, 3)]
    [InlineData(Header, 352, 1)]
    public void TheSameViewBeforeTheFirstMovementChangesNothing(int header, int shift, int repeats)
    {
        ScrollFrame first = Frame(0, header);
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(first);
        for (int i = 0; i < repeats; i++)
        {
            ScrollAppendResult same = stitcher.Append(first);
            Assert.Equal((ScrollAppendKind.NoNewContent, Height, 0), (same.Kind, same.OverlapRows, same.AppendedRows));
            Assert.Equal(0, stitcher.HeaderRows);
            Assert.True(stitcher.GetImagePixels().SequenceEqual(first.Pixels));
        }

        ScrollAppendResult moved = stitcher.Append(Frame(shift, header));
        Assert.Equal((ScrollAppendKind.Appended, Height - shift, shift), (moved.Kind, moved.OverlapRows, moved.AppendedRows));
        Assert.Equal(header, stitcher.HeaderRows);
        Assert.True(stitcher.GetImagePixels().SequenceEqual(Frame(0, header, Height + shift).Pixels));
    }

    [Fact]
    public void ACaretThatBlinksBeforeTheFirstMovementIsNoMovement()
    {
        ScrollFrame first = Frame(0), blink = Frame(0);
        foreach (int from in new[] { 120, 300 })
            for (int row = from; row < from + 16; row++) blink.Pixels[row * blink.Stride + 2] ^= 0xFF;
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(first);
        Assert.Equal(ScrollAppendKind.NoNewContent, stitcher.Append(blink).Kind);
        Assert.True(stitcher.GetImagePixels().SequenceEqual(first.Pixels));
        Assert.Equal(300, stitcher.Append(Frame(300)).AppendedRows);
        Assert.True(stitcher.GetImagePixels().SequenceEqual(Frame(0, height: Height + 300).Pixels));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(Header)]
    public void TheSameViewAtTheEndOfThePageChangesNothing(int header)
    {
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Frame(0, header));
        stitcher.Append(Frame(300, header));
        for (int i = 0; i < 3; i++) Assert.Equal(ScrollAppendKind.NoNewContent, stitcher.Append(Frame(300, header)).Kind);
        Assert.Equal(header, stitcher.HeaderRows);
        Assert.True(stitcher.GetImagePixels().SequenceEqual(Frame(0, header, Height + 300).Pixels));
    }

    [Theory]
    [InlineData(399, 256 << 20)]
    [InlineData(32760, Width * 4 * Height - 1)]
    public void AFirstViewThatIsTooLargeLeavesNoPicture(int maxHeight, long maxBytes)
    {
        var stitcher = new ScrollStitcher(Width, new ScrollStitchOptions(MaxOutputHeight: maxHeight, MaxOutputBytes: maxBytes));
        Assert.Equal(ScrollAppendKind.LimitReached, stitcher.Append(Frame(0)).Kind);
        Assert.False(stitcher.HasContent);
    }

    // The colors of a row belong to its place on the page.
    private static ScrollFrame Frame(int top, int header = 0, int height = Height)
    {
        byte[] pixels = new byte[Width * height * ScrollFrame.BytesPerPixel];
        for (int row = 0; row < height; row++)
        {
            int number = row < header ? 10000 + row : top + row - header;
            for (int x = 0; x < Width; x++)
            {
                Span<byte> pixel = pixels.AsSpan((row * Width + x) * ScrollFrame.BytesPerPixel, ScrollFrame.BytesPerPixel);
                (pixel[0], pixel[1], pixel[2], pixel[3]) = ((byte)number, (byte)(number >> 8), (byte)(number * 37), 255);
            }
        }

        return new ScrollFrame(Width, height, pixels);
    }
}
