using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using MyCapture.App.Editing;
using MyCapture.App.Themes;
using MyCapture.Core.Pin;
using MyCapture.Core.Themes;

namespace MyCapture.App.Pinning;

/// <summary>
/// The measures, colours and building blocks of a document pin. A Markdown pin is 15 DIP text on white;
/// formatted text keeps the same rhythm in its source's size and on its source's paper.
/// </summary>
internal sealed class PinDocumentStyle
{
    /// <summary>
    /// SteelBlue's hue and saturation at the lightness that keeps a link at WCAG AA on the white
    /// page (5.3:1) and on a table header's WhiteSmoke (4.9:1); SteelBlue gave 4.1:1 and 3.8:1.
    /// </summary>
    internal static readonly SolidColorBrush LightLink = Frozen(ThemeColor.Rgb(0x3C, 0x6F, 0x9A));
    private static readonly SolidColorBrush DarkLink = Frozen(ThemeColor.Rgb(0x8A, 0xB4, 0xD8));
    internal static readonly FontFamily CodeFont = PlainTextFont.FixedWidth;

    internal static PinDocumentStyle Markdown { get; } = new(ThemeFonts.Ui, TypeScale.Content.MarkdownBody, ThemeColor.Rgb(255, 255, 255), ThemeColor.Rgb(0, 0, 0));

    private readonly double _scale;

    internal PinDocumentStyle(FontFamily family, double fontSize, ThemeColor background, ThemeColor foreground)
    {
        Family = family;
        FontSize = fontSize;
        _scale = fontSize / TypeScale.Content.MarkdownBody;
        bool dark = ThemeContrast.RelativeLuminance(background) < 0.18;
        Background = Frozen(background);
        Foreground = Frozen(foreground);
        Shade = Frozen(PinHtmlReader.CodeTint(background));
        Line = Frozen(ThemeContrast.Composite(dark ? ThemeColor.Argb(52, 255, 255, 255) : ThemeColor.Argb(44, 0, 0, 0), background));
        Faint = Frozen(ThemeContrast.Composite(ThemeColor.Argb(150, foreground.R, foreground.G, foreground.B), background));
        Link = dark ? DarkLink : LightLink;
    }

    internal FontFamily Family { get; }
    internal double FontSize { get; }
    internal double LineHeight => Math.Round(FontSize * 1.52);

    internal Brush Background { get; }
    internal Brush Foreground { get; }
    /// <summary>Behind code and header cells.</summary>
    internal Brush Shade { get; }
    /// <summary>Rules, table borders and the bar of a quotation.</summary>
    internal Brush Line { get; }
    /// <summary>Quotations and the pin's own notes.</summary>
    internal Brush Faint { get; }
    internal Brush Link { get; }

    internal FlowDocument CreateDocument()
    {
        var document = new FlowDocument
        {
            FontFamily = Family,
            FontSize = FontSize,
            Foreground = Foreground,
            Background = Background,
            PagePadding = new Thickness(PinDocumentLayout.SidePadding, 20, PinDocumentLayout.SidePadding, 20),
            ColumnWidth = double.PositiveInfinity,
            TextAlignment = TextAlignment.Left,
            // The language picks the fonts of the characters the reading font lacks.
            Language = XmlLanguage.GetLanguage(CultureInfo.GetCultureInfo("ko-KR").IetfLanguageTag),
        };
        TextOptions.SetTextFormattingMode(document, ThemeFonts.Formatting);
        LiteralShaping.Apply(document);
        return document;
    }

    internal Paragraph Paragraph() => new()
    {
        Margin = Space(0, 0, 0, 7),
        LineHeight = LineHeight,
        // A line whose missing characters come from a taller font keeps the rhythm of the others.
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
    };

    internal Paragraph Heading(int level)
    {
        double size = _scale * level switch
        {
            1 => TypeScale.Content.MarkdownHeading1,
            2 => TypeScale.Content.MarkdownHeading2,
            3 => TypeScale.Content.MarkdownHeading3,
            _ => TypeScale.Content.MarkdownHeadingOther,
        };
        return new Paragraph
        {
            Tag = level,
            FontSize = size,
            FontWeight = FontWeights.SemiBold,
            LineHeight = Math.Max(LineHeight, Math.Round(size * 1.3)),
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            Margin = Space(0, level == 1 ? 0 : 10, 0, 10),
            KeepWithNext = true,
        };
    }

    internal Paragraph Rule(object tag) => new()
    {
        Tag = tag,
        BorderBrush = Line,
        BorderThickness = new Thickness(0, 0, 0, 1),
        FontSize = TypeScale.Content.MarkdownRuleSpacer,
        LineHeight = 1,
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        Margin = Space(0, 8, 0, 12),
    };

    internal Section Quote(IReadOnlyList<Block> blocks)
    {
        var quote = new Section
        {
            BorderBrush = Line,
            BorderThickness = new Thickness(3, 0, 0, 0),
            Padding = Space(12, 2, 0, 2),
            Margin = Space(0, 4, 0, 12),
        };
        quote.Blocks.AddRange(blocks);
        // The bar is as long as the text beside it.
        if (blocks.Count > 0) blocks[^1].Margin = blocks[^1].Margin with { Bottom = 0 };
        return quote;
    }

    /// <summary>A block of code; <see cref="FrameworkContentElement.Tag"/> holds its exact text.</summary>
    internal Paragraph CodeBlock(string code)
    {
        double size = _scale * TypeScale.Content.MarkdownCode;
        // The line break before a closing fence ends the last line; it does not start another one.
        string shown = code.EndsWith("\r\n", StringComparison.Ordinal) ? code[..^2] : code.EndsWith('\n') || code.EndsWith('\r') ? code[..^1] : code;
        return new Paragraph(new Run(shown))
        {
            Tag = code,
            FontFamily = CodeFont,
            FontSize = size,
            LineHeight = Math.Round(size * 1.43),
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            Background = Shade,
            Padding = Space(12, 11, 12, 11),
            Margin = Space(0, 5, 0, 12),
            KeepTogether = false,
        };
    }

    internal Table Table(int columns)
    {
        var table = new Table { CellSpacing = 0, Margin = Space(0, 6, 0, 12) };
        for (int column = 0; column < columns; column++) table.Columns.Add(new TableColumn());
        table.RowGroups.Add(new TableRowGroup());
        // The digits of a column line up.
        Typography.SetNumeralAlignment(table, FontNumeralAlignment.Tabular);
        return table;
    }

    /// <param name="firstColumn">A cell draws the lines to its right and below it, and at the edge of the table the ones before it.</param>
    internal TableCell Cell(Paragraph paragraph, bool header, TextAlignment alignment, bool firstColumn, bool firstRow)
    {
        paragraph.Margin = new Thickness(0);
        paragraph.TextAlignment = alignment;
        return new TableCell(paragraph)
        {
            BorderBrush = Line,
            BorderThickness = new Thickness(firstColumn ? 1 : 0, firstRow ? 1 : 0, 1, 1),
            Padding = Space(9, 6, 9, 6),
            FontWeight = header ? FontWeights.SemiBold : FontWeights.Normal,
            Background = header ? Shade : Brushes.Transparent,
        };
    }

    internal Thickness Space(double left, double top, double right, double bottom) =>
        new(Math.Round(left * _scale), Math.Round(top * _scale), Math.Round(right * _scale), Math.Round(bottom * _scale));

    internal static SolidColorBrush Frozen(ThemeColor color)
    {
        var brush = new SolidColorBrush(Color.FromArgb(color.A, color.R, color.G, color.B));
        brush.Freeze();
        return brush;
    }
}
