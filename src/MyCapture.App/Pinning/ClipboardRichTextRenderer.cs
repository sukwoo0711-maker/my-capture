using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Themes;
using MyCapture.Core.Pin;
using MyCapture.Core.Primitives;
using MyCapture.Core.Themes;
using List = System.Windows.Documents.List;

namespace MyCapture.App.Pinning;

/// <summary>
/// Draws formatted clipboard text in its source's size, colours and font, with the rhythm of a Markdown pin.
/// Links and pictures of the source are text here; nothing is fetched or opened.
/// </summary>
internal static partial class ClipboardRichTextRenderer
{
    private const int MaxPreviewCharacters = 16_384;
    private const int MaxTitleCharacters = 60;

    /// <param name="pageWidth">The width of the page, or null for the one that fits the text.</param>
    /// <remarks>Call on an STA thread. The returned bitmap can be used across threads.</remarks>
    internal static BitmapSource Render(PinRichDocument source, double scale, double? pageWidth = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ClipboardTextRenderer.ValidateScale(scale);
        PinRichDocument shown = Limit(source);
        PinDocumentStyle style = StyleOf(source);
        FlowDocument document = new Builder(shown, style).Document();
        double width = pageWidth ?? PinDocumentLayout.PageWidth(document);
        PinDocumentLayout.Fit(document, width);
        return PinDocumentPicture.Render(document, style, width, ClipboardTextRenderer.PlainMinimumHeight, continued: !ReferenceEquals(shown, source), scale);
    }

    /// <summary>The page width for a text that takes the place of another one in <paramref name="frame"/>.</summary>
    /// <remarks>Call on an STA thread.</remarks>
    internal static double PageWidthFor(PinRichDocument source, Size frame)
    {
        PinRichDocument shown = Limit(source);
        PinDocumentStyle style = StyleOf(source);
        return PinDocumentLayout.WidthFor(frame, width =>
        {
            FlowDocument document = new Builder(shown, style).Document();
            PinDocumentLayout.Fit(document, width);
            return PinDocumentPicture.Height(document, width, ClipboardTextRenderer.PlainMinimumHeight);
        });
    }

    /// <summary>Creates a fresh selectable document with all of the text.</summary>
    /// <remarks>Call on the owning UI/STA thread.</remarks>
    internal static FlowDocument CreateDocument(PinRichDocument source) => new Builder(source, StyleOf(source)).Document();

    private static PinDocumentStyle StyleOf(PinRichDocument source) => new(
        source.FontFamily is { } family ? new FontFamily(family) : ThemeFonts.Ui, source.FontSizeDip,
        PinRichDocument.TryColor(source.Background) ?? ThemeColor.Rgb(255, 255, 255), PinRichDocument.TryColor(source.Foreground) ?? ThemeColor.Rgb(0, 0, 0));

    /// <summary>The part of a long document its picture shows; the same document when that is all of it.</summary>
    private static PinRichDocument Limit(PinRichDocument source)
    {
        if (source.AllRuns().Sum(static run => (long)run.Text.Length) <= MaxPreviewCharacters) return source;
        int left = MaxPreviewCharacters;
        var blocks = new List<PinRichBlock>();
        foreach (PinRichBlock block in source.Blocks)
        {
            if (left <= 0) break;
            blocks.Add(block.Table is null ? block with { Runs = Take(block.Runs, ref left) } : block with { Table = new PinRichTable(Take(block.Table.Rows, ref left)) });
        }
        return source with { Blocks = blocks };
    }

    private static List<PinRichRow> Take(IReadOnlyList<PinRichRow> rows, ref int left)
    {
        var taken = new List<PinRichRow>();
        foreach (PinRichRow row in rows)
        {
            if (left <= 0) break;
            taken.Add(row);
            left -= row.Cells.Sum(static cell => cell.Runs.Sum(static run => run.Text.Length));
        }
        return taken;
    }

    private static List<PinRichRun> Take(IReadOnlyList<PinRichRun> runs, ref int left)
    {
        var taken = new List<PinRichRun>();
        foreach (PinRichRun run in runs)
        {
            if (left <= 0) break;
            int length = Math.Min(left, run.Text.Length);
            if (length < run.Text.Length && char.IsHighSurrogate(run.Text[length - 1]) && length > 1) length--;
            taken.Add(length == run.Text.Length ? run : run with { Text = run.Text[..length] });
            left -= run.Text.Length;
        }
        return taken;
    }

    private sealed class Builder(PinRichDocument source, PinDocumentStyle style)
    {
        private readonly IReadOnlyList<PinRichBlock> _blocks = source.Blocks;
        private readonly Dictionary<string, Brush> _brushes = [];

        internal FlowDocument Document()
        {
            FlowDocument document = style.CreateDocument();
            document.Blocks.AddRange(Blocks(0, _blocks.Count, 0, 0, null));
            if (document.Blocks.Count == 0) document.Blocks.Add(new Paragraph());
            PinDocumentStyle.Begin(document.Blocks);
            return document;
        }

        /// <summary>The blocks of [start, end), which are inside <paramref name="quote"/> quotations, <paramref name="depth"/> lists and a panel of <paramref name="fill"/>.</summary>
        internal List<Block> Blocks(int start, int end, int quote, int depth, string? fill)
        {
            var blocks = new List<Block>();
            bool isTitled = false;
            while (start < end)
            {
                PinRichBlock block = _blocks[start];
                int next = start + 1;
                if (block.Quote > quote)
                {
                    while (next < end && _blocks[next].Quote > quote) next++;
                    blocks.Add(style.Quote(Blocks(start, next, quote + 1, depth, fill)));
                }
                else if (Fill(block) is { } background && background != fill)
                {
                    while (next < end && Fill(_blocks[next]) == background && _blocks[next].Quote >= quote && _blocks[next].Indent >= block.Indent) next++;
                    List<Block> inside = Blocks(start, next, quote, depth, background);
                    isTitled = next == start + 1 && next < end && IsCodeTitle(block, _blocks[next]);
                    blocks.Add(isTitled ? style.CodeTitle(Brush(background), inside) : style.Panel(Brush(background), inside));
                    start = next;
                    continue;
                }
                else if (block.Indent > depth)
                {
                    while (next < end && _blocks[next].Indent > depth && _blocks[next].Quote >= quote) next++;
                    AddLists(blocks, start, next, quote, depth + 1, fill);
                }
                else
                {
                    Block leaf = Leaf(block);
                    if (isTitled) leaf.Margin = leaf.Margin with { Top = 0 };
                    blocks.Add(leaf);
                }
                isTitled = false;
                start = next;
            }
            return blocks;
        }

        /// <summary>Whether a short line on a colour of its own is the title bar of the code right below it, as the name of the language.</summary>
        private static bool IsCodeTitle(PinRichBlock block, PinRichBlock next) => next.Kind == PinRichBlockKind.Code
            && block is { Kind: PinRichBlockKind.Paragraph, Marker: PinRichMarker.None } && (block.Quote, block.Indent) == (next.Quote, next.Indent)
            && block.Runs.Sum(static run => run.Text.Length) <= MaxTitleCharacters && !block.Runs.Any(static run => run.Text.Contains('\n'));

        // A code block draws its background itself.
        private static string? Fill(PinRichBlock block) => block.Kind == PinRichBlockKind.Code ? null : block.Background;

        /// <summary>The items of [start, end) at <paramref name="depth"/>; a new list starts where the marker changes or the numbers do not go on.</summary>
        private void AddLists(List<Block> blocks, int start, int end, int quote, int depth, string? fill)
        {
            List? list = null;
            PinRichMarker? current = null;
            int number = 0;
            while (start < end)
            {
                PinRichBlock first = _blocks[start];
                int next = start + 1;
                while (next < end && !StartsItem(_blocks[next], depth)) next++;
                PinRichMarker marker = !StartsItem(first, depth) ? PinRichMarker.None : first.Marker == PinRichMarker.Unchecked ? PinRichMarker.Checked
                    : IsZero(first) ? PinRichMarker.Label : first.Marker;
                bool counted = marker is >= PinRichMarker.Number and <= PinRichMarker.UpperRoman;
                if (list is null || marker != current || (counted && first.Number != number))
                {
                    // The parts of one list keep together.
                    if (list is not null) list.Margin = new Thickness(0);
                    list = style.List(MarkerOf(marker, depth), counted ? first.Number : 1, depth > 1);
                    blocks.Add(list);
                    current = marker;
                }
                number = first.Number + 1;
                var item = new ListItem();
                item.Blocks.AddRange(Blocks(start, next, quote, depth, fill));
                list.ListItems.Add(item);
                start = next;
            }
        }

        private static bool StartsItem(PinRichBlock block, int depth) => block.Indent == depth && block.Marker != PinRichMarker.None;

        /// <summary>A list of WPF counts from one, so an item before that has its number as text.</summary>
        private static bool IsZero(PinRichBlock block) => block is { Marker: >= PinRichMarker.Number and <= PinRichMarker.UpperRoman, Number: < 1 };

        private static TextMarkerStyle MarkerOf(PinRichMarker marker, int depth) => marker switch
        {
            PinRichMarker.Bullet => PinDocumentStyle.BulletOf(depth),
            PinRichMarker.Number => TextMarkerStyle.Decimal,
            PinRichMarker.LowerLetter => TextMarkerStyle.LowerLatin,
            PinRichMarker.UpperLetter => TextMarkerStyle.UpperLatin,
            PinRichMarker.LowerRoman => TextMarkerStyle.LowerRoman,
            PinRichMarker.UpperRoman => TextMarkerStyle.UpperRoman,
            _ => TextMarkerStyle.None,
        };

        private Block Leaf(PinRichBlock block)
        {
            switch (block.Kind)
            {
                case PinRichBlockKind.Rule: return style.Rule(PinRichBlockKind.Rule);
                case PinRichBlockKind.Table: return Table(block.Table!);
                case PinRichBlockKind.Code: return Code(block);
            }
            Paragraph paragraph = block.Kind == PinRichBlockKind.Heading ? style.Heading(block.Level) : style.Paragraph();
            double[] sizes = AddRuns(paragraph, block.Runs);
            if (block.Marker is PinRichMarker.Checked or PinRichMarker.Unchecked) style.AddCheckBox(paragraph, block.Marker == PinRichMarker.Checked);
            else if (block.Label is { } label) style.AddMarker(paragraph, new Run(label + " "));
            else if (IsZero(block)) style.AddZero(paragraph);
            else if (block.Marker == PinRichMarker.Bullet && MarkerOf(block.Marker, block.Indent) == TextMarkerStyle.None) style.AddRing(paragraph);
            paragraph.TextAlignment = AlignmentOf(block.Alignment);
            SetLineHeight(paragraph, block.Runs, sizes);
            return paragraph;
        }

        private Paragraph Code(PinRichBlock block)
        {
            double size = block.Runs.Max(static run => run.Size) is { } largest ? largest * style.FontSize : style.CodeFontSize;
            // The tag keeps the lines of the code as they are.
            Paragraph code = style.CodeBlock(string.Concat(block.Runs.Select(static run => run.Text)), size);
            if (block.Background is { } background) code.Background = Brush(background);
            AddRuns(code, block.Runs);
            return code;
        }

        private double[] AddRuns(Paragraph paragraph, IReadOnlyList<PinRichRun> runs)
        {
            double[] sizes = SizesOf(runs, paragraph.FontSize);
            for (int index = 0; index < runs.Count; index++)
            {
                PinRichRun run = runs[index];
                int start = 0;
                while (true)
                {
                    int end = run.Text.IndexOf('\n', start);
                    if (end != start && start < run.Text.Length) paragraph.Inlines.Add(Format(run, run.Text[start..(end < 0 ? run.Text.Length : end)], sizes[index]));
                    if (end < 0) break;
                    paragraph.Inlines.Add(new LineBreak());
                    start = end + 1;
                }
            }
            return sizes;
        }

        /// <summary>The size of the text of each run. Raised and lowered text goes by the text it stands beside.</summary>
        private double[] SizesOf(IReadOnlyList<PinRichRun> runs, double usual)
        {
            var sizes = new double[runs.Count];
            PinRichRun? beside = runs.FirstOrDefault(IsBeside);
            for (int index = 0; index < sizes.Length; index++)
            {
                if (IsBeside(runs[index])) beside = runs[index];
                sizes[index] = (ShiftOf(runs[index].Style) == 0 ? runs[index] : beside)?.Size is { } size ? size * style.FontSize : usual;
            }
            return sizes;

            static bool IsBeside(PinRichRun run) => ShiftOf(run.Style) == 0 && !string.IsNullOrWhiteSpace(run.Text);
        }

        private Run Format(PinRichRun source, string text, double size)
        {
            var run = new Run(HangulText.Compose(text));
            PinRichTextStyle look = source.Style;
            if (source.Size is not null) run.FontSize = size;
            if ((look & PinRichTextStyle.Bold) != 0) run.FontWeight = FontWeights.Bold;
            if ((look & PinRichTextStyle.Italic) != 0) run.FontStyle = FontStyles.Italic;
            if ((look & PinRichTextStyle.Monospace) != 0) run.FontFamily = PinDocumentStyle.CodeFont;
            double shift = ShiftOf(look);
            if (shift != 0)
            {
                // WPF's own alignments go by the other text of the line, and move this out of a line that has no other.
                var effects = new TextEffectCollection { new TextEffect { PositionCount = int.MaxValue, Transform = new TranslateTransform(0, size * shift) } };
                effects.Freeze();
                run.TextEffects = effects;
                run.FontSize = size * RaisedSize;
            }
            if ((look & (PinRichTextStyle.Underline | PinRichTextStyle.Strikethrough)) != 0)
            {
                var lines = new TextDecorationCollection();
                if ((look & PinRichTextStyle.Underline) != 0) lines.Add(TextDecorations.Underline);
                if ((look & PinRichTextStyle.Strikethrough) != 0) lines.Add(TextDecorations.Strikethrough);
                // The effect moves only the letters.
                if (shift != 0)
                    lines = new(lines.Select(line => new TextDecoration(line.Location, null, shift / RaisedSize, TextDecorationUnit.FontRenderingEmSize, TextDecorationUnit.FontRecommended)));
                run.TextDecorations = lines;
            }
            if (source.Color is { } color) run.Foreground = Brush(color);
            else if (source.Link is not null) run.Foreground = style.Link;
            if (source.Background is { } background) run.Background = Brush(background);
            return run;
        }

        private const double RaisedSize = 0.75;

        /// <summary>How far below its place in the line a run is drawn, in sizes of the text beside it. Raised letters end level with the usual ones.</summary>
        private static double ShiftOf(PinRichTextStyle look) =>
            (look & PinRichTextStyle.Superscript) != 0 ? -0.24 : (look & PinRichTextStyle.Subscript) != 0 ? 0.12 : 0;

        /// <summary>
        /// Text in one other size keeps the proportions of the usual lines. Where larger text shares a
        /// paragraph with the usual one, each line is as tall as it needs.
        /// </summary>
        private static void SetLineHeight(Paragraph paragraph, IReadOnlyList<PinRichRun> runs, double[] sizes)
        {
            double usual = paragraph.FontSize, largest = 0, smallest = double.MaxValue;
            for (int index = 0; index < sizes.Length; index++)
            {
                if (string.IsNullOrWhiteSpace(runs[index].Text)) continue;
                largest = Math.Max(largest, sizes[index]);
                smallest = Math.Min(smallest, sizes[index]);
            }
            if (largest == 0 || largest == usual) return;
            if (largest < usual || smallest == largest) paragraph.LineHeight = Math.Max(1, Math.Round(paragraph.LineHeight * largest / usual));
            else paragraph.LineStackingStrategy = LineStackingStrategy.MaxHeight;
        }

        private Table Table(PinRichTable source)
        {
            var cells = source.PlacedCells().ToList();
            int columns = cells.Max(static cell => cell.Column + (cell.Cell.ColumnSpan ?? 1));
            Table table = style.Table(Math.Min(columns, PinRichDocument.MaxTableColumns));
            bool headed = cells.Any(static cell => cell.Cell.IsHeader);
            var numeric = new bool[columns];
            for (int column = 0; column < columns; column++)
                numeric[column] = NumberColumns.IsNumeric(cells.Where(cell => cell.Column == column && cell.Cell.ColumnSpan is null && !(headed && cell.Cell.IsHeader)).Select(static cell => TextOf(cell.Cell)), headingFirst: !headed);
            foreach (PinRichRow _ in source.Rows) table.RowGroups[0].Rows.Add(new TableRow());
            foreach ((PinRichCell cell, int row, int column) in cells)
            {
                Paragraph paragraph = style.Paragraph();
                double[] sizes = AddRuns(paragraph, cell.Runs);
                SetLineHeight(paragraph, cell.Runs, sizes);
                TextAlignment alignment = cell.Alignment is { } named ? AlignmentOf(named) : numeric[column] ? TextAlignment.Right : TextAlignment.Left;
                TableCell shown = style.Cell(paragraph, cell.IsHeader, alignment, firstColumn: column == 0, firstRow: row == 0);
                if (cell.Background is { } background) shown.Background = Brush(background);
                if (cell.ColumnSpan is { } wide) shown.ColumnSpan = Math.Min(wide, table.Columns.Count - column);
                if (cell.RowSpan is { } tall) shown.RowSpan = Math.Min(tall, source.Rows.Count - row);
                table.RowGroups[0].Rows[row].Cells.Add(shown);
            }
            return table;
        }

        private static string TextOf(PinRichCell cell) => cell.Runs.Count == 1 ? cell.Runs[0].Text : string.Concat(cell.Runs.Select(static run => run.Text));

        private static TextAlignment AlignmentOf(PinRichAlignment alignment) => alignment switch
        {
            PinRichAlignment.Center => TextAlignment.Center,
            PinRichAlignment.Right => TextAlignment.Right,
            _ => TextAlignment.Left,
        };

        private Brush Brush(string color)
        {
            if (!_brushes.TryGetValue(color, out Brush? brush))
                _brushes[color] = brush = PinRichDocument.TryColor(color) is { } value ? PinDocumentStyle.Frozen(value) : style.Foreground;
            return brush;
        }
    }
}
