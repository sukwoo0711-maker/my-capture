using System.Text.Json;
using MyCapture.Core.Primitives;
using MyCapture.Core.Serialization;
using MyCapture.Core.Settings;
using Xunit;

namespace MyCapture.Core.Tests;

public sealed class HighlighterColorSettingsTests
{
    private static readonly ColorRgba Yellow = ColorRgba.FromRgb(0xFF, 0xE0, 0x1B), Green = ColorRgba.FromRgb(0x34, 0xD3, 0x99);

    [Fact]
    public void TheHighlighterStartsYellowWhateverColourThePenWasLeftIn()
    {
        AppSettings saved = JsonSerializer.Deserialize<AppSettings>("""{"annotation":{"strokeColor":"#FF3B82F6"}}""", JsonDefaults.Readable)!;

        Assert.Equal(Yellow, saved.Annotation.HighlighterColor);
        Assert.Equal(ColorRgba.FromRgb(0x3B, 0x82, 0xF6), saved.Annotation.StrokeColor);
        Assert.Equal(Yellow, NewInstallDefaults.Create().Annotation.HighlighterColor);
    }

    [Fact]
    public void ColoursRoundTripThroughJsonAndDeepCloneWithoutMixingTheTwo()
    {
        var settings = new AppSettings { Annotation = { StrokeColor = ColorRgba.Black, HighlighterColor = Green } };

        string json = JsonSerializer.Serialize(settings, JsonDefaults.Readable);
        AppSettings loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonDefaults.Readable)!;

        Assert.Contains("highlighterColor", json, StringComparison.OrdinalIgnoreCase);
        foreach (AnnotationDefaults annotation in new[] { loaded.Annotation, settings.DeepClone().Annotation })
        {
            Assert.Equal(ColorRgba.Black, annotation.StrokeColor);
            Assert.Equal(Green, annotation.HighlighterColor);
        }
    }

    [Fact]
    public void SettingsDraftKeepsTheHighlighterColourWhenAnotherSettingChangesAndResetsItWithTheRest()
    {
        var source = new AppSettings { Annotation = { HighlighterColor = Green } };
        var draft = new SettingsDraft(source);
        Assert.False(draft.HasUnappliedChanges);
        draft.NotifyOnQuickSave = !draft.NotifyOnQuickSave;

        Assert.Equal(Green, draft.ToAppSettings().Annotation.HighlighterColor);

        draft.ResetToDefaults();

        Assert.Equal(Yellow, draft.ToAppSettings().Annotation.HighlighterColor);
        Assert.Equal(Green, source.Annotation.HighlighterColor);
    }

    [Fact]
    public void OnlyANewInstallationStartsWithTheWiderHighlighter()
    {
        Assert.Equal(20, NewInstallDefaults.Create().Annotation.HighlighterThickness);
        Assert.Equal(12, new AppSettings().Annotation.HighlighterThickness);
    }
}
