using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.TextFormatting;
using MyCapture.App.Pinning;
using MyCapture.App.Themes;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>The lines of a prose pin, which its picture and its selectable text (F2) share.</summary>
public sealed class PlainTextLayoutTests
{
    private const string Korean = "고객이 결제를 마치면 주문 상태는 '결제 확인'으로 바뀌고, 재고가 부족하면 담당자에게 알림이 갑니다. "
        + "알림을 받은 담당자는 두 시간 안에 대체 상품을 제안하거나 환불을 진행해야 합니다.";
    private const string English = "When a window is activated the system sends a message to the window procedure, and the low-order word "
        + "shows whether the window is being activated or deactivated.";

    [Theory]
    [InlineData(Korean)]
    [InlineData(English)]
    [InlineData("주문 상태는 (결제 확인)으로, 담당자는 \"대체 상품\"을 제안하거나 10,000원까지 환불을 진행해야 하며 확인이 끝나면 알림을 보냅니다. 결제 수단과 같은 방법으로 돌려줍니다.")]
    public void LongLinesBreakBetweenWords(string text)
    {
        string[] lines = Lines(text);
        Assert.True(lines.Length > 1);
        Assert.Equal(text.Split(' '), lines.SelectMany(line => line.Split(' ')));
    }

    [Fact]
    public void LinesFillTheReadingWidthWithoutPassingIt() => StaTestHost.Run(() =>
    {
        string text = string.Join(' ', Enumerable.Repeat(Korean, 4));
        PlainTextLayout.Line[] lines = [.. PlainTextLayout.ProseLines(text)];
        using TextFormatter formatter = TextFormatter.Create(ThemeFonts.Formatting);
        var source = new SingleStyleText(text, PlainTextLayout.Prose);
        for (int index = 0; index < lines.Length; index++)
        {
            double width = Width(lines[index].Start, lines[index].End);
            Assert.True(width <= 681, $"Line {index} is {width:0.0} DIP wide.");
            if (index + 1 < lines.Length)
            {
                int word = text.IndexOf(' ', lines[index + 1].Start);
                Assert.True(Width(lines[index].Start, word < 0 ? text.Length : word) > 679, $"Line {index} has room for the next word.");
            }
        }

        double Width(int start, int end)
        {
            using TextLine line = source.Format(formatter, start, end, 100_000, TextWrapping.NoWrap, 24);
            return line.Width;
        }
    });

    [Fact]
    public void AnAddressBreaksAfterItsSeparatorsAndNotInsideANumber()
    {
        const string address = "https://learn.microsoft.com/ko-kr/windows/win32/winmsg/wm-activate?view=netdesktop-10.0&tabs=windows&preserve-view=true#parameters-and-return-value-of-the-message";
        string[] lines = Lines("문서: " + address);
        Assert.Equal("문서:", lines[0].TrimEnd());
        Assert.Equal(address, string.Concat(lines.Skip(1)));
        Assert.All(lines.Skip(1).SkipLast(1), line => Assert.Contains(line[^1], "/?&=-_.#"));
        Assert.DoesNotContain(lines, line => line.EndsWith("10.", StringComparison.Ordinal));
    }

    [Fact]
    public void AWordWithoutSeparatorsBreaksWhereItStopsFittingAndNotInsideACharacter()
    {
        string word = string.Concat(Enumerable.Repeat("\U0001F468\u200D\U0001F469\u200D\U0001F467e\u0301", 200));
        string[] lines = Lines(word);
        Assert.True(lines.Length > 1);
        Assert.Equal(word, string.Concat(lines));
        Assert.All(lines, line => Assert.True(line[0] is '\uD83D' or 'e', "A line starts with a part of a character."));
        Assert.All(lines, line => Assert.False(char.IsHighSurrogate(line[^1]) || line[^1] == '\u200D', "A line ends inside a character."));
    }

    [Fact]
    public void JapaneseBreaksBetweenCharactersAndKeepsPunctuationWithThem()
    {
        string text = string.Concat(Enumerable.Repeat("日本語の文章は、文字の間で折り返されますが、句読点は行頭に来ません。「かぎ括弧」も同じです。", 5));
        string[] lines = Lines(text);
        Assert.True(lines.Length > 3);
        Assert.Equal(text, string.Concat(lines));
        Assert.All(lines, line => Assert.DoesNotContain(line[0], "、。」"));
        Assert.All(lines, line => Assert.NotEqual('「', line[^1]));
    }

    [Fact]
    public void SpacesAtAWrapAreHiddenAndCoveredByTheNextLine()
    {
        string text = Korean.Replace(" ", "   ", StringComparison.Ordinal);
        List<PlainTextLayout.Line> lines = PlainTextLayout.ProseLines(text);
        Assert.True(lines.Count > 1);
        Assert.All(lines, line => Assert.False(char.IsWhiteSpace(text[line.End - 1])));
        AssertCoversTheText(text, lines);
    }

    [Fact]
    public void BlankLinesAroundTheTextTakeNoSpaceAndOnesInsideDo()
    {
        const string text = "\r\n \r\n  첫 줄입니다.\r\n\r\n둘째 줄입니다.\r\n\r\n\r\n";
        Assert.Equal(["  첫 줄입니다.", "", "둘째 줄입니다."], Lines(text));
        Assert.Empty(PlainTextLayout.ProseLines(" \r\n "));
        Assert.Empty(PlainTextLayout.ProseLines(string.Empty));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r")]
    [InlineData("\r\n")]
    [InlineData("\u2028")]
    public void EveryKindOfLineBreakStartsALine(string separator)
    {
        string text = $"하나{separator}둘{separator}{separator}셋";
        Assert.Equal(["하나", "둘", "", "셋"], Lines(text));
        AssertCoversTheText(text, PlainTextLayout.ProseLines(text));
    }

    /// <summary>A console fills the lines of a table up to its own width, which is not the width of the table.</summary>
    [Theory]
    [InlineData("  Id Name\r\n  -- ----\r\n1234 chrome\r\n   8 MyCapture", true)]
    [InlineData("회의는 내일 2시에 시작합니다.\r\n자료는 오늘 안에 보내겠습니다.", false)]
    public void SpacesAtTheEndOfALineWidenNothing(string text, bool fixedWidth) => StaTestHost.Run(() =>
    {
        Assert.Equal(fixedWidth, PlainTextFont.NeedsFixedWidth(text));
        BitmapSource picture = ClipboardTextRenderer.Render(text, false);
        foreach (int columns in new[] { 60, 220 })
        {
            string filled = string.Join("\r\n", text.Split("\r\n").Select(line => line.PadRight(columns)));
            List<PlainTextLayout.Line> lines = fixedWidth ? PlainTextLayout.FixedWidthLines(filled) : PlainTextLayout.ProseLines(filled);
            Assert.Equal(text.Split("\r\n"), lines.Select(line => filled[line.Start..line.End]));
            AssertCoversTheText(filled, lines);
            BitmapSource wide = ClipboardTextRenderer.Render(filled, false);
            Assert.Equal((picture.PixelWidth, picture.PixelHeight), (wide.PixelWidth, wide.PixelHeight));
        }
    });

    [Fact]
    public void ATextTooTallForThePictureGetsWiderLinesUntilItFits()
    {
        double Widest(int paragraphs)
        {
            string text = string.Join("\r\n", Enumerable.Repeat(Korean, paragraphs));
            return PlainTextLayout.ProseLines(text).Max(line => Enumerable.Range(line.Start, line.End - line.Start)
                .Sum(index => TextAdvances.Prose.At(text, index, out _))) * PlainTextLayout.FontSizeDip;
        }

        Assert.InRange(Widest(5), 600, 680);
        Assert.InRange(Widest(10), 600, 680);
        Assert.InRange(Widest(40), 1_000, PlainTextLayout.MaxLineWidth);
    }

    [Theory]
    [InlineData(2_000)]
    [InlineData(16_000)]
    public void ThePictureShowsAsMuchOfALongTextAsItsWidestLinesAllow(int length)
    {
        string text = string.Join("\r\n", Enumerable.Repeat(Korean + " " + English, 1 + (length / 200)))[..length];
        List<PlainTextLayout.Line> lines = PlainTextLayout.ProseLines(text);
        AssertCoversTheText(text, lines);
        if (lines.Count <= PlainTextLayout.MaxPictureLines) return;
        Assert.Equal(lines.Take(PlainTextLayout.MaxPictureLines + 1), PlainTextLayout.ProseLines(text, PlainTextLayout.MaxPictureLines + 1));
    }

    [Theory]
    [InlineData("Check item 1 of the release list")]
    [InlineData("배포 전에 태그와 패키지 이름을 확인합니다.")]
    [InlineData("담당 김민지 010-1234-5678")]
    public void OneLineHasTheSameSpaceOnEverySide(string text) => StaTestHost.Run(() =>
    {
        BitmapSource picture = ClipboardTextRenderer.Render(text, false, 2);
        Int32Rect ink = Ink(picture);
        int[] space = [ink.X, ink.Y, picture.PixelWidth - ink.X - ink.Width, picture.PixelHeight - ink.Y - ink.Height];
        Assert.Equal(64 * 2, picture.PixelHeight);
        Assert.True(space.Max() - space.Min() <= 4, $"Space around the ink at 2x: {string.Join(", ", space)}.");
    });

    [Theory]
    [InlineData("0x1F 1280x720 --> != <= >= => :) 10:30 A-B 1-2")]
    [InlineData("0x02D9 <-- -> 1920X1080 === !== ::")]
    public void TechnicalTextIsDrawnWithTheGlyphOfEachCharacter(string text) => StaTestHost.Run(() =>
    {
        // Pretendard's ligatures and contextual alternates would draw 0×1F, 1280×720 and arrows.
        using TextFormatter formatter = TextFormatter.Create(ThemeFonts.Formatting);
        using TextLine line = new SingleStyleText(text, PlainTextLayout.Prose).Format(formatter, 0, text.Length, 10_000, TextWrapping.NoWrap, 24);
        GlyphRun[] runs = [.. line.GetIndexedGlyphRuns().Select(run => run.GlyphRun)];
        Assert.All(runs, run => Assert.Contains("Pretendard", run.GlyphTypeface.FontUri.LocalPath, StringComparison.OrdinalIgnoreCase));
        IDictionary<int, ushort> glyphs = runs[0].GlyphTypeface.CharacterToGlyphMap;
        Assert.Equal(text.Select(character => glyphs[character]), runs.SelectMany(run => run.GlyphIndices));
    });

    [Fact]
    public void FixedWidthLinesAreTheOnesThePictureWraps() => StaTestHost.Run(() =>
    {
        string text = "2026-12-23 09:12:44.102 INFO  Started in 312 ms with a very long message that goes on past the width of the picture so that the line has to wrap somewhere near its end, as a log line often does\r\n"
            + "2026-12-23 09:12:45.870 WARN  Cache is empty\r\n" + new string('=', 300) + "\r\n한글이 섞인 줄   " + string.Concat(Enumerable.Repeat("가나다라 ", 40));
        List<PlainTextLayout.Line> lines = PlainTextLayout.FixedWidthLines(text);
        AssertCoversTheText(text, lines);
        var formatted = new FormattedText(text, CultureInfo.GetCultureInfo("ko-KR"), FlowDirection.LeftToRight,
            new Typeface("Consolas"), 16, Brushes.Black, 1) { MaxTextWidth = PlainTextLayout.MaxLineWidth, LineHeight = 24 };
        Assert.Equal((int)Math.Round(formatted.Height / 24), lines.Count);
        for (int index = 0; index < lines.Count; index++)
        {
            // The highlight of a line's characters lies on that line of the formatted text.
            Rect bounds = formatted.BuildHighlightGeometry(new Point(0, 0), lines[index].Start, Math.Max(1, lines[index].End - lines[index].Start))!.Bounds;
            Assert.Equal(index * 24, bounds.Top, 0.5);
            Assert.Equal(24, bounds.Height, 0.5);
        }
    });

    /// <summary>The selectable text breaks all of a copy on the window's thread, and a copy can be one endless line.</summary>
    [Fact]
    public void AnEndlessLineIsBrokenAtOnce() => StaTestHost.Run(() =>
    {
        string hyphens = string.Concat(Enumerable.Repeat("a-", 200_000)), data = "[" + string.Concat(Enumerable.Repeat("0.25,", 80_000)) + "0]";
        long start = Stopwatch.GetTimestamp();
        List<PlainTextLayout.Line> prose = PlainTextLayout.ProseLines(hyphens), fixedWidth = PlainTextLayout.FixedWidthLines(data);
        TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
        AssertCoversTheText(hyphens, prose);
        AssertCoversTheText(data, fixedWidth);
        Assert.True(elapsed < TimeSpan.FromSeconds(10), $"Breaking {prose.Count} and {fixedWidth.Count} lines took {elapsed.TotalSeconds:0.0} s.");
    });

    private static string[] Lines(string text) => [.. PlainTextLayout.ProseLines(text).Select(line => text[line.Start..line.End])];

    /// <summary>Between two lines lie only the line break or the spaces that a wrap hides.</summary>
    private static void AssertCoversTheText(string text, List<PlainTextLayout.Line> lines)
    {
        Assert.Equal(string.Empty, text[..lines[0].Start].Trim());
        for (int index = 0; index < lines.Count; index++)
        {
            Assert.Equal(index + 1 < lines.Count ? lines[index + 1].Start : lines[index].Next, lines[index].Next);
            Assert.Equal(string.Empty, text[lines[index].End..lines[index].Next].Trim());
        }
        Assert.Equal(string.Empty, text[lines[^1].Next..].Trim());
    }

    private static Int32Rect Ink(BitmapSource image)
    {
        var gray = new FormatConvertedBitmap(image, PixelFormats.Gray8, null, 0);
        int width = gray.PixelWidth, height = gray.PixelHeight;
        byte[] pixels = new byte[width * height];
        gray.CopyPixels(pixels, width, 0);
        int left = width, top = height, right = -1, bottom = -1;
        for (int index = 0; index < pixels.Length; index++)
        {
            if (pixels[index] > 150) continue;
            (int y, int x) = Math.DivRem(index, width);
            (left, top, right, bottom) = (Math.Min(left, x), Math.Min(top, y), Math.Max(right, x), Math.Max(bottom, y));
        }
        Assert.True(right >= left, "The picture has text.");
        return new Int32Rect(left, top, right - left + 1, bottom - top + 1);
    }
}
