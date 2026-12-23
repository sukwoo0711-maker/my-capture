using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;

namespace MyCapture.App.Editing;

/// <summary>
/// The colours and measures shared by the marks of the current look
/// (<see cref="AnnotationLook.Current"/>). Every colour gets the same construction: a ring that sets
/// the mark off from whatever it lies on, and a soft shadow that sets the ring off from a page of the
/// ring's own colour.
/// </summary>
internal static class MarkInk
{
    private static readonly ColorRgba DarkRing = ColorRgba.FromRgb(0x2A, 0x2F, 0x3A);
    private static readonly ColorRgba DarkInk = ColorRgba.FromRgb(0x11, 0x18, 0x27);

    /// <summary>The ring of a caption and the unit of its shadow, for a font size of one.</summary>
    internal const double TextRing = 1 / 4.5, TextUnit = 1 / 18.0;

    /// <summary>The corner radius of a caption's plate, in ems.</summary>
    internal const double PlateCorner = 0.38;

    /// <summary>The perceived brightness of <paramref name="color"/>, 0 to 255.</summary>
    internal static double Luma(ColorRgba color) => (0.299 * color.R) + (0.587 * color.G) + (0.114 * color.B);

    /// <summary>The ring around <paramref name="ink"/>: white, and dark only around a colour that is nearly white itself.</summary>
    internal static ColorRgba RingOf(ColorRgba ink) => (Luma(ink) > 225 ? DarkRing : ColorRgba.White).WithAlpha(ink.A);

    /// <summary>The ink that reads on a plate of <paramref name="plate"/>.</summary>
    internal static ColorRgba InkOn(ColorRgba plate) => (Luma(plate) > 150 ? DarkInk : ColorRgba.White).WithAlpha(plate.A);

    /// <summary>
    /// The colour <paramref name="text"/>'s glyphs are drawn in. In the current look a step number and
    /// a caption with a plate put the chosen colour on the plate, and the glyphs take whatever reads on it.
    /// </summary>
    internal static ColorRgba GlyphInk(TextAnnotation text) => !text.HasCurrentLook ? text.Foreground
        : text.IsStepNumber ? InkOn(text.Background)
        : text.Background.A > 0 ? InkOn(text.Foreground)
        : text.Foreground;

    /// <summary>Whether <paramref name="text"/> is a caption of the current look with a ring and a shadow.</summary>
    internal static bool HasRing(TextAnnotation text) =>
        text is { HasCurrentLook: true, IsStepNumber: false, HasOutline: true, Background.A: 0 };

    /// <summary>The width of the ring around a step number <paramref name="size"/> pixels wide.</summary>
    internal static double StepRing(double size) => Math.Max(1.5, size / 18);

    /// <summary>The unit of a step number's shadow.</summary>
    internal static double StepUnit(double size) => size / 34;

    /// <summary>The radius of a step number's disc, inside its ring, within a box <paramref name="size"/> pixels wide.</summary>
    internal static double StepRadius(double size) => Math.Max(0.5, (size / 2) - StepRing(size) - (StepUnit(size) / 2));

    /// <summary>The digits' font size on a disc <paramref name="size"/> pixels wide.</summary>
    internal static double StepFontSize(double size, int digits) =>
        size * (digits switch { <= 1 => 0.52, 2 => 0.44, _ => 0.36 });
}
