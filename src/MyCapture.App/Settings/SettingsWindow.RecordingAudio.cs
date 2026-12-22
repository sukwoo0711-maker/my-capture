using MyCapture.Core.Settings;

namespace MyCapture.App.Settings;

internal sealed partial class SettingsWindow
{
    /// <summary>Accept the recording bar's choice without discarding other pending edits.</summary>
    internal void RefreshRecordingAudio()
    {
        _draft.PropertyChanged -= OnDraftPropertyChanged;
        try
        {
            var recording = _currentSettings().Recording;
            _draft.RecordSystemAudio = recording.RecordSystemAudio;
            _acceptedValues[nameof(SettingsDraft.RecordSystemAudio)] = _draft.RecordSystemAudio;
        }
        finally { _draft.PropertyChanged += OnDraftPropertyChanged; }
    }
}
