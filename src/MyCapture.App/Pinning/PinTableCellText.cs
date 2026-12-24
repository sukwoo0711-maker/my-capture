using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.TextFormatting;
using MyCapture.App.Themes;
using MyCapture.Core.Primitives;

namespace MyCapture.App.Pinning;

/// <summary>
/// The one line of text in a table cell, placed in the cell once and drawn by the picture and by the selectable
/// table. It is the app's reading font with figures of one width, so the digits of a column line up.
/// </summary>
/// <remarks>
/// A value with line breaks (a quoted spreadsheet cell) shows them as spaces, so a one-line cell does not hide
/// everything after its first line, or show nothing for a value that starts with one, and a value that does not
/// fit ends with an ellipsis. The value itself, which copying uses, keeps its line breaks.
/// </remarks>
internal sealed class PinTableCellText
{
    /// <summary>
    /// The baseline below the top of a row: Pretendard's line box in the middle of it. Characters from a font
    /// with other measures stand on it too.
    /// </summary>
    private const double BaselineDip = 22;

    // The formatter takes only a finite width.
    private const double UnboundedWidth = 100_000;

    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("ko-KR");
    private static readonly TextTypography Figures = new(FontNumeralAlignment.Tabular, literal: true);
    private static readonly Typeface Regular = TypefaceOf(FontWeights.Normal);
    private static readonly Typeface SemiBold = TypefaceOf(FontWeights.SemiBold);
    private static readonly Typeface Bold = TypefaceOf(FontWeights.Bold);

    private readonly DrawingGroup _drawing = new();

    /// <summary>Places <paramref name="value"/> in a cell of its column.</summary>
    /// <param name="formatter">Created with <see cref="ThemeFonts.Formatting"/>.</param>
    internal PinTableCellText(TextFormatter formatter, string value, double columnWidth, TextAlignment alignment, FontWeight weight, Brush ink)
    {
        Text = Shown(value);
        double available = Math.Max(1, columnWidth - (ClipboardTextRenderer.TableHorizontalPadding * 2));
        SingleStyleText.RunProperties properties = PropertiesOf(weight, ink);
        using TextLine whole = new SingleStyleText(Text, properties).Format(formatter, 0, Text.Length, available, TextWrapping.NoWrap, 0);
        using TextLine? cut = whole.HasOverflowed ? whole.Collapse(new TextTrailingCharacterEllipsis(available, properties)) : null;
        TextLine line = cut ?? whole;
        IsTrimmed = cut is not null;
        Width = line.Width;
        double left = ClipboardTextRenderer.TableHorizontalPadding + (alignment switch
        {
            TextAlignment.Right => available - line.Width,
            TextAlignment.Center => (available - line.Width) / 2,
            _ => 0,
        });
        using (DrawingContext drawing = _drawing.Open()) line.Draw(drawing, new Point(left, BaselineDip - line.Baseline), InvertAxes.None);
        _drawing.Freeze();
    }

    /// <summary>The whole line, also when only a part of it fits.</summary>
    internal string Text { get; }

    /// <summary>The width of what the cell shows, without spaces at its end.</summary>
    internal double Width { get; }

    /// <summary>The value does not fit and ends with an ellipsis.</summary>
    internal bool IsTrimmed { get; }

    /// <summary>The text of a cell whose top left corner is the origin.</summary>
    internal Drawing Drawing => _drawing;

    /// <summary>The width a value takes on one line.</summary>
    internal static double Measure(TextFormatter formatter, string value, FontWeight weight)
    {
        string text = Shown(value);
        using TextLine line = new SingleStyleText(text, PropertiesOf(weight, ClipboardTextRenderer.TextForeground))
            .Format(formatter, 0, text.Length, UnboundedWidth, TextWrapping.NoWrap, 0);
        return line.WidthIncludingTrailingWhitespace;
    }

    private static string Shown(string value) => HangulText.Compose(ClipboardTextRenderer.SingleLine(value));

    private static SingleStyleText.RunProperties PropertiesOf(FontWeight weight, Brush ink) => new(
        weight == FontWeights.Bold ? Bold : weight == FontWeights.SemiBold ? SemiBold : Regular,
        ClipboardTextRenderer.TableFontSize, ink, Culture, pixelsPerDip: 1, Figures);

    private static Typeface TypefaceOf(FontWeight weight) => new(ThemeFonts.Ui, FontStyles.Normal, weight, FontStretches.Normal);
}
