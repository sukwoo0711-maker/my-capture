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
    internal static readonly FontFamily CodeFont = PlainTextFont.FixedWidth;
    private static readonly FontFamily SymbolFont = new("Segoe UI Symbol");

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
        Link = Frozen(PinHtmlReader.LinkColor(background));
    }

    internal FontFamily Family { get; }
    internal double FontSize { get; }
    internal double LineHeight => LineHeightOf(FontSize);

    internal Brush Background { get; }
    internal Brush Foreground { get; }
    /// <summary>Behind code and header cells.</summary>
    internal Brush Shade { get; }
    /// <summary>Rules, table borders and the bar of a quotation.</summary>
    internal Brush Line { get; }
    /// <summary>Quotations and the pin's own notes.</summary>
    internal Brush Faint { get; }
    internal SolidColorBrush Link { get; }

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
        // Repeated from the document, which does not hold the paragraph yet when its text is measured.
        FontFamily = Family,
        FontSize = FontSize,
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
            FontFamily = Family,
            FontSize = size,
            FontWeight = FontWeights.SemiBold,
            LineHeight = Math.Max(LineHeight, Math.Round(size * 1.3)),
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            // A heading is nearer to what it names than to what came before it.
            Margin = level switch { 1 or 2 => Space(0, 18, 0, 7), 3 => Space(0, 15, 0, 5), _ => Space(0, 12, 0, 4) },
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

    internal Section Quote(IReadOnlyList<Block> blocks) => Enclose(blocks, new Section
    {
        BorderBrush = Line,
        BorderThickness = new Thickness(3, 0, 0, 0),
        Padding = Space(12, 2, 0, 2),
        Margin = Space(0, 4, 0, 12),
    });

    /// <summary>Text on a colour of its own, as a note in an article.</summary>
    internal Section Panel(Brush background, IReadOnlyList<Block> blocks) => Enclose(blocks, new Section
    {
        Background = background,
        Padding = Space(12, 10, 12, 10),
        Margin = Space(0, 5, 0, 12),
    });

    /// <summary>A line that sits on the code below it, as the name of the file or the language.</summary>
    internal Section CodeTitle(Brush background, IReadOnlyList<Block> blocks) => Enclose(blocks, new Section
    {
        Background = background,
        Padding = Space(12, 6, 12, 6),
        Margin = Space(0, 5, 0, 0),
    });

    // The section is as tall as the text in it: its own padding takes the place of the last margin.
    private static Section Enclose(IReadOnlyList<Block> blocks, Section section)
    {
        section.Blocks.AddRange(blocks);
        Begin(section.Blocks);
        foreach (Block last in Ends(section.Blocks)) last.Margin = last.Margin with { Bottom = 0 };
        return section;
    }

    /// <summary>Takes away the space above a heading that nothing comes before.</summary>
    internal static void Begin(BlockCollection blocks)
    {
        if (blocks.FirstBlock is Paragraph { Tag: int } heading) heading.Margin = heading.Margin with { Top = 0 };
    }

    /// <summary>The last of the blocks and, inside it, the last ones of its own blocks.</summary>
    internal static IEnumerable<Block> Ends(BlockCollection blocks)
    {
        for (Block? last = blocks.LastBlock; last is not null; last = last switch
        {
            Section section => section.Blocks.LastBlock,
            List list => list.ListItems.LastListItem?.Blocks.LastBlock,
            _ => null,
        }) yield return last;
    }

    /// <summary>A block of code; <see cref="FrameworkContentElement.Tag"/> holds its exact text.</summary>
    internal Paragraph CodeBlock(string code)
    {
        // The line break before a closing fence ends the last line; it does not start another one.
        string shown = code.EndsWith("\r\n", StringComparison.Ordinal) ? code[..^2] : code.EndsWith('\n') || code.EndsWith('\r') ? code[..^1] : code;
        Paragraph block = CodeBlock(code, CodeFontSize);
        block.Inlines.Add(new Run(shown));
        return block;
    }

    internal double CodeFontSize => _scale * TypeScale.Content.MarkdownCode;

    /// <summary>An empty block for the code in <paramref name="tag"/>.</summary>
    internal Paragraph CodeBlock(string tag, double fontSize) => new()
    {
        Tag = tag,
        FontFamily = CodeFont,
        FontSize = fontSize,
        LineHeight = Math.Round(fontSize * 1.43),
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        Background = Shade,
        Padding = Space(12, 11, 12, 11),
        Margin = Space(0, 5, 0, 12),
        KeepTogether = false,
    };

    private const double ListIndent = 23;

    /// <param name="nested">A list in an item ends as the item does; what follows the whole list stands apart from it.</param>
    internal List List(TextMarkerStyle marker, int start, bool nested) => new()
    {
        MarkerStyle = marker,
        StartIndex = start,
        Margin = Space(0, 0, 0, nested ? 0 : 12),
        Padding = Space(ListIndent, 0, 0, 0),
    };

    /// <remarks>A text glyph remains selectable and has no interactive checkbox state.</remarks>
    /// <param name="hangs">Whether it takes the place of the bullet, and not that of the first letter after a number.</param>
    internal void AddCheckBox(Paragraph item, bool isChecked, bool hangs = true)
    {
        var box = new Run(isChecked ? "☑ " : "☐ ") { FontFamily = SymbolFont };
        if (hangs) AddMarker(item, box);
        else Insert(item, box);
    }

    /// <summary>The bullet of a list at a depth that counts from 1; None where <see cref="AddRing"/> draws it.</summary>
    internal static TextMarkerStyle BulletOf(int depth) => (depth % 3) switch { 1 => TextMarkerStyle.Disc, 2 => TextMarkerStyle.None, _ => TextMarkerStyle.Box };

    /// <summary>The ring of a list inside a list; WPF's own is as tall as a letter.</summary>
    internal void AddRing(Paragraph item)
    {
        Insert(item, new Run("○\t") { FontFamily = SymbolFont, FontSize = FontSize / 2, BaselineAlignment = BaselineAlignment.Center });
        // Right above and below the bullets of the other lists. The tab ends where the text begins.
        item.TextIndent = -FontSize * 1.06;
    }

    private static void Insert(Paragraph item, Run marker)
    {
        if (item.Inlines.FirstInline is { } first) item.Inlines.InsertBefore(first, marker);
        else item.Inlines.Add(marker);
    }

    /// <summary>Puts a marker WPF has no list style for where the bullet of the item would be.</summary>
    internal void AddMarker(Paragraph item, Run marker)
    {
        Insert(item, marker);
        double width = PinDocumentLayout.MarkerWidth(item);
        item.TextIndent = -width;
        // A long one moves the text of its item; the lines after the first begin below that text.
        item.Margin = item.Margin with { Left = Math.Ceiling(Math.Max(0, width - Space(ListIndent, 0, 0, 0).Left)) };
    }

    /// <summary>The number zero, which the lists of WPF do not have: they count from one.</summary>
    internal void AddZero(Paragraph item)
    {
        var number = new Run("0.");
        AddMarker(item, number);
        // Right above WPF's own numbers. The tab ends where the text begins.
        number.Text += "\t";
        item.TextIndent -= 0.6 * item.FontSize;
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

    internal static double LineHeightOf(double fontSize) => Math.Round(fontSize * 1.52);

    internal Thickness Space(double left, double top, double right, double bottom) =>
        new(Math.Round(left * _scale), Math.Round(top * _scale), Math.Round(right * _scale), Math.Round(bottom * _scale));

    internal static SolidColorBrush Frozen(ThemeColor color)
    {
        var brush = new SolidColorBrush(Color.FromArgb(color.A, color.R, color.G, color.B));
        brush.Freeze();
        return brush;
    }
}
