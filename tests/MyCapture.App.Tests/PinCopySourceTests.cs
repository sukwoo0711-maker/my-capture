using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Pinning;
using MyCapture.Core.Capture;
using MyCapture.Core.Pin;
using MyCapture.Core.Primitives;
using MyCapture.Core.Settings;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>A pasted pin's source comes from the copy itself, or from the window that still shows what was copied.</summary>
public sealed class PinCopySourceTests
{
    private const uint Version = 17;
    private const string Table = "이름\t값\r\n시간\t30\r\n";
    private const string Code = "const int Limit = 128;\r\n    return Limit * 2;\r\n";
    private static readonly IntPtr Window = new(0x1234);
    private static readonly SourceAppIdentity Edge = new("Microsoft Edge", @"C:\Edge\msedge.exe");
    private static readonly SourceAppIdentity Excel = new("Microsoft Excel", @"C:\Office\EXCEL.EXE");
    private static readonly SourceAppIdentity Notepad = new("메모장", @"C:\Apps\Notepad.exe", "Microsoft.WindowsNotepad_8wekyb3d8bbwe!App");

    [Fact]
    public async Task AWebCopyIsNamedAtOnceAndOpensInTheBrowserThatCopiedIt()
    {
        const string page = "https://example.com/spec?token=private#limits";
        var finder = new Finder { App = Edge };
        // Another window is in front by now; the address and its browser do not depend on it.
        PinContent content = finder.Attach(Read("text", page), finder.Origin(IntPtr.Zero));
        Assert.Equal(page, content.Provenance.Url);
        Assert.Equal(string.Empty, content.SourcePageUrl); // Never written into a copied or saved image.
        Assert.Equal(CaptureProvenance.Create(page, appName: Edge.Name, appExecutablePath: Edge.Path), await content.PendingProvenance!);

        finder.App = new("Chat", @"C:\Apps\Chat.exe");
        content = finder.Attach(Read("text", page), finder.Origin(Window));
        Assert.Equal(CaptureProvenance.Create(page), await content.PendingProvenance!);

        // The clipboard's owner has closed: the address alone is still the source.
        finder.Found = null;
        content = finder.Attach(Read("text", page), null);
        Assert.Equal(page, content.Provenance.Url);
        Assert.Null(content.PendingProvenance);
    }

    [Fact]
    public async Task AFileInTheCopyIsNamedOnlyWhileItExists()
    {
        const string address = @"file:///C:\specs\plan #2.docx";
        var finder = new Finder { App = new("Microsoft Word", @"C:\Office\WINWORD.EXE"), Files = { @"C:\specs\plan #2.docx" } };
        PinContent content = finder.Attach(Read("text", address), finder.Origin(IntPtr.Zero));
        Assert.False(content.Provenance.HasSource);
        CaptureProvenance source = await content.PendingProvenance!;
        Assert.Equal(@"C:\specs\plan #2.docx", source.DocumentPath);
        Assert.Equal(@"C:\Office\WINWORD.EXE", source.AppExecutablePath);

        finder.Files.Clear();
        Assert.False((await finder.Attach(Read("text", address), null).PendingProvenance!).HasSource);
    }

    [Theory]
    [InlineData("linked", true)]
    [InlineData("linked, another window", true)]
    [InlineData("range still selected", true)]
    [InlineData("range no longer selected", false)]
    [InlineData("range selected, another window", false)]
    [InlineData("range selected, never saved", false)]
    public async Task AWorkbookIsNamedByTheCopyOrByTheWindowThatStillShowsTheRange(string state, bool named)
    {
        var finder = new Finder { App = Excel, Files = { @"C:\specs\report.xlsx" } };
        if (state.StartsWith("linked", StringComparison.Ordinal)) finder.Linked = @"C:\specs\report.xlsx";
        else
        {
            finder.RangeSelected = !state.Contains("no longer");
            finder.Document = state.Contains("never saved") ? string.Empty : @"C:\specs\report.xlsx";
        }
        IntPtr window = state.Contains("another window") ? IntPtr.Zero : Window;
        CaptureProvenance source = await finder.Attach(Read(Table), finder.Origin(window)).PendingProvenance!;
        Assert.Equal(named ? @"C:\specs\report.xlsx" : string.Empty, source.DocumentPath);
        Assert.Equal(named, source.HasSource); // The application alone would be a button that opens nothing useful.
        if (finder.Linked.Length > 0) Assert.Equal(0, finder.DocumentReads);
    }

    [Theory]
    [InlineData(Code, true)]
    [InlineData("const int Limit = 129;\r\n    return Limit * 2;", false)] // Another tab is in front, or the copy was not saved.
    [InlineData("return Limit * 2;", false)] // Too short to tell the file.
    public async Task ATextFileIsNamedOnlyWhenItHoldsTheCopiedText(string copied, bool named)
    {
        var finder = new Finder { App = Notepad, Document = @"C:\work\limits.cs", Files = { @"C:\work\limits.cs" },
            Text = "class A\n{\n    const int Limit = 128;\n    return Limit * 2;\n}\n" };
        CaptureProvenance source = await finder.Attach(Read(copied), finder.Origin(Window)).PendingProvenance!;
        Assert.Equal(named ? @"C:\work\limits.cs" : string.Empty, source.DocumentPath);
        Assert.Equal(named ? Notepad.AppUserModelId : string.Empty, source.AppUserModelId);
        Assert.Equal(copied.Length > 24 ? 1 : 0, finder.DocumentReads);

        finder.DocumentReads = 0;
        Assert.False((await finder.Attach(Read(Code), finder.Origin(IntPtr.Zero)).PendingProvenance!).HasSource);
        finder.App = new("Editor", @"C:\Apps\Editor.exe");
        Assert.False((await finder.Attach(Read(Code), finder.Origin(Window)).PendingProvenance!).HasSource);
        Assert.Equal(0, finder.DocumentReads);
    }

    [Fact]
    public void ACopyMadeAfterThePasteBeganIsNotCreditedToTheEarlierWindow()
    {
        var finder = new Finder { App = Excel, Linked = @"C:\specs\report.xlsx", Files = { @"C:\specs\report.xlsx" } };
        ClipboardCopyOrigin before = finder.Origin(Window) with { ClipboardVersion = Version - 1 };
        finder.Found = null;
        Assert.Null(finder.Attach(Read(Table), before).PendingProvenance);
        finder.Found = before with { ClipboardVersion = Version + 1 };
        Assert.Null(finder.Attach(Read(Table), before).PendingProvenance);
        finder.Found = before with { ClipboardVersion = Version };
        Assert.NotNull(finder.Attach(Read(Table), before).PendingProvenance);
    }

    [Fact]
    public void ACopyOfMyCapturesOwnKeepsTheSourceItWasMadeWith()
    {
        var finder = new Finder { App = Edge };
        PinContent own = Text("text", CaptureProvenance.Create(documentPath: @"C:\specs\report.xlsx", appName: "Excel"));
        Assert.Same(own, finder.Attach(Read(own, "https://example.com/"), finder.Origin(Window)));
        PinContent pending = Text("text") with { PendingProvenance = new TaskCompletionSource<CaptureProvenance>().Task };
        Assert.Same(pending, finder.Attach(Read(pending, "https://example.com/"), finder.Origin(Window)));
    }

    [Fact]
    public void ThePinOpensBeforeItsSourceIsKnownAndShowsItLater() => StaTestHost.Run(() =>
    {
        using var held = new ManualResetEventSlim();
        var finder = new Finder { App = Excel, Linked = @"C:\specs\report.xlsx", Files = { @"C:\specs\report.xlsx" }, Held = held };
        var settings = new PinSettings();
        var manager = new PinManager(() => settings, saveService: null, (_, _, _, _) => Task.FromResult(true),
            _ => Task.FromResult(true), NullLogger.Instance)
        {
            CopySource = finder.Create(),
            ReadPlacementMonitorForTest = () => new MonitorInfo("fake", new RectD(0, 0, 1920, 1080), new RectD(0, 0, 1920, 1040), 96, true),
            ReadPinOrderForTest = handles => handles,
            ShowPinForTest = (_, _) => { },
            ActivatePinForTest = _ => { },
        };
        try
        {
            finder.Found = finder.Origin(IntPtr.Zero);
            Assert.Equal(PasteResult.Pinned, manager.PasteFromClipboardAsync(() => Task.FromResult(Read(Table))).GetAwaiter().GetResult());
            PinWindow pin = Assert.Single(manager.SnapshotOpenPinWindows());
            PinHoverBar bar = pin.CreateHoverBarForTest();
            Assert.False(pin.PendingProvenanceUpdateForTest.IsCompleted);
            Assert.Equal(Visibility.Collapsed, bar.SourceButton.Visibility);

            held.Set();
            PinNativeSpeedTestWait.Complete(pin.PendingProvenanceUpdateForTest);
            Assert.Equal(@"C:\specs\report.xlsx", pin.Provenance.DocumentPath);
            Assert.Equal(Visibility.Visible, bar.SourceButton.Visibility);
        }
        finally
        {
            held.Set();
            manager.CloseAllForExit();
        }
    });

    [Fact]
    public void TheClipboardReaderKeepsTheHeadersAddressAndReadsTheLinkedWorkbook() => StaTestHost.Run(() =>
    {
        var data = new DataObject();
        data.SetData(DataFormats.UnicodeText, "text");
        data.SetData(DataFormats.Html, "Version:0.9\r\nSourceURL:https://example.com/spec\r\n<html><body>text</body></html>", autoConvert: false);
        ClipboardImageReader.CapturedAttempt captured = ClipboardImageReader.CaptureFrom(data, Version, () => null);
        Assert.Equal("https://example.com/spec", captured.HtmlSourceUrl);
        Assert.Null(captured.Provenance);
        Assert.Equal(string.Empty, ClipboardImageReader.ReadLinkedWorkbook(data));
        data.SetData("Link", new MemoryStream(Encoding.ASCII.GetBytes("Excel\0C:\\specs\\[report.xlsx]Sheet1\0R1C1:R2C2\0\0")), autoConvert: false);
        Assert.Equal(@"C:\specs\report.xlsx", ClipboardImageReader.ReadLinkedWorkbook(data));
    });

    [Fact]
    public void AnExcelSelectionIsComparedWithTheCopiedRange()
    {
        CopiedCells cells = CopiedCells.Read(Table)!;
        string?[,] sheet = { { "이름", "값" }, { "시간", "30" } };
        int areas = 1;
        // The object model by name: Selection.Areas.Count, .Rows.Count, .Columns.Count and .Cells.Item(row, column).Text.
        object Get(object target, string name, object[] arguments) => (target, name) switch
        {
            ("window", "Selection") => "selection",
            ("selection", "Areas" or "Rows" or "Columns" or "Cells") => name,
            ("Areas", "Count") => areas,
            ("Rows", "Count") => sheet.GetLength(0),
            ("Columns", "Count") => sheet.GetLength(1),
            ("Cells", "Item") => (object)((int)arguments[0], (int)arguments[1]),
            (ValueTuple<int, int> cell, "Text") => sheet[cell.Item1 - 1, cell.Item2 - 1]!,
            _ => throw new MissingMemberException(name),
        };
        Assert.True(ExcelSelectionReader.HasSelected("window", Get, cells));
        areas = 2;
        Assert.False(ExcelSelectionReader.HasSelected("window", Get, cells));
        areas = 1;
        sheet[1, 1] = "31";
        Assert.False(ExcelSelectionReader.HasSelected("window", Get, cells));
    }

    [Fact]
    public void ATextFileIsReadAsAnEditorReadsIt()
    {
        string root = OwnedTestDirectory.Create("pin-copy-source-");
        try
        {
            string path = Path.Combine(root, "limits.txt");
            foreach (Encoding encoding in new Encoding[] { new UTF8Encoding(false), new UTF8Encoding(true), Encoding.Unicode, Encoding.BigEndianUnicode })
            {
                File.WriteAllText(path, "제한 128\r\n", encoding);
                Assert.Equal("제한 128\r\n", PinCopySource.ReadTextFile(path));
            }
            File.WriteAllBytes(path, [0xC1, 0xA6, (byte)' ', (byte)'1']); // Not UTF-8: the code page of Windows.
            Assert.EndsWith(" 1", PinCopySource.ReadTextFile(path));
            using (FileStream large = File.Create(path)) large.SetLength((4 * 1024 * 1024) + 1);
            Assert.Null(PinCopySource.ReadTextFile(path));
            Assert.Null(PinCopySource.ReadTextFile(Path.Combine(root, "missing.txt")));
        }
        finally { OwnedTestDirectory.Delete(root); }
    }

    private static ClipboardImageReader.PinReadAttempt Read(string text, string? html = null) => Read(Text(text), html);

    private static ClipboardImageReader.PinReadAttempt Read(PinContent content, string? html) =>
        ClipboardImageReader.PinReadAttempt.Success(content) with { ClipboardSequence = Version, HtmlSourceUrl = html ?? string.Empty };

    private static PinContent Text(string text, CaptureProvenance? source = null)
    {
        BitmapSource image = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, new byte[16], 8);
        image.Freeze();
        return PinContent.FromText(image, text, text.Contains('\t'), source);
    }

    /// <summary>Stand-ins for everything read outside this process.</summary>
    private sealed class Finder
    {
        internal SourceAppIdentity? App;
        internal ClipboardCopyOrigin? Found;
        internal string Linked = string.Empty, Document = string.Empty;
        internal bool RangeSelected;
        internal string? Text;
        internal int DocumentReads;
        internal HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal ManualResetEventSlim? Held;

        internal ClipboardCopyOrigin Origin(IntPtr window) => new(7, window, "class", "title", Version);

        internal PinContent Attach(ClipboardImageReader.PinReadAttempt read, ClipboardCopyOrigin? origin) => Create().Attach(read, origin);

        internal PinCopySource Create() => new(() => Found,
            process =>
            {
                Held?.Wait(TimeSpan.FromSeconds(15));
                return process == 7 ? App : null;
            },
            version => Task.FromResult(version == Version ? Linked : string.Empty),
            (window, _) => Task.FromResult(window == Window && RangeSelected),
            window =>
            {
                DocumentReads++;
                Assert.Equal((Window, 7u, "title", App!.Path), (window.Handle, window.ProcessId, window.Title, window.Source!.AppPath));
                return Task.FromResult(Document);
            },
            path => path == Document ? Text : null, Files.Contains);
    }
}
