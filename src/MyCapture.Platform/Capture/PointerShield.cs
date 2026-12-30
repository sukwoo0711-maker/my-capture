using MyCapture.Platform.Interop;

namespace MyCapture.Platform.Capture;

/// <summary>
/// A small window under the pointer that nobody can see. For the window below, the pointer has left, so that
/// nothing lights up, opens or shows a tip there.
/// </summary>
internal sealed class PointerShield
{
    // A hand that rests on the mouse still moves the pointer a little.
    private const int Reach = 8;

    private IntPtr _window;
    private NativeMethods.POINT _center;

    internal static bool WithinReach(NativeMethods.POINT point, NativeMethods.POINT center) =>
        Math.Abs((long)point.X - center.X) <= Reach && Math.Abs((long)point.Y - center.Y) <= Reach;

    internal bool Covers(NativeMethods.POINT point) => _window != IntPtr.Zero && WithinReach(point, _center);

    /// <summary>The nearest places that it leaves open.</summary>
    internal NativeMethods.POINT[] Beside =>
    [
        new() { X = _center.X + Reach + 1, Y = _center.Y }, new() { X = _center.X - Reach - 1, Y = _center.Y },
        new() { X = _center.X, Y = _center.Y + Reach + 1 }, new() { X = _center.X, Y = _center.Y - Reach - 1 },
    ];

    internal bool Put(NativeMethods.POINT point)
    {
        Remove();
        _center = point;
        // Only a window that is topmost from the start gets above the active window of another program: Windows
        // leaves one that is raised later below it. Without a surface it leaves no trace on the screen. Whatever
        // looks up the window here finds a static control, except for its own thread, which looks through it.
        _window = NativeMethods.CreateWindowEx((uint)(NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_NOREDIRECTIONBITMAP
            | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE), "STATIC", null, NativeMethods.WS_POPUP,
            point.X - Reach, point.Y - Reach, Reach * 2 + 1, Reach * 2 + 1, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (_window == IntPtr.Zero) return false;
        NativeMethods.ShowWindow(_window, NativeMethods.SW_SHOWNA);
        return true;
    }

    internal void Remove()
    {
        if (_window != IntPtr.Zero) NativeMethods.DestroyWindow(_window);
        _window = IntPtr.Zero;
    }
}

/// <summary>Whether a hand is moving the pointer, or lets it rest.</summary>
internal sealed class PointerRest
{
    /// <summary>For how many milliseconds a pointer has to stay in its place before it rests.</summary>
    internal const int Time = 250;

    private NativeMethods.POINT _place;
    private long _since = long.MinValue / 2;
    private bool _atStart;
    private NativeMethods.POINT? _returnTo;

    // A toolbar click can start a capture outside its window. Only that untouched
    // starting position may be fetched, even if the first posted wheel failed late.
    internal bool CanFetch(NativeMethods.POINT now) => _atStart && IsHere(now);

    internal NativeMethods.POINT? ReturnTo(NativeMethods.POINT now) => IsHere(now) ? _returnTo : null;

    private bool IsHere(NativeMethods.POINT now) => now.X == _place.X && now.Y == _place.Y;

    internal bool IsMoving(NativeMethods.POINT now, bool isPressed, long time)
    {
        // Small tremors need not delay the wheel, but they do revoke permission to
        // move the pointer across windows or put it back after the user took it.
        if (isPressed || !IsHere(now)) (_atStart, _returnTo) = (false, null);
        if (isPressed || !PointerShield.WithinReach(now, _place)) (_place, _since) = (now, time);
        return time - _since < Time;
    }

    internal void At(NativeMethods.POINT place) => (_place, _atStart, _returnTo) = (place, true, null);

    // Track each successful move, including a nudge if the second OS call fails.
    internal bool Move(NativeMethods.POINT from, NativeMethods.POINT destination, Func<int, int, bool> setPosition)
    {
        if (!setPosition(destination.X, destination.Y)) return false;
        _returnTo ??= from;
        (_place, _atStart) = (destination, false);
        return true;
    }
}
