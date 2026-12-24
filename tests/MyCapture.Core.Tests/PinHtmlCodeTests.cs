using System.Globalization;
using System.Text;
using MyCapture.Core.Pin;
using Xunit;

namespace MyCapture.Core.Tests;

/// <summary>Copies of nothing but code, as browsers write them.</summary>
public sealed class PinHtmlCodeTests
{
    /// <summary>What a browser repeats on every piece when only a part of a block was selected.</summary>
    private const string Piece = "font-family: Menlo, monospace; font-size: 14px; white-space: pre;";

    private static PinCodeDocument? Read(string html, string text) =>
        PinHtmlReader.ReadCode(html, text, static families => string.IsNullOrEmpty(families) ? null : families);

    /// <summary>The paper and the ink; then the text, each part after its colour if that is not the ink; then what is behind it.</summary>
    private static string Describe(string html, string text)
    {
        if (Read(html, text) is not { } code) return "none";
        Assert.True(code.IsValid());
        Assert.True(code.MatchesOriginalText(text));
        var result = new StringBuilder(code.Background).Append(' ').Append(code.Foreground).Append('\n');
        int position = 0;
        foreach (PinCodeRun run in code.Runs)
        {
            result.Append(code.DisplayText, position, run.Start - position);
            if (run.Color != code.Foreground) result.Append('[').Append(run.Color).Append(']');
            result.Append(code.DisplayText, run.Start, run.Length);
            if (run.Color != code.Foreground) result.Append("[/]");
            position = run.Start + run.Length;
        }
        result.Append(code.DisplayText, position, code.DisplayText.Length - position);
        foreach (PinCodeMark mark in code.Marks ?? [])
            result.Append('\n').Append(mark.IsLine ? "= " : "~ ").Append(mark.Color).Append(' ')
                .Append(code.DisplayText.AsSpan(mark.Start, mark.Length).ToString().Replace("\n", "|", StringComparison.Ordinal));
        return result.ToString();
    }

    [Theory]
    // On the block; then on each piece of a part of it.
    [InlineData("<pre style=\"background-color: rgb(246, 248, 250); color: rgb(31, 35, 40)\"><span style=\"color: rgb(207, 34, 46)\">if</span> (ready) x = 1;</pre>",
        "#F6F8FA #1F2328\n[#CF222E]if[/] (ready) x = 1;")]
    [InlineData("<span style=\"color: rgb(207, 34, 46); background-color: rgb(246, 248, 250);" + Piece + "\">if</span>"
        + "<span style=\"color: rgb(31, 35, 40); background-color: rgb(246, 248, 250);" + Piece + "\"> (ready) x = 1;</span>",
        "#F6F8FA #1F2328\n[#CF222E]if[/] (ready) x = 1;")]
    // The other ways to write the same.
    [InlineData("<pre style=\"background: #272822; color: #f8f8f2\"><span style=\"color: #f92672\">if</span> (ready) x = 1;</pre>",
        "#272822 #F8F8F2\n[#F92672]if[/] (ready) x = 1;")]
    [InlineData("<pre style=\"background: white; color: black\"><span style=\"color: blue\">if</span> (ready) x = 1;</pre>",
        "#FFFFFF #000000\n[#0000FF]if[/] (ready) x = 1;")]
    [InlineData("<pre style=\"background-color: oklch(1 0 0); color: oklch(0 0 0)\"><span style=\"color: rgb(207 34 46 / 100%)\">if</span> (ready) x = 1;</pre>",
        "#FFFFFF #000000\n[#CF222E]if[/] (ready) x = 1;")]
    // No paper: dark words were on a light page, light words on a dark one.
    [InlineData("<pre style=\"background-color: transparent; color: rgb(31, 35, 40)\"><span style=\"color: rgb(207, 34, 46)\">if</span> (ready) x = 1;</pre>",
        "#FFFFFF #1F2328\n[#CF222E]if[/] (ready) x = 1;")]
    [InlineData("<pre style=\"color: rgb(212, 212, 212)\"><span style=\"color: rgb(197, 134, 192)\">if</span> (ready) x = 1;</pre>",
        "#1E1E1E #D4D4D4\n[#C586C0]if[/] (ready) x = 1;")]
    // Also where most of them have a colour that does on both.
    [InlineData("<pre style=\"color: rgb(212, 212, 212)\"><span style=\"color: rgb(197, 134, 192)\">if (ready)</span> x = 1;</pre>",
        "#1E1E1E #C586C0\nif (ready)[#D4D4D4] x = 1;[/]")]
    // A tint says nothing about what is below it.
    [InlineData("<pre style=\"background-color: rgba(255, 255, 255, 0.1); color: rgb(230, 230, 230)\"><span style=\"color: rgb(197, 134, 192)\">if</span> (ready) x = 1;</pre>",
        "#353535 #E6E6E6\n[#C586C0]if[/] (ready) x = 1;")]
    public void ThePaperAndTheColors_AreThoseOfThePage(string html, string expected) => Assert.Equal(expected, Describe(html, "if (ready) x = 1;"));

    [Fact]
    public void WordsInLinksAndUnknownElements_KeepTheirColors() => Assert.Equal("#F8F8F8 #24292E\n[#005CC5]print[/]([#999999]x[/])", Describe(
        "<pre style=\"background-color: #f8f8f8; color: #24292e\"><a href=\"https://example.com/print\" style=\"color: #005cc5\">print</a>(<x-name style=\"color: #999\">x</x-name>)</pre>",
        "print(x)"));

    [Theory]
    // Lines that only a style places.
    [InlineData("<pre style=\"background-color: #fff; color: #111\"><code><span style=\"display: block\">a = 1</span><span style=\"display: block\">b = 2</span></code></pre>", "a = 1\r\nb = 2", "a = 1\nb = 2")]
    [InlineData("<div style=\"background-color: #fff; color: #111;" + Piece + "\"><div style=\"display: flex\"><span>a = 1</span></div><div style=\"display: flex\"><span>b = 2</span></div></div>", "a = 1\nb = 2", "a = 1\nb = 2")]
    // Lines of a list, of a table and of paragraphs.
    [InlineData("<ol><li style=\"background-color: #fff; color: #111;" + Piece + "\">a = 1</li><li style=\"background-color: #fff; color: #111;" + Piece + "\">b = 2</li></ol>", "a = 1\nb = 2", "a = 1\nb = 2")]
    [InlineData("<p style=\"background-color: #fff; color: #111;" + Piece + "\">a = 1</p><p style=\"background-color: #fff; color: #111;" + Piece + "\">b = 2</p>", "a = 1\n\nb = 2", "a = 1\n\nb = 2")]
    // The indentation stays, also of the first line; empty lines around the code do not.
    [InlineData("<pre style=\"background-color: #fff; color: #111\">\n\n\tif a:\n\t\treturn&nbsp;b\n\n</pre>", "\r\n\r\n\tif a:\r\n\t\treturn\u00A0b\r\n\r\n", "    if a:\n        return b")]
    [InlineData("<pre style=\"background-color: #fff; color: #111\">a = 1\n\n\nb = 2</pre>", "a = 1\n\n\nb = 2", "a = 1\n\n\nb = 2")]
    public void Lines_AreThoseOfThePlainText(string html, string text, string expected)
    {
        PinCodeDocument code = Assert.IsType<PinCodeDocument>(Read(html, text));
        Assert.Equal(expected, code.DisplayText);
        Assert.Null(code.Marks);
    }

    [Fact]
    public void AReviewOfChanges_KeepsWhatIsBehindItsLines()
    {
        static string Row(string color, string text) => "<tr><td style=\"background-color: " + color + ";" + Piece + "\"><span>" + text + "</span></td></tr>";
        const string text = "schedule:\r\n  issues: write\r\n  pulls: write\r\npermissions: {}\r\njobs:";
        // Of the light theme, where most of the lines are not on the page's colour.
        Assert.Equal("#FFFFFF #1F2328\nschedule:\n  issues: write\n  pulls: write\npermissions: {}\njobs:\n= #FFEBE9   issues: write|  pulls: write\n= #DAFBE1 permissions: {}", Describe(
            "<table style=\"background-color: #fff; color: #1f2328\">" + Row("#fff", "schedule:") + Row("rgb(255, 235, 233)", "  issues: write") + Row("rgb(255, 235, 233)", "  pulls: write")
            + Row("rgb(218, 251, 225)", "permissions: {}") + Row("#fff", "jobs:") + "</table>", text));
        // Of the dark one, with translucent colours.
        Assert.Equal("#0D1117 #F0F6FC\nschedule:\n  issues: write\n  pulls: write\npermissions: {}\njobs:\n= #25181C   issues: write|  pulls: write\n= #12261E permissions: {}", Describe(
            "<table style=\"background-color: rgb(13, 17, 23); color: rgb(240, 246, 252)\">" + Row("rgb(13, 17, 23)", "schedule:") + Row("rgba(248, 81, 73, 0.1)", "  issues: write")
            + Row("rgba(248, 81, 73, 0.1)", "  pulls: write") + Row("rgba(46, 160, 67, 0.15)", "permissions: {}") + Row("rgb(13, 17, 23)", "jobs:") + "</table>", text));
    }

    [Theory]
    // Words, then all words of a line, then an empty line between two lines of one colour.
    [InlineData("<pre style=\"background-color: #fff; color: #111\">a = <span style=\"background-color: #ff0\">old</span> + 1</pre>", "a = old + 1", "~ #FFFF00 old")]
    [InlineData("<pre style=\"background-color: #fff; color: #111\">a = 1\n<span style=\"background-color: #ff0\">b = 2</span>\nc = 3</pre>", "a = 1\nb = 2\nc = 3", "= #FFFF00 b = 2")]
    [InlineData("<pre style=\"background-color: #fff; color: #111\">a = 1\nb = 2\nc = 3\n<div style=\"background-color: #eef\">d = 4\n\ne = 5</div>f = 6</pre>", "a = 1\nb = 2\nc = 3\nd = 4\n\ne = 5\nf = 6", "= #EEEEFF d = 4||e = 5")]
    // A line of a colour with words of another.
    [InlineData("<pre style=\"background-color: #fff; color: #111\">a = 1\nb = 2\n<div style=\"background-color: #dafbe1\">c = <span style=\"background-color: #aceebb\">3</span>;</div></pre>", "a = 1\nb = 2\nc = 3;", "= #DAFBE1 c = 3;\n~ #ACEEBB 3")]
    public void WhatIsBehindTheCode_IsTheLineOrItsWords(string html, string text, string expected) =>
        Assert.Equal("#FFFFFF #111111\n" + text + "\n" + expected, Describe(html, text));

    [Theory]
    // The colour of the page itself, then one for a page of another theme.
    [InlineData("<pre style=\"background-color: #282a36; color: #f8f8f2\"><span style=\"color: #282a36\">if</span> (ready) x = 1;</pre>", "#282A36 #F8F8F2\nif (ready) x = 1;")]
    [InlineData("<pre style=\"color: rgb(212, 212, 212)\"><span style=\"color: rgb(20, 20, 20)\">if</span> (ready) x = 1;</pre>", "#1E1E1E #D4D4D4\nif (ready) x = 1;")]
    // On a colour of its own, where the usual one cannot be read either.
    [InlineData("<pre style=\"background-color: #fff; color: #24292e\"><span style=\"background-color: #24292e; color: #24292e\">if</span> (ready) x = 1;</pre>",
        "#FFFFFF #24292E\n[#FFFFFF]if[/] (ready) x = 1;\n~ #24292E if")]
    public void WordsThatCannotBeRead_GetAColorThatCan(string html, string expected) => Assert.Equal(expected, Describe(html, "if (ready) x = 1;"));

    [Theory]
    [InlineData("font-size: 13px; line-height: 20px", 13.0, 20.0)]
    [InlineData("font-size: 14px; line-height: 1.5", 14.0, 21.0)]
    [InlineData("font-size: 10pt; line-height: 150%", 13.33, 20.0)]
    [InlineData("font-size: 14px", 14.0, 19.0)]
    [InlineData("font-size: 14px; line-height: normal", 14.0, 19.0)]
    // Lines that would lie over each other, or stand too far apart.
    [InlineData("font-size: 14px; line-height: 8px", 14.0, 19.0)]
    [InlineData("font-size: 14px; line-height: 200px", 14.0, 19.0)]
    // A size for reading from afar leaves everything to the pin.
    [InlineData("font-size: 60px; line-height: 70px", null, null)]
    public void SizeAndLineHeight_FollowThePageWithinReason(string style, double? size, double? lineHeight)
    {
        PinCodeDocument code = Read("<pre style=\"background-color: #fff; color: #111; font-family: Menlo; " + style + "\">a = 1\nb = 2</pre>", "a = 1\nb = 2")!;
        Assert.Equal(size, code.FontSizeDip is { } own ? Math.Round(own, 2) : null);
        Assert.Equal(lineHeight, code.LineHeightDip);
        Assert.Equal(size is null ? null : "Menlo", code.FontFamily);
    }

    [Theory]
    // Text that names a command; code with more around it.
    [InlineData("<p style=\"color: #111\">먼저 <code>npm install</code>을 실행합니다.</p>", "먼저 npm install을 실행합니다.")]
    [InlineData("<h3 style=\"color: #111\">처음 쓰는 예제</h3><pre style=\"color: #111\">a = 1</pre>", "처음 쓰는 예제\n\na = 1")]
    // Nothing about colours, which the pin then chooses.
    [InlineData("<pre><code>a = 1</code></pre>", "a = 1")]
    // Another text than the one a paste gives.
    [InlineData("<pre style=\"color: #111\">a = 1</pre>", "b = 2")]
    [InlineData("<script>a = 1</script>", "a = 1")]
    [InlineData("", "a = 1")]
    [InlineData("<pre style=\"color: #111\"> </pre>", " ")]
    public void WhatIsNotCodeInColors_GivesNone(string html, string text) => Assert.Null(Read(html, text));

    [Fact]
    public void ATableOfCode_StaysATable() => Assert.Null(Read("<table style=\"color: #111;" + Piece
        + "\"><tr><td>int</td><td>count</td></tr><tr><td>char</td><td>name</td></tr></table>", "int\tcount\r\nchar\tname"));

    [Fact]
    public void MarkedWordsAlone_AreReadLikeAnyOther()
    {
        // Every word is marked, so none says what the page looks like.
        PinCodeDocument code = Read("<pre><mark style=\"background-color: #ff0; color: #111\">a = 1</mark></pre>", "a = 1")!;
        Assert.Equal("a = 1", code.DisplayText);
        Assert.Equal("#FFFF00", Assert.Single(code.Marks!).Color);
    }

    [Fact]
    public void OnlyColorsMakeCodeMoreThanPlainText()
    {
        const string text = "a = 1";
        Assert.False(Read("<pre style=\"background-color: #fff; color: #111\">a = 1</pre>", text)!.HasColors);
        Assert.True(Read("<pre style=\"background-color: #111; color: #eee\">a = 1</pre>", text)!.HasColors);
        Assert.True(Read("<pre style=\"background-color: #fff; color: #111\">a = <span style=\"color: #00f\">1</span></pre>", text)!.HasColors);
        Assert.True(Read("<pre style=\"background-color: #fff; color: #111\">a = <span style=\"background-color: #ff0\">1</span></pre>", text)!.HasColors);
    }

    [Fact]
    public void InputBeyondTheLimits_GivesNone()
    {
        const string start = "<pre style=\"background-color: #fff; color: #111\">";
        string longest = new('x', PinCodeDocument.MaxOriginalTextLength);
        Assert.NotNull(Read(start + longest + "</pre>", longest));
        Assert.Null(Read(start + longest + "x</pre>", longest + "x"));
        Assert.Null(Read(start + "x</pre>" + new string(' ', PinRichDocument.MaxHtmlLength), "x"));
        // More changes of colour than a pin keeps.
        string colors = string.Concat(Enumerable.Range(0, PinCodeDocument.MaxRunCount + 1).Select(static index =>
            "<b style=\"color: #" + (index % 2 == 0 ? "00a" : "a00") + "\">" + (char)('a' + index % 26) + "</b>"));
        string letters = string.Concat(Enumerable.Range(0, PinCodeDocument.MaxRunCount + 1).Select(static index => ((char)('a' + index % 26)).ToString(CultureInfo.InvariantCulture)));
        Assert.Null(Read(start + colors + "</pre>", letters));
    }
}
