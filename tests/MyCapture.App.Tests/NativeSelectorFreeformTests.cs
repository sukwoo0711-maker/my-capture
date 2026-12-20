using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Capture;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;
using Xunit;
using Xunit.Abstractions;

namespace MyCapture.App.Tests;

public sealed class NativeSelectorFreeformTests(ITestOutputHelper output)
{
    private static readonly RectD Bounds = new(-30000, -30000, 160, 120);
    private static readonly MonitorInfo[] Monitors = [new("Synthetic", Bounds, Bounds, 96, true)];

    [Fact]
    public void KeyAndModeBarEnterAndLeaveWithoutRememberingMode() => StaTestHost.Run(() =>
    {
        using (var overlay = Create())
        {
            Assert.Equal(CaptureSelectorMode.Capture, overlay.Mode);
            Assert.True(overlay.HandleKey(Key.F, ModifierKeys.None));
            Assert.Equal(CaptureSelectorMode.Freeform, overlay.Mode);
            Assert.True(overlay.ModeBar.FreeformButton.IsChecked);
            overlay.HandleKey(Key.F, ModifierKeys.None);
            Assert.Equal(CaptureSelectorMode.Capture, overlay.Mode);
            overlay.ModeBar.ActivateButton(overlay.ModeBar.FreeformButton);
            Assert.Equal(CaptureSelectorMode.Freeform, overlay.Mode);
            overlay.SelectMode(CaptureSelectorMode.Text);
            Assert.Equal(CaptureSelectorMode.Text, overlay.Mode);
            overlay.HandleKey(Key.F, ModifierKeys.None);
            Assert.Equal(CaptureSelectorMode.Freeform, overlay.Mode);
        }
        using var next = Create();
        Assert.Equal(CaptureSelectorMode.Capture, next.Mode);
        Assert.False(next.FreeformStrokeActive);
        Assert.Empty(next.FreeformPoints);
    });

    [Theory]
    [InlineData("text")]
    [InlineData("colour")]
    [InlineData("recording")]
    [InlineData("scrolling")]
    [InlineData("countdown")]
    [InlineData("editor")]
    public void DisabledRoutesKeepAnExplainedDisabledEntryAndIgnoreKey(string reason) => StaTestHost.Run(() =>
    {
        using var overlay = Create();
        overlay.FreeformUnavailableReason = reason;
        Assert.False(overlay.FreeformAvailable);
        Assert.False(overlay.ModeBar.FreeformButton.IsEnabled);
        Assert.Contains(reason, overlay.ModeBar.FreeformButton.ToolTip?.ToString() ?? string.Empty);
        overlay.HandleKey(Key.F, ModifierKeys.None);
        Assert.Equal(CaptureSelectorMode.Capture, overlay.Mode);
        overlay.SelectMode(CaptureSelectorMode.Freeform);
        Assert.Equal(CaptureSelectorMode.Capture, overlay.Mode);
    });

    [Fact]
    public void RecordingIsUnavailableWithoutDependingOnCallerReason() => StaTestHost.Run(() =>
    {
        using var overlay = Create();
        overlay.RecordingSelection = true;
        Assert.False(overlay.FreeformAvailable);
        Assert.False(overlay.ModeBar.FreeformButton.IsEnabled);
        Assert.NotNull(overlay.ModeBar.FreeformButton.ToolTip);
        overlay.HandleKey(Key.F, ModifierKeys.None);
        Assert.Equal(CaptureSelectorMode.Capture, overlay.Mode);
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void SyntheticDragDeliversStraightAlphaFrozenPixelsThroughRealCompletion(bool pin, bool enter) => StaTestHost.Run(() =>
    {
        using var overlay = Create();
        FrozenFrame original = overlay.Frame!;
        CaptureSelectionCompletedEventArgs? completed = null;
        int confirmations = 0;
        overlay.SelectionCompleted += (_, result) => { confirmations++; completed = result; };
        overlay.SelectRatio(SelectionRatio.Ratio16x9);
        overlay.PresetSize = new System.Drawing.Size(100, 100);
        overlay.SelectMode(CaptureSelectorMode.Freeform);
        Assert.Equal(SelectionRatio.Free, overlay.ActiveRatio);
        Assert.False(overlay.PlaceFixedSize(new FixedSelectionSize(100, 100)));
        overlay.BeginSelection(new PointD(10, 10));
        overlay.MoveSelection(new PointD(60, 10));
        overlay.MoveSelection(new PointD(10, 60));
        if (pin) overlay.ConfirmSelectionAsPin();
        if (enter) Assert.True(overlay.HandleKey(Key.Enter, ModifierKeys.None));
        Assert.Equal(pin || enter ? 1 : 0, confirmations);
        overlay.EndSelection(new PointD(10, 60));
        Assert.Equal(1, confirmations);
        Assert.NotNull(completed);
        Assert.Same(original, completed.Frame);
        Assert.Equal(new RectD(10, 10, 50, 50), completed.BitmapRegion);
        Assert.Equal(pin, completed.PinRequested);
        Assert.False(completed.RecordForRepeat);
        Assert.False(completed.TextCapture);
        Assert.True(completed.SelectedBitmap.IsFrozen);
        Assert.Equal(PixelFormats.Bgra32, completed.SelectedBitmap.Format);
        byte[] result = Pixels(completed.SelectedBitmap);
        Assert.Equal(new byte[] { 40, 80, 160, 255 }, result[..4]);
        Assert.Equal((byte)0, result[((49 * 50 + 49) * 4) + 3]);
        int edge = (24 * 50 + 25) * 4;
        Assert.InRange(result[edge + 3], (byte)1, (byte)254);
        Assert.Equal(new byte[] { 40, 80, 160 }, result[edge..(edge + 3)]);
        Assert.True(overlay.IsClosed);
        Assert.Equal(0, overlay.LiveOwnedNativeHandles);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EscapeAndRightButtonDiscardOnlyTheStrokeAndKeepDrawingReady(bool rightButton) => StaTestHost.Run(() =>
    {
        using var overlay = Create();
        int completed = 0;
        overlay.SelectionCompleted += (_, _) => completed++;
        overlay.SelectMode(CaptureSelectorMode.Freeform);
        overlay.BeginSelection(new PointD(10, 10));
        overlay.MoveSelection(new PointD(50, 10));
        overlay.MoveSelection(new PointD(10, 50));
        Assert.True(overlay.FreeformStrokeActive);
        if (rightButton) _ = SendMessage(overlay.Handle, 0x0204, IntPtr.Zero, IntPtr.Zero);
        else overlay.HandleKey(Key.Escape, ModifierKeys.None);
        Assert.False(overlay.IsClosed);
        Assert.Equal(CaptureSelectorMode.Freeform, overlay.Mode);
        Assert.False(overlay.FreeformStrokeActive);
        Assert.Empty(overlay.FreeformPoints);
        Assert.Null(overlay.Selection);
        Assert.Equal(0, completed);
        overlay.BeginSelection(new PointD(20, 20));
        Assert.True(overlay.FreeformStrokeActive);
        overlay.DiscardFreeformStroke();
        overlay.HandleKey(Key.Escape, ModifierKeys.None);
        Assert.True(overlay.IsClosed);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SmallAndEmptyStrokesCaptureNothingAndPermitRetry(bool empty) => StaTestHost.Run(() =>
    {
        using var overlay = Create();
        int completed = 0;
        overlay.SelectionCompleted += (_, _) => completed++;
        overlay.SelectMode(CaptureSelectorMode.Freeform);
        overlay.BeginSelection(new PointD(10, 10));
        if (empty)
        {
            overlay.MoveSelection(new PointD(80, 80));
            overlay.EndSelection(new PointD(10, 10));
        }
        else
        {
            overlay.MoveSelection(new PointD(17, 10));
            overlay.EndSelection(new PointD(10, 17));
        }
        Assert.Equal(0, completed);
        Assert.False(overlay.IsClosed);
        Assert.False(overlay.FreeformStrokeActive);
        Assert.Equal(CaptureSelectorMode.Freeform, overlay.Mode);
        overlay.BeginSelection(new PointD(10, 10));
        overlay.MoveSelection(new PointD(50, 10));
        overlay.EndSelection(new PointD(10, 50));
        Assert.Equal(1, completed);
    });

    [Fact]
    public void ChangingModeMidStrokeDiscardsWithoutLeakingShapeToRectangle() => StaTestHost.Run(() =>
    {
        using var overlay = Create();
        overlay.SelectMode(CaptureSelectorMode.Freeform);
        overlay.BeginSelection(new PointD(10, 10));
        overlay.MoveSelection(new PointD(40, 10));
        overlay.MoveSelection(new PointD(10, 40));
        overlay.HandleKey(Key.F, ModifierKeys.None);
        Assert.False(overlay.FreeformStrokeActive);
        Assert.Empty(overlay.FreeformPoints);
        Assert.Null(overlay.Selection);
        CaptureSelectionCompletedEventArgs? completed = null;
        overlay.SelectionCompleted += (_, result) => completed = result;
        overlay.BeginSelection(new PointD(10, 10));
        overlay.EndSelection(new PointD(40, 40));
        Assert.NotNull(completed);
        Assert.All(Pixels(completed.SelectedBitmap).Where((_, index) => index % 4 == 3), alpha => Assert.Equal((byte)255, alpha));
        Assert.True(completed.RecordForRepeat);
    });

    [Fact]
    public void IncrementalPreviewKeepsNonzeroWindingAndUpdatesOnlyChangedSpans() => StaTestHost.Run(() =>
    {
        BitmapSource source = Source();
        using var dib = new NativeSelectorDib(source, new SolidColorBrush(Color.FromArgb(128, 0, 0, 0)));
        dib.BeginFreeform();
        long initial = dib.PixelsUpdated;
        PointD a = new(10, 10), b = new(60, 10), c = new(10, 60);
        dib.AppendFreeformTriangle(a, b, c);
        long single = dib.PixelsUpdated;
        Assert.InRange(single - initial, 1, 50 * 50);
        AssertPixel(dib, 15, 15, 40, 80, 160);
        AssertPixel(dib, 100, 100, 20, 40, 80);
        dib.AppendFreeformTriangle(a, b, c);
        Assert.Equal(single, dib.PixelsUpdated); // Winding 1 -> 2 does not change brightness.
        dib.AppendFreeformTriangle(a, c, b);
        Assert.Equal(single, dib.PixelsUpdated); // Winding 2 -> 1 remains selected.
        AssertPixel(dib, 15, 15, 40, 80, 160);
        dib.AppendFreeformTriangle(a, c, b);
        AssertPixel(dib, 15, 15, 20, 40, 80);
        Assert.Equal(Pixels(Source()), Pixels(source));
    });

    [Fact]
    public void ReturningPlainSpansMatchTheStampedPathThroughReversalsAndUndo() => StaTestHost.Run(() =>
    {
        BitmapSource source = Source();
        var dimmer = new SolidColorBrush(Color.FromArgb(133, 17, 23, 43));
        using var fast = new NativeSelectorDib(source, dimmer);
        using var reference = new NativeSelectorDib(source, dimmer);
        // A transparent stamp forces the original, fully composited path.
        reference.SetStamps([new NativeSelectorStamp(new Int32Rect(0, 0, 1, 1), new byte[4])]);
        var anchor = new NativeSelectorStamp(new Int32Rect(27, 22, 2, 2), Enumerable.Repeat((byte)255, 16).ToArray());
        fast.SetAnchorStamp(anchor);
        reference.SetAnchorStamp(anchor);
        fast.BeginFreeform();
        reference.BeginFreeform();
        byte[] actual = new byte[fast.ByteLength], expected = new byte[actual.Length];
        PointD[] path = [new(6, 4), new(148, 10), new(5, 110), new(130, 70),
            new(106.25, 9.5), new(140, 113), new(9, 15), new(70, 118)];
        void Step(int i, bool undo)
        {
            fast.AppendFreeformTriangle(path[0], path[i - 1], path[i], undo);
            reference.AppendFreeformTriangle(path[0], path[i - 1], path[i], undo);
            Marshal.Copy(fast.Bits, actual, 0, actual.Length);
            Marshal.Copy(reference.Bits, expected, 0, expected.Length);
            Assert.True(actual.AsSpan().SequenceEqual(expected), $"Triangle {i}, undo {undo}");
        }
        for (int i = 2; i < path.Length; i++) Step(i, false);
        for (int i = path.Length - 1; i >= 2; i--) Step(i, true);
        Assert.True(fast.PixelsDimmedInPlace > 0);
        Assert.Equal(fast.PixelsUpdated, reference.PixelsUpdated - 1);
    });

    [Fact]
    public void PrecisionPointerStillFeedsFreeformStrokeAndClipsAtDesktopEdges() => StaTestHost.Run(() =>
    {
        using var overlay = Create();
        PointD cursor = new(Bounds.Left + 20, Bounds.Top + 20);
        overlay.ReadCursor = () => cursor;
        overlay.PlaceCursor = point => { cursor = point; return true; };
        overlay.SelectMode(CaptureSelectorMode.Freeform);
        overlay.BeginSelection(overlay.UpdatePointer(precision: true, active: true));
        cursor = cursor.Offset(20, 20);
        PointD slow = overlay.UpdatePointer(precision: true, active: true);
        overlay.MoveSelection(slow);
        Assert.True(overlay.PrecisionActive);
        Assert.InRange(slow.X, 20, 39);
        Assert.Equal(slow, overlay.FreeformPoints[^1]);
        overlay.MoveSelection(new PointD(200, 200));
        Assert.Equal(new PointD(160, 120), overlay.FreeformPoints[^1]);
    });

    [Fact]
    public void PointMovesReuseRasterStorageAndAllocateOnlyWhenPointCapacityGrows() => StaTestHost.Run(() =>
    {
        using var overlay = Create();
        overlay.SelectMode(CaptureSelectorMode.Freeform);
        overlay.BeginSelection(new PointD(10, 10));
        for (int i = 0; i < 24; i++) overlay.MoveSelection(new PointD(70 + i, i % 2 == 0 ? 40 : 65));
        long pixelsBefore = overlay.DisplayDib!.PixelsUpdated;
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 24; i++) overlay.MoveSelection(new PointD(100 + i, i % 2 == 0 ? 40 : 65));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        Assert.Equal(0, allocated);
        Assert.True(overlay.DisplayDib.PixelsUpdated > pixelsBefore);
        Assert.Equal(49, overlay.FreeformPoints.Count);
        Assert.Equal(1, overlay.DibAllocations);
    });

    [Fact]
    public void QueuedMovesKeepTheStrokeEvenIfLiveCursorHasReturnedToStart() => StaTestHost.Run(() =>
    {
        using var overlay = Create(); // ReadCursor stays at (20, 20) throughout.
        CaptureSelectionCompletedEventArgs? completed = null;
        overlay.SelectionCompleted += (_, result) => completed = result;
        overlay.SelectMode(CaptureSelectorMode.Freeform);
        overlay.BeginSelection(new PointD(20, 20));
        foreach (PointD pixel in new PointD[] { new(120, 20), new(120, 100), new(20, 100) })
        {
            _ = SendMessage(overlay.Handle, 0x0200, new IntPtr(1), new IntPtr((int)pixel.X | ((int)pixel.Y << 16)));
            Assert.Equal(pixel, overlay.FreeformPoints[^1]);
        }
        overlay.EndSelection(new PointD(20, 20));
        Assert.NotNull(completed);
        Assert.Equal(new RectD(20, 20, 100, 80), completed.BitmapRegion);
        Assert.All(Pixels(completed.SelectedBitmap).Where((_, index) => index % 4 == 3), alpha => Assert.Equal((byte)255, alpha));
    });

    [Fact]
    public void ClosingGuideIsVisibleOnTheDisplayButNeverWrittenToTheSource() => StaTestHost.Run(() =>
    {
        using var overlay = Create();
        using var display = new NativeSelectorDib(Source(), Brushes.Transparent);
        overlay.SelectMode(CaptureSelectorMode.Freeform);
        overlay.BeginSelection(new PointD(20, 20));
        overlay.MoveSelection(new PointD(120, 20));
        overlay.MoveSelection(new PointD(20, 100));
        overlay.PaintTo(display.Dc);
        var colors = new HashSet<int>();
        for (int y = 40; y < 70; y++)
        {
            colors.Add(Marshal.ReadInt32(display.Bits, y * display.Stride + 20 * 4) & 0xffffff);
            AssertPixel(overlay.DisplayDib!, 20, y, 40, 80, 160);
        }
        Assert.Equal(2, colors.Count);
        Assert.DoesNotContain(0xa05028, colors);
        Assert.Equal(Pixels(Source()), Pixels(overlay.Frame!.Bitmap));
        overlay.MoveSelection(new PointD(10, 90));
        overlay.PaintTo(display.Dc);
        AssertPixel(display, 20, 50, 40, 80, 160);
    });

    [Fact]
    public void BusyMagnifierRetriesTheLastFreeformPointerWithoutAnotherMove() => StaTestHost.Run(() =>
    {
        FrozenFrame frame = CaptureCueEvidenceTests.Desktop();
        using var overlay = new NativeCaptureOverlay(frame.ScreenBounds, false, true)
        {
            ChromeStrategy = NativeSelectorChromeStrategy.Parallel,
            ReadCursor = () => new PointD(50, 50),
            PlaceCursor = _ => false,
            ReadMonitors = () => [new("Synthetic", frame.ScreenBounds, frame.ScreenBounds, 96, true)],
        };
        overlay.AttachFrame(frame);
        var chrome = Assert.IsType<NativeSelectorChrome>(overlay.Chrome);
        overlay.SelectMode(CaptureSelectorMode.Freeform);
        overlay.BeginSelection(new PointD(50, 50));
        chrome.MagnifierBusyForTest = true;
        RectD before = chrome.MagnifierImageBoundsForTest;
        PointD[] path = [new(50, 50), new(220, 300), new(440, 140), new(710, 390)];
        foreach (PointD point in path.Skip(1))
        {
            _ = SendMessage(overlay.Handle, 0x0200, new IntPtr(1), new IntPtr((int)point.X | ((int)point.Y << 16)));
            overlay.FlushFreeformFeedback();
            Assert.Equal(before, chrome.MagnifierImageBoundsForTest);
        }
        Assert.Equal(path, overlay.FreeformPoints);
        chrome.MagnifierBusyForTest = false;
        overlay.FlushFreeformFeedback();
        RectD updated = chrome.MagnifierImageBoundsForTest;
        Assert.NotEqual(before, updated);
        Assert.True(updated.Left > path[^1].X);
        Assert.True(updated.Top > path[^1].Y);
        Assert.Equal(path, overlay.FreeformPoints);
    });

    [Fact]
    public void MagnifierKeepsTheLeftEdgeOfTheStrokeVisibleIfItFitsOutside() => StaTestHost.Run(() =>
    {
        FrozenFrame frame = CaptureCueEvidenceTests.Desktop();
        MonitorInfo[] monitors = [new("Synthetic", frame.ScreenBounds, frame.ScreenBounds, 96, true)];
        PointD pointer = new(450, 360);
        using var overlay = new NativeCaptureOverlay(frame.ScreenBounds, false, true)
        {
            ReadCursor = () => pointer,
            PlaceCursor = _ => false,
            ReadMonitors = () => monitors,
        };
        overlay.AttachFrame(frame);
        using var chrome = new NativeSelectorChrome(overlay, true, false);
        overlay.SelectMode(CaptureSelectorMode.Freeform);
        overlay.BeginSelection(new PointD(430, 240));
        overlay.MoveSelection(new PointD(850, 465));
        overlay.MoveSelection(pointer);
        chrome.Update(pointer, overlay.SelectionRectangle);
        RectD image = chrome.MagnifierImageBoundsForTest;
        Assert.False(image.IsEmpty);
        Assert.InRange(image.Left, 0, 430 - image.Width);
    });

    [Fact]
    public void SweptUpdatesMatchAFullRepaintEvenAcrossOldSegmentsAndReversals() => StaTestHost.Run(() =>
    {
        using var overlay = Create();
        overlay.SelectMode(CaptureSelectorMode.Freeform);
        using var partial = new NativeSelectorDib(overlay.Frame!.Bitmap, new SolidColorBrush(Colors.Transparent));
        using var complete = new NativeSelectorDib(overlay.Frame.Bitmap, new SolidColorBrush(Colors.Transparent));
        var updated = new byte[partial.ByteLength];
        var expected = new byte[complete.ByteLength];
        PointD At(int i) => new(Math.Round(80 + 79 * Math.Sin(i * Math.Tau / 219)),
            Math.Round(60 + 59 * Math.Sin(i * Math.Tau / 139)));
        PointD origin = At(0);
        overlay.BeginSelection(origin);
        overlay.PaintTo(partial.Dc);
        for (int index = 1; index <= 520; index += 13)
        {
            var sweep = new NativeCaptureOverlay.FreeformSweep(origin, index == 1 ? At(index) : At(index - 1));
            for (int i = index; i < index + 13; i++)
            {
                PointD tip = At(i);
                overlay.MoveSelection(tip);
                sweep = sweep.Include(tip);
            }
            for (int i = 0; i < sweep.SliceCount; i++)
            {
                var (min, max) = sweep.Slice(i, sweep.SliceCount);
                int saved = SaveDC(partial.Dc);
                Assert.NotEqual(0, saved);
                try
                {
                    Assert.NotEqual(0, IntersectClipRect(partial.Dc,
                        (int)Math.Floor(min.X) - 2, (int)Math.Floor(min.Y) - 2,
                        (int)Math.Ceiling(max.X) + 3, (int)Math.Ceiling(max.Y) + 3));
                    overlay.PaintTo(partial.Dc);
                }
                finally { Assert.True(RestoreDC(partial.Dc, saved)); }
            }
            overlay.PaintTo(complete.Dc);
            Marshal.Copy(partial.Bits, updated, 0, updated.Length);
            Marshal.Copy(complete.Bits, expected, 0, expected.Length);
            Assert.True(updated.AsSpan().SequenceEqual(expected), $"Stale pixel in batch starting at {index}");
        }
        var vertices = Enumerable.Range(0, 521).Select(At).ToArray();
        // Rounding may repeat a pixel at a turn. Preserve every nonconsecutive revisit.
        Assert.Equal(vertices.Where((point, i) => i == 0 || point != vertices[i - 1]), overlay.FreeformPoints);
        Assert.True(overlay.DiscardFreeformStroke());
        overlay.BeginSelection(new PointD(88, 54));
        overlay.MoveSelection(new PointD(88, 112));
        Assert.Equal(2, overlay.FreeformPoints.Count);
    });

    [DllImport("gdi32.dll")] private static extern int SaveDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool RestoreDC(IntPtr dc, int saved);
    [DllImport("gdi32.dll")] private static extern int IntersectClipRect(IntPtr dc, int left, int top, int right, int bottom);

    [Fact]
    public void DenseDesktopStrokePreservesTheMaskAndPreview() => StaTestHost.Run(() =>
    {
        const int width = 1920, height = 1080;
        RectD bounds = new(-30000, -30000, width, height);
        MonitorInfo[] monitors = [new("Synthetic", bounds, bounds, 96, true)];
        using var overlay = new NativeCaptureOverlay(bounds, false, false)
        {
            PlaceCursor = _ => false,
            ReadCursor = () => new PointD(bounds.Left + 20, bounds.Top + 20),
            ReadMonitors = () => monitors,
        };
        byte[] pixels = new byte[width * height * 4];
        Array.Fill(pixels, (byte)180);
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4);
        bitmap.Freeze();
        overlay.AttachFrame(new FrozenFrame(bitmap, bounds, null, 0));
        overlay.SelectMode(CaptureSelectorMode.Freeform);
        PointD[] points = Enumerable.Range(0, 720).Select(index =>
        {
            double angle = index * Math.Tau / 720;
            return new PointD(Math.Round(960 + 910 * Math.Sin(angle)), Math.Round(540 - 500 * Math.Cos(angle)));
        }).ToArray();
        for (int run = 0; run < 4; run++)
        {
            overlay.BeginSelection(points[0]);
            long start = Stopwatch.GetTimestamp();
            for (int i = 1; i < points.Length; i++) overlay.MoveSelection(points[i]);
            TimeSpan draw = Stopwatch.GetElapsedTime(start);
            Assert.Equal(points.Length, overlay.FreeformPoints.Count);
            AssertPixel(overlay.DisplayDib!, 960, 540, 180, 180, 180);
            start = Stopwatch.GetTimestamp();
            FreeformMask? mask = FreeformMask.Create(overlay.FreeformPoints, new RectD(0, 0, width, height));
            TimeSpan finish = Stopwatch.GetElapsedTime(start);
            Assert.NotNull(mask);
            Assert.Equal(new RectD(50, 40, 1820, 1000), mask.Bounds);
            string digest = Convert.ToHexString(SHA256.HashData(mask.Coverage));
            // The exact 16-subrow alpha bytes produced by the original all-edges scan.
            Assert.Equal("AD5CE4927EB5E7DB2779CC27FD96980BEC23ACDBEC4E869918A84C97F05D7E52", digest);
            output.WriteLine($"Run {run}, preview {draw.TotalMilliseconds:F2} ms, mask {finish.TotalMilliseconds:F2} ms, {digest}");
            overlay.DiscardFreeformStroke();
        }
    });

    [Fact]
    public void RenderSyntheticFreeformEdit() => StaTestHost.Run(() =>
    {
        string? directory = TestDiagnosticArtifacts.Create("MYCAPTURE_EDIT_EVIDENCE", "freeform");
        if (directory is null) return;
        output.WriteLine("Freeform edit evidence: " + directory);
        using var language = MyCapture.Core.Localization.UiText.UseLanguage("ko-KR");
        FrozenFrame frame = CaptureCueEvidenceTests.Desktop();
        MonitorInfo monitor = new("test", frame.ScreenBounds, frame.ScreenBounds, 96, true);
        PointD cursor = new(450, 360);
        using var owner = new NativeCaptureOverlay(frame.ScreenBounds, false, true)
        {
            ReadCursor = () => cursor, PlaceCursor = _ => false, ReadMonitors = () => [monitor],
        };
        owner.AttachFrame(frame);
        using var chrome = new NativeSelectorChrome(owner, true, false);
        owner.SelectMode(CaptureSelectorMode.Freeform);
        owner.BeginSelection(new PointD(430, 240));
        foreach (PointD point in new PointD[] { new(540, 205), new(710, 225), new(830, 290), new(880, 380),
            new(850, 465), new(735, 520), new(595, 505), new(490, 450), new(450, 360) }) owner.MoveSelection(point);
        chrome.Update(cursor, owner.SelectionRectangle);
        TestDiagnosticArtifacts.SavePng(directory, "quick-capture.png", NativeSelectorTestRenderer.Render(owner, chrome));
        owner.HandleKey(Key.E, ModifierKeys.None);
        owner.EndSelection(cursor);
        owner.HandleKey(Key.X, ModifierKeys.None);
        owner.HandleKey(Key.P, ModifierKeys.None);
        foreach (PointD vertex in new PointD[] { new(560, 300), new(730, 300), new(740, 410), new(560, 410) })
        {
            owner.BeginSelection(vertex);
            owner.EndSelection(vertex);
        }
        owner.HandleKey(Key.P, ModifierKeys.None);
        chrome.Update(cursor, owner.SelectionRectangle);
        TestDiagnosticArtifacts.SavePng(directory, "edit-outline.png", NativeSelectorTestRenderer.Render(owner, chrome));
    });

    [Fact]
    public void RenderSyntheticNativeStrokeAtOneHundredPercent() => StaTestHost.Run(() =>
    {
        if (Environment.GetEnvironmentVariable("MYCAPTURE_FREEFORM_EVIDENCE") != "1") return;
        string directory = OwnedTestDirectory.Create("freeform-native-evidence-");
        output.WriteLine("Freeform native evidence: " + directory);
        using var language = MyCapture.Core.Localization.UiText.UseLanguage("ko-KR");
        FrozenFrame frame = CaptureCueEvidenceTests.Desktop();
        MonitorInfo[] monitors = [new("freeform-evidence", frame.ScreenBounds, frame.ScreenBounds, 96, true)];
        PointD pointer = new(850, 465);
        using var overlay = new NativeCaptureOverlay(frame.ScreenBounds, false, true)
        {
            ReadCursor = () => pointer,
            PlaceCursor = _ => false,
            ReadMonitors = () => monitors,
        };
        overlay.AttachFrame(frame);
        using var chrome = new NativeSelectorChrome(overlay, true, false);
        overlay.SelectMode(CaptureSelectorMode.Freeform);
        overlay.BeginSelection(new PointD(430, 240));
        PointD[] points = [new(540, 205), new(710, 225), new(830, 290), new(880, 380), new(850, 465),
            new(735, 520), new(595, 505), new(490, 450), new(450, 360)];
        foreach (PointD point in points) overlay.MoveSelection(point);
        pointer = points[^1];
        chrome.Update(pointer, overlay.SelectionRectangle);
        BitmapSource rendered = NativeSelectorTestRenderer.Render(overlay, chrome);
        Assert.Equal(96, rendered.DpiX);
        Assert.Equal(96, rendered.DpiY);
        Assert.True(overlay.FreeformStrokeActive);
        TestDiagnosticArtifacts.SavePng(directory, "native-stroke-100.png", rendered);
    });

    private static NativeCaptureOverlay Create()
    {
        var overlay = new NativeCaptureOverlay(Bounds, false, false)
        {
            PlaceCursor = _ => false,
            ReadCursor = () => new PointD(Bounds.Left + 20, Bounds.Top + 20),
            ReadMonitors = () => Monitors,
            TextCaptureAvailable = true,
        };
        overlay.AttachFrame(new FrozenFrame(Source(), Bounds, null, 0));
        return overlay;
    }

    private static BitmapSource Source()
    {
        byte[] pixels = new byte[160 * 120 * 4];
        for (int offset = 0; offset < pixels.Length; offset += 4)
        { pixels[offset] = 40; pixels[offset + 1] = 80; pixels[offset + 2] = 160; pixels[offset + 3] = 255; }
        BitmapSource bitmap = BitmapSource.Create(160, 120, 96, 96, PixelFormats.Bgra32, null, pixels, 160 * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static byte[] Pixels(BitmapSource source)
    {
        byte[] pixels = new byte[source.PixelWidth * source.PixelHeight * 4];
        source.CopyPixels(pixels, source.PixelWidth * 4, 0);
        return pixels;
    }

    private static void AssertPixel(NativeSelectorDib dib, int x, int y, byte blue, byte green, byte red)
    {
        int offset = y * dib.Stride + x * 4;
        Assert.Equal(blue, Marshal.ReadByte(dib.Bits, offset));
        Assert.Equal(green, Marshal.ReadByte(dib.Bits, offset + 1));
        Assert.Equal(red, Marshal.ReadByte(dib.Bits, offset + 2));
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);
}
