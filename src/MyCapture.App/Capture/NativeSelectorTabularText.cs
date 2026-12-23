using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.TextFormatting;
using MyCapture.App.Themes;

namespace MyCapture.App.Capture;

/// <summary>
/// One line of selector chip text laid out by WPF's own text formatter, with OpenType tabular
/// figures when asked: every digit takes the same advance, so a size such as "1920 × 1080" keeps its
/// width while its digits change. <see cref="FormattedText"/> has no typography options; this is the
/// path a <c>TextBlock</c> with <c>Typography.NumeralAlignment="Tabular"</c> takes.
/// </summary>
internal sealed class NativeSelectorTabularText : IDisposable
{
    private static readonly TextFormatter Formatter = TextFormatter.Create(TextFormattingMode.Ideal);
    private const double ParagraphWidth = 100_000;
    private TextLine? _line;

    internal NativeSelectorTabularText(string text, Typeface typeface, double size, Brush brush, double pixelsPerDip,
        bool tabular = true)
    {
        Text = text;
        var properties = new SingleStyleText.RunProperties(typeface, size, brush, CultureInfo.CurrentUICulture, pixelsPerDip,
            new TextTypography(tabular ? FontNumeralAlignment.Tabular : FontNumeralAlignment.Normal));
        // The formatter takes only a finite paragraph width; the line never wraps, so any wide one does.
        _line = new SingleStyleText(text, properties).Format(Formatter, 0, text.Length, ParagraphWidth, TextWrapping.NoWrap, 0);
        Width = _line.WidthIncludingTrailingWhitespace;
        Height = _line.Height;
        Baseline = _line.Baseline;
    }

    internal string Text { get; }

    internal double Width { get; }

    internal double Height { get; }

    internal double Baseline { get; }

    /// <summary>Draws the line with its top-left corner at <paramref name="origin"/>.</summary>
    internal void Draw(DrawingContext dc, Point origin)
    {
        ObjectDisposedException.ThrowIf(_line is null, this);
        _line.Draw(dc, origin, InvertAxes.None);
    }

    public void Dispose()
    {
        _line?.Dispose();
        _line = null;
    }
}
