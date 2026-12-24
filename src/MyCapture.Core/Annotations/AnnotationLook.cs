namespace MyCapture.Core.Annotations;

/// <summary>The values of <see cref="AnnotationItem.Look"/>, in the order they were introduced.</summary>
public static class AnnotationLook
{
    /// <summary>
    /// The drawing of every version up to 7.0.0: glyphs with a one-pixel dark edge, square step
    /// numbers, a shaft with a small triangle, and a translucent highlighter.
    /// </summary>
    public const int Classic = 0;

    /// <summary>
    /// A ring that sets a mark off from any background and a soft shadow, the same for every colour;
    /// round step numbers, a tapered arrow, and a highlighter that keeps the text under it readable.
    /// </summary>
    public const int Current = 1;
}
