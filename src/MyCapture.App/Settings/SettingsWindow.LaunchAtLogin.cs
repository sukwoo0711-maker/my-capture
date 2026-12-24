using MyCapture.Core.Settings;

namespace MyCapture.App.Settings;

internal sealed partial class SettingsWindow
{
    /// <summary>
    /// Sign-in start changed outside this window, on the capture card or in the Windows startup apps; show what
    /// is live. A note that Windows refused it is then out of date.
    /// </summary>
    internal void RefreshLaunchAtLogin()
    {
        bool live = _currentSettings().General.LaunchAtLogin;
        bool refused = _draft.GetErrors(nameof(SettingsDraft.LaunchAtLogin)).Cast<string>().Any();
        _draft.PropertyChanged -= OnDraftPropertyChanged;
        try
        {
            // The draft drops the note under a field when the field changes.
            if (refused) _draft.LaunchAtLogin = !live;
            _draft.LaunchAtLogin = live;
            _acceptedValues[nameof(SettingsDraft.LaunchAtLogin)] = live;
        }
        finally { _draft.PropertyChanged += OnDraftPropertyChanged; }
        if (!refused) return;
        RefreshErrorSummary();
        SetStatusMessage(_restartNotice);
    }
}
