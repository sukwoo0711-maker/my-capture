using MyCapture.Core.Capture;
using Xunit;

namespace MyCapture.Core.Tests;

public sealed class CopiedSourceTests
{
    [Theory]
    [InlineData("Version:0.9\r\nStartHTML:0000000147\r\nSourceURL:https://example.com/spec?id=7#limits\r\n<html><body>", "https://example.com/spec?id=7#limits")]
    [InlineData("Version:1.0\nsourceurl: file:///C:\\specs\\plan #2.docx\n<html>", "file:///C:\\specs\\plan #2.docx")]
    [InlineData("Version:0.9\r\nStartHTML:0000000105\r\n<html><body>SourceURL:https://other.example/</body></html>", "")]
    [InlineData("Version:0.9\r\nStartHTML:0000000105\r\n<!--StartFragment-->\r\nSourceURL:https://other.example/", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void TheHeaderOfCopiedHtmlNamesItsSourceAndTheContentDoesNot(string? html, string expected) =>
        Assert.Equal(expected, CopiedSource.ReadHtmlSourceUrl(html));

    [Theory]
    [InlineData("file:///C:\\specs\\plan #2.docx", new[] { @"C:\specs\plan #2.docx", @"C:\specs\plan" })]
    [InlineData("file:///C:/specs/plan%202.pdf#page=3", new[] { @"C:\specs\plan%202.pdf#page=3", @"C:\specs\plan 2.pdf" })]
    [InlineData("FILE:///C:/specs/plan.xlsx", new[] { @"C:\specs\plan.xlsx" })]
    [InlineData("file://server/team/plan.xlsx", new[] { @"\\server\team\plan.xlsx" })]
    [InlineData("file:///C:/Users/a/AppData/Local/Temp/msohtmlclip1/01/clip.htm", new string[0])]
    [InlineData("vscode-file://vscode-app/c:/Program Files/Code/workbench.html", new string[0])]
    [InlineData("https://example.com/spec", new string[0])]
    [InlineData("", new string[0])]
    [InlineData(null, new string[0])]
    public void AFileAddressGivesThePathAsWrittenAndAsEscaped(string? address, string[] expected) =>
        Assert.Equal(expected, CopiedSource.LocalFiles(address));

    [Theory]
    [InlineData("Excel\0C:\\specs\\[report.xlsx]Sheet1\0R1C1:R3C4\0\0", @"C:\specs\report.xlsx")]
    [InlineData("Excel\0D:\\[2026] 사양\\[사양 v2.xlsm]표 1\0R1C1\0", @"D:\[2026] 사양\사양 v2.xlsm")]
    [InlineData("Excel\0[Book1]Sheet1\0R1C1\0\0", "")]
    [InlineData("Excel\0https://example.com/team/[Book.xlsx]Sheet1\0R1C1\0\0", "")]
    [InlineData("Excel\0]C:\\specs\\report.xlsx[\0R1C1\0\0", "")]
    [InlineData("Excel", "")]
    [InlineData(null, "")]
    public void ALinkNamesOnlyASavedWorkbookOnThisComputer(string? link, string expected) =>
        Assert.Equal(expected, CopiedSource.ReadLinkedWorkbook(link));

    [Theory]
    [InlineData("const int Limit = 128;\r\n    return Limit * 2;\r\n", true)]
    [InlineData("const int Limit = 128;\n    return Limit * 2;", true)]
    [InlineData("const int Limit = 128;\r\n    return Limit * 3;", false)]
    [InlineData("return Limit * 2;", false)] // In the file, but too short to tell it from others.
    public void AFileIsRecognisedByTheTextItHolds(string copied, bool expected) => Assert.Equal(expected,
        CopiedSource.IsInText("class A\r\n{\r\n    const int Limit = 128;\r\n    return Limit * 2;\r\n}\r\n", copied));

    [Theory]
    [InlineData("이름\t값\r\n시간\t30\r\n", 2, 2, 0, 0, "이름", 1, 1, "30")]
    [InlineData("\t\r\n\t제한\r\n\t\r\n", 3, 2, 1, 1, "", 1, 1, "")]
    [InlineData("a\t\"두 줄\r\n\"\"인용\"\"\"\r\nb\tc", 2, 2, 0, 0, "a", 1, 1, "c")]
    [InlineData("a\r\n\r\nb\r\n", 3, 1, 0, 0, "a", 2, 0, "b")]
    [InlineData("a\tb\t", 1, 3, 0, 0, "a", 0, 1, "b")]
    [InlineData("a\tb\r\nc\r\n", 0, 0, 0, 0, "", 0, 0, "")]
    [InlineData("30\r\n", 0, 0, 0, 0, "", 0, 0, "")]
    [InlineData("", 0, 0, 0, 0, "", 0, 0, "")]
    public void CopiedCellsKeepTheSizeAndTwoCells(string text, int rows, int columns, int firstRow, int firstColumn, string first,
        int lastRow, int lastColumn, string last)
    {
        CopiedCells? cells = CopiedCells.Read(text);
        // One short text alone is in too many sheets to tell them apart, and rows of different lengths are no range.
        if (rows == 0 || first.Length == 0) { Assert.Null(cells); return; }
        Assert.Equal(new CopiedCells(rows, columns, new(firstRow, firstColumn, first), new(lastRow, lastColumn, last)), cells);
    }

    [Fact]
    public void ARangeMatchesOnlyTheSameSizeAndTexts()
    {
        CopiedCells cells = CopiedCells.Read("이름\t\"두 줄\r\n설명\"\r\n시간\t30\r\n")!;
        string?[,] sheet = { { "이름", "두 줄\n설명" }, { "시간", "30" } };
        Assert.True(cells.Matches(2, 2, (row, column) => sheet[row, column]));
        Assert.False(cells.Matches(3, 2, (row, column) => sheet[row, column]));
        Assert.False(cells.Matches(2, 1, (row, column) => sheet[row, column]));
        sheet[1, 1] = "31";
        Assert.False(cells.Matches(2, 2, (row, column) => sheet[row, column]));
        sheet[1, 1] = null;
        Assert.False(cells.Matches(2, 2, (row, column) => sheet[row, column]));

        Assert.NotNull(CopiedCells.Read("응답 시간 상한은 30초이고 재시도는 두 번까지 하며 그 뒤에는 멈춤\r\n"));
    }
}
