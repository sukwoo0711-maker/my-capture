using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Pinning;
using MyCapture.App.Threading;
using MyCapture.Core.Pin;
using MyCapture.Platform.Imaging;
using MyCapture.Tests;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>Which of a copy's representations a pin shows when the copy has formatted text.</summary>
public sealed class ClipboardRichTextReaderTests
{
    public static TheoryData<string> Samples => new(PinHtmlSamples.Rich.Select(static sample => sample.Name));

    [Theory]
    [MemberData(nameof(Samples))]
    public async Task FormattedTextIsPinnedWithItsFormatting(string name)
    {
        PinHtmlSample sample = PinHtmlSamples.Rich.Single(item => item.Name == name);
        PinContent content = await ReadAsync(sample.Text, sample.Html);
        Assert.NotNull(content.RichDocument);
        Assert.Equal(PinContentKind.Text, content.Kind);
        // What a version that knows no formatting shows.
        Assert.Equal(PinTextStyle.PlainText, content.TextStyle);
        Assert.Equal(sample.Text, content.OriginalText);
        Assert.True(content.UsesDeviceIndependentPixels);
    }

    [Fact]
    public async Task ATableAloneIsAGridWithItsOwnLook()
    {
        foreach (PinHtmlSample sample in new[] { PinHtmlSamples.WebTable, PinHtmlSamples.ExcelTable, PinHtmlSamples.GoogleSheet })
        {
            PinContent content = await ReadAsync(sample.Text, sample.Html);
            Assert.Equal(PinContentKind.Table, content.Kind);
            Assert.Equal(PinTextStyle.Grid, content.TextStyle);
            Assert.NotNull(content.TableLook);
            Assert.Null(content.RichDocument);
            Assert.Equal(sample.Text, content.OriginalText);
        }
    }

    [Theory]
    // Paragraphs only, in the usual size.
    [InlineData("<p>첫 문단입니다.</p><p>둘째 문단입니다.</p>", "첫 문단입니다.\r\n\r\n둘째 문단입니다.")]
    // Another text than the one a paste would give.
    [InlineData("<p><b>화면에 보이는</b> 글</p>", "붙여 넣으면 나오는 다른 글")]
    // A script or an unknown document gives nothing to show.
    [InlineData("<script>alert(1)</script>", "안내 문구입니다.")]
    public async Task TextWithoutFormattingOfItsOwnStaysPlain(string html, string text)
    {
        PinContent content = await ReadAsync(text, PinHtmlSamples.Clipboard(html));
        Assert.Equal(PinTextStyle.PlainText, content.TextStyle);
        Assert.Null(content.RichDocument);
        Assert.Equal(text, content.OriginalText);
    }

    [Fact]
    public async Task MarkdownSourceIsDrawnAsMarkdownUnlessItsOwnSourceFormattedIt()
    {
        // A chat's copy button gives the Markdown as text and the answer as HTML; an address turned into a link formats nothing.
        const string source = "- 첫째 항목\n- https://example.com/guide";
        PinContent linked = await ReadAsync(source, PinHtmlSamples.Clipboard(
            "<div>- 첫째 항목<br>- <a href=\"https://example.com/guide\">https://example.com/guide</a></div>"));
        Assert.Equal(PinTextStyle.Markdown, linked.TextStyle);
        // Dashes somebody typed into a mail beside bold words are not Markdown.
        PinContent mail = await ReadAsync(PinHtmlSamples.OutlookMail.Text, PinHtmlSamples.OutlookMail.Html);
        Assert.NotNull(mail.RichDocument);
        // The marks of the source itself are only in the plain text of a rendered answer.
        PinContent answer = await ReadAsync("## 순서\n\n1. **태그**를 확인합니다.\n2. 배포합니다.",
            PinHtmlSamples.Clipboard("<h2>순서</h2><ol><li><strong>태그</strong>를 확인합니다.</li><li>배포합니다.</li></ol>"));
        Assert.Equal(PinTextStyle.Markdown, answer.TextStyle);
    }

    [Fact]
    public async Task TheTabsAfterWordsListMarkersMakeNoTable()
    {
        PinContent content = await ReadAsync("1.\t서버를 멈춥니다.\r\n2.\t설정을 바꿉니다.\r\n3.\t다시 켭니다.",
            PinHtmlSamples.Clipboard("<ol><li>서버를 멈춥니다.</li><li>설정을 바꿉니다.</li><li>다시 켭니다.</li></ol>"));
        Assert.Equal(PinContentKind.Text, content.Kind);
        Assert.Equal(PinRichMarker.Number, content.RichDocument!.Blocks[1].Marker);
    }

    [Fact]
    public async Task ATableThatOnlyPlacesTheTextOfAMailIsNoGrid()
    {
        PinContent content = await ReadAsync("배송이 시작되었습니다.\r\n주문하신 상품을 오늘 보냈습니다.",
            PinHtmlSamples.Clipboard("<table><tr><td><p>배송이 시작되었습니다.</p></td></tr><tr><td><p>주문하신 상품을 <b>오늘</b> 보냈습니다.</p></td></tr></table>"));
        Assert.Equal(PinContentKind.Text, content.Kind);
        Assert.NotNull(content.RichDocument);
        Assert.False(content.RichDocument!.HasTable);
    }

    [Fact]
    public async Task ACodeViewLaidOutInATableIsFixedWidthText()
    {
        const string line = "font-family: Consolas, monospace; white-space: pre-wrap;";
        PinContent content = await ReadAsync("var total = 0;\r\ntotal += item.Price;",
            PinHtmlSamples.Clipboard($"<table><tr><td style=\"{line}\">var total = 0;</td></tr><tr><td style=\"{line}\">total += item.Price;</td></tr></table>"));
        Assert.Equal(PinContentKind.Text, content.Kind);
        Assert.Equal(PinTextStyle.PlainText, content.TextStyle);
        Assert.Null(content.RichDocument);
    }

    [Theory]
    // A review of changes, a numbered listing, then paragraphs. The comments of the code are no headings.
    [InlineData("<table style=\"background-color: rgb(255, 255, 255); color: rgb(31, 35, 40)\">", "<tr><td style=\"{0}\">", "</td></tr>", "</table>")]
    [InlineData("<ol style=\"color: rgb(31, 35, 40); background-color: rgb(255, 255, 255)\">", "<li style=\"{0}\">", "</li>", "</ol>")]
    [InlineData("", "<p style=\"color: rgb(31, 35, 40); background-color: rgb(255, 255, 255); margin: 0px; {0}\">", "</p>", "")]
    public async Task ColoredCodeInRowsItemsOrParagraphsIsACodePin(string start, string lineStart, string lineEnd, string end)
    {
        const string source = "# Permissions of the workflow\r\n- issues: write\r\n- pulls: write\r\n# Jobs";
        string[] lines = source.Split("\r\n");
        string html = start + string.Concat(lines.Select(line => lineStart.Replace("{0}", "font-family: Menlo, monospace; font-size: 12px; white-space: pre;", StringComparison.Ordinal)
            + "<span style=\"color: rgb(5, 80, 174)\">" + line[..1] + "</span>" + line[1..] + lineEnd)) + end;
        Assert.True(ClipboardMarkdownRenderer.IsMarkdown(source));
        PinContent content = await ReadAsync(source, PinHtmlSamples.Clipboard(html));
        Assert.Equal((PinContentKind.Text, PinTextStyle.Code), (content.Kind, content.TextStyle));
        Assert.Equal(source, content.OriginalText);
        Assert.Equal("#FFFFFF", content.CodeDocument!.Background);
        Assert.Equal(source.Replace("\r", string.Empty, StringComparison.Ordinal), content.CodeDocument.DisplayText);
    }

    [Fact]
    public async Task ALineBreakInsideACellKeepsTheTableTogether()
    {
        // The plain text spreads the cell over two lines, so its grid would have a row too many.
        PinContent content = await ReadAsync("담당\t할 일\r\n민지\t견적 확인\r\n계약서 검토\r\n수호\t일정 조율",
            PinHtmlSamples.Clipboard("<table><tr><th>담당</th><th>할 일</th></tr><tr><td>민지</td><td>견적 확인<br>계약서 검토</td></tr><tr><td>수호</td><td>일정 조율</td></tr></table>"));
        Assert.Equal(PinContentKind.Text, content.Kind);
        Assert.NotNull(content.RichDocument!.OnlyTable);
    }

    [Fact]
    public async Task MergedCellsStayMergedWhereTheGridWouldLeaveThemEmpty()
    {
        PinContent content = await ReadAsync("구분\t1월\r\n장비\t12\r\n\t4\r\n",
            PinHtmlSamples.Clipboard("<table><tr><td><b>구분</b></td><td><b>1월</b></td></tr><tr><td rowspan=2>장비</td><td>12</td></tr><tr><td>4</td></tr></table>"));
        Assert.Equal(PinContentKind.Text, content.Kind);
        Assert.Equal(2, content.RichDocument!.OnlyTable!.Rows[1].Cells[0].RowSpan);
        Assert.Equal("구분\t1월\r\n장비\t12\r\n\t4\r\n", content.OriginalText);
    }

    [Fact]
    public async Task APinCopiedAndPinnedAgainKeepsItsFormattingBesideItsPicture()
    {
        PinHtmlSample sample = PinHtmlSamples.ConfluencePage;
        PinRichDocument document = PinHtmlReader.Read(sample.Html, sample.Text, PinHtmlSamples.IsInstalled)!;
        PinContent content = await ReadAsync(sample.Text, PinHtmlWriter.WriteClipboard(document), Picture());
        Assert.NotNull(content.RichDocument);
        Assert.Equal(PinHtmlSamples.Describe(document), PinHtmlSamples.Describe(content.RichDocument!));
        Assert.Equal(sample.Text, content.OriginalText);
        // Any other copy with a picture is that picture.
        PinContent picture = await ReadAsync(sample.Text, PinHtmlSamples.SlackMessage.Html, Picture());
        Assert.Null(picture.RichDocument);
    }

    [Fact]
    public async Task TextThatCannotBeDrawnWithItsFormattingIsDrawnPlain()
    {
        PinHtmlSample sample = PinHtmlSamples.SlackMessage;
        ClipboardImageReader.CapturedAttempt captured = await CaptureAsync(sample.Text, sample.Html, null);
        BitmapSource plain = Picture();
        ClipboardImageReader.PinReadAttempt completed = await ClipboardImageReader.CompletePinAttemptAsync(captured, static _ => null,
            (_, isTable) => isTable ? throw new InvalidOperationException() : Task.FromResult(plain),
            static _ => Task.FromResult(ClipboardImageReader.CapturedAttempt.NoImage()),
            renderRichText: static _ => Task.FromException<BitmapSource>(new InvalidOperationException()));
        Assert.Same(plain, completed.Content!.Image);
        Assert.Null(completed.Content.RichDocument);
        Assert.Equal(sample.Text, completed.Content.OriginalText);
    }

    private static async Task<PinContent> ReadAsync(string text, string html, BitmapSource? picture = null)
    {
        ClipboardImageReader.PinReadAttempt completed = await ClipboardImageReader.CompletePinAttemptAsync(
            await CaptureAsync(text, html, picture),
            ClipboardImageReader.TryDecodePngPayload,
            static (source, isTable) => StaThreadTask.RunAsync(() => ClipboardTextRenderer.Render(source, isTable), "clipboard fixture renderer"),
            static _ => Task.FromResult(ClipboardImageReader.CapturedAttempt.NoImage()));
        return Assert.IsType<PinContent>(completed.Content);
    }

    /// <summary>The production capture over an in-memory copy; the system clipboard is neither read nor written.</summary>
    private static Task<ClipboardImageReader.CapturedAttempt> CaptureAsync(string text, string html, BitmapSource? picture) => StaThreadTask.RunAsync(() =>
    {
        var data = new DataObject();
        data.SetText(text, TextDataFormat.UnicodeText);
        data.SetData(DataFormats.Html, html);
        if (picture is not null) data.SetData("PNG", new MemoryStream(ImageCodec.EncodePng(picture)));
        return ClipboardImageReader.CaptureFrom(data, clipboardSequence: 9, static () => null);
    }, "clipboard fixture reader");

    private static BitmapSource Picture()
    {
        BitmapSource picture = BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgra32, null, Enumerable.Repeat((byte)0xFF, 64).ToArray(), 16);
        picture.Freeze();
        return picture;
    }
}
