using System.Text.Json;
using MyCapture.Core.Pin;
using MyCapture.Tests;
using Xunit;

namespace MyCapture.Core.Tests;

/// <summary>The look a copied table gives the cells of its grid pin.</summary>
public sealed class PinTableLookTests
{
    [Fact]
    public void AWebTableGivesItsHeadingsAlignmentAndColours()
    {
        PinTableLook look = LookOf(PinHtmlSamples.WebTable)!;
        PinTableCellLook[] headings = look.Cells.Where(static cell => cell.Row == 0).ToArray();
        Assert.Equal([0, 1, 2], headings.Select(static cell => cell.Column));
        Assert.All(headings, static cell => Assert.True(cell.IsHeader));
        Assert.All(headings, static cell => Assert.Equal("#F3F4F6", cell.Background));
        PinTableCellLook price = look.Cells.Single(static cell => cell is { Row: 1, Column: 2 });
        Assert.Equal(new PinTableCellLook(1, 2) { IsBold = true, Alignment = PinRichAlignment.Right, Color = "#2563EB" }, price);
        // What looks like the rest of the table is not listed.
        Assert.DoesNotContain(look.Cells, static cell => cell is { Row: > 0, Column: 0 });
        Assert.Null(look.Background);
        Assert.False(look.IsEmpty);
        Assert.True(look.IsValid());
    }

    [Fact]
    public void ASheetGivesTheColoursOfItsCells()
    {
        PinTableLook look = LookOf(PinHtmlSamples.GoogleSheet)!;
        Assert.Equal("#434343", look.Cells.Single(static cell => cell is { Row: 0, Column: 0 }).Background);
        Assert.Equal("#FFFFFF", look.Cells.Single(static cell => cell is { Row: 0, Column: 0 }).Color);
        Assert.Equal("#FFF2CC", look.Cells.Single(static cell => cell is { Row: 3, Column: 2 }).Background);
        Assert.Equal("#D9E1F2", LookOf(PinHtmlSamples.ExcelTable)!.Cells.Single(static cell => cell is { Row: 0, Column: 0 }).Background);
    }

    [Theory]
    [InlineData("<tr><td colspan=2>합계</td><td>3</td></tr><tr><td>가</td><td>나</td><td>4</td></tr>", "합계\t3\n가\t나\t4")]
    [InlineData("<tr><td rowspan=2>가</td><td>나</td></tr><tr><td>다</td></tr>", "가\t나\n다")]
    // Merged cells whose places the plain text keeps empty.
    [InlineData("<tr><td colspan=2>합계</td><td>3</td></tr><tr><td>가</td><td>나</td><td>4</td></tr>", "합계\t\t3\n가\t나\t4")]
    [InlineData("<tr><td rowspan=2>가</td><td>나</td></tr><tr><td>다</td></tr>", "가\t나\n\t다")]
    [InlineData("<tr><td>가</td><td>나</td></tr>", "가\t다")]
    [InlineData("<tr><td>가</td><td>나</td></tr>", "가\t나\n다\t라")]
    [InlineData("<tr><td>가</td><td>나</td></tr>", "가\t나 더")]
    [InlineData("<tr><td>가</td><td>나</td></tr><tr><td>다</td></tr>", "가\t나\n다\t라")]
    public void ATableAGridCannotShowHasNoLook(string html, string text)
    {
        PinRichDocument document = PinHtmlReader.Read($"<table>{html}</table>", string.Concat(html.Split('<', '>').Where((_, index) => index % 2 == 0)),
            PinHtmlSamples.IsInstalled)!;
        Assert.NotNull(document.OnlyTable);
        Assert.Null(PinTableLook.Of(document, RowsOf(text), continued: false));
    }

    [Fact]
    public void ACellThatIsCutOffIsStillTheSameCell()
    {
        PinRichDocument document = Document(new PinRichRow([new([new("아주 긴 설명이 든 칸")]), new([new("1")]) { Alignment = PinRichAlignment.Center }]));
        Assert.NotNull(PinTableLook.Of(document, RowsOf("아주 긴 설명\u2026\t1"), continued: false));
        Assert.Null(PinTableLook.Of(document, RowsOf("아주 긴 제목\u2026\t1"), continued: false));
    }

    [Fact]
    public void OnlyTheRowsAndColumnsOfThePictureHaveALook()
    {
        PinRichRow Row(int row) => new(Enumerable.Range(0, 14).Select(column => new PinRichCell([new($"{row}.{column}") { Style = PinRichTextStyle.Bold }])).ToArray());
        PinRichDocument document = Document(Enumerable.Range(0, 30).Select(Row).ToArray());
        IReadOnlyList<IReadOnlyList<string>> shown = Enumerable.Range(0, PinTableLook.MaxRows)
            .Select(static row => (IReadOnlyList<string>)Enumerable.Range(0, PinTableLook.MaxColumns).Select(column => $"{row}.{column}").ToArray()).ToArray();
        PinTableLook look = PinTableLook.Of(document, shown, continued: true)!;
        Assert.Equal(PinTableLook.MaxRows * PinTableLook.MaxColumns, look.Cells.Count);
        Assert.True(look.IsValid());
        // A plain text with fewer rows than the table is another table, unless the reader cut it off.
        Assert.Null(PinTableLook.Of(document, shown, continued: false));
    }

    [Fact]
    public void ADarkPageStaysDark()
    {
        PinRichDocument document = Document(new PinRichRow([new([new("가")]), new([new("나")])])) with { Background = "#0D1117", Foreground = "#F0F6FC" };
        PinTableLook look = PinTableLook.Of(document, RowsOf("가\t나"), continued: false)!;
        Assert.Equal(("#0D1117", "#F0F6FC"), (look.Background, look.Foreground));
        Assert.False(look.IsEmpty);
        Assert.True((look with { Background = null, Foreground = null }).IsEmpty);
    }

    [Fact]
    public void ASavedLookReadsBackAndIsCompact()
    {
        PinTableLook look = LookOf(PinHtmlSamples.WebTable)! with { Background = "#0D1117", Foreground = "#F0F6FC" };
        string json = JsonSerializer.Serialize(look, new JsonSerializerOptions { WriteIndented = true });
        PinTableLook read = JsonSerializer.Deserialize<PinTableLook>(json)!;
        Assert.Equal(look.Cells, read.Cells);
        Assert.Equal((look.Background, look.Foreground), (read.Background, read.Foreground));
        Assert.DoesNotContain('\n', json);
        Assert.DoesNotContain("false", json, StringComparison.Ordinal);
        Assert.DoesNotContain("null", json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("7")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"cells":null}""")]
    [InlineData("""{"cells":[null]}""")]
    [InlineData("""{"cells":[{"row":24,"column":0,"isBold":true}]}""")]
    [InlineData("""{"cells":[{"row":0,"column":-1,"isBold":true}]}""")]
    [InlineData("""{"cells":[{"row":0,"column":0,"color":"red"}]}""")]
    [InlineData("""{"cells":[{"row":0,"column":0,"alignment":9}]}""")]
    [InlineData("""{"cells":[],"background":"#000000"}""")]
    public void AnUnreadableSavedLookIsNone(string json) => Assert.Null(JsonSerializer.Deserialize<PinTableLook>(json));

    private static PinTableLook? LookOf(PinHtmlSample sample) =>
        PinTableLook.Of(PinHtmlReader.Read(sample.Html, sample.Text, PinHtmlSamples.IsInstalled)!, RowsOf(sample.Text), continued: false);

    private static PinRichDocument Document(params PinRichRow[] rows) => new([new(PinRichBlockKind.Table, []) { Table = new PinRichTable(rows) }]);

    private static IReadOnlyList<IReadOnlyList<string>> RowsOf(string text) =>
        text.TrimEnd('\r', '\n').Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(static line => (IReadOnlyList<string>)line.Split('\t')).ToArray();
}
