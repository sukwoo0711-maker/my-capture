using System.Text;
using System.Text.Json;
using MyCapture.Core.Pin;
using Xunit;

namespace MyCapture.Core.Tests;

public sealed class PinRichDocumentTests
{
    private static PinRichBlock Paragraph(params PinRichRun[] runs) => new(PinRichBlockKind.Paragraph, runs);

    /// <summary>One document with everything a pin can show.</summary>
    private static readonly PinRichDocument Everything = new(
    [
        new(PinRichBlockKind.Heading, [new("제목 <1> & \"인용\"") { Color = "#FF7B72" }]) { Level = 2, Alignment = PinRichAlignment.Center },
        Paragraph(new("앞  두 칸\t탭\n둘째 줄 "), new("굵게") { Style = PinRichTextStyle.Bold }, new(" 기울임") { Style = PinRichTextStyle.Italic },
            new("밑줄취소") { Style = PinRichTextStyle.Underline | PinRichTextStyle.Strikethrough, Size = 1.4 },
            new("링크") { Link = "https://example.com/?a=1&b=%22", Style = PinRichTextStyle.Underline }, new("위") { Style = PinRichTextStyle.Superscript },
            new("아래") { Style = PinRichTextStyle.Subscript }, new("code") { Style = PinRichTextStyle.Monospace, Background = "#1F232A", Size = 0.85 },
            new("숨은 밑줄 링크") { Link = "https://example.com/", Color = "#4493F8" }),
        Paragraph(new PinRichRun("안내")) with { Background = "#121D2F" },
        Paragraph(new PinRichRun("인용")) with { Quote = 1 },
        Paragraph(new PinRichRun("안쪽 인용")) with { Quote = 2 },
        Paragraph(new PinRichRun("항목")) with { Indent = 1, Marker = PinRichMarker.Bullet },
        Paragraph(new PinRichRun("항목의 둘째 문단")) with { Indent = 1 },
        Paragraph(new PinRichRun("안쪽")) with { Indent = 2, Marker = PinRichMarker.LowerLetter, Number = 3 },
        Paragraph(new PinRichRun("다음")) with { Indent = 2, Marker = PinRichMarker.LowerLetter, Number = 4 },
        Paragraph(new PinRichRun("건너뜀")) with { Indent = 2, Marker = PinRichMarker.LowerLetter, Number = 9 },
        Paragraph(new PinRichRun("로마")) with { Indent = 2, Marker = PinRichMarker.UpperRoman, Number = 1 },
        Paragraph(new PinRichRun("끝냄")) with { Indent = 1, Marker = PinRichMarker.Checked },
        Paragraph(new PinRichRun("남음")) with { Indent = 1, Marker = PinRichMarker.Unchecked },
        Paragraph(new PinRichRun("이름표")) with { Indent = 1, Marker = PinRichMarker.Label, Label = "가." },
        Paragraph(new PinRichRun("깊은 항목")) with { Indent = 4, Marker = PinRichMarker.Number, Number = 12 },
        new(PinRichBlockKind.Rule, []),
        new(PinRichBlockKind.Code, [new("\n  if (a < b)\n"), new("    return \"x\";") { Color = "#A5D6FF" }]) { Background = "#151B23" },
        new(PinRichBlockKind.Table, [])
        {
            Table = new PinRichTable(
            [
                new([new([new("항목")]) { IsHeader = true, Background = "#151B23" }, new([new("값")]) { IsHeader = true, Alignment = PinRichAlignment.Right }]),
                new([new([new("여러 줄\n• 하나\n2. 둘")]), new([new("1,234") { Style = PinRichTextStyle.Bold }]) { Alignment = PinRichAlignment.Right, RowSpan = 2 }]),
                new([new([])]),
                new([new([new("넓은 칸")]) { ColumnSpan = 2 }]),
            ]),
        },
    ])
    {
        Background = "#0D1117",
        Foreground = "#F0F6FC",
        FontSizeDip = 14.67,
        FontFamily = "맑은 고딕",
    };

    private static string TextOf(PinRichDocument document) => string.Join('\n', document.Blocks.Select(static block =>
        block.Table is null ? string.Concat(block.Runs.Select(static run => run.Text))
            : string.Join('\n', block.Table.Rows.Select(static row => string.Join('\t', row.Cells.Select(static cell => string.Concat(cell.Runs.Select(static run => run.Text))))))));

    [Theory]
    [InlineData("https://example.com/spec", "https://example.com/spec", false)]
    [InlineData("example.com/spec", "https://example.com/spec", false)]
    [InlineData("https://example.com/a-lon\u2026", "https://example.com/a-long-page-name", false)]
    [InlineData("사양서", "https://example.com/spec", true)]
    public void AnAddressTurnedIntoALink_IsNoFormattedPart(string text, string link, bool expected)
    {
        var document = new PinRichDocument([Paragraph(new PinRichRun("여기서 봅니다. "), new PinRichRun(text) { Link = link, Color = "#1155CC", Style = PinRichTextStyle.Underline })]);
        Assert.Equal(expected, document.HasFormattedParts);
        // The link itself is still worth showing.
        Assert.True(document.HasFormatting);
    }

    [Fact]
    public void OneMarkedPart_MakesAFormattedText()
    {
        static PinRichDocument With(PinRichBlock block) => new([Paragraph(new PinRichRun("앞 문단")), block]);
        PinRichBlock plain = Paragraph(new PinRichRun("글"));
        Assert.False(With(plain).HasFormattedParts);
        Assert.False(With(plain).HasFormatting);
        foreach (PinRichBlock block in new[]
        {
            plain with { Kind = PinRichBlockKind.Heading, Level = 2 }, plain with { Quote = 1 }, plain with { Marker = PinRichMarker.Bullet, Indent = 1 },
            plain with { Alignment = PinRichAlignment.Center }, plain with { Background = "#FFF2CC" },
            Paragraph(new PinRichRun("글") { Style = PinRichTextStyle.Bold }), Paragraph(new PinRichRun("글") { Color = "#C00000" }),
            Paragraph(new PinRichRun("글") { Background = "#FFFF00" }), Paragraph(new PinRichRun("글") { Size = 0.8 }),
        })
        {
            Assert.True(With(block).HasFormattedParts, block.ToString());
            Assert.True(With(block).HasFormatting, block.ToString());
        }
    }

    [Fact]
    public void WrittenHtml_ReadsBackAsTheSameDocument()
    {
        Assert.True(Everything.IsValid());
        string html = PinHtmlWriter.WriteClipboard(Everything);
        Assert.True(PinHtmlReader.IsPin(html));
        PinRichDocument? again = PinHtmlReader.Read(html, TextOf(Everything), PinHtmlSamples.IsInstalled);
        Assert.NotNull(again);
        Assert.Equal(PinHtmlSamples.Describe(Everything), PinHtmlSamples.Describe(again));
        Assert.Equal(PinHtmlSamples.Json(Everything), PinHtmlSamples.Json(again));
    }

    [Fact]
    public void EverySample_ReadsBackFromWhatItsPinWrites()
    {
        foreach (PinHtmlSample sample in PinHtmlSamples.Rich)
        {
            PinRichDocument document = PinHtmlReader.Read(sample.Html, sample.Text, PinHtmlSamples.IsInstalled)!;
            string html = PinHtmlWriter.WriteClipboard(document);
            Assert.False(PinHtmlReader.IsPin(sample.Html));
            // The words that name a file, a class or the page are gone with the markup.
            Assert.DoesNotContain("class=", html, StringComparison.Ordinal);
            Assert.DoesNotContain("SourceURL", html, StringComparison.Ordinal);
            Assert.DoesNotContain("<img", html, StringComparison.Ordinal);
            Assert.Equal(PinHtmlSamples.Json(document), PinHtmlSamples.Json(PinHtmlReader.Read(html, sample.Text, PinHtmlSamples.IsInstalled)));
        }
    }

    [Fact]
    public void ClipboardOffsets_CountUtf8Bytes()
    {
        string html = PinHtmlWriter.WriteClipboard(Everything);
        byte[] bytes = Encoding.UTF8.GetBytes(html);
        string Slice(string first, string last) => Encoding.UTF8.GetString(bytes[Offset(first)..Offset(last)]);
        int Offset(string name) => int.Parse(html.AsSpan(html.IndexOf(name + ":", StringComparison.Ordinal) + name.Length + 1, 10), System.Globalization.CultureInfo.InvariantCulture);
        Assert.StartsWith("<html>", Slice("StartHTML", "EndHTML"), StringComparison.Ordinal);
        Assert.EndsWith("</html>", Slice("StartHTML", "EndHTML"), StringComparison.Ordinal);
        Assert.StartsWith("<div data-mycapture-pin=\"1\"", Slice("StartFragment", "EndFragment"), StringComparison.Ordinal);
        Assert.EndsWith("</div>", Slice("StartFragment", "EndFragment"), StringComparison.Ordinal);
    }

    [Fact]
    public void SavedDocument_KeepsEverythingAndIsCompact()
    {
        string json = JsonSerializer.Serialize(Everything);
        PinRichDocument? restored = JsonSerializer.Deserialize<PinRichDocument>(json);
        Assert.NotNull(restored);
        Assert.Equal(PinHtmlSamples.Describe(Everything), PinHtmlSamples.Describe(restored));
        Assert.Equal(json, JsonSerializer.Serialize(restored));
        Assert.Contains("제목", json, StringComparison.Ordinal);
        Assert.DoesNotContain("null", json, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', json);
        Assert.InRange(Everything.EstimatedBytes, 1000, 20_000);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"text\"")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"blocks":[],"background":"#FFFFFF","foreground":"#000000","fontSizeDip":16}""")]
    [InlineData("""{"blocks":[{"runs":[{"text":"글"}]}],"background":"red","foreground":"#000000","fontSizeDip":16}""")]
    [InlineData("""{"blocks":[{"runs":[{"text":"글"}]}],"background":"#FFFFFF","foreground":"#000000","fontSizeDip":160}""")]
    [InlineData("""{"blocks":[{"kind":99,"runs":[{"text":"글"}]}],"background":"#FFFFFF","foreground":"#000000","fontSizeDip":16}""")]
    [InlineData("""{"blocks":[{"kind":"Paragraph","runs":[{"text":"글"}]}],"background":"#FFFFFF","foreground":"#000000","fontSizeDip":16}""")]
    [InlineData("""{"blocks":[{"runs":[{"text":"글","link":"file:///C:/a.exe"}]}],"background":"#FFFFFF","foreground":"#000000","fontSizeDip":16}""")]
    [InlineData("""{"blocks":[{"runs":[null]}],"background":"#FFFFFF","foreground":"#000000","fontSizeDip":16}""")]
    [InlineData("""{"blocks":[{"kind":4,"runs":[]}],"background":"#FFFFFF","foreground":"#000000","fontSizeDip":16}""")]
    [InlineData("""{"blocks":[{"runs":[{"text":"글"}]},{"kind":4,"runs":[],"table":{"rows":[{"cells":[]}]}}],"background":"#FFFFFF","foreground":"#000000","fontSizeDip":16}""")]
    public void UnreadableSavedDocument_IsNone(string json) => Assert.Null(JsonSerializer.Deserialize<PinRichDocument>(json));

    [Fact]
    public void SavedDocument_IgnoresPropertiesOfALaterVersion()
    {
        const string json = """{"later":{"a":[1]},"blocks":[{"later":true,"runs":[{"text":"글","later":1}]}],"background":"#FFFFFF","foreground":"#000000","fontSizeDip":16}""";
        Assert.Equal("글\n", PinHtmlSamples.Describe(JsonSerializer.Deserialize<PinRichDocument>(json)!));
    }

    [Theory]
    [InlineData("항목 하나", true)]
    [InlineData("• 항목 하나", true)]
    [InlineData("1.\t항목 하나", true)]
    [InlineData("- [ ] 항목 하나", true)]
    [InlineData("(가)항목 하나", true)]
    [InlineData("  항목\r\n하나\u200B ", true)]
    [InlineData("항목 둘", false)]
    [InlineData("항목", false)]
    [InlineData("항목 하나 더", false)]
    [InlineData("꽤 긴 앞글이 있는 항목 하나", false)]
    [InlineData(null, false)]
    public void OriginalText_MayDifferOnlyInSpacesAndMarkers(string? text, bool expected) =>
        Assert.Equal(expected, new PinRichDocument([Paragraph(new PinRichRun("항목 하나")) with { Indent = 1, Marker = PinRichMarker.Bullet }]).MatchesOriginalText(text));
}
