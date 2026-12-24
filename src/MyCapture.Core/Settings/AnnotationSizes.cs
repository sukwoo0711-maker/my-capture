namespace MyCapture.Core.Settings;

/// <summary>
/// The sizes new annotations start with: lines, the highlighter, text and step numbers.
/// </summary>
/// <remarks>
/// The settings keep them as they are at a display scale of 100%. On a capture they are that many times
/// the scale of the display it was taken on, so that they stand beside its text as they do at 100%. A
/// picture whose display is not known counts as taken on the main one, for which <see cref="Adopt"/>
/// keeps the sizes chosen in an earlier version. The numbers of the editor remain pixels of the capture.
/// </remarks>
public static class AnnotationSizes
{
    /// <summary>The <see cref="AnnotationDefaults.SizesRevision"/> of settings that keep the sizes this way.</summary>
    public const int Revision = 1;

    /// <summary>The badge of a step number. It is not a setting.</summary>
    public const double StepNumber = 36;

    /// <summary>The scale the sizes follow, from 1 to 3.</summary>
    public static double ScaleOf(double displayScale) => double.IsFinite(displayScale) ? Math.Clamp(displayScale, 1, 3) : 1;

    /// <summary>A stored size in the pixels of a capture: a whole number, as the editor steps through them.</summary>
    public static double OnCapture(double stored, double scale) =>
        scale == 1 ? stored : Math.Round(stored * scale, MidpointRounding.AwayFromZero);

    /// <summary>
    /// What to store for a size chosen in the pixels of a capture. One decimal is enough to come back to
    /// the same whole number of pixels, and it is what the number boxes show.
    /// </summary>
    public static double ToStore(double pixels, double scale) =>
        scale == 1 ? pixels : Math.Round(pixels / scale, 1, MidpointRounding.AwayFromZero);

    /// <summary>
    /// Takes over the sizes of an earlier version, which were pixels on every capture. One the user chose
    /// keeps its size on the main display. One never changed follows the scale from now on.
    /// </summary>
    internal static void Adopt(AnnotationDefaults sizes, Func<double>? mainDisplayScale)
    {
        if (sizes.SizesRevision >= Revision) return;
        sizes.SizesRevision = Revision;
        double scale = ScaleOf(mainDisplayScale?.Invoke() ?? 1);
        var shipped = new AnnotationDefaults();
        sizes.StrokeThickness = Adopted(sizes.StrokeThickness, shipped.StrokeThickness);
        sizes.HighlighterThickness = Adopted(sizes.HighlighterThickness, shipped.HighlighterThickness);
        sizes.FontSize = Adopted(sizes.FontSize, shipped.FontSize);

        double Adopted(double pixels, double unchanged) => pixels == unchanged ? pixels : ToStore(pixels, scale);
    }
}
