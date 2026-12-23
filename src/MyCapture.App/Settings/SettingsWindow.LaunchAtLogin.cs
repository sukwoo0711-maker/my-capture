using MyCapture.Core.Settings;

namespace MyCapture.App.Settings;

internal sealed partial class SettingsWindow
{
    /// <summary>The capture card turned sign-in start on while this window was open; show what is live.</summary>
    internal void RefreshLaunchAtLogin()
    {
        _draft.PropertyChanged -= OnDraftPropertyChanged;
        try
        {
            _draft.LaunchAtLogin = _currentSettings().General.LaunchAtLogin;
            _acceptedValues[nameof(SettingsDraft.LaunchAtLogin)] = _draft.LaunchAtLogin;
        }
        finally { _draft.PropertyChanged += OnDraftPropertyChanged; }
    }
}
