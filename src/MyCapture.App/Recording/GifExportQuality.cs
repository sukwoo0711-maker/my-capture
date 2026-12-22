namespace MyCapture.App.Recording;

/// <summary>Explicit quality presets; original-size clips are never enlarged.</summary>
internal sealed record GifExportQuality(string Label, int LongEdge, int FramesPerSecond)
{
    // Five fps remains available for existing small-file presets. Choices live only in the
    // export dialog, just like size and speed; they do not change recording settings.
    internal static IReadOnlyList<int> FrameRates { get; } = [5, 10, 15, 20, 25, 30, 50];
    internal static GifExportQuality Standard { get; } = new(UiText.Get("Text_A492D3026996"), 960, 10);
    internal static GifExportQuality Compact { get; } = new(UiText.Get("Text_21281475C002"), 640, 10);
    internal static GifExportQuality Smallest { get; } = new(UiText.Get("Text_19FE9B81012C"), 480, 5);

    /// <summary>Between the largest preset and a screen's own size; still inside what X accepts in landscape.</summary>
    internal const int LargeLongEdge = 1280;

    /// <summary>
    /// The sizes above the presets that a recording has, largest first: its own and, when that is
    /// larger still, 1280 px. A 1920 px recording of code is half its size at 960 px, where small
    /// text is hard to read. They are only chosen by hand; the default and the recommendation stay
    /// with the presets.
    /// </summary>
    internal static IReadOnlyList<GifExportQuality> LargerSizes(int width, int height)
    {
        int longEdge = Math.Max(width, height);
        if (longEdge <= AnimatedGifExporter.PresetLongEdge) return [];
        var original = new GifExportQuality(UiText.Format("GifExport_SizeOriginal", longEdge), longEdge, AnimatedGifExporter.FramesPerSecond);
        return longEdge <= LargeLongEdge
            ? [original]
            : [original, new(UiText.Format("GifExport_SizeLarge", LargeLongEdge), LargeLongEdge, AnimatedGifExporter.FramesPerSecond)];
    }

    internal void Validate()
    {
        // The format itself stores a canvas in 16 bits.
        if (LongEdge is < 1 or > ushort.MaxValue || !FrameRates.Contains(FramesPerSecond))
        {
            throw new ArgumentOutOfRangeException(nameof(GifExportQuality));
        }
    }

    internal static double EffectiveFrameRate(int requested, double sourceFramesPerSecond, double speed = 1) =>
        Math.Min(requested, Math.Min(sourceFramesPerSecond > 0 ? sourceFramesPerSecond : 10, 50 / speed));
}
