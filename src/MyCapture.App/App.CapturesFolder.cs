using Microsoft.Extensions.Logging;
using MyCapture.App.Settings;
using MyCapture.Core;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Platform.Shell;

namespace MyCapture.App;

public partial class App
{
    /// <summary>The chosen captures folder this start could not open, or null. The default folder is used until the next start.</summary>
    private string? _unavailableCapturesFolder;

    /// <summary>
    /// Honours a relocated captures folder. When it cannot be opened, for example because its drive is
    /// not connected yet, the app starts with the default folder instead of not starting at all.
    /// </summary>
    private AppPaths ResolveCapturePaths(AppPaths defaults, QueueSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.CapturesDirectoryOverride)) return defaults;
        AppPaths paths = defaults.WithAvailableCapturesRoot(settings.CapturesDirectoryOverride, out Exception? failure);
        if (failure is null) return paths;
        _unavailableCapturesFolder = settings.CapturesDirectoryOverride.Trim();
        _log?.LogWarning(failure, "The captures folder is unavailable; starting with the default folder");
        return paths;
    }

    /// <summary>Says why the library shows other captures. The card stays until it is closed or answered.</summary>
    private void ShowUnavailableCapturesFolder()
    {
        if (_unavailableCapturesFolder is not { } folder) return;
        try
        {
            _shellPresenter?.ShowActionNotification(UiText.Get("Storage_FolderUnavailableTitle"),
                UiText.Format("Storage_FolderUnavailable", folder), UiText.Get("Storage_FolderUnavailableAction"),
                () => HandleSettingRequested(nameof(SettingsDraft.CapturesDirectoryOverride)),
                TrayBalloonKind.Error, answersCommand: true);
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Could not show the unavailable captures folder notification");
        }
    }

    /// <summary>Settings with keyboard focus on one option.</summary>
    private void HandleSettingRequested(string draftProperty)
    {
        if (_preparingExit || _storeInstallationPending)
        {
            HandleSettingsRequested();
            return;
        }
        EnsureSettingsWindow()?.ShowSetting(draftProperty);
    }
}
