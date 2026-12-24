using System.Windows;
using System.Windows.Documents;
using MyCapture.App.Pinning;
using MyCapture.Core.Pin;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>Copies of what is selected in a document pin (F2) with tables whose cells have more than one line.</summary>
public sealed partial class PinTextSelectionViewTests
{
    private const string Wrapped = "고객이 결제를 마치면 주문 상태는 결제 확인으로 바뀌고 재고가 부족하면 담당자에게 알림이 갑니다 그리고 다음 날 다시 확인합니다";
    private const string WrappedToo = "알림을 받은 담당자는 두 시간 안에 대체 상품을 제안하거나 환불을 진행하고 그 결과를 고객에게 알린 다음 기록을 남겨야 합니다";
    private const string Rows = "이름\t설명\t값\r\n가나\t" + Wrapped + "\t11\r\n다라\t짧은 말\t22\r\n마바\t" + WrappedToo + "\t33\r\n";

    [Theory]
    // With text outside the table, whole rows are selected.
    [InlineData("문단입니다", "다라", "문단입니다.\r\n이름\t설명\t값\r\n가나\t" + Wrapped + "\t11\r\n다라\t짧은 말\t22\r\n")]
    [InlineData("알림을 받은", "뒤따르는", "마바\t" + WrappedToo + "\t33\r\n뒤따르는")]
    [InlineData("앞선", "둘째", "앞선 문단입니다.\r\n" + Rows + "뒤따르는 문단입니다.\r\n1.\t첫째 항목\r\n2.\t둘째")]
    // Inside the table, the cells between the ends.
    [InlineData("가나", "고객이", "가나\t" + Wrapped)]
    [InlineData("고객이", "짧은", Wrapped + "\r\n짧은 말")]
    [InlineData("다라", "알림을 받은", "다라\t짧은 말\r\n마바\t" + WrappedToo)]
    [InlineData("이름", "33", Rows)]
    // Inside a cell, the letters themselves.
    [InlineData("결제를", "날 다시", "결제를 마치면 주문 상태는 결제 확인으로 바뀌고 재고가 부족하면 담당자에게 알림이 갑니다 그리고 다음 날 다시")]
    public void ACopyOverATableHasEachCellOnce(string first, string last, string expected) => StaTestHost.Run(() =>
    {
        const string original = "앞선 문단입니다.\n\n| 이름 | 설명 | 값 |\n| --- | --- | --- |\n| 가나 | " + Wrapped + " | 11 |\n| 다라 | 짧은 말 | 22 |\n| 마바 | "
            + WrappedToo + " | 33 |\n\n뒤따르는 문단입니다.\n\n1. 첫째 항목\n2. 둘째 항목";
        var view = new PinTextSelectionView(PinContent.FromMarkdown(ClipboardMarkdownRenderer.Render(original), original));
        FlowDocument document = view.MarkdownBox!.Document;
        Assert.Equal(2, Elements(document).OfType<LineBreak>().Count());
        view.MarkdownBox.Selection.Select(Place(document, first, end: false), Place(document, last, end: true));
        Assert.Equal(expected, view.SelectedOriginalText);
    });

    [Theory]
    [InlineData("표입니다", "여름", "표입니다.\r\n" + Wrapped + "\t봄\t10\r\n여름\t20\r\n")]
    [InlineData("봄", "합계", Wrapped + "\t봄\r\n여름\r\n합계")]
    [InlineData("봄", "여름", "봄\r\n여름")]
    [InlineData("여름", "끝", "여름\t20\r\n합계\t30\r\n끝")]
    public void ACopyOverMergedCellsHasEachCellOnce(string first, string last, string expected) => StaTestHost.Run(() =>
    {
        var document = new PinRichDocument([Text("표입니다."), new PinRichBlock(PinRichBlockKind.Table, [])
        {
            Table = new PinRichTable([
                new([new([new(Wrapped)]) { RowSpan = 2 }, new([new("봄")]), new([new("10")])]),
                new([new([new("여름")]), new([new("20")])]),
                new([new([new("합계")]) { ColumnSpan = 2 }, new([new("30")])])]),
        }, Text("끝입니다.")]);
        FlowDocument shown = ClipboardRichTextRenderer.CreateDocument(document);
        PinDocumentLayout.Fit(shown, 400);
        Assert.NotEmpty(Elements(shown).OfType<LineBreak>());
        Assert.Equal(expected, PinDocumentLayout.TextOf(new TextRange(Place(shown, first, end: false), Place(shown, last, end: true))));

        static PinRichBlock Text(string text) => new(PinRichBlockKind.Paragraph, [new PinRichRun(text)]);
    });

    [Theory]
    // Markers of WPF's lists and those written into the text, which had a tab before them.
    [InlineData("위", "안쪽", "•\t위\r\n○\t안쪽")]
    [InlineData("○", "안쪽", "○\t안쪽")]
    [InlineData("쪽", "나", "쪽\r\n○\t다음\r\n☐ 할 일\r\n☑ 끝난 일\r\n0.\t준비\r\n1.\t가\r\n2.\t나")]
    [InlineData("☐", "끝난", "☐ 할 일\r\n☑ 끝난")]
    [InlineData("할 일", "끝난", "할 일\r\n☑ 끝난")]
    [InlineData("0.", "준비", "0.\t준비")]
    public void ACopyOfListsHasEachMarkerAsItLooks(string first, string last, string expected) => StaTestHost.Run(() =>
    {
        var rich = new PinRichDocument([Item("위", 1, PinRichMarker.Bullet), Item("안쪽", 2, PinRichMarker.Bullet), Item("다음", 2, PinRichMarker.Bullet),
            Item("할 일", 1, PinRichMarker.Unchecked), Item("끝난 일", 1, PinRichMarker.Checked),
            Item("준비", 1, PinRichMarker.Number), Item("가", 1, PinRichMarker.Number, 1), Item("나", 1, PinRichMarker.Number, 2)]);
        foreach (FlowDocument document in new[]
        {
            ClipboardMarkdownRenderer.CreateDocument("- 위\n  - 안쪽\n  - 다음\n- [ ] 할 일\n- [x] 끝난 일\n\n0. 준비\n1. 가\n2. 나"),
            ClipboardRichTextRenderer.CreateDocument(rich),
        })
            Assert.Equal(expected, PinDocumentLayout.TextOf(new TextRange(Place(document, first, end: false), Place(document, last, end: true))));

        static PinRichBlock Item(string text, int depth, PinRichMarker marker, int number = 0) =>
            new(PinRichBlockKind.Paragraph, [new PinRichRun(text)]) { Indent = depth, Marker = marker, Number = number };
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EverySelectionHasItsLettersOnceAndInTheirOrder(bool isInAnItem) => StaTestHost.Run(() =>
    {
        // Text and a list before and after tables, one table after another, empty cells, and lines too long for the page.
        const string source = "앞말\n\n| 이름 | 값 |\n| --- | --- |\n| 가나 다라 마바 사아 | |\n| | 자차 카타 파하 |\n\n| 둘 |\n| --- |\n| 거너 더러 머버 서어 |\n\n- 하나 둘 셋 넷 다섯 여섯\n- 끝";
        FlowDocument document = isInAnItem
            ? ClipboardRichTextRenderer.CreateDocument(PinDocumentLayoutTests.ItemOfEverything(1, "하나 둘 셋", [["이", "값"], ["가나 다라", ""]]))
            : ClipboardMarkdownRenderer.CreateDocument(source);
        PinDocumentLayout.Fit(document, 160);
        Assert.True(Elements(document).OfType<LineBreak>().Count() > 6);
        var places = new List<TextPointer>();
        for (TextPointer? at = document.ContentStart.GetInsertionPosition(LogicalDirection.Forward); at is not null; at = at.GetNextInsertionPosition(LogicalDirection.Forward)) places.Add(at);
        for (int start = 0; start < places.Count; start++)
        for (int end = start + 1; end < places.Count; end += isInAnItem ? 3 : 1)
        {
            var selection = new TextRange(places[start], places[end]);
            Assert.Equal(Letters(selection.Text), Letters(PinDocumentLayout.TextOf(selection)));
        }

        static string Letters(string text) => string.Concat(text.Where(static character => !char.IsWhiteSpace(character)));
    });

    private static TextPointer Place(FlowDocument document, string words, bool end)
    {
        Run run = Elements(document).OfType<Run>().First(run => run.Text.Contains(words, StringComparison.Ordinal));
        return run.ContentStart.GetPositionAtOffset(run.Text.IndexOf(words, StringComparison.Ordinal) + (end ? words.Length : 0))!;
    }

    private static IEnumerable<DependencyObject> Elements(DependencyObject parent) =>
        LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>().SelectMany(static child => Elements(child).Prepend(child));
}
