using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using MyCapture.App.Diagnostics;
using MyCapture.App.Editing;
using MyCapture.App.Ocr;
using MyCapture.App.Pinning;
using MyCapture.Core.Localization;
using MyCapture.Core.Pin;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class PinReferenceTests
{
    [Theory]
    [InlineData("rgb(1, 32, 255)", "#0120FF")]
    [InlineData("RGBA(0, 0, 0, .5)", "#808080")]
    [InlineData("rgb(100% 0% 0% / 50%)", "#FF8080")]
    [InlineData("rgba(10, 20, 30, 0)", "#FFFFFF")]
    public void BrowserColoursAreFlattenedOnTheirOwnBackground(string color, string expected)
    {
        var document = Assert.IsType<PinCodeDocument>(ClipboardCodeRenderer.TryParse("x",
            $"<pre style='background-color:rgb(255,255,255)'><span style='color:{color} !important'>x</span></pre>"));
        Assert.Equal("#FFFFFF", document.Background);
        Assert.Equal("#202020", document.Foreground);
        Assert.Equal(expected, Assert.Single(document.Runs).Color);
    }

    [Theory]
    // A browser brings a value into its range and leaves out what is no colour.
    [InlineData("rgb(1,2,256)", "#0102FF")]
    [InlineData("rgb(-1, 2, 3)", "#000203")]
    [InlineData("rgba(0, 0, 0, 1.2)", "#000000")]
    [InlineData("rgba(1, 2, 3, NaN)", "#000000")]
    public void UnusualColoursAreThoseABrowserShows(string color, string expected)
    {
        var document = Assert.IsType<PinCodeDocument>(ClipboardCodeRenderer.TryParse("x",
            $"<pre style='background-color:rgb(255,255,255)'><span style='color:{color}'>x</span></pre>"));
        Assert.Equal("#FFFFFF", document.Background);
        Assert.Equal(expected, Assert.Single(document.Runs).Color);
    }

    [Fact]
    public void CodeOverflowHintUsesActualLineHeight() => StaTestHost.Run(() =>
    {
        var shortCode = new PinCodeDocument(string.Join('\n', Enumerable.Repeat("x", 42)), [], "#FFFFFF", "#202020")
            { FontSizeDip = 14, LineHeightDip = 20 };
        var longCode = shortCode with { DisplayText = shortCode.DisplayText + "\nx" };
        var whole = ClipboardCodeRenderer.Render(shortCode);
        var cut = ClipboardCodeRenderer.Render(longCode);
        Assert.Equal(880, whole.PixelHeight);
        Assert.InRange(cut.PixelHeight, 881, 900);
        Assert.EndsWith("\nx", longCode.DisplayText);
    });

    [Fact]
    public void DuplicateAndEmptyJsonHeadersNeverOverrideActualDataOrInventNumbers()
    {
        const string tsv = "A\ta\t\tColumn3\tA_2\r\n001\t2\tTRUE\t\t\"hello\r\nworld\"\textra\r\nx";
        using JsonDocument json = JsonDocument.Parse(PinTableSelection.Export(tsv, PinTableFormat.Json)!);
        JsonElement row = json.RootElement[0];
        Assert.Equal(6, row.EnumerateObject().Count());
        Assert.Equal("001", row.GetProperty("A").GetString());
        Assert.Equal("2", row.GetProperty("a_3").GetString());
        Assert.Equal("TRUE", row.GetProperty("Column3_2").GetString());
        Assert.Equal("", row.GetProperty("Column3").GetString());
        Assert.Equal("hello\r\nworld", row.GetProperty("A_2").GetString());
        Assert.Equal("extra", row.GetProperty("Column6").GetString());
        Assert.Equal("", json.RootElement[1].GetProperty("Column6").GetString());
    }

    [Fact]
    public void FormattedCopyUsesCompleteOriginalAndKeepsQuotedSingleCells()
    {
        string value = new string('x', 1400);
        const string tsv = "name\tvalue\tcomment\r\n\"a,b\"\t=SUM(A1)\t\"hello|\t\"\"word\"\"\r\n<end>\"";
        var table = new PinTableSelection(tsv);
        Assert.Equal("name,value,comment\r\n\"a,b\",'=SUM(A1),\"hello|\t\"\"word\"\"\r\n<end>\"",
            PinTableSelection.Export(table.ExportSource(), PinTableFormat.Csv));
        Assert.Equal("| name | value | comment |\n| --- | --- | --- |\n| a,b | =SUM(A1) | hello\\|\t\"word\"<br>&lt;end&gt; |",
            PinTableSelection.Export(table.ExportSource(), PinTableFormat.Markdown));
        table.Select(1, 2, 1, 2);
        using var json = JsonDocument.Parse(PinTableSelection.Export(table.ExportSource(), PinTableFormat.Json)!);
        Assert.Equal("hello|\t\"word\"\r\n<end>", json.RootElement[0].GetProperty("Column1").GetString());
        table.SelectAll();
        Assert.Equal(tsv, table.SelectedText);
        string longTable = string.Join('\n', Enumerable.Repeat("1\t2", 230)) + "\n3\t" + value;
        table = new PinTableSelection(longTable);
        Assert.True(table.IsTruncated);
        Assert.EndsWith("3," + value, PinTableSelection.Export(table.ExportSource(), PinTableFormat.Csv));
        Assert.Null(PinTableSelection.Export(new string('\t', 1024) + new string('\n', 1024), PinTableFormat.Json));
    }

    [Fact]
    public void OnlyImagesOpenOcrResultsAndOnlyTablesHaveFormatCommands() => StaTestHost.Run(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var image = PinCollapseTests.Image();
        const string tsv = "A\tB\r\n11\t22";
        var pin = NewPin(PinContent.FromImage(image));
        var table = NewPin(PinContent.FromText(image, tsv, true));
        var oldShow = TextRecognitionRoute.Show;
        var oldAvailable = TextRecognitionRoute.IsAvailable;
        try
        {
            uint sequence = ClipboardWriter.GetVersion();
            int shown = 0;
            TextRecognitionRoute.IsAvailable = () => true;
            TextRecognitionRoute.Show = (source, _) => { Assert.Same(image, source); shown++; };
            pin.OcrRequested += (_, _) => Assert.Fail("Opening the result must not start a clipboard copy.");
            MenuItem extract = Item(pin, "Pin_Extract");
            Click(extract);
            TextRecognitionRoute.IsAvailable = () => false;
            Click(extract);
            Assert.Equal(1, shown);
            Assert.DoesNotContain(pin.ContextMenu.Items.OfType<MenuItem>(), item => Equals(item.Header, UiText.Get("Pin_ExportTable")));
            Assert.DoesNotContain(table.ContextMenu.Items.OfType<MenuItem>(), item => Equals(item.Header, UiText.Get("Pin_Extract")));
            var formats = Item(table, "Pin_ExportTable");
            Assert.Equal(3, formats.Items.Count);
            Assert.Equal(sequence, ClipboardWriter.GetVersion());
            Assert.True(ClipboardWriter.IsTestOverrideInstalled);
            Click(Assert.Single(formats.Items.OfType<MenuItem>(), item => Equals(item.Header, "CSV")));
            PinNativeSpeedTestWait.Until(() => sequence != ClipboardWriter.GetVersion());
            Assert.Equal("A,B\r\n11,22", RecordingClipboard.LastWrite!.Formats[DataFormats.UnicodeText]);
            Assert.Equal(tsv, table.OriginalText);
        }
        finally
        {
            TextRecognitionRoute.Show = oldShow;
            TextRecognitionRoute.IsAvailable = oldAvailable;
            pin.Close();
            table.Close();
        }
    });

    [Fact]
    public void PeekRestoresThumbnailAndPlacementOnKeyReleaseLeaveEscapeOrHide() => StaTestHost.Run(() =>
    {
        var input = new SyntheticPinDragInput();
        var pin = NewPin(PinContent.FromImage(PinCollapseTests.Image()), input);
        try
        {
            pin.Show();
            pin.ToggleCollapsed();
            var thumbnail = pin.ImageSourceForTest;
            var bounds = pin.PhysicalBounds;
            double zoom = pin.State.Zoom;
            void Hover() => pin.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseEnterEvent });
            Hover();
            Assert.False(pin.IsPeeking);
            input.Modifiers = ModifierKeys.Alt;
            PinNativeSpeedTestWait.Until(() => pin.IsPeeking);
            Assert.True(pin.State.IsCollapsed);
            input.Modifiers = ModifierKeys.None;
            PinNativeSpeedTestWait.Until(() => !pin.IsPeeking);
            input.Modifiers = ModifierKeys.Alt;
            Hover();
            Assert.True(pin.IsPeeking);
            pin.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseLeaveEvent });
            Assert.False(pin.IsPeeking);
            Hover();
            Assert.True(pin.IsPeeking);
            Assert.True(pin.HandleKey(Key.Escape, ModifierKeys.Alt));
            Assert.False(pin.IsPeeking);
            Assert.False(pin.IsClosed);
            Assert.Equal(bounds, pin.PhysicalBounds);
            Assert.Equal(zoom, pin.State.Zoom);
            Assert.Same(thumbnail, pin.ImageSourceForTest);
            Hover();
            pin.HidePin();
            Assert.False(pin.IsPeeking);
            Assert.True(pin.State.IsCollapsed);
        }
        finally { pin.Close(); }
    });

    [Fact]
    public void JsonForDataOnlySelectionKeepsBothRowsAndUsesGenericColumnNames() => StaTestHost.Run(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        Assert.True(ClipboardWriter.IsTestOverrideInstalled);
        var table = NewPin(PinContent.FromText(PinCollapseTests.Image(), "name\tx\ty\r\nred\t001\t2\r\nblue\t003\t4", true));
        try
        {
            table.SelectionFocus = new NoFocus();
            Assert.True(table.HandleKey(Key.F2, ModifierKeys.None));
            var selection = Assert.IsType<PinTextSelectionView>(table.TextSelectionForTest);
            selection.SelectCells(2, 2, 1, 1);
            PinNativeSpeedTestWait.Complete(table.CopyTableAsync(PinTableFormat.Json));
            Assert.Equal("[{\"Column1\":\"001\",\"Column2\":\"2\"},{\"Column1\":\"003\",\"Column2\":\"4\"}]",
                RecordingClipboard.LastWrite!.Formats[DataFormats.UnicodeText]);
            selection.SelectCells(0, 1, 1, 2);
            PinNativeSpeedTestWait.Complete(table.CopyTableAsync(PinTableFormat.Json));
            Assert.Equal("[{\"x\":\"001\",\"y\":\"2\"}]", RecordingClipboard.LastWrite!.Formats[DataFormats.UnicodeText]);
            Assert.Equal("x\ty\r\n001\t2", selection.SelectedOriginalText);
        }
        finally { table.Close(); }
    });

    [Fact]
    public void ClipboardChangeAfterTableConversionWhileWaitingForTheWriterWins() => StaTestHost.Run(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        Assert.True(ClipboardWriter.IsTestOverrideInstalled);
        var table = NewPin(PinContent.FromText(PinCollapseTests.Image(), "X\tY\r\n1\t2", true));
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> blocker = ClipboardImageService.RunCopySerializedAsync(() => release.Task);
        try
        {
            long initial = ClipboardImageService.IssuedWritesForTest;
            Task export = table.CopyTableAsync(PinTableFormat.Csv);
            PinNativeSpeedTestWait.Until(() => ClipboardImageService.IssuedWritesForTest > initial);
            Assert.False(export.IsCompleted);
            ClipboardWriter.SetText("external copy during the queue wait");
            var external = RecordingClipboard.LastWrite;
            release.SetResult(true);
            PinNativeSpeedTestWait.Complete(export);
            Assert.Same(external, RecordingClipboard.LastWrite);
        }
        finally
        {
            release.TrySetResult(true);
            PinNativeSpeedTestWait.Complete(blocker);
            table.Close();
        }
    });

    private sealed class NoFocus : IPinSelectionFocus
    {
        public void Enter(PinWindow owner, PinTextSelectionView selection) { }
        public bool IsActive(PinWindow owner) => false;
        public void Restore(PinWindow owner) { }
    }

    private static PinWindow NewPin(PinContent content, SyntheticPinDragInput? input = null) =>
        new(content, new PinViewState(320, 180, 1.25, .8, .1), -11000, -11000, dragInput: input)
        { ShowActivated = false };

    private static MenuItem Item(PinWindow pin, string key) =>
        Assert.Single(pin.ContextMenu.Items.OfType<MenuItem>(), item => Equals(item.Header, UiText.Get(key)));

    private static void Click(MenuItem item) => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
}
