using System.Windows;
using System.Windows.Input;
using MyCapture.App.Capture;
using MyCapture.App.Editing;
using MyCapture.Core.Settings;
using MyCapture.Platform.Shell;

namespace MyCapture.App;

public partial class App
{
    internal Func<nint> ReadPinForeground { get; set; } = ReceiptForeground.Get;

    private Action? ForegroundImageEditorPin()
    {
        nint foreground = ReadPinForeground();
        if (foreground == 0) return null;
        AnnotationEditorWindow? editor = PinCommandRouter.FindForegroundEditor(Windows.Cast<Window>(), foreground);
        return editor is null ? null : () =>
        {
            if (editor.IsEnabled && !editor.HasOpenDialog && !editor.IsCloseInProgress)
                editor.Editor.PinAndClose();
        };
    }

    // The global key reaches the app before the preview's own F3, so it runs that window's command.
    private Action? ForegroundPreviewPin() =>
        PinCommandRouter.FindForegroundPreview(Windows.Cast<Window>(), ReadPinForeground()) is { } preview
            ? () => preview.PreviewCommand?.Invoke(Key.F3) : null;

    private void HandlePinCommand() => PinCommandRouter.Execute(ForegroundImageEditorPin,
        () => _overlay?.IsSelecting == true || _recorder?.IsSelecting == true
            || Windows.OfType<CaptureOverlayWindow>().Any(window => window.IsVisible),
        () => _overlay?.ConfirmSelectionAsPin(), ForegroundPreviewPin, HandlePasteToScreen);

    // Existing users got the reopen key without choosing it, so a program that already holds the chord keeps it
    // and nothing is reported: the command stays in the tray menu and in Settings.
    internal static void GiveWayToOtherPrograms(HotkeySettings keys, bool assignedOnLoad, Func<Hotkey, bool> canRegister)
    {
        if (assignedOnLoad && !canRegister(keys.RestoreClosedPin)) keys.RestoreClosedPin = Hotkey.None;
    }

    // "Close all" sits right under "Close", so its answer says how to take it back.
    private void NotifyAllPinsClosed(int count)
    {
        // A key another program holds, or one that is off for now, would not bring the pins back.
        Hotkey? key = _hotkeys?.RegisteredCommands.Contains(GlobalHotkeyCommand.RestoreClosedPin) == true
            ? _hotkeys.GetAssigned(GlobalHotkeyCommand.RestoreClosedPin) : null;
        (string title, string message) = AllPinsClosedNotice(count, key, _settings?.Pin.ClosedWindowRestoreLimit > 0);
        _shellPresenter?.ShowNotification(title, message, TrayBalloonKind.Information, answersCommand: true);
    }

    internal static (string Title, string Message) AllPinsClosedNotice(int count, Hotkey? key, bool remembered) =>
        (UiText.Format("PinRestore_AllClosedTitle", count), remembered
            ? UiText.Format("PinRestore_AllClosedMessage", key is { IsAssigned: true } ? key.ToString() : UiText.Get("PinRestore_FromTray"))
            : UiText.Get("PinRestore_DisabledMessage"));

    private void NotifyPinFailed()
    {
        // A pin that could not open blocks the Store rating invitation like any other error.
        _storeRating?.RecordCapture(succeeded: false);
        _shellPresenter?.ShowNotification(
            UiText.Get("QuickAccess.Pin"), UiText.Get("Onboard_PinFailed"), TrayBalloonKind.Error, answersCommand: true);
    }
}
