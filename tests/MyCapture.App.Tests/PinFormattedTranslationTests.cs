using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Pinning;
using MyCapture.App.Threading;
using MyCapture.Core.Pin;
using MyCapture.Core.Settings;
using MyCapture.Ocr.Translation;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>A translation takes the place of its source's words: in their look, and in the pin's frame.</summary>
public sealed class PinFormattedTranslationTests
{
    private static readonly Dictionary<string, string> Korean = new()
    {
        ["Install the tool"] = "도구 설치",
        ["Run npm install before the first capture."] = "첫 캡처 전에 npm install을 실행하십시오.",
        ["Offline:"] = "오프라인:",
        ["Nothing leaves this computer."] = "아무것도 이 컴퓨터를 벗어나지 않습니다.",
        ["Restart the terminal."] = "터미널을 다시 시작하십시오.",
        ["Step"] = "단계",
        ["Time"] = "시간",
        ["Read the file"] = "파일 읽기",
    };

    private const string Text = "Install the tool\r\n\r\nRun npm install before the first capture.\r\n\r\nOffline: Nothing leaves this computer.\r\n\r\n"
        + "npm install\r\ncapture --pin\r\n\r\nRestart the terminal.\r\n\r\nStep\tTime\r\nRead the file\t0.4 s\r\n";

    private static readonly PinRichDocument Document = PinHtmlReader.Read(PinHtmlSamples.Clipboard(
        "<div style=\"color:rgb(240,246,252);background-color:rgb(13,17,23);font-family:'Segoe UI';font-size:15px\"><h2>Install the tool</h2>"
        + "<p>Run <code style=\"background-color:rgb(38,44,54)\">npm install</code> before <i>the first capture</i>.</p><ul><li><b>Offline:</b> Nothing leaves this computer.</li></ul>"
        + "<pre style=\"background-color:rgb(21,27,35)\">npm install\ncapture --pin</pre><blockquote><p>Restart the terminal.</p></blockquote>"
        + "<table><tr><th>Step</th><th>Time</th></tr><tr><td>Read the file</td><td>0.4 s</td></tr></table></div>"), Text, PinHtmlSamples.IsInstalled)!;

    [Fact]
    public async Task AFormattedTextKeepsItsLook()
    {
        PinContent source = await Rich(Document, Text);
        var translator = new Words(Korean);
        PinTranslationResult result = Assert.IsType<PinTranslationResult>(await new PinTranslationService(translator).TranslateAsync(source, CancellationToken.None));
        // The code and the measured time are not sent, and the bold label is a text of its own.
        Assert.Equal(Korean.Keys, Assert.Single(translator.Calls));
        Assert.False(result.NeedsReview);
        PinContent content = result.Content;
        string text = Korean.Aggregate(Text, static (text, word) => text.Replace(word.Key, word.Value, StringComparison.Ordinal));
        Assert.Equal(text, content.OriginalText);
        Assert.Equal(PinHtmlSamples.Describe(Document)
            .Replace("Run {m/#262C36|npm install} before {i|the first capture}.", "첫 캡처 전에 {m/#262C36|npm install}을 실행하십시오.", StringComparison.Ordinal)
            .Replace("Install the tool", "도구 설치", StringComparison.Ordinal).Replace("Offline:", "오프라인:", StringComparison.Ordinal)
            .Replace("Nothing leaves this computer.", Korean["Nothing leaves this computer."], StringComparison.Ordinal)
            .Replace("Restart the terminal.", Korean["Restart the terminal."], StringComparison.Ordinal)
            .Replace("Read the file", "파일 읽기", StringComparison.Ordinal).Replace("Step", "단계", StringComparison.Ordinal).Replace("Time", "시간", StringComparison.Ordinal),
            PinHtmlSamples.Describe(content.RichDocument!));
        Assert.Equal((Document.Background, Document.Foreground, Document.FontFamily, Document.FontSizeDip),
            (content.RichDocument!.Background, content.RichDocument.Foreground, content.RichDocument.FontFamily, content.RichDocument.FontSizeDip));
        Assert.Equal((PinTextStyle.PlainText, false), (content.TextStyle, content.BorderlessText));
        Assert.Equal(Color.FromRgb(13, 17, 23), Assert.IsType<SolidColorBrush>(content.Paper).Color);
        // The source stays as it was.
        Assert.Same(Document, source.RichDocument);
        Assert.Equal(Text, source.OriginalText);
    }

    [Fact]
    public async Task ATableKeepsTheLookOfItsCells()
    {
        PinContent source = await StaThreadTask.RunAsync(() =>
        {
            const string text = "Step\tTime\r\nRead the file\t0.4 s";
            PinRichDocument document = PinHtmlReader.Read(PinHtmlSamples.Clipboard("<div style=\"color:rgb(240,246,252);background-color:rgb(13,17,23)\"><table><tr><th>Step</th><th>Time</th></tr>"
                + "<tr><td>Read the file</td><td style=\"color:rgb(63,185,80)\">0.4 s</td></tr></table></div>"), text, PinHtmlSamples.IsInstalled)!;
            ClipboardTextRenderer.TablePreview cells = ClipboardTextRenderer.ParseTablePreview(text);
            PinTableLook look = PinTableLook.Of(document, cells.Rows, cells.Continued)!;
            return PinContent.FromText(ClipboardTextRenderer.Render(text, true, 1, look), text, true) with { TableLook = look };
        });
        PinTranslationResult result = Assert.IsType<PinTranslationResult>(await new PinTranslationService(new Words(Korean)).TranslateAsync(source, CancellationToken.None));
        Assert.Equal("단계\t시간\r\n파일 읽기\t0.4 s", result.Content.OriginalText);
        Assert.Same(source.TableLook, result.Content.TableLook);
        Assert.Equal(PixelAt(source.Image, 6, 6), PixelAt(result.Content.Image, 6, 6));
        Assert.Equal(Color.FromRgb(13, 17, 23), Assert.IsType<SolidColorBrush>(result.Content.Paper).Color);
    }

    [Theory]
    [InlineData("formatted")]
    [InlineData("markdown")]
    [InlineData("plain")]
    public async Task ALongerTranslationIsShownAsLargeAsTheFrameAllows(string kind)
    {
        const string first = "Open settings", second = "Choose what a pin shows.";
        string text = (kind == "markdown" ? "## " : string.Empty) + first + "\n\n" + second;
        var words = new Words(new() { [first] = "설정을 열고 핀 항목으로 이동합니다", [second] = "핀에 표시할 내용을 목록에서 선택한 다음 확인을 누르십시오. 바뀐 내용은 다음 핀부터 적용됩니다." });
        PinContent source = await StaThreadTask.RunAsync(() => kind switch
        {
            "formatted" => Drawn(new PinRichDocument([new(PinRichBlockKind.Heading, [new(first)]) { Level = 2 }, new(PinRichBlockKind.Paragraph, [new(second)])]), text),
            "markdown" => PinContent.FromMarkdown(ClipboardMarkdownRenderer.Render(text), text),
            _ => PinContent.FromText(ClipboardTextRenderer.Render(text, false), text, false),
        });
        PinContent content = (await new PinTranslationService(words).TranslateAsync(source, CancellationToken.None))!.Content;
        double width = Assert.NotNull(content.PageWidth);
        Assert.True(width > source.LayoutWidthDip, $"{width} for {source.LayoutWidthDip}");
        BitmapSource own = await StaThreadTask.RunAsync(() => kind switch
        {
            "formatted" => ClipboardRichTextRenderer.Render(content.RichDocument!, 1),
            "markdown" => ClipboardMarkdownRenderer.Render(content.OriginalText!),
            _ => ClipboardTextRenderer.RenderTranslation(content.OriginalText!),
        });
        double fit = Fit(content.LayoutWidthDip, content.LayoutHeightDip);
        Assert.True(fit > Fit(own.Width, own.Height) * 1.2, $"{fit} against {Fit(own.Width, own.Height)}");
        // Drawn for another monitor or zoom, its lines stay where they are.
        PinContent larger = await StaThreadTask.RunAsync(() => content.RenderedAt(1.5));
        Assert.Equal((content.LayoutWidthDip, content.LayoutHeightDip), (larger.LayoutWidthDip, larger.LayoutHeightDip));
        Assert.Equal(Math.Ceiling(content.LayoutWidthDip * 1.5), larger.Image.PixelWidth);

        double Fit(double shownWidth, double shownHeight) => Math.Min(source.LayoutWidthDip / shownWidth, source.LayoutHeightDip / shownHeight);
    }

    [Fact]
    public async Task AShortTranslationStaysInTheWidthOfItsSource()
    {
        const string text = "The new version keeps the pins that were open when the computer was turned off.";
        PinContent source = await StaThreadTask.RunAsync(() => PinContent.FromText(ClipboardTextRenderer.Render(text, false), text, false));
        PinContent content = (await new PinTranslationService(new Words(new() { [text] = "새 버전은 열려 있던 핀을 유지합니다." })).TranslateAsync(source, CancellationToken.None))!.Content;
        Assert.InRange(content.LayoutWidthDip, 240, source.LayoutWidthDip);
        Assert.InRange(content.LayoutHeightDip, 1, source.LayoutHeightDip);
    }

    [Theory]
    [InlineData(300, 100)]
    [InlineData(300, 80)]
    [InlineData(300, 60)]
    [InlineData(300, 20)]
    [InlineData(640, 24)]
    public void ThePageGetsWiderOnlyAsFarAsTheTextNeeds(double width, double height)
    {
        // A text of 24000 square units in lines of 20.
        static double Height(double page) => Math.Ceiling(24000 / page / 20) * 20;
        double scale = width / PinDocumentLayout.WidthFor(new Size(width, height), Height);
        Assert.True(Height(width / scale) * scale <= height + .1, $"{scale}");
        double best = 1;
        while (Height(width / best) * best > height) best -= .001;
        Assert.InRange(scale, best - .06, best + .001);
    }

    [Fact]
    public void AFrameTooSmallForWordsGetsTheNarrowestPage() =>
        Assert.Equal(240, PinDocumentLayout.WidthFor(new Size(1, 1), static _ => 80), 6);

    [Fact]
    public async Task ATranslationWiderThanThePictureCanBeKeepsTheEndsOfItsLines()
    {
        // As wide as a picture gets, and the translation needs more lines than the source has.
        const string sentence = "Choose what a pin shows.";
        string text = string.Join(' ', Enumerable.Repeat(sentence, 180));
        PinContent source = await StaThreadTask.RunAsync(() => PinContent.FromText(ClipboardTextRenderer.Render(text, false), text, false));
        Assert.InRange(source.LayoutWidthDip, 1150, 1200);
        var words = new Words(new() { [sentence] = "핀에 표시할 내용을 골라 주십시오." });
        PinContent content = (await new PinTranslationService(words).TranslateAsync(source, CancellationToken.None))!.Content;
        Assert.True(content.LayoutHeightDip > source.LayoutHeightDip, $"{content.LayoutHeightDip} for {source.LayoutHeightDip}");
        BitmapSource image = content.Image;
        var margin = new byte[image.PixelHeight * 20 * 4];
        new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0).CopyPixels(new Int32Rect(image.PixelWidth - 20, 0, 20, image.PixelHeight), margin, 80, 0);
        Assert.All(margin, static channel => Assert.Equal(255, channel));
    }

    [Fact]
    public async Task WhatIsBehindALineOfCodeStaysBehindItsTranslation()
    {
        const string code = "int one = 1;\n// Open settings\nint two = 2;";
        var document = new PinCodeDocument(code, [new(13, 16, "#6A737D")], "#FFFFFF", "#24292E")
        {
            Marks = [new(13, 16, "#FFEBE9", true), new(30, 12, "#DAFBE1", true), new(34, 3, "#ACEEBB", false)],
        };
        PinContent source = await StaThreadTask.RunAsync(() => PinContent.FromCode(ClipboardCodeRenderer.Render(document), code, document));
        PinContent content = (await new PinTranslationService(new Words(new() { ["Open settings"] = "설정 열기" })).TranslateAsync(source, CancellationToken.None))!.Content;
        PinCodeDocument shown = Assert.IsType<PinCodeDocument>(content.CodeDocument);
        Assert.Equal("int one = 1;\n// 설정 열기\nint two = 2;", shown.DisplayText);
        Assert.Equal([("// 설정 열기", "#FFEBE9", true), ("int two = 2;", "#DAFBE1", true), ("two", "#ACEEBB", false)],
            shown.Marks!.Select(mark => (shown.DisplayText.Substring(mark.Start, mark.Length), mark.Color, mark.IsLine)));
    }

    [Fact]
    public async Task ThePaperBesideATextIsThatOfItsPicture()
    {
        const string code = "int one = 1;", table = "Name\tStatus\r\nDocument\tReady";
        PinContent[] shown = await StaThreadTask.RunAsync(() =>
        {
            PinCodeDocument colored = ClipboardCodeRenderer.TryParse(code, "<pre style=\"background-color:#1F1F1F;color:#CCCCCC\">int one = 1;</pre>")!;
            return new[]
            {
                Drawn(Document, Text),
                PinContent.FromText(ClipboardTextRenderer.RenderTranslation("Ready"), "Ready", false) with { BorderlessText = true },
                PinContent.FromMarkdown(ClipboardMarkdownRenderer.Render("# Ready"), "# Ready"),
                PinContent.FromText(ClipboardTextRenderer.Render(table, true), table, true),
                PinContent.FromCode(ClipboardCodeRenderer.Render(colored), code, colored),
            };
        });
        Assert.All(shown, static content => Assert.Equal(PixelAt(content.Image, 6, 6), Assert.IsType<SolidColorBrush>(content.Paper).Color));
    }

    [Fact]
    public void ThePinShowsTheTextOnItsOwnPaperAndDrawsItForItsSize() => StaTestHost.Run(() =>
    {
        PinWindow.TranslationRevealSuppressedForTest = true;
        PinContent source = Drawn(new PinRichDocument([new(PinRichBlockKind.Heading, [new("Open settings")]) { Level = 2 }]) { Background = "#0D1117", Foreground = "#F0F6FC" }, "Open settings");
        const string translated = "설정을 열고 핀 항목으로 이동한 다음 표시할 내용을 선택합니다";
        PinRichDocument document = PinRichTextMap.Of(source.RichDocument!, source.OriginalText!)!.Replace([new(0, source.OriginalText!.Length, translated)])!;
        PinContent translation = Drawn(document, translated);
        var pin = new PinWindow(source, new PinViewState(source.LayoutWidthDip, source.LayoutHeightDip, 1, 1, .1), -10000, -10000, static () => new PinSettings());
        try
        {
            var frame = (pin.Left, pin.Top, pin.Width, pin.Height);
            var root = (Grid)pin.Content;
            Assert.Null(root.Background);
            pin.ApplyTranslation(translation, needsReview: false);
            Assert.Equal(Color.FromRgb(13, 17, 23), Assert.IsType<SolidColorBrush>(root.Background).Color);
            Assert.Equal(frame, (pin.Left, pin.Top, pin.Width, pin.Height));
            // As many pixels as the frame has, so no letter is scaled as a picture.
            double fit = Math.Min(source.LayoutWidthDip / translation.LayoutWidthDip, source.LayoutHeightDip / translation.LayoutHeightDip);
            Assert.True(fit < .9, $"{fit}");
            Assert.Equal(Math.Ceiling(translation.LayoutWidthDip * fit), pin.DisplayedImageForTest.PixelWidth);
            pin.SimulateDpiChangeForTest(1.5);
            Assert.Equal(Math.Ceiling(translation.LayoutWidthDip * fit * 1.5), pin.DisplayedImageForTest.PixelWidth);
            pin.SetTranslationDisplay(false);
            Assert.Null(root.Background);
            Assert.Same(source.RichDocument, pin.PinnedContent.RichDocument);
            Assert.Equal(Math.Ceiling(source.LayoutWidthDip * 1.5), pin.DisplayedImageForTest.PixelWidth);
        }
        finally
        {
            PinWindow.TranslationRevealSuppressedForTest = false;
            pin.Close();
        }
    });

    [Fact]
    public void TheMarkdownSourceFillsTheFrameWithItsOwnPaper() => StaTestHost.Run(() =>
    {
        const string source = "# Ready\n\nThe pin is open.";
        PinContent content = PinContent.FromMarkdown(ClipboardMarkdownRenderer.Render(source), source);
        var pin = new PinWindow(content, new PinViewState(content.LayoutWidthDip, content.LayoutHeightDip, 1, 1, .1), -10000, -10000, static () => new PinSettings());
        try
        {
            var root = (Grid)pin.Content;
            pin.SetMarkdownSourceDisplay(true);
            Assert.Equal(PixelAt((BitmapSource)pin.ImageSourceForTest!, 6, 6), Assert.IsType<SolidColorBrush>(root.Background).Color);
            pin.SetMarkdownSourceDisplay(false);
            Assert.Null(root.Background);
        }
        finally { pin.Close(); }
    });

    [Fact]
    public void CodeInAFormattedText_IsNotOfferedForTranslation()
    {
        const string text = "Read the file\r\nDraw the page";
        PinRichDocument document = PinHtmlReader.Read(PinHtmlSamples.Clipboard("<h2></h2><pre>Read the file\nDraw the page</pre>"), text, PinHtmlSamples.IsInstalled)!;
        Assert.Equal(PinTranslationAvailability.NothingToTranslate, PinTextLanguageDecision.Decide(text, true, out _, formatted: document));
        Assert.Equal(PinTranslationAvailability.Translatable, PinTextLanguageDecision.Decide(text, true, out _));
        Assert.Equal(PinTranslationAvailability.Translatable, PinTextLanguageDecision.Decide(Text, true, out _, formatted: Document));
        Assert.Equal(PinTranslationAvailability.AlreadyTargetLanguage, PinTextLanguageDecision.Decide(Text, false, out _, formatted: Document));
    }

    private static PinContent Drawn(PinRichDocument document, string text) =>
        PinContent.FromRichText(ClipboardRichTextRenderer.Render(document, 1), text, document);

    private static Task<PinContent> Rich(PinRichDocument document, string text) => StaThreadTask.RunAsync(() => Drawn(document, text));

    private static Color PixelAt(BitmapSource image, int x, int y)
    {
        var pixel = new byte[4];
        new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0).CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return Color.FromRgb(pixel[2], pixel[1], pixel[0]);
    }

    private sealed class Words(Dictionary<string, string> words) : ITextTranslator
    {
        internal List<string[]> Calls { get; } = [];
        public long ModelDownloadBytes => 0;
        public Task<bool> IsModelInstalledAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task DownloadModelAsync(IProgress<TranslationDownloadProgress>? progress, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<TranslatedText>> TranslateAsync(IReadOnlyList<string> sources, IProgress<TranslationProgress>? progress, CancellationToken cancellationToken)
        {
            Calls.Add([.. sources]);
            return Task.FromResult<IReadOnlyList<TranslatedText>>([.. sources.Select(source => new TranslatedText(source, words[source], [], []))]);
        }
    }
}
