using System.Diagnostics;
using System.Runtime.InteropServices;
using MyCapture.Platform.Capture;
using Xunit;
using static MyCapture.Platform.Capture.ExcelDocumentPlace;

namespace MyCapture.App.Tests;

/// <summary>Excel's objects are called by name, so plain objects with the same names stand in for them here.</summary>
public sealed class ExcelDocumentPlaceTests
{
    private const string BookPath = @"C:\Work\단가표.xlsx";

    [Fact]
    public void TheSheetAndTheCellsOnScreenAreReadAndShownAgain()
    {
        var workbook = new FakeWorkbook(BookPath, "단가표", "2분기");
        var window = new FakeWindow(workbook) { ScrollRow = 120, ScrollColumn = 3 };
        workbook.Worksheets.Item("2분기").Activate();
        using var office = new OfficeObjects(default);
        Assert.Equal("2분기!C120:H150", Read(office, window));
        Assert.Equal(BookPath, OfficeDocumentPath.Of(office, Workbook(office, window), "단가표.xlsx - Excel"));

        workbook.Worksheets.Item("단가표").Activate();
        window.ScrollRow = window.ScrollColumn = 1;
        Assert.Equal(Outcome.Shown, Show(office, window, "", BookPath.ToUpperInvariant(), "2분기", "C120:H150"));
        Assert.Equal(("2분기", 120, 3), (window.ActiveSheet.Name, window.ScrollRow, window.ScrollColumn));
    }

    [Fact]
    public void AnotherWorkbookIsLeftAloneAndAMissingSheetLeavesTheWorkbookAsItOpened()
    {
        var window = new FakeWindow(new FakeWorkbook(BookPath, "단가표")) { ScrollRow = 7 };
        using var office = new OfficeObjects(default);
        Assert.Equal(Outcome.NotYet, Show(office, window, "", @"C:\Work\다른 표.xlsx", "단가표", "C120:H150"));
        Assert.Equal(Outcome.Gone, Show(office, window, "", BookPath, "지운 시트", "C120:H150"));
        Assert.Equal(Outcome.NotYet, Show(office, new FakeWindow(new FakeWorkbook("", "단가표")), "", BookPath, "단가표", "C120:H150"));
        Assert.Equal(("단가표", 7), (window.ActiveSheet.Name, window.ScrollRow));
    }

    [Theory]
    [InlineData(0x80010001)]
    [InlineData(0x8001010A)]
    [InlineData(0x800AC472)]
    public void ABusyExcelIsAskedAgainAndCostsACaptureOnlyThePlace(uint answer)
    {
        var window = new FakeWindow(new FakeWorkbook(BookPath, "단가표")) { Busy = new COMException("busy", unchecked((int)answer)) };
        using var office = new OfficeObjects(default);
        Assert.Empty(Read(office, window));
        Assert.Equal(Outcome.NotYet, Show(office, window, "", BookPath, "단가표", "C120:H150"));
        window.Busy = null;
        Assert.Equal(Outcome.Shown, Show(office, window, "", BookPath, "단가표", "C120:H150"));
    }

    [Fact]
    public void AReadThatRanOutOfTimeStops()
    {
        using var office = new OfficeObjects(new CancellationToken(true));
        Assert.Throws<OperationCanceledException>(() => Read(office, new FakeWindow(new FakeWorkbook(BookPath, "단가표"))));
    }

    [Fact]
    public async Task OpeningWaitsForTheWorkbookAndGivesUpInTheEnd()
    {
        int asked = 0;
        Outcome Later(CancellationToken _) => ++asked < 3 ? Outcome.NotYet : Outcome.Shown;
        Assert.Equal(Outcome.Shown, await ShowAsync(Later, TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(1)));
        Assert.Equal(3, asked);

        Assert.Equal(Outcome.Gone, await ShowAsync(_ => Outcome.Gone, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30)));
        Assert.Equal(Outcome.NotYet, await ShowAsync(_ => Outcome.NotYet, TimeSpan.Zero, TimeSpan.FromSeconds(30)));
        await ShowAsync(BookPath, "not a place");
    }

    [Fact]
    public async Task ANewerRequestReplacesOneThatStillWaits()
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = Stopwatch.StartNew();
        Task<Outcome> older = ShowAsync(_ => { waiting.TrySetResult(); return Outcome.NotYet; },
            TimeSpan.FromSeconds(60), TimeSpan.FromMilliseconds(20));
        await waiting.Task;
        // The older attempt can hold the only native call for a moment, so this one asks until it gets it.
        Assert.Equal(Outcome.Shown, await ShowAsync(_ => Outcome.Shown, TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(1)));
        Assert.Equal(Outcome.NotYet, await older);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30));
    }

    public sealed class FakeWindow
    {
        internal FakeWindow(FakeWorkbook workbook) { workbook.Window = this; ActiveSheet = workbook.Worksheets.First; }

        internal Exception? Busy { get; set; }
        public FakeSheet ActiveSheet { get; internal set; }
        public int ScrollRow { get; set; } = 1;
        public int ScrollColumn { get; set; } = 1;
        public FakeRange VisibleRange => Busy is { } busy ? throw busy : new(ScrollRow, ScrollColumn);
    }

    public sealed class FakeWorkbook
    {
        internal FakeWorkbook(string path, params string[] sheets)
        {
            FullName = path;
            Worksheets = new(sheets.Select(name => new FakeSheet(name, this)).ToArray());
        }

        internal FakeWindow Window { get; set; } = null!;
        public string FullName { get; }
        public string Path => FullName.Length == 0 ? string.Empty : FullName[..FullName.LastIndexOf('\\')];
        public FakeSheets Worksheets { get; }
    }

    public sealed class FakeSheets(FakeSheet[] sheets)
    {
        internal FakeSheet First => sheets[0];

        // DISP_E_BADINDEX is Excel's answer for a name it does not have.
        public FakeSheet Item(string name) => Array.Find(sheets, sheet => sheet.Name == name)
            ?? throw new COMException("Bad index", unchecked((int)0x8002000B));
    }

    public sealed class FakeSheet(string name, FakeWorkbook workbook)
    {
        public string Name => name;
        public FakeWorkbook Parent => workbook;
        public void Activate() => workbook.Window.ActiveSheet = this;
        public FakeRange Range(string cells) => workbook.Window.Busy is { } busy ? throw busy
            : cells == "C120:H150" ? new(120, 3) : throw new ArgumentException(cells);
    }

    public sealed class FakeRange(int row, int column)
    {
        public int Row => row;
        public int Column => column;

        // Relative addresses, as the reader asks for; Excel's own default would add dollar signs.
        public string Address(bool rowAbsolute, bool columnAbsolute) =>
            rowAbsolute || columnAbsolute ? "$C$120:$H$150" : $"{(char)('A' + column - 1)}{row}:H150";
    }
}
