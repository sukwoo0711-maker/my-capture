using System.Windows;
using System.Windows.Input;
using MyCapture.App.Capture;
using MyCapture.App.Editing;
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

    private void NotifyPinFailed()
    {
        // A pin that could not open blocks the Store rating invitation like any other error.
        _storeRating?.RecordCapture(succeeded: false);
        _shellPresenter?.ShowNotification(
            UiText.Get("QuickAccess.Pin"), UiText.Get("Onboard_PinFailed"), TrayBalloonKind.Error, answersCommand: true);
    }
}
