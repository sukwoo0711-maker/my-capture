using System.Runtime.InteropServices;
using System.Text;
using MyCapture.Platform.Interop;

namespace MyCapture.Platform.Capture;

/// <summary>
/// The application that wrote the clipboard, and its window when that is the one in front. The copy came from the
/// application, though not surely from the tab, sheet or document the window shows by now.
/// </summary>
/// <param name="ProcessId">The process that owns the clipboard.</param>
/// <param name="Window">The window in front when it belongs to that process; otherwise zero.</param>
/// <param name="ClipboardVersion">The clipboard's sequence number the owner was read at.</param>
public sealed record ClipboardCopyOrigin(uint ProcessId, IntPtr Window, string ClassName, string Title, uint ClipboardVersion)
{
    /// <summary>
    /// Null when nothing or this application owns the clipboard. Cheap enough for the UI thread: a few window-manager
    /// calls that never wait for the other process.
    /// </summary>
    public static ClipboardCopyOrigin? Find()
    {
        uint version = GetClipboardSequenceNumber();
        IntPtr owner = GetClipboardOwner(), window = GetForegroundWindow();
        if (owner == IntPtr.Zero) return null;
        _ = NativeMethods.GetWindowThreadProcessId(owner, out uint process);
        if (process == 0 || process == (uint)Environment.ProcessId) return null;
        if (window != IntPtr.Zero)
        {
            _ = NativeMethods.GetWindowThreadProcessId(window, out uint windowProcess);
            if (windowProcess != process) window = IntPtr.Zero;
        }
        if (window == IntPtr.Zero) return new(process, window, string.Empty, string.Empty, version);
        var name = new StringBuilder(NativeMethods.MaxClassNameLength + 1);
        _ = NativeMethods.GetClassName(window, name, name.Capacity);
        // Another process's title comes from the window manager; no message is sent to the window.
        return new(process, window, name.ToString(), new WindowTitleService().ReadTitle(window), version);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardOwner();

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();
}
