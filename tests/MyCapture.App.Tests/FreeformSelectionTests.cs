using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Capture;
using MyCapture.App.Themes;
using MyCapture.Core.Capture;
using MyCapture.Core.Localization;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;
using Xunit;
using Overlay = MyCapture.App.Tests.WindowDetectOverlayTests;

namespace MyCapture.App.Tests;

/// <summary>Real WPF selector input with synthetic cursor/frame providers and no mouse capture.</summary>
public sealed class FreeformSelectionTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public void EditKeepsSeparateStrokesMovesAndUndoesThenCutsOutAPolygon(bool native, bool pin, bool switchTools) => StaTestHost.Run(() =>
    {
        PointD cursor = new(50, 100);
        FrozenFrame frame = Overlay.Frame();
        var monitor = new MonitorInfo("fixture", frame.ScreenBounds, frame.ScreenBounds, 96, true);
        using var owner = native ? new NativeCaptureOverlay(frame.ScreenBounds, false, false)
        {
            ReadCursor = () => cursor, PlaceCursor = _ => false, ReadMonitors = () => [monitor],
            TextCaptureAvailable = true, OffersOtherActions = true, CopyColorText = _ => Task.FromResult(true),
        } : null;
        var view = native ? null : new CaptureOverlayView(frame, showMagnifier: false);
        BitmapSource? output = null;
        bool pinned = false;
        int count = 0;
        void Command(Key key, ModifierKeys modifiers = ModifierKeys.None)
        {
            if (owner is not null) Assert.True(owner.HandleKey(key, modifiers));
            else view!.HandleKeyDown(Overlay.KeyArgs(key), modifiers);
        }
        void Draw(params PointD[] points)
        {
            cursor = points[0];
            owner?.BeginSelection(cursor);
            view?.SimulatePointerDown();
            for (int i = 1; i < points.Length; i++)
            {
                cursor = points[i];
                owner?.MoveSelection(cursor);
                view?.SimulatePointerMove();
            }
            owner?.EndSelection(cursor);
            view?.SimulatePointerUp();
            Assert.Equal(0, count);
        }
        try
        {
            if (owner is not null)
            {
                owner.AttachFrame(frame);
                owner.SelectionCompleted += (_, result) =>
                {
                    count++;
                    output = result.SelectedBitmap;
                    pinned = result.PinRequested;
                    Assert.Equal(new RectD(60, 100, 200, 100), result.BitmapRegion);
                };
            }
            else
            {
                Configure(view!, () => cursor);
                view!.OffersOtherActions = true;
                Render(view!);
                view!.SelectionConfirmed += (_, result) =>
                {
                    count++;
                    Assert.Equal(new RectD(60, 100, 200, 100), result.FreeformMask!.Bounds);
                    output = FreeformCapture.Crop(frame, result.FreeformMask);
                    pinned = result.PinRequested;
                };
            }
            Command(Key.F);
            Command(Key.E);
            Draw(new(50, 100), new(150, 100), new(150, 200), new(50, 200));
            Draw(new(200, 100), new(250, 100), new(250, 150), new(200, 150));
            Draw(new(300, 100), new(350, 100), new(300, 150));
            if (switchTools)
            {
                Command(Key.F);
                Assert.Null(owner is not null ? owner.Selection : view!.Selection);
                Command(Key.F);
                Assert.Equal(new RectD(50, 100, 300, 100), owner is not null ? owner.Selection : view!.Selection);
                owner?.BeginSelection(cursor);
                view?.SimulatePointerDown();
                cursor = new(400, 200);
                owner?.MoveSelection(cursor);
                view?.SimulatePointerMove();
                Command(Key.Back);
                Command(Key.Escape);
                Assert.Equal(new RectD(50, 100, 300, 100), owner is not null ? owner.Selection : view!.Selection);
            }
            Command(Key.Z, ModifierKeys.Control);
            Command(Key.Right, ModifierKeys.Control);
            Command(Key.Down);
            Command(Key.Back);
            Command(Key.X);
            Command(Key.P);
            Draw(new PointD(80, 120));
            Draw(new PointD(110, 120));
            if (switchTools)
            {
                foreach (Key tool in new[] { Key.T, Key.C, Key.S })
                {
                    Command(tool);
                    Assert.Null(owner is not null ? owner.Selection : view!.Selection);
                    Command(Key.F);
                    Assert.True(owner?.FreeformStrokeActive ?? view!.FreeformDrawing);
                }
            }
            Draw(new PointD(190, 160));
            Command(Key.Back);
            Draw(new PointD(110, 160));
            Draw(new PointD(80, 160));
            if (pin) { owner?.ConfirmSelectionAsPin(); view?.ConfirmSelectionAsPin(); }
            else Command(Key.Enter);
            Assert.Equal(1, count);
            Assert.Equal(pin, pinned);
            Assert.NotNull(output);
            byte[] pixels = new byte[200 * 100 * 4];
            output.CopyPixels(pixels, 200 * 4, 0);
            byte Alpha(int x, int y) => pixels[((y - 100) * 200 + x - 60) * 4 + 3];
            Assert.Equal(255, Alpha(70, 110));
            Assert.Equal(0, Alpha(90, 130));
            Assert.Equal(255, Alpha(135, 145));
            Assert.Equal(0, Alpha(180, 130));
            Assert.Equal(255, Alpha(220, 130));
        }
        finally { view?.ReleaseResources(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SwitchingMidDragRestoresEachDraftWithoutRearmingTheOldRelease(bool native) => StaTestHost.Run(() =>
    {
        PointD cursor = new(50, 100);
        FrozenFrame frame = Overlay.Frame();
        using var owner = native ? new NativeCaptureOverlay(frame.ScreenBounds, false, false)
        {
            ReadCursor = () => cursor, PlaceCursor = _ => false,
            ReadMonitors = () => [new MonitorInfo("fixture", frame.ScreenBounds, frame.ScreenBounds, 96, true)],
        } : null;
        CaptureOverlayView? view = native ? null : View(() => cursor);
        int count = 0;
        FreeformMask? result = null;
        void Toggle()
        {
            if (owner is not null) owner.HandleKey(Key.F, ModifierKeys.None);
            else Press(view!, Key.F);
        }
        void Down() { owner?.BeginSelection(cursor); view?.SimulatePointerDown(); }
        void Move(int x, int y) { cursor = new(x, y); owner?.MoveSelection(cursor); view?.SimulatePointerMove(); }
        void Up() { owner?.EndSelection(cursor); view?.SimulatePointerUp(); }
        try
        {
            if (owner is not null)
            {
                owner.AttachFrame(frame);
                owner.SelectionCompleted += (_, e) => { count++; result = e.Freeform; };
            }
            else
            {
                Render(view!);
                view!.SelectionConfirmed += (_, e) => { count++; result = e.FreeformMask; };
            }
            Down();
            Move(150, 200);
            Toggle();
            Up();
            Assert.Null(owner is not null ? owner.Selection : view!.Selection);
            cursor = new(200, 100);
            Down();
            Move(350, 100);
            Move(350, 250);
            Toggle();
            Assert.Equal(new RectD(50, 100, 100, 100), owner is not null ? owner.Selection : view!.Selection);
            Toggle();
            Move(590, 330);
            Up();
            Assert.Equal(0, count);
            Assert.True(owner?.FreeformStrokeActive ?? view!.FreeformDrawing);
            cursor = new(200, 250);
            Down();
            Up();
            Assert.Equal(1, count);
            Assert.NotNull(result);
            Assert.Equal(new RectD(200, 100, 150, 150), result.Bounds);
            Assert.All(result.Coverage, alpha => Assert.Equal((byte)255, alpha));
            Assert.False(owner?.FreeformStrokeActive ?? view!.FreeformDrawing);
        }
        finally { view?.ReleaseResources(); }
    });

    [Fact]
    public void QueuedRectangleCompletionCannotConfirmARestoredMaskAndEscapeDropsIt() => StaTestHost.Run(() =>
    {
        PointD cursor = new(100, 100);
        CaptureOverlayView view = View(() => cursor);
        int confirmed = 0;
        view.SelectionConfirmed += (_, _) => confirmed++;
        try
        {
            Render(view);
            Press(view, Key.F);
            Press(view, Key.E);
            Draw([new(100, 100), new(160, 100), new(160, 160)], view, point => cursor = point);
            Press(view, Key.F);
            Draw([new(250, 150), new(350, 250)], view, point => cursor = point);
            Press(view, Key.F);
            view.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() => { }));
            Assert.Equal(0, confirmed);
            Assert.Equal(new RectD(100, 100, 60, 60), view.Selection);
            Press(view, Key.Escape);
            Press(view, Key.F);
            Assert.Equal(new RectD(250, 150, 100, 100), view.Selection);
            Press(view, Key.F);
            Press(view, Key.Enter);
            Assert.Null(view.Selection);
            Assert.Equal(0, confirmed);
        }
        finally { view.ReleaseResources(); }
    });

    [Fact]
    public void StabilizerFiltersSmallJitterAndLeavesLongEdgesAndPolygonVerticesExact()
    {
        FreeformEditSession? edit = null;
        var frame = new RectD(0, 0, 640, 360);
        PointD start = new(20, 20), near = new(21, 20), far = new(120, 20);
        Assert.True(FreeformEditSession.Handle(ref edit, Key.G, ModifierKeys.None, [], frame));
        Assert.Equal(start, edit!.Filter(start, near));
        Assert.Equal(far, edit.Filter(start, far));
        Assert.True(FreeformEditSession.Handle(ref edit, Key.P, ModifierKeys.None, [], frame));
        Assert.Equal(near, edit!.Filter(start, near));
    }

    [Fact]
    public void RewindingAShortTailIgnoresReleaseJitterInsideTheMarker()
    {
        PointD tip = new(70, 72);
        PointD? cursor = new PointD(74, 72);
        PointD sample = new(75, 72);
        Assert.False(FreeformRewind.TryResume(ref cursor, tip, ref sample));
        sample = new(74, 73);
        Assert.False(FreeformRewind.TryResume(ref cursor, tip, ref sample));
        sample = new(71, 84);
        Assert.True(FreeformRewind.TryResume(ref cursor, tip, ref sample));
        Assert.Null(cursor);
        Assert.Equal(new PointD(71, 84), sample);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void RepeatedBackspaceTrimsDensePenWithoutBridgingUntilThePointerCrossesTheTip(bool native, bool resume)
        => StaTestHost.Run(() =>
    {
        PointD cursor = new(100, 100);
        FrozenFrame frame = Overlay.Frame();
        using var owner = native ? new NativeCaptureOverlay(frame.ScreenBounds, false, false)
        {
            ReadCursor = () => cursor, PlaceCursor = _ => false,
            ReadMonitors = () => [new MonitorInfo("fixture", frame.ScreenBounds, frame.ScreenBounds, 96, true)],
        } : null;
        CaptureOverlayView? view = native ? null : View(() => cursor);
        FreeformMask? result = null;
        void Move(int x, int y) { cursor = new(x, y); owner?.MoveSelection(cursor); view?.SimulatePointerMove(); }
        void Back()
        {
            if (owner is not null) Assert.True(owner.HandleKey(Key.Back, ModifierKeys.None));
            else
            {
                KeyEventArgs key = Overlay.KeyArgs(Key.Back);
                view!.HandleKeyDown(key, ModifierKeys.None);
                Assert.True(key.Handled);
            }
        }
        try
        {
            if (owner is not null)
            {
                owner.AttachFrame(frame);
                owner.SelectionCompleted += (_, e) => result = e.Freeform;
                owner.SelectMode(CaptureSelectorMode.Freeform);
                owner.BeginSelection(cursor);
            }
            else
            {
                Render(view!);
                view!.SelectionConfirmed += (_, e) => result = e.FreeformMask;
                Press(view, Key.F);
                view.SimulatePointerDown();
            }
            Move(300, 100);
            Move(300, 200);
            for (int x = 299; x >= 52; x--) Move(x, 200);
            Back();
            Back();
            Assert.Equal(new RectD(100, 100, 200, 100), owner is not null ? owner.Selection : view!.FreeformStrokeBounds);
            Assert.Null(result);
            var expected = new List<PointD> { new(100, 100), new(300, 100), new(300, 200), new(100, 200) };
            if (resume)
            {
                Move(80, 220);
                Move(120, 180); // The diagonal crosses (100, 200) between mouse messages.
                Move(120, 120);
                expected.Add(new(120, 180));
                expected.Add(new(120, 120));
            }
            owner?.EndSelection(cursor);
            view?.SimulatePointerUp();
            Assert.NotNull(result);
            FreeformMask reference = FreeformMask.Create(expected, frame.ScreenBounds)!;
            Assert.Equal(reference.Bounds, result.Bounds);
            Assert.Equal(reference.Coverage, result.Coverage);
        }
        finally { view?.ReleaseResources(); }
    });

    [Fact]
    public void SmoothingFollowsSpeedAndKeepsTheTurnAndFinalSampleExact()
    {
        long second = System.Diagnostics.Stopwatch.Frequency;
        PointD start = new(20, 20), first = new(24, 20), next = new(28, 20), turn = new(28, 24);
        FreeformEditSession? edit = new();
        Assert.Equal(first, edit.Filter(start, first, 0, out _));
        FreeformEditSession.Handle(ref edit, Key.G, ModifierKeys.None, [], new RectD(0, 0, 640, 360));
        PointD a = edit!.Filter(start, first, 0, out _);
        PointD slow = edit.Filter(a, next, second / 5, out _);
        Assert.InRange(slow.X, a.X, next.X - .1);
        Assert.Equal(turn, edit.Filter(slow, turn, second / 4, out PointD corner));
        Assert.Equal(next, corner);
        edit.ResetFilter();
        a = edit.Filter(start, first, 0, out _);
        Assert.Equal(next, edit.Filter(a, next, second / 1000, out _));
        PointD final = next.Offset(1, 0);
        Assert.Equal(final, edit.Filter(next, final, second, out _, finish: true));
    }

    [Theory]
    [InlineData(false, "ko-KR", "확정 · 그린 윤곽 취소")]
    [InlineData(true, "ko-KR", "확정 · 그린 윤곽 취소")]
    [InlineData(false, "en-US", "Confirm · Discard the stroke")]
    [InlineData(true, "en-US", "Confirm · Discard the stroke")]
    public void FreeformKeyPanelShowsEnterAndEscOnlyForAnActiveStroke(bool native, string language, string label)
        => StaTestHost.Run(() =>
    {
        using var culture = UiText.UseLanguage(language);
        var pointer = new PointD(300, 300);
        using var view = new KeyPanelSelector(native) { ShowKeyPanel = true, ReadCursor = () => pointer };
        view.Render();
        view.NotifyFirstFramePresented();
        view.SelectMode(CaptureSelectorMode.Freeform);
        view.Render();
        IReadOnlyList<string> Rows() => Assert.IsType<CaptureKeyPanel>(view.KeyPanelForTest).RowTexts;
        Assert.Contains(Rows(), row => row.StartsWith("E · P"));
        Assert.Contains(Rows(), row => row.StartsWith("X · G"));
        Assert.Contains(Rows(), row => row.StartsWith("Ctrl+Z"));
        Assert.DoesNotContain(Rows(), row => row.StartsWith("Enter"));
        view.SimulatePointerDown();
        pointer = new PointD(410, 315); view.SimulatePointerMove();
        pointer = new PointD(310, 430); view.SimulatePointerMove();
        view.Render();
        Assert.Contains($"Enter · Esc — {label}", Rows());
        view.HandleKeyDown(Overlay.KeyArgs(Key.Escape), ModifierKeys.None);
        view.Render();
        Assert.DoesNotContain(Rows(), row => row.StartsWith("Enter"));
    });

    [Theory]
    [InlineData("ko-KR", "자유형")]
    [InlineData("en-US", "Freeform")]
    public void KeyAndAccessibleModeBarEnterAndLeaveTheSameMode(string language, string name) => StaTestHost.Run(() =>
    {
        using var culture = UiText.UseLanguage(language);
        CaptureOverlayView view = View(() => new PointD(200, 150));
        try
        {
            Render(view);
            CaptureModeBar bar = view.ModeBarForTest!;
            var items = Assert.IsType<WrapPanel>(bar.Child);
            Assert.Equal(items.Children.IndexOf(bar.WindowButton) + 1, items.Children.IndexOf(bar.FreeformButton));
            Assert.Equal(name, AutomationProperties.GetName(bar.FreeformButton));
            Assert.Equal("F", AutomationProperties.GetAcceleratorKey(bar.FreeformButton));
            Assert.True(bar.FreeformButton.IsEnabled);
            Assert.False(bar.FreeformButton.IsChecked);

            Press(view, Key.F);
            Assert.Equal(CaptureSelectorMode.Freeform, view.Mode);
            Assert.True(bar.FreeformButton.IsChecked);
            Assert.False(bar.WindowButton.IsChecked);
            Assert.False(bar.RatioButton.IsEnabled);
            Press(view, Key.F);
            Assert.Equal(CaptureSelectorMode.Capture, view.Mode);
            Assert.False(bar.FreeformButton.IsChecked);

            var peer = new RadioButtonAutomationPeer(bar.FreeformButton);
            ((ISelectionItemProvider)peer).Select();
            Assert.Equal(CaptureSelectorMode.Freeform, view.Mode);
            Assert.True(((ISelectionItemProvider)peer).IsSelected);
            bar.CaptureButton.IsChecked = true;
            Assert.Equal(CaptureSelectorMode.Capture, view.Mode);
            bar.FreeformButton.IsChecked = true;
            bar.WindowButton.IsChecked = true;
            Assert.Equal(CaptureSelectorMode.Capture, view.Mode);
            Assert.True(bar.WindowButton.IsChecked);
            bar.FreeformButton.IsChecked = true;
            bar.TextButton.IsChecked = true;
            Assert.Equal(CaptureSelectorMode.Text, view.Mode);
            bar.FreeformButton.IsChecked = true;
            bar.ColorButton.IsChecked = true;
            Assert.Equal(CaptureSelectorMode.Color, view.Mode);
        }
        finally { view.ReleaseResources(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EscapeOrRightButtonDiscardsOnlyTheActiveStroke(bool rightButton) => StaTestHost.Run(() =>
    {
        PointD pointer = new(120, 120);
        CaptureOverlayView view = View(() => pointer);
        int cancelled = 0, confirmed = 0;
        view.CancelRequested += (_, _) => cancelled++;
        view.SelectionConfirmed += (_, _) => confirmed++;
        try
        {
            Render(view);
            Press(view, Key.F);
            view.SimulatePointerDown();
            pointer = new(200, 120); view.SimulatePointerMove();
            pointer = new(120, 200); view.SimulatePointerMove();
            Assert.True(view.FreeformDrawing);
            if (rightButton)
            {
                var right = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
                    { RoutedEvent = UIElement.MouseRightButtonDownEvent };
                Overlay.Invoke(view, "OnMouseRightButtonDown", right);
                Assert.True(right.Handled);
            }
            else Press(view, Key.Escape);
            Assert.False(view.FreeformDrawing);
            Assert.Equal(CaptureSelectorMode.Freeform, view.Mode);
            Assert.Equal(0, cancelled);
            Assert.Equal(0, confirmed);
            view.SimulatePointerUp();
            Assert.Equal(0, confirmed);
            Press(view, Key.Escape);
            Assert.Equal(1, cancelled);
        }
        finally { view.ReleaseResources(); }
    });

    [Fact]
    public void TooSmallAndEmptyStrokesLeaveTheModeReadyForAValidStroke() => StaTestHost.Run(() =>
    {
        PointD pointer = new(100, 100);
        CaptureOverlayView view = View(() => pointer);
        var confirmed = new List<RegionSelectionEventArgs>();
        view.SelectionConfirmed += (_, e) => confirmed.Add(e);
        try
        {
            Render(view);
            view.SelectMode(CaptureSelectorMode.Freeform);
            Draw([new(100, 100), new(107, 100), new(107, 130)], view, p => pointer = p);
            Assert.Empty(confirmed);
            Assert.False(view.FreeformDrawing);
            Assert.Equal(CaptureSelectorMode.Freeform, view.Mode);
            Draw([new(100, 100), new(150, 150), new(200, 200)], view, p => pointer = p);
            Assert.Empty(confirmed);
            Assert.False(view.FreeformDrawing);
            Draw([new(100, 100), new(108, 100), new(108, 108), new(100, 108)], view, p => pointer = p);
            RegionSelectionEventArgs selected = Assert.Single(confirmed);
            Assert.Equal(new RectD(100, 100, 8, 8), selected.BitmapRegion);
            Assert.NotNull(selected.FreeformMask);
        }
        finally { view.ReleaseResources(); }
    });

    [Fact]
    public void RatioAndFixedSizePresetsDoNotChangeAFreeformStroke() => StaTestHost.Run(() =>
    {
        PointD pointer = new(100, 100);
        CaptureOverlayView view = View(() => pointer);
        RegionSelectionEventArgs? confirmed = null;
        view.SelectionConfirmed += (_, e) => confirmed = e;
        try
        {
            Render(view);
            view.SelectRatio(SelectionRatio.Ratio16x9);
            view.PresetSize = new System.Drawing.Size(320, 180);
            view.SelectMode(CaptureSelectorMode.Freeform);
            KeyEventArgs ratioKey = Overlay.KeyArgs(Key.R);
            view.HandleKeyDown(ratioKey, ModifierKeys.None);
            Assert.False(ratioKey.Handled);
            Draw([new(100, 100), new(135, 100), new(100, 157)], view, p => pointer = p);
            Assert.NotNull(confirmed);
            Assert.Equal(new RectD(100, 100, 35, 57), confirmed.BitmapRegion);
            Assert.NotNull(confirmed.FreeformMask);
        }
        finally { view.ReleaseResources(); }
    });

    [Theory]
    [InlineData("CaptureFreeform_Text")]
    [InlineData("CaptureFreeform_Color")]
    [InlineData("CaptureFreeform_Recording")]
    [InlineData("CaptureFreeform_Scrolling")]
    [InlineData("CaptureFreeform_Delay")]
    [InlineData("CaptureFreeform_Editor")]
    public void AnUnavailableRouteShowsItsReasonAndCannotEnterFromKeyOrBar(string reasonKey) => StaTestHost.Run(() =>
    {
        CaptureOverlayView view = View(() => new PointD(200, 150));
        try
        {
            string reason = UiText.Get(reasonKey);
            view.FreeformUnavailableReason = reason;
            Render(view);
            CaptureModeBar bar = view.ModeBarForTest!;
            Assert.False(view.FreeformAvailable);
            Assert.False(bar.FreeformButton.IsEnabled);
            Assert.Equal(Visibility.Visible, bar.FreeformButton.Visibility);
            Assert.Equal(reason, bar.FreeformButton.ToolTip);
            Assert.True(ToolTipService.GetShowOnDisabled(bar.FreeformButton));
            KeyEventArgs key = Overlay.KeyArgs(Key.F);
            view.HandleKeyDown(key, ModifierKeys.None);
            Assert.False(key.Handled);
            bar.ActivateButton(bar.FreeformButton);
            Assert.Equal(CaptureSelectorMode.Capture, view.Mode);
            view.SelectMode(CaptureSelectorMode.Freeform);
            Assert.Equal(CaptureSelectorMode.Capture, view.Mode);
        }
        finally { view.ReleaseResources(); }
    });

    [Fact]
    public void RecordingContextDisablesTheModeAndANewSelectorStartsInCapture() => StaTestHost.Run(() =>
    {
        CaptureOverlayView first = View(() => new PointD(200, 150));
        CaptureOverlayView second = View(() => new PointD(200, 150));
        try
        {
            Render(first);
            first.SelectMode(CaptureSelectorMode.Freeform);
            Assert.Equal(CaptureSelectorMode.Freeform, first.Mode);
            Render(second);
            Assert.Equal(CaptureSelectorMode.Capture, second.Mode);
            Assert.False(second.ModeBarForTest!.FreeformButton.IsChecked);
            second.RecordingSelection = true;
            Assert.False(second.FreeformAvailable);
            Assert.False(second.ModeBarForTest.FreeformButton.IsEnabled);
            second.SelectMode(CaptureSelectorMode.Freeform);
            Assert.Equal(CaptureSelectorMode.Capture, second.Mode);
        }
        finally { first.ReleaseResources(); second.ReleaseResources(); }
    });

    [Fact]
    public void MovingTheStrokeRevealsOnlyItsInteriorWithoutRebuildingTheDesktop() => StaTestHost.Run(() =>
    {
        PointD pointer = new(200, 100);
        CaptureOverlayView view = View(() => pointer);
        try
        {
            Render(view);
            view.SelectMode(CaptureSelectorMode.Freeform);
            view.SimulatePointerDown();
            Render(view);
            int desktopRenders = view.StaticRenderCount, dimmerRenders = view.DimmerRenderCount;
            pointer = new(350, 100); view.SimulatePointerMove(); Render(view);
            pointer = new(200, 250); view.SimulatePointerMove();
            RenderTargetBitmap image = Render(view);
            Assert.True(view.FreeformDrawing);
            Assert.Equal(desktopRenders, view.StaticRenderCount);
            Assert.Equal(dimmerRenders, view.DimmerRenderCount);
            // Keep this exact pixel assertion clear of the real start-point chip near (200,100).
            Assert.False(Overlay.Visual(view, "_anchorVisual").ContentBounds.Contains(new Point(240, 170)));
            Assert.Equal(new byte[] { 0x20, 0x40, 0x60, 0xff }, Pixel(image, 240, 170));
            byte[] outside = Pixel(image, 360, 200);
            Assert.True(outside[0] < 0x20 && outside[1] < 0x40 && outside[2] < 0x60);
        }
        finally { view.ReleaseResources(); }
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void SyntheticDragFlowsThroughTheWindowCompletionWithAlphaAndPinIntent(bool pin, bool enter) => StaTestHost.Run(() =>
    {
        FrozenFrame frame = Overlay.Frame();
        var window = new CaptureOverlayWindow(frame, abortOnFocusLoss: false, showMagnifier: false);
        var view = Assert.IsType<CaptureOverlayView>(window.Content);
        PointD pointer = new(100, 100);
        Configure(view, () => pointer);
        CaptureSelectionCompletedEventArgs? completed = null;
        int confirmations = 0;
        window.SelectionCompleted += (_, e) => { confirmations++; completed = e; };
        try
        {
            Render(view);
            view.SelectMode(CaptureSelectorMode.Freeform);
            pointer = new(100, 100); view.SimulatePointerDown();
            pointer = new(140, 100); view.SimulatePointerMove();
            pointer = new(100, 140); view.SimulatePointerMove();
            if (pin) window.ConfirmSelectionAsPin();
            if (enter) Press(view, Key.Enter);
            Assert.Equal(pin || enter ? 1 : 0, confirmations);
            view.SimulatePointerUp();
            Assert.Equal(1, confirmations);
            Assert.NotNull(completed);
            Assert.Same(frame, completed.Frame);
            Assert.Equal(pin, completed.PinRequested);
            Assert.Equal(new RectD(100, 100, 40, 40), completed.BitmapRegion);
            Assert.True(completed.SelectedBitmap.IsFrozen);
            Assert.Equal(PixelFormats.Bgra32, completed.SelectedBitmap.Format);
            Assert.Equal(new byte[] { 0x20, 0x40, 0x60, 0xff }, Pixel(completed.SelectedBitmap, 5, 5));
            Assert.Equal(new byte[4], Pixel(completed.SelectedBitmap, 35, 35));
            Assert.Equal(new byte[] { 0x20, 0x40, 0x60, 0x80 }, Pixel(completed.SelectedBitmap, 19, 20));
        }
        finally { view.ReleaseResources(); window.Close(); }
    });

    [Fact]
    public void QueuedWpfMovesPreserveTurnsAfterTheLiveCursorReturnsToTheAnchor() => StaTestHost.Run(() =>
    {
        PointD anchor = new(100, 130);
        CaptureOverlayView view = View(() => anchor);
        RegionSelectionEventArgs? completed = null;
        view.SelectionConfirmed += (_, result) => completed = result;
        try
        {
            Render(view);
            view.SelectMode(CaptureSelectorMode.Freeform);
            view.SimulatePointerDown();
            PointD[] samples = [new(240, 130), new(240, 220), new(100, 220)];
            view.ReadMouseMessage = timestamp => samples[timestamp - 1];
            for (int i = 0; i < samples.Length; i++)
            {
                var move = new MouseEventArgs(Mouse.PrimaryDevice, i + 1) { RoutedEvent = UIElement.MouseMoveEvent };
                Overlay.Invoke(view, "OnMouseMove", move);
            }
            view.SimulatePointerUp();
            Assert.NotNull(completed);
            Assert.Equal(new RectD(100, 130, 140, 90), completed.BitmapRegion);
            Assert.All(completed.FreeformMask!.Coverage, alpha => Assert.Equal((byte)255, alpha));
        }
        finally { view.ReleaseResources(); }
    });

    [Fact]
    public void MagnifierStaysOutsideTheFreeformStrokeWhenThereIsRoom() => StaTestHost.Run(() =>
    {
        PointD pointer = new(240, 120);
        var view = new CaptureOverlayView(Overlay.Frame(), showMagnifier: true);
        Configure(view, () => pointer);
        try
        {
            Render(view);
            view.SelectMode(CaptureSelectorMode.Freeform);
            view.SimulatePointerDown();
            pointer = new(540, 120); view.SimulatePointerMove();
            pointer = new(240, 260); view.SimulatePointerMove();
            Render(view);
            Rect image = Assert.IsType<Rect>(view.MagnifierImageBoundsForTest);
            Assert.InRange(image.Left, 0, 240 - image.Width);
        }
        finally { view.ReleaseResources(); }
    });

    [Fact]
    public void SmallPointerStepChangesLocalTilesWithoutRenderingTheWholeView() => StaTestHost.Run(() =>
    {
        PointD pointer = new(30, 130);
        CaptureOverlayView view = View(() => pointer);
        try
        {
            Render(view);
            view.SelectMode(CaptureSelectorMode.Freeform);
            view.SimulatePointerDown();
            pointer = new(600, 130); view.SimulatePointerMove();
            pointer = new(600, 330); view.SimulatePointerMove();
            pointer = new(30, 330); view.SimulatePointerMove();
            CaptureFreeformPreview preview = Assert.IsType<CaptureFreeformPreview>(view.FreeformPreviewForTest);
            Assert.True(view.FreeformStrokeBounds!.Value.Width >= 570);

            // Do not call InvalidateVisual, Render(view), or force a whole-view draw here.
            pointer = new(31, 330); view.SimulatePointerMove();

            Assert.Same(preview, view.FreeformPreviewForTest);
            Assert.InRange(preview.LastChangedTileCount, 1, 4);
            Assert.Equal(64, preview.LastChangedTileBounds.Width);
            Assert.Equal(0, preview.LastChangedTileBounds.Left);
            Assert.True(preview.LastChangedTileCount < preview.TileCount);
        }
        finally { view.ReleaseResources(); }
    });

    [Fact]
    public void InactivePaletteRebuildDropsOldTilesAndReentryUsesNewGuideColor() => StaTestHost.Run(() =>
    {
        PointD pointer = new(200, 100);
        CaptureOverlayView view = View(() => pointer);
        try
        {
            Render(view);
            view.SelectMode(CaptureSelectorMode.Freeform);
            CaptureFreeformPreview original = Assert.IsType<CaptureFreeformPreview>(view.FreeformPreviewForTest);
            view.SelectMode(CaptureSelectorMode.Capture);

            // Supply only this view's palette, then invoke the same pen/rebuild pair used
            // by RenderLayers. Neither the process theme nor a real profile is changed.
            var palette = new Dictionary<string, Brush>(CaptureGuidePalette.Resolve())
            {
                ["CaptureGuide.SelectionBorder"] = Brushes.Red,
            };
            CaptureCueEvidenceTests.UsePalette(view, palette);
            typeof(CaptureOverlayView).GetMethod("BuildGuidePens", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(view, null);
            typeof(CaptureOverlayView).GetMethod("RebuildFreeformPreview", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(view, null);
            Assert.Null(view.FreeformPreviewForTest);
            Assert.True(original.IsDisposed);

            view.SelectMode(CaptureSelectorMode.Freeform);
            CaptureFreeformPreview changed = Assert.IsType<CaptureFreeformPreview>(view.FreeformPreviewForTest);
            Assert.NotSame(original, changed);
            view.SimulatePointerDown();
            pointer = new(350, 100); view.SimulatePointerMove();
            pointer = new(200, 250); view.SimulatePointerMove();
            var tileImage = new RenderTargetBitmap(640, 360, 96, 96, PixelFormats.Pbgra32);
            tileImage.Render(changed.Visual);
            Assert.Equal(new byte[] { 0, 0, 128, 128 }, Pixel(tileImage, 300, 99));
        }
        finally { view.ReleaseResources(); }
    });

    private static CaptureOverlayView View(Func<PointD> cursor)
    {
        var view = new CaptureOverlayView(Overlay.Frame(), showMagnifier: false);
        Configure(view, cursor);
        return view;
    }

    private static void Configure(CaptureOverlayView view, Func<PointD> cursor)
    {
        view.ReadCursor = cursor;
        view.PlaceCursor = _ => throw new InvalidOperationException("This synthetic fixture must not move the real cursor.");
        view.ReadMonitors = () => [new MonitorInfo("fixture", new RectD(0, 0, 640, 360),
            new RectD(0, 0, 640, 360), 96, true)];
        view.DetectWindows = true;
        view.TextCaptureAvailable = true;
        view.CopyColorText = _ => Task.FromResult(true);
        view.ShowModeBar = true;
        view.SimulatedPointerInside = true;
        view.InitializePointer();
    }

    private static void Press(CaptureOverlayView view, Key key) => view.HandleKeyDown(Overlay.KeyArgs(key), ModifierKeys.None);

    private static void Draw(PointD[] points, CaptureOverlayView view, Action<PointD> move)
    {
        move(points[0]);
        view.SimulatePointerDown();
        foreach (PointD point in points.Skip(1)) { move(point); view.SimulatePointerMove(); }
        view.SimulatePointerUp();
    }

    private static RenderTargetBitmap Render(CaptureOverlayView view)
    {
        view.InvalidateVisual();
        view.Measure(new Size(640, 360));
        view.Arrange(new Rect(0, 0, 640, 360));
        view.UpdateLayout();
        var image = new RenderTargetBitmap(640, 360, 96, 96, PixelFormats.Pbgra32);
        image.Render(view);
        return image;
    }

    private static byte[] Pixel(BitmapSource bitmap, int x, int y)
    {
        byte[] pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return pixel;
    }
}
