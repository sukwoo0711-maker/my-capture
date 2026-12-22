using System.Windows;

namespace MyCapture.App.Pinning;

/// <summary>What a mouse press means before a pin's commands run, the same on its WPF window and on its native one.</summary>
internal static class PinPointerRules
{
    /// <summary>WM_MOUSEACTIVATE: Windows asks whether a press on an inactive window makes it the active one.</summary>
    internal const int MouseActivate = 0x0021;

    /// <summary>MA_NOACTIVATE: the press works on the pin and the active window stays active.</summary>
    internal static IntPtr NoActivate => new(3);

    /// <summary>
    /// Whether a press leaves the keys with the window the user types in. A Ctrl press copies text for that window, as
    /// the hover bar's button does, and a middle press resets what the wheel changed, which never took the keys either.
    /// A plain press still picks the pin.
    /// </summary>
    /// <param name="lparam">The message's lParam; its high word is the mouse message that follows.</param>
    /// <param name="control">Whether Ctrl counts for the press (<see cref="PinPressControl.Expects"/>).</param>
    internal static bool KeepsActiveWindow(IntPtr lparam, bool control) => ((lparam.ToInt64() >> 16) & 0xFFFF) switch
    {
        0x0201 or 0x0203 => control, // WM_LBUTTONDOWN, WM_LBUTTONDBLCLK.
        0x0207 or 0x0209 => true,    // WM_MBUTTONDOWN, WM_MBUTTONDBLCLK.
        _ => false,
    };

    /// <summary>
    /// Whether the pointer has left the press far enough to drag, in physical pixels: the Windows distance every other
    /// drag here waits for. Until then the press is a click and the pin neither moves nor snaps.
    /// </summary>
    internal static bool IsDrag(double dx, double dy, double scale) =>
        Math.Abs(dx) >= SystemParameters.MinimumHorizontalDragDistance * scale
        || Math.Abs(dy) >= SystemParameters.MinimumVerticalDragDistance * scale;
}

/// <summary>
/// Whether Ctrl counts for a press. A double-click that began with Ctrl keeps it to the end, so letting go of the key a
/// moment before the second press still copies the text instead of closing the pin.
/// </summary>
internal struct PinPressControl
{
    private bool _first;
    private (int X, int Y) _at;
    private long _until;

    /// <param name="clicks">1 for the first press of a double-click, 2 for its second.</param>
    /// <param name="control">Whether Ctrl is down.</param>
    /// <param name="at">The press on the screen, in physical pixels.</param>
    internal bool Read(int clicks, bool control, (int X, int Y) at)
    {
        if (clicks < 2) (_first, _at, _until) = (control, at, Environment.TickCount64 + NativePinWindowInterop.GetDoubleClickTime());
        return control || _first;
    }

    /// <summary>
    /// Whether Ctrl counts for a press before it arrives, when Windows asks if it activates the window: the second press
    /// of a double-click that began with Ctrl keeps the active window too.
    /// </summary>
    internal readonly bool Expects(bool control, (int X, int Y) at) => control || (_first && Environment.TickCount64 <= _until
        && Math.Abs(at.X - _at.X) <= NativePinWindowInterop.GetSystemMetrics(36) / 2   // SM_CXDOUBLECLK.
        && Math.Abs(at.Y - _at.Y) <= NativePinWindowInterop.GetSystemMetrics(37) / 2); // SM_CYDOUBLECLK.
}
