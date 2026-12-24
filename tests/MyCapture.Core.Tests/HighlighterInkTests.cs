using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;
using Xunit;

namespace MyCapture.Core.Tests;

public sealed class HighlighterInkTests
{
    private static readonly ColorRgba Yellow = ColorRgba.FromRgb(0xFF, 0xE0, 0x1B).WithAlpha(110);

    [Theory]
    [InlineData(0, 0)]
    [InlineData(55, 0.325)]
    [InlineData(110, 0.65)]
    [InlineData(255, 1)]
    public void StrengthFollowsTheStoredOpacityAndIsFullAtFullOpacity(byte alpha, double strength) =>
        Assert.Equal(strength, HighlighterInk.Strength(alpha), 6);

    [Fact]
    public void ALightPageTakesTheColourAndItsTextStaysAsDarkAsItWas()
    {
        Assert.Equal((255, 235, 107), Ink(255, page: 1));
        Assert.Equal((0, 0, 0), Ink(0, page: 1));
        (int r, int g, int b) = Ink(0x37, page: 1);
        Assert.True(r <= 0x37 && g <= 0x37 && b <= 0x37, $"Dark grey text turned lighter: {r}, {g}, {b}.");
    }

    [Fact]
    public void ADarkPageLightensAndItsTextStaysAsLightAsItWas()
    {
        Assert.Equal((109, 96, 12), Ink(0, page: 0));
        Assert.Equal((255, 255, 255), Ink(255, page: 0));
        (int r, int g, int b) = Ink(0xC8, page: 0);
        Assert.True(r >= 0xC8 && g >= 0xC8 && b >= 0xC8, $"Light grey text turned darker: {r}, {g}, {b}.");
    }

    [Fact]
    public void TheInkTurnsFromLighteningToDarkeningGraduallyWithThePage()
    {
        Assert.Equal(0, HighlighterInk.DarkeningShare(0.30));
        Assert.Equal(0.5, HighlighterInk.DarkeningShare(0.475), 6);
        Assert.Equal(1, HighlighterInk.DarkeningShare(0.65));

        // Along a page whose brightness rises from 0 to 1 over two cells, no pixel stands out from the next.
        const int width = 2 * HighlighterInk.PageCell;
        byte[] row = Grey(128, width);
        HighlighterInk.Fill(row, width, 1, Yellow, inkGaps: true, [0f, 0.5f, 1f], 3, 0, 0);
        for (int x = 1; x < width; x++)
        {
            for (int channel = 0; channel < 3; channel++)
                Assert.InRange(row[(x * 4) + channel] - row[((x - 1) * 4) + channel], -4, 4);
        }

        Assert.True(row[^4] < row[0] - 40, "The blue channel must fall towards the light end.");
    }

    [Fact]
    public void AnEvenAreaTakesTheSameColourWhicheverWayItIsInked()
    {
        foreach (byte value in new byte[] { 0, 40, 90, 128, 170, 200, 255 })
        {
            (int r, int g, int b) = Ink(value, value / 255f);
            ColorRgba even = HighlighterInk.Over(ColorRgba.FromRgb(value, value, value), Yellow);
            Assert.Equal(255, even.A);
            Assert.InRange(even.R - r, -1, 1);
            Assert.InRange(even.G - g, -1, 1);
            Assert.InRange(even.B - b, -1, 1);

            // Translucent, it gives that colour once it is laid over the area.
            ColorRgba laid = HighlighterInk.Over(ColorRgba.FromRgb(value, value, value), Yellow, translucent: true);
            Assert.Equal(166, laid.A);
            double part = laid.A / 255.0;
            Assert.InRange((value * (1 - part)) + (laid.R * part) - r, -1.5, 1.5);
            Assert.InRange((value * (1 - part)) + (laid.B * part) - b, -1.5, 1.5);
        }
    }

    [Fact]
    public void WhereThePictureIsTransparentTheInkIsATranslucentColourOrStaysOut()
    {
        byte[] page = new byte[4], picture = new byte[4];
        HighlighterInk.Fill(page, 1, 1, Yellow, inkGaps: true, [1f], 1, 0, 0);
        HighlighterInk.Fill(picture, 1, 1, Yellow, inkGaps: false, [1f], 1, 0, 0);

        // Premultiplied: the colour at 65 % opacity.
        Assert.Equal(166, page[3]);
        Assert.InRange(page[2], (byte)165, (byte)166);
        Assert.InRange(page[1], (byte)145, (byte)147);
        Assert.InRange(page[0], (byte)17, (byte)18);
        Assert.Equal(new byte[4], picture);
    }

    private static (int R, int G, int B) Ink(byte value, float page)
    {
        byte[] pixel = Grey(value, 1);
        HighlighterInk.Fill(pixel, 1, 1, Yellow, inkGaps: true, [page], 1, 0, 0);
        Assert.Equal(255, pixel[3]);
        return (pixel[2], pixel[1], pixel[0]);
    }

    private static byte[] Grey(byte value, int count)
    {
        byte[] pixels = new byte[count * 4];
        for (int i = 0; i < pixels.Length; i++) pixels[i] = i % 4 == 3 ? (byte)255 : value;
        return pixels;
    }
}
