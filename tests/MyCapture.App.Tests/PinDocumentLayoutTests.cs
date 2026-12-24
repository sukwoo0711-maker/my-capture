using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Pinning;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>The width, the lines and the table columns of a document pin, and its selectable document (F2).</summary>
public sealed class PinDocumentLayoutTests
{
    private const string Korean = "고객이 결제를 마치면 주문 상태는 **결제 확인**으로 바뀌고, 재고가 부족하면 `stock-alert` 채널로 담당자에게 알림이 갑니다. "
        + "알림을 받은 담당자는 두 시간 안에 [대체 상품](https://example.com/items)을 제안하거나 환불을 진행해야 합니다.";

    [Fact]
    public void ADocumentIsAsWideAsItsLongestLineUpToTheReadingWidth() => StaTestHost.Run(() =>
    {
        double note = Width("- 우유\n- 식빵"), schedule = Width("| 날짜 | 할 일 |\n| --- | --- |\n| 2026-01-05 | 재고 조사와 소방 점검 |"), text = Width(Korean);
        Assert.Equal(240, note);
        Assert.InRange(schedule, 280, 420);
        Assert.Equal(640, text);
        // The picture is that wide at every scale.
        Assert.Equal(schedule, ClipboardMarkdownRenderer.Render("| 날짜 | 할 일 |\n| --- | --- |\n| 2026-01-05 | 재고 조사와 소방 점검 |").PixelWidth);
    });

    [Theory]
    [InlineData(Korean)]
    // Substitute glyphs, among them an emoji wider than the reading font's syllables.
    [InlineData("숙소는 품질이 좋은 곳으로 😀 다시 찾습니다 漢字 → ☎ 02-123-4567 ✅ 확인한 뒤에 예약을 마치고 ① 담당자와 ② 고객에게 각각 알려 주십시오 ♀♂ 그리고 마지막으로 기록을 남깁니다.")]
    [InlineData("- 첫 항목은 짧습니다.\n- 두 번째 항목은 한 줄에 다 들어가지 않을 만큼 길어서 다음 줄로 넘어가야 하고 그때 낱말이 가운데에서 끊기면 읽기가 불편합니다.")]
    [InlineData("> 인용한 글도 한 줄에 다 들어가지 않을 만큼 길면 다음 줄로 넘어가야 하고 그때 낱말이 가운데에서 끊기면 읽기가 불편합니다.")]
    public void KoreanLinesEndBetweenWords(string source) => StaTestHost.Run(() =>
    {
        FlowDocument document = ClipboardMarkdownRenderer.CreateDocument(source);
        string text = Text(document);
        PinDocumentLayout.Fit(document, 640);
        LineBreak[] wraps = Descendants(document).OfType<LineBreak>().ToArray();
        Assert.NotEmpty(wraps);
        Assert.All(wraps, wrap => Assert.Equal(" ", wrap.Tag));
        // WPF, which would break between any two syllables, adds no lines of its own.
        document.Background = null;
        DocumentPaginator paginator = ((IDocumentPaginatorSource)document).DocumentPaginator;
        paginator.PageSize = new Size(640, 8_192);
        using DocumentPage page = paginator.GetPage(0);
        Assert.Equal(Descendants(document).OfType<Paragraph>().Count() + wraps.Length, Lines(page.Visual));
        // The wraps are not part of the text.
        Assert.Equal(text, PinDocumentLayout.TextOf(new TextRange(document.ContentStart, document.ContentEnd)));
    });

    [Fact]
    public void ACopyAcrossAWrapHasTheSpaceItHides() => StaTestHost.Run(() =>
    {
        FlowDocument document = ClipboardMarkdownRenderer.CreateDocument(Korean);
        PinDocumentLayout.Fit(document, 400);
        LineBreak wrap = Descendants(document).OfType<LineBreak>().First();
        TextPointer before = wrap.ElementStart.GetPositionAtOffset(-3)!, after = wrap.ElementEnd.GetPositionAtOffset(3)!;
        string copied = PinDocumentLayout.TextOf(new TextRange(before, after));
        Assert.DoesNotContain('\n', copied);
        Assert.Single(copied, ' ');
        Assert.Contains(copied, Korean.Replace("**", "").Replace("`", ""), StringComparison.Ordinal);
    });

    [Fact]
    public void AWideTableKeepsItsShortColumnsAndWordsWhole() => StaTestHost.Run(() =>
    {
        FlowDocument document = ClipboardMarkdownRenderer.CreateDocument("| 항목 | 설명 | 기본값 |\n| --- | --- | --- |\n"
            + "| `timeout` | 서버가 응답하지 않을 때 기다리는 시간입니다. 0이면 기다리지 않고 바로 실패로 처리하며 다시 시도하지 않습니다. | 30초 |");
        Assert.Equal(640, PinDocumentLayout.PageWidth(document));
        PinDocumentLayout.Fit(document, 640);
        Table table = Assert.IsType<Table>(document.Blocks.FirstBlock);
        double[] widths = table.Columns.Select(column => column.Width.Value).ToArray();
        Assert.InRange(widths.Sum(), 580, 592);
        Assert.True(widths[1] > 4 * widths[2], string.Join(" ", widths));
        TableCell[] cells = table.RowGroups[0].Rows[1].Cells.ToArray();
        Assert.Empty(Descendants(cells[0]).OfType<LineBreak>());
        Assert.NotEmpty(Descendants(cells[1]).OfType<LineBreak>());
        Assert.Empty(Descendants(cells[2]).OfType<LineBreak>());
    });

    [Theory]
    // The words of the last column leave less than the others want.
    [InlineData("| 항목 | 하는 일 | 위치 |\n| --- | --- | --- |\n| 캡처 저장 위치 | 캡처한 그림을 저장하는 폴더 | `C:\\Users\\Public\\Pictures\\MyCapture\\captures` |", true)]
    [InlineData("| 이름 | 하는 일을 짧게 적은 말 | 위치 |\n| --- | --- | --- |\n| MYCAPTURE_TEST_DESKTOP | 작은 화면을 흉내 냅니다 | src/MyCapture.App/Diagnostics |", true)]
    // Not even the longest words fit beside each other.
    [InlineData("| 번호 | 이름 | 주소 |\n| --- | --- | --- |\n| 1 | 안내 문서 | https://example.com/redirect?target=aHR0cHM6Ly9leGFtcGxlLmNvbS8aHR0cHM6Ly9leGFtcGxlLmNvbS8aHR0cHM6Ly9leGFtcGxlLmNvbS8aHR0cHM6Ly9leGFtcGxlLmNvbS8aHR0cHM6Ly9leGFtcGxlLmNvbS8 |", false)]
    [InlineData("| 시험 | 까닭 |\n| --- | --- |\n| MyCapture.App.Tests.PinDocumentLayoutTests.AWideTableKeepsItsShortColumnsAndWordsWhole | MyCapture.App.Pinning.PinDocumentLayout.ShareWidth.IndexOutOfRangeException |", false)]
    public void ATableWithLongWordsEndsInsideThePage(string source, bool wordsStayWhole) => StaTestHost.Run(() =>
    {
        foreach (string quoted in new[] { "", "인용한 표입니다." })
        {
            FlowDocument document = ClipboardMarkdownRenderer.CreateDocument(source);
            double inside = 592;
            if (quoted.Length > 0)
            {
                Table inner = Assert.IsType<Table>(document.Blocks.FirstBlock);
                document.Blocks.Remove(inner);
                document.Blocks.Add(PinDocumentStyle.Markdown.Quote([new Paragraph(new Run(quoted)), inner]));
                inside -= 15;
            }
            PinDocumentLayout.Fit(document, 640);
            Table table = Descendants(document).OfType<Table>().Single();
            double[] widths = table.Columns.Select(static column => column.Width.Value).ToArray();
            Assert.InRange(widths.Sum(), inside - 12, inside);
            // Each column has its cells' own margins and a word of two syllables.
            Assert.All(widths, width => Assert.True(width >= 45, string.Join(" ", widths)));
            if (!wordsStayWhole || quoted.Length > 0) continue;
            // As many lines as spaces: no word goes on in the next line.
            Assert.All(Descendants(table).OfType<LineBreak>(), static wrap => Assert.Equal(" ", wrap.Tag));
        }
        foreach (double scale in new[] { 1, 1.5, 2 })
        {
            BitmapSource picture = ClipboardMarkdownRenderer.Render(source, scale);
            var row = new byte[picture.PixelWidth * 4];
            // Through the first row: paper, the line at the left, and the line at the right with the paper after it.
            picture.CopyPixels(new Int32Rect(0, (int)(36 * scale), picture.PixelWidth, 1), row, row.Length, 0);
            int last = Enumerable.Range(0, picture.PixelWidth).Last(x => row[x * 4] != row[0]);
            Assert.InRange(last / scale, 24 + 580 - 2, 24 + 592 + 1);
        }
    });

    [Fact]
    public void NumbersEndAtTheRightUnlessTheTableSaysOtherwise() => StaTestHost.Run(() =>
    {
        const string rows = "| 2026-01-05 | 0 | 1,200 | 5 | 9 |\n| 2026-01-12 | -120,000 | 3.5% | 12 | 10 |";
        Table table = Assert.IsType<Table>(ClipboardMarkdownRenderer.CreateDocument("| 날짜 | 비용 | 비율 | 왼쪽 | 가운데 |\n| --- | --- | ---: | :--- | :---: |\n" + rows).Blocks.FirstBlock);
        TextAlignment[] expected = [TextAlignment.Left, TextAlignment.Right, TextAlignment.Right, TextAlignment.Left, TextAlignment.Center];
        Assert.All(table.RowGroups[0].Rows, row => Assert.Equal(expected, row.Cells.Select(cell => ((Paragraph)cell.Blocks.FirstBlock).TextAlignment)));
        // Digits of one width, so they line up.
        Assert.Equal(FontNumeralAlignment.Tabular, Typography.GetNumeralAlignment(table.RowGroups[0].Rows[1].Cells[1].Blocks.FirstBlock));
    });

    [Fact]
    public void ACodeBlockEndsAtItsLastLine() => StaTestHost.Run(() =>
    {
        FlowDocument document = ClipboardMarkdownRenderer.CreateDocument("```text\r\n첫 줄\r\n둘째 줄\r\n```");
        Paragraph code = Assert.IsType<Paragraph>(document.Blocks.FirstBlock);
        Assert.Equal("첫 줄\r\n둘째 줄\r\n", code.Tag);
        Assert.Equal("첫 줄\r\n둘째 줄", Assert.IsType<Run>(code.Inlines.FirstInline).Text);
    });

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1.5, 1)]
    [InlineData(1.5, 2)]
    [InlineData(2, 1)]
    public void TheSelectionDrawsThePicturesGlyphsInTheirPlaces(double scale, double zoom) => StaTestHost.Run(() =>
    {
        string original = "## 배포 절차\n" + Korean + "\n1. 태그를 확인합니다.\n   - 0x1F 1280x720 --> !=\n\n> 되돌리기는 5분 안에 끝나야 합니다.\n\n"
            + "```text\ngit push origin v7.1.0\n```\n---\n| 날짜 | 비용 |\n| --- | ---: |\n| 2026-01-05 | 1,450,000 |\n\n- [x] 확인\n- [ ] 배포";
        PinContent content = PinContent.FromMarkdown(ClipboardMarkdownRenderer.Render(original), original);
        double moved = PinSelectionComparison.MovedInk(content, scale, zoom, out PinTextSelectionView view);
        Assert.True(moved < 0.02, $"{100 * moved:0.0}% of the ink is elsewhere in the selection.");
        view.SelectAll();
        Assert.Equal(original, view.SelectedOriginalText);
    });

    private static double Width(string source) => PinDocumentLayout.PageWidth(ClipboardMarkdownRenderer.CreateDocument(source));

    private static string Text(FlowDocument document) => new TextRange(document.ContentStart, document.ContentEnd).Text;

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent) =>
        LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>().SelectMany(child => Descendants(child).Prepend(child));

    private static int Lines(DependencyObject visual) => (visual.GetType().Name == "LineVisual" ? 1 : 0)
        + Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(visual)).Sum(index => Lines(VisualTreeHelper.GetChild(visual, index)));
}
