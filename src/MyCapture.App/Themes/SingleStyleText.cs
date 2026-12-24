using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.TextFormatting;

namespace MyCapture.App.Themes;

/// <summary>
/// A string in one style for WPF's own text formatter, the path a TextBlock takes. <see cref="FormattedText"/>
/// has no typography options, so text that needs tabular figures or no ligatures is laid out here.
/// </summary>
internal sealed class SingleStyleText(string text, SingleStyleText.RunProperties properties) : TextSource
{
    private int _end = text.Length;
    private RunProperties? _keycaps;

    /// <summary>
    /// Lays out the characters from <paramref name="start"/> to <paramref name="end"/> as one paragraph and
    /// returns its first line. The formatter takes only a finite <paramref name="width"/>.
    /// </summary>
    internal TextLine Format(TextFormatter formatter, int start, int end, double width, TextWrapping wrapping, double lineHeight)
    {
        _end = end;
        return formatter.FormatLine(this, start, width, new Paragraph(properties, wrapping, lineHeight), null);
    }

    public override TextRun GetTextRun(int textSourceCharacterIndex)
    {
        if (textSourceCharacterIndex >= _end) return new TextEndOfParagraph(1);
        (int key, int length) = Keycaps.In(text, textSourceCharacterIndex, _end).FirstOrDefault();
        return length > 0 && key == textSourceCharacterIndex
            ? new TextCharacters(text, key, length, _keycaps ??= properties.In(Keycaps.Font))
            : new TextCharacters(text, textSourceCharacterIndex, (length > 0 ? key : _end) - textSourceCharacterIndex, properties);
    }

    public override TextSpan<CultureSpecificCharacterBufferRange> GetPrecedingText(int textSourceCharacterIndexLimit) =>
        new(0, new CultureSpecificCharacterBufferRange(properties.CultureInfo,
            new CharacterBufferRange(string.Empty, 0, 0)));

    public override int GetTextEffectCharacterIndexFromTextSourceCharacterIndex(int textSourceCharacterIndex) =>
        textSourceCharacterIndex;

    internal sealed class RunProperties : TextRunProperties
    {
        private readonly Typeface _typeface;
        private readonly double _size;
        private readonly Brush _brush;
        private readonly CultureInfo _culture;
        private readonly TextRunTypographyProperties _typography;

        internal RunProperties(Typeface typeface, double size, Brush brush, CultureInfo culture, double pixelsPerDip,
            TextRunTypographyProperties typography)
        {
            _typeface = typeface;
            _size = size;
            _brush = brush;
            _culture = culture;
            _typography = typography;
            PixelsPerDip = pixelsPerDip;
        }

        /// <summary>The same style in another font.</summary>
        internal RunProperties In(FontFamily family) => new(new Typeface(family, _typeface.Style, _typeface.Weight, _typeface.Stretch),
            _size, _brush, _culture, PixelsPerDip, _typography);

        public override Typeface Typeface => _typeface;
        public override double FontRenderingEmSize => _size;
        public override double FontHintingEmSize => _size;
        public override TextDecorationCollection? TextDecorations => null;
        public override Brush ForegroundBrush => _brush;
        public override Brush? BackgroundBrush => null;
        public override CultureInfo CultureInfo => _culture;
        public override TextEffectCollection? TextEffects => null;
        public override TextRunTypographyProperties TypographyProperties => _typography;
    }

    private sealed class Paragraph(TextRunProperties properties, TextWrapping wrapping, double lineHeight) : TextParagraphProperties
    {
        public override FlowDirection FlowDirection => FlowDirection.LeftToRight;
        public override TextAlignment TextAlignment => TextAlignment.Left;
        public override double LineHeight => lineHeight;
        public override bool FirstLineInParagraph => true;
        public override TextRunProperties DefaultTextRunProperties => properties;
        public override TextWrapping TextWrapping => wrapping;
        public override TextMarkerProperties? TextMarkerProperties => null;
        public override double Indent => 0;
    }
}
