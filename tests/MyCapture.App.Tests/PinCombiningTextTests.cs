using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.TextFormatting;
using MyCapture.App.Pinning;
using MyCapture.App.Themes;
using MyCapture.App.Threading;
using MyCapture.Core.Pin;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>Text whose characters belong to the one before them, which WPF alone draws apart: keycaps, marks and the Korean of a Mac.</summary>
public sealed class PinCombiningTextTests
{
    private const string Steps = "1\uFE0F\u20E3 태그를 확인합니다.\n2\uFE0F\u20E3 패키지를 만듭니다.\n#\u20E3 담당자에게 알립니다.";
    private const string Composed = "분기 보고서(최종).xlsx 파일을 1월 5일까지 검토합니다";

    [Theory]
    [InlineData("1\uFE0F\u20E3 2\u20E3 #\uFE0F\u20E3*\u20E3", "0+3 4+2 7+3 10+2")]
    [InlineData("12\u20E3", "1+2")]
    [InlineData("1\uFE0F 2 a\u20E3 가\uFE0F\u20E3 \u20E3 \uFE0F\u20E3", "")]
    [InlineData("\u20E3", "")]
    [InlineData("", "")]
    public void AKeycapIsADigitWithItsBox(string text, string expected) =>
        Assert.Equal(expected, string.Join(' ', Keycaps.In(text).Select(static key => $"{key.Start}+{key.Length}")));

    [Fact]
    public void AKeycapIsOneGlyphAsWideAsTheLinesCountOnIt() => StaTestHost.Run(() =>
    {
        const string text = "가1\uFE0F\u20E3나";
        using TextFormatter formatter = TextFormatter.Create(ThemeFonts.Formatting);
        using TextLine line = new SingleStyleText(text, PlainTextLayout.Prose).Format(formatter, 0, text.Length, 10_000, TextWrapping.NoWrap, 24);
        GlyphRun box = Assert.Single(line.GetIndexedGlyphRuns(), static run => run.TextSourceLength == 3).GlyphRun;
        Assert.EndsWith("seguiemj.ttf", box.GlyphTypeface.FontUri.LocalPath, StringComparison.OrdinalIgnoreCase);
        double width = Assert.Single(box.AdvanceWidths, static advance => advance > 0);
        Assert.Equal(width, TextAdvances.Prose.At(text, 1, out int length) * PlainTextLayout.FontSizeDip, 0.1);
        Assert.Equal(3, length);
    });

    [Fact]
    public void ADocumentHasItsKeycapsInTheirFontAndKeepsItsText() => StaTestHost.Run(() =>
    {
        FlowDocument document = ClipboardMarkdownRenderer.CreateDocument("## 1\uFE0F\u20E3 준비\n\n- 2\uFE0F\u20E3 **3\uFE0F\u20E34\uFE0F\u20E3 실행**\n\n| 키 |\n| --- |\n| 전화의 #\uFE0F\u20E3 |");
        string text = Text(document);
        PinDocumentLayout.Fit(document, 640);
        Assert.Equal(text, Text(document));
        Run[] keys = [.. Runs(document).Where(static run => run.FontFamily == Keycaps.Font)];
        Assert.Equal(["1\uFE0F\u20E3", "2\uFE0F\u20E3", "3\uFE0F\u20E3", "4\uFE0F\u20E3", "#\uFE0F\u20E3"], keys.Select(static run => run.Text));
        Assert.DoesNotContain(Runs(document).Except(keys), static run => run.Text.Contains('\u20E3'));
        Assert.True(keys[0].FontSize > keys[1].FontSize);
        Assert.False(document.Blocks.FirstBlock.BreakPageBefore);
    });

    [Fact]
    public void SelectableTextShowsAKeycapAsOneCharacterAndCopiesIt() => StaTestHost.Run(() =>
    {
        var view = new PinTextSelectionView(PinContent.FromText(ClipboardTextRenderer.Render(Steps, false), Steps, false));
        Assert.Equal("① 태그를 확인합니다.\r\n② 패키지를 만듭니다.\r\n# 담당자에게 알립니다.", view.TextBox!.Text);
        view.TextBox.Select(0, 1);
        Assert.Equal("1\uFE0F\u20E3", view.SelectedOriginalText);
        view.TextBox.Select(view.TextBox.Text.IndexOf('#', StringComparison.Ordinal), 4);
        Assert.Equal("#\u20E3 담당", view.SelectedOriginalText);
        view.SelectAll();
        Assert.Equal(Steps, view.SelectedOriginalText);
    });

    [Theory]
    [InlineData("text")]
    [InlineData("log")]
    [InlineData("table")]
    [InlineData("markdown")]
    [InlineData("formatted")]
    [InlineData("code")]
    public void TheKoreanOfAMacLooksLikeAnyOther(string kind) => StaTestHost.Run(() =>
    {
        string letters = Composed.Normalize(NormalizationForm.FormD);
        Assert.True(letters.Length > Composed.Length + 20);
        BitmapSource expected = Picture(Composed), actual = Picture(letters);
        Assert.Equal((expected.PixelWidth, expected.PixelHeight), (actual.PixelWidth, actual.PixelHeight));
        Assert.Equal(Pixels(expected), Pixels(actual));

        BitmapSource Picture(string text) => kind switch
        {
            "text" => ClipboardTextRenderer.Render(text + "\n" + text, false, 1.5),
            "log" => ClipboardTextRenderer.Render("09:12:44.102  INFO   " + text + "\n09:12:45.870  WARN   " + text, false, 1.5),
            "table" => ClipboardTextRenderer.Render(text + "\t1\r\n둘째\t2", true, 1.5),
            "markdown" => ClipboardMarkdownRenderer.Render("# " + text + "\n\n" + text + " **" + text + "**\n\n```\n" + text + "\n```", 1.5),
            "formatted" => ClipboardRichTextRenderer.Render(new PinRichDocument([new(PinRichBlockKind.Paragraph,
                [new PinRichRun(text) { Style = PinRichTextStyle.Bold }, new PinRichRun(" " + text)])]), 1.5),
            _ => ClipboardCodeRenderer.Render(ClipboardCodeRenderer.TryParse("open(\"" + text + "\") # " + text,
                "<pre style=\"background:#1e1e1e;color:#d4d4d4\">open(<span style=\"color:#ce9178\">\"" + text + "\"</span>) <span style=\"color:#6a9955\"># " + text + "</span></pre>")!, 1.5),
        };
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SelectableTextShowsSyllablesAndCopiesTheirLetters(bool code) => StaTestHost.Run(() =>
    {
        string letters = Composed.Normalize(NormalizationForm.FormD);
        PinContent content = code
            ? PinContent.FromCode(ClipboardTextRenderer.Render(letters, false), letters, ClipboardCodeRenderer.TryParse(letters, "<pre>" + letters + "</pre>")!)
            : PinContent.FromText(ClipboardTextRenderer.Render(letters, false), letters, false);
        var view = new PinTextSelectionView(content);
        Assert.Equal(Composed, view.TextBox!.Text);
        view.TextBox.Select(3, 3);
        Assert.Equal("보고서".Normalize(NormalizationForm.FormD), view.SelectedOriginalText);
        view.SelectAll();
        Assert.Equal(letters, view.SelectedOriginalText);
    });

    /// <summary>Consolas steps back at a mark that it has no place for: one alone, on a digit, or on a letter it leaves to another font.</summary>
    [Theory]
    [InlineData("\u0301", "\u0301")]
    [InlineData("a\u0301 e\u0327\u0301 1\u0301b", "\u0301")]
    [InlineData("가\u0301", "\u0301")]
    [InlineData("ก\u0308\u0308", "\u0308\u0308")]
    [InlineData("😀\u0327", "\u0327")]
    [InlineData("i\u1161\u11A8\u1DC4", "\u1DC4")]
    [InlineData("กิ हिन्दी مَرْحَبًا ガ", "")]
    public void AMarkTheCodeFontHasNoPlaceForIsDrawnByTheAppFont(string code, string expected) => StaTestHost.Run(() =>
    {
        FlowDocument document = ClipboardMarkdownRenderer.CreateDocument("글 `" + code + "` 끝");
        PinDocumentLayout.Fit(document, 640);
        Assert.Equal("글 " + code + " 끝", Text(document).TrimEnd());
        Run[] inCode = [.. Runs(document).Where(static run => run.Text is not ("글 " or " 끝"))];
        Assert.Equal(expected, string.Concat(inCode.Where(static run => run.FontFamily == ThemeFonts.Ui).Select(static run => run.Text)));
    });

    /// <summary>
    /// With a document that has not chosen the fonts of its marks, WPF finds other characters on a line when it draws it than
    /// when it laid it out. In the last ones, a line of marks alone is less than nothing wide. WPF ends the process at both:
    /// this test would then take the others of its run with it.
    /// </summary>
    [Theory]
    [InlineData("```\nmead(path)=value은\u0301기다리는(value 시간입니다은\u0301\"return, 기다리는(value 서버")]
    [InlineData("```\n응답하지 -1, 적용합니다결과를은\u20E3(않을 때은\u20E3(바꾸면은\u20E3 -1 터(MyCaMyCapture/기다")]
    [InlineData("eurn은\u20E3\"lopth)= 은\u20E3=결과를은\u20E3/기다리는(적용합니다은\u20E3/l(a-1다바")]
    [InlineData("ue 니다(-1 value 확때/결과를=확인합니다 MyCapturereturn은\u302E 적용합니다은\u302E, 서버가")]
    [InlineData("```\nabc\n\u0301\nabc\n```")]
    [InlineData("| 이름 | 값 |\n| --- | --- |\n| 악센트 | `\u0301` |\n| 태국 글자 | `ก\u0308\u0308` |")]
    public async Task ADocumentWithMarksIsDrawnAndSelected(string source)
    {
        // A new thread, as for a pin: the documents of one thread can take over what an earlier one found.
        int width = await StaThreadTask.RunAsync(() =>
        {
            BitmapSource picture = ClipboardMarkdownRenderer.Render(source);
            var view = new PinTextSelectionView(PinContent.FromMarkdown(picture, source));
            view.SetZoom(1);
            using var host = new HwndSource(new HwndSourceParameters("marks", 700, 400) { WindowStyle = unchecked((int)0x80000000), PositionX = -20000, PositionY = -20000 }) { RootVisual = view };
            view.UpdateLayout();
            var drawn = new RenderTargetBitmap(700, 400, 96, 96, PixelFormats.Pbgra32);
            drawn.Render(view);
            return picture.PixelWidth;
        }, "marks");
        Assert.InRange(width, 240, 640);
    }

    private static string Text(FlowDocument document) => PinDocumentLayout.TextOf(new TextRange(document.ContentStart, document.ContentEnd));

    private static IEnumerable<Run> Runs(DependencyObject parent) =>
        LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>().SelectMany(static child => child is Run run ? [run] : Runs(child));

    private static byte[] Pixels(BitmapSource image)
    {
        var bgra = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        byte[] pixels = new byte[bgra.PixelWidth * bgra.PixelHeight * 4];
        bgra.CopyPixels(pixels, bgra.PixelWidth * 4, 0);
        return pixels;
    }
}
