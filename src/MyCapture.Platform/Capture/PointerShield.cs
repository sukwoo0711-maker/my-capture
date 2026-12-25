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

    internal bool Covers(NativeMethods.POINT point) => _window != IntPtr.Zero
        && Math.Abs(point.X - _center.X) <= Reach && Math.Abs(point.Y - _center.Y) <= Reach;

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
