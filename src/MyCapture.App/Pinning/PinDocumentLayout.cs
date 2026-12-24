using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using MyCapture.App.Themes;
using List = System.Windows.Documents.List;

namespace MyCapture.App.Pinning;

/// <summary>
/// Works out the page width, the table columns and the lines of a document pin from glyph advances, before
/// WPF lays the document out. The picture and the selectable view over it (F2) are fitted the same way,
/// so nothing moves when selection starts.
/// </summary>
/// <remarks>
/// WPF's text formatter breaks a line between any two Hangul syllables. A paragraph with Korean in it gets
/// its line breaks here instead, at the places <see cref="PlainTextLayout"/> breaks a plain text.
/// </remarks>
internal static class PinDocumentLayout
{
    internal const double MaxPageWidth = 640;
    internal const double SidePadding = 24;
    private const double MinPageWidth = 240;
    private const double MaxContentWidth = MaxPageWidth - (2 * SidePadding);
    // As wide as the lines of a plain text can be.
    private const double MaxTableWidth = PlainTextLayout.MaxLineWidth;
    // About as many as a picture of the reading width shows. A table further down makes no page wider.
    private const int ShownCharacters = 2_000;
    // Wider than 9,600 characters, where WPF ends a line on any page.
    private const double FontPageWidth = 200_000;
    // Below the picture nothing has to match, and a very long text must not hold the window.
    private const int MaxFittedCharacters = 65_536;

    /// <summary>
    /// The width that fits the document's longest line, up to the reading width. A table that would have its words and numbers
    /// broken there, or needs little more for rows of one line, gets a wider page.
    /// </summary>
    internal static double PageWidth(FlowDocument document)
    {
        double lines = 0, table = 0;
        int above = 0;
        Measure(document.Blocks, 0, ref lines, ref table, ref above);
        return Math.Max(MinPageWidth, Math.Ceiling(Math.Max(Math.Min(MaxContentWidth, Roomy(lines)), table) + (2 * SidePadding)));
    }

    /// <summary>
    /// The page width at which a text is shown largest in the frame of another one: a translation takes the place of its
    /// source, and the pin shows it smaller when it needs more room. A wider page has fewer lines, so it needs less of that.
    /// </summary>
    /// <param name="heightAt">The height of the text's picture at a page width.</param>
    internal static double WidthFor(Size frame, Func<double, double> heightAt)
    {
        double tooLarge = Math.Min(1, frame.Width / MinPageWidth), height = heightAt(frame.Width / tooLarge);
        if (height * tooLarge <= frame.Height) return frame.Width / tooLarge;
        double fits = frame.Height / height;
        for (int step = 0; step < 4; step++)
        {
            double scale = (fits + tooLarge) / 2;
            if (heightAt(frame.Width / scale) * scale <= frame.Height) fits = scale;
            else tooLarge = scale;
        }
        return Math.Ceiling(frame.Width / fits);
    }

    /// <summary>
    /// Gives the document's tables their columns and its Korean paragraphs their lines at <paramref name="pageWidth"/>, and
    /// its combining marks their fonts.
    /// </summary>
    internal static void Fit(FlowDocument document, double pageWidth)
    {
        int left = MaxFittedCharacters;
        Fit(document.Blocks, pageWidth - (2 * SidePadding), ref left);
        Run[] marked = Marked();
        if (marked.Length == 0) return;
        foreach (Run run in marked) SetApart(run, Keycaps.In(run.Text), Keycaps.Font);
        var widths = new Dictionary<(Typeface Font, string Text), double>();
        // The fonts of the app draw every mark in its place.
        foreach (Run run in Marked().Where(static run => run.FontFamily != ThemeFonts.Ui && run.FontFamily != Keycaps.Font))
            SetApart(run, LooseMarks(run, widths), ThemeFonts.Ui);
        ChooseFonts(document, Marked());

        Run[] Marked() => [.. Runs(document.Blocks).Where(static run => HasMarks(run.Text))];
    }

    private static IEnumerable<Run> Runs(IEnumerable<Block> blocks) => blocks.SelectMany(static block => block switch
    {
        Paragraph paragraph => Runs(paragraph.Inlines),
        Section section => Runs(section.Blocks),
        List list => list.ListItems.SelectMany(static item => Runs(item.Blocks)),
        Table table => table.RowGroups.SelectMany(static group => group.Rows).SelectMany(static row => row.Cells).SelectMany(static cell => Runs(cell.Blocks)),
        _ => [],
    });

    private static IEnumerable<Run> Runs(IEnumerable<Inline> inlines) => inlines.SelectMany(static inline => inline switch
    {
        Run run => [run],
        Span span => Runs(span.Inlines),
        _ => [],
    });

    private static bool HasMarks(string text)
    {
        for (int index = 0; index < text.Length; index++)
            if (IsMark(text, index)) return true;
        return false;
    }

    /// <summary>Whether a character belongs to the one before it, as an accent or the box of a key does.</summary>
    private static bool IsMark(string text, int index) => text[index] >= '\u0300'
        && (char.GetUnicodeCategory(text, index) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format
            // To WPF, these do as well.
            || text[index] is '\u05C6' or '\u06DE' or '\u06EE' or '\u06EF' or >= '\u0D54' and <= '\u0D56' or '\u0F0C' or '\u0F8C' or '\u103F');

    /// <summary>The marks that are on no letter of the run's own font, where the font steps back at them as Consolas does.</summary>
    /// <remarks>
    /// The text after such a mark covers the text before it. A line of little else is less than nothing wide, and WPF ends
    /// the process at that. In a narrow cell it even breaks a line before a mark, when the letter is of another font.
    /// </remarks>
    private static IEnumerable<(int Start, int Length)> LooseMarks(Run run, Dictionary<(Typeface Font, string Text), double> widths)
    {
        string text = run.Text;
        var font = new Typeface(run.FontFamily, run.FontStyle, run.FontWeight, run.FontStretch);
        TextAdvances own = TextAdvances.For(run.FontFamily, run.FontWeight, run.FontStyle);
        for (int index = 0, length; index < text.Length; index += length)
        {
            length = StringInfo.GetNextTextElementLength(text, index);
            int letter = 0;
            while (letter < length && !IsMark(text, index + letter)) letter++;
            if (letter == length) continue;
            string whole = text.Substring(index, length);
            if (whole.Skip(letter).Any(mark => StepsBack(" " + mark, 1)) && (letter == 0 || !whole.All(own.Has) || StepsBack(whole, letter)))
                yield return (index + letter, length - letter);
        }

        bool StepsBack(string whole, int letter) => Width(whole) < Width(whole[..letter]) - 0.2;

        // In ems, whatever the size of the text on the pin.
        double Width(string letters)
        {
            const double em = 100;
            if (!widths.TryGetValue((font, letters), out double width))
                widths[(font, letters)] = width = new FormattedText(letters, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, font, em, Brushes.Black, 1)
                    .WidthIncludingTrailingWhitespace / em;
            return width;
        }
    }

    /// <remarks>
    /// The first time WPF meets a letter, it looks for a font of each mark on it. From then on it takes the marks from the
    /// font of the letter, where they can have another width. It forms each line twice, to lay it out and to draw it, and
    /// ends the process when the second line has other characters than the first. So the first time is here, on a page that
    /// ends no line. The page is one of the document itself, which does not share what it learns about the fonts.
    /// </remarks>
    private static void ChooseFonts(FlowDocument document, Run[] marked)
    {
        var text = new Paragraph { LineHeight = 1, LineStackingStrategy = LineStackingStrategy.BlockLineHeight };
        foreach (Run run in marked)
        {
            text.Inlines.Add(new Run(run.Text)
            {
                FontFamily = run.FontFamily, FontStyle = run.FontStyle, FontWeight = run.FontWeight, FontStretch = run.FontStretch, Language = run.Language,
            });
            text.Inlines.Add(new LineBreak());
        }
        Block first = document.Blocks.FirstBlock;
        document.Blocks.InsertBefore(first, text);
        first.BreakPageBefore = true;
        DocumentPaginator paginator = ((IDocumentPaginatorSource)document).DocumentPaginator;
        // A line of its own for each of them, and room for those that take more.
        paginator.PageSize = new Size(FontPageWidth, marked.Length + 8_192);
        paginator.GetPage(0).Dispose();
        document.Blocks.Remove(text);
        first.ClearValue(Block.BreakPageBeforeProperty);
    }

    /// <summary>Gives the parts of the run a font of their own.</summary>
    private static void SetApart(Run run, IEnumerable<(int Start, int Length)> parts, FontFamily font)
    {
        // From the last one to the first, so that the others keep their places.
        foreach ((int start, int length) in parts.Reverse())
        {
            string text = run.Text;
            if (start + length < text.Length) run.SiblingInlines.InsertAfter(run, Copy(run, text[(start + length)..]));
            Run part = start == 0 ? run : Copy(run, string.Empty);
            if (part != run) run.SiblingInlines.InsertAfter(run, part);
            run.Text = text[..start];
            part.Text = text.Substring(start, length);
            part.FontFamily = font;
        }
    }

    private static Run Copy(Run run, string text)
    {
        var copy = new Run(text);
        LocalValueEnumerator values = run.GetLocalValueEnumerator();
        while (values.MoveNext())
            if (values.Current.Property != Run.TextProperty && !values.Current.Property.ReadOnly) copy.SetValue(values.Current.Property, values.Current.Value);
        return copy;
    }

    private static void Fit(BlockCollection blocks, double width, ref int left)
    {
        foreach (Block block in blocks.Cast<Block>().ToArray())
        {
            if (left <= 0) return;
            double inside = width - Sides(block);
            switch (block)
            {
                case Paragraph { Tag: not string } paragraph:
                    left -= KeepWordsWhole(paragraph, inside);
                    break;
                case Section section:
                    Fit(section.Blocks, inside, ref left);
                    break;
                case List list:
                    foreach (ListItem item in list.ListItems.Cast<ListItem>().ToArray()) Fit(item.Blocks, inside, ref left);
                    break;
                case Table table:
                    FitTable(table, inside, ref left);
                    break;
            }
        }
    }

    private static double Sides(Block block) => Sides(block.Margin) + Sides(block.Padding) + Sides(block.BorderThickness);

    private static double Sides(Thickness sides) =>
        (double.IsNaN(sides.Left) ? 0 : sides.Left) + (double.IsNaN(sides.Right) ? 0 : sides.Right);

    // The advances leave out kerning, so a line is given a little more room than they add up to.
    private static double Roomy(double width) => (width * 1.004) + 1;

    /// <summary>Finds the longest line, until one is longer than the reading width, and the widest table that needs a wider page.</summary>
    /// <param name="sides">What the blocks around these take from the width.</param>
    /// <param name="above">The characters before the block.</param>
    private static void Measure(BlockCollection blocks, double sides, ref double lines, ref double table, ref int above)
    {
        foreach (Block block in blocks)
        {
            bool full = lines > MaxContentWidth;
            if (full && above > ShownCharacters) return;
            double outside = sides + Sides(block);
            switch (block)
            {
                case Section section:
                    Measure(section.Blocks, outside, ref lines, ref table, ref above);
                    continue;
                case List list:
                    foreach (ListItem item in list.ListItems) Measure(item.Blocks, outside, ref lines, ref table, ref above);
                    continue;
                case Paragraph paragraph when !full:
                    lines = Math.Max(lines, new ParagraphText(paragraph).Width() + outside);
                    break;
                case BlockUIContainer { Child: Image image }:
                    lines = Math.Max(lines, image.Width + outside);
                    break;
                case Table cells:
                    Column[] columns = Columns(cells);
                    lines = Math.Max(lines, columns.Sum(static column => column.Natural) + outside);
                    if (above <= ShownCharacters) table = Math.Max(table, TableWidth(columns, outside));
                    break;
            }
            above += block.ContentStart.GetOffsetToPosition(block.ContentEnd);
        }
    }

    /// <summary>The width a table should have beyond the reading width, or 0 where that is enough.</summary>
    private static double TableWidth(Column[] columns, double outside)
    {
        double rows = columns.Sum(static column => column.Natural) + outside, words = columns.Sum(static column => column.Minimum) + outside;
        if (rows <= MaxContentWidth) return 0;
        // A long address is broken on the widest page too, and alone it is no reason for one.
        if (words > MaxTableWidth) return columns.Sum(static column => Math.Min(column.Minimum, 160)) + outside > MaxContentWidth ? MaxTableWidth : 0;
        // Up to a quarter more, for cells with fewer lines.
        double room = Math.Min(MaxTableWidth, Math.Max(words, MaxContentWidth) * 1.25);
        return rows <= room ? rows : words > MaxContentWidth ? room : 0;
    }

    /// <summary>The width of the marker that is the first run of a list item.</summary>
    internal static double MarkerWidth(Paragraph item) => new ParagraphText(item).MarkerWidth();

    /// <summary>Breaks the lines of a paragraph with Korean at its spaces; returns its length.</summary>
    private static int KeepWordsWhole(Paragraph paragraph, double width)
    {
        var text = new ParagraphText(paragraph);
        if (!text.Text.Any(PlainTextLayout.IsHangul) || Roomy(text.Width()) <= width) return text.Text.Length;
        var lines = new List<PlainTextLayout.Line>();
        PlainTextLayout.Break(lines, text.Text, 0, text.Text.Length, (width - 1) / 1.004, int.MaxValue, text);
        text.BreakLines(lines);
        return text.Text.Length;
    }

    /// <summary>
    /// The text of a selection as the document has it: without the line breaks that only end a line here,
    /// and with the spaces they hide.
    /// </summary>
    /// <remarks>
    /// WPF widens a range that ends in a table to whole cells or whole rows. The parts between the line breaks are
    /// therefore taken from one cell, or from what is between two tables.
    /// </remarks>
    internal static string TextOf(TextRange selection)
    {
        var text = new StringBuilder();
        TextPointer from = selection.Start, end = selection.End;
        if (from.Paragraph?.Parent is not TableCell cell || end.Paragraph?.Parent != cell)
        {
            foreach (Table table in Tables(((FlowDocument)from.DocumentStart.Parent).Blocks))
            {
                if (table.ElementEnd.CompareTo(from) <= 0) continue;
                if (table.ElementStart.CompareTo(end) >= 0) break;
                if (from.GetInsertionPosition(LogicalDirection.Forward).CompareTo(table.ElementStart) < 0)
                {
                    AddText(text, from, table.ElementStart);
                    text.AppendLine();
                }
                AddRows(text, table, selection);
                from = table.ElementEnd;
            }
        }
        if (from.CompareTo(end) < 0) AddText(text, from, end);
        return text.ToString();
    }

    private static IEnumerable<Table> Tables(BlockCollection blocks) => blocks.SelectMany(static block => block switch
    {
        Table table => [table],
        Section section => Tables(section.Blocks),
        List list => list.ListItems.SelectMany(static item => Tables(item.Blocks)),
        _ => [],
    });

    /// <summary>The selected cells, as a spreadsheet copies them. The end of the last row belongs to a selection that reaches it.</summary>
    private static void AddRows(StringBuilder text, Table table, TextRange selection)
    {
        foreach (TableRow row in table.RowGroups.SelectMany(static group => group.Rows))
        {
            TableCell[] selected = row.Cells.Where(cell => selection.Contains(cell.ContentEnd)).ToArray();
            for (int index = 0; index < selected.Length; index++)
            {
                if (index > 0) text.Append('\t');
                // From inside a cell to the end of its row, the selection stays as it is.
                TextPointer start = selected[index].ContentStart;
                AddText(text, start.CompareTo(selection.Start) < 0 ? selection.Start : start, selected[index].ContentEnd);
            }
            if (selected.Length > 0) text.AppendLine();
        }
        if (selection.End.Paragraph?.Parent is TableCell && selection.End.CompareTo(table.ElementEnd) < 0) text.Length -= Environment.NewLine.Length;
    }

    /// <remarks>
    /// WPF writes the marker of a list and a tab before the first word of each item. A list whose markers are in the text has
    /// none of its own, which leaves the tab.
    /// </remarks>
    private static void AddText(StringBuilder text, TextPointer from, TextPointer end)
    {
        bool isItem = from.Paragraph is { Parent: ListItem { Parent: List { MarkerStyle: TextMarkerStyle.None } } first } start
            && first.Blocks.FirstBlock == start && from.CompareTo(start.ContentStart.GetInsertionPosition(LogicalDirection.Forward)) <= 0;
        for (TextPointer? at = from; at is not null && at.CompareTo(end) < 0; at = at.GetNextContextPosition(LogicalDirection.Forward))
        {
            if (at.GetPointerContext(LogicalDirection.Forward) != TextPointerContext.ElementStart) continue;
            switch (at.GetAdjacentElement(LogicalDirection.Forward))
            {
                case LineBreak { Tag: string hidden } wrap:
                    AddPart(at);
                    text.Append(hidden);
                    from = wrap.ElementEnd;
                    break;
                case ListItem { Parent: List { MarkerStyle: TextMarkerStyle.None } } item:
                    // A range that ends where a list begins has the marker of its first item.
                    if (item.ContentStart.GetInsertionPosition(LogicalDirection.Forward).GetNextInsertionPosition(LogicalDirection.Backward) is { } before
                        && before.CompareTo(from) >= 0)
                    {
                        AddPart(before);
                        text.AppendLine();
                    }
                    (from, isItem) = (item.ContentStart, true);
                    break;
            }
        }
        AddPart(end);

        void AddPart(TextPointer to)
        {
            string part = new TextRange(from, to).Text;
            text.Append(isItem && part.StartsWith('\t') ? part.AsSpan(1) : part);
            isItem = false;
        }
    }

    private readonly record struct Column(double Natural, double Minimum);

    private static Column[] Columns(Table table)
    {
        var columns = new Column[table.Columns.Count];
        List<(int Start, int Span, Column Needs)> spanning = [];
        foreach ((TableCell cell, int start) in Cells(table))
        {
            double sides = Sides(cell.Padding) + Sides(cell.BorderThickness), natural = 0, minimum = 0;
            foreach (Paragraph paragraph in cell.Blocks.OfType<Paragraph>())
            {
                var text = new ParagraphText(paragraph);
                natural = Math.Max(natural, text.Width());
                minimum = Math.Max(minimum, text.LongestWord());
            }
            var needs = new Column(Math.Ceiling(Roomy(natural) + sides), Math.Ceiling(Roomy(minimum) + sides));
            if (cell.ColumnSpan > 1) spanning.Add((start, Math.Min(cell.ColumnSpan, columns.Length - start), needs));
            else columns[start] = new(Math.Max(columns[start].Natural, needs.Natural), Math.Max(columns[start].Minimum, needs.Minimum));
        }
        foreach ((int start, int span, Column needs) in spanning)
        {
            double natural = 0, minimum = 0;
            for (int column = start; column < start + span; column++) (natural, minimum) = (natural + columns[column].Natural, minimum + columns[column].Minimum);
            for (int column = start; column < start + span; column++)
                columns[column] = new(columns[column].Natural + (Math.Max(0, needs.Natural - natural) / span),
                    columns[column].Minimum + (Math.Max(0, needs.Minimum - minimum) / span));
        }
        return columns;
    }

    /// <summary>The table's cells with the column each one starts in, past the cells that reach down from the rows above.</summary>
    private static IEnumerable<(TableCell Cell, int Column)> Cells(Table table)
    {
        var covered = new int[table.Columns.Count];
        foreach (TableRowGroup group in table.RowGroups)
        foreach (TableRow row in group.Rows)
        {
            int column = 0;
            foreach (TableCell cell in row.Cells)
            {
                while (column < covered.Length && covered[column] > 0) covered[column++]--;
                if (column >= covered.Length) break;
                yield return (cell, column);
                for (int end = Math.Min(covered.Length, column + cell.ColumnSpan); column < end; column++) covered[column] = cell.RowSpan - 1;
            }
            for (; column < covered.Length; column++) if (covered[column] > 0) covered[column]--;
        }
    }

    private static void FitTable(Table table, double width, ref int left)
    {
        double[] widths = ShareWidth(Columns(table), width);
        for (int column = 0; column < widths.Length; column++) table.Columns[column].Width = new GridLength(widths[column]);
        foreach ((TableCell cell, int start) in Cells(table).ToArray())
        {
            double inside = -Sides(cell.Padding) - Sides(cell.BorderThickness);
            for (int column = start; column < Math.Min(widths.Length, start + cell.ColumnSpan); column++) inside += widths[column];
            Fit(cell.Blocks, inside, ref left);
        }
    }

    /// <summary>
    /// The column widths of a table <paramref name="width"/> wide at most. A column that is narrower than an
    /// even share keeps its text on one line; the others divide what is left by the length of their text.
    /// </summary>
    private static double[] ShareWidth(Column[] columns, double width)
    {
        double[] widths = columns.Select(static column => column.Natural).ToArray();
        if (widths.Sum() <= width) return widths;
        // The longest words do not fit beside each other: those that need more than an even share are broken, and one
        // very long address leaves the other columns theirs.
        if (columns.Sum(static column => column.Minimum) > width)
            return ShareWidth(columns.Select(column => new Column(column.Minimum, Math.Min(column.Minimum, Math.Floor(width / columns.Length)))).ToArray(), width);
        var open = Enumerable.Range(0, columns.Length).ToList();
        double left = width;
        // The narrow columns first, then the ones whose longest word needs more than their part.
        while (open.FindIndex(index => columns[index].Natural <= left / open.Count) is >= 0 and var narrow) Settle(narrow, columns[open[narrow]].Natural);
        double words = open.Sum(index => columns[index].Minimum);
        if (words > left)
        {
            // The longest words of the others need a part of what the narrow columns took.
            foreach (int index in open) widths[index] = columns[index].Minimum;
            int[] settled = Enumerable.Range(0, columns.Length).Except(open).ToArray();
            double[] shared = ShareWidth(settled.Select(index => columns[index]).ToArray(), width - words);
            for (int index = 0; index < settled.Length; index++) widths[settled[index]] = shared[index];
            return widths;
        }
        while (true)
        {
            double natural = open.Sum(index => columns[index].Natural);
            foreach (int index in open) widths[index] = Math.Floor(columns[index].Natural * left / natural);
            int cramped = open.FindIndex(index => widths[index] < columns[index].Minimum);
            if (cramped < 0) return widths;
            Settle(cramped, columns[open[cramped]].Minimum);
        }

        void Settle(int position, double value)
        {
            widths[open[position]] = value;
            left -= value;
            open.RemoveAt(position);
        }
    }

    /// <summary>The text of a paragraph, with the run and the font of each of its characters.</summary>
    private sealed class ParagraphText : ITextAdvances
    {
        private readonly record struct Piece(Run? Run, int Start, TextAdvances Font, double Size, bool EvenDigits);

        private readonly List<Piece> _pieces = [];
        private readonly double _tab;
        // The marker of a list item hangs before its text and takes nothing from the lines.
        private readonly int _hanging;
        private int _current;

        internal string Text { get; }

        internal ParagraphText(Paragraph paragraph)
        {
            // WPF's own tab stops.
            _tab = 4 * paragraph.FontSize;
            var text = new StringBuilder();
            Add(paragraph.Inlines, text);
            Text = text.ToString();
            if (paragraph.TextIndent < 0) _hanging = MarkerLength;
        }

        private int MarkerLength => _pieces[0].Run!.Text.Length;

        internal double MarkerWidth()
        {
            double width = 0;
            for (int index = 0; index < MarkerLength;)
            {
                width += At(Text, index, out int length);
                index += length;
            }
            return width;
        }

        private void Add(InlineCollection inlines, StringBuilder text)
        {
            foreach (Inline inline in inlines)
            {
                switch (inline)
                {
                    case Run run:
                        _pieces.Add(new Piece(run, text.Length, TextAdvances.For(run.FontFamily, run.FontWeight, run.FontStyle), run.FontSize,
                            Typography.GetNumeralAlignment(run) == FontNumeralAlignment.Tabular));
                        text.Append(run.Text);
                        break;
                    case Span span:
                        Add(span.Inlines, text);
                        break;
                    case LineBreak:
                        _pieces.Add(new Piece(null, text.Length, TextAdvances.Prose, 0, false));
                        text.Append('\n');
                        break;
                }
            }
        }

        private int PieceAt(int index)
        {
            while (_pieces[_current].Start > index) _current--;
            while (_current + 1 < _pieces.Count && _pieces[_current + 1].Start <= index) _current++;
            return _current;
        }

        public double At(string text, int index, out int length)
        {
            Piece piece = _pieces[PieceAt(index)];
            if (index < _hanging)
            {
                length = 1;
                return 0;
            }
            if (piece.EvenDigits && char.IsAsciiDigit(text[index]) && Keycaps.LengthAt(text, index) == 0)
            {
                length = 1;
                return piece.Font.WidestDigit * piece.Size;
            }
            return piece.Font.At(text, index, out length) * piece.Size;
        }

        /// <summary>The width of the longest line, without any wrapping.</summary>
        internal double Width() => Widest(words: false);

        /// <summary>The width of the longest part that has no place to break.</summary>
        internal double LongestWord() => Widest(words: true);

        private double Widest(bool words)
        {
            double widest = 0, line = 0;
            for (int index = 0; index < Text.Length;)
            {
                char character = Text[index];
                if (ClipboardTextRenderer.LineBreaks.Contains(character) || (words && index > 0 && PlainTextLayout.CanBreak(Text, index))) line = 0;
                double advance = At(Text, index, out int length);
                if (character == '\t') line = (Math.Floor(line / _tab) + 1) * _tab;
                else if (!ClipboardTextRenderer.LineBreaks.Contains(character)) line += advance;
                if (!words || !PlainTextLayout.IsSpace(character)) widest = Math.Max(widest, line);
                index += length;
            }
            return widest;
        }

        /// <summary>Ends each of <paramref name="lines"/> where the text does not do so itself.</summary>
        internal void BreakLines(List<PlainTextLayout.Line> lines)
        {
            // From the last line to the first, so the pieces keep their places. A run gets its text once, after all of its
            // lines: that takes longer the longer the text is.
            Run? broken = null;
            string value = string.Empty;
            int length = 0;
            for (int line = lines.Count - 2; line >= 0; line--)
            {
                (int end, int next) = (lines[line].End, lines[line].Next);
                string hidden = Text[end..next];
                if (hidden.AsSpan().IndexOfAny(ClipboardTextRenderer.LineBreaks) >= 0) continue;
                int first = PieceAt(Math.Max(0, end - 1));
                if (_pieces[first].Run is not { } run) continue;
                if (run != broken)
                {
                    if (broken is not null) broken.Text = value[..length];
                    (broken, value, length) = (run, run.Text, run.Text.Length);
                }
                // The spaces between the lines may continue in the runs after this one.
                for (int index = first + 1; index < _pieces.Count && _pieces[index].Start < next; index++)
                    if (_pieces[index].Run is { } other) other.Text = other.Text[Math.Min(other.Text.Length, next - _pieces[index].Start)..];
                int rest = Math.Min(length, next - _pieces[first].Start);
                var wrap = new LineBreak { Tag = hidden };
                run.SiblingInlines.InsertAfter(run, wrap);
                if (rest < length) run.SiblingInlines.InsertAfter(wrap, Copy(run, value[rest..length]));
                length = end - _pieces[first].Start;
            }
            if (broken is not null) broken.Text = value[..length];
        }
    }
}
