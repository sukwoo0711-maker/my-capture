using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Pinning;
using MyCapture.App.Threading;
using MyCapture.Core.Pin;
using MyCapture.Tests;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class ClipboardCodeRendererTests
{
    [Fact]
    public void DeepOrHighlyFragmentedMarkup_FallsBackWithoutRecursiveOverflow()
    {
        string nested = "<pre>" + string.Concat(Enumerable.Repeat("<span>", 2000)) + "hello"
            + string.Concat(Enumerable.Repeat("</span>", 2000)) + "</pre>";
        Assert.Null(ClipboardCodeRenderer.TryRender("hello", nested));
        string fragmented = "<pre>" + string.Concat(Enumerable.Repeat("<span>x</span>", 2500)) + "</pre>";
        Assert.Null(ClipboardCodeRenderer.TryRender(new string('x', 2500), fragmented));
    }

    [Fact]
    public async Task EditorHtml_PreservesBackgroundAndTokenColors()
    {
        BitmapSource? bitmap = await StaThreadTask.RunAsync(() => ClipboardCodeRenderer.TryRender("var x = 1;",
            "<div style=\"background-color: #123456; white-space: pre;\"><span style=\"color: #ff0000;\">var</span> x = 1;</div>"), "code test");
        Assert.NotNull(bitmap);
        Assert.True(bitmap.IsFrozen);
        var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        Assert.Equal(new byte[] { 0x56, 0x34, 0x12, 0xff }, pixels[..4]);
        Assert.Contains(Enumerable.Range(0, pixels.Length / 4), i => pixels[(i * 4) + 2] > 200 && pixels[(i * 4) + 1] < 40);
    }

    [Theory]
    // VS Code, Visual Studio, a notebook and a page's code block.
    [InlineData("<div style=\"color: #cccccc;background-color: #1f1f1f;font-family: Consolas, 'Courier New', monospace;white-space: pre;\"><div><span style=\"color: #569cd6;\">var</span> x = 1;</div></div>")]
    [InlineData("<pre style=\"font-family:Cascadia Mono;font-size:13px;color:black;background:white;\"><span style=\"color:blue;\">var</span> x = 1;</pre>")]
    [InlineData("<div style=\"font-family: Menlo, monospace; white-space: pre-wrap;\">var x = 1;</div>")]
    [InlineData("<pre><code>var x = 1;</code></pre>")]
    [InlineData("<code>var x = 1;</code>")]
    public void TheHtmlOfAnEditor_IsCode(string html)
    {
        Assert.True(ClipboardCodeRenderer.IsCodeHtml(html));
        Assert.Equal("var x = 1;", ClipboardCodeRenderer.TryParse("var x = 1;", html)!.DisplayText);
    }

    [Theory]
    // A chat message, a post and a cell keep their line breaks and are not code.
    [InlineData("<span style=\"font-family: Lato, sans-serif; white-space: pre-wrap;\">내일 회의는 2시입니다.</span>", "내일 회의는 2시입니다.")]
    [InlineData("<div style=\"white-space: pre-line\">내일 회의는 2시입니다.</div>", "내일 회의는 2시입니다.")]
    // A sentence that names a command, with and without a paragraph of its own.
    [InlineData("<p>먼저 <code>npm install</code>을 실행합니다.</p>", "먼저 npm install을 실행합니다.")]
    [InlineData("<span>먼저 <code>npm install</code>을 실행합니다.</span>", "먼저 npm install을 실행합니다.")]
    [InlineData("<div>먼저 <span style=\"font-family: Consolas, monospace; white-space: pre-wrap;\">npm install</span>을 실행합니다.</div>", "먼저 npm install을 실행합니다.")]
    // An answer with a code block in it.
    [InlineData("<p>이렇게 고칩니다.</p><pre><code>var x = 1;</code></pre>", "이렇게 고칩니다.\n\nvar x = 1;")]
    [InlineData("<ul><li><code>var x = 1;</code></li></ul>", "var x = 1;")]
    public void TextWithCodeInIt_IsNotCode(string html, string text) => Assert.Null(ClipboardCodeRenderer.TryParse(text, html));

    // Six lines, so the picture's height is lines x line height + padding and not the 80 DIP minimum.
    // The first line is long enough that the picture is wider than its 240 DIP minimum.
    private const string Snippet = "#define MAX_LEN 256 /* maximum length of one specification row in the sheet */\n"
        + "static int count = 0;\nint main(void)\n{\n    return count;\n}";

    /// <summary>The CF_HTML VS Code publishes (as in ClipboardMarkdownDeliveryTests): one div per line.</summary>
    private static string VsCodeHtml(string source, string metrics = "font-size: 14px;line-height: 19px;") =>
        "Version:0.9\r\n<html>\r\n<body>\r\n<!--StartFragment--><div style=\"color: #bbbebf;background-color: #121314;"
        + "font-family: Consolas, 'Courier New', monospace;font-weight: normal;" + metrics + "white-space: pre;\">"
        + string.Concat(source.Split('\n').Select(static line => line.Length == 0 ? "<br>"
            : "<div><span style=\"color: #bbbebf;\">" + System.Net.WebUtility.HtmlEncode(line) + "</span></div>"))
        + "</div><!--EndFragment-->\r\n</body>\r\n</html>";

    [Fact]
    public async Task VsCodeHtml_DrawsCodeAtTheEditorsFontSizeAndLineHeight()
    {
        (BitmapSource after, BitmapSource before, PinCodeDocument document) = await StaThreadTask.RunAsync(() =>
        {
            PinCodeDocument parsed = Assert.IsType<PinCodeDocument>(ClipboardCodeRenderer.TryParse(Snippet, VsCodeHtml(Snippet)));
            PinCodeDocument defaults = parsed with { FontSizeDip = null, LineHeightDip = null, FontFamily = null };
            return (ClipboardCodeRenderer.Render(parsed), ClipboardCodeRenderer.Render(defaults), parsed);
        }, "code metrics test");

        Assert.Equal(14, document.FontSizeDip);
        Assert.Equal(19, document.LineHeightDip);
        // Consolas is the default code font: nothing to try before it.
        Assert.Null(document.FontFamily);
        Assert.Equal((6 * 19) + (2 * ClipboardCodeRenderer.VerticalPaddingDip), after.PixelHeight);
        Assert.Equal((6 * ClipboardCodeRenderer.LineHeightDip) + (2 * ClipboardCodeRenderer.VerticalPaddingDip), before.PixelHeight);
        Assert.True(after.PixelWidth < before.PixelWidth, $"14 px Consolas must be narrower than 15 px: {after.PixelWidth} vs {before.PixelWidth}.");

        PinOriginalSizeTests.SaveEvidence(before, "code-14px-19px-before.png");
        PinOriginalSizeTests.SaveEvidence(after, "code-14px-19px-after.png");
    }

    [Theory]
    [InlineData("", null, null)]                                        // no font in the HTML
    [InlineData("font-size: 6px;line-height: 8px;", null, null)]       // too small
    [InlineData("font-size: 60px;line-height: 80px;", null, null)]     // too large
    [InlineData("font-size: 1.2em;line-height: 19px;", null, null)]    // relative unit
    [InlineData("font-size: abcpx;", null, null)]
    [InlineData("font-size: 14px;line-height: 200px;", 14.0, 19.0)]    // line height out of range: follows the size
    [InlineData("font-size: 14px;line-height: 10px;", 14.0, 19.0)]     // overlapping lines: follows the size
    [InlineData("font-size: 14px;", 14.0, 19.0)]
    [InlineData("font-size: 14px;line-height: normal;", 14.0, 19.0)]
    [InlineData("font-size: 16px;line-height: 1.5;", 16.0, 24.0)]      // unitless factor
    [InlineData("font-size: 12pt !important;line-height: 20pt;", 16.0, 80.0 / 3)]
    public void FontMetrics_OutOfRangeOrMissing_UseTheDefaults(string metrics, double? size, double? line)
    {
        PinCodeDocument document = Assert.IsType<PinCodeDocument>(ClipboardCodeRenderer.TryParse(Snippet, VsCodeHtml(Snippet, metrics)));
        Assert.Equal(size, document.FontSizeDip);
        Assert.Equal(line.HasValue, document.LineHeightDip.HasValue);
        if (line is { } expectedLine) Assert.Equal(expectedLine, document.LineHeightDip!.Value, 6);
        Assert.True(document.IsValid());
        Assert.Equal(size ?? ClipboardCodeRenderer.FontSizeDip, ClipboardCodeRenderer.FontSizeFor(document));
        Assert.Equal(line is null ? ClipboardCodeRenderer.LineHeightDip : Math.Round(line.Value, 6),
            Math.Round(ClipboardCodeRenderer.LineHeightFor(document), 6));
    }

    [Fact]
    public async Task OtherEditorsHtml_KeepsTheirFontAndStillRenders()
    {
        const string code = "int x = 1;\nreturn x;";
        // JetBrains IDEs: one pre with the font in points, no line height.
        string jetBrains = "<html><body><!--StartFragment--><pre style=\"background-color:#2b2b2b;color:#a9b7c6;"
            + "font-family:'JetBrains Mono',monospace;font-size:9.8pt;\"><span style=\"color:#cc7832;\">int </span>x = "
            + "<span style=\"color:#6897bb;\">1</span>;\nreturn x;</pre><!--EndFragment--></body></html>";
        // Visual Studio style: one pre naming an unquoted family and px size, with non-hex colour names.
        string visualStudio = "<html><body><!--StartFragment--><pre style=\"font-family:Cascadia Mono;font-size:13px;"
            + "color:black;background:white;\"><span style=\"color:blue;\">int</span>&nbsp;x&nbsp;=&nbsp;1;\r\n"
            + "return&nbsp;x;</pre><!--EndFragment--></body></html>";
        // A family list that names files, URIs or generic families keeps only the plain names.
        string unsafeFamilies = "<pre style=\"font-family: url(x.ttf), 'C:\\Fonts\\#Evil', monospace, 'D2Coding', Consolas, Arial;"
            + "font-size: 15px; line-height: 22px\">int x = 1;\nreturn x;</pre>";

        PinCodeDocument jb = Assert.IsType<PinCodeDocument>(ClipboardCodeRenderer.TryParse(code, jetBrains));
        Assert.Equal(9.8 * 96 / 72, jb.FontSizeDip!.Value, 6);
        Assert.Equal(18, jb.LineHeightDip);
        Assert.Equal("JetBrains Mono", jb.FontFamily);
        Assert.Equal("#2B2B2B", jb.Background);

        PinCodeDocument vs = Assert.IsType<PinCodeDocument>(ClipboardCodeRenderer.TryParse(code, visualStudio));
        Assert.Equal(13, vs.FontSizeDip);
        Assert.Equal(18, vs.LineHeightDip);
        Assert.Equal("Cascadia Mono", vs.FontFamily);

        PinCodeDocument guarded = Assert.IsType<PinCodeDocument>(ClipboardCodeRenderer.TryParse(code, unsafeFamilies));
        Assert.Equal("D2Coding", guarded.FontFamily);
        Assert.Equal((15.0, 22.0), (guarded.FontSizeDip!.Value, guarded.LineHeightDip!.Value));

        BitmapSource[] pictures = await StaThreadTask.RunAsync(() => new[] { jb, vs, guarded }
            .Select(document => ClipboardCodeRenderer.Render(document)).ToArray(), "other editors test");
        Assert.All(pictures, picture => Assert.True(picture.PixelWidth >= 240 && picture.PixelHeight >= 80));
        Assert.Equal("D2Coding, Consolas", ClipboardCodeRenderer.FontFamilyFor(guarded).Source);
        Assert.Equal(ClipboardCodeRenderer.FontFamilyName, ClipboardCodeRenderer.FontFamilyFor(null).Source);
    }

    [Theory]
    // A part of a block, whose paper is on its pieces; colours with names; a paper that says nothing.
    [InlineData("<span style=\"color: rgb(207, 34, 46); font-family: Menlo, monospace; font-size: 14px; white-space: pre; background-color: rgb(246, 248, 250);\">var</span>"
        + "<span style=\"color: rgb(31, 35, 40); font-family: Menlo, monospace; font-size: 14px; white-space: pre; background-color: rgb(246, 248, 250);\"> count = 1;</span>", "#F6F8FA", "#CF222E")]
    [InlineData("<pre style=\"background: white; color: black\"><span style=\"color: blue\">var</span> count = 1;</pre>", "#FFFFFF", "#0000FF")]
    [InlineData("<pre style=\"background-color: transparent; color: rgb(36, 41, 46)\"><span style=\"color: rgb(215, 58, 73)\">var</span> count = 1;</pre>", "#FFFFFF", "#D73A49")]
    [InlineData("<pre style=\"background-color: transparent; color: rgb(225, 228, 232)\"><span style=\"color: rgb(249, 117, 131)\">var</span> count = 1;</pre>", "#1E1E1E", "#F97583")]
    [InlineData("<pre style=\"background-color: rgb(255, 255, 255); color: rgb(36, 41, 46)\"><a href=\"https://example.com/var\" style=\"color: rgb(215, 58, 73)\">var</a> count = 1;</pre>", "#FFFFFF", "#D73A49")]
    // The words of the page around it, which a browser leaves in some copies.
    [InlineData("<pre style=\"background-color: rgb(255, 255, 255); color: rgb(36, 41, 46)\"><button style=\"color: red\">복사</button><span style=\"color: rgb(215, 58, 73)\">var</span> count = 1;</pre>", "#FFFFFF", "#D73A49")]
    public void TheCodeOfAWebPage_KeepsItsPaperAndColors(string html, string background, string color)
    {
        const string text = "var count = 1;";
        PinCodeDocument code = Assert.IsType<PinCodeDocument>(ClipboardCodeRenderer.TryParse(text, PinHtmlSamples.Clipboard(html)));
        Assert.Equal(text, code.DisplayText);
        Assert.Equal(background, code.Background);
        Assert.Contains(new PinCodeRun(0, 3, color), code.Runs);
    }

    [Fact]
    public void TheCodeOfAWebPage_KeepsLinesThatOnlyAStylePlaces()
    {
        const string html = "<pre style=\"background-color: rgb(40, 44, 52); color: rgb(171, 178, 191)\"><code><span style=\"display: block\">int x = 1;</span>"
            + "<span style=\"display: block\">return x;</span></code></pre>";
        Assert.Equal("int x = 1;\nreturn x;", ClipboardCodeRenderer.TryParse("int x = 1;\r\nreturn x;", html)!.DisplayText);
    }

    [Fact]
    public void TheStylesOfALongCopy_DoNotCostItsColors()
    {
        // A browser repeats some 400 characters of style on every word: 200 lines take more than an editor's copy may have.
        const string style = "font-family: Menlo, monospace; font-size: 14px; white-space: pre; background-color: rgb(40, 44, 52); font-style: normal; font-variant-ligatures: normal; "
            + "font-variant-caps: normal; font-weight: 400; letter-spacing: normal; orphans: 2; text-align: left; text-indent: 0px; text-transform: none; widows: 2; word-spacing: 0px; "
            + "-webkit-text-stroke-width: 0px; text-decoration-thickness: initial; text-decoration-style: initial; text-decoration-color: initial;";
        string html = string.Join("<br>", Enumerable.Range(0, 200).Select(static line => "<span style=\"color: rgb(198, 120, 221); " + style + "\">int</span><span style=\"color: rgb(171, 178, 191); "
            + style + "\"> value" + line + ";</span>"));
        string text = string.Join("\r\n", Enumerable.Range(0, 200).Select(static line => "int value" + line + ";"));
        Assert.True(html.Length > 65_536);
        PinCodeDocument code = Assert.IsType<PinCodeDocument>(ClipboardCodeRenderer.TryParse(text, html));
        Assert.Equal(("#282C34", "#ABB2BF"), (code.Background, code.Foreground));
        Assert.Equal(200, code.Runs.Count(static run => run.Color == "#C678DD"));
        Assert.Equal(200, code.DisplayText.Split('\n').Length);
    }

    [Fact]
    public void CodeWithoutAnyColor_StaysInThoseOfThePin()
    {
        PinCodeDocument code = ClipboardCodeRenderer.TryParse("int x = 1;", "<pre><code>int x = 1;</code></pre>")!;
        Assert.Equal(("#1E1E1E", "#DCDCDC"), (code.Background, code.Foreground));
        Assert.All(code.Runs, static run => Assert.Equal("#DCDCDC", run.Color));
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public async Task WhatIsBehindALine_ReachesFromEdgeToEdgeWithoutGaps(double scale)
    {
        const string text = "a = 1\nb = 2\nc = 3\nd = 4\ne = 5";
        var document = new PinCodeDocument(text, [], "#FFFFFF", "#24292E")
        {
            FontSizeDip = 13, LineHeightDip = 19.5,
            Marks = [new(6, 11, "#FFEBE9", true), new(18, 5, "#DAFBE1", true), new(28, 1, "#FFFF00", false)],
        };
        BitmapSource image = await StaThreadTask.RunAsync(() => ClipboardCodeRenderer.Render(document, scale), "code marks test");
        var pixels = new byte[image.PixelWidth * image.PixelHeight * 4];
        image.CopyPixels(pixels, image.PixelWidth * 4, 0);
        string[] Column(int x) => [.. Enumerable.Range(0, image.PixelHeight).Select(y => (y * image.PixelWidth + x) * 4)
            .Select(at => $"#{pixels[at + 2]:X2}{pixels[at + 1]:X2}{pixels[at]:X2}")];
        // Two lines, one line and the paper around them; each colour begins where the one before it ends.
        string[] left = Column(0);
        Assert.Equal(["#FFFFFF", "#FFEBE9", "#DAFBE1", "#FFFFFF"], left.Where((color, y) => y == 0 || color != left[y - 1]));
        Assert.Equal(left, Column(image.PixelWidth - 1));
        double line = 19.5 * scale;
        Assert.InRange(left.Count(static color => color == "#FFEBE9"), 2 * line - 1, 2 * line + 1);
        Assert.InRange(left.Count(static color => color == "#DAFBE1"), line - 1, line + 1);
        // Behind a word there is no more than the word.
        Assert.Contains(Enumerable.Range(0, pixels.Length / 4), at => pixels[at * 4] == 0 && pixels[at * 4 + 1] == 255 && pixels[at * 4 + 2] == 255);
    }

    [Fact]
    public async Task WhatIsBehindTheLinesBelowTheCut_IsLeftOut()
    {
        string text = string.Join('\n', Enumerable.Repeat("a = 1", 200));
        var document = new PinCodeDocument(text, [], "#FFFFFF", "#24292E") { Marks = [new(text.Length - 5, 5, "#FFEBE9", true), new(text.Length - 1, 1, "#FFFF00", false)] };
        (BitmapSource marked, BitmapSource plain) = await StaThreadTask.RunAsync(() =>
            (ClipboardCodeRenderer.Render(document), ClipboardCodeRenderer.Render(document with { Marks = null })), "code marks test");
        Assert.Equal(Pixels(plain), Pixels(marked));

        static byte[] Pixels(BitmapSource image)
        {
            var pixels = new byte[image.PixelWidth * image.PixelHeight * 4];
            image.CopyPixels(pixels, image.PixelWidth * 4, 0);
            return pixels;
        }
    }

    [Fact]
    public async Task TheMarksOfALongReview_TakeTheWorkOfTheLinesThatShow()
    {
        var text = new StringBuilder();
        var marks = new List<PinCodeMark>();
        for (int line = 0; line < 400; line++)
        {
            int start = text.Length;
            // The third line takes more than one of the picture's.
            text.Append(line == 2 ? string.Concat(Enumerable.Repeat("long 한글 줄 ", 30)) : $"value{line} = {line};").Append('\n');
            marks.Add(new PinCodeMark(start, text.Length - start, line % 2 == 0 ? "#FFEBE9" : "#DAFBE1", IsLine: true));
            marks.Add(new PinCodeMark(start, 4, "#FFFF00", IsLine: false));
        }
        var document = new PinCodeDocument(text.ToString(), [], "#FFFFFF", "#24292E") { Marks = marks };
        (BitmapSource image, long allocated) = await StaThreadTask.RunAsync(() =>
        {
            ClipboardCodeRenderer.Render(document);
            long before = GC.GetAllocatedBytesForCurrentThread();
            return (ClipboardCodeRenderer.Render(document), GC.GetAllocatedBytesForCurrentThread() - before);
        }, "code marks test");
        // Counted in memory rather than time: a layout of all the lines for each mark takes 170 MB.
        Assert.InRange(allocated, 0, 30_000_000);

        var column = new byte[image.PixelHeight * 4];
        image.CopyPixels(new System.Windows.Int32Rect(0, 0, 1, image.PixelHeight), column, 4, 0);
        var bands = new List<(int Blue, int Height)>();
        for (int y = 0; y < image.PixelHeight; y++)
        {
            if (bands.Count > 0 && bands[^1].Blue == column[y * 4]) bands[^1] = (bands[^1].Blue, bands[^1].Height + 1);
            else bands.Add((column[y * 4], 1));
        }
        // The paper, then the colours in turn to the line above the note, and the paper again.
        Assert.Equal((0xFF, ClipboardCodeRenderer.VerticalPaddingDip), bands[0]);
        Assert.Equal(0xFF, bands[^1].Blue);
        (int Blue, int Height)[] lines = [.. bands.Skip(1).SkipLast(1)];
        Assert.All(lines.Index(), line => Assert.Equal(line.Index % 2 == 0 ? 0xE9 : 0xE1, line.Item.Blue));
        Assert.All(lines.Index().Where(static line => line.Index != 2), line => Assert.Equal(23, line.Item.Height));
        Assert.InRange(lines[2].Height, 2 * 23, 5 * 23);
        Assert.Equal(0, lines[2].Height % 23);
        Assert.Equal(35 * 23, lines.Sum(static line => line.Height));
    }

    [Theory]
    [InlineData("<pre><script>different</script></pre>")]
    [InlineData("<!DOCTYPE pre SYSTEM 'https://example.invalid/secret'><pre>hello</pre>")]
    [InlineData("<pre>different</pre>")]
    [InlineData("<pre><span>hello</pre>")]
    public void UnsafeOrMismatchedMarkup_FallsBackToPlainText(string html) =>
        Assert.Null(ClipboardCodeRenderer.TryRender("hello", html));
}
