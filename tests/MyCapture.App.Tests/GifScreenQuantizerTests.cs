using System.IO;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Recording;
using Xunit;
using Xunit.Abstractions;

namespace MyCapture.App.Tests;

/// <summary>
/// The colours of one GIF image: what fills the screen stays exactly as it is, soft changes get
/// no bands, text gets no dots, and a photo is no worse than with the platform encoder.
/// </summary>
public sealed class GifScreenQuantizerTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(17)]
    [InlineData(200)]
    [InlineData(255)]
    public void AsManyColoursAsFit_AreAllKept(int colours)
    {
        const int width = 97, height = 41;
        uint[] used = DistinctColours(colours, seed: colours);
        var random = new Random(colours);
        byte[] pixels = Picture(width, height, (x, y) => (y * width) + x < colours ? used[(y * width) + x] : used[random.Next(colours)]);

        GifIndexedImage image = Quantize(pixels, width, height);

        Assert.Equal(colours, image.Palette.Length);
        Assert.False(image.ManyColours);
        Assert.Equal(pixels, Paint(image, width, height));
    }

    /// <summary>
    /// Panels of 24 colours, some a level or two apart, beside a photo that needs every other
    /// entry. They come first in the palette, where the writer looks for colours to rely on.
    /// </summary>
    [Fact]
    public void WidelyUsedColours_AreExactBesideAPhoto()
    {
        const int width = 480, height = 240;
        uint[] panels = DistinctColours(16, seed: 5);
        panels = [.. panels, .. panels.Take(8).Select(colour => colour ^ 0x000201)];
        byte[] pixels = Photo(width, height, seed: 11);
        ForEach(width / 2, height, (x, y) => Put(pixels, width, (width / 2) + x, y, panels[(y / 40 * 4) + (x / 60)]));

        GifIndexedImage image = Quantize(pixels, width, height);
        byte[] painted = Paint(image, width, height);

        Assert.True(image.ManyColours, "The photo has too few colours for this test.");
        Assert.Equal(panels.Order(), image.Palette.Take(image.FlatColours).Order());
        ForEach(width / 2, height, (x, y) => Assert.Equal(Get(pixels, width, (width / 2) + x, y), Get(painted, width, (width / 2) + x, y)));
    }

    /// <summary>
    /// A page beside a photo, with the faint noise a recording leaves around its colour. The
    /// photo's pixels pass their errors on, those of the page neither take nor make any.
    /// </summary>
    [Fact]
    public void NoisyPageBesideAPhoto_GetsNoDots()
    {
        const int width = 480, height = 240;
        const uint page = 0xFFF7F4F1;
        var random = new Random(4);
        byte[] pixels = Photo(width, height, seed: 12);
        ForEach(width / 2, height, (x, y) => Put(
            pixels,
            width,
            (width / 2) + x,
            y,
            random.Next(3) != 0 ? page : page + (uint)(random.Next(-2, 3) + (random.Next(-2, 3) * 0x100) + (random.Next(-2, 3) * 0x10000))));

        GifIndexedImage image = Quantize(pixels, width, height);
        byte[] painted = Paint(image, width, height);

        Assert.True(image.ManyColours, "The photo has too few colours for this test.");
        ForEach(width / 2, height, (x, y) => Assert.Equal(page, Get(painted, width, (width / 2) + x, y)));
    }

    /// <summary>
    /// An app window: a flat page with anti-aliased text, a soft gradient bar and enough other
    /// colours to fill the palette. The page keeps its colour next to every letter, and no
    /// pixel of a letter takes a colour that stands out.
    /// </summary>
    [Fact]
    public void FlatPageAndText_GetNoDots()
    {
        const int width = 480, height = 270;
        const uint page = 0xFFF7F4F1;
        bool[] text = new bool[width * height];
        byte[] pixels = Picture(width, height, (x, y) => y < 40 ? Mix(0xFF2B5797, 0xFFE0A040, x / (double)width) : page);
        var random = new Random(9);
        for (int line = 60; line < height - 12; line += 16)
        {
            for (int x = 20; x < width - 20; x += 3 + random.Next(4))
            {
                // A stem with soft sides, in one of a few inks.
                uint ink = (line / 16 % 3) switch { 0 => 0xFF202428, 1 => 0xFF1F5FBF, _ => 0xFFB03A2E };
                double soft = random.Next(1, 8) / 8.0;
                for (int row = line; row < line + 9; row++)
                {
                    Letter(x, row, Mix(page, ink, soft));
                    Letter(x + 1, row, ink);
                    Letter(x + 2, row, Mix(page, ink, 1 - soft));
                }
            }
        }

        GifIndexedImage image = Quantize(pixels, width, height);
        byte[] painted = Paint(image, width, height);

        Assert.InRange(CountColours(pixels), GifScreenQuantizer.MaximumPalette + 1, GifScreenQuantizer.MaximumColours);
        int worst = 0;
        ForEach(width, height, (x, y) =>
        {
            if (y >= 40)
            {
                int off = Off(Get(pixels, width, x, y), Get(painted, width, x, y));
                Assert.True(text[(y * width) + x] || off == 0, $"The page has a dot at {x},{y}.");
                worst = Math.Max(worst, off);
            }
        });
        Assert.True(worst <= 6, $"A letter is off by {worst} levels.");

        void Letter(int x, int y, uint colour)
        {
            Put(pixels, width, x, y, colour);
            text[(y * width) + x] = true;
        }
    }

    /// <summary>
    /// A wallpaper that shades from one colour to another over the whole picture. Averaged over
    /// what the eye sees as one spot its brightness follows the source, so there are no steps,
    /// and no pixel stands out of it.
    /// </summary>
    [Theory]
    [InlineData(0xFF143C78, 0xFFF0C8A0)]
    [InlineData(0xFF10141C, 0xFF2C3E58)]
    public void LargeGradient_HasNoBandsAndNoStrongDots(uint from, uint to)
    {
        const int width = 640, height = 360;
        byte[] pixels = Picture(width, height, (x, y) => Mix(from, to, ((x / (double)width) + (y / (double)height)) / 2));

        byte[] painted = Paint(Quantize(pixels, width, height), width, height);

        (double brightness, double channel) = LargestSpotErrors(pixels, painted, width, height, 8);
        int worst = LargestError(pixels, painted);
        output.WriteLine($"8x8 mean off by at most {brightness:0.00} levels of brightness and {channel:0.00} of a channel, one pixel by {worst}");
        Assert.True(brightness <= 2, $"A spot is {brightness:0.00} levels too bright or dark: a band.");
        Assert.True(channel <= 4, $"A spot is off by {channel:0.00} levels in one channel: a tint.");
        Assert.True(worst <= 12, $"A pixel is off by {worst} levels: a dot.");
    }

    /// <summary>
    /// Every hue over the whole picture, as in some wallpapers: neighbouring entries are then
    /// some forty levels apart, and patterns of too few colours leave patches. Spots still
    /// follow the source, with the grain of a photo and without.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public void EveryHue_HasNoPatches(int grain)
    {
        const int width = 640, height = 360;
        var random = new Random(7);
        byte[] pixels = Picture(width, height, (x, y) =>
        {
            int noise = grain == 0 ? 0 : random.Next(-grain, grain + 1);
            return 0xFF000000 | (Wave(0.011, 0.007, 0) << 16) | (Wave(-0.008, 0.013, 2) << 8) | Wave(0.006, -0.012, 4);

            uint Wave(double alongX, double alongY, double phase) =>
                (uint)Math.Clamp((int)(128 + (140 * Math.Sin((x * alongX) + (y * alongY) + phase))) + noise, 0, 255);
        });
        GifIndexedImage image = Quantize(pixels, width, height);
        Assert.True(image.ManyColours, "The picture has too few colours for this test.");

        byte[] painted = Paint(image, width, height);
        byte[] platform = Decode(WicGifFrameEncoder.Encode(pixels, width, height, width * 4));

        double spots = Psnr(SpotSquaredError(pixels, painted, width, height));
        (double brightness, double channel) = LargestSpotErrors(pixels, painted, width, height, 8);
        (double platformBrightness, double platformChannel) = LargestSpotErrors(pixels, platform, width, height, 8);
        output.WriteLine($"5x5 {spots:0.0} dB, 8x8 mean off by at most {brightness:0.0} levels of brightness ({platformBrightness:0.0} platform) and {channel:0.0} of a channel ({platformChannel:0.0} platform)");
        Assert.True(spots >= 38.5, $"Seen as spots the picture is off: {spots:0.0} dB.");
        Assert.True(brightness <= 8, $"A spot is {brightness:0.0} levels too bright or dark: a patch.");
        Assert.True(channel <= 23, $"A spot is off by {channel:0.0} levels in one channel: a patch.");
    }

    [Fact]
    public void SmallLabelOnAPhoto_KeepsItsColour()
    {
        const int width = 640, height = 360;
        const uint label = 0xFF1E5AF0;
        byte[] pixels = Photo(width, height, seed: 3, tint: 0x2F6B35);
        for (int stem = 0; stem < 12; stem++)
        {
            for (int y = 0; y < 9; y++)
            {
                Put(pixels, width, 300 + (stem * 5), 200 + y, label);
                Put(pixels, width, 301 + (stem * 5), 200 + y, label);
            }
        }

        byte[] painted = Paint(Quantize(pixels, width, height), width, height);

        for (int stem = 0; stem < 12; stem++)
        {
            int off = Off(label, Get(painted, width, 300 + (stem * 5), 204));
            Assert.True(off <= 16, $"The label's blue is off by {off} levels.");
        }
    }

    /// <summary>
    /// A sky above a photo. Most of its pixels are within a level or two of an entry. Written
    /// as that entry without passing the rest on, they would form areas of one colour with
    /// edges the sky does not have.
    /// </summary>
    [Theory]
    [InlineData(0xFFB4C8D2, 0xFFE6D8D2, 1)]
    [InlineData(0xFF1A2A44, 0xFF6E5A64, 0)]
    [InlineData(0xFF5C5E5E, 0xFF947064, 0)]
    public void SkyAboveAPhoto_HasNoSteps(uint from, uint to, int grain)
    {
        const int width = 640, height = 360, sky = 200;
        byte[] pixels = Photo(width, height, seed: 43, tint: 0x606848);
        var random = new Random(43);
        ForEach(width, sky, (x, y) =>
        {
            uint colour = Mix(from, to, Math.Clamp((y / (double)sky) + (0.06 * Math.Sin((x * 0.013) + (y * 0.021))), 0, 1));
            Put(pixels, width, x, y, (uint)(colour + (random.Next(-grain, grain + 1) * 0x010101L)));
        });

        GifIndexedImage image = Quantize(pixels, width, height);
        Assert.True(image.ManyColours, "The photo has too few colours for this test.");
        byte[] painted = Paint(image, width, height);
        byte[] platform = Decode(WicGifFrameEncoder.Encode(pixels, width, height, width * 4));

        double spots = Psnr(SpotSquaredError(pixels, painted, width, sky)), theirs = Psnr(SpotSquaredError(pixels, platform, width, sky));
        output.WriteLine($"5x5 of the sky {spots:0.0} dB ({theirs:0.0} platform)");
        Assert.True(spots >= 57, $"Seen as spots the sky is off: {spots:0.0} dB ({theirs:0.0} with the platform encoder).");
    }

    /// <summary>
    /// Small areas of a photo in a muted shade that nothing else in it has, such as a lawn or a
    /// brick wall in the evening. The entries near them are greys, and no mix of greys is green:
    /// they keep their tint only while the palette also has a colour on the other side of it.
    /// </summary>
    [Theory]
    [InlineData(31, 0x808080)]
    [InlineData(33, 0x808080)]
    [InlineData(34, 0x506078)]
    public void SmallShadesOfAPhoto_KeepTheirTint(int seed, int tint)
    {
        const int width = 640, height = 360, across = 40, down = 24;
        (int Left, int Top, uint Shade)[] areas = [(120, 90, 0xFF34482C), (440, 90, 0xFF564668), (120, 250, 0xFF2C4C58), (440, 250, 0xFF60402C)];
        byte[] pixels = Photo(width, height, seed, tint);
        var random = new Random(seed);
        foreach ((int left, int top, uint shade) in areas)
        {
            ForEach(across, down, (x, y) => Put(pixels, width, left + x, top + y, (uint)(shade + (random.Next(-30, 31) * 0x010101L))));
        }

        GifIndexedImage image = Quantize(pixels, width, height);
        Assert.True(image.ManyColours, "The photo has too few colours for this test.");
        byte[] painted = Paint(image, width, height);

        foreach ((int left, int top, uint shade) in areas)
        {
            double blue = 0, green = 0, red = 0;
            ForEach(across, down, (x, y) =>
            {
                int offset = (((top + y) * width) + left + x) * 4;
                blue += (painted[offset] - pixels[offset]) / (double)(across * down);
                green += (painted[offset + 1] - pixels[offset + 1]) / (double)(across * down);
                red += (painted[offset + 2] - pixels[offset + 2]) / (double)(across * down);
            });
            double off = Math.Max(Math.Abs(blue - green), Math.Abs(red - green));
            output.WriteLine($"{shade & 0xFFFFFF:X6} on average off by {red:0.0} red, {green:0.0} green, {blue:0.0} blue");
            Assert.True(off <= 3, $"The area of {shade & 0xFFFFFF:X6} has another tint: {off:0.0} levels.");
        }
    }

    /// <summary>
    /// Against the platform encoder, whose colours 7.0.0 used, on pictures full of colours:
    /// pixels are closer on average, spots of 5x5 are close enough, and a colour that has an
    /// entry of its own is written exactly wherever it appears.
    /// </summary>
    [Theory]
    [InlineData(21, 0x808080)]
    [InlineData(22, 0x2F6B35)]
    [InlineData(23, 0xC08050)]
    public void Photo_IsNoFurtherOffThanWithThePlatformEncoder(int seed, int tint)
    {
        const int width = 640, height = 360;
        byte[] pixels = Photo(width, height, seed, tint);
        GifIndexedImage image = Quantize(pixels, width, height);
        Assert.True(image.ManyColours, "The photo has too few colours for this test.");
        byte[] painted = Paint(image, width, height);
        byte[] platform = Decode(WicGifFrameEncoder.Encode(pixels, width, height, width * 4));

        double ours = Psnr(MeanSquaredError(pixels, painted)), theirs = Psnr(MeanSquaredError(pixels, platform));
        double ourSpots = Psnr(SpotSquaredError(pixels, painted, width, height)), theirSpots = Psnr(SpotSquaredError(pixels, platform, width, height));
        output.WriteLine($"pixels {ours:0.0} dB ({theirs:0.0} platform), 5x5 {ourSpots:0.0} dB ({theirSpots:0.0} platform)");
        Assert.True(ours >= theirs + 2, $"{ours:0.0} dB against {theirs:0.0} dB with the platform encoder.");
        Assert.True(ourSpots >= 47, $"Seen as spots the photo is off: {ourSpots:0.0} dB ({theirSpots:0.0} with the platform encoder).");
        var own = image.Palette.ToHashSet();
        ForEach(width, height, (x, y) =>
        {
            uint colour = Get(pixels, width, x, y);
            Assert.True(!own.Contains(colour) || Get(painted, width, x, y) == colour, $"The pixel at {x},{y} has an entry of its own but another colour.");
        });
    }

    /// <summary>One of the 256 entries of a GIF table must stay free for the pixels an image does not repaint.</summary>
    [Fact]
    public void AnyPicture_LeavesTheTransparentEntryFree()
    {
        const int width = 320, height = 200;
        var random = new Random(1);
        foreach (int levels in new[] { 2, 4, 6, 7, 16, 256 })
        {
            byte[] pixels = Picture(width, height, (_, _) =>
                0xFF000000 | ((uint)(random.Next(levels) * 255 / (levels - 1)) << 16) | ((uint)(random.Next(levels) * 255 / (levels - 1)) << 8) | (uint)(random.Next(levels) * 255 / (levels - 1)));
            GifIndexedImage image = Quantize(pixels, width, height);
            Assert.InRange(image.Palette.Length, 1, GifScreenQuantizer.MaximumPalette);
            Assert.Equal(width * height, image.Indices.Length);
            Assert.True(image.Indices.Max() < image.Palette.Length, "An index points past the palette.");
        }
    }

    /// <summary>
    /// The buffers are kept between images on each thread, so neither an earlier image nor the
    /// thread may show in the result. The app makes the images of one GIF on several threads.
    /// </summary>
    [Fact]
    public void SamePixels_GiveTheSameImageOnEveryThreadAndInAnyOrder()
    {
        (int Width, int Height, byte[] Pixels)[] pictures =
        [
            (320, 180, Photo(320, 180, seed: 1)),
            (96, 64, Picture(96, 64, (x, y) => Mix(0xFF000000, 0xFFFFFFFF, (x + y) / 160.0))),
            (640, 360, Photo(640, 360, seed: 2, tint: 0x2F6B35)),
            (33, 9, Picture(33, 9, (x, y) => (x + y) % 2 == 0 ? 0xFFFFFFFF : 0xFF102030)),
            (400, 300, Picture(400, 300, (x, y) => 0xFF000000 | (uint)(((x * 7) % 256) << 16) | (uint)(((y * 5) % 256) << 8) | (uint)((x * y) % 256))),
            (1, 1, Picture(1, 1, (_, _) => 0xFF123456)),
        ];
        GifIndexedImage[] expected = pictures.Select(picture => Quantize(picture.Pixels, picture.Width, picture.Height)).ToArray();

        int different = 0;
        Exception? failure = null;
        Thread[] threads = Enumerable.Range(0, 8).Select(thread => new Thread(() =>
        {
            try
            {
                for (int round = 0; round < 12; round++)
                {
                    int index = ((thread * 5) + (round * (thread % 2 == 0 ? 1 : 5))) % pictures.Length;
                    (int width, int height, byte[] pixels) = pictures[index];
                    if (!Same(expected[index], Quantize(pixels, width, height)))
                    {
                        _ = Interlocked.Increment(ref different);
                    }
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })).ToArray();
        foreach (Thread thread in threads)
        {
            thread.Start();
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        Assert.Null(failure);
        Assert.Equal(0, different);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 9)]
    [InlineData(9, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 3)]
    [InlineData(17, 5)]
    [InlineData(31, 33)]
    [InlineData(257, 3)]
    [InlineData(255, 129)]
    public void OddSizesAndPaddedRows_GiveTheSameImage(int width, int height)
    {
        foreach (byte[] pixels in new[]
                 {
                     Photo(width, height, seed: width),
                     Picture(width, height, (x, y) => (x / 3) + (y / 3) == 1 ? 0xFFFFFFFF : 0xFF204060),
                     Picture(width, height, (x, y) => Mix(0xFF302010, 0xFFC0E0FF, (x + y) / (double)(width + height))),
                 })
        {
            GifIndexedImage packed = Quantize(pixels, width, height);
            Assert.True(packed.Indices.Max() < packed.Palette.Length, "An index points past the palette.");
            if (CountColours(pixels) <= GifScreenQuantizer.MaximumPalette)
            {
                Assert.Equal(pixels, Paint(packed, width, height));
            }

            // Rows with other bytes behind them, as a cropped or padded buffer has.
            int stride = (width * 4) + 20;
            byte[] padded = new byte[(stride * (height - 1)) + (width * 4)];
            padded.AsSpan().Fill(0x5A);
            for (int row = 0; row < height; row++)
            {
                pixels.AsSpan(row * width * 4, width * 4).CopyTo(padded.AsSpan(row * stride));
            }

            Assert.True(Same(packed, GifScreenQuantizer.Quantize(padded, stride, width, height)!));
        }
    }

    /// <summary>A pixel that is not opaque leaves the image to the platform encoder, as before.</summary>
    [Fact]
    public void TranslucentPixels_AreLeftToThePlatformEncoder() => BenchmarkSta.Run(() =>
    {
        const int width = 60, height = 40;
        foreach (byte[] pixels in new[] { Photo(width, height, seed: 8), Picture(width, height, (_, _) => 0xFF406080) })
        {
            Assert.NotNull(GifScreenQuantizer.Quantize(pixels, width * 4, width, height));
            pixels[^1] = 254;
            Assert.Null(GifScreenQuantizer.Quantize(pixels, width * 4, width, height));
            Assert.Equal(Write(pixels, width, height, GifImageEncoder.Wic), Write(pixels, width, height, GifImageEncoder.Screen));
        }
    });

    /// <summary>Windows reads back every size of colour table and code the writer makes from the image.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(17)]
    [InlineData(128)]
    [InlineData(129)]
    [InlineData(255)]
    public void WrittenImage_ShowsTheSameColoursInWindows(int colours) => BenchmarkSta.Run(() =>
    {
        const int width = 61, height = 37;
        uint[] used = DistinctColours(colours, seed: 40 + colours);
        var random = new Random(colours);
        byte[] pixels = Picture(width, height, (x, y) => (y * width) + x < colours ? used[(y * width) + x] : used[random.Next(colours)]);
        Assert.Equal(pixels, Decode(Write(pixels, width, height, GifImageEncoder.Screen)));
    });

    [Fact]
    public void BuffersSmallerThanTheImage_AreRejected()
    {
        Assert.Throws<ArgumentException>(() => GifScreenQuantizer.Quantize(new byte[15], 8, 2, 2));
        Assert.Throws<ArgumentException>(() => GifScreenQuantizer.Quantize(new byte[16], 7, 2, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => GifScreenQuantizer.Quantize(new byte[16], 8, 0, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => GifScreenQuantizer.Quantize(new byte[16], 8, 2, 0));
        Assert.Throws<ArgumentNullException>(() => GifScreenQuantizer.Quantize(null!, 8, 2, 2));
    }

    private static GifIndexedImage Quantize(byte[] pixels, int width, int height)
    {
        GifIndexedImage? image = GifScreenQuantizer.Quantize(pixels, width * 4, width, height);
        Assert.NotNull(image);
        return image;
    }

    private static bool Same(GifIndexedImage expected, GifIndexedImage actual) =>
        expected.ManyColours == actual.ManyColours
        && expected.FlatColours == actual.FlatColours
        && expected.Palette.AsSpan().SequenceEqual(actual.Palette)
        && expected.Indices.AsSpan().SequenceEqual(actual.Indices);

    private static byte[] Write(byte[] pixels, int width, int height, GifImageEncoder encoder)
    {
        using var stream = new MemoryStream();
        using (var writer = new AnimatedGifWriter(stream, width, height, 10, leaveOpen: true, encoder: encoder))
        {
            _ = writer.AddFrame(pixels, width * 4, 10);
            writer.Complete();
        }

        return stream.ToArray();
    }

    /// <summary>The first image of a GIF as Windows decodes it.</summary>
    private static byte[] Decode(byte[] gif)
    {
        BitmapFrame frame = new GifBitmapDecoder(new MemoryStream(gif), BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
        var bgra = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        byte[] pixels = new byte[bgra.PixelWidth * bgra.PixelHeight * 4];
        bgra.CopyPixels(pixels, bgra.PixelWidth * 4, 0);
        return pixels;
    }

    internal static byte[] Paint(GifIndexedImage image, int width, int height) =>
        Picture(width, height, (x, y) => image.Palette[image.Indices[(y * width) + x]] | 0xFF000000);

    internal static byte[] Picture(int width, int height, Func<int, int, uint> colour)
    {
        byte[] pixels = new byte[width * height * 4];
        ForEach(width, height, (x, y) => Put(pixels, width, x, y, colour(x, y)));
        return pixels;
    }

    /// <summary>Soft shapes with ever finer detail and a little grain, in the shades of a tint: like a photo.</summary>
    internal static byte[] Photo(int width, int height, int seed, int tint = 0x808080)
    {
        (int Size, double Light, double Shade)[] layers = [(96, 70, 26), (40, 34, 14), (17, 20, 7), (7, 12, 3), (3, 8, 2)];
        var random = new Random(seed);
        double[][][] lattices = layers
            .Select(layer => Enumerable.Range(0, 3)
                .Select(_ => Enumerable.Range(0, ((width / layer.Size) + 2) * ((height / layer.Size) + 2)).Select(_ => (random.NextDouble() * 2) - 1).ToArray())
                .ToArray())
            .ToArray();
        return Picture(width, height, (x, y) =>
        {
            double light = 0, warm = 0, cool = 0;
            for (int index = 0; index < layers.Length; index++)
            {
                light += layers[index].Light * At(lattices[index][0], layers[index].Size, x, y);
                warm += layers[index].Shade * At(lattices[index][1], layers[index].Size, x, y);
                cool += layers[index].Shade * At(lattices[index][2], layers[index].Size, x, y);
            }

            light += random.Next(-2, 3);
            return 0xFF000000
                | (Level(((tint >> 16) & 255) + light + warm) << 16)
                | (Level(((tint >> 8) & 255) + light - (warm / 2) + (cool / 2)) << 8)
                | Level((tint & 255) + light - cool);
        });

        double At(double[] lattice, int size, int x, int y)
        {
            int columns = (width / size) + 2, column = x / size, row = y / size;
            double u = Ease((x % size) / (double)size), v = Ease((y % size) / (double)size);
            int at = (row * columns) + column;
            double upper = lattice[at] + ((lattice[at + 1] - lattice[at]) * u);
            double lower = lattice[at + columns] + ((lattice[at + columns + 1] - lattice[at + columns]) * u);
            return upper + ((lower - upper) * v);
        }

        static double Ease(double t) => t * t * (3 - (2 * t));

        static uint Level(double value) => (uint)Math.Clamp((int)Math.Round(value), 0, 255);
    }

    private static uint[] DistinctColours(int count, int seed)
    {
        var random = new Random(seed);
        var colours = new HashSet<uint>();
        while (colours.Count < count)
        {
            _ = colours.Add(0xFF000000 | (uint)random.Next(1 << 24));
        }

        return [.. colours];
    }

    internal static uint Mix(uint from, uint to, double part)
    {
        uint mixed = 0xFF000000;
        for (int shift = 0; shift < 24; shift += 8)
        {
            double start = (from >> shift) & 255, end = (to >> shift) & 255;
            mixed |= (uint)Math.Round(start + ((end - start) * part)) << shift;
        }

        return mixed;
    }

    internal static void ForEach(int width, int height, Action<int, int> action)
    {
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                action(x, y);
            }
        }
    }

    internal static void Put(byte[] pixels, int width, int x, int y, uint colour) =>
        BitConverter.TryWriteBytes(pixels.AsSpan(((y * width) + x) * 4), colour);

    internal static uint Get(byte[] pixels, int width, int x, int y) => BitConverter.ToUInt32(pixels, ((y * width) + x) * 4);

    /// <summary>The levels the channel that is furthest off is off by.</summary>
    internal static int Off(uint expected, uint actual)
    {
        int most = 0;
        for (int shift = 0; shift < 24; shift += 8)
        {
            most = Math.Max(most, Math.Abs((int)((expected >> shift) & 255) - (int)((actual >> shift) & 255)));
        }

        return most;
    }

    private static int CountColours(byte[] pixels)
    {
        var colours = new HashSet<uint>();
        for (int offset = 0; offset < pixels.Length; offset += 4)
        {
            _ = colours.Add(BitConverter.ToUInt32(pixels, offset));
        }

        return colours.Count;
    }

    private static int LargestError(byte[] expected, byte[] actual)
    {
        int most = 0;
        for (int offset = 0; offset < expected.Length; offset++)
        {
            most = Math.Max(most, Math.Abs(expected[offset] - actual[offset]));
        }

        return most;
    }

    private static double MeanSquaredError(byte[] expected, byte[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        double sum = 0;
        for (int offset = 0; offset < expected.Length; offset++)
        {
            double off = expected[offset] - actual[offset];
            sum += off * off;
        }

        return sum / (expected.Length / 4 * 3);
    }

    /// <summary>The mean squared error of the 5x5 means: what is left of the dots from a normal distance.</summary>
    private static double SpotSquaredError(byte[] expected, byte[] actual, int width, int height)
    {
        double sum = 0;
        int count = 0;
        ForEachSpot(expected, actual, width, height, 5, (blue, green, red) =>
        {
            sum += (blue * blue) + (green * green) + (red * red);
            count += 3;
        });
        return sum / count;
    }

    private static (double Brightness, double Channel) LargestSpotErrors(byte[] expected, byte[] actual, int width, int height, int size)
    {
        double brightness = 0, channel = 0;
        ForEachSpot(expected, actual, width, height, size, (blue, green, red) =>
        {
            brightness = Math.Max(brightness, Math.Abs((0.114 * blue) + (0.587 * green) + (0.299 * red)));
            channel = Math.Max(channel, Math.Max(Math.Abs(blue), Math.Max(Math.Abs(green), Math.Abs(red))));
        });
        return (brightness, channel);
    }

    /// <summary>Gives how far the mean of every spot is off, in blue, green and red.</summary>
    private static void ForEachSpot(byte[] expected, byte[] actual, int width, int height, int size, Action<double, double, double> off)
    {
        double[] mean = new double[3];
        for (int top = 0; top + size <= height; top += size)
        {
            for (int left = 0; left + size <= width; left += size)
            {
                for (int channel = 0; channel < 3; channel++)
                {
                    int sum = 0;
                    for (int y = top; y < top + size; y++)
                    {
                        for (int x = left; x < left + size; x++)
                        {
                            int offset = (((y * width) + x) * 4) + channel;
                            sum += expected[offset] - actual[offset];
                        }
                    }

                    mean[channel] = sum / (double)(size * size);
                }

                off(mean[0], mean[1], mean[2]);
            }
        }
    }

    private static double Psnr(double meanSquaredError) =>
        meanSquaredError <= 0 ? double.PositiveInfinity : 10 * Math.Log10(255.0 * 255.0 / meanSquaredError);
}
