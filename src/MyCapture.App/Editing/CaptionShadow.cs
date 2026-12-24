using System.Buffers;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.Core.Annotations;

namespace MyCapture.App.Editing;

/// <summary>
/// The shadow of a caption's ring, as a picture of its own.
/// </summary>
/// <remarks>
/// <para>
/// Stroked along the glyph outlines like the ring, the shadow would cost several times what the ring
/// does, and on every frame: the composition thread widens and fills each glyph's edges anew
/// (30 captions, 2026-12-23: 86 ms for the ring and three strokes, 18 ms for the ring alone). As a
/// picture it is one textured rectangle.
/// </para>
/// <para>
/// Blurring the glyphs and raising the result until it saturates grows them evenly, into the shape
/// of the ring and a little more; blurring that gives the soft edge. The picture depends on the
/// layout alone, not on where the caption stands, and is no finer than the shadow needs.
/// </para>
/// </remarks>
internal static class CaptionShadow
{
    /// <summary>The longest caption with a shadow. Past it the text is a paragraph, and its ring is enough.</summary>
    internal const int LengthLimit = 400;

    /// <summary>
    /// The longest caption whose shadow follows it while it is typed, or while its lines are broken anew
    /// under the pointer. Every step builds the shadow anew, which takes about 2 ms at this length (27 px,
    /// 2026-12-24); a longer one gets it when the text is committed or let go.
    /// </summary>
    internal const int LiveLengthLimit = 120;

    /// <summary>The opacity of the shadow where it is darkest.</summary>
    private const double Opacity = 0.2;

    /// <summary>The first blur, how far it is raised, and the second blur; both blurs in shadow units.</summary>
    private const double Grow = 1.6, Raise = 20, Soften = 0.75;

    /// <summary>How far the shadow reaches from the glyphs, in units.</summary>
    private const double Reach = 7;

    /// <summary>The finest a unit is drawn, in pixels of the picture.</summary>
    private const double FinestUnit = 2;

    /// <summary>
    /// The shadow of <paramref name="formatted"/> laid out at the origin, and where it lies there.
    /// </summary>
    /// <param name="ink">The glyphs' extents in that layout.</param>
    /// <param name="unit">The unit of the caption's shadow.</param>
    /// <param name="alpha">The opacity of the caption's own colour.</param>
    internal static (BitmapSource Picture, Rect Place)? Of(FormattedText formatted, Rect ink, double unit, byte alpha)
    {
        if (ink.IsEmpty || alpha == 0) return null;
        double scale = Math.Min(1, FinestUnit / unit), margin = Reach * unit;
        double left = Math.Floor((ink.Left - margin) * scale), top = Math.Floor((ink.Top - margin) * scale);
        int width = (int)(Math.Ceiling((ink.Right + margin) * scale) - left);
        int height = (int)(Math.Ceiling((ink.Bottom + margin) * scale) - top);

        var glyphs = new DrawingVisual();
        using (DrawingContext context = glyphs.RenderOpen())
        {
            context.PushTransform(new MatrixTransform(scale, 0, 0, scale, -left, -top));
            context.DrawText(formatted, default);
        }

        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(glyphs);

        int area = checked(width * height), stride = checked(width * 4), size = checked(stride * height);
        byte[] pixels = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            target.CopyPixels(pixels, stride, 0);
            // Only the coverage counts. It is packed at the front of the buffer, and unpacked from the
            // back so that no value is overwritten before it is read.
            for (int i = 0; i < area; i++) pixels[i] = pixels[(i * 4) + 3];
            GaussianBlurKernel.BlurPlaneInPlace(pixels, width, height, Grow * unit * scale);
            double raise = Raise * 255 / alpha;
            for (int i = 0; i < area; i++) pixels[i] = (byte)Math.Min(255, pixels[i] * raise);
            GaussianBlurKernel.BlurPlaneInPlace(pixels, width, height, Soften * unit * scale);
            for (int i = area - 1; i >= 0; i--)
            {
                byte shade = (byte)Math.Round(pixels[i] * Opacity * alpha / 255);
                pixels[i * 4] = pixels[(i * 4) + 1] = pixels[(i * 4) + 2] = 0;
                pixels[(i * 4) + 3] = shade;
            }

            BitmapSource picture = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, pixels, stride);
            picture.Freeze();
            return (picture, new Rect(left / scale, top / scale, width / scale, height / scale));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pixels);
        }
    }
}
