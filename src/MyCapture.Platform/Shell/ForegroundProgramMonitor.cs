using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Interop;

namespace MyCapture.Platform.Shell;

/// <summary>Observes a single system event on the installing thread's message loop.</summary>
internal sealed class WindowEventSubscription : IDisposable
{
    private readonly WinEventCallback _callback;
    private nint _hook;

    internal WindowEventSubscription(uint eventId, Action changed)
    {
        _callback = (_, _, _, _, _, _, _) => changed();
        _hook = SetWinEventHook(eventId, eventId, 0, _callback, 0, 0, 0);
    }

    internal bool Installed => _hook != 0;

    public void Dispose()
    {
        if (_hook != 0) _ = UnhookWinEvent(_hook);
        _hook = 0;
        GC.KeepAlive(_callback);
    }

    private delegate void WinEventCallback(nint hook, uint eventId, nint window, int idObject, int child, uint thread, uint time);
    [DllImport("user32.dll")] private static extern nint SetWinEventHook(uint min, uint max, nint module,
        WinEventCallback callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
}

/// <summary>Only installed when a user has listed program exceptions. Never reads window text.</summary>
internal sealed class ForegroundProgramMonitor : IDisposable
{
    private readonly WindowEventSubscription _subscription;
    private readonly DispatcherTimer? _fallback;
    private DispatcherOperation? _refresh;

    internal ForegroundProgramMonitor(Action changed)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        _subscription = new WindowEventSubscription(3, () => // EVENT_SYSTEM_FOREGROUND
        {
            // Leave the native callback before releasing or registering shortcuts.
            if (_refresh?.Status != DispatcherOperationStatus.Pending && !dispatcher.HasShutdownStarted)
                _refresh = dispatcher.InvokeAsync(changed, DispatcherPriority.Send);
        });
        if (!_subscription.Installed)
        {
            nint previous = 0;
            _fallback = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Input, (_, _) =>
            {
                nint current = GetForegroundWindow();
                if (current == previous) return;
                previous = current;
                changed();
            }, dispatcher);
        }
    }

    internal static string? ReadProgram()
    {
        nint window = GetForegroundWindow();
        if (window == 0) return null;
        _ = NativeMethods.GetWindowThreadProcessId(window, out uint process);
        if (process == 0 || process == Environment.ProcessId) return null;
        string? name = Path.GetFileName(SourceAppResolver.ReadImagePath(process));
        if (string.Equals(name, "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
        {
            uint child = SourceAppResolver.ResolveContentProcess(SourceAppResolver.ApplicationFrameClass, process,
                () => SourceAppResolver.ReadChildProcessIds(window));
            if (child != 0) name = Path.GetFileName(SourceAppResolver.ReadImagePath(child)) ?? name;
        }
        return name;
    }

    public void Dispose()
    {
        _subscription.Dispose();
        _fallback?.Stop();
        _refresh?.Abort();
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
}
