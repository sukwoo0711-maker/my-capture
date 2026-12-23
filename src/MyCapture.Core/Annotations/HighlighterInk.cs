using MyCapture.Core.Primitives;

namespace MyCapture.Core.Annotations;

/// <summary>
/// The pixel math of a highlighter of the current look, which colours the page and leaves its text as
/// clear as it was.
/// </summary>
/// <remarks>
/// A translucent colour laid over text greys it. Ink that multiplies can only darken the page, so on a
/// light page the background takes the colour and dark text stays dark; on a dark page the ink screens,
/// which can only lighten, and light text stays light. Which of the two applies follows the average
/// brightness of the page around each pixel, so the letters themselves do not change it.
/// </remarks>
public static class HighlighterInk
{
    /// <summary>The spacing, in pixels, of the page averages between which the brightness is interpolated.</summary>
    public const int PageCell = 64;

    /// <summary>Page brightness (0 to 1) up to which the ink only lightens, and from which it only darkens.</summary>
    public const double DarkPageBelow = 0.30, LightPageAbove = 0.65;

    /// <summary>
    /// How strong the ink is on a dark page beside a light one. At full strength the colour would glare
    /// there and leave light text too little contrast.
    /// </summary>
    private const double OnDark = 0.66;

    /// <summary>The opacity of ink whose translucency was never changed, and the strength it stands for.</summary>
    private const double UsualAlpha = 110, UsualStrength = 0.65;

    /// <summary>The strength (0 to 1) of ink of opacity <paramref name="alpha"/>.</summary>
    public static double Strength(byte alpha) => alpha <= UsualAlpha
        ? alpha / UsualAlpha * UsualStrength
        : UsualStrength + ((alpha - UsualAlpha) / (255 - UsualAlpha) * (1 - UsualStrength));

    /// <summary>How far the ink darkens rather than lightens a page of <paramref name="brightness"/>.</summary>
    public static double DarkeningShare(double brightness)
    {
        double t = Math.Clamp((brightness - DarkPageBelow) / (LightPageAbove - DarkPageBelow), 0, 1);
        return t * t * (3 - (2 * t));
    }

    /// <summary>
    /// The colour to draw over an even <paramref name="area"/> to ink it. Over an opaque one it is the
    /// inked colour itself.
    /// </summary>
    /// <param name="ink">The colour of the ink; its opacity gives its <see cref="Strength"/>.</param>
    /// <param name="translucent">
    /// Whether to draw it as translucent as the ink, for an area that is only roughly even: whatever
    /// differs from <paramref name="area"/> stays visible through it.
    /// </param>
    public static ColorRgba Over(ColorRgba area, ColorRgba ink, bool translucent = false)
    {
        double strength = Strength(ink.A);
        float share = (float)DarkeningShare(((0.299 * area.R) + (0.587 * area.G) + (0.114 * area.B)) / 255);
        float laid = translucent || area.A < 255 ? (float)strength : 1;
        return laid <= 0 ? ColorRgba.Transparent
            : new ColorRgba(ToByte(area.A * laid), On(area.R, ink.R), On(area.G, ink.G), On(area.B, ink.B));

        byte On(byte value, byte colour) => ToByte(new Channel(colour, strength).Over(value, 1, share, laid) / laid);
    }

    /// <summary>
    /// Inks a block of a picture in place, giving what to draw over the picture: opaque where the picture
    /// is, so that ink over ink shows the upper colour alone.
    /// </summary>
    /// <param name="pbgra">The block, premultiplied BGRA32, tightly packed.</param>
    /// <param name="ink">The colour of the ink; its opacity gives its <see cref="Strength"/>.</param>
    /// <param name="inkGaps">
    /// Whether the ink also shows, as a translucent colour, where the picture is transparent.
    /// </param>
    /// <param name="light">
    /// The picture's brightness (0 to 1) at the nodes of a grid with <see cref="PageCell"/> pixels between
    /// them, row by row. Pixels outside the grid take the nearest node.
    /// </param>
    /// <param name="columns">The nodes in a row of <paramref name="light"/>.</param>
    /// <param name="nodeX">Where the first node lies, in pixels from the block's left edge.</param>
    /// <param name="nodeY">Where the first node lies, in pixels from the block's top edge.</param>
    public static void Fill(
        Span<byte> pbgra, int width, int height, ColorRgba ink, bool inkGaps,
        ReadOnlySpan<float> light, int columns, double nodeX, double nodeY)
    {
        if (width <= 0 || height <= 0) return;
        double strength = Strength(ink.A);
        Channel blue = new(ink.B, strength), green = new(ink.G, strength), red = new(ink.R, strength);
        float least = light[0], most = light[0];
        foreach (float value in light)
        {
            least = Math.Min(least, value);
            most = Math.Max(most, value);
        }

        // Most blocks lie on a page that is light, or dark, all over.
        if (least >= LightPageAbove || most <= DarkPageBelow)
        {
            float share = least >= LightPageAbove ? 1 : 0;
            Span<byte> table = stackalloc byte[3 * 256];
            for (int value = 0; value < 256; value++)
            {
                table[value] = ToByte(blue.On(value, share));
                table[256 + value] = ToByte(green.On(value, share));
                table[512 + value] = ToByte(red.On(value, share));
            }

            for (int at = 0; at < width * height * 4; at += 4)
            {
                if (pbgra[at + 3] == 255)
                {
                    pbgra[at] = table[pbgra[at]];
                    pbgra[at + 1] = table[256 + pbgra[at + 1]];
                    pbgra[at + 2] = table[512 + pbgra[at + 2]];
                }
                else Translucent(pbgra.Slice(at, 4), share);
            }

            return;
        }

        int rows = light.Length / columns;
        int[] nodeOf = new int[width];
        float[] beyond = new float[width];
        for (int x = 0; x < width; x++) (nodeOf[x], beyond[x]) = Between(x, nodeX, columns);
        float[] row = new float[columns + 1];
        for (int y = 0; y < height; y++)
        {
            (int above, float down) = Between(y, nodeY, rows);
            int below = Math.Min(above + 1, rows - 1);
            for (int c = 0; c < columns; c++)
                row[c] = light[(above * columns) + c] + ((light[(below * columns) + c] - light[(above * columns) + c]) * down);
            row[columns] = row[columns - 1];

            Span<byte> line = pbgra.Slice(y * width * 4, width * 4);
            for (int x = 0; x < width; x++)
            {
                float left = row[nodeOf[x]];
                float t = Math.Clamp(
                    (left + ((row[nodeOf[x] + 1] - left) * beyond[x]) - (float)DarkPageBelow) / (float)(LightPageAbove - DarkPageBelow), 0, 1);
                float share = t * t * (3 - (2 * t));
                Span<byte> pixel = line.Slice(x * 4, 4);
                if (pixel[3] == 255)
                {
                    pixel[0] = ToByte(blue.On(pixel[0], share));
                    pixel[1] = ToByte(green.On(pixel[1], share));
                    pixel[2] = ToByte(red.On(pixel[2], share));
                }
                else Translucent(pixel, share);
            }
        }

        void Translucent(Span<byte> pixel, float share)
        {
            // Laid over the picture at the ink's own strength this gives the picture's part inked and
            // the rest as plain ink. Without the latter it covers just what the picture covers.
            float part = pixel[3] / 255f, laid = inkGaps ? (float)strength : 1, gaps = inkGaps ? (1 - part) * laid : 0;
            pixel[0] = ToByte(blue.Over(pixel[0], part, share, laid) + (gaps * ink.B));
            pixel[1] = ToByte(green.Over(pixel[1], part, share, laid) + (gaps * ink.G));
            pixel[2] = ToByte(red.Over(pixel[2], part, share, laid) + (gaps * ink.R));
            if (inkGaps) pixel[3] = ToByte(laid * 255);
        }
    }

    /// <summary>The node at or before <paramref name="position"/> and how far past it the pixel's centre lies, 0 to 1.</summary>
    private static (int Node, float Beyond) Between(int position, double first, int count)
    {
        double at = Math.Clamp((position + 0.5 - first) / PageCell, 0, count - 1);
        int node = Math.Min((int)at, Math.Max(0, count - 2));
        return (node, (float)(at - node));
    }

    private static byte ToByte(float value) => (byte)Math.Clamp(value + 0.5f, 0, 255);

    /// <summary>What the ink does to one colour channel, 0 to 255.</summary>
    private readonly struct Channel(byte ink, double strength)
    {
        private readonly float _multiply = (float)(1 - (strength * (1 - (ink / 255.0))));
        private readonly float _keep = (float)(1 - (OnDark * strength * ink / 255));

        /// <summary>A value under the ink: darkened by <paramref name="share"/> and lightened by the rest.</summary>
        internal float On(float value, float share) => Over(value, 1, share, 1);

        /// <summary>
        /// The premultiplied value which, laid at opacity <paramref name="laid"/> over a value already
        /// multiplied by its own <paramref name="opacity"/>, gives that value inked.
        /// </summary>
        internal float Over(float value, float opacity, float share, float laid) =>
            (value * (_keep + (share * (_multiply - _keep)) - (1 - laid))) + (opacity * (1 - share) * (1 - _keep) * 255);
    }
}
