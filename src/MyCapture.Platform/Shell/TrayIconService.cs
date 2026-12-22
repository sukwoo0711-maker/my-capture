using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using MyCapture.Platform.Interop;

namespace MyCapture.Platform.Shell;

public enum TrayIconState
{
    Idle,
    Capturing,
    Busy,
    Error,
}

public enum TrayBalloonKind
{
    Information,
    Warning,
    Error,
}

/// <summary>Absolute paths to the four small, taskbar-safe state ICO assets.</summary>
public sealed record TrayIconAssets(string Idle, string Capturing, string Busy, string Error);

/// <summary>
/// Owns the notification-area icon through Shell_NotifyIcon, including icon state,
/// a native keyboard-accessible context menu, and recovery after Explorer restarts.
/// </summary>
/// <remarks>
/// The taskbar can refuse the icon at sign-in, while Explorer restarts, or when it is busy. That is never
/// an error for the caller: the app starts and captures without the icon, which is added again later.
/// </remarks>
public sealed class TrayIconService : IDisposable
{
    internal delegate bool ShellNotify(uint operation, ref NativeMethods.NOTIFYICONDATA data);

    private const uint IconId = 1;
    private const uint MenuCapture = 100;
    private const uint MenuGallery = 101;
    private const uint MenuSettings = 102;
    private const uint MenuExit = 103;
    private const uint MenuCaptureWindow = 104;
    private const uint MenuCaptureFullScreen = 105;
    private const uint MenuRepeatLastRegion = 106;
    private const uint MenuDelayedCapture = 107;
    private const uint MenuScrollingCapture = 108;
    private const uint MenuRecordRegion = 109;
    // Deliberately apart from the 10x run so concurrently added commands cannot share an id.
    private const uint MenuCaptureText = 120;
    // Submenu branch for the capture group. TrackPopupMenuEx returns the selected item id;
    // popup handles never reach DispatchMenuCommand, so a fixed id above the leaves is safe.
    private const uint MenuCaptureBranch = 200;

    private readonly NativeMessageWindow _window;
    private readonly TrayIconAssets _assets;
    private readonly ILogger<TrayIconService> _log;
    private readonly Dictionary<TrayIconState, IntPtr> _icons = [];
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private DispatcherTimer? _retry;
    private TrayIconState _state;
    private int _captureCount;
    private int _failedAdds;
    private bool _initialized;
    private bool _added;
    private bool _adding;
    private bool _changing;
    private uint _changes;
    private int _taskbars;
    private bool _usesVersion4;
    private bool _scrollingCaptureActive;
    private bool _hotkeysPaused;
    private long _pointerCame, _pointerSeen = long.MinValue / 2;
    private bool _pointerSettled;
    private volatile bool _disposed;

    public TrayIconService(
        NativeMessageWindow window,
        TrayIconAssets assets,
        ILogger<TrayIconService> log)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _window.MessageReceived += OnMessageReceived;
    }

    public event EventHandler? CaptureRequested;
    public event EventHandler? GalleryRequested;
    public event EventHandler? SettingsRequested;
    public event EventHandler? ExitRequested;
    public event EventHandler? CaptureWindowRequested;
    public event EventHandler? CaptureFullScreenRequested;
    public event EventHandler? RepeatLastRegionRequested;
    public event EventHandler? DelayedCaptureRequested;
    public event EventHandler? ScrollingCaptureRequested;
    public event EventHandler? RecordRegionRequested;
    public event EventHandler? CaptureTextRequested;

    /// <summary>
    /// The pointer stays on the icon or its button goes down, which comes before a click on it. Raised once
    /// per visit; a pointer that only crosses the icon on its way elsewhere is gone sooner.
    /// </summary>
    public event EventHandler? PointerSettled;

    public TrayIconState State => _state;

    public int CaptureCount => _captureCount;

    internal const int PointerSettledMs = 60, PointerLeftMs = 500;

    /// <summary>True once <see cref="Initialize"/> has run; updates before that throw.</summary>
    public bool IsInitialized => _initialized;

    /// <summary>
    /// How long to wait before each new attempt to add the icon. After the last one only a new taskbar
    /// or a change of the icon tries again, so an idle app does not keep asking.
    /// </summary>
    internal IReadOnlyList<TimeSpan> RetryDelays { get; set; } =
        [.. new[] { 1, 2, 4, 8, 16, 32 }.Select(seconds => TimeSpan.FromSeconds(seconds))];

    internal ShellNotify NotifyShell { get; set; } = NativeMethods.Shell_NotifyIcon;

    public Action<string, string, TrayBalloonKind>? NotificationPresenter { get; set; }
    public Action? MenuPresenter { get; set; }
    /// <summary>Reports keyboard (true) or pointer (false) activation immediately before its queued UI action.</summary>
    public Action<bool>? InputOriginChanged { get; set; }

    public void Initialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_initialized)
        {
            throw new InvalidOperationException("The tray icon has already been initialized.");
        }

        try
        {
            IntPtr idle = LoadIcon(_assets.Idle);
            _icons.Add(TrayIconState.Idle, idle);
            _icons.Add(TrayIconState.Capturing, LoadIcon(_assets.Capturing));
            _icons.Add(TrayIconState.Busy, LoadIcon(_assets.Busy));
            _icons.Add(TrayIconState.Error, LoadIcon(_assets.Error));
            _initialized = true;
        }
        catch
        {
            DestroyLoadedIcons();
            throw;
        }

        AddIcon();
    }

    public void SetState(TrayIconState state)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureInitialized();

        _state = state;
        ModifyIcon(NativeMethods.NIF_ICON | NativeMethods.NIF_TIP | NativeMethods.NIF_SHOWTIP);
    }

    /// <summary>Changes the scrolling menu label between start and cancel on its next open.</summary>
    public void SetScrollingCaptureActive(bool active)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _scrollingCaptureActive = active;
    }

    /// <summary>Says in the tooltip that the shortcuts are off, or takes that line away.</summary>
    public void SetHotkeysPaused(bool paused)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureInitialized();

        _hotkeysPaused = paused;
        ModifyIcon(NativeMethods.NIF_TIP | NativeMethods.NIF_SHOWTIP);
    }

    /// <summary>
    /// Removes the icon and posts the registered TaskbarCreated message so diagnostics
    /// can verify Explorer-restart recovery without actually restarting Explorer.
    /// </summary>
    public bool PostExplorerRestartDiagnostic()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureInitialized();

        if (_added)
        {
            NativeMethods.NOTIFYICONDATA data = CreateData();
            if (!NotifyShell(NativeMethods.NIM_DELETE, ref data)) throw NewWin32Exception("remove the tray icon for diagnostics");
            _added = false;
        }

        return _window.Post(_window.TaskbarCreatedMessage, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Whether this process currently believes its shell icon is installed.</summary>
    public bool IsAdded => _added;


    public void SetCaptureCount(int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureInitialized();

        _captureCount = Math.Max(0, count);
        ModifyIcon(NativeMethods.NIF_TIP | NativeMethods.NIF_SHOWTIP);
    }

    public void ShowBalloon(
        string title,
        string message,
        TrayBalloonKind kind = TrayBalloonKind.Information,
        bool playSound = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureInitialized();

        if (NotificationPresenter is { } presenter)
        {
            QueueShellAction(() => presenter(title, message, kind));
            return;
        }
        NativeMethods.NOTIFYICONDATA data = CreateData();
        data.uFlags = NativeMethods.NIF_INFO;
        data.szInfoTitle = Truncate(title, 63);
        data.szInfo = Truncate(message, 255);
        data.dwInfoFlags = kind switch
        {
            TrayBalloonKind.Warning => NativeMethods.NIIF_WARNING,
            TrayBalloonKind.Error => NativeMethods.NIIF_ERROR,
            _ => NativeMethods.NIIF_INFO,
        };

        if (!playSound)
        {
            data.dwInfoFlags |= NativeMethods.NIIF_NOSOUND;
        }

        if (!NotifyShell(NativeMethods.NIM_MODIFY, ref data))
        {
            _log.LogWarning("Could not show a tray notification. Win32 error {Error}", Marshal.GetLastWin32Error());
        }
    }

    private NativeMethods.NOTIFYICONDATA CreateAddData()
    {
        NativeMethods.NOTIFYICONDATA data = CreateData();
        data.uFlags = NativeMethods.NIF_MESSAGE |
                      NativeMethods.NIF_ICON |
                      NativeMethods.NIF_TIP |
                      NativeMethods.NIF_SHOWTIP;
        data.uCallbackMessage = NativeMethods.NOTIFYICON_CALLBACK_MESSAGE;
        data.hIcon = IconForState();
        data.szTip = BuildTooltip();
        return data;
    }

    private void AddIcon()
    {
        _retry?.Stop();
        NativeMethods.NOTIFYICONDATA data = CreateAddData();
        if (!NotifyShell(NativeMethods.NIM_ADD, ref data))
        {
            RetryLater("add", Marshal.GetLastWin32Error());
            return;
        }

        data.uTimeoutOrVersion = NativeMethods.NOTIFYICON_VERSION_4;
        OnIconAdded(NotifyShell(NativeMethods.NIM_SETVERSION, ref data));
    }

    /// <summary>
    /// Adds the icon again off the dispatcher: a taskbar that does not answer holds each call for seconds.
    /// </summary>
    private void AddIconInBackground()
    {
        if (_adding || _added || _disposed) return;
        _adding = true;
        ShellNotify shell = NotifyShell;
        NativeMethods.NOTIFYICONDATA data = CreateAddData();
        _ = Task.Run(() =>
        {
            // An add that timed out may still have reached the taskbar, which then refuses a second one.
            bool added = shell(NativeMethods.NIM_ADD, ref data) || shell(NativeMethods.NIM_MODIFY, ref data);
            int error = Marshal.GetLastWin32Error();
            data.uTimeoutOrVersion = NativeMethods.NOTIFYICON_VERSION_4;
            bool version4 = added && shell(NativeMethods.NIM_SETVERSION, ref data);
            if (added && _disposed) _ = shell(NativeMethods.NIM_DELETE, ref data);
            _ = _dispatcher.BeginInvoke(new Action(() =>
            {
                _adding = false;
                if (_disposed) return;
                if (added)
                {
                    _log.LogInformation("Added the tray icon after {Count} failed attempts", _failedAdds);
                    OnIconAdded(version4);
                    // The state may have changed while the taskbar was answering.
                    ModifyIcon(NativeMethods.NIF_ICON | NativeMethods.NIF_TIP | NativeMethods.NIF_SHOWTIP);
                }
                else if (!_added)
                {
                    RetryLater("add", error);
                }
            }));
        });
    }

    private void OnIconAdded(bool version4)
    {
        _added = true;
        _failedAdds = 0;
        _usesVersion4 = version4;
        if (!version4)
        {
            _log.LogWarning(
                "Shell_NotifyIcon NIM_SETVERSION failed; using legacy callback semantics");
        }
    }

    private void RetryLater(string action, int error)
    {
        _added = false;
        _log.LogWarning("Could not {Action} the tray icon. Win32 error {Error}; failed attempts before this: {Count}",
            action, error, _failedAdds);
        if (_failedAdds >= RetryDelays.Count) return;
        if (_retry is null)
        {
            _retry = new DispatcherTimer(DispatcherPriority.Background, _dispatcher);
            _retry.Tick += (_, _) =>
            {
                _retry.Stop();
                AddIconInBackground();
            };
        }

        _retry.Stop();
        _retry.Interval = RetryDelays[_failedAdds++];
        _retry.Start();
    }

    /// <summary>
    /// Tells the taskbar off the dispatcher. It answers when it has time: right after a window comes up that is
    /// many milliseconds, which a drag in the selector would lose. One change is on its way at a time, so
    /// changes arrive in order, and the ones asked for meanwhile go together as the icon should look by then.
    /// </summary>
    private void ModifyIcon(uint flags)
    {
        if (!_added)
        {
            // There is no icon to change; the next attempt adds it as it should look by then.
            if (_retry?.IsEnabled != true) AddIconInBackground();
            return;
        }

        _changes |= flags;
        if (_changing) return;
        _changing = true;

        NativeMethods.NOTIFYICONDATA data = CreateData();
        data.uFlags = _changes;
        _changes = 0;

        if ((data.uFlags & NativeMethods.NIF_ICON) != 0)
        {
            data.hIcon = IconForState();
        }

        if ((data.uFlags & NativeMethods.NIF_TIP) != 0)
        {
            data.szTip = BuildTooltip();
        }

        ShellNotify shell = NotifyShell;
        int taskbar = _taskbars;
        _ = Task.Run(() =>
        {
            bool changed = shell(NativeMethods.NIM_MODIFY, ref data);
            int error = Marshal.GetLastWin32Error();
            _ = _dispatcher.BeginInvoke(new Action(() =>
            {
                _changing = false;
                if (_disposed) return;
                // A taskbar that started meanwhile was given the icon as it looked then.
                if (!changed && _added && taskbar == _taskbars) RetryLater("update", error);
                else if (_changes != 0) ModifyIcon(0);
            }));
        });
    }

    private void OnMessageReceived(object? sender, NativeWindowMessageEventArgs e)
    {
        if (e.Message == _window.TaskbarCreatedMessage)
        {
            if (_initialized)
            {
                _taskbars++;
                _added = false;
                _failedAdds = 0;
                AddIcon();
                if (_added) _log.LogInformation("Restored tray icon after Explorer restart");
            }

            return;
        }

        if (e.Message != NativeMethods.NOTIFYICON_CALLBACK_MESSAGE)
        {
            return;
        }

        int notification = unchecked((ushort)(e.LParam.ToInt64() & 0xFFFF));
        switch (notification)
        {
            case NativeMethods.NIN_SELECT:
            case NativeMethods.NIN_KEYSELECT:
            case NativeMethods.WM_LBUTTONUP:
            case NativeMethods.WM_LBUTTONDBLCLK:
                e.Handled = true;
                // Explorer can deliver callbacks synchronously. Never open WPF windows
                // or run a nested native menu loop on its SendMessage call stack.
                QueueShellAction(() => GalleryRequested?.Invoke(this, EventArgs.Empty), IsKeyboardActivation(notification, e.WParam));
                break;

            case NativeMethods.WM_CONTEXTMENU:
            case NativeMethods.WM_RBUTTONUP:
                e.Handled = true;
                NativeMethods.POINT? anchor = _usesVersion4 ? PointFromPackedValue(e.WParam) : null;
                QueueShellAction(() => ShowContextMenu(anchor), IsKeyboardActivation(notification, e.WParam));
                break;

            case NativeMethods.WM_MOUSEMOVE:
            case NativeMethods.WM_LBUTTONDOWN:
                NotePointer(Environment.TickCount64, pressed: notification == NativeMethods.WM_LBUTTONDOWN);
                break;
        }
    }

    /// <summary>The taskbar repeats its message for as long as the pointer moves on the icon and says nothing when it leaves.</summary>
    internal void NotePointer(long now, bool pressed = false)
    {
        if (now - _pointerSeen > PointerLeftMs)
        {
            _pointerCame = now;
            _pointerSettled = false;
        }
        _pointerSeen = now;
        if (_pointerSettled || !pressed && now - _pointerCame < PointerSettledMs) return;
        _pointerSettled = true;
        QueueShellAction(() => PointerSettled?.Invoke(this, EventArgs.Empty));
    }

    internal static bool IsKeyboardActivation(int notification, nint packedPoint) =>
        notification == NativeMethods.NIN_KEYSELECT
        || (notification == NativeMethods.WM_CONTEXTMENU && unchecked((int)packedPoint) == -1);

    private void QueueShellAction(Action action, bool? keyboardInput = null) => _dispatcher.BeginInvoke(new Action(() =>
    {
        if (!_disposed)
        {
            // A programmatic notification is not new input. Only the native activation callbacks
            // supply an origin; the existing background-notification path keeps the current mode.
            if (keyboardInput is bool keyboard) InputOriginChanged?.Invoke(keyboard);
            action();
        }
    }));

    private void ShowContextMenu(NativeMethods.POINT? shellAnchor)
    {
        if (MenuPresenter is { } presenter)
        {
            _ = NativeMethods.SetForegroundWindow(_window.Handle);
            presenter();
            return;
        }
        IntPtr menu = NativeMethods.CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            throw NewWin32Exception("create the tray context menu");
        }

        try
        {
            // Capture commands live in one submenu (Windows tray convention: grouped
            // actions, then destinations, then settings/exit).
            IntPtr captureMenu = NativeMethods.CreatePopupMenu();
            if (captureMenu == IntPtr.Zero)
            {
                throw NewWin32Exception("create the capture submenu");
            }

            try
            {
                AppendMenu(captureMenu, NativeMethods.MF_STRING, MenuCapture, UiText.Get("Text_2C20ADDA2018"));
                AppendMenu(captureMenu, NativeMethods.MF_STRING, MenuCaptureText, UiText.Get("TextCapture_Title"));
                AppendMenu(captureMenu, NativeMethods.MF_STRING, MenuCaptureWindow, UiText.Get("Text_EA1FBABE64F3"));
                AppendMenu(captureMenu, NativeMethods.MF_STRING, MenuCaptureFullScreen, UiText.Get("Text_65BB6610ACA0"));
                AppendMenu(
                    captureMenu,
                    NativeMethods.MF_STRING,
                    MenuScrollingCapture,
                    _scrollingCaptureActive ? UiText.Get("Text_E8B876F98CD8") : UiText.Get("Text_4DBA30197C0A"));
                AppendMenu(captureMenu, NativeMethods.MF_STRING, MenuRepeatLastRegion, UiText.Get("Text_878A28AF568C"));
                AppendMenu(captureMenu, NativeMethods.MF_STRING, MenuDelayedCapture, UiText.Get("Text_38FF9B0AA541"));
                AppendMenu(captureMenu, NativeMethods.MF_STRING, MenuRecordRegion, UiText.Get("Text_4F5AF20FAA6E"));
                AppendMenu(
                    menu,
                    NativeMethods.MF_POPUP | NativeMethods.MF_STRING,
                    (uint)captureMenu,
                    UiText.Get("Text_50EE4EA7C243"));
            }
            catch
            {
                _ = NativeMethods.DestroyMenu(captureMenu);
                throw;
            }

            AppendMenu(menu, NativeMethods.MF_STRING, MenuGallery, UiText.Get("Text_8739F6684453"));
            AppendMenu(menu, NativeMethods.MF_STRING, MenuSettings, UiText.Get("Text_00480581AAB5"));
            AppendMenu(menu, NativeMethods.MF_STRING, MenuExit, UiText.Get("Text_72B6DBA8AAC5"));
            _ = NativeMethods.SetMenuDefaultItem(menu, MenuCapture, 0);

            NativeMethods.POINT point;
            if (shellAnchor is NativeMethods.POINT providedAnchor)
            {
                point = providedAnchor;
            }
            else if (!NativeMethods.GetCursorPos(out point))
            {
                throw NewWin32Exception("locate the tray context menu");
            }

            _ = NativeMethods.SetForegroundWindow(_window.Handle);
            uint selected = NativeMethods.TrackPopupMenuEx(
                menu,
                NativeMethods.TPM_RIGHTBUTTON | NativeMethods.TPM_RETURNCMD,
                point.X,
                point.Y,
                _window.Handle,
                IntPtr.Zero);

            DispatchMenuCommand(selected);
            _ = NativeMethods.PostMessage(
                _window.Handle,
                NativeMethods.WM_NULL,
                IntPtr.Zero,
                IntPtr.Zero);
        }
        finally
        {
            _ = NativeMethods.DestroyMenu(menu);
        }
    }

    private void DispatchMenuCommand(uint selected)
    {
        switch (selected)
        {
            case MenuCapture:
                CaptureRequested?.Invoke(this, EventArgs.Empty);
                break;
            case MenuCaptureWindow:
                CaptureWindowRequested?.Invoke(this, EventArgs.Empty);
                break;
            case MenuCaptureFullScreen:
                CaptureFullScreenRequested?.Invoke(this, EventArgs.Empty);
                break;
            case MenuScrollingCapture:
                ScrollingCaptureRequested?.Invoke(this, EventArgs.Empty);
                break;
            case MenuRepeatLastRegion:
                RepeatLastRegionRequested?.Invoke(this, EventArgs.Empty);
                break;
            case MenuDelayedCapture:
                DelayedCaptureRequested?.Invoke(this, EventArgs.Empty);
                break;
            case MenuRecordRegion:
                RecordRegionRequested?.Invoke(this, EventArgs.Empty);
                break;
            case MenuCaptureText:
                CaptureTextRequested?.Invoke(this, EventArgs.Empty);
                break;
            case MenuGallery:
                GalleryRequested?.Invoke(this, EventArgs.Empty);
                break;
            case MenuSettings:
                SettingsRequested?.Invoke(this, EventArgs.Empty);
                break;
            case MenuExit:
                ExitRequested?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    private static NativeMethods.POINT PointFromPackedValue(IntPtr packed)
    {
        long value = packed.ToInt64();
        return new NativeMethods.POINT
        {
            X = unchecked((short)(value & 0xFFFF)),
            Y = unchecked((short)((value >> 16) & 0xFFFF)),
        };
    }

    private void AppendMenu(IntPtr menu, uint flags, uint command, string? label)
    {
        if (!NativeMethods.AppendMenu(menu, flags, command, label))
        {
            throw NewWin32Exception("build the tray context menu");
        }
    }

    private NativeMethods.NOTIFYICONDATA CreateData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>(),
        hWnd = _window.Handle,
        uID = IconId,
        szTip = string.Empty,
        szInfo = string.Empty,
        szInfoTitle = string.Empty,
    };

    private IntPtr IconForState() => _icons.TryGetValue(_state, out IntPtr icon)
        ? icon
        : _icons[TrayIconState.Idle];

    private string BuildTooltip()
    {
        string status = _state switch
        {
            TrayIconState.Capturing => UiText.Get("Text_73FE4A51DAAE"),
            TrayIconState.Busy => UiText.Get("Text_9DEC678AE6FF"),
            TrayIconState.Error => UiText.Get("Text_84DD6E381DCA"),
            _ => UiText.Get("Text_F296CB19F0A2"),
        };

        return ComposeTooltip(MyCapture.Core.Platform.AppIdentity.Label, status, _captureCount, _hotkeysPaused);
    }

    /// <summary>
    /// The icon's tooltip: name, state and count, whether the shortcuts are off, then what a left and a
    /// right click do, since a tray icon shows neither on its own.
    /// </summary>
    internal static string ComposeTooltip(string label, string status, int captureCount, bool hotkeysPaused = false) =>
        Truncate(label + "\n" + UiText.Format("Text_608AF5822E3A", status, captureCount)
            + (hotkeysPaused ? "\n" + UiText.Get("Tray_HotkeysPaused") : string.Empty)
            + "\n" + UiText.Get("Onboard_TrayTipActions"), 127);

    private IntPtr LoadIcon(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Tray icon asset was not found.", path);
        }

        uint dpi = NativeMethods.GetDpiForWindow(_window.Handle);
        dpi = dpi == 0 ? 96u : dpi;
        int width = Math.Max(16, NativeMethods.GetSystemMetricsForDpi(NativeMethods.SM_CXSMICON, dpi));
        int height = Math.Max(16, NativeMethods.GetSystemMetricsForDpi(NativeMethods.SM_CYSMICON, dpi));
        IntPtr icon = NativeMethods.LoadImage(
            IntPtr.Zero,
            path,
            NativeMethods.IMAGE_ICON,
            width,
            height,
            NativeMethods.LR_LOADFROMFILE);

        return icon != IntPtr.Zero
            ? icon
            : throw NewWin32Exception($"load tray icon '{path}'");
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private static Win32Exception NewWin32Exception(string action)
    {
        int error = Marshal.GetLastWin32Error();
        return new Win32Exception(error, $"Could not {action}. Win32 error {error}.");
    }

    private void EnsureInitialized()
    {
        if (!_initialized)
        {
            throw new InvalidOperationException("The tray icon has not been initialized.");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _retry?.Stop();
        _window.MessageReceived -= OnMessageReceived;

        if (_added)
        {
            NativeMethods.NOTIFYICONDATA data = CreateData();
            if (!NotifyShell(NativeMethods.NIM_DELETE, ref data))
            {
                _log.LogDebug("Shell_NotifyIcon NIM_DELETE failed during shutdown");
            }

            _added = false;
        }

        DestroyLoadedIcons();
    }

    private void DestroyLoadedIcons()
    {
        foreach (IntPtr icon in _icons.Values.Distinct())
        {
            if (icon != IntPtr.Zero)
            {
                _ = NativeMethods.DestroyIcon(icon);
            }
        }

        _icons.Clear();
    }
}
