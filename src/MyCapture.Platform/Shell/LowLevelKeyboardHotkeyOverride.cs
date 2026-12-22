using System.Runtime.InteropServices;
using MyCapture.Core.Settings;
using MyCapture.Platform.Interop;

namespace MyCapture.Platform.Shell;

/// <summary>
/// Claims consented hotkeys with a low-level hook on a dedicated message-pump thread.
/// </summary>
/// <remarks>
/// Windows removes a hook whose callback once answered too late and tells nobody. That is most likely
/// while the PC wakes up, so the hook is installed again after a resume and after an unlock.
/// </remarks>
public sealed class LowLevelKeyboardHotkeyOverride : IHotkeyOverride
{
    private static readonly TimeSpan ThreadTimeout = TimeSpan.FromSeconds(2);
    private readonly object _gate = new();
    private readonly IntPtr _window;
    private readonly NativeMessageWindow _messages;
    private bool _observingMessages;
    private bool _observingSession;
    private LowLevelHotkeyClaim[] _claims = [];
    private HookThread? _worker;
    private bool _disposed;

    /// <summary>Creates an override that posts commands to the existing shell window.</summary>
    public LowLevelKeyboardHotkeyOverride(NativeMessageWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        _window = window.Handle;
        _messages = window;
    }

    /// <inheritdoc />
    public bool TryClaim(int id, Hotkey hotkey)
    {
        ArgumentNullException.ThrowIfNull(hotkey);
        if (!hotkey.IsAssigned || !hotkey.IsSafeGlobalShortcut ||
            (hotkey.Modifiers & (HotkeyModifiers.Alt | HotkeyModifiers.Windows)) != 0)
        {
            return false;
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            LowLevelHotkeyClaim[] previous = Volatile.Read(ref _claims);
            if (previous.Any(claim => claim.Id != id && claim.Hotkey == hotkey))
            {
                return false;
            }

            if (_worker is not null && !_worker.Thread.IsAlive)
            {
                _worker = null;
            }

            if (_worker is not null && _worker.IsStopping)
            {
                return false;
            }

            if (_worker is null)
            {
                _worker = new HookThread(this);
                _worker.Thread.Start();
                if (!_worker.Ready.Task.Wait(ThreadTimeout) || !_worker.Ready.Task.Result)
                {
                    StopWorker();
                    return false;
                }
            }

            LowLevelHotkeyClaim[] next = [.. previous.Where(claim => claim.Id != id), new(id, hotkey)];
            if (!_observingMessages)
            {
                _observingMessages = true;
                _messages.MessageReceived += OnMessageReceived;
            }
            _observingSession = _observingSession || WTSRegisterSessionNotification(_window, 0);
            Volatile.Write(ref _claims, next);
            return true;
        }
    }

    /// <inheritdoc />
    public void Release(int id)
    {
        lock (_gate)
        {
            LowLevelHotkeyClaim[] next = [.. Volatile.Read(ref _claims).Where(claim => claim.Id != id)];
            Volatile.Write(ref _claims, next);
            if (next.Length == 0)
            {
                StopWorker();
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Volatile.Write(ref _claims, []);
            StopWorker();
        }
    }

    /// <summary>The hook now installed, for tests; zero while no worker runs.</summary>
    internal IntPtr HookForTest => Volatile.Read(ref _worker)?.Hook ?? IntPtr.Zero;

    private void StopWorker()
    {
        if (_observingMessages)
        {
            _messages.MessageReceived -= OnMessageReceived;
            _observingMessages = false;
        }
        if (_observingSession)
        {
            _ = WTSUnRegisterSessionNotification(_window);
            _observingSession = false;
        }
        if (_worker is null) return;
        _worker.Stop();
        if (_worker.Thread.Join(ThreadTimeout))
        {
            _worker = null;
        }
    }

    private void OnMessageReceived(object? sender, NativeWindowMessageEventArgs args)
    {
        // Lock, unlock and reconnection, or the PC waking up: a key-up may be missing and the hook may be gone.
        if (args.Message == NativeMethods.WM_WTSSESSION_CHANGE
            || args.Message == NativeMethods.WM_POWERBROADCAST && args.WParam == NativeMethods.PBT_APMRESUMEAUTOMATIC)
            Volatile.Read(ref _worker)?.Reinstall();
    }

    [DllImport("wtsapi32.dll")] private static extern bool WTSRegisterSessionNotification(IntPtr window, uint flags);
    [DllImport("wtsapi32.dll")] private static extern bool WTSUnRegisterSessionNotification(IntPtr window);

    private sealed class HookThread
    {
        private const uint ReinstallMessage = NativeMethods.WM_APP + 1;
        private readonly LowLevelKeyboardHotkeyOverride _owner;
        private readonly NativeMethods.LowLevelKeyboardProc _callback;
        internal LowLevelHotkeyState Keys { get; } = new();
        private IntPtr _hook;
        private uint _threadId;
        private int _stopRequested;

        internal HookThread(LowLevelKeyboardHotkeyOverride owner)
        {
            _owner = owner;
            _callback = OnKeyboard;
            Thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "MyCapture.HotkeyOverride",
                // Every key waits for this thread, and Windows drops a hook that answers late.
                Priority = ThreadPriority.AboveNormal,
            };
        }

        internal Thread Thread { get; }
        internal TaskCompletionSource<bool> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool IsStopping => Volatile.Read(ref _stopRequested) != 0;
        internal IntPtr Hook => Volatile.Read(ref _hook);

        /// <summary>Forgets held keys and installs the hook again on its own thread.</summary>
        internal void Reinstall()
        {
            Keys.ResetOnNextInput();
            uint threadId = Volatile.Read(ref _threadId);
            if (threadId != 0) _ = NativeMethods.PostThreadMessage(threadId, ReinstallMessage, IntPtr.Zero, IntPtr.Zero);
        }

        internal void Stop()
        {
            Interlocked.Exchange(ref _stopRequested, 1);
            Unhook();
            uint threadId = Volatile.Read(ref _threadId);
            if (threadId != 0)
            {
                _ = NativeMethods.PostThreadMessage(threadId, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            }
        }

        private void Run()
        {
            WindowEventSubscription? desktopHook = null;
            try
            {
                // Establish the message queue before making its thread ID visible to Stop.
                _ = NativeMethods.PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
                Volatile.Write(ref _threadId, NativeMethods.GetCurrentThreadId());
                if (IsStopping) return;
                if (!Install() || IsStopping) return;

                // Secure desktop transitions (including UAC) can hide key-up.
                // Watch only EVENT_SYSTEM_DESKTOPSWITCH on our own message loop.
                desktopHook = new WindowEventSubscription(0x0020, Keys.ResetOnNextInput);
                Ready.TrySetResult(true);
                while (!IsStopping && NativeMethods.GetMessage(out NativeMethods.MSG message, IntPtr.Zero, 0, 0) > 0)
                {
                    // Low-level hook callbacks are dispatched by GetMessage itself.
                    if (message.hwnd == IntPtr.Zero && message.message == ReinstallMessage) _ = Install();
                }
            }
            finally
            {
                desktopHook?.Dispose();
                Unhook();
                Ready.TrySetResult(false);
                GC.KeepAlive(_callback);
            }
        }

        /// <summary>
        /// Installs the hook, then removes the one it replaces. The old handle never tells whether Windows
        /// already dropped it; when the new one fails, the old one stays.
        /// </summary>
        private bool Install()
        {
            IntPtr hook = NativeMethods.SetWindowsHookEx(
                NativeMethods.WH_KEYBOARD_LL,
                Marshal.GetFunctionPointerForDelegate(_callback),
                NativeMethods.GetModuleHandle(null),
                0);
            if (hook == IntPtr.Zero) return false;
            Unhook(Interlocked.Exchange(ref _hook, hook));
            return true;
        }

        private void Unhook() => Unhook(Interlocked.Exchange(ref _hook, IntPtr.Zero));

        private static void Unhook(IntPtr hook)
        {
            if (hook != IntPtr.Zero) _ = NativeMethods.UnhookWindowsHookEx(hook);
        }

        private IntPtr OnKeyboard(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0)
            {
                uint message = unchecked((uint)wParam.ToInt64());
                uint virtualKey = unchecked((uint)Marshal.ReadInt32(lParam));
                LowLevelHotkeyMatch match = Keys.Process(virtualKey, message,
                    Volatile.Read(ref _owner._claims), CurrentModifiers, out var modifiers);

                if (match.Swallow)
                {
                    if (match.CommandId is int id)
                    {
                        _ = NativeMethods.PostMessage(
                            _owner._window, NativeMethods.WM_HOTKEY, new IntPtr(id),
                            new IntPtr((long)(virtualKey << 16) | (uint)modifiers));
                    }

                    return new IntPtr(1);
                }
            }

            return NativeMethods.CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        }

        private static HotkeyModifiers CurrentModifiers()
        {
            HotkeyModifiers modifiers = HotkeyModifiers.None;
            if (IsDown(NativeMethods.VK_CONTROL)) modifiers |= HotkeyModifiers.Control;
            if (IsDown(NativeMethods.VK_SHIFT)) modifiers |= HotkeyModifiers.Shift;
            if (IsDown(NativeMethods.VK_MENU)) modifiers |= HotkeyModifiers.Alt;
            if (IsDown(NativeMethods.VK_LWIN) || IsDown(NativeMethods.VK_RWIN)) modifiers |= HotkeyModifiers.Windows;
            return modifiers;
        }

        private static bool IsDown(int key) => (NativeMethods.GetAsyncKeyState(key) & 0x8000) != 0;

    }
}
