using System.IO;
using System.Windows;
using Microsoft.Extensions.Logging;
using MyCapture.App.Gallery;
using MyCapture.App.Recording;
using MyCapture.App.Settings;
using MyCapture.App.Themes;
using MyCapture.Platform.Shell;

namespace MyCapture.App;

public partial class App
{
    private bool _interruptedRecordingsOffered;

    /// <summary>A quiet launch keeps what it has to tell until the library or settings opens.</summary>
    private bool _interruptedRecordingsDeferred;
    private ThemedDialog? _unopenableRecordingNotice;

    /// <summary>
    /// Tells the user about recordings an earlier session could not finish: the ones startup recovery
    /// put into the library, and the ones it kept but could not open.
    /// </summary>
    /// <param name="earlier">The unexpected-exit notice, which comes first.</param>
    private async Task OfferInterruptedRecordingsAsync(bool quietLaunch, Task earlier)
    {
        if (_videoLibrary is not { } library || _interruptedRecordingsOffered
            || (library.UnopenableRecordings.Count == 0 && library.RecoveredRecordings == 0))
        {
            return;
        }

        if (quietLaunch)
        {
            _interruptedRecordingsDeferred = true;
            return;
        }

        _interruptedRecordingsOffered = true;
        try
        {
            if (library.RecoveredRecordings > 0)
            {
                _tray?.ShowBalloon(
                    UiText.Get("RecordingRecovered_Title"),
                    UiText.Format("RecordingRecovered_Body", library.RecoveredRecordings),
                    TrayBalloonKind.Information,
                    playSound: false);
            }

            await earlier;
            _unopenableRecordingNotice = await UnopenableRecordingNotice.OfferAsync(
                library,
                () => Task.WhenAll(_initialLibraryRecoveryTask, _initialEditRecoveryTask),
                stop: () => _preparingExit || _storeInstallationPending || _shutdownRequested || Dispatcher.HasShutdownStarted,
                busy: () => _coreShortcutsQuestionPending || _coreShortcutsQuestion?.IsVisible == true
                    || Windows.Cast<Window>().OfType<WelcomeWindow>().Any(window => window.IsVisible)
                    || _unexpectedExitNotice?.Dialog.IsVisible == true
                    || UnexpectedExitCaptureActive(),
                show: ThemedDialog.ShowOwnerless,
                remove: RemoveUnopenableRecordingsAsync);
        }
        catch (Exception error)
        {
            _log?.LogWarning(error, "Could not tell about interrupted recordings");
        }
    }

    /// <summary>The first library or settings window a quiet launch shows offers what it kept back.</summary>
    private void OfferDeferredInterruptedRecordings(Window window)
    {
        if (!_interruptedRecordingsDeferred || window is not (GalleryWindow or SettingsWindow)) return;
        _interruptedRecordingsDeferred = false;
        _ = OfferInterruptedRecordingsAsync(quietLaunch: false, Task.CompletedTask);
    }

    private async Task RemoveUnopenableRecordingsAsync(IReadOnlyList<string> directories)
    {
        try
        {
            await RecordingRemoval.RemoveAsync(directories, new WindowsRecycleBin(),
                count => RecordingRemoval.ConfirmPermanent(null, count));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log?.LogWarning(error, "Could not remove an interrupted recording");
            ThemedDialog.Error(null, UiText.Get("RecordingUnopenable_DeleteFailed"), error);
        }
    }
}
