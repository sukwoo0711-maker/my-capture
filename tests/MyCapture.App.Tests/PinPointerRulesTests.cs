using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using MyCapture.App.Diagnostics;
using MyCapture.App.Pinning;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Pin;
using MyCapture.Core.Primitives;
using MyCapture.Core.Settings;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// What a press means on a pin, on its WPF window and on its native one alike: Ctrl copies without taking the keys from
/// the window the user types in, a press that hardly moves is a click, and a middle click puts zoom and opacity back.
/// Messages go only to the test's own windows, kept off every screen; the real pointer and keyboard are never used.
/// </summary>
public sealed class PinPointerRulesTests
{
    private static readonly RectD Area = new(-12000, -12000, 1600, 1000);
    private const uint MouseActivate = 0x0021, Move = 0x0200, LeftDown = 0x0201, LeftUp = 0x0202, LeftDouble = 0x0203,
        RightDown = 0x0204, MiddleDown = 0x0207, MiddleDouble = 0x0209;
    private const int ControlKey = 0x0008, LeftButton = 0x0001;

    [Fact]
    public void ADoubleClickThatBeganWithCtrlKeepsItAndAnEarlierClickDoesNotLendIt()
    {
        var press = new PinPressControl();
        Assert.True(press.Read(1, control: true, (10, 10)));
        // Windows asks about the second press before it arrives; one next to the first still belongs to it.
        Assert.True(press.Expects(control: false, (11, 10)));
        Assert.False(press.Expects(control: false, (60, 10)));
        Assert.True(press.Read(2, control: false, (11, 10)));

        Assert.False(press.Read(1, control: false, (10, 10)));
        Assert.False(press.Expects(control: false, (10, 10)));
        Assert.False(press.Read(2, control: false, (10, 10)));
        Assert.True(press.Expects(control: true, (10, 10)));
        Assert.True(press.Read(2, control: true, (10, 10)));
    }

    [Theory]
    [InlineData(LeftDown, false, false)]
    [InlineData(LeftDown, true, true)]
    [InlineData(LeftDouble, false, false)]
    [InlineData(LeftDouble, true, true)]
    [InlineData(MiddleDown, false, true)]
    [InlineData(MiddleDouble, false, true)]
    [InlineData(RightDown, false, false)]
    [InlineData(RightDown, true, false)]
    public void OnlyCtrlAndTheMiddleButtonLeaveTheActiveWindowActive(uint message, bool control, bool keeps) =>
        Assert.Equal(keeps, PinPointerRules.KeepsActiveWindow(Activation(message), control));

    [Fact]
    public void ADragStartsAtTheWindowsDistanceOnEitherAxis()
    {
        double x = SystemParameters.MinimumHorizontalDragDistance, y = SystemParameters.MinimumVerticalDragDistance;
        Assert.False(PinPointerRules.IsDrag(x - 1, y - 1, 1));
        Assert.True(PinPointerRules.IsDrag(-x, 0, 1));
        Assert.True(PinPointerRules.IsDrag(0, y, 1));
        // Twice the pixels at 200%.
        Assert.False(PinPointerRules.IsDrag((2 * x) - 1, 0, 2));
        Assert.True(PinPointerRules.IsDrag(2 * x, 0, 2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CtrlDoubleClickCopiesAlsoWhenCtrlIsReleasedBeforeTheSecondPress(bool native) => Run(() =>
    {
        var pin = new Host(native, new PinSettings { CloseOnDoubleClick = true });
        try
        {
            int copies = 0;
            pin.Pin.OcrRequested += (_, _) => copies++;
            pin.Press(control: true);
            Assert.Equal(0, copies);
            Assert.False(pin.IsDragging);
            pin.Press(control: false, twice: true);
            Assert.Equal(1, copies);
            Assert.False(pin.Pin.IsClosed);

            // A plain double-click after it still closes the pin.
            pin.Press(control: false);
            pin.Release();
            pin.Press(control: false, twice: true);
            Assert.Equal(1, copies);
            Assert.True(pin.Pin.IsClosed);
        }
        finally { pin.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACtrlOrMiddlePressDoesNotActivateThePin(bool native) => Run(() =>
    {
        var pin = new Host(native, new PinSettings());
        try
        {
            Assert.NotEqual(3, pin.AskActivation(LeftDown));
            Assert.NotEqual(3, pin.AskActivation(RightDown, control: true));
            Assert.Equal(3, pin.AskActivation(LeftDown, control: true));
            Assert.Equal(3, pin.AskActivation(MiddleDown));
            Assert.False(pin.Pin.IsActive);
        }
        finally { pin.Close(); }
    });

    [Fact]
    public void TextSelectionStillTakesTheKeysWithCtrl() => Run(() =>
    {
        var input = new SyntheticPinDragInput { Modifiers = ModifierKeys.Control };
        var pin = new PinWindow(PinContent.FromText(Picture(), "int value = 42;", isTable: false),
            new PinViewState(320, 180, 1, 1, .1), -11900, -11900, dragInput: input) { ShowActivated = false };
        try
        {
            pin.Show();
            IntPtr handle = new WindowInteropHelper(pin).Handle;
            Assert.Equal(new IntPtr(3), SendMessageW(handle, MouseActivate, handle, Activation(LeftDown)));
            Assert.True(pin.HandleKey(Key.F2, ModifierKeys.None));
            Assert.True(pin.IsTextSelectionMode);
            Assert.NotEqual(new IntPtr(3), SendMessageW(handle, MouseActivate, handle, Activation(LeftDown)));
        }
        finally { pin.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APressThatHardlyMovesNeitherMovesNorSnapsThePinNorHidesItsBar(bool native) => Run(() =>
    {
        var pin = new Host(native, new PinSettings { SnapWhileDragging = true });
        try
        {
            // Five pixels off the work area's edge, which a move of any length used to pull the pin to.
            pin.PlaceAt((int)Area.Left + 5, (int)Area.Top + 200);
            pin.Pin.ShowHoverBar();
            Assert.True(pin.Pin.IsHoverBarShown);
            var start = pin.Pin.PhysicalBounds;
            Assert.Equal(Area.Left + 5, start.Left);
            int distance = (int)Math.Ceiling(SystemParameters.MinimumHorizontalDragDistance * pin.Scale);

            pin.Press(control: false);
            Assert.True(pin.IsDragging);
            pin.MoveBy(distance - 1, 0);
            pin.MoveBy(-(distance - 1), 1);
            Assert.Equal(start, pin.Pin.PhysicalBounds);
            Assert.True(pin.Pin.IsHoverBarShown);
            pin.Release();
            Assert.Equal(start, pin.Pin.PhysicalBounds);
            Assert.True(pin.Pin.IsHoverBarShown);

            // From the Windows distance on it is the same drag as before, whole and snapping.
            pin.Press(control: false);
            pin.MoveBy(-distance, 0);
            Assert.False(pin.Pin.IsHoverBarShown);
            Assert.Equal(Area.Left, pin.Pin.PhysicalBounds.Left);
            pin.MoveBy(140, 60);
            pin.Release();
            Assert.Equal(start.Left + 140, pin.Pin.PhysicalBounds.Left);
            Assert.Equal(start.Top + 60, pin.Pin.PhysicalBounds.Top);
        }
        finally { pin.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APressOnTheEdgeThatHardlyMovesKeepsTheZoom(bool native) => Run(() =>
    {
        var pin = new Host(native, new PinSettings(), press: new Point(1, 40));
        try
        {
            int zooms = 0;
            pin.Pin.UserZoomChanged += _ => zooms++;
            pin.Press(control: false);
            Assert.True(pin.IsDragging);
            pin.MoveBy(-1, 0);
            Assert.Equal(1, pin.Pin.State.Zoom);
            Assert.Equal(0, zooms);
            pin.MoveBy(-40, 0);
            Assert.True(pin.Pin.State.Zoom > 1);
            Assert.True(zooms > 0);
            pin.Release();
        }
        finally { pin.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMiddleClickPutsZoomAndOpacityBackAroundThePointer(bool native) => Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        var pin = new Host(native, new PinSettings { InitialOpacity = .9, CloseOnDoubleClick = true });
        try
        {
            var start = pin.Pin.PhysicalBounds;
            int zooms = 0;
            pin.Pin.UserZoomChanged += _ => zooms++;
            pin.Wheel(240);
            pin.Wheel(-240, control: true);
            Assert.Equal(1.21, pin.Pin.State.Zoom, 6);
            Assert.True(pin.Pin.State.Opacity < .9);
            Assert.NotEqual(start, pin.Pin.PhysicalBounds);
            zooms = 0;

            // Twice quickly: the pin neither closes nor moves away, and the second one changes nothing more.
            pin.MiddlePress();
            Assert.Equal(1, pin.Pin.State.Zoom);
            Assert.Equal(.9, pin.Pin.State.Opacity, 6);
            Assert.Equal(1, zooms);
            // The zoom goes around the pointer as the wheel's did, so the pin is back where it started.
            Assert.InRange(pin.Pin.PhysicalBounds.Left - start.Left, -1, 1);
            Assert.InRange(pin.Pin.PhysicalBounds.Top - start.Top, -1, 1);
            var reset = pin.Pin.PhysicalBounds;
            Assert.StartsWith("100% · ", pin.Pin.FeedbackTextForTest, StringComparison.Ordinal);
            Assert.EndsWith("불투명도 90%", pin.Pin.FeedbackTextForTest, StringComparison.Ordinal);
            pin.MiddlePress(twice: true);
            Assert.Equal(1, zooms);
            Assert.Equal(reset, pin.Pin.PhysicalBounds);
            Assert.False(pin.Pin.IsClosed);
            Assert.False(pin.IsDragging);

            // During a drag it does nothing; the left button owns the pin.
            pin.Wheel(120);
            pin.Press(control: false);
            pin.MiddlePress();
            Assert.Equal(1.1, pin.Pin.State.Zoom, 6);
            pin.Release();
        }
        finally { pin.Close(); }
    });

    [Fact]
    public void AMiddleClickOnAFoldedPinLeavesItsZoom() => Run(() =>
    {
        var pin = new Host(native: false, new PinSettings { InitialOpacity = 1 });
        try
        {
            pin.Pin.State.SetZoom(1.5);
            pin.Pin.ToggleCollapsed();
            pin.Wheel(-120, control: true);
            Assert.Equal(.9, pin.Pin.State.Opacity, 6);
            pin.MiddlePress();
            Assert.Equal(1, pin.Pin.State.Opacity, 6);
            Assert.Equal(1.5, pin.Pin.State.Zoom, 6);
            Assert.True(pin.Pin.State.IsCollapsed);
        }
        finally { pin.Close(); }
    });

    // ----- Harness: the same presses on either window -----

    private sealed class Host
    {
        private readonly SyntheticPinDragInput _input = new();
        private readonly NativePinWindow? _native;
        private readonly NativePinHost? _host;
        private readonly Point _local;
        private Point _pressed;

        internal Host(bool native, PinSettings settings, Point? press = null)
        {
            _local = press ?? new Point(60, 40);
            PinContent content = PinContent.FromImage(Picture());
            var state = new PinViewState(320, 180, 1, settings.InitialOpacity, .1);
            Pin = new PinWindow(content, state, -11500, -11600, () => settings, _input)
            {
                ShowActivated = false,
                ReadWorkArea = static _ => Area,
                ReadSnapDisplays = static () => [new("stand-in", Area, Area, 1)],
                ReadSnapTargets = static () => [],
                DragDesktopForTest = static () => Area,
            };
            if (native)
            {
                _host = NativePinHost.Create(Pin, content, -11500, -11600, 1);
                Pin.UseNativeHost(_host);
                _native = _host.Window;
                _native.LiveClipForTest = Area;
                _host.ReadModifiers = () => _input.Modifiers;
            }
            Pin.Present();
            _input.Anchor = _local;
        }

        internal PinWindow Pin { get; }

        // Not through the WPF pin's own move, which keeps a pin that is not being dragged on the real desktop.
        internal void PlaceAt(int left, int top)
        {
            if (_native is not null) Pin.MovePhysicalForTest(left, top);
            else Assert.True(SetWindowPos(new WindowInteropHelper(Pin).Handle, IntPtr.Zero, left, top, 0, 0,
                0x0001 | 0x0004 | 0x0010)); // NOSIZE | NOZORDER | NOACTIVATE.
        }

        internal double Scale => _native?.DpiScale ?? VisualTreeHelperScale(Pin);
        internal bool IsDragging => _native?.IsDragging ?? _input.Captured;

        internal void Press(bool control, bool twice = false)
        {
            var bounds = Pin.PhysicalBounds;
            _pressed = new Point(bounds.Left + (_local.X * Scale), bounds.Top + (_local.Y * Scale));
            _input.Modifiers = control ? ModifierKeys.Control : ModifierKeys.None;
            if (_native is not null) Send(twice ? LeftDouble : LeftDown, LeftButton | (control ? ControlKey : 0), _pressed);
            else
            {
                _input.CursorPosition = ((int)_pressed.X, (int)_pressed.Y);
                if (twice) _input.DoubleClick(Pin); else _input.Down(Pin);
            }
        }

        /// <summary>Moves the pointer to a distance from the press.</summary>
        internal void MoveBy(int x, int y)
        {
            Point at = new(_pressed.X + x, _pressed.Y + y);
            if (_native is not null) Send(Move, LeftButton, at);
            else
            {
                _input.CursorPosition = ((int)at.X, (int)at.Y);
                _input.Move(Pin);
            }
        }

        internal void Release()
        {
            if (_native is not null) Send(LeftUp, 0, _pressed); else _input.Up(Pin);
        }

        internal void MiddlePress(bool twice = false)
        {
            var bounds = Pin.PhysicalBounds;
            Point at = Pin.State.Zoom == 1 ? _pressed : new Point(bounds.Left, bounds.Top);
            at = _wheel ?? at;
            if (_native is not null) Send(twice ? MiddleDouble : MiddleDown, 0x0010, at);
            else
            {
                _input.Anchor = new Point((at.X - bounds.Left) / Scale, (at.Y - bounds.Top) / Scale);
                Pin.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Middle) { RoutedEvent = Mouse.PreviewMouseDownEvent });
                _input.Anchor = _local;
            }
        }

        private Point? _wheel;

        internal void Wheel(int delta, bool control = false)
        {
            var bounds = Pin.PhysicalBounds;
            _wheel ??= new Point(bounds.Left + 60, bounds.Top + 40);
            if (_native is not null) _native.Wheel(delta, _wheel.Value, control);
            else if (control) Pin.HandleMouseWheel(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta) { RoutedEvent = Mouse.MouseWheelEvent }, ModifierKeys.Control);
            else Pin.ResidentProbeWheelAt(delta, _wheel.Value);
        }

        internal int AskActivation(uint message, bool control = false)
        {
            _input.Modifiers = control ? ModifierKeys.Control : ModifierKeys.None;
            IntPtr handle = _native?.Handle ?? new WindowInteropHelper(Pin).Handle;
            return (int)SendMessageW(handle, MouseActivate, handle, Activation(message));
        }

        internal void Close()
        {
            if (!Pin.IsClosed) Pin.Close();
            else if (Pin.IsLeaving) Pin.CompleteExit(releaseBuffers: false);
        }

        private void Send(uint message, int keys, Point screen)
        {
            RectD at = _native!.DisplayedBounds;
            _ = SendMessageW(_native.Handle, message, new IntPtr(keys),
                new IntPtr((((int)(screen.Y - at.Top) & 0xFFFF) << 16) | ((int)(screen.X - at.Left) & 0xFFFF)));
        }

        private static double VisualTreeHelperScale(PinWindow pin) => System.Windows.Media.VisualTreeHelper.GetDpi(pin).DpiScaleX;
    }

    private static IntPtr Activation(uint message) => new((int)(message << 16) | 1); // HTCLIENT.

    private static BitmapSource Picture() => PinNativeTestImages.Picture(320, 180);

    private static void Run(Action test) => StaTestHost.Run(() =>
    {
        bool? motion = FluidMotion.AnimationsEnabledOverrideForTest;
        Func<IntPtr, double?>? scale = NativePinWindow.ReadWindowScaleForTest;
        Func<Window, bool> exclusion = PinHoverBar.ApplyCaptureExclusion;
        FluidMotion.AnimationsEnabledOverrideForTest = false;
        NativePinWindow.ReadWindowScaleForTest = static _ => null;
        PinHoverBar.ApplyCaptureExclusion = static _ => true;
        try
        {
            test();
            PinNativeSpeedTestWait.Until(() => NativePinWindow.LiveWindowCount == 0);
        }
        finally
        {
            FluidMotion.AnimationsEnabledOverrideForTest = motion;
            NativePinWindow.ReadWindowScaleForTest = scale;
            PinHoverBar.ApplyCaptureExclusion = exclusion;
        }
    });

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr window, uint message, IntPtr wparam, IntPtr lparam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
