using System.Runtime.InteropServices;
using System.Text;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Interop;

namespace MyCapture.Platform.Capture;

/// <summary>Injects one scroll step into a previously resolved target window.</summary>
public interface IScrollInputSink
{
    /// <summary>Freeze a native pane for this capture only. Scripted sinks have no child windows.</summary>
    IScrollInputSink? BindTarget(IntPtr targetWindow, PointD screenPoint) => this;
    bool TargetMatches(IntPtr targetWindow, PointD screenPoint) => true;

    /// <summary>Turns the wheel down at a point, or up for a negative number of notches.</summary>
    bool ScrollDown(IntPtr targetWindow, PointD screenPoint, int notches);

    /// <summary>
    /// From now on moves the pointer to each point and turns the real wheel there, for a window that answers
    /// nothing else. False when it does so already or cannot.
    /// </summary>
    bool TakePointer(IntPtr targetWindow) => false;

    /// <summary>Whether it turns the real wheel.</summary>
    bool HasPointer => false;

    /// <summary>Whether the window drops all but one of the notches that come before it has drawn again.</summary>
    bool TurnsOneByOne => false;

    /// <summary>Whether a key is down with which the wheel zooms or scrolls to the side instead.</summary>
    bool IsModifierDown => false;

    /// <summary>Whether the user is moving the pointer that the real wheel needs, or holds a button.</summary>
    bool IsPointerInUse => false;

    /// <summary>
    /// Puts the pointer where the real wheel is about to turn. True when the window has not seen it there until
    /// now, and needs a moment: many windows drop a wheel that comes before the pointer.
    /// </summary>
    bool ShowPointer(IntPtr targetWindow, PointD screenPoint) => false;

    /// <summary>
    /// Hides the pointer from the window below it, so that nothing lights up or opens there. True when the
    /// window has seen it until now, and needs a moment. While the user moves it, it stays in sight.
    /// </summary>
    bool HidePointer(IntPtr targetWindow) => false;

    /// <summary>Allow clicks while the capture waits for user input, without moving the pointer.</summary>
    void UncoverPointer() { }

    /// <summary>
    /// The window sees the pointer again. It is back where it was taken from, unless the user has moved it since.
    /// </summary>
    void ReturnPointer() { }
}

/// <summary>
/// Posts WM_MOUSEWHEEL to the child under the captured viewport after confirming that child
/// still belongs to the originally selected top-level window. This avoids global SendInput
/// accidentally scrolling the tray or another app while the user invokes cancellation.
/// Apps from the Store take no such message, and WPF scrolls only what the pointer is over. They get
/// the real wheel: the pointer is taken there, unless the user needs it, and is put back afterwards.
/// </summary>
public sealed class NativeScrollInputSink : IScrollInputSink
{
    private const int RightButton = 0x02, MiddleButton = 0x04, XButton1 = 0x05, XButton2 = 0x06;
    // The app's sink is a singleton. Never carry a captured pane into the next gesture.
    private readonly IntPtr _pane;
    private readonly PointerRest _rest = new();

    public NativeScrollInputSink() { }
    private NativeScrollInputSink(IntPtr pane)
    {
        _pane = pane;
        if (NativeMethods.GetCursorPos(out NativeMethods.POINT point)) _rest.At(point);
    }

    public bool HasPointer { get; private set; }

    public bool TurnsOneByOne { get; private init; }

    // Windows look at the keyboard, whatever the message says.
    public bool IsModifierDown => IsDown(NativeMethods.VK_CONTROL) || IsDown(NativeMethods.VK_SHIFT) || IsDown(NativeMethods.VK_MENU);

    public bool IsPointerInUse => HasPointer && NativeMethods.GetCursorPos(out NativeMethods.POINT now) && IsInUse(now);

    internal PointerShield Shield { get; } = new();

    public IScrollInputSink? BindTarget(IntPtr targetWindow, PointD screenPoint)
    {
        IntPtr pane = ResolvePane(targetWindow, screenPoint, out _);
        if (pane == IntPtr.Zero) return null;
        var name = new StringBuilder(32);
        string kind = NativeMethods.GetClassName(pane, name, name.Capacity) > 0 ? name.ToString() : string.Empty;
        bool isWpf = kind.StartsWith("HwndWrapper[", StringComparison.Ordinal);
        var sink = new NativeScrollInputSink(pane) { TurnsOneByOne = isWpf };
        if (isWpf || kind == "Windows.UI.Core.CoreWindow") sink.TakePointer(targetWindow);
        return sink;
    }

    public bool TargetMatches(IntPtr targetWindow, PointD screenPoint) =>
        ResolvePane(targetWindow, screenPoint, out _) != IntPtr.Zero;

    private IntPtr ResolvePane(IntPtr targetWindow, PointD screenPoint, out NativeMethods.POINT point)
    {
        point = new NativeMethods.POINT
        {
            X = (int)Math.Round(screenPoint.X),
            Y = (int)Math.Round(screenPoint.Y),
        };
        return ResolvePane(targetWindow, point);
    }

    private IntPtr ResolvePane(IntPtr targetWindow, NativeMethods.POINT point)
    {
        if (targetWindow == IntPtr.Zero) return IntPtr.Zero;
        IntPtr child = NativeMethods.WindowFromPoint(point);
        if (child == IntPtr.Zero || (_pane != IntPtr.Zero && child != _pane)) return IntPtr.Zero;

        IntPtr root = NativeMethods.GetAncestor(child, NativeMethods.GA_ROOT);
        if (root == IntPtr.Zero)
        {
            root = child;
        }

        return root == targetWindow ? child : IntPtr.Zero;
    }

    public bool ScrollDown(IntPtr targetWindow, PointD screenPoint, int notches)
    {
        if (targetWindow == IntPtr.Zero) return false;
        if (notches == 0) return true;
        IntPtr child = ResolvePane(targetWindow, screenPoint, out NativeMethods.POINT point);
        if (child == IntPtr.Zero) return false;

        if (HasPointer) return TurnRealWheel(targetWindow, point, -notches);
        // A browser looks up the window at this point itself, and finds the shield.
        if (Shield.Covers(point))
        {
            foreach (NativeMethods.POINT other in Shield.Beside)
            {
                if (ResolvePane(targetWindow, other) != child) continue;
                point = other;
                break;
            }
        }

        int delta = checked(-notches * NativeMethods.WHEEL_DELTA);
        uint packedDelta = unchecked((uint)(delta & 0xFFFF) << 16);
        uint packedPoint = unchecked((uint)(ushort)point.X | ((uint)(ushort)point.Y << 16));

        return NativeMethods.PostMessage(
            child,
            NativeMethods.WM_MOUSEWHEEL,
            new IntPtr(unchecked((int)packedDelta)),
            new IntPtr(unchecked((int)packedPoint)));
    }

    public bool TakePointer(IntPtr targetWindow)
    {
        if (_pane == IntPtr.Zero || HasPointer) return false;
        // With the other settings, the wheel scrolls the active window instead of the one under the pointer.
        return HasPointer = CanRouteWheel(targetWindow);
    }

    private static bool CanRouteWheel(IntPtr targetWindow) =>
        NativeMethods.GetForegroundWindow() == targetWindow
            || (NativeMethods.SystemParametersInfo(NativeMethods.SPI_GETMOUSEWHEELROUTING, 0, out uint routing, 0)
                && routing == NativeMethods.MOUSEWHEEL_ROUTING_MOUSE_POS);

    public bool HidePointer(IntPtr targetWindow)
    {
        if (_pane == IntPtr.Zero || !NativeMethods.GetCursorPos(out NativeMethods.POINT now)) return false;
        bool moving = IsInUse(now);
        if (!IsOver(targetWindow, now))
        {
            Shield.Remove();
            return false;
        }
        if (moving) return true;
        if (Shield.Covers(now) || !Shield.Put(now)) return false;
        return true;
    }

    // Nothing pulls the pointer out of the user's hand, or gets between it and what they are about to click.
    // Where they leave it is where it goes back to.
    private bool IsInUse(NativeMethods.POINT now)
    {
        bool pressed = IsDown(NativeMethods.VK_LBUTTON) || IsDown(RightButton) || IsDown(MiddleButton)
            || IsDown(XButton1) || IsDown(XButton2);
        if (!_rest.IsMoving(now, pressed, Environment.TickCount64)) return false;
        Shield.Remove();
        return true;
    }

    public void UncoverPointer()
    {
        Shield.Remove();
        // A held modifier short-circuits the usual mouse check.
        if (NativeMethods.GetCursorPos(out var now)) IsInUse(now);
    }

    public void ReturnPointer()
    {
        if (HasPointer && NativeMethods.GetCursorPos(out NativeMethods.POINT now) && !IsInUse(now)
            && _rest.ReturnTo(now) is { } before && !IsSame(now, before))
            NativeMethods.SetCursorPos(before.X, before.Y);
        Shield.Remove();
    }

    public bool ShowPointer(IntPtr targetWindow, PointD screenPoint) => HasPointer && CanRouteWheel(targetWindow)
        && ResolvePane(targetWindow, screenPoint, out NativeMethods.POINT point) != IntPtr.Zero
        && PlacePointer(targetWindow, point, out bool isNew) && isNew;

    private bool PlacePointer(IntPtr targetWindow, NativeMethods.POINT point, out bool isNew)
    {
        isNew = false;
        if (!NativeMethods.GetCursorPos(out NativeMethods.POINT now) || IsInUse(now)) return false;
        if (!_rest.CanFetch(now) && !IsOver(targetWindow, now)) return false;
        bool stationary = IsSame(now, point);
        isNew = !stationary || Shield.Covers(now);
        Shield.Remove();
        // Only an uncovered, stationary pointer needs a nudge to tell the window
        // it is there again. Keep both positions inside the bound pane.
        if (isNew && stationary)
        {
            var beside = new NativeMethods.POINT { X = point.X + 1, Y = point.Y };
            if (ResolvePane(targetWindow, beside) == IntPtr.Zero) beside.X = point.X - 1;
            if (ResolvePane(targetWindow, beside) != IntPtr.Zero
                && !_rest.Move(now, beside, NativeMethods.SetCursorPos)) return false;
        }
        if (isNew && (!_rest.Move(now, point, NativeMethods.SetCursorPos)
            || !NativeMethods.GetCursorPos(out now) || !IsSame(now, point))) return false;
        return IsOver(targetWindow, point);
    }

    private bool TurnRealWheel(IntPtr targetWindow, NativeMethods.POINT point, int notches)
    {
        if (!CanRouteWheel(targetWindow) || !PlacePointer(targetWindow, point, out _)) return false;
        var turn = new NativeMethods.INPUT { type = NativeMethods.INPUT_MOUSE };
        turn.mi.dwFlags = NativeMethods.MOUSEEVENTF_WHEEL;
        turn.mi.mouseData = unchecked((uint)(Math.Sign(notches) * NativeMethods.WHEEL_DELTA));
        NativeMethods.INPUT[] turns = [.. Enumerable.Repeat(turn, Math.Abs(notches))];
        // The foreground, routing setting or child under the pointer can change between turns.
        // Do not retry a partially delivered batch: that would scroll some rows twice.
        if (!NativeMethods.GetCursorPos(out var now) || IsInUse(now) || !PointerShield.WithinReach(now, point)
            || ResolvePane(targetWindow, now) == IntPtr.Zero || IsModifierDown || !CanRouteWheel(targetWindow)) return false;
        return NativeMethods.SendInput((uint)turns.Length, turns, Marshal.SizeOf<NativeMethods.INPUT>()) == turns.Length;
    }

    private static bool IsDown(int key) => NativeMethods.GetAsyncKeyState(key) < 0;

    private static bool IsOver(IntPtr targetWindow, NativeMethods.POINT point) =>
        NativeMethods.GetAncestor(NativeMethods.WindowFromPoint(point), NativeMethods.GA_ROOT) == targetWindow;

    private static bool IsSame(NativeMethods.POINT a, NativeMethods.POINT b) => a.X == b.X && a.Y == b.Y;
}
