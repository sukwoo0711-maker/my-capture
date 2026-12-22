using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Pinning;
using MyCapture.Core.Pin;
using MyCapture.Core.Primitives;
using MyCapture.Core.Settings;
using MyCapture.Platform.Display;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class PinContentRegressionTests
{
    private static readonly RectD Work = new(0, 0, 1024, 728);
    private static readonly MonitorInfo Screen = new("main", Work, Work, 96, true);

    private static PinManager Manager() => new(() => new PinSettings(), NullLogger.Instance)
    {
        ShowPinForTest = (_, _) => { },
        ActivatePinForTest = _ => { },
        ReadPlacementMonitorForTest = () => Screen,
        ReadRestoreMonitorsForTest = () => [Screen],
    };

    [Fact]
    public void ReopeningTextUsesTheSavedZoomOnlyOnce() => StaTestHost.Run(() =>
    {
        const string text = "int main(void)\n{\n    return 0;\n}";
        PinManager manager = Manager();
        try
        {
            PinWindow pin = manager.PinRenderedText(ClipboardTextRenderer.Render(text, false), text, false);
            pin.State.SetZoom(1.5);
            pin.Close();
            pin.CompleteExit();
            PinHistoryTestSupport.Await(manager.LastClosedEncodingForTest);
            PinWindow back = Assert.IsType<PinWindow>(PinHistoryTestSupport.Restore(manager));
            Assert.Equal(1.5, back.State.Zoom);
            Assert.Equal(144, back.PinnedContent.RasterDpiX, 2);
            Assert.Equal(1.5, back.MermaidDisplayScale);
        }
        finally { manager.CloseAllForExit(); }
    });

    [Theory]
    [InlineData(1.0)]
    [InlineData(2.0)]
    public void SessionUsesTheSamePngDespitePixelsPerMetreRounding(double zoom) => StaTestHost.Run(() =>
    {
        const string text = "Saved text";
        BitmapSource image = ClipboardTextRenderer.Render(text, false, zoom);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var memory = new MemoryStream();
        encoder.Save(memory);
        memory.Position = 0;
        BitmapSource decoded = new PngBitmapDecoder(memory, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        PinContent saved = PinContent.FromSession(decoded, PinContentKind.Text, text, "", true, PinTextStyle.PlainText,
            layoutWidthDip: image.Width, layoutHeightDip: image.Height);
        PinManager manager = Manager();
        try
        {
            PinWindow pin = manager.RestoreSessionPin(new(saved, image.Width, image.Height, zoom, 1, null));
            Assert.Same(saved, pin.PinnedContent);
            Assert.Same(saved, Assert.Single(manager.SnapshotOpenPins()).Content);
            Assert.NotSame(saved, saved.RenderedAt(zoom + .01));
        }
        finally { manager.CloseAllForExit(); }
    });

    [Fact]
    public void FallbackPlacementSurvivesSavingUntilTheUserMovesThePin() => StaTestHost.Run(() =>
    {
        PinManager manager = Manager();
        var saved = new PinClosedPlacement(new RectD(1210, 50, 120, 90), "dock", new RectD(1024, 0, 1920, 1080));
        try
        {
            var content = PinContent.FromImage(EditorKeysTests.Solid(120, 90, 0x70));
            PinWindow pin = manager.RestoreSessionPin(new(content, 120, 90, 1, 1, saved));
            Assert.InRange(pin.Left, 0, Work.Right - 120);
            Assert.Equal(saved, Assert.Single(manager.SnapshotOpenPins()).Placement);
            Assert.True(pin.HandleKey(Key.Left, ModifierKeys.None));
            Assert.NotEqual(saved, Assert.Single(manager.SnapshotOpenPins()).Placement);
        }
        finally { manager.CloseAllForExit(); }
    });

    [Theory]
    [InlineData(24, 12, false)]
    [InlineData(25, 12, true)]
    [InlineData(200, 3, true)]
    [InlineData(5, 13, true)]
    public void OnlyClippedTablesHaveAContinuationLine(int rows, int columns, bool clipped) => StaTestHost.Run(() =>
    {
        string row = string.Join("\t", Enumerable.Repeat("cell", columns)) + "\r\n";
        BitmapSource table = ClipboardTextRenderer.Render(string.Concat(Enumerable.Repeat(row, rows)), true);
        int gridHeight = Math.Min(24, rows) * ClipboardTextRenderer.TableRowHeight + 2 * ClipboardTextRenderer.TableMargin;
        Assert.Equal(gridHeight + (clipped ? 32 : 0), table.PixelHeight);
        if (!clipped) return;
        int stride = table.PixelWidth * 4;
        byte[] footer = new byte[stride * 32];
        table.CopyPixels(new Int32Rect(0, gridHeight - 8, table.PixelWidth, 32), footer, stride, 0);
        Assert.Contains(footer, value => value < 200);
    });

    [Fact]
    public void SavedClippedGridGetsTheFooterAndNewLayoutOnlyOnce() => StaTestHost.Run(() =>
    {
        string text = string.Concat(Enumerable.Repeat("A\tB\r\n", 25));
        var old = PinContent.FromSession(EditorKeysTests.Solid(176, 848, 0xFF), PinContentKind.Table,
            text, "", true, PinTextStyle.Grid, layoutWidthDip: 176, layoutHeightDip: 848);
        PinManager manager = Manager();
        try
        {
            PinWindow pin = manager.RestoreSessionPin(new(old, 176, 848, 1, 1, null));
            Assert.Equal(880, pin.State.ImageHeightDip);
            Assert.Equal(880, pin.PinnedContent.PixelHeight);
            PinWindow again = manager.RestoreSessionPin(Assert.Single(manager.SnapshotOpenPins()));
            Assert.Same(pin.PinnedContent, again.PinnedContent);
        }
        finally { manager.CloseAllForExit(); }
    });

    [Fact]
    public void RowAndGridUseTheInvokingPinsWorkArea() => StaTestHost.Run(() =>
    {
        PinManager manager = Manager();
        RectD big = new(0, 0, 3440, 1440), small = new(3440, 0, 1366, 768);
        manager.ReadRestoreMonitorsForTest = () => [new("big", big, big, 96, true), new("small", small, small, 96, false)];
        manager.BeforeShowForTest = pin =>
        {
            pin.DragDesktopForTest = () => new RectD(0, 0, 4806, 1440);
            pin.ReadWorkArea = _ => big;
        };
        PinWindow Add(int x) => manager.RestoreSessionPin(new(PinContent.FromImage(EditorKeysTests.Solid(500, 300, 0x70)),
            500, 300, 1, 1, new PinClosedPlacement(new RectD(x, 900, 500, 300), "big", big)));
        try
        {
            PinWindow a = Add(2500), b = Add(2560), c = Add(2620);
            manager.GroupVisiblePins(a);
            manager.LayoutGroup(a, PinGroupLayout.Row);
            Assert.True(c.Left + c.Width <= big.Right);
            a.ReadWorkArea = _ => Work;
            manager.LayoutGroup(a, PinGroupLayout.Grid);
            Assert.Equal(a.Top, b.Top);
            Assert.True(b.Left >= a.Left + a.Width);
            Assert.True(c.Top >= a.Top + a.Height);
            Assert.Equal(a.Left, c.Left);
            Assert.All(manager.GroupMembers(a), pin =>
            {
                Assert.InRange(pin.Top, 0, Work.Bottom - 300);
                Assert.InRange(pin.Left, 0, Work.Right - 500);
                Assert.Equal(1, pin.State.Zoom);
            });
        }
        finally { manager.CloseAllForExit(); }
    });

    [Fact]
    public void LayoutUsesDestinationDpiAndOneSharedRowEdge() => StaTestHost.Run(() =>
    {
        PinManager manager = Manager();
        RectD left = new(-1200, 0, 1200, 1200), right = new(0, 0, 1600, 1200);
        manager.ReadRestoreMonitorsForTest = () => [new("left", left, left, 96, false), new("right", right, right, 144, true)];
        manager.BeforeShowForTest = pin => pin.ReadWorkArea = _ => new RectD(0, 0, 1600, 728);
        try
        {
            PinWindow a = manager.RestoreSessionPin(new(PinContent.FromImage(EditorKeysTests.Solid(500, 100, 0x70)),
                500, 100, 1, 1, new PinClosedPlacement(new RectD(-900, 500, 500, 100), "left", left)));
            PinWindow b = manager.RestoreSessionPin(new(PinContent.FromImage(EditorKeysTests.Solid(500, 300, 0x70)),
                500, 300, 1, 1, new PinClosedPlacement(new RectD(100, 750, 750, 450), "right", right)));
            manager.GroupVisiblePins(b);
            manager.LayoutGroup(b, PinGroupLayout.Row);
            Assert.Equal(278, a.Top);
            Assert.Equal(a.Top, b.Top);
            Assert.Equal(768, b.Left - a.Left);
            manager.LayoutGroup(b, PinGroupLayout.Grid);
            Assert.Equal(768, b.Left - a.Left);
            manager.LayoutGroup(b, PinGroupLayout.SameWidth);
            Assert.Equal(1, a.State.Zoom);
        }
        finally { manager.CloseAllForExit(); }
    });

    [Fact]
    public void SameSizeKeepsEachPinOnItsOwnMonitor() => StaTestHost.Run(() =>
    {
        PinManager manager = Manager();
        RectD left = new(-1200, 0, 1200, 1200), right = new(0, 0, 1600, 1200);
        manager.ReadRestoreMonitorsForTest = () => [new("left", left, left, 96, false), new("right", right, right, 96, true)];
        PinWindow Add(int width, int x, string name, RectD monitor)
        {
            manager.BeforeShowForTest = pin => pin.ReadWorkArea = _ => monitor;
            return manager.RestoreSessionPin(new(PinContent.FromImage(EditorKeysTests.Solid(width, 100, 0x70)),
                width, 100, 1, 1, new PinClosedPlacement(new RectD(x, 500, width, 100), name, monitor)));
        }
        try
        {
            PinWindow a = Add(500, -900, "left", left), b = Add(250, 100, "right", right);
            manager.GroupVisiblePins(b);
            manager.LayoutGroup(b, PinGroupLayout.SameWidth);
            Assert.Equal(.5, a.State.Zoom);
            Assert.Equal(-900, a.Left);
            Assert.Equal(500, a.Top);
        }
        finally { manager.CloseAllForExit(); }
    });

    [Theory]
    [InlineData("123\t456\r\n", false)]
    [InlineData("\"Please\nopen the document.\"\t456\r\n", true)]
    public void TableOfferFindsEvenTheLastCellWithoutChangingTheTranslationPlan(string lastRow, bool expected)
    {
        string source = string.Concat(Enumerable.Repeat("123\t456\r\n", 8192)) + lastRow;
        const PinTranslationDirection direction = PinTranslationDirection.EnglishToKorean;
        Assert.Equal(expected, PinTranslationPlanner.Create(source, PinTextFormat.Table, direction).HasTranslatable);
        Assert.Equal(expected, PinTranslationPlanner.HasTranslatableCell(source, direction));
    }

    [Fact]
    public void LongTableDoesNotRunTranslationPlanningBeforePresentation() => StaTestHost.Run(() =>
    {
        PinManager manager = Manager();
        bool presented = false;
        bool evaluatedEarly = false;
        manager.ShowPinForTest = (_, _) => presented = true;
        manager.ConfigureTranslation(_ => { evaluatedEarly |= !presented; return null; });
        string row = string.Join("\t", Enumerable.Repeat("Please save the document. 문서를 저장합니다.", 20)) + "\n";
        string text = string.Concat(Enumerable.Repeat(row, 2000));
        try
        {
            PinWindow pin = manager.PinRenderedText(ClipboardTextRenderer.Render(text, true), text, true);
            Assert.True(presented);
            Assert.False(evaluatedEarly);
            pin.ReportCopyResult(false);
            var feedback = pin.FeedbackForTest;
            var menu = pin.ContextMenu;
            PinHistoryTestSupport.Await(pin.TranslationOffer);
            Assert.True(pin.IsFeedbackVisible);
            Assert.Equal(feedback, pin.FeedbackForTest);
            Assert.Same(menu, pin.ContextMenu);
            Assert.Equal(1, pin.ContextMenuBuildCountForTest);
            Assert.Equal(PinTranslationState.Disabled, pin.TranslationState);
            Assert.Equal(text, pin.OriginalText);
        }
        finally { manager.CloseAllForExit(); }
    });

    [Fact]
    public void LightweightModeAcceptsPassiveTextAndTablePictures() => StaTestHost.Run(() =>
    {
        var on = new PinSettings { LightweightImagePins = true };
        BitmapSource image = PinNativeTestImages.Picture(80, 60);
        foreach (PinContent content in new[] { PinContent.FromText(image, "hello", false),
                     PinContent.FromText(image, "a\tb", true), PinContent.FromTablePicture(image, "a\tb") })
        {
            Assert.Equal(PinHostKind.Native, PinHostPolicy.Choose(content, on, false, false));
            Assert.Equal(PinHostKind.Wpf, PinHostPolicy.Choose(content, on, true, false));
            Assert.Equal(PinHostKind.Wpf, PinHostPolicy.Choose(content, on, false, true));
            Assert.Equal(PinHostKind.Wpf, PinHostPolicy.Choose(content, new PinSettings(), false, false));
        }
    });

    [Fact]
    public void LiveShrinkReusesTheBufferButExposesOnlyTheCurrentFrame() => StaTestHost.Run(() =>
    {
        using var pin = new NativePinWindow(PinNativeTestImages.Picture(240, 160), 10, 10);
        long capacity = pin.DisplayBytes;
        pin.SetZoom(.75, live: true);
        Assert.Equal(capacity, pin.DisplayBytes);
        Assert.Equal(180, pin.DisplayedBounds.Width);
        Assert.Equal(120, pin.DisplayedBounds.Height);
        Assert.Equal(180 * 120 * 4, pin.CopyDisplayPixels().Length);
        using var exact = new NativePinWindow(PinNativeTestImages.Picture(240, 160), 10, 10);
        exact.SetZoom(.5, live: true);
        exact.ForceSettle();
        PinNativeSpeedTestWait.Complete(exact.WaitForSettledAsync());
        exact.SetZoom(.75, live: true);
        Assert.Equal(180 * 120 * 4, exact.DisplayBytes);
        Assert.Equal(exact.CopyDisplayPixels(), pin.CopyDisplayPixels());
        pin.SetZoom(.9, live: true);
        Assert.Equal(capacity, pin.DisplayBytes);
        Assert.Equal(216 * 144 * 4, pin.CopyDisplayPixels().Length);
        pin.ForceSettle();
        PinNativeSpeedTestWait.Complete(pin.WaitForSettledAsync());
        Assert.Equal(216 * 144 * 4, pin.DisplayBytes);
        Assert.Equal(pin.DisplayBytes, pin.DisplaySectionBytes);
    });

    [Fact]
    public void LightweightExcelTableHandsOffItsExactSourceForTextCopy() => StaTestHost.Run(() =>
    {
        const string text = "Item\tValue\r\nBlue\t42\r\n";
        string? copy = null;
        var manager = new PinManager(() => new PinSettings { LightweightImagePins = true }, null,
            (_, _) => Task.FromResult(true), value => { copy = value; return Task.FromResult(true); }, NullLogger.Instance)
        {
            ReadRestoreMonitorsForTest = () => [Screen],
            BeforeShowForTest = pin => pin.ShowActivated = false,
            ActivatePinForTest = _ => { },
        };
        try
        {
            var table = PinContent.FromTablePicture(PinNativeTestImages.Picture(240, 120), text);
            PinWindow pin = manager.RestoreSessionPin(new(table, 240, 120, 1, 1,
                new PinClosedPlacement(new RectD(20, 20, 240, 120), "main", Work)));
            Assert.True(pin.IsNativeHosted);
            pin.CopyPinText();
            Assert.Equal(text, copy);
            PinNativeSpeedTestWait.Until(() => !pin.IsHostSwitchPending);
            Assert.False(pin.IsNativeHosted);
        }
        finally { manager.CloseAllForExit(); }
    });

    [Fact]
    public void LightweightCodeRefreshesAfterZoomThenSelectsTextInPlace() => StaTestHost.Run(() =>
    {
        const string text = "int count = 1;";
        var code = Assert.IsType<PinCodeDocument>(ClipboardCodeRenderer.TryParse(text, "<pre>int count = 1;</pre>"));
        var content = PinContent.FromCode(ClipboardCodeRenderer.Render(code), text, code);
        var settings = new PinSettings { LightweightImagePins = true, ClosedWindowRestoreLimit = 0 };
        var manager = new PinManager(() => settings, NullLogger.Instance)
        {
            ReadRestoreMonitorsForTest = () => [Screen],
            BeforeShowForTest = pin => pin.ShowActivated = false,
            ActivatePinForTest = _ => { },
        };
        try
        {
            PinWindow pin = manager.RestoreSessionPin(new(content, content.LayoutWidthDip, content.LayoutHeightDip, 1, 1,
                new PinClosedPlacement(new RectD(30, 30, content.LayoutWidthDip, content.LayoutHeightDip), "main", Work)));
            var native = Assert.IsType<NativePinWindow>(pin.NativeWindowForTest);
            native.SetZoom(1.5, live: true);
            native.ForceSettle();
            PinNativeSpeedTestWait.Complete(native.WaitForSettledAsync());
            Assert.True(pin.IsNativeHosted);
            Assert.Equal(96 * 1.5 * native.DpiScale, pin.PinnedContent.RasterDpiX, 2);
            Assert.Equal(pin.PinnedContent.PixelWidth, native.Source!.Width);
            Assert.Equal(text, pin.OriginalText);
            Assert.Equal(code, pin.PinnedContent.CodeDocument);
            Assert.True(pin.HandleKey(Key.F2, ModifierKeys.None));
            PinNativeSpeedTestWait.Until(() => !pin.IsHostSwitchPending);
            Assert.False(pin.IsNativeHosted);
            Assert.True(pin.IsTextSelectionMode);
            Assert.Equal(1.5, pin.State.Zoom);
            Assert.Equal(text, pin.OriginalText);
        }
        finally { manager.CloseAllForExit(); }
    });

    [Fact]
    public void LargeTextRastersRespectThePixelBudgetWithoutChangingLayout() => StaTestHost.Run(() =>
    {
        string text = string.Concat(Enumerable.Repeat(new string('x', 70) + "\n", 22));
        PinContent original = PinContent.FromText(ClipboardTextRenderer.Render(text, false), text, false);
        PinContent enlarged = original.RenderedAt(8);
        Assert.InRange((long)enlarged.PixelWidth * enlarged.PixelHeight, 1, 16_000_000);
        Assert.Equal(original.LayoutWidthDip, enlarged.LayoutWidthDip);
        Assert.Equal(original.LayoutHeightDip, enlarged.LayoutHeightDip);
        Assert.Same(enlarged, enlarged.RenderedAt(8));
    });
}
