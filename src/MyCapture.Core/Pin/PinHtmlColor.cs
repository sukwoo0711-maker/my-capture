using System.Globalization;
using MyCapture.Core.Themes;

namespace MyCapture.Core.Pin;

/// <summary>Reads the colour notations browsers and Office write into clipboard HTML.</summary>
internal static class PinHtmlColor
{
    /// <summary>The colour, or null for one that is not stated here ("inherit", a variable, a system colour).</summary>
    internal static ThemeColor? Read(ReadOnlySpan<char> value)
    {
        value = value.Trim();
        if (value.IsEmpty || value.Length > 128) return null;
        if (value[0] == '#') return ReadHex(value[1..]);
        int open = value.IndexOf('(');
        if (open > 0 && value[^1] == ')') return ReadFunction(value[..open].Trim(), value[(open + 1)..^1]);
        if (value.Equals("transparent", StringComparison.OrdinalIgnoreCase)) return ThemeColor.Argb(0, 0, 0, 0);
        foreach (char c in value)
            if (!char.IsAsciiLetter(c)) return null;
        System.Drawing.Color named = System.Drawing.Color.FromName(value.ToString());
        return named is { IsKnownColor: true, IsSystemColor: false } ? ThemeColor.Rgb(named.R, named.G, named.B) : null;
    }

    private static ThemeColor? ReadHex(ReadOnlySpan<char> digits)
    {
        if (digits.Length is not (3 or 4 or 6 or 8)
            || !uint.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint value)) return null;
        if (digits.Length <= 4)
        {
            // Each digit stands for itself twice.
            uint alpha = digits.Length == 4 ? value & 15 : 15;
            uint rgb = digits.Length == 4 ? value >> 4 : value;
            return ThemeColor.Argb((byte)(alpha * 17), (byte)((rgb >> 8 & 15) * 17), (byte)((rgb >> 4 & 15) * 17), (byte)((rgb & 15) * 17));
        }
        return digits.Length == 8
            ? ThemeColor.Argb((byte)value, (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8))
            : ThemeColor.Rgb((byte)(value >> 16), (byte)(value >> 8), (byte)value);
    }

    private static ThemeColor? ReadFunction(ReadOnlySpan<char> name, ReadOnlySpan<char> arguments)
    {
        Span<char> lower = stackalloc char[8];
        if (name.Length > lower.Length || name.ToLowerInvariant(lower) != name.Length) return null;
        lower = lower[..name.Length];
        if (lower.SequenceEqual("color"))
        {
            // color(srgb 0.1 0.2 0.3 / 0.5): the space's name comes first. The wider gamuts are close enough for a card.
            arguments = arguments.TrimStart();
            int space = arguments.IndexOf(' ');
            if (space < 0) return null;
            arguments = arguments[space..];
        }

        Span<double> values = stackalloc double[4];
        Span<char> units = stackalloc char[4];
        values[3] = 1;
        int count = 0;
        foreach (Range range in arguments.SplitAny(" ,/\t\r\n"))
        {
            ReadOnlySpan<char> part = arguments[range];
            if (part.IsEmpty) continue;
            if (count == 4) return null;
            char unit = '\0';
            if (part[^1] == '%') { unit = '%'; part = part[..^1]; }
            else if (part.EndsWith("deg", StringComparison.OrdinalIgnoreCase)) part = part[..^3];
            if (part.Equals("none", StringComparison.OrdinalIgnoreCase)) part = "0";
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) || !double.IsFinite(number)) return null;
            units[count] = unit;
            values[count++] = number;
        }
        if (count < 3) return null;
        double alpha = Math.Clamp(units[3] == '%' ? values[3] / 100 : values[3], 0, 1);
        if (lower.SequenceEqual("rgb") || lower.SequenceEqual("rgba") || lower.SequenceEqual("color"))
        {
            double full = lower[0] == 'r' ? 255 : 1;
            return Pack(Part(values[0], units[0], full), Part(values[1], units[1], full), Part(values[2], units[2], full), alpha);
        }
        if (lower.SequenceEqual("hsl") || lower.SequenceEqual("hsla"))
        {
            double saturation = Math.Clamp(values[1] / 100, 0, 1), lightness = Math.Clamp(values[2] / 100, 0, 1);
            double hue = values[0];
            return Pack(Tone(0), Tone(8), Tone(4), alpha);

            double Tone(double offset)
            {
                double k = ((offset + (hue / 30)) % 12 + 12) % 12;
                return lightness - (saturation * Math.Min(lightness, 1 - lightness) * Math.Max(-1, Math.Min(Math.Min(k - 3, 9 - k), 1)));
            }
        }
        if (lower.SequenceEqual("oklab") || lower.SequenceEqual("oklch"))
        {
            double l = units[0] == '%' ? values[0] / 100 : values[0];
            double a = units[1] == '%' ? values[1] * 0.004 : values[1], b = units[2] == '%' ? values[2] * 0.004 : values[2];
            if (lower[4] == 'h') (a, b) = Polar(a, values[2]);
            double x = Cube(l + (0.3963377774 * a) + (0.2158037573 * b));
            double y = Cube(l - (0.1055613458 * a) - (0.0638541728 * b));
            double z = Cube(l - (0.0894841775 * a) - (1.2914855480 * b));
            return Pack(
                Encode((4.0767416621 * x) - (3.3077115913 * y) + (0.2309699292 * z)),
                Encode((-1.2684380046 * x) + (2.6097574011 * y) - (0.3413193965 * z)),
                Encode((-0.0041960863 * x) - (0.7034186147 * y) + (1.7076147010 * z)), alpha);
        }
        if (lower.SequenceEqual("lab") || lower.SequenceEqual("lch"))
        {
            double a = units[1] == '%' ? values[1] * 1.25 : values[1], b = units[2] == '%' ? values[2] * 1.25 : values[2];
            if (lower.SequenceEqual("lch")) (a, b) = Polar(units[1] == '%' ? values[1] * 1.5 : values[1], values[2]);
            double fy = (values[0] + 16) / 116, fx = fy + (a / 500), fz = fy - (b / 200);
            // CSS lab() is relative to D50; this matrix includes the adaptation to sRGB's D65.
            double x = 0.9642956764 * Unlab(fx), y = Unlab(fy), z = 0.8251046025 * Unlab(fz);
            return Pack(
                Encode((3.1341358 * x) - (1.6173863 * y) - (0.4906627 * z)),
                Encode((-0.9787955 * x) + (1.9162544 * y) + (0.0334428 * z)),
                Encode((0.0719553 * x) - (0.2289768 * y) + (1.4053861 * z)), alpha);
        }
        return null;

        static double Part(double value, char unit, double full) => value / (unit == '%' ? 100 : full);
    }

    private static (double A, double B) Polar(double chroma, double hue)
    {
        (double sin, double cos) = Math.SinCos(hue * Math.PI / 180);
        return (chroma * cos, chroma * sin);
    }

    private static double Cube(double value) => value * value * value;

    private static double Unlab(double value) => value > 6.0 / 29 ? Cube(value) : 3 * (6.0 / 29) * (6.0 / 29) * (value - (4.0 / 29));

    private static double Encode(double linear) =>
        linear <= 0.0031308 ? 12.92 * linear : (1.055 * Math.Pow(linear, 1 / 2.4)) - 0.055;

    private static ThemeColor Pack(double red, double green, double blue, double alpha) =>
        ThemeColor.Argb(Channel(alpha), Channel(red), Channel(green), Channel(blue));

    private static byte Channel(double value) => (byte)Math.Round(Math.Clamp(value, 0, 1) * 255, MidpointRounding.AwayFromZero);
}
