using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MyCapture.App.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;
using Xunit;
using TextBlock = System.Windows.Controls.TextBlock;
using static MyCapture.App.Tests.WindowDetectOverlayTests;

namespace MyCapture.App.Tests;

public sealed class NativeSelectorRectanglePreviewTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void RectangleGuidesArePaintedOnlyOnTheDisplay(bool lens, bool text) => Run(drag =>
    {
        var owner = drag.Owner;
        var chrome = drag.Chrome;
        if (text) owner.SelectMode(CaptureSelectorMode.Text);
        drag.Begin(30, 45);
        drag.Move(600, 330);
        drag.WaitForRectangle();
        Assert.Equal(new Int32Rect(30, 45, 570, 285), chrome.PresentedSelectionForTest);
        if (!lens) Assert.True(chrome.PreviewLensBounds.IsEmpty);
        using var display = new NativeSelectorDib(owner.Frame!.Bitmap, Brushes.Transparent);
        owner.PaintTo(display.Dc);
        var source = Assert.IsType<NativeSelectorDib>(owner.DisplayDib);
        AssertPainted(chrome.PreviewChipBounds);
        if (lens)
        {
            // The pointer is near the bottom right, so the lens covers selected pixels.
            var bounds = chrome.PreviewLensBounds;
            Assert.InRange(bounds.X + bounds.Width / 2, 31, 598);
            Assert.InRange(bounds.Y + bounds.Height / 2, 46, 328);
            AssertPainted(bounds);
        }

        owner.EndSelection(drag.Cursor);
        var result = Assert.Single(drag.Results);
        Assert.Equal(text, result.TextCapture);
        Assert.Equal(new RectD(30, 45, 570, 285), result.BitmapRegion);
        Assert.Equal(570, result.SelectedBitmap.PixelWidth);
        Assert.Equal(285, result.SelectedBitmap.PixelHeight);
        byte[] expected = new byte[570 * 285 * 4], actual = new byte[expected.Length];
        Frame().Bitmap.CopyPixels(new Int32Rect(30, 45, 570, 285), expected, 570 * 4, 0);
        result.SelectedBitmap.CopyPixels(actual, 570 * 4, 0);
        Assert.Equal(expected, actual);
        drag.AssertClosed();

        void AssertPainted(Int32Rect part)
        {
            Assert.False(part.IsEmpty);
            Assert.InRange(part.X, 0, display.Width - part.Width);
            Assert.InRange(part.Y, 0, display.Height - part.Height);
            Assert.Equal(display.Stride, source.Stride);
            int changed = 0;
            for (int y = part.Y; y < part.Y + part.Height; y++)
            for (int x = part.X; x < part.X + part.Width; x++)
            {
                int offset = y * display.Stride + x * 4;
                if (((Marshal.ReadInt32(display.Bits, offset) ^ Marshal.ReadInt32(source.Bits, offset))
                    & 0xffffff) != 0) changed++;
            }
            Assert.True(changed > part.Width * part.Height / 10);
        }
    }, lens);

    [Theory]
    [InlineData("escape")]
    [InlineData("release")]
    [InlineData("lost capture")]
    public void BlockedRenderCannotHoldUpInputOrOverwriteTheNextDrag(string end) => Run(drag =>
    {
        var owner = drag.Owner;
        var chrome = drag.Chrome;
        using var release = new ManualResetEventSlim();
        Thread? renderer = null;
        int timedOut = 0;
        chrome.BeforePreviewRenderForTest = () =>
        {
            Volatile.Write(ref renderer, Thread.CurrentThread);
            if (!release.Wait(TimeSpan.FromSeconds(10))) Interlocked.Exchange(ref timedOut, 1);
        };
        try
        {
            drag.Begin(40, 60);
            drag.Move(120, 180);
            PumpUntil(() => Volatile.Read(ref renderer) is not null);
            Assert.NotSame(Thread.CurrentThread, renderer);
            Assert.Equal(ApartmentState.STA, renderer!.GetApartmentState());
            var pause = Task.Delay(300);
            for (int x = 121; x <= 320; x++)
            {
                drag.Move(x, 205);
                Assert.Equal(new Int32Rect(40, 60, x - 40, 145), owner.DisplayedRegionForTest);
            }
            PumpUntil(() => pause.IsCompleted);
            Assert.False(chrome.RectanglePreviewVisible);
            Assert.True(chrome.HasRectanglePreview);
            if (end == "escape") Assert.True(owner.HandleKey(Key.Escape, ModifierKeys.None));
            else if (end == "release") owner.EndSelection(new PointD(408, 260));
            else
            {
                _ = SendMessage(owner.Handle, 0x0215, IntPtr.Zero, IntPtr.Zero); // WM_CAPTURECHANGED
                owner.EndSelection(drag.Cursor);
                Assert.Null(owner.Selection);
                Assert.False(chrome.HasRectanglePreview);
                Assert.Empty(drag.Results);
                chrome.BeforePreviewRenderForTest = null;
                drag.Begin(85, 110);
                drag.Move(505, 310);
                drag.WaitForRectangle();
            }
            Assert.Equal(0, Volatile.Read(ref timedOut));
        }
        finally { release.Set(); }

        PumpUntil(() => !renderer!.IsAlive);
        Pump();
        if (end == "lost capture")
        {
            Assert.Equal(new Int32Rect(85, 110, 420, 200), chrome.PresentedSelectionForTest);
            Assert.Equal(drag.Cursor, chrome.PresentedPointerForTest);
            owner.EndSelection(drag.Cursor);
            Assert.Equal(new RectD(85, 110, 420, 200), Assert.Single(drag.Results).BitmapRegion);
        }
        else if (end == "release")
            Assert.Equal(new RectD(40, 60, 368, 200), Assert.Single(drag.Results).BitmapRegion);
        else Assert.Empty(drag.Results);
        drag.AssertClosed();
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AGuideFailureRestoresBothWindowsAtRestWithoutLosingTheSelection(bool blend) => Run(drag =>
    {
        var owner = drag.Owner;
        var chrome = drag.Chrome;
        TimeSpan now = TimeSpan.Zero;
        owner.ReadClock = () => now;
        bool fail = false;
        chrome.BeforePreviewRenderForTest = () =>
        {
            if (Volatile.Read(ref fail)) throw new InvalidOperationException("Test preview failure");
        };
        drag.Begin(40, 50);
        drag.Move(300, 165);
        drag.WaitForRectangle();
        Assert.True(chrome.IsMagnifierParkedForTest);
        if (blend)
        {
            var chip = chrome.PreviewChipBounds;
            chrome.PaintDragPreview(IntPtr.Zero, new NativeSelectorInterop.Rect(chip.X, chip.Y, chip.Width, chip.Height));
        }
        else
        {
            Volatile.Write(ref fail, true);
            drag.Move(385, 250);
            now += TimeSpan.FromMilliseconds(20);
        }
        string expected = owner.Readout.Replace(" × ", " × ", StringComparison.Ordinal);
        drag.WaitForGuides(() => chrome.PreviewUnavailableForTest && chrome.IsReadoutVisibleForTest
            && !chrome.IsMagnifierParkedForTest && chrome.ReadoutPanelForTest.Child is TextBlock label
            && label.Text == expected);
        drag.AssertNoPreview();
        Assert.False(owner.IsClosed);
        var selection = owner.Selection;
        owner.EndSelection(drag.Cursor);
        Assert.Equal(selection, Assert.Single(drag.Results).BitmapRegion);
        drag.AssertClosed();
    });

    [Fact]
    public void CrossingTheAnchorDropsOnlyTheSizeChipAndCatchesUpAfterABurst() => Run(drag =>
    {
        var owner = drag.Owner;
        var chrome = drag.Chrome;
        TimeSpan now = TimeSpan.Zero;
        owner.ReadClock = () => now;
        drag.Begin(310, 180);
        drag.Move(540, 290);
        drag.WaitForRectangle();
        drag.Move(310, 180);
        now += TimeSpan.FromMilliseconds(20);
        drag.WaitForGuides(() => chrome.RectanglePreviewVisible && chrome.PresentedPointerForTest == drag.Cursor
            && chrome.PreviewChipBounds.IsEmpty);
        Assert.Null(owner.Selection);
        Assert.False(chrome.PreviewLensBounds.IsEmpty);
        for (int x = 309; x >= 65; x--) drag.Move(x, 95);
        now += TimeSpan.FromMilliseconds(20);
        drag.WaitForRectangle();
        Assert.Equal(new Int32Rect(65, 95, 245, 85), chrome.PresentedSelectionForTest);
        Assert.False(chrome.PreviewLensBounds.IsEmpty);
        owner.EndSelection(drag.Cursor);
        Assert.Equal(new RectD(65, 95, 245, 85), Assert.Single(drag.Results).BitmapRegion);
        drag.AssertClosed();
    });

    [Fact]
    public void WindowClickWaitsForDragAndSwitchingToolsRetiresEachPreview() => Run(drag =>
    {
        var owner = drag.Owner;
        var chrome = drag.Chrome;
        owner.SourceWindows = [new WindowCandidate(new IntPtr(11), owner.ScreenBounds, "Fixture")];
        owner.DetectWindows = true;
        drag.Begin(70, 80);
        drag.Move(70, 80);
        Assert.NotNull(owner.HoverRegion);
        Assert.False(owner.UseRectanglePreview);
        drag.AssertNoPreview();
        drag.Move(480, 280);
        drag.WaitForRectangle();
        Assert.True(owner.HandleKey(Key.F, ModifierKeys.None));
        owner.EndSelection(drag.Cursor);
        Assert.Equal(CaptureSelectorMode.Freeform, owner.Mode);
        drag.AssertNoPreview();
        drag.Begin(80, 90);
        drag.Move(340, 90);
        drag.Move(340, 240);
        owner.FlushFreeformFeedback();
        PumpUntil(() => chrome.FreeformPreviewVisible && !chrome.PreviewChipBounds.IsEmpty);
        Assert.False(chrome.RectanglePreviewVisible);
        Assert.True(owner.HandleKey(Key.F, ModifierKeys.None));
        Assert.Equal(CaptureSelectorMode.Capture, owner.Mode);
        drag.AssertNoPreview();
        Assert.Empty(drag.Results);
        owner.ConfirmCurrent();
        Assert.Equal(new RectD(70, 80, 410, 200), Assert.Single(drag.Results).BitmapRegion);
        drag.AssertClosed();
    });

    private static void Run(Action<Drag> test, bool lens = true) => StaTestHost.Run(() =>
    {
        try
        {
            var bounds = new RectD(0, 0, 640, 360);
            using var owner = new NativeCaptureOverlay(bounds, false, lens)
            {
                ChromeStrategy = NativeSelectorChromeStrategy.Retained,
                ReadMonitors = () => [new MonitorInfo("fixture", bounds, bounds, 96, true)],
                PlaceCursor = _ => false,
                TextCaptureAvailable = true,
            };
            var drag = new Drag(owner);
            owner.ReadCursor = () => drag.Cursor;
            owner.SelectionCompleted += (_, result) => drag.Results.Add(result);
            var failures = new List<Exception>();
            owner.Failed += failures.Add;
            owner.AttachFrame(Frame());
            owner.Show();
            PumpUntil(() => owner.IsChromeReady);
            drag.Chrome = Assert.IsType<NativeSelectorChrome>(owner.Chrome);
            test(drag);
            Assert.Empty(failures);
        }
        finally { NativeSelectorChromeCache.Trim(); }
    });

    private sealed class Drag(NativeCaptureOverlay owner)
    {
        internal NativeCaptureOverlay Owner => owner;
        internal NativeSelectorChrome Chrome { get; set; } = null!;
        internal PointD Cursor { get; private set; } = new(100, 120);
        internal List<CaptureSelectionCompletedEventArgs> Results { get; } = [];

        internal void Begin(int x, int y) => owner.BeginSelection(PointAt(x, y));
        internal void Move(int x, int y) => owner.MoveSelection(PointAt(x, y));
        private PointD PointAt(int x, int y)
        {
            Cursor = new(x, y);
            return owner.UpdatePointer(false, false);
        }

        internal void WaitForRectangle()
        {
            WaitForGuides(() => Chrome.RectanglePreviewVisible && Chrome.PresentedSelectionForTest == owner.SelectionRectangle
                && Chrome.PresentedPointerForTest == Cursor);
            Assert.True(Chrome.RectangleFrames > 0);
            Assert.False(Chrome.FreeformPreviewVisible);
            Assert.False(Chrome.PreviewChipBounds.IsEmpty);
        }

        internal void WaitForGuides(Func<bool> ready)
        {
            // The last coalesced move is delivered by WM_TIMER. Posting another
            // dispatcher operation on every pump can keep that message starved.
            var elapsed = Stopwatch.StartNew();
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
            timer.Tick += (_, _) =>
            {
                if (ready() || elapsed.Elapsed >= TimeSpan.FromSeconds(5)) frame.Continue = false;
            };
            timer.Start();
            try { Dispatcher.PushFrame(frame); }
            finally { timer.Stop(); }
            Assert.True(ready(), $"Cursor {Cursor}, presented {Chrome.PresentedPointerForTest}, " +
                $"selection {owner.SelectionRectangle}, presented {Chrome.PresentedSelectionForTest}, " +
                $"frames {Chrome.RectangleFrames}, fallback {Chrome.PreviewUnavailableForTest}");
        }

        internal void AssertNoPreview()
        {
            Assert.False(Chrome.HasRectanglePreview);
            Assert.False(Chrome.RectanglePreviewVisible);
            Assert.False(Chrome.FreeformPreviewVisible);
            Assert.True(Chrome.PreviewChipBounds.IsEmpty);
            Assert.True(Chrome.PreviewLensBounds.IsEmpty);
            Assert.Null(Chrome.PresentedPointerForTest);
        }

        internal void AssertClosed()
        {
            Assert.True(owner.IsClosed);
            Assert.Null(owner.Frame);
            Assert.Null(owner.DisplayDib);
            Assert.Null(owner.Chrome);
            Assert.Equal(0, owner.LiveOwnedNativeHandles);
            Assert.False(Chrome.PreviewUnavailableForTest);
            AssertNoPreview();
        }
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);
}
