using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using MyCapture.App.Capture;
using MyCapture.App.Themes;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Display;

namespace MyCapture.App.Pinning;

// A live direct capture owns its own immutable rectangle. Neither session data, closed-pin
// history, clipboard provenance nor the global "repeat last capture" can grant this command.
internal sealed record PinRefreshTarget(PinManager Manager, RegionHistoryEntry Source)
{
    internal static RegionHistoryEntry? Remember(CaptureSelectionCompletedEventArgs selection)
    {
        if (!selection.PinRequested || !selection.RecordForRepeat || selection.Freeform is not null
            || selection.TextCapture || selection.PracticeTarget is not null) return null;
        RectD desktop = selection.Frame.ScreenBounds;
        RectD local = selection.BitmapRegion;
        var area = new RectD(desktop.Left + local.Left, desktop.Top + local.Top, local.Width, local.Height);
        if (area.ClampTo(desktop) != area || area.ToPixelBounds() != area || area.IsEmpty
            || area.Width != selection.SelectedBitmap.PixelWidth || area.Height != selection.SelectedBitmap.PixelHeight)
            return null;
        MonitorInfo? monitor = selection.Frame.Monitor
            ?? MonitorEnumerator.GetAll().FirstOrDefault(m => area.ClampTo(m.Bounds) == area);
        return monitor is null || string.IsNullOrWhiteSpace(monitor.DeviceName) || monitor.Dpi == 0
            || area.ClampTo(monitor.Bounds) != area ? null :
            new RegionHistoryEntry(area, monitor.DeviceName, monitor.Bounds, monitor.Dpi);
    }

    internal bool Matches(MonitorInfo display) =>
        !string.IsNullOrWhiteSpace(Source.MonitorDeviceName)
        && string.Equals(Source.MonitorDeviceName, display.DeviceName, StringComparison.OrdinalIgnoreCase)
        && Source.MonitorDpi > 0 && Source.MonitorDpi == display.Dpi && Source.MonitorBounds == display.Bounds
        && !Source.ScreenRegion.IsEmpty && Source.ScreenRegion.ToPixelBounds() == Source.ScreenRegion
        && Source.ScreenRegion.ClampTo(display.Bounds) == Source.ScreenRegion;
}

internal sealed partial class PinManager
{
    internal Func<Task<bool>>? GuardRecaptureAsync { get; init; }
    internal Func<RectD, BitmapSource>? CaptureOriginalArea { get; init; }
    private bool _recapturing;

    internal async Task RecaptureAsync(PinWindow pin, PinRefreshTarget target, bool undo, bool fromMenu)
    {
        if (_recapturing || !pin.ReadyForRecapture || !_pins.Contains(pin) || CaptureOriginalArea is not { } capture) return;
        _recapturing = true;
        PinContent previous = pin.PinnedContent;
        bool Current() => pin.ReadyForRecapture && ReferenceEquals(pin.PinnedContent.Picture, previous.Picture)
            && pin.RefreshTarget == target && _pins.Contains(pin);
        bool DisplayUnchanged() => (ReadRestoreMonitorsForTest?.Invoke() ?? MonitorEnumerator.GetAll()).Any(target.Matches);
        try
        {
            if (EditorFor(pin) is not null) { pin.RecaptureStatus("Pin_RefreshEdited"); return; }
            if (undo)
            {
                if (pin.PreviousCapture is not { } original) return;
                CancelPinTranslation(pin);
                pin.ApplyRecapture(original, null);
                pin.RecaptureStatus("Pin_Undone", success: true);
                return;
            }
            // A WPF menu may keep its own HWND for the closing animation.
            if (fromMenu) await Task.Delay(220);
            if (!Current() || GuardRecaptureAsync is not null && !await GuardRecaptureAsync()) return;
            if (!Current() || EditorFor(pin) is not null) return;
            if (!DisplayUnchanged()) { pin.RecaptureStatus("Pin_RefreshUnavailable"); return; }
            RectD area = target.Source.ScreenRegion;
            BitmapSource? picture = await pin.ReadBehindPinAsync(() => DisplayUnchanged() ? capture(area) : null);
            if (!Current() || EditorFor(pin) is not null) return;
            if (!DisplayUnchanged()) { pin.RecaptureStatus("Pin_RefreshUnavailable"); return; }
            if (picture is not { IsFrozen: true } || picture.PixelWidth != area.Width || picture.PixelHeight != area.Height)
            {
                pin.RecaptureStatus("Pin_RefreshFailed");
                return;
            }
            CancelPinTranslation(pin);
            // Never write pixels from the current desktop into the old library capture or
            // attach its stale page address. Undo restores that exact original and its link,
            // with a source that was read while the screen was captured.
            pin.ApplyRecapture(PinContent.FromImage(picture), pin.PinnedContent);
            pin.RecaptureStatus("Pin_Refreshed", success: true);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _log.LogWarning(error, "Could not refresh a pinned screen area");
            if (!pin.IsClosed) pin.RecaptureStatus("Pin_RefreshFailed");
        }
        finally { _recapturing = false; }
    }
}

internal sealed partial class PinWindow
{
    internal PinRefreshTarget? RefreshTarget { get; private set; }
    internal PinContent? PreviousCapture { get; private set; }
    internal Task RecaptureWork { get; private set; } = Task.CompletedTask;
    private bool _readingBehindPin;
    internal bool ReadyForRecapture => !_isClosed && !_state.IsHidden && IsShown && !_dragging
        && _retiringNative is null && _native?.Window.IsDragging != true && Handle != IntPtr.Zero
        && !IsRecognizingSelection && !IsTextSelectionMode && !_saveInProgress;

    private void RequestRecapture(bool undo, bool fromMenu)
    {
        if (RecaptureWork.IsCompleted && RefreshTarget is { } target)
            RecaptureWork = target.Manager.RecaptureAsync(this, target, undo, fromMenu);
    }

    internal void RecaptureStatus(string key, bool success = false)
    {
        if (!_isClosed) ShowFeedback(UiText.Get(key), success ? FeedbackKind.Confirmation : FeedbackKind.Warning);
    }

    internal void ApplyRecapture(PinContent replacement, PinContent? previous)
    {
        StopPeek();
        ReplacePicture(replacement, null);
        PreviousCapture = previous;
        if (_hoverBar is { } bar)
        {
            bar.SetProvenance(Provenance);
            RefreshSourceMenu(bar);
            _labeledHoverBarWidth = bar.MeasureLabeledWidth();
        }
    }

    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(IntPtr window, out uint affinity);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);

    // Windows 10 can reject affinity for a layered window. Hide just that HWND without
    // changing pin state or z-order; if it is still visible, do not read the desktop.
    internal async Task<BitmapSource?> ReadBehindPinAsync(Func<BitmapSource?> capture)
    {
        InvalidateDelayedTextCopy();
        StopPeek();
        HideHoverBar();
        HideNativeToolTip();
        StopLandingEffect();
        HideFeedback(immediate: true);
        IntPtr handle = Handle;
        const uint keepPlacement = NativePinWindowInterop.NoMove | NativePinWindowInterop.NoSize
            | NativePinWindowInterop.NoActivate | NativePinWindowInterop.NoZOrder;
        const uint hide = 0x80, show = 0x40, excluded = 0x11;
        bool affinity = GetWindowDisplayAffinity(handle, out uint original)
            && (original == excluded || CaptureWindowExclusion.TryApply(handle));
        bool hidden = false;
        _readingBehindPin = true;
        try
        {
            if (!affinity)
            {
                hidden = NativePinWindowInterop.SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0, keepPlacement | hide);
                if (!hidden || IsWindowVisible(handle)) return null;
            }
            return await Task.Run(() =>
            {
                if (NativePinWindowInterop.DwmFlush() < 0 || Volatile.Read(ref _isClosed)) return null;
                // Check the actual window after composition, in case visibility changed
                // or Windows only accepted the older black-rectangle affinity.
                if (IsWindowVisible(handle) && (!affinity || !GetWindowDisplayAffinity(handle, out uint applied)
                        || applied != excluded)) return null;
                return capture();
            });
        }
        finally
        {
            _readingBehindPin = false;
            if (!_isClosed && Handle == handle)
            {
                if (affinity && original != excluded) _ = SetWindowDisplayAffinity(handle, original);
                if (hidden && !_state.IsHidden && !NativePinWindowInterop.SetWindowPos(
                        handle, IntPtr.Zero, 0, 0, 0, 0, keepPlacement | show))
                    _ = NativePinWindowInterop.ShowWindow(handle, 4); // SW_SHOWNOACTIVATE
            }
        }
    }
}
