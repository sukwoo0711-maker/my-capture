using MyCapture.Core.Themes;

namespace MyCapture.Core.Pin;

public sealed partial class PinHtmlReader
{
    private const double ReadableContrast = 3;
    private static readonly ThemeColor White = ThemeColor.Rgb(255, 255, 255);
    private static readonly ThemeColor Black = ThemeColor.Rgb(0, 0, 0);

    /// <summary>
    /// The colours, size and font most of the text has. A copy states them on every element, so
    /// only what differs from them is a look of its own.
    /// </summary>
    /// <param name="HasPaper">The source states the colour behind the text.</param>
    /// <param name="Below">What a translucent colour lies on when no block around it has a colour.</param>
    private readonly record struct Page(ThemeColor Background, bool HasPaper, ThemeColor Below, ThemeColor Foreground, double Size, string? Family)
    {
        internal double PinSize => Math.Round(Math.Clamp(Size, PinRichDocument.MinFontSizeDip, PinRichDocument.MaxFontSizeDip), 2);
    }

    private PinRichDocument? CreateDocument(string plainText, Func<string, bool> isFontInstalled)
    {
        TrimBlank(_root);
        // A pin's own text has been checked already, and its table cells hold their markers as text.
        if (_root.Count == 0 || _pin is null && !KeepPlainTextOnly(plainText)) return null;
        TrimBlank(_root);
        if (_root.Count == 0) return null;
        Page page = ReadPage(families => ChooseFamily(families, isFontInstalled), ofCode: false);
        var document = new PinRichDocument(CreateBlocks(_root, page))
        {
            Background = Hex(page.Background),
            Foreground = Hex(page.Foreground),
            FontSizeDip = page.PinSize,
            FontFamily = page.Family,
        };
        return _pin is null || document.MatchesOriginalText(plainText) ? document : null;
    }

    /// <summary>Checks the text against the plain text and removes the optional parts the plain text does not have.</summary>
    private bool KeepPlainTextOnly(string plainText)
    {
        var pieces = new List<PinRichText.Piece>();
        var runs = new List<SourceRun?>();
        void Add(PinRichText.PieceKind kind, SourceRun? run = null)
        {
            pieces.Add(new(kind, run?.Text ?? string.Empty));
            runs.Add(run);
        }
        void AddBlocks(List<SourceBlock> blocks)
        {
            foreach (SourceBlock block in blocks)
            {
                if (block.IsBlank) continue;
                if (block.Kind == PinRichBlockKind.Rule) { Add(PinRichText.PieceKind.Rule); continue; }
                if (block.Table is not null)
                {
                    foreach (List<SourceCell> row in block.Table.Rows)
                        foreach (SourceCell cell in row) AddBlocks(cell.Blocks);
                    continue;
                }
                Add(block.Marker == PinRichMarker.None ? PinRichText.PieceKind.Block : PinRichText.PieceKind.Item);
                foreach (SourceRun run in block.Runs)
                    Add(run.Look.IsOptional ? PinRichText.PieceKind.Optional : PinRichText.PieceKind.Text, run);
            }
        }
        AddBlocks(_root);
        var dropped = new HashSet<int>();
        var starts = new int[pieces.Count];
        if (!PinRichText.Align(plainText, pieces, dropped, starts)) return false;
        for (int index = 0; index < runs.Count; index++) if (runs[index] is { } run) run.Start = starts[index];
        if (dropped.Count > 0)
        {
            foreach (int index in dropped) runs[index]!.IsDropped = true;
            RemoveDropped(_root);
        }
        SeparateParts(_root, plainText);
        return true;
    }

    /// <summary>
    /// Keeps apart what the page laid out side by side, such as two labels, or one above the other, such as the lines of
    /// code. Only its style says so, and the plain text.
    /// </summary>
    private static void SeparateParts(List<SourceBlock> blocks, string plainText)
    {
        foreach (SourceBlock block in blocks)
        {
            if (block.Table is not null)
                foreach (List<SourceCell> row in block.Table.Rows)
                    foreach (SourceCell cell in row) SeparateParts(cell.Blocks, plainText);
            // The white space the markup has before the text to come. The first text needs none.
            bool hasSpace = true, hasBreak = true;
            foreach (SourceRun run in block.Runs)
            {
                ReadOnlySpan<char> text = run.Text;
                int start = CountIgnored(text), end = text.Length;
                hasSpace |= HasSpace(text[..start]);
                hasBreak |= text[..start].Contains('\n');
                if (start == end) continue;
                if (run.Start >= 0)
                {
                    ReadOnlySpan<char> between = plainText.AsSpan(run.Start);
                    between = between[..CountIgnored(between)];
                    if (block.Kind == PinRichBlockKind.Code && !hasBreak && between.ContainsAny('\r', '\n')) run.Separator = '\n';
                    else if (!hasSpace && HasSpace(between)) run.Separator = ' ';
                }
                while (PinRichText.IsIgnored(text[end - 1])) end--;
                hasSpace = HasSpace(text[end..]);
                hasBreak = text[end..].Contains('\n');
            }
        }

        static int CountIgnored(ReadOnlySpan<char> text)
        {
            int count = 0;
            while (count < text.Length && PinRichText.IsIgnored(text[count])) count++;
            return count;
        }

        static bool HasSpace(ReadOnlySpan<char> text)
        {
            foreach (char character in text) if (char.IsWhiteSpace(character)) return true;
            return false;
        }
    }

    private static void RemoveDropped(List<SourceBlock> blocks)
    {
        foreach (SourceBlock block in blocks)
        {
            if (block.Runs.RemoveAll(static run => run.IsDropped) > 0)
                block.IsBlank = block.Runs.TrueForAll(static run => string.IsNullOrWhiteSpace(run.Text));
            if (block.Table is null) continue;
            foreach (List<SourceCell> row in block.Table.Rows)
                foreach (SourceCell cell in row) RemoveDropped(cell.Blocks);
        }
        // A picture alone on its line leaves no empty line behind.
        blocks.RemoveAll(static block => block is { IsBlank: true, Runs.Count: 0 });
    }

    private Page ReadPage(Func<string?, string?> chooseFamily, bool ofCode)
    {
        var backgrounds = new Dictionary<ThemeColor, int>();
        var colors = new Dictionary<ThemeColor, int>();
        var sizes = new Dictionary<double, int>();
        var families = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        ThemeColor none = default;
        void Count(List<SourceBlock> blocks, bool bodyOnly)
        {
            foreach (SourceBlock block in blocks)
            {
                if (block.Table is not null)
                    foreach (List<SourceCell> row in block.Table.Rows)
                        foreach (SourceCell cell in row) Count(cell.Blocks, bodyOnly);
                if (bodyOnly && block.Kind != PinRichBlockKind.Paragraph) continue;
                foreach (SourceRun run in block.Runs)
                {
                    int length = CountShown(run.Text);
                    if (length == 0) continue;
                    RunLook look = run.Look;
                    if (!look.IsMarked) Add(backgrounds, look.Highlight ?? block.Paper ?? none, length);
                    if (look.Link is null && !look.IsMarked) Add(colors, look.Color ?? none, length);
                    if (block.Kind != PinRichBlockKind.Paragraph && !ofCode) continue;
                    if ((look.Text & (PinRichTextStyle.Superscript | PinRichTextStyle.Subscript)) == 0) Add(sizes, Math.Round(look.Size, 2), length);
                    if (ofCode || (look.Text & PinRichTextStyle.Monospace) == 0) Add(families, look.Family ?? string.Empty, length);
                }
            }
        }
        if (!ofCode) Count(_root, bodyOnly: true);
        if (backgrounds.Count == 0) Count(_root, bodyOnly: false);

        HtmlLook pin = _pin ?? default;
        ThemeColor paper = _pin is null ? Most(backgrounds, none) : pin.Paper ?? none;
        // Lines that were added or removed stand on colours of their own; the code around them, on that of the whole.
        if (ofCode && backgrounds.GetValueOrDefault(paper) < backgrounds.Values.Sum() * 0.9 && CommonPaper() is { } common) paper = common;
        ThemeColor ink = _pin is null ? Most(colors, none) : pin.Color ?? none;
        double size = _pin is null ? Most(sizes, PinRichDocument.DefaultFontSizeDip) : pin.Size;
        string? family = _pin is null ? Most(families, string.Empty) : pin.Family;
        if (ink is { A: > 0 and < 255 }) ink = ThemeContrast.Composite(ink, paper.A == 0 ? White : ThemeContrast.Composite(paper, White));
        // No colour behind the text, or no more than a tint of what is below it: light text was on a dark page.
        ThemeColor dark = Named(PinRichDocument.DarkBackground);
        bool wasOnDark = ofCode ? CountUnreadable(colors, White) > CountUnreadable(colors, dark)
            : ink.A > 0 && ThemeContrast.Ratio(ink, White) < ReadableContrast && ThemeContrast.RelativeLuminance(ink) > 0.4;
        ThemeColor below = paper.A < 255 && wasOnDark ? dark : White;
        ThemeColor background = paper.A == 0 ? below : ThemeContrast.Composite(paper, below);
        ThemeColor usual = ThemeContrast.Ratio(White, background) > ThemeContrast.Ratio(Black, background)
            ? Named(PinRichDocument.DarkForeground) : Named(PinRichDocument.LightForeground);
        ThemeColor foreground = ink.A > 0 && ThemeContrast.Ratio(ink, background) >= LeastContrast(paper.A > 0, PinRichBlockKind.Paragraph) ? ink : usual;
        // The tint that is on all of the page is part of its colour, not a second layer.
        return new Page(background, paper.A > 0, paper.A is > 0 and < 255 ? below : background, foreground, size, chooseFamily(family));
    }

    private static int CountUnreadable(Dictionary<ThemeColor, int> colors, ThemeColor paper) =>
        colors.Sum(color => color.Key.A > 0 && ThemeContrast.Ratio(Opaque(color.Key, paper), paper) < ReadableContrast ? color.Value : 0);

    private static void Add<T>(Dictionary<T, int> counts, T key, int length) where T : notnull =>
        counts[key] = counts.GetValueOrDefault(key) + length;

    private static T Most<T>(Dictionary<T, int> counts, T none) where T : notnull
    {
        T best = none;
        int most = 0;
        foreach ((T key, int count) in counts)
            if (count > most) (best, most) = (key, count);
        return best;
    }

    /// <summary>The first font of the source's list that this PC has, or null for the pin's own.</summary>
    private static string? ChooseFamily(string? families, Func<string, bool> isFontInstalled)
    {
        if (string.IsNullOrWhiteSpace(families)) return null;
        bool hadWebFont = false;
        foreach (string entry in families.Split(','))
        {
            string name = entry.Trim().Trim('"', '\'').Trim();
            // The names a browser on Windows does not know come first in many lists.
            if (name.Length == 0 || name is "-apple-system" or "ui-sans-serif" or "ui-serif" or "ui-rounded"
                || IsNamed(name, "BlinkMacSystemFont", "SF Pro", "San Francisco", "Helvetica", "Apple SD", "AppleSD", "Lucida Grande")) continue;
            // "Whatever the system reads best" is what the pin's own font is for.
            if (name.Equals("system-ui", StringComparison.OrdinalIgnoreCase) || name.Equals("sans-serif", StringComparison.OrdinalIgnoreCase)
                || name.Equals("serif", StringComparison.OrdinalIgnoreCase) || IsNamed(name, "Pretendard")) return null;
            // Drawn for bitmaps at small sizes, these are thin and uneven as outlines.
            if (IsNamed(name, "Gulim", "Dotum", "굴림", "돋움")) continue;
            if (!PinCodeDocument.IsFontFamilyList(name) || !isFontInstalled(name)) { hadWebFont = true; continue; }
            // Named after a font that came with the page, these only stood in for it, and look less like it than the pin's own.
            return hadWebFont && IsNamed(name, "Arial", "Verdana", "Tahoma", "Times New Roman") ? null : name;
        }
        return null;
    }

    private static bool IsNamed(string family, params ReadOnlySpan<string> names)
    {
        foreach (string name in names)
            if (family.StartsWith(name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static List<PinRichBlock> CreateBlocks(List<SourceBlock> sources, Page page)
    {
        var blocks = new List<PinRichBlock>();
        var runs = new RunWriter();
        SourceBlock? open = null;
        int blank = 0;
        bool gap = false;
        void Finish()
        {
            if (open is null) return;
            blocks.Add(CreateBlock(open, runs.Take(), page));
            open = null;
        }
        foreach (SourceBlock source in sources)
        {
            if (source.IsBlank && !(open?.Code > 0 && source.Code == open.Code))
            {
                blank++;
                gap |= source.HasGap;
                continue;
            }
            if (source.Table is not null || source.Kind == PinRichBlockKind.Rule)
            {
                Finish();
                blocks.Add(source.Table is null ? CreateBlock(source, [], page) : CreateTable(source, page));
                (blank, gap) = (0, false);
                continue;
            }
            // Lines without space between them, as a messenger or Word writes them, are one paragraph.
            if (open is not null && Continues(open, source, gap, page))
            {
                runs.AddBreak();
                if (blank > 0) runs.AddBreak();
            }
            else
            {
                Finish();
                open = source;
            }
            (blank, gap) = (0, false);
            AddRuns(runs, source, page);
        }
        Finish();
        return blocks;
    }

    private static bool Continues(SourceBlock open, SourceBlock next, bool gap, Page page) => open.Kind == next.Kind
        && (open.Kind == PinRichBlockKind.Code
            ? open.Code == next.Code
            : open.Kind == PinRichBlockKind.Paragraph && !gap && !next.HasGap && next.Marker == PinRichMarker.None
                && open.Quote == next.Quote && open.Indent == next.Indent
                && (open.Alignment ?? PinRichAlignment.Left) == (next.Alignment ?? PinRichAlignment.Left)
                && PaperOf(open.Paper, page) == PaperOf(next.Paper, page));

    private static PinRichBlock CreateBlock(SourceBlock source, PinRichRun[] runs, Page page) => new(source.Kind, runs)
    {
        Level = source.Level,
        Quote = source.Quote,
        Indent = source.Indent,
        Marker = source.Marker,
        Number = source.Number,
        Label = source.Label,
        Alignment = source.Kind == PinRichBlockKind.Code ? PinRichAlignment.Left : source.Alignment ?? PinRichAlignment.Left,
        Background = source.Kind == PinRichBlockKind.Rule ? null : Differing(PaperOf(source.Paper, page), page.Background),
    };

    private static PinRichBlock CreateTable(SourceBlock source, Page page)
    {
        var rows = new List<PinRichRow>();
        var runs = new RunWriter();
        // A copy lacks the cells that cannot be selected, such as line numbers: what is left alone in a row was not below the
        // first heading.
        bool hasTallCells = source.Table!.Rows.Exists(static row => row.Exists(static cell => cell.RowSpan > 1));
        int columns = hasTallCells ? 1 : source.Table.Rows.Select(static row => row.Sum(static cell => cell.ColumnSpan)).DefaultIfEmpty().Max();
        foreach (List<SourceCell> row in source.Table.Rows)
        {
            var cells = new List<PinRichCell>();
            foreach (SourceCell cell in row)
            {
                int span = row.Count == 1 ? Math.Max(columns, cell.ColumnSpan) : cell.ColumnSpan;
                bool first = true;
                foreach (SourceBlock line in cell.Blocks)
                {
                    if (!first) runs.AddBreak();
                    first = false;
                    if (line.IsBlank) continue;
                    if (MarkerText(line) is { } marker) runs.Add(marker, new PinRichRun(string.Empty));
                    AddRuns(runs, line, page, cell);
                }
                cells.Add(new PinRichCell(runs.Take())
                {
                    IsHeader = cell.IsHeader,
                    Alignment = cell.Alignment,
                    Background = Differing(PaperOf(cell.Paper, page), page.Background),
                    ColumnSpan = span > 1 ? span : null,
                    RowSpan = cell.RowSpan > 1 ? cell.RowSpan : null,
                });
            }
            rows.Add(new PinRichRow(cells));
        }
        return new PinRichBlock(PinRichBlockKind.Table, []) { Quote = source.Quote, Indent = source.Indent, Marker = source.Marker, Number = source.Number, Label = source.Label, Table = new PinRichTable(rows) };
    }

    /// <summary>A table cell holds lines, so a list in it keeps its markers as text.</summary>
    private static string? MarkerText(SourceBlock line) => line.Marker switch
    {
        PinRichMarker.None => null,
        PinRichMarker.Checked => PinRichText.CheckedBox,
        PinRichMarker.Unchecked => PinRichText.UncheckedBox,
        PinRichMarker.Bullet or PinRichMarker.Label => PinRichText.CellBullet,
        _ => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{line.Number}. "),
    };

    private static void AddRuns(RunWriter runs, SourceBlock source, Page page, SourceCell? cell = null)
    {
        ThemeColor paper = PaperOf(source.Paper, page);
        foreach (SourceRun run in source.Runs)
        {
            PinRichRun look = CreateLook(run.Look, source, paper, page, cell);
            // What stands in for a photo or an icon reads as its caption, not as words of the text around it.
            if (run.Look.IsPicture && run.Text.Any(char.IsLetterOrDigit))
                look = look with { Color = Hex(Between(page.Foreground, paper)), Size = CaptionSize, Style = look.Style & ~PinRichTextStyle.Underline };
            if (run.Separator is { } separator) runs.AddSeparator(separator);
            runs.Add(run.Text, look);
        }
    }

    private const double CaptionSize = 0.85;

    private static ThemeColor Between(ThemeColor ink, ThemeColor paper) => ThemeContrast.Composite(ink with { A = 160 }, paper);

    private static PinRichRun CreateLook(RunLook look, SourceBlock source, ThemeColor paper, Page page, SourceCell? cell)
    {
        // A browser writes the page's own colour on a copied span; behind the text it shows nothing new.
        ThemeColor? highlight = look.Highlight is not null && Behind(look, source.Paper, page) is var opaque && opaque != paper ? opaque : null;
        if (highlight is null && look.IsCode && source.Kind != PinRichBlockKind.Code) highlight = CodeTint(paper);
        ThemeColor behind = highlight ?? paper;
        ThemeColor? color = look.Color is { } own ? Opaque(own, behind) : null;
        if (color is { } unseen && ThemeContrast.Ratio(unseen, behind) < LeastContrast((look.Highlight ?? source.Paper) is not null, source.Kind)) color = null;
        ThemeColor usualColor = look.Link is null ? page.Foreground : LinkColor(page.Background);
        if (color is null)
        {
            // The page's own colour was chosen for the page's paper only.
            if ((look.Link is not null || behind != page.Background) && ThemeContrast.Ratio(usualColor, behind) < ReadableContrast)
                color = ThemeContrast.Ratio(White, behind) >= ReadableContrast ? White : Black;
        }
        else if (look.Link is null && color == usualColor && (behind == page.Background || ThemeContrast.Ratio(usualColor, behind) >= ReadableContrast)) color = null;

        PinRichTextStyle style = look.Text;
        // The pin draws headings and header cells in its own weight, and its own sizes for these.
        bool titled = cell?.IsHeader == true || source.Kind == PinRichBlockKind.Heading;
        if (titled) style &= ~PinRichTextStyle.Bold;
        // A block of code has the font by itself; code in a table cell is text of the cell.
        if (source.Kind == PinRichBlockKind.Code && cell is null) style &= ~PinRichTextStyle.Monospace;
        double ratio = look.Size / page.Size;
        bool usual = source.Kind == PinRichBlockKind.Heading || Math.Abs(ratio - 1) < 0.07
            || (style & (PinRichTextStyle.Superscript | PinRichTextStyle.Subscript)) != 0;
        return new PinRichRun(string.Empty)
        {
            Style = style,
            Color = color is { } shown ? Hex(shown) : null,
            Background = highlight is { } fill ? Hex(fill) : null,
            Link = look.Link,
            Size = usual ? null : Math.Round(Math.Clamp(ratio, PinRichDocument.MinRunSize, PinRichDocument.MaxRunSize), 2),
        };
    }

    /// <summary>
    /// The contrast a colour of the source needs to stay. On a paper the source states it looked just like this, however
    /// pale. Without one the text may have stood on a dark picture or gradient, as the light words of a code theme do.
    /// </summary>
    private static double LeastContrast(bool hasPaper, PinRichBlockKind kind) => hasPaper ? 1.5 : kind == PinRichBlockKind.Code ? ReadableContrast : 2;

    /// <summary>
    /// The colour a pin gives to a link without a colour of its own. On white it is SteelBlue's hue and saturation at the
    /// lightness that keeps it at WCAG AA there (5.3:1) and on the shade of a table header (4.9:1); SteelBlue gave 4.1:1 and 3.8:1.
    /// </summary>
    public static ThemeColor LinkColor(ThemeColor paper) =>
        ThemeContrast.RelativeLuminance(paper) < 0.18 ? ThemeColor.Rgb(0x8A, 0xB4, 0xD8) : ThemeColor.Rgb(0x3C, 0x6F, 0x9A);

    /// <summary>The shade a pin draws behind code on <paramref name="paper"/>.</summary>
    public static ThemeColor CodeTint(ThemeColor paper) => ThemeContrast.Composite(
        ThemeContrast.RelativeLuminance(paper) < 0.18 ? ThemeColor.Argb(30, 255, 255, 255) : ThemeColor.Argb(10, 0, 0, 0), paper);

    private static ThemeColor PaperOf(ThemeColor? paper, Page page) => paper is { } own ? Opaque(own, page.Below) : page.Background;

    /// <summary>The colour right behind the text, on the paper of its block.</summary>
    private static ThemeColor Behind(in RunLook look, ThemeColor? paper, Page page) =>
        look.Highlight is { } highlight ? Opaque(highlight, paper is null ? page.Below : PaperOf(paper, page)) : PaperOf(paper, page);

    private static ThemeColor Opaque(ThemeColor color, ThemeColor behind) =>
        color.A == 255 ? color : color.A == 0 ? behind : ThemeContrast.Composite(color, behind);

    private static string? Differing(ThemeColor color, ThemeColor usual) => color == usual ? null : Hex(color);

    private static ThemeColor Named(string color) => PinRichDocument.TryColor(color)!.Value;

    private static string Hex(ThemeColor color) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"#{color.R:X2}{color.G:X2}{color.B:X2}");

    private static int CountShown(string text)
    {
        int count = 0;
        foreach (char c in text) if (!PinRichText.IsIgnored(c)) count++;
        return count;
    }

    /// <summary>Joins neighbouring text of one look, so a source that styles every word stays a few runs.</summary>
    private sealed class RunWriter
    {
        private readonly List<PinRichRun> _runs = [];
        private readonly System.Text.StringBuilder _text = new();
        private PinRichRun? _look;

        internal void Add(string text, PinRichRun look)
        {
            if (text.Length == 0) return;
            if (_look is not null && _look != look)
            {
                // White space shows no colour or weight, so it stays with the text before it.
                if (string.IsNullOrWhiteSpace(text) && CarriesSpace(_look) && CarriesSpace(look)) { _text.Append(text); return; }
                Flush();
            }
            _look = look;
            _text.Append(text);
        }

        internal void AddBreak()
        {
            _look ??= new PinRichRun(string.Empty);
            _text.Append('\n');
        }

        /// <summary>Adds what keeps two parts of a line apart, in the look of neither when it would show.</summary>
        internal void AddSeparator(char separator)
        {
            if (_look is not null && !CarriesSpace(_look))
            {
                Flush();
                _look = new PinRichRun(string.Empty);
            }
            _look ??= new PinRichRun(string.Empty);
            _text.Append(separator);
        }

        internal PinRichRun[] Take()
        {
            Flush();
            PinRichRun[] runs = _runs.ToArray();
            _runs.Clear();
            return runs;
        }

        private static bool CarriesSpace(PinRichRun look) => look.Background is null && look.Size is null
            && (look.Style & ~(PinRichTextStyle.Bold | PinRichTextStyle.Italic)) == 0 && look.Link is null;

        private void Flush()
        {
            if (_look is not null && _text.Length > 0) _runs.Add(_look with { Text = _text.ToString() });
            _text.Clear();
            _look = null;
        }
    }
}
