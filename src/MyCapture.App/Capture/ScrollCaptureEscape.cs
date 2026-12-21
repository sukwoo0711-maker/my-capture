using MyCapture.Platform.Shell;

namespace MyCapture.App.Capture;

/// <summary>
/// Esc cancels a running capture. The scroll loop can independently claim Enter to keep verified rows.
/// A one-shot registration keeps the original window in the foreground without a keyboard hook.
/// </summary>
internal sealed class ScrollCaptureEscape : IDisposable
{
    internal const int HotkeyId = 0x5A11;
    internal const int FinishId = 0x5A12;
    private readonly int _id;
    private const int HotkeyMessage = 0x0312;
    private readonly NativeMessageWindow _window;
    private readonly IntPtr _handle;
    private readonly Action _pressed;
    private readonly Action<IntPtr> _unregister;
    private bool _claimed = true;

    private ScrollCaptureEscape(NativeMessageWindow window, int id, Action pressed, Action<IntPtr> unregister)
    {
        _window = window;
        _handle = window.Handle;
        _id = id;
        _pressed = pressed;
        _unregister = unregister;
        window.MessageReceived += OnMessage;
    }

    internal bool IsClaimed => _claimed;

    /// <summary>
    /// Claims Esc for <paramref name="cancel"/>, or returns null when another program owns it (the tray
    /// command still cancels). The seams default to <c>RegisterHotKey</c> with MOD_NOREPEAT, as the
    /// selector's own Esc claim; the test assembly never lets the default claim the user's key.
    /// </summary>
    internal static ScrollCaptureEscape? TryClaim(NativeMessageWindow? window, Action cancel,
        Func<IntPtr, bool>? register = null, Action<IntPtr>? unregister = null) =>
        Claim(window, HotkeyId, 0x1B, cancel, register, unregister);

    internal static ScrollCaptureEscape? TryClaimFinish(NativeMessageWindow? window, Action finish,
        Func<IntPtr, bool>? register = null, Action<IntPtr>? unregister = null) =>
        Claim(window, FinishId, 0x0D, finish, register, unregister);

    private static ScrollCaptureEscape? Claim(NativeMessageWindow? window, int id, uint key, Action pressed,
        Func<IntPtr, bool>? register, Action<IntPtr>? unregister)
    {
        ArgumentNullException.ThrowIfNull(pressed);
        if (window is null) return null;
        register ??= handle => !NativeCaptureOverlay.SuppressSystemEscapeHotkey
            && NativeSelectorInterop.RegisterHotKey(handle, id, 0x4000, key);
        if (!register(window.Handle)) return null;
        return new ScrollCaptureEscape(window, id, pressed,
            unregister ?? (handle => _ = NativeSelectorInterop.UnregisterHotKey(handle, id)));
    }

    private void OnMessage(object? sender, NativeWindowMessageEventArgs e)
    {
        if (!_claimed || e.Message != HotkeyMessage || e.WParam.ToInt64() != _id) return;
        e.Handled = true;
        // Release before callbacks can open a new window or pump another message.
        Dispose();
        _pressed();
    }

    public void Dispose()
    {
        if (!_claimed) return;
        _claimed = false;
        _window.MessageReceived -= OnMessage;
        _unregister(_handle);
    }
}
