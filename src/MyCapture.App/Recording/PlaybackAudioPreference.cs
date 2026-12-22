using MyCapture.Core.Settings;

namespace MyCapture.App.Recording;

/// <summary>One persisted choice shared by open players. This owns no playback resources.</summary>
internal sealed class PlaybackAudioPreference(Func<bool> read, Action<bool> save)
{
    internal bool IsMuted => read();
    internal event Action? Changed;

    internal void Toggle()
    {
        save(!IsMuted);
        Changed?.Invoke();
    }

    /// <summary>The choice kept in the settings, whose file is written in the background.</summary>
    internal static PlaybackAudioPreference Saved(Func<AppSettings> settings, SettingsStore store) =>
        new(() => settings().Recording.PlaybackMuted, muted =>
        {
            settings().Recording.PlaybackMuted = muted;
            store.SaveInBackground(settings().DeepClone(), "Could not save the playback mute preference");
        });

    internal static PlaybackAudioPreference InMemory(bool muted = false) =>
        new(() => muted, value => muted = value);
}
