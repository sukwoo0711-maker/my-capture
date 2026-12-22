using System.Text.Json;
using MyCapture.Core.Recording;
using MyCapture.Core.Serialization;
using MyCapture.Core.Settings;
using Xunit;

namespace MyCapture.Core.Tests;

public sealed class RecordingAudioSettingsTests
{
    [Fact]
    public void DefaultAndOlderSettingsLeaveSoundOff()
    {
        Assert.False(new RecordingSettings().RecordSystemAudio);
        Assert.False(NewInstallDefaults.Create().Recording.RecordSystemAudio);
        var older = JsonSerializer.Deserialize<AppSettings>(
            """{"schemaVersion":4,"recording":{"frameRate":"fps60","includeCursor":false}}""", JsonDefaults.Readable)!;
        Assert.Equal(RecordingFrameRate.Fps60, older.Recording.FrameRate);
        Assert.False(older.Recording.IncludeCursor);
        Assert.False(older.Recording.RecordSystemAudio);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreferenceSurvivesCloneDraftAndJson(bool system)
    {
        var source = new AppSettings { Recording = { RecordSystemAudio = system } };
        AppSettings clone = source.DeepClone();
        var draft = new SettingsDraft(clone);
        Assert.Equal(system, draft.RecordSystemAudio);
        Assert.False(draft.HasErrors);
        string json = JsonSerializer.Serialize(draft.ToAppSettings(), JsonDefaults.Readable);
        using JsonDocument document = JsonDocument.Parse(json);
        var recording = document.RootElement.GetProperty("recording");
        Assert.Equal(system, recording.GetProperty("recordSystemAudio").GetBoolean());
        AppSettings loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonDefaults.Readable)!;
        Assert.Equal(system, loaded.Recording.RecordSystemAudio);
        clone.Recording.RecordSystemAudio = !system;
        Assert.Equal(system, source.Recording.RecordSystemAudio);
    }

    [Fact]
    public void DraftTracksThePreferenceWithoutChangingLiveSettings()
    {
        var live = new AppSettings();
        var draft = new SettingsDraft(live);
        var changes = new List<string?>();
        draft.PropertyChanged += (_, args) => changes.Add(args.PropertyName);
        Assert.False(draft.HasUnappliedChanges);
        draft.RecordSystemAudio = true;
        Assert.True(draft.HasUnappliedChanges);
        Assert.Contains(nameof(SettingsDraft.RecordSystemAudio), changes);
        Assert.False(live.Recording.RecordSystemAudio);
        draft.RecordSystemAudio = false;
        Assert.False(draft.HasUnappliedChanges);
        draft.RecordSystemAudio = true;
        AppSettings saved = draft.ToAppSettings();
        draft.AcceptSaved(saved);
        Assert.False(draft.HasUnappliedChanges);
        draft.RecordSystemAudio = false;
        draft.LoadFrom(saved);
        Assert.True(draft.RecordSystemAudio);
        Assert.False(draft.HasUnappliedChanges);
    }

    [Fact]
    public void ResetTurnsSoundOffAndCountsAsUnapplied()
    {
        var source = new AppSettings { Recording = { RecordSystemAudio = true } };
        var draft = new SettingsDraft(source);
        draft.ResetToDefaults();
        Assert.False(draft.RecordSystemAudio);
        Assert.True(draft.HasUnappliedChanges);
        Assert.True(source.Recording.RecordSystemAudio);
        Assert.False(draft.ToAppSettings().Recording.RecordSystemAudio);
    }
}
