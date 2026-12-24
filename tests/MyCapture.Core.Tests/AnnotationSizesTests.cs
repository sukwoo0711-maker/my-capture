using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.Core.Serialization;
using MyCapture.Core.Settings;
using Xunit;

namespace MyCapture.Core.Tests;

/// <summary>Sizes are stored as they are at a display scale of 100% and grow with the display a capture came from.</summary>
public sealed class AnnotationSizesTests
{
    [Theory]
    [InlineData(1.0, 3, 18, 12, 20, 36)]
    [InlineData(1.25, 4, 23, 15, 25, 45)]
    [InlineData(1.5, 5, 27, 18, 30, 54)]
    [InlineData(2.0, 6, 36, 24, 40, 72)]
    public void TheDefaultsGrowWithTheDisplay(double scale, double line, double text, double highlighter, double newHighlighter, double step)
    {
        var defaults = new AnnotationDefaults();

        Assert.Equal(line, AnnotationSizes.OnCapture(defaults.StrokeThickness, scale));
        Assert.Equal(text, AnnotationSizes.OnCapture(defaults.FontSize, scale));
        Assert.Equal(highlighter, AnnotationSizes.OnCapture(defaults.HighlighterThickness, scale));
        Assert.Equal(newHighlighter, AnnotationSizes.OnCapture(NewInstallDefaults.HighlighterThickness, scale));
        Assert.Equal(step, AnnotationSizes.OnCapture(AnnotationSizes.StepNumber, scale));
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    [InlineData(2.0)]
    [InlineData(2.25)]
    [InlineData(2.5)]
    [InlineData(3.0)]
    public void EveryWholeNumberOfPixelsComesBackFromTheSettings(double scale)
    {
        for (int pixels = 1; pixels <= 400; pixels++)
            Assert.Equal(pixels, AnnotationSizes.OnCapture(AnnotationSizes.ToStore(pixels, scale), scale));
    }

    [Fact]
    public void AtOneHundredPercentAnySizeStaysExactlyAsItIs()
    {
        Assert.Equal(2.345, AnnotationSizes.OnCapture(2.345, 1));
        Assert.Equal(2.345, AnnotationSizes.ToStore(2.345, 1));
    }

    [Theory]
    [InlineData(double.NaN, 1)]
    [InlineData(double.PositiveInfinity, 1)]
    [InlineData(0, 1)]
    [InlineData(0.5, 1)]
    [InlineData(1.25, 1.25)]
    [InlineData(5, 3)]
    public void TheScaleIsKeptBetweenOneAndThree(double display, double expected) =>
        Assert.Equal(expected, AnnotationSizes.ScaleOf(display));

    [Fact]
    public void AnEarlierVersionsChosenSizesLookTheSameOnTheMainDisplayAndItsDefaultsFollowTheScale()
    {
        using var workspace = new TempWorkspace();
        Write(workspace, """{"strokeThickness":6,"highlighterThickness":12,"fontSize":24}""");
        SettingsStore store = Store(workspace, 1.5);

        AnnotationDefaults loaded = store.Load().Annotation;

        Assert.Equal((4, 12, 16), (loaded.StrokeThickness, loaded.HighlighterThickness, loaded.FontSize));
        Assert.Equal(6, AnnotationSizes.OnCapture(loaded.StrokeThickness, 1.5));
        Assert.Equal(24, AnnotationSizes.OnCapture(loaded.FontSize, 1.5));
        Assert.Equal(AnnotationSizes.Revision, loaded.SizesRevision);
    }

    [Fact]
    public void SizesAreTakenOverOnlyOnce()
    {
        using var workspace = new TempWorkspace();
        Write(workspace, """{"strokeThickness":6,"highlighterThickness":30,"fontSize":24}""");
        SettingsStore store = Store(workspace, 1.5);
        store.Save(store.Load());

        AnnotationDefaults again = Store(workspace, 2).Load().Annotation;

        Assert.Equal((4, 20, 16), (again.StrokeThickness, again.HighlighterThickness, again.FontSize));
    }

    [Fact]
    public void AnImportedFileOfAnEarlierVersionIsTakenOverToo()
    {
        using var workspace = new TempWorkspace();
        string file = Path.Combine(workspace.Root, "exported.json");
        File.WriteAllText(file, """{"annotation":{"fontSize":36}}""");
        SettingsStore store = Store(workspace, 1.5);

        Assert.Equal(24, store.ImportFrom(file).Annotation.FontSize);

        store.ExportTo(new AppSettings { Annotation = { FontSize = 24, SizesRevision = AnnotationSizes.Revision } }, file);
        Assert.Equal(24, store.ImportFrom(file).Annotation.FontSize);
    }

    [Fact]
    public void AtOneHundredPercentOrOnAnUnknownDisplayNothingChanges()
    {
        using var workspace = new TempWorkspace();
        foreach (double? scale in new double?[] { 1, null })
        {
            Write(workspace, """{"strokeThickness":6.5,"highlighterThickness":31,"fontSize":25}""");
            AnnotationDefaults loaded = Store(workspace, scale).Load().Annotation;

            Assert.Equal((6.5, 31, 25), (loaded.StrokeThickness, loaded.HighlighterThickness, loaded.FontSize));
        }
    }

    [Fact]
    public void ANewInstallationNeverAsksForTheDisplay()
    {
        using var workspace = new TempWorkspace();
        var store = new SettingsStore(workspace.Paths, NullLogger<SettingsStore>.Instance)
        {
            MainDisplayScale = () => throw new InvalidOperationException("Not needed."),
        };

        AppSettings settings = store.Load();
        Assert.Equal(AnnotationSizes.Revision, settings.Annotation.SizesRevision);
        store.Save(settings);
        Assert.Equal(20, store.Load().Annotation.HighlighterThickness);
    }

    [Fact]
    public void TheMarkSurvivesCopiesAndTheSettingsWindow()
    {
        var source = new AppSettings { Annotation = { SizesRevision = AnnotationSizes.Revision } };

        Assert.Equal(AnnotationSizes.Revision, source.DeepClone().Annotation.SizesRevision);
        Assert.Equal(AnnotationSizes.Revision, new SettingsDraft(source).ToAppSettings().Annotation.SizesRevision);
        Assert.Contains("sizesRevision", JsonSerializer.Serialize(source, JsonDefaults.Readable), StringComparison.Ordinal);
    }

    [Fact]
    public void TheSmallestSizesOfAScaledDisplayAreKept()
    {
        using var workspace = new TempWorkspace();
        double line = AnnotationSizes.ToStore(SettingsRanges.StrokeThickness.Min, 3), text = AnnotationSizes.ToStore(SettingsRanges.FontSize.Min, 3);
        SettingsStore store = Store(workspace, 3);
        AppSettings settings = store.Load();
        settings.Annotation.StrokeThickness = line;
        settings.Annotation.FontSize = text;
        store.Save(settings);

        AnnotationDefaults loaded = store.Load().Annotation;

        Assert.Empty(store.LastLoadWarnings);
        Assert.Equal((1, 6), (AnnotationSizes.OnCapture(loaded.StrokeThickness, 3), AnnotationSizes.OnCapture(loaded.FontSize, 3)));

        Write(workspace, """{"sizesRevision":1,"strokeThickness":0.1,"fontSize":1}""");
        loaded = store.Load().Annotation;
        Assert.Equal((line, text), (loaded.StrokeThickness, loaded.FontSize));
        Assert.NotEmpty(store.LastLoadWarnings);
    }

    [Fact]
    public void TheSettingsWindowKeepsASmallStoredSizeButTakesNoneTypedBelowItsRange()
    {
        var draft = new SettingsDraft(new AppSettings { Annotation = { StrokeThickness = 0.7, FontSize = 4 } });

        Assert.False(draft.HasErrors);
        draft.NotifyOnQuickSave = !draft.NotifyOnQuickSave;
        AnnotationDefaults kept = draft.ToAppSettings().Annotation;
        Assert.Equal((0.7, 4), (kept.StrokeThickness, kept.FontSize));

        draft.StrokeThickness = "0.8";
        draft.FontSize = "5";
        Assert.NotEmpty(draft.GetErrors(nameof(SettingsDraft.StrokeThickness)).Cast<object>());
        Assert.NotEmpty(draft.GetErrors(nameof(SettingsDraft.FontSize)).Cast<object>());

        draft.StrokeThickness = "0.7";
        draft.FontSize = "6";
        Assert.False(draft.HasErrors);
    }

    private static SettingsStore Store(TempWorkspace workspace, double? scale) =>
        new(workspace.Paths, NullLogger<SettingsStore>.Instance) { MainDisplayScale = scale is { } known ? () => known : null };

    private static void Write(TempWorkspace workspace, string annotation)
    {
        workspace.Paths.EnsureCreated();
        File.WriteAllText(workspace.Paths.SettingsFile, "{\"schemaVersion\":3,\"annotation\":" + annotation + "}");
    }
}
