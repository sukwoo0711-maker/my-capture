using Microsoft.Extensions.DependencyInjection;
using MyCapture.App.Recording;
using MyCapture.Core.Settings;

namespace MyCapture.App;

public partial class App
{
    private PlaybackAudioPreference? _playbackAudioPreference;

    internal static PlaybackAudioPreference PlaybackAudioForWindow() =>
        Current is App app && app._settings is not null
            ? app._playbackAudioPreference ??= PlaybackAudioPreference.Saved(
                () => app._settings!,
                app._services!.GetRequiredService<SettingsStore>())
            : PlaybackAudioPreference.InMemory();
}
