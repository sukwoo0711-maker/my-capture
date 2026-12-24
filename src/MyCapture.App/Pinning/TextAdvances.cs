using System.Collections.Concurrent;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using MyCapture.App.Themes;

namespace MyCapture.App.Pinning;

/// <summary>How wide each character of a text is drawn, for breaking the text into lines without formatting it.</summary>
internal interface ITextAdvances
{
    /// <summary>The width in DIP of the character at <paramref name="index"/>, which takes <paramref name="length"/> code units.</summary>
    double At(string text, int index, out int length);
}

/// <summary>A text in one font and size.</summary>
internal sealed class SizedAdvances(TextAdvances font, double sizeDip) : ITextAdvances
{
    public double At(string text, int index, out int length) => font.At(text, index, out length) * sizeDip;
}

/// <summary>The advance width of each character, in ems, in a font and the ones that stand in for its missing characters.</summary>
internal sealed class TextAdvances
{
    private static readonly ConcurrentDictionary<(string Family, int Weight, bool Slanted), TextAdvances> Cache = new();
    private static readonly string[] Fallbacks = ["Segoe UI", "Malgun Gothic", "Segoe UI Emoji", "Segoe UI Symbol"];

    internal static TextAdvances Prose { get; } = For(ThemeFonts.Ui, FontWeights.Normal, FontStyles.Normal);
    internal static TextAdvances FixedWidth { get; } = For(PlainTextFont.FixedWidth, FontWeights.Normal, FontStyles.Normal);

    // The box of a key is one glyph of the emoji font, as wide as its other ones.
    private static readonly Lazy<float> Keycap = new(static () => For(Keycaps.Font, FontWeights.Normal, FontStyles.Normal).Measure(0x1F600));

    private readonly Lazy<Metrics?> _font;
    private readonly Lazy<Metrics?[]> _fallbacks;
    private readonly bool _evenHangul;
    // Measured widths by character; a page is filled as its characters appear. Two threads may fill the
    // same page, both with the same widths.
    private readonly float[]?[] _pages = new float[]?[256];
    private float _syllable = -1, _digit = -1;

    private TextAdvances(FontFamily family, FontWeight weight, FontStyle style)
    {
        _font = new(() => Open(family, weight, style));
        _fallbacks = new(() => Fallbacks.Select(name => Open(new FontFamily(name), weight, style)).ToArray());
        _evenHangul = family.Source == PlainTextFont.FixedWidth.Source || family.Source == ThemeFonts.Ui.Source;
    }

    internal static TextAdvances For(FontFamily family, FontWeight weight, FontStyle style) =>
        Cache.GetOrAdd((family.Source, weight.ToOpenTypeWeight(), style != FontStyles.Normal), _ => new TextAdvances(family, weight, style));

    // The dictionaries are asked for once: each read of the GlyphTypeface properties creates a new one.
    private sealed record Metrics(IDictionary<int, ushort> Glyphs, IDictionary<ushort, double> Widths)
    {
        internal float? Width(int character) => Glyphs.TryGetValue(character, out ushort glyph) ? (float)Widths[glyph] : null;
    }

    private static Metrics? Open(FontFamily family, FontWeight weight, FontStyle style) =>
        new Typeface(family, style, weight, FontStretches.Normal).TryGetGlyphTypeface(out GlyphTypeface face)
            ? new Metrics(face.CharacterToGlyphMap, face.AdvanceWidths) : null;

    /// <summary>At least as wide as a digit whose width is the same as the others' (<see cref="FontNumeralAlignment.Tabular"/>).</summary>
    internal double WidestDigit
    {
        get
        {
            if (_digit < 0) _digit = Enumerable.Range('0', 10).Max(digit => Width((char)digit));
            return _digit;
        }
    }

    /// <summary>Whether the font itself draws the character, and no other one stands in for it.</summary>
    internal bool Has(char character) => _font.Value?.Glyphs.ContainsKey(character) == true;

    /// <summary>The width of the character at <paramref name="index"/>, which takes <paramref name="length"/> code units.</summary>
    internal double At(string text, int index, out int length)
    {
        length = 1;
        char character = text[index];
        // Every Hangul syllable of the pins' own fonts has the same width.
        if (_evenHangul && character is >= '\uAC00' and <= '\uD7A3') return _syllable >= 0 ? _syllable : _syllable = Measure('\uAC00');
        if (character <= '9' && Keycaps.LengthAt(text, index) is > 0 and var key)
        {
            length = key;
            return Keycap.Value;
        }
        if (!char.IsHighSurrogate(character) || index + 1 >= text.Length || !char.IsLowSurrogate(text[index + 1])) return Width(character);
        length = 2;
        // The skin tone and the parts of a joined emoji add nothing to the glyph they change.
        int scalar = char.ConvertToUtf32(character, text[index + 1]);
        return scalar is >= 0x1F3FB and <= 0x1F3FF || (index > 0 && text[index - 1] == '\u200D') ? 0 : Measure(scalar);
    }

    private float Width(char character)
    {
        float[]? page = _pages[character >> 8];
        if (page is null)
        {
            page = new float[256];
            Array.Fill(page, -1);
            _pages[character >> 8] = page;
        }
        float width = page[character & 0xFF];
        return width >= 0 ? width : page[character & 0xFF] = Measure(character);
    }

    private float Measure(int character)
    {
        if (character <= 0xFFFF && IsZeroWidth((char)character)) return 0;
        if (_font.Value?.Width(character) is { } width) return width;
        // WPF picks the substitute by its own table; the widest of the likely ones never leaves a line short.
        float? widest = _fallbacks.Value.Max(fallback => fallback?.Width(character));
        return widest ?? 1;
    }

    internal static bool IsZeroWidth(char character) => character is >= '\u200B' and <= '\u200F' or '\u2060' or '\uFEFF' or >= '\uFE00' and <= '\uFE0F'
        || (character >= '\u0300' && char.GetUnicodeCategory(character) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark);
}
