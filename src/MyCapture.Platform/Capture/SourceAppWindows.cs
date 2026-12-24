using System.Runtime.InteropServices;
using System.Text;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Interop;

namespace MyCapture.Platform.Capture;

/// <summary>An open window the user could switch to.</summary>
public readonly record struct SourceAppWindow(IntPtr Handle, string Title);

/// <summary>
/// Goes back to the window a capture came from. When only its application is known, the window that is still
/// open is closer to what was captured than another copy of the application.
/// </summary>
public static partial class SourceAppWindows
{
    private const long WS_EX_APPWINDOW = 0x00040000L;
    private const uint GW_OWNER = 4;
    private const int SW_RESTORE = 9;

    /// <summary>
    /// The application's windows from the front, minimized ones included. The application is the recorded
    /// executable or, once an update has moved a Store application, its ID. Only window and process properties
    /// are read, never a message sent, so a window that does not respond cannot hold this up.
    /// </summary>
    public static IReadOnlyList<SourceAppWindow> Read(string appPath, string appUserModelId)
    {
        var windows = new List<SourceAppWindow>();
        var applications = new Dictionary<uint, bool>();
        var titles = new WindowTitleService();
        var className = new StringBuilder(NativeMethods.MaxClassNameLength + 1);

        bool Callback(IntPtr hwnd, IntPtr data)
        {
            if (!IsOnTaskbar(hwnd)) return true;
            // As a capture keeps it.
            string title = HangulText.Compose(titles.ReadTitle(hwnd));
            string name = WindowCandidateService.ReadClassName(hwnd, className);
            if (string.IsNullOrWhiteSpace(title)
                || name is WindowCandidateService.DesktopWindowClass or WindowCandidateService.DesktopWorkerClass) return true;
            _ = NativeMethods.GetWindowThreadProcessId(hwnd, out uint processId);
            processId = SourceAppResolver.ResolveContentProcess(name, processId, () => SourceAppResolver.ReadChildProcessIds(hwnd));
            if (!applications.TryGetValue(processId, out bool matches))
                applications[processId] = matches = SourceAppResolver.IsApp(processId, appPath, appUserModelId);
            if (matches) windows.Add(new SourceAppWindow(hwnd, title));
            return true;
        }

        _ = NativeMethods.EnumWindows(Callback, IntPtr.Zero);
        return windows;
    }

    /// <summary>The window with the captured title, otherwise the application's front window; zero when none is open.</summary>
    public static IntPtr Choose(IReadOnlyList<SourceAppWindow> windows, string title)
    {
        ArgumentNullException.ThrowIfNull(windows);
        foreach (SourceAppWindow window in windows)
            if (title.Length > 0 && string.Equals(window.Title, title, StringComparison.Ordinal)) return window.Handle;
        return windows.Count > 0 ? windows[0].Handle : IntPtr.Zero;
    }

    /// <summary>Restores the window when it is minimized and activates it, or the dialog it is waiting on.</summary>
    public static void BringForward(IntPtr window)
    {
        if (NativeMethods.IsIconic(window)) _ = ShowWindowAsync(window, SW_RESTORE);
        IntPtr dialog = IsWindowEnabled(window) ? IntPtr.Zero : GetLastActivePopup(window);
        _ = NativeMethods.SetForegroundWindow(
            dialog != IntPtr.Zero && NativeMethods.IsWindowVisible(dialog) && IsWindowEnabled(dialog) ? dialog : window);
    }

    /// <summary>
    /// The rule the taskbar uses. A window on another virtual desktop is cloaked: starting the application
    /// here disturbs less than switching desktops.
    /// </summary>
    private static bool IsOnTaskbar(IntPtr hwnd)
    {
        if (!NativeMethods.IsWindowVisible(hwnd)) return false;
        long style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        bool listed = (style & WS_EX_APPWINDOW) != 0
            || (style & (NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE)) == 0
                && GetWindow(hwnd, GW_OWNER) == IntPtr.Zero;
        return listed && !WindowCandidateService.IsCloaked(hwnd);
    }

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetWindow(IntPtr window, uint relation);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetLastActivePopup(IntPtr window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowEnabled(IntPtr window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindowAsync(IntPtr window, int command);
}
