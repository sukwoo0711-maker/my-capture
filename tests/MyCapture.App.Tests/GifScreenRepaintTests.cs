using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Recording;
using MyCapture.Core.Recording;
using MyCapture.Platform.Recording;
using Xunit;
using Xunit.Abstractions;
using static MyCapture.App.Tests.GifScreenQuantizerTests;

namespace MyCapture.App.Tests;

/// <summary>
/// What a GIF of a recording repaints from one image to the next: everything that changed on
/// the screen, so that nothing of the old picture stays, and not the noise of the recording, so
/// that still areas stand still.
/// </summary>
public sealed class GifScreenRepaintTests(ITestOutputHelper output)
{
    /// <summary>The vectors and the row bands give what the rule says for one pixel after another.</summary>
    [Theory]
    [InlineData(131, 97)]
    [InlineData(64, 48)]
    [InlineData(65, 33)]
    [InlineData(33, 9)]
    [InlineData(7, 5)]
    [InlineData(1, 40)]
    [InlineData(40, 1)]
    [InlineData(2, 2)]
    public void Choose_FollowsTheRulePixelByPixel(int width, int height)
    {
        var random = new Random((width * 1000) + height);
        var repaint = new GifScreenRepaint(width, height);
        var rule = new PlainRule(width, height);
        byte[] picture = Scene(width, height, seed: width);
        byte[] source = Record(picture, width, height, random);
        GifIndexedImage image = AnyColours(source, width, height, random);
        uint[] shown = image.Indices.Select(index => image.Palette[index]).ToArray();
        repaint.Reset(source, width * 4);
        rule.Reset(source);

        int repainted = 0;
        var calmExcesses = new SortedSet<int>();
        for (int frame = 0; frame < 24; frame++)
        {
            Change(picture, width, height, random);
            source = Record(picture, width, height, random);
            image = AnyColours(source, width, height, random);

            GifPixelRect bounds = repaint.Choose(shown, image, source, width * 4);
            bool[] kept = rule.Choose(shown, image, source);

            Assert.True(kept.AsSpan().SequenceEqual(repaint.Kept), $"Frame {frame} keeps other pixels than the rule.");
            Assert.Equal(Around(kept, width, height), bounds);
            rule.AssertPromise(kept);
            _ = calmExcesses.Add(image.ManyColours ? rule.CalmExcess : 0);
            for (int pixel = 0; pixel < kept.Length; pixel++)
            {
                if (!kept[pixel])
                {
                    shown[pixel] = image.Palette[image.Indices[pixel]];
                    repainted++;
                }
            }
        }

        double share = repainted / (24.0 * width * height);
        output.WriteLine($"{width}x{height}: {share:P1} of the pixels repainted per frame, photos keep {string.Join(", ", calmExcesses)}");
        Assert.InRange(share, 0.001, 0.95);
        if (width * height > 4)
        {
            Assert.True(calmExcesses.Contains(8) && calmExcesses.Contains(12), "No photo was far off its source, or every one.");
        }
    }

    /// <summary>
    /// A recorded page that does not change is painted once: nothing of its flat areas again,
    /// and hardly a pixel of its letters, though every pixel differs from frame to frame.
    /// </summary>
    [Fact]
    public void NoiseOfARecording_IsNotRepainted()
    {
        const int width = 320, height = 180, frames = 30;
        var random = new Random(4);
        byte[] page = Page(width, height);
        var screen = new Screen(width, height);
        _ = screen.Show(Record(page, width, height, random));
        int repainted = 0;
        for (int frame = 0; frame < frames; frame++)
        {
            _ = screen.Show(Record(page, width, height, random));
            ForEach(width, height, (x, y) =>
            {
                if (!screen.IsKept(x, y))
                {
                    Assert.False(IsFlat(page, width, height, x, y), $"Frame {frame} repaints the flat page at {x},{y}.");
                    repainted++;
                }
            });
        }

        double share = repainted / (double)(frames * width * height);
        output.WriteLine($"{share:P4} of the pixels repainted per frame");
        Assert.True(share < 0.01, $"{share:P3} of the pixels are repainted per frame.");
    }

    /// <summary>
    /// A row under the pointer turns six levels darker, less than the noise of a letter, a button
    /// on the bare page three levels, and both turn back again. Each time all of them follow, up
    /// to the corners and between the lines of text.
    /// </summary>
    [Fact]
    public void FaintShade_IsRepaintedWholeAndLeavesNoTrace()
    {
        const int width = 320, height = 180;
        var random = new Random(6);
        byte[] page = Page(width, height), hovered = (byte[])page.Clone();
        ForEach(200, 24, (x, y) => Put(hovered, width, 60 + x, 100 + y, Shade(Get(page, width, 60 + x, 100 + y), -6)));
        ForEach(50, 24, (x, y) => Put(hovered, width, 262 + x, 40 + y, Shade(Get(page, width, 262 + x, 40 + y), -3)));
        var screen = new Screen(width, height);
        _ = screen.Show(Record(page, width, height, random));
        foreach (byte[] picture in new[] { hovered, hovered, page, hovered, page, page })
        {
            byte[] source = Record(picture, width, height, random);
            _ = screen.Show(source);
            screen.AssertNothingStays(source, 2, (x, y) => IsFlat(page, width, height, x, y));
        }
    }

    /// <summary>
    /// Beside a photo an image has few entries to spare, and changed pixels may stay when that
    /// hardly shows. A button on the bare page that turns a few levels darker still follows and
    /// leaves no trace, also where the recording splits its one colour into three.
    /// </summary>
    [Theory]
    [InlineData(-4, false)]
    [InlineData(-9, false)]
    [InlineData(-6, true)]
    public void FaintShadeBesideAPhoto_IsRepaintedToo(int levels, bool drifts)
    {
        const int width = 480, height = 240;
        const uint paper = 0xFFF5F3F0;
        var random = new Random(12);
        byte[] page = Photo(width, height, seed: 12);
        ForEach(width / 2, height, (x, y) => Put(page, width, x, y, paper));
        byte[] hovered = (byte[])page.Clone();
        ForEach(72, 24, (x, y) => Put(hovered, width, 40 + x, 64 + y, Shade(paper, levels)));
        var screen = new Screen(width, height);
        foreach (byte[] picture in new[] { page, hovered, hovered, page, hovered, page })
        {
            byte[] source = Record(picture, width, height, random);
            if (!drifts)
            {
                ForEach(width / 2, height, (x, y) => Put(source, width, x, y, Get(picture, width, x, y)));
            }

            GifIndexedImage image = GifScreenQuantizer.Quantize(source, width * 4, width, height)!;
            Assert.True(image.ManyColours, "The photo has too few colours for this test.");
            _ = screen.Show(source, image);
            screen.AssertNothingStays(source, 2, (x, y) => x < (width / 2) - 2 && IsFlat(picture, width, height, x, y));
        }
    }

    /// <summary>A one-pixel line slides down a page: no piece of it stays behind and none is missing.</summary>
    [Fact]
    public void ThinLine_MovesWithoutLeavingPieces()
    {
        const int width = 320, height = 120;
        var random = new Random(8);
        var screen = new Screen(width, height);
        for (int frame = 0; frame < 40; frame++)
        {
            byte[] source = Record(Picture(width, height, (x, y) => y == 20 + frame && x > 30 ? 0xFFE9E7E4 : 0xFFF5F3F0), width, height, random);
            _ = screen.Show(source);
            screen.AssertNothingStays(source, 4, (_, _) => true);
        }
    }

    /// <summary>A pointer crosses text, a soft gradient and a flat page; where it was, the page is as before.</summary>
    [Fact]
    public void Pointer_LeavesNothingBehind()
    {
        const int width = 320, height = 180;
        var random = new Random(10);
        byte[] page = Page(width, height);
        var screen = new Screen(width, height);
        for (int frame = 0; frame < 40; frame++)
        {
            byte[] picture = (byte[])page.Clone();
            int left = 10 + (frame * 7), top = 8 + (frame * 4);
            for (int y = 0; y < 18; y++)
            {
                for (int x = 0; x <= y * 2 / 3; x++)
                {
                    if (left + x < width && top + y < height)
                    {
                        Put(picture, width, left + x, top + y, x == 0 || x == y * 2 / 3 || y == 17 ? 0xFF000000 : 0xFFFFFFFF);
                    }
                }
            }

            byte[] source = Record(picture, width, height, random);
            _ = screen.Show(source);

            // The noise of the place: 2 levels where it is flat, at most 24 beside a letter.
            screen.AssertNothingStays(source, 2, (x, y) => IsFlat(picture, width, height, x, y));
            screen.AssertNothingStays(source, GifScreenRepaint.LargestNoise, (_, _) => true);
        }
    }

    /// <summary>One pixel that jumps a little by itself is noise. A dot that clearly appears is painted.</summary>
    [Fact]
    public void LonePixel_IsPaintedWhenItClearlyChanged()
    {
        const int width = 64, height = 48;
        var spot = new GifPixelRect(20, 20, 1, 1);
        byte[] page = Picture(width, height, (x, _) => x < 32 ? 0xFFF0F0F0 : 0xFF203040);
        byte[] faint = (byte[])page.Clone(), clear = (byte[])page.Clone();
        Put(faint, width, 20, 20, 0xFFE9E9E9);
        Put(clear, width, 20, 20, 0xFF808080);
        var screen = new Screen(width, height);
        _ = screen.Show(page);

        Assert.True(screen.Show(faint).IsEmpty);
        Assert.True(screen.Show(page).IsEmpty);
        Assert.Equal(spot, screen.Show(clear));
        Assert.Equal(spot, screen.Show(page));
        screen.AssertNothingStays(page, 0, (_, _) => true);
    }

    /// <summary>
    /// A picture full of colours gave a flat area a colour that is a few levels off. The area
    /// does not change, but the next image that has its exact colour puts it right, full of
    /// colours or not. An average that is as close by chance does not.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ColourThatWasOnlyNear_IsPutRightOnceAnImageHasIt(bool manyColours)
    {
        const int width = 64, height = 48;
        byte[] page = Picture(width, height, (x, _) => x < 32 ? 0xFFF0F0F0 : 0xFF203040);
        byte[] indices = Enumerable.Range(0, width * height).Select(pixel => (byte)(pixel % width < 32 ? 0 : 1)).ToArray();
        var screen = new Screen(width, height);
        _ = screen.Show(page, Image(0xFFEAEAEA, manyColours: true, flatColours: 0));

        Assert.True(screen.Show(page, Image(0xFFEBEBEB, manyColours: true, flatColours: 0)).IsEmpty);
        Assert.True(screen.Show(page, Image(0xFFF0F0F0, manyColours: true, flatColours: 0)).IsEmpty);
        Assert.Equal(new GifPixelRect(0, 0, 32, height), screen.Show(page, Image(0xFFF0F0F0, manyColours, flatColours: 2)));
        screen.AssertNothingStays(page, 0, (_, _) => true);

        GifIndexedImage Image(uint left, bool manyColours, int flatColours) => new([left, 0xFF203040], indices, manyColours, flatColours);
    }

    /// <summary>
    /// A real recording of a still page with a moving pointer, and of a scrolling one, against
    /// the platform encoder that 7.0.0 used: a smaller file, closer to the source, and what
    /// stands still in the source stands still in the GIF.
    /// </summary>
    [Theory]
    [InlineData((int)GifPreviewFixtureClips.Kind.StillPage)]
    [InlineData((int)GifPreviewFixtureClips.Kind.DocumentScroll)]
    public void RecordedPage_IsSmallerCloserAndStillerThanWithThePlatformEncoder(int clip) => BenchmarkSta.Run(() =>
    {
        const int width = 640, height = 360;
        string root = OwnedTestDirectory.Create("mycapture-gif-screen-");
        try
        {
            RecordingResult recording = GifPreviewFixtureClips.Encode(
                Path.Combine(root, "source.mp4"), (GifPreviewFixtureClips.Kind)clip, width, height, 10, 2_400);
            VideoEditDocument document = VideoEditDocument.CreateFor(width, height, recording.DurationMs);
            (long platformBytes, double platformDb, double platformFlicker) = Measure(GifImageEncoder.Wic);
            (long bytes, double db, double flicker) = Measure(GifImageEncoder.Screen);
            output.WriteLine($"{(GifPreviewFixtureClips.Kind)clip}: {bytes:N0} B, {db:0.0} dB, {flicker:P3} flicker (platform {platformBytes:N0} B, {platformDb:0.0} dB, {platformFlicker:P3})");
            Assert.True(bytes < platformBytes, $"{bytes:N0} B against {platformBytes:N0} B with the platform encoder.");
            Assert.True(db > platformDb + 3, $"{db:0.0} dB against {platformDb:0.0} dB with the platform encoder.");
            Assert.True(flicker <= platformFlicker, $"{flicker:P3} of the still pixels flicker against {platformFlicker:P3} with the platform encoder.");

            (long Bytes, double Db, double Flicker) Measure(GifImageEncoder encoder)
            {
                string path = Path.Combine(root, $"{encoder}.gif");
                int frames = AnimatedGifExporter.ExportCore(
                    recording, document, path, null, default, 1.0, GifExportQuality.Standard, null,
                    new GifEngineOptions { Encoder = encoder }, NullLogger.Instance, out _);
                var player = new GifSizeReductionEvidenceTests.GifPlayer(path);
                using var reader = new MediaFoundationVideoFrameReader(recording.OutputPath);
                byte[]? sourceBefore = null, shownBefore = null;
                double squared = 0;
                long still = 0, flickers = 0;
                for (int frame = 0; frame < frames; frame++)
                {
                    byte[] source = reader.ReadFrameAt(frame * 100.0).Pixels;
                    byte[] shown = (byte[])player.At(frame * 10, out _).Clone();
                    for (int offset = 0; offset < shown.Length; offset += 4)
                    {
                        uint was = BitConverter.ToUInt32(source, offset), now = BitConverter.ToUInt32(shown, offset);
                        for (int channel = 0; channel < 3; channel++)
                        {
                            double off = source[offset + channel] - shown[offset + channel];
                            squared += off * off;
                        }

                        if (sourceBefore is not null && Off(BitConverter.ToUInt32(sourceBefore, offset), was) <= 2)
                        {
                            still++;
                            flickers += Off(BitConverter.ToUInt32(shownBefore!, offset), now) > 8 ? 1 : 0;
                        }
                    }

                    sourceBefore = (byte[])source.Clone();
                    shownBefore = shown;
                }

                double mean = squared / (frames * (double)width * height * 3);
                return (new FileInfo(path).Length, 10 * Math.Log10(255.0 * 255.0 / mean), flickers / (double)still);
            }
        }
        finally
        {
            OwnedTestDirectory.Delete(root);
        }
    });

    /// <summary>
    /// Strong colours all over a picture that moves as a whole are the most that can be asked of
    /// 255 colours: the image is far off every pixel, and every pixel changes. The file is at
    /// most a twentieth larger than with the platform encoder, and closer to the source.
    /// </summary>
    [Fact]
    public void StrongColoursThatAllMove_TakeAboutAsMuchAsWithThePlatformEncoder() => BenchmarkSta.Run(() =>
    {
        const int width = 640, height = 360, frames = 16;
        byte[][] pictures = Enumerable.Range(0, frames).Select(frame => Picture(width, height, (x, y) =>
        {
            double across = (x + (frame * 3)) / (double)width, down = y / (double)height;
            uint Wave(double angle) => (uint)(128 + (127 * Math.Sin(angle)));
            return 0xFF000000 | (Wave((across * 6) + (down * 5) + (Math.PI / 2)) << 16) | (Wave((across * 4) - (down * 7) + 1) << 8) | Wave((across * 9) + (down * 3));
        })).ToArray();
        string root = OwnedTestDirectory.Create("mycapture-gif-screen-");
        try
        {
            (long platformBytes, double platformDb) = Measure(GifImageEncoder.Wic);
            (long bytes, double db) = Measure(GifImageEncoder.Screen);
            output.WriteLine($"{bytes:N0} B, {db:0.0} dB (platform {platformBytes:N0} B, {platformDb:0.0} dB)");
            Assert.True(bytes <= platformBytes * 1.05, $"{bytes:N0} B against {platformBytes:N0} B with the platform encoder.");
            Assert.True(db > platformDb, $"{db:0.0} dB against {platformDb:0.0} dB with the platform encoder.");

            (long Bytes, double Db) Measure(GifImageEncoder encoder)
            {
                string path = Path.Combine(root, $"{encoder}.gif");
                using (FileStream file = File.Create(path))
                using (var writer = new AnimatedGifWriter(file, width, height, 10, encoder: encoder))
                {
                    foreach (byte[] picture in pictures)
                    {
                        _ = writer.AddFrame(picture, width * 4, 10);
                    }

                    writer.Complete();
                }

                var player = new GifSizeReductionEvidenceTests.GifPlayer(path);
                double squared = 0;
                for (int frame = 0; frame < frames; frame++)
                {
                    byte[] shown = player.At(frame * 10, out _);
                    for (int offset = 0; offset < shown.Length; offset++)
                    {
                        double off = offset % 4 == 3 ? 0 : pictures[frame][offset] - shown[offset];
                        squared += off * off;
                    }
                }

                return (new FileInfo(path).Length, 10 * Math.Log10(255.0 * 255.0 / (squared / (frames * (double)width * height * 3))));
            }
        }
        finally
        {
            OwnedTestDirectory.Delete(root);
        }
    });

    /// <summary>
    /// A page as a program shows it: flat, with a bar, letters with soft sides and a soft gradient.
    /// Even recorded it has few enough colours that every image has them all.
    /// </summary>
    private static byte[] Page(int width, int height)
    {
        var random = new Random(2);
        byte[] pixels = Picture(width, height, (x, y) =>
            y < 16 ? 0xFF2B5797
            : y > height - 40 && x < width / 2 ? Mix(0xFFF5F3F0, 0xFFE6EBF0, x / (width / 2.0))
            : 0xFFF5F3F0);
        for (int line = 28; line < height - 52; line += 14)
        {
            for (int x = 12; x < width - 80; x += 3 + random.Next(4))
            {
                double soft = random.Next(1, 4) / 4.0;
                for (int y = line; y < line + 8; y++)
                {
                    Put(pixels, width, x, y, Mix(0xFFF5F3F0, 0xFF26282C, soft));
                    Put(pixels, width, x + 1, y, 0xFF26282C);
                    Put(pixels, width, x + 2, y, Mix(0xFFF5F3F0, 0xFF26282C, 1 - soft));
                }
            }
        }

        return pixels;
    }

    /// <summary>
    /// The picture as compressed video has it: blocks of 8x8 drift by a level, and the pixels of
    /// letters and texture are off by up to a sixth of how far they bend away from the ones beside
    /// them, as measured in recordings of this app.
    /// </summary>
    private static byte[] Record(byte[] picture, int width, int height, Random random)
    {
        byte[] recorded = new byte[picture.Length];
        int[] drift = Enumerable.Range(0, ((width / 8) + 1) * ((height / 8) + 1)).Select(_ => random.Next(-1, 2)).ToArray();
        ForEach(width, height, (x, y) =>
        {
            int reach = Math.Min(10, Bend(picture, width, height, x, y) / 6);
            Put(recorded, width, x, y, Shade(
                Get(picture, width, x, y),
                reach == 0 ? drift[(y / 8 * ((width / 8) + 1)) + (x / 8)] : random.Next(-reach, reach + 1)));
        });
        return recorded;
    }

    /// <summary>How far a pixel is from the mean of the two beside it, or above and below it.</summary>
    private static int Bend(byte[] picture, int width, int height, int x, int y)
    {
        uint At(int column, int row) => Get(picture, width, Math.Clamp(column, 0, width - 1), Math.Clamp(row, 0, height - 1));
        int most = 0;
        for (int shift = 0; shift < 24; shift += 8)
        {
            int Level(uint colour) => (int)((colour >> shift) & 255);
            int here = Level(At(x, y));
            most = Math.Max(most, Math.Abs(((Level(At(x - 1, y)) + Level(At(x + 1, y))) / 2) - here));
            most = Math.Max(most, Math.Abs(((Level(At(x, y - 1)) + Level(At(x, y + 1))) / 2) - here));
        }

        return most;
    }

    /// <summary>Whether nothing stands out within two pixels.</summary>
    private static bool IsFlat(byte[] picture, int width, int height, int x, int y)
    {
        uint colour = Get(picture, width, x, y);
        for (int row = Math.Max(y - 2, 0); row <= Math.Min(y + 2, height - 1); row++)
        {
            for (int column = Math.Max(x - 2, 0); column <= Math.Min(x + 2, width - 1); column++)
            {
                if (Off(colour, Get(picture, width, column, row)) > 1)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static uint Shade(uint colour, int levels)
    {
        uint shaded = 0xFF000000;
        for (int shift = 0; shift < 24; shift += 8)
        {
            shaded |= (uint)Math.Clamp((int)((colour >> shift) & 255) + levels, 0, 255) << shift;
        }

        return shaded;
    }

    /// <summary>Everything a screen can hold: flat fields, a gradient, texture and thin strokes.</summary>
    private static byte[] Scene(int width, int height, int seed)
    {
        var random = new Random(seed);
        uint[] fields = [0xFFF5F3F0, 0xFF1E1E1E, 0xFF2B5797, 0xFFE8ECF2];
        return Picture(width, height, (x, y) => (((x / 24) + (y / 16)) % 5) switch
        {
            0 => fields[(x / 24) % 4],
            1 => Mix(0xFF203050, 0xFFD0E0F0, ((x % 24) + (y % 16)) / 40.0),
            2 => Shade(0xFF6A7F52, random.Next(-30, 31)),
            3 => (x % 4) == 0 ? 0xFF303030 : fields[3],
            _ => fields[0],
        });
    }

    /// <summary>One change of the kinds a screen has: a faint or strong shade, a moved block, new texture, or none.</summary>
    private static void Change(byte[] picture, int width, int height, Random random)
    {
        int left = random.Next(width), top = random.Next(height);
        int right = Math.Min(width, left + 1 + random.Next(Math.Max(1, width / 2)));
        int bottom = Math.Min(height, top + 1 + random.Next(Math.Max(1, height / 2)));
        int kind = random.Next(6), levels = random.Next(2) == 0 ? random.Next(-8, 9) : random.Next(-90, 91);
        uint colour = 0xFF000000 | (uint)random.Next(1 << 24);
        byte[] before = (byte[])picture.Clone();
        for (int y = top; y < bottom; y++)
        {
            for (int x = left; x < right; x++)
            {
                uint now = Get(before, width, x, y);
                Put(picture, width, x, y, kind switch
                {
                    0 or 1 => Shade(now, levels),
                    2 => colour,
                    3 => Get(before, width, (x + 1) % width, (y + 1) % height),
                    4 => Shade(now, random.Next(-12, 13)),
                    _ => now,
                });
            }
        }
    }

    /// <summary>The image of the app itself, or one with few or slightly wrong colours that asks more of the rule.</summary>
    private static GifIndexedImage AnyColours(byte[] source, int width, int height, Random random)
    {
        int kind = random.Next(3);
        if (kind == 0)
        {
            return GifScreenQuantizer.Quantize(source, width * 4, width, height)!;
        }

        // A photo of strong colours is far off them: five colours have to do for everything then.
        bool manyColours = random.Next(2) == 0;
        uint[] palette = Enumerable.Range(0, manyColours && random.Next(2) == 0 ? 5 : 48)
            .Select(_ => Shade(Get(source, width, random.Next(width), random.Next(height)), random.Next(kind == 1 ? 1 : -4, kind == 1 ? 2 : 5) * (kind - 1)))
            .ToArray();
        byte[] indices = new byte[width * height];
        for (int pixel = 0; pixel < indices.Length; pixel++)
        {
            uint colour = BitConverter.ToUInt32(source, pixel * 4);
            int nearest = 0;
            for (int entry = 1; entry < palette.Length; entry++)
            {
                if (SquaredDistance(colour, palette[entry]) < SquaredDistance(colour, palette[nearest]))
                {
                    nearest = entry;
                }
            }

            indices[pixel] = (byte)nearest;
        }

        return new GifIndexedImage(palette, indices, manyColours, FlatColours: manyColours ? random.Next(palette.Length) : palette.Length);
    }

    private static int SquaredDistance(uint one, uint other)
    {
        int sum = 0;
        for (int shift = 0; shift < 24; shift += 8)
        {
            int off = (int)((one >> shift) & 255) - (int)((other >> shift) & 255);
            sum += off * off;
        }

        return sum;
    }

    private static GifPixelRect Around(bool[] kept, int width, int height)
    {
        int left = width, top = height, right = -1, bottom = -1;
        ForEach(width, height, (x, y) =>
        {
            if (!kept[(y * width) + x])
            {
                (left, top, right, bottom) = (Math.Min(left, x), Math.Min(top, y), Math.Max(right, x), Math.Max(bottom, y));
            }
        });
        return right < 0 ? default : new GifPixelRect(left, top, right - left + 1, bottom - top + 1);
    }

    /// <summary>What a viewer sees: the colours the images of a GIF have painted so far.</summary>
    private sealed class Screen(int width, int height)
    {
        private readonly GifScreenRepaint _repaint = new(width, height);
        private uint[]? _shown;

        internal GifPixelRect Show(byte[] source)
        {
            GifIndexedImage image = GifScreenQuantizer.Quantize(source, width * 4, width, height)!;
            Assert.Equal(source, Paint(image, width, height));
            return Show(source, image);
        }

        internal GifPixelRect Show(byte[] source, GifIndexedImage image)
        {
            if (_shown is null)
            {
                _shown = image.Indices.Select(index => image.Palette[index]).ToArray();
                _repaint.Reset(source, width * 4);
                return new GifPixelRect(0, 0, width, height);
            }

            GifPixelRect bounds = _repaint.Choose(_shown, image, source, width * 4);
            for (int pixel = 0; pixel < _shown.Length; pixel++)
            {
                if (!_repaint.Kept[pixel])
                {
                    _shown[pixel] = image.Palette[image.Indices[pixel]];
                }
            }

            return bounds;
        }

        internal bool IsKept(int x, int y) => _repaint.Kept[(y * width) + x];

        /// <summary>
        /// Fails where two pixels side by side, or one by more than 8 levels, are off the source by
        /// more than the noise: a lone pixel that is hardly off may be noise itself.
        /// </summary>
        internal void AssertNothingStays(byte[] source, int noise, Func<int, int, bool> where)
        {
            int ShownOff(int x, int y) => Off(Get(source, width, x, y), _shown![(y * width) + x]);
            ForEach(width, height, (x, y) =>
            {
                int off = where(x, y) ? ShownOff(x, y) : 0;
                if (off > noise)
                {
                    Assert.True(off <= noise + 8, $"The pixel at {x},{y} shows a colour {off} levels off the source.");
                    ForEach(3, 3, (column, row) =>
                    {
                        int besideX = x + column - 1, besideY = y + row - 1;
                        bool other = (besideX != x || besideY != y) && besideX >= 0 && besideY >= 0 && besideX < width && besideY < height;
                        Assert.False(
                            other && where(besideX, besideY) && ShownOff(besideX, besideY) > noise,
                            $"The pixels at {x},{y} and {besideX},{besideY} show an old colour, {off} levels off the source.");
                    });
                }
            });
        }
    }

    /// <summary>The rule <see cref="GifScreenRepaint"/> documents, written for one pixel after another.</summary>
    private sealed class PlainRule(int width, int height)
    {
        private readonly uint[] _judged = new uint[width * height];
        private readonly bool[] _closer = new bool[width * height];
        private readonly int[] _extra = new int[width * height];
        private readonly int[] _noise = new int[width * height];

        internal int CalmExcess { get; private set; }

        internal void Reset(byte[] source) => Buffer.BlockCopy(source, 0, _judged, 0, source.Length);

        internal bool[] Choose(uint[] shown, GifIndexedImage image, byte[] source)
        {
            int count = width * height;
            var now = new uint[count];
            Buffer.BlockCopy(source, 0, now, 0, source.Length);
            int[] bend = Bends(now), bendBefore = Bends(_judged), around = CalmestBlocks(bend);

            // The further off the colours of a photo are, the more of it may stay.
            int[] measured = Enumerable.Range(0, count).Where(pixel => pixel / width % 8 == 0).ToArray();
            int error = measured.Sum(pixel => Off(image.Palette[image.Indices[pixel]], now[pixel]));
            CalmExcess = Math.Clamp(error * 2 / (measured.Length * 3), 8, 12);
            var changed = new bool[count];
            var doubtful = new bool[count];
            var slight = new bool[count];
            var flatChange = new bool[count];
            var settled = new bool[count];
            var far = new bool[count];
            var hidden = new bool[count];
            for (int pixel = 0; pixel < count; pixel++)
            {
                uint fresh = image.Palette[image.Indices[pixel]];
                int freshOff = Off(fresh, now[pixel]), moved = Off(now[pixel], _judged[pixel]);
                bool closer = _closer[pixel] = SquaredDistance(shown[pixel], now[pixel]) <= SquaredDistance(fresh, now[pixel]);
                int extra = _extra[pixel] = Off(shown[pixel], now[pixel]) - freshOff;
                int noise = _noise[pixel] = Math.Min(24, 2 + Math.Max(Math.Min(bend[pixel], bendBefore[pixel]) / 2, 3 * around[pixel]));
                bool common = MovedTogether(now, pixel % width, pixel / width);
                bool together = common && bend[pixel] <= 1 && moved > 1;
                bool left = moved > noise, wrong = extra > noise;
                bool near = freshOff <= 1, exact = near && image.Indices[pixel] < image.FlatColours;
                if (closer || extra <= (together ? 1 : 2))
                {
                    settled[pixel] = left || together;
                    continue;
                }

                changed[pixel] = together || (wrong && (left || exact));
                flatChange[pixel] = changed[pixel] && bend[pixel] <= 1;
                slight[pixel] = left && extra <= noise + 8;
                doubtful[pixel] = !changed[pixel] && (exact || moved > 2);
                far[pixel] = wrong && extra > 16;

                // A changed pixel of a photo stays all the same where that hardly shows.
                bool calm = around[pixel] <= 1, joined = common && bend[pixel] <= 4;
                hidden[pixel] = image.ManyColours && extra <= (calm || joined ? CalmExcess : 16) && !(calm && (exact || (near && together)));
            }

            // A slight change without a changed neighbour is only doubtful.
            int[] lone = Enumerable.Range(0, count)
                .Where(pixel => changed[pixel] && slight[pixel] && !Any(changed, pixel, 1, includeItself: false))
                .ToArray();
            foreach (int pixel in lone)
            {
                changed[pixel] = flatChange[pixel] = false;
                doubtful[pixel] = true;
            }

            // The doubtful pixels within two of a changed flat one change with it.
            int[] along = Enumerable.Range(0, count).Where(pixel => doubtful[pixel] && Any(flatChange, pixel, 2, includeItself: true)).ToArray();
            foreach (int pixel in along)
            {
                changed[pixel] = true;
            }

            var kept = new bool[count];
            for (int pixel = 0; pixel < count; pixel++)
            {
                kept[pixel] = !far[pixel] && (!changed[pixel] || hidden[pixel]);
                if (!kept[pixel] || settled[pixel])
                {
                    _judged[pixel] = now[pixel];
                }
            }

            return kept;
        }

        /// <summary>
        /// What a viewer may rely on: a kept pixel is as close to the source as the image's, or
        /// further off by no more than the noise of its place or by 16 levels.
        /// </summary>
        internal void AssertPromise(bool[] kept)
        {
            for (int pixel = 0; pixel < kept.Length; pixel++)
            {
                if (kept[pixel] && !_closer[pixel])
                {
                    int most = Math.Max(_noise[pixel], GifBoundedCanvas.MaximumExtraDeviation);
                    Assert.True(_extra[pixel] <= most, $"A kept pixel is {_extra[pixel]} levels further off, where {most} are allowed.");
                }
            }
        }

        private int[] Bends(uint[] colours)
        {
            var bends = new int[colours.Length];
            ForEach(width, height, (x, y) =>
            {
                uint At(int column, int row) => colours[(Math.Clamp(row, 0, height - 1) * width) + Math.Clamp(column, 0, width - 1)];
                int most = 0;
                for (int shift = 0; shift < 24; shift += 8)
                {
                    int Level(uint colour) => (int)((colour >> shift) & 255);
                    int here = Level(At(x, y));
                    most = Math.Max(most, Math.Abs(((Level(At(x - 1, y)) + Level(At(x + 1, y))) / 2) - here));
                    most = Math.Max(most, Math.Abs(((Level(At(x, y - 1)) + Level(At(x, y + 1))) / 2) - here));
                }

                bends[(y * width) + x] = most;
            });
            return bends;
        }

        /// <summary>For every pixel the least mean bend of its 4x4 block and the four blocks beside it.</summary>
        private int[] CalmestBlocks(int[] bends)
        {
            int columns = (width + 3) / 4, rows = (height + 3) / 4;
            var sums = new int[columns * rows];
            var counts = new int[columns * rows];
            ForEach(width, height, (x, y) =>
            {
                sums[(y / 4 * columns) + (x / 4)] += bends[(y * width) + x];
                counts[(y / 4 * columns) + (x / 4)]++;
            });
            var calmest = new int[bends.Length];
            ForEach(width, height, (x, y) =>
            {
                int Mean(int column, int row) => column < 0 || row < 0 || column >= columns || row >= rows
                    ? int.MaxValue
                    : sums[(row * columns) + column] / counts[(row * columns) + column];
                int at = x / 4, on = y / 4;
                calmest[(y * width) + x] = Math.Min(Mean(at, on), Math.Min(Math.Min(Mean(at - 1, on), Mean(at + 1, on)), Math.Min(Mean(at, on - 1), Mean(at, on + 1))));
            });
            return calmest;
        }

        /// <summary>Whether the nine pixels around one have moved by more than three levels each, the same way.</summary>
        private bool MovedTogether(uint[] now, int x, int y)
        {
            for (int shift = 0; shift < 24; shift += 8)
            {
                int sum = 0;
                for (int row = y - 1; row <= y + 1; row++)
                {
                    for (int column = x - 1; column <= x + 1; column++)
                    {
                        int pixel = (Math.Clamp(row, 0, height - 1) * width) + Math.Clamp(column, 0, width - 1);
                        sum += (int)((now[pixel] >> shift) & 255) - (int)((_judged[pixel] >> shift) & 255);
                    }
                }

                if (Math.Abs(sum) > 27)
                {
                    return true;
                }
            }

            return false;
        }

        private bool Any(bool[] states, int pixel, int reach, bool includeItself)
        {
            int x = pixel % width, y = pixel / width;
            for (int row = Math.Max(y - reach, 0); row <= Math.Min(y + reach, height - 1); row++)
            {
                for (int column = Math.Max(x - reach, 0); column <= Math.Min(x + reach, width - 1); column++)
                {
                    if (states[(row * width) + column] && (includeItself || row != y || column != x))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }
}
