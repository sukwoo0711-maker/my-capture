using System.Reflection;
using MyCapture.Core.Capture;
using Xunit;
using Xunit.Sdk;

namespace MyCapture.Core.Tests;

public sealed class ScrollStitcherFooterTests
{
    private const int Width = 240;
    private const int Height = 400;
    private const int Stride = Width * ScrollFrame.BytesPerPixel;
    private const int Footer = 24;
    private static readonly byte[] Page = MakePage();

    [Theory]
    [InlineData(0, 0, 120)]
    [InlineData(40, 0, 120)]
    [InlineData(0, 8, 120)]
    [InlineData(0, Footer, 120)]
    [InlineData(40, Footer, 120)]
    [InlineData(40, Footer, 1)]
    [InlineData(0, 141, 60)]
    [InlineData(40, 140, 212)] // Only eight rows of the page are in both viewports.
    public void FixedBands_AppearOnceAcrossFourViewports(int header, int footer, int shift)
    {
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        ScrollFrame seed = Frame(0, header, footer);
        stitcher.Append(seed);
        Assert.Equal(ScrollAppendKind.NoNewContent, stitcher.Append(seed).Kind);
        for (int i = 1; i <= 3; i++)
        {
            ScrollFrame next = Frame(i * shift, header, footer);
            AssertMoved(shift, stitcher.Append(next));
            Assert.Equal(ScrollAppendKind.NoNewContent, stitcher.Append(next).Kind);
            Assert.Equal(Height + i * shift, stitcher.Height);
            Assert.True(stitcher.GetImagePixels().SequenceEqual(Frame(0, header, footer, stitcher.Height).Pixels));
        }
    }

    [Fact]
    public void BodyMatchingTopOfFixedBar_IsDisambiguatedOnNextMove()
    {
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Frame(0));
        ScrollFrame moved = Frame(60);
        ScrollFrame last = Frame(120);
        const int top = Height - Footer;
        moved.Pixels.AsSpan((top - 60) * Stride, 10 * Stride).Fill(90);
        last.Pixels.AsSpan((top - 120) * Stride, 10 * Stride).Fill(90);
        Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(moved).Kind);
        Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(last).Kind);
        byte[] expected = Frame(0, height: Height + 120).Pixels;
        expected.AsSpan(top * Stride, 10 * Stride).Fill(90);
        Assert.True(stitcher.GetImagePixels().SequenceEqual(expected));
    }

    [Fact]
    public void BlankRowsAboveFooter_StayInBodyWhenTheyAlsoMatchTheShift()
    {
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        ScrollFrame seed = Frame(0);
        ScrollFrame moved = Frame(60);
        const int end = Height - Footer;
        seed.Pixels.AsSpan((end - 10) * Stride, 10 * Stride).Clear();
        moved.Pixels.AsSpan((end - 70) * Stride, 10 * Stride).Clear();
        moved.Pixels.AsSpan((end - 10) * Stride, 10 * Stride).Clear();
        stitcher.Append(seed);
        AssertMoved(60, stitcher.Append(moved));

        // The same ten rows have moved away from the footer on the next scroll.
        ScrollFrame last = Frame(120);
        last.Pixels.AsSpan((end - 130) * Stride, 10 * Stride).Clear();
        last.Pixels.AsSpan((end - 70) * Stride, 10 * Stride).Clear();
        Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(last).Kind);
        byte[] expected = Frame(0, height: Height + 120).Pixels;
        expected.AsSpan((end - 10) * Stride, 10 * Stride).Clear();
        expected.AsSpan((end + 50) * Stride, 10 * Stride).Clear();
        Assert.True(stitcher.GetImagePixels().SequenceEqual(expected));
    }

    [Theory]
    [InlineData("unrelated")]
    [InlineData("too little overlap")]
    [InlineData("limit")]
    public void UnverifiedTransition_KeepsEveryPreviouslyAcceptedPixel(string reason)
    {
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default with { MaxOutputHeight = 500 });
        stitcher.Append(Frame(0, footer: 0));
        Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(Frame(60, footer: 0)).Kind);
        ScrollFrame snapshot = stitcher.ToImage();
        ScrollFrame next = Frame(reason switch
        {
            "unrelated" => 1000,
            "too little overlap" => 60 + Height - 7,
            _ => 101,
        }, footer: 0);
        Assert.Equal(reason == "limit" ? ScrollAppendKind.LimitReached : ScrollAppendKind.NoOverlap,
            stitcher.Append(next).Kind);
        Assert.Equal(snapshot.Height, stitcher.Height);
        Assert.True(stitcher.GetImagePixels().SequenceEqual(snapshot.Pixels));
    }

    [Theory]
    [InlineData("bar changed", Height - 5)]
    [InlineData("a row changed", 150)]
    [InlineData("a row moved sideways", 150)]
    [InlineData("a row changed", 50)]
    [InlineData("a row moved sideways", 50)]
    public void OneRowThatLooksDifferent_DoesNotStopTheCapture(string reason, int row)
    {
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Frame(0));
        ScrollFrame next = Frame(100);
        if (reason == "bar changed") Row(next, row).Clear();
        if (reason == "a row changed") Row(next, row - 1).CopyTo(Row(next, row));
        if (reason == "a row moved sideways") Row(next, row)[4..].CopyTo(Row(next, row));
        AssertMoved(100, stitcher.Append(next));
        ScrollFrame expected = Frame(0, height: Height + 100);
        // Close to the top it may as well be the end of a bar, below which the page has moved. There the page
        // was in view before.
        if (row > Height / 6) Row(next, row).CopyTo(Row(expected, 100 + row));
        Assert.True(stitcher.GetImagePixels().SequenceEqual(expected.Pixels));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(Footer)]
    public void RepeatedTableRows_WithSeveralValidShifts_DoNotGuess(int footer)
    {
        ScrollFrame Table(int top)
        {
            ScrollFrame frame = Frame(top, footer: footer);
            for (int y = 0; y < Height - footer; y++)
                Page.AsSpan((top + y) % 18 * Stride, Stride).CopyTo(Row(frame, y));
            return frame;
        }

        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        ScrollFrame seed = Table(0);
        stitcher.Append(seed);
        Assert.Equal(ScrollAppendKind.NoOverlap, stitcher.Append(Table(47)).Kind);
        Assert.True(stitcher.GetImagePixels().SequenceEqual(seed.Pixels));
    }

    [Theory]
    [CombinatorialPages]
    public void PagesWithEmptyCellsShortLinesOrRepeatedMessages_KeepJoining(string kind, int header, int footer, int shift)
    {
        byte[] page = PaintLines(kind);
        ScrollFrame View(int top, int height)
        {
            ScrollFrame frame = Frame(0, header, footer, height);
            page.AsSpan(top * Stride, (height - header - footer) * Stride).CopyTo(frame.Pixels.AsSpan(header * Stride));
            return frame;
        }

        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(View(0, Height));
        for (int i = 1; i <= 5; i++)
        {
            // The first step tells how far the wheel takes the page.
            int expected = i == 1 ? 0 : shift;
            Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(View(i * shift, Height), expected, null, default).Kind);
            Assert.True(stitcher.GetImagePixels().SequenceEqual(View(0, Height + i * shift).Pixels), $"{kind} {i}");
        }
    }

    [Fact]
    public void IdenticalCardsTallerThanTheStep_StopInsteadOfDroppingContent()
    {
        ScrollFrame Cards(int top)
        {
            ScrollFrame frame = Frame(0, footer: 0);
            for (int y = 0; y < Height; y++) Page.AsSpan((top + y) % 90 * Stride, Stride).CopyTo(Row(frame, y));
            return frame;
        }

        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Cards(0));
        Assert.Equal(ScrollAppendKind.NoOverlap, stitcher.Append(Cards(120)).Kind);
        Assert.True(stitcher.GetImagePixels().SequenceEqual(Cards(0).Pixels));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(80)]
    public void BlankPrefix_DoesNotInvalidateLongerDistinctiveOverlap(int blankRows)
    {
        ScrollFrame seed = Frame(0);
        ScrollFrame moved = Frame(60);
        const int end = Height - Footer;
        seed.Pixels.AsSpan(60 * Stride, blankRows * Stride).Clear();
        seed.Pixels.AsSpan((end - blankRows) * Stride, blankRows * Stride).Clear();
        seed.Pixels.AsSpan(60 * Stride, (end - 60) * Stride).CopyTo(moved.Pixels);
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(seed);
        AssertMoved(60, stitcher.Append(moved));
        Assert.True(stitcher.GetImagePixels()[..(end * Stride)].SequenceEqual(seed.Pixels.AsSpan(0, end * Stride)));
        Assert.True(stitcher.GetImagePixels()[(end * Stride)..].SequenceEqual(moved.Pixels.AsSpan((end - 60) * Stride)));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(86)]
    public void BlankRowsAlone_CannotProveMovementAboveAnUnchangedBottomMargin(int blankRows)
    {
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        ScrollFrame first = Frame(0);
        ScrollFrame next = Frame(1000);
        first.Pixels.AsSpan((Height - Footer - blankRows) * Stride, blankRows * Stride).Clear();
        next.Pixels.AsSpan(0, blankRows * Stride).Clear();
        stitcher.Append(first);
        Assert.Equal(ScrollAppendKind.NoOverlap, stitcher.Append(next).Kind);
        Assert.True(stitcher.GetImagePixels().SequenceEqual(first.Pixels));
    }

    private static void AssertMoved(int shift, ScrollAppendResult result) =>
        Assert.Equal((ScrollAppendKind.Appended, Height - shift, shift), (result.Kind, result.OverlapRows, result.AppendedRows));

    private static Span<byte> Row(ScrollFrame frame, int y) => frame.Pixels.AsSpan(y * Stride, Stride);

    private static ScrollFrame Frame(int top, int header = 0, int footer = Footer, int height = Height)
    {
        byte[] pixels = Page.AsSpan(top * Stride, height * Stride).ToArray();
        pixels.AsSpan(0, header * Stride).Fill(40);
        pixels.AsSpan((height - footer) * Stride).Fill(90);
        return new ScrollFrame(Width, height, pixels);
    }

    // Twenty rows for each line, drawn from its text so that equal lines look the same.
    private static byte[] PaintLines(string kind)
    {
        var random = new Random(11);
        string[] shortLines = ["{", "  x = 1;", "", "}", "", "if (a)", "{", "", "return;", ""];
        string[] messages = ["Yes", "Checked", "Yes", "Thank you", "Yes", "The meeting is at three"];
        var pixels = new byte[3000 * Stride];
        pixels.AsSpan().Fill(255);
        for (int line = 0; line < 150; line++)
        {
            string text = kind switch
            {
                "sheet" => line % 24 < 8 ? $"{line * 13}" : "",
                "code" => line % 13 == 0 ? $"value{line}" : shortLines[random.Next(shortLines.Length)],
                _ => line % 7 == 0 ? $"log {line} attached" : messages[random.Next(messages.Length)],
            };
            if (kind == "sheet") pixels.AsSpan(line * 20 * Stride, Stride).Fill(200);
            if (text.Length == 0) continue;
            byte[] glyphs = new byte[10 * Math.Min(text.Length * 9, Width) * 4];
            new Random(text.Aggregate(17, (seed, c) => unchecked(seed * 31 + c))).NextBytes(glyphs);
            for (int row = 0; row < 10; row++)
                glyphs.AsSpan(row * glyphs.Length / 10, glyphs.Length / 10).CopyTo(pixels.AsSpan((line * 20 + 5 + row) * Stride));
        }

        return pixels;
    }

    private sealed class CombinatorialPagesAttribute : DataAttribute
    {
        public override IEnumerable<object[]> GetData(MethodInfo testMethod) =>
            from kind in new[] { "sheet", "code", "chat" }
            from bands in new[] { (0, 0), (40, 0), (0, Footer), (40, Footer) }
            from shift in new[] { 47, 100, 160 }
            select new object[] { kind, bands.Item1, bands.Item2, shift };
    }

    private static byte[] MakePage()
    {
        var pixels = new byte[3000 * Stride];
        new Random(7).NextBytes(pixels);
        return pixels;
    }
}
