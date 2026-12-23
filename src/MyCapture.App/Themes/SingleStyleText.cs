using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.TextFormatting;

namespace MyCapture.App.Themes;

/// <summary>
/// A string in one style for WPF's own text formatter, the path a TextBlock takes. <see cref="FormattedText"/>
/// has no typography options, so text that needs tabular figures or no ligatures is laid out here.
/// </summary>
internal sealed class SingleStyleText(string text, TextRunProperties properties) : TextSource
{
    private int _end = text.Length;

    /// <summary>
    /// Lays out the characters from <paramref name="start"/> to <paramref name="end"/> as one paragraph and
    /// returns its first line. The formatter takes only a finite <paramref name="width"/>.
    /// </summary>
    internal TextLine Format(TextFormatter formatter, int start, int end, double width, TextWrapping wrapping, double lineHeight)
    {
        _end = end;
        return formatter.FormatLine(this, start, width, new Paragraph(properties, wrapping, lineHeight), null);
    }

    public override TextRun GetTextRun(int textSourceCharacterIndex) =>
        textSourceCharacterIndex < _end
            ? new TextCharacters(text, textSourceCharacterIndex, _end - textSourceCharacterIndex, properties)
            : new TextEndOfParagraph(1);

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
