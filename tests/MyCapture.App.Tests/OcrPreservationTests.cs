using System.IO;
using System.Windows;
using System.Windows.Controls;
using MyCapture.App.Ocr;
using MyCapture.Core.Settings;
using MyCapture.App.Pinning;
using MyCapture.Ocr;
using Xunit;
using static MyCapture.App.Tests.Ocr410ExtractionTests;
using static MyCapture.App.Tests.OcrEditingWindowTests;

namespace MyCapture.App.Tests;

public sealed class OcrPreservationTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    public void MissingCellsNeverShiftOtherColumns(int sparse)
    {
        string[][] rows = [
            ["Group", "Bit", "Field", "Access"], ["CR1", "0", "PE", "RW"],
            ["CR1", "1", "SMBUS", "RW"], ["CR1", "3", "TYPE", "RO"],
            ["CR2", "0", "ADD0", "WO"], ["CR2", "1", "ADD1", "RO"]];
        foreach (int index in new[] { 1, 2, 3, 5 }) rows[index][sparse] = "";
        OcrResult result = Result(rows.Select((row, y) => Line(y * 24, row.Select((cell, x) =>
            Word(cell, 20 + x * 120, y * 24)).Where(word => word.Text.Length != 0).ToArray())).ToArray());
        Assert.Equal(string.Join("\r\n", rows.Select(row => string.Join('\t', row))),
            OcrTableExport.Tsv(OcrExtractionAnalyzer.Analyze(result).Table));
    }

    [Fact]
    public void TwoMissingFieldsInDifferentColumnsKeepTheFiveColumnHeader()
    {
        string[][] rows = [
            ["Offset", "Name", "Reset", "Description", "Note"],
            ["0x00", "CR1", "0", "Enable", ""],
            ["0x04", "SR1", "", "Status", "W1C"],
            ["0x08", "CR2", "0", "Mode", ""],
            ["0x0C", "SR2", "", "Latched", ""],
            ["0x10", "CR3", "0", "Control", ""]];
        var result = Result(rows.Select((row, y) => Line(y * 24, row.Select((cell, x) =>
            Word(cell, 12 + x * 136, y * 24)).Where(word => word.Text.Length > 0).ToArray())).ToArray());
        var table = OcrExtractionAnalyzer.Analyze(result).Table;
        Assert.Equal(5, table.Columns.Count);
        Assert.Equal(string.Join("\r\n", rows.Select(row => string.Join('\t', row))), OcrTableExport.Tsv(table));
    }

    [Fact]
    public void SpanningCellKeepsModalColumns()
    {
        var result = Result(Line(0, Word("Name", 20, 0), Word("Amount", 300, 0)),
            Line(24, Word("Wide label", 20, 24, 170), Word("20", 300, 24)),
            Line(48, Word("USB", 20, 48), Word("cable", 130, 48), Word("5", 300, 48)));
        Assert.Equal("Name,Amount\r\nWide label,20\r\nUSB cable,5",
            OcrTableExport.Csv(OcrExtractionAnalyzer.Analyze(result).Table));
    }

    [Theory]
    [InlineData("0x1F", "0X08")]
    [InlineData("01Fh", "ABCDh")]
    [InlineData("[7:0]", "[15:8]")]
    [InlineData("16'hFF00", "8'h0F")]
    public void RegisterTableReadsAcrossRows(string first, string second)
    {
        OcrResult result = Result(Line(0, Word("Address", 20, 0), Word("Field", 300, 0)),
            Line(24, Word(first, 20, 24), Word("CTRL", 300, 24)),
            Line(48, Word(second, 20, 48), Word("STAT", 300, 48)));
        OcrExtraction extraction = OcrExtractionAnalyzer.Analyze(result);
        Assert.True(extraction.Table.HasHeader);
        Assert.True(extraction.Table.Columns[0].IsNumeric);
        Assert.Equal($"Address Field\n{first} CTRL\n{second} STAT", extraction.Text(false));
    }

    [Theory]
    [InlineData("each", false)]
    [InlineData("EACH", false)]
    [InlineData("beach", false)]
    [InlineData("FFh", true)]
    [InlineData("3Fh", true)]
    [InlineData("0xFACE", true)]
    public void OnlyRegisterValuesCountAsNumbers(string value, bool numeric) =>
        Assert.Equal(numeric, OcrTableReconstructor.IsNumeric(value));

    [Theory]
    [InlineData("-")]
    [InlineData("-40°C")]
    [InlineData("+5V")]
    [InlineData("--flag")]
    [InlineData("- 항목")]
    [InlineData("@param x")]
    [InlineData("@Override")]
    public void SpecificationValuesCopyLiterally(string value) =>
        Assert.Equal(value, OcrTableExport.SpreadsheetLiteral(value));

    [Theory]
    [InlineData("--A1")]
    [InlineData("--A1-B1")]
    [InlineData("@B12")]
    [InlineData(" +cmd|' /C sample'!A0")]
    [InlineData("-SUM(1,2)")]
    [InlineData("--SUM(1,2)")]
    public void FormulaProtectionIncludesCellReferencesAndCalls(string value) =>
        Assert.Equal("'" + value, OcrTableExport.SpreadsheetLiteral(value));

    [Fact]
    public void APinKeepsExactCellValuesWhileItsCsvGuardsOnlyFormulas() => WithWindow(window =>
    {
        var (image, result) = Ocr410Fixture.Table();
        window.ShowResult(result, "table", image);
        window.SelectExtractionMode(OcrExtractionMode.Table);
        window.EditTableCell(1, 0, "=1+2");
        window.EditTableCell(1, 1, "-40°C");
        string? pinned = null;
        window.PinRequested += (_, request) => { pinned = request.Text; request.Completion = Task.FromResult(true); };
        window.RequestPinAsync().GetAwaiter().GetResult();
        Assert.Contains("\r\n=1+2\t-40°C\t", pinned);
        // A CSV is read by a spreadsheet, which would run the formula. A measurement is not one.
        Assert.Contains("\r\n'=1+2,-40°C,", PinTableSelection.Export(pinned!, PinTableFormat.Csv));
        Assert.Contains("\r\n'=1+2\t-40°C\t", OcrTableExport.Tsv(window.CurrentTable()));
    });

    [Fact]
    public void DistinctRowsWithEqualTextSurvive() =>
        Assert.Equal("}\n}\nR/W\nR/W\nR/W", OcrPlanner.BuildBlockText(["}", "}", "R/W", "R/W", "R/W"]));

    [Fact]
    public void ExcelExportsHaveIndependentNamesAndExpireOnlyOwnedFiles()
    {
        string root = OwnedTestDirectory.Create("ocr-workbooks-");
        try
        {
            string Open() => OcrExcelExport.Open(OcrTable.Empty, _ => { }, root);
            string first = Open(), second = Open();
            Assert.NotEqual(Path.GetFileName(first), Path.GetFileName(second));
            Assert.Equal(Path.Combine(root, "MyCapture", "Excel"), Path.GetDirectoryName(first));
            string unrelated = Path.Combine(Path.GetDirectoryName(first)!, "MyCapture-OCR-budget.xlsx");
            File.WriteAllText(unrelated, "keep");
            File.SetLastWriteTimeUtc(first, DateTime.UtcNow.AddDays(-2));
            File.SetLastWriteTimeUtc(unrelated, DateTime.UtcNow.AddDays(-2));
            string third = Open();
            Assert.False(File.Exists(first));
            Assert.True(File.Exists(second));
            Assert.True(File.Exists(third));
            Assert.True(File.Exists(unrelated));
            output.WriteLine("Workbook retention and expiry verified.");
        }
        finally { OwnedTestDirectory.Delete(root); }
    }

    /// <summary>Excel saves into the workbook it was opened with, so one saved later holds the user's work.</summary>
    [Fact]
    public void AWorkbookSavedAgainAfterTheExportIsNeverRemoved()
    {
        string root = OwnedTestDirectory.Create("ocr-workbooks-");
        try
        {
            string folder = Path.GetDirectoryName(OcrExcelExport.Open(OcrTable.Empty, _ => { }, root))!;
            DateTime made = DateTime.UtcNow.AddDays(-5);
            string Workbook(TimeSpan savedAfter)
            {
                string path = Path.Combine(folder, $"MyCapture-OCR-{made:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.xlsx");
                File.WriteAllText(path, "workbook");
                File.SetLastWriteTimeUtc(path, made + savedAfter);
                return path;
            }
            string untouched = Workbook(TimeSpan.FromSeconds(1)), savedSoon = Workbook(TimeSpan.FromSeconds(40)),
                savedLater = Workbook(TimeSpan.FromDays(2));
            _ = OcrExcelExport.Open(OcrTable.Empty, _ => { }, root);
            Assert.False(File.Exists(untouched));
            Assert.True(File.Exists(savedSoon));
            Assert.True(File.Exists(savedLater));
        }
        finally { OwnedTestDirectory.Delete(root); }
    }

    [Fact]
    public void SelectedCellsCopyWithoutUnselectedValuesOrHeaders() => WithWindow(window =>
    {
        var (image, result) = Ocr410Fixture.Table();
        window.ShowResult(result, "table", image);
        window.SelectExtractionMode(OcrExtractionMode.Table);
        DataGrid grid = window.TableGrid;
        grid.Measure(new Size(460, 280));
        grid.Arrange(new Rect(0, 0, 460, 280));
        grid.SelectedCells.Clear();
        grid.SelectedCells.Add(new DataGridCellInfo(grid.Items[0], grid.Columns[1]));
        window.ShortcutActions["Copy"]();
        string Last() => Assert.IsType<string>(RecordingClipboard.LastWrite!.Formats[DataFormats.UnicodeText]);
        var rows = window.CurrentTable().Rows;
        Assert.Equal(rows[1].Cells[1].Text, Last());
        grid.SelectedCells.Add(new DataGridCellInfo(grid.Items[1], grid.Columns[2]));
        window.ShortcutActions["Copy"]();
        Assert.Equal(rows[1].Cells[1].Text + "\t\r\n\t" + rows[2].Cells[2].Text, Last());
        grid.SelectAllCells();
        window.ShortcutActions["Copy"]();
        Assert.Equal(OcrTableExport.Tsv(window.CurrentTable()), Last());
        window.ConfigureTableCopy(OcrTableCopyFormat.Csv, null);
        window.ShortcutActions["Copy"]();
        Assert.Equal(OcrTableExport.Csv(window.CurrentTable()), Last());
        grid.SelectedCells.Clear();
        window.EditTableCell(1, 1, "");
        grid.SelectedCells.Add(new DataGridCellInfo(grid.Items[0], grid.Columns[1]));
        window.ShortcutActions["Copy"]();
        Assert.Equal("", Last());
    });

    [Fact]
    public void RegisterViewPrefersNeuralCells() => WithWindow(window =>
    {
        OcrResult Register(string name) => Result(Line(0, Word("Address", 20, 0), Word("Field", 300, 0)),
            Line(24, Word("0x01", 20, 24), Word(name, 300, 24)),
            Line(48, Word("0x02", 20, 48), Word("STAT", 300, 48)));
        window.ShowResult(Register("CTRI").WithNeuralLines(Register("CTRL").Lines), "fixture");
        Assert.Equal(OcrExtractionMode.Table, window.ExtractionMode);
        Assert.Equal("CTRL", window.CurrentTable().Rows[1].Cells[1].Text);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LockedClipboardRetriesAndReportsOnlyOnce(bool releases) => WithWindow(window =>
    {
        var (image, result) = Ocr410Fixture.Table();
        window.ShowResult(result, "fixture", image);
        window.SelectExtractionMode(OcrExtractionMode.Table);
        int attempts = 0;
        window.TryWriteText = (_, _) =>
        {
            if (++attempts == 1) throw new System.Runtime.InteropServices.COMException();
            return releases;
        };
        var reported = new List<bool>();
        window.TextCopied += reported.Add;
        window.ShortcutActions["Copy"]();
        OcrTranslationWindowTests.PumpUntil(() => reported.Count > 0);
        Assert.Equal(releases ? 2 : 4, attempts);
        Assert.Equal(releases, Assert.Single(reported));
    });

    [Fact]
    public void CopyOfOneTabDoesNotDiscardAnotherTabsEdits() => WithWindow(window =>
    {
        var (image, result) = Ocr410Fixture.Table();
        window.ShowResult(result, "table", image);
        window.SelectExtractionMode(OcrExtractionMode.Table);
        window.EditTableCell(1, 0, "hidden");
        window.SelectExtractionMode(OcrExtractionMode.Text);
        window.ResultTextBox.Text = "new text";
        window.ResultTextBox.SelectAll();
        window.ShortcutActions["Copy"]();
        int prompts = 0;
        window.ConfirmReplaceEditedText = () => ++prompts == 2;
        window.Close();
        Assert.Equal(1, prompts);
        Assert.True(window.HasEditedText);
        window.Close();
        Assert.Equal(2, prompts);
        Assert.False(window.HasEditedText);
    });

    [Fact]
    public void CopyFormatSurvivesAnotherResult() => WithWindow(window =>
    {
        var (image, result) = Ocr410Fixture.Table();
        window.ShowResult(result, "table", image);
        window.SelectExtractionMode(OcrExtractionMode.Table);
        var settings = new OcrSettings();
        window.ConfigureTableCopy(settings.TableCopyFormat, format => settings.TableCopyFormat = format);
        Button(window, "OCR410_CopyCsv").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        Assert.Equal(OcrTableCopyFormat.Csv, settings.TableCopyFormat);
        window.ShowResult(result, "another", image);
        window.SelectExtractionMode(OcrExtractionMode.Table);
        window.TableGrid.SelectedCells.Clear();
        window.ShortcutActions["Copy"]();
        Assert.Equal(OcrTableExport.Csv(window.CurrentTable()), RecordingClipboard.LastWrite!.Formats[DataFormats.UnicodeText]);
    });
}
