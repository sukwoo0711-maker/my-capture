using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.Core.Recording;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class RecordingAudioSettingsStoreTests
{
    [Fact]
    public void OlderFileWithoutAudioLoadsSoundOff()
    {
        string root = OwnedTestDirectory.Create("mc-recording-audio-settings-old-");
        AppPaths paths = AppPaths.CreateForRoot(root);
        paths.EnsureCreated();
        File.WriteAllText(paths.SettingsFile,
            """{"schemaVersion":4,"recording":{"frameRate":"fps60","cursorHighlight":false}}""");
        var store = new SettingsStore(paths, NullLogger<SettingsStore>.Instance);
        AppSettings loaded = store.Load();
        Assert.Equal(RecordingFrameRate.Fps60, loaded.Recording.FrameRate);
        Assert.False(loaded.Recording.CursorHighlight);
        Assert.False(loaded.Recording.RecordSystemAudio);
        Assert.Empty(store.LastLoadWarnings);
    }

    [Fact]
    public void FileThatStillNamesARemovedSoundSourceLoadsWithoutLosingAnything()
    {
        string root = OwnedTestDirectory.Create("mc-recording-audio-settings-removed-");
        AppPaths paths = AppPaths.CreateForRoot(root);
        paths.EnsureCreated();
        // Development builds before 7.0.0 stored a second source beside system audio.
        File.WriteAllText(paths.SettingsFile,
            """{"schemaVersion":4,"recording":{"frameRate":"fps60","recordSystemAudio":true,"recordMicrophone":true,"playbackMuted":true}}""");
        var store = new SettingsStore(paths, NullLogger<SettingsStore>.Instance);
        AppSettings loaded = store.Load();
        Assert.Equal(RecordingFrameRate.Fps60, loaded.Recording.FrameRate);
        Assert.True(loaded.Recording.RecordSystemAudio);
        Assert.True(loaded.Recording.PlaybackMuted);
        Assert.Empty(store.LastLoadWarnings);
        store.Save(loaded);
        Assert.DoesNotContain("recordMicrophone", File.ReadAllText(paths.SettingsFile), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SaveReloadAndExportImportPreserveThePreference(bool system)
    {
        string root = OwnedTestDirectory.Create("mc-recording-audio-settings-");
        AppPaths paths = AppPaths.CreateForRoot(root);
        var store = new SettingsStore(paths, NullLogger<SettingsStore>.Instance);
        var draft = new SettingsDraft(store.Load()) { RecordSystemAudio = system };
        store.Save(draft.ToAppSettings());
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(paths.SettingsFile)))
        {
            var recording = document.RootElement.GetProperty("recording");
            Assert.Equal(system, recording.GetProperty("recordSystemAudio").GetBoolean());
        }
        AppSettings loaded = store.Load();
        Assert.Equal(system, loaded.Recording.RecordSystemAudio);
        string exportPath = Path.Combine(root, "audio-settings.json");
        store.ExportTo(loaded, exportPath);
        Assert.Equal(system, store.ImportFrom(exportPath).Recording.RecordSystemAudio);
        // Keep this owned fixture as a diagnostic artifact in the test run's temporary root.
    }
}
