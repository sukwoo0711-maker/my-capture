using System.Reflection;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Diagnostics;
using MyCapture.App.Pinning;
using MyCapture.Core.Pin;
using MyCapture.Core.Primitives;
using MyCapture.Core.Settings;
using MyCapture.Platform.Display;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class PinDragLifecycleTests
{
    [Fact]
    public void CloselySpacedMovesKeepTheLatestPositionAndRespectGestureBoundaries() => StaTestHost.Run(() =>
    {
        long now = 1;
        var placed = new List<Point>();
        var pacer = new PinDragPacer(placed.Add, () => now);
        pacer.Move(new Point(10, 10), false);
        pacer.Move(new Point(11, 10), false);
        pacer.Move(new Point(12, 11), false);
        Assert.Equal(new Point(10, 10), Assert.Single(placed));
        pacer.Flush();
        Assert.Equal(new Point(12, 11), placed[^1]);
        pacer.Move(new Point(13, 11), false);
        pacer.Move(new Point(18, 11), false); // Fast movement replaces the queued one.
        pacer.Flush();
        Assert.Equal(3, placed.Count);
        Assert.Equal(new Point(18, 11), placed[^1]);
        pacer.Move(new Point(19, 11), true); // Shift bypasses snapping immediately.
        Assert.Equal(new Point(19, 11), placed[^1]);
        now += System.Diagnostics.Stopwatch.Frequency / 100;
        pacer.Move(new Point(20, 11), true);
        Assert.Equal(new Point(20, 11), placed[^1]);
        pacer.Move(new Point(21, 11), true);
        pacer.Reset(); // Capture lost.
        pacer.Flush();
        Assert.Equal(5, placed.Count);
        pacer.Move(new Point(22, 11), true);
        Assert.Equal(new Point(22, 11), placed[^1]);
    });

    [Fact]
    public void BriefEntryIntoTheSnapZoneKeepsTheEdgeOnReversal() => StaTestHost.Run(() =>
    {
        long ticks = 1;
        double ms = 0;
        PinDisplayArea[] displays = [new("test", new RectD(0, 0, 1200, 800), new RectD(0, 0, 1200, 760), 1)];
        var snap = new PinSnap.Drag();
        var left = new List<double>();
        var pacer = new PinDragPacer(p => left.Add(snap.Move(
            new RectD(p.X, p.Y, 320, 180), displays, [], false, ms).Left), () => ticks);
        foreach (int x in new[] { 13, 8, 12 })
        {
            pacer.Move(new Point(x, 100), bypass: false, snapping: true);
            ticks += System.Diagnostics.Stopwatch.Frequency / 500;
            ms += 2;
        }
        pacer.Flush();
        Assert.Equal(new double[] { 13, 0, 0 }, left);
        pacer.Reset();
    });

    [Fact]
    public void FiveHundredHzMotionCombinesSubSixPixelStepsAndFlushesTheExactEndpoint() => StaTestHost.Run(() =>
    {
        long now = 1;
        var placed = new List<Point>();
        var pacer = new PinDragPacer(placed.Add, () => now);
        var pointer = new Point(-1200, 250);
        pacer.Move(pointer, false);
        for (int i = 0; i < 101; i++)
        {
            now += System.Diagnostics.Stopwatch.Frequency / 500;
            pointer.Offset(5, 2);
            pacer.Move(pointer, false);
            Assert.True((pointer - placed[^1]).LengthSquared < 36);
        }
        Assert.Equal(51, placed.Count);
        pacer.Flush();
        Assert.Equal(pointer, placed[^1]);
        Assert.Equal(52, placed.Count);
        pacer.Move(new Point(pointer.X + 5, pointer.Y), false);
        pacer.Move(pointer, false);
        pacer.Flush();
        Assert.Equal(52, placed.Count);
        pacer.Move(new Point(pointer.X + 5, pointer.Y), false);
        pacer.RefreshBypass(true);
        Assert.True(pacer.BypassSnap);
        Assert.Equal(new Point(pointer.X + 5, pointer.Y), placed[^1]);
        pacer.Reset();
    });

    [Fact]
    public void ALastSmallMotionReachesThePinEvenWhenThePointerPauses() => StaTestHost.Run(() =>
    {
        var placed = new List<Point>();
        var pacer = new PinDragPacer(placed.Add, static () => 1);
        pacer.Move(new Point(10, 10), false);
        pacer.Move(new Point(9, 8), false);
        Assert.Single(placed);
        PinNativeSpeedTestWait.Until(() => placed.Count == 2);
        Assert.Equal(new Point(9, 8), placed[^1]);
    });

    [Fact]
    public void CaptureFailure_DoesNotStartGestureOrMoveWindow() => StaTestHost.Run(() =>
    {
        var input = new SyntheticPinDragInput { CaptureSucceeds = false };
        var pin = NewPin(input);
        try
        {
            pin.Show();
            var initial = WindowStyleFacade.GetWindowBounds(pin.Handle);
            input.Down(pin);
            input.CursorPosition = (initial.Left + 100, initial.Top + 70);
            input.Move(pin);
            Assert.Equal(initial, WindowStyleFacade.GetWindowBounds(pin.Handle));
            Assert.False(input.Captured);
        }
        finally { pin.Close(); }
    });

    [Theory]
    [InlineData("up")]
    [InlineData("lost")]
    [InlineData("released-button")]
    [InlineData("missing-capture")]
    public void EndingGesture_PreventsSubsequentMovementAndAllowsFreshDrag(string ending) => StaTestHost.Run(() =>
    {
        var input = new SyntheticPinDragInput();
        var pin = NewPin(input);
        try
        {
            pin.Show();
            input.Down(pin);
            input.CursorPosition = (400, 250);
            input.Move(pin);
            var moved = WindowStyleFacade.GetWindowBounds(pin.Handle);
            switch (ending)
            {
                case "up": input.Up(pin); break;
                case "lost": input.LoseCapture(pin); break;
                case "released-button": input.Pressed = false; break;
                case "missing-capture": input.Captured = false; break;
            }
            input.CursorPosition = (600, 350);
            input.Move(pin);
            Assert.Equal(moved, WindowStyleFacade.GetWindowBounds(pin.Handle));
            Assert.False(input.Captured);
            Assert.Null(typeof(PinWindow).GetField("_dragDesktop", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pin));
            input.Pressed = true;
            input.Down(pin);
            input.Move(pin);
            Assert.NotEqual(moved, WindowStyleFacade.GetWindowBounds(pin.Handle));
            input.Up(pin);
        }
        finally { pin.Close(); }
    });

    [Fact]
    public void NativeCaptureLoss_ClearsGestureWithoutAMouseUp() => StaTestHost.Run(() =>
    {
        var pin = NewPin(null);
        try
        {
            pin.Show();
            typeof(PinWindow).GetMethod("OnMouseLeftButtonDown", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(pin, [new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent }]);
            Assert.True(pin.IsMouseCaptured);
            pin.ReleaseMouseCapture();
            Assert.False(pin.IsMouseCaptured);
            Assert.False((bool)typeof(PinWindow).GetField("_dragging", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pin)!);
            Assert.Null(typeof(PinWindow).GetField("_dragDesktop", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pin));
        }
        finally { pin.Close(); }
    });

    [Fact]
    public void EscapeCancelsTheDragBeforeDismissingFeedbackOrClosingThePin() => StaTestHost.Run(() =>
    {
        var input = new SyntheticPinDragInput();
        var pin = NewPin(input);
        try
        {
            pin.Show();
            pin.ReportCopyResult(copied: false);
            var before = pin.PhysicalBounds;
            input.Down(pin);
            PinSnapTests.MoveTo(pin, input, before.Left + 80, before.Top + 50);
            Assert.NotEqual(before, pin.PhysicalBounds);
            Assert.True(pin.HandleKey(Key.Escape, ModifierKeys.Shift));
            Assert.Equal(before, pin.PhysicalBounds);
            Assert.False(input.Captured);
            Assert.True(pin.FeedbackForTest.Dismissible);
            Assert.True(pin.HandleKey(Key.Escape, ModifierKeys.None));
            Assert.False(pin.IsClosed);
            Assert.False(pin.FeedbackForTest.Dismissible);
            Assert.True(pin.HandleKey(Key.Escape, ModifierKeys.None));
            Assert.True(pin.IsClosed);
        }
        finally { if (!pin.IsClosed) pin.Close(); }
    });

    [Fact]
    public void CloseDuringGesture_ReleasesCapture() => StaTestHost.Run(() =>
    {
        var input = new SyntheticPinDragInput();
        var pin = NewPin(input);
        pin.Show();
        input.Down(pin);
        pin.Close();
        Assert.False(input.Captured);
        Assert.Equal(1, input.ReleaseCount);
    });

    private static PinWindow NewPin(IPinDragInput? input)
    {
        var bitmap = new WriteableBitmap(160, 100, 96, 96, PixelFormats.Bgr32, null);
        bitmap.Freeze();
        return new PinWindow(PinContent.FromImage(bitmap), new PinViewState(160, 100, 1, 1, 0.1), 200, 150,
            () => new PinSettings { CloseOnDoubleClick = false }, input) { ShowActivated = false };
    }
}
