using System.Numerics;

namespace MyCapture.Core.Pin;

/// <summary>What to show in place of a part of a pin's plain text.</summary>
public readonly record struct PinTextReplacement(int Start, int Length, string Text);

/// <summary>
/// Where the paragraphs, list items and cells of formatted text are in the plain text of the same copy, so a translation
/// of that text can take their place in their look.
/// </summary>
public sealed class PinRichTextMap
{
    /// <summary>
    /// The text [Start, End) of one paragraph, heading, list item or cell, or of its lines up to one with another look.
    /// </summary>
    /// <param name="Lead">The end of a label or a sentence the text begins with in a look of its own (a bold "Note:"), or Start without one.</param>
    public readonly record struct Part(int Start, int Lead, int End, bool IsCode, bool IsCell);

    private const int MaxLabelLength = 60;

    private readonly PinRichDocument _document;
    // The characters of each paragraph or cell, in reading order, with their places in the plain text.
    private readonly List<int[]> _places = [];
    private readonly List<Part> _parts = [];

    private PinRichTextMap(PinRichDocument document) => _document = document;

    public IReadOnlyList<Part> Parts => _parts;

    /// <summary>The map, or null when <paramref name="originalText"/> is not the document's text.</summary>
    public static PinRichTextMap? Of(PinRichDocument document, string originalText)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(originalText);
        List<PinRichText.Piece> pieces = PinRichText.PiecesOf(document);
        var starts = new int[pieces.Count];
        if (!PinRichText.Align(originalText, pieces, dropped: null, starts)) return null;
        var map = new PinRichTextMap(document);
        int piece = 0;
        foreach (PinRichBlock block in document.Blocks)
        {
            if (block.Kind == PinRichBlockKind.Rule) piece++;
            else if (block.Table is null) Add(block.Runs, block.Kind == PinRichBlockKind.Code, isCell: false);
            else foreach (PinRichRow row in block.Table.Rows) foreach (PinRichCell cell in row.Cells) Add(cell.Runs, isCode: false, isCell: true);
        }
        return map;

        void Add(IReadOnlyList<PinRichRun> runs, bool isCode, bool isCell)
        {
            var places = new List<int>();
            // A marker in a cell is not of its text, even where the plain text has it.
            for (piece++; piece < pieces.Count && pieces[piece].Kind >= PinRichText.PieceKind.CellItem; piece++)
                PinRichText.AddPlaces(places, originalText, pieces[piece].Kind == PinRichText.PieceKind.CellItem ? -1 : starts[piece], pieces[piece].Text);
            map._places.Add([.. places]);
            int from = 0;
            foreach (int end in isCode ? [places.Count] : LookChanges(runs).Append(places.Count))
            {
                int first = places.FindIndex(from, end - from, IsRead);
                if (first >= 0)
                {
                    int last = places.FindLastIndex(end - 1, end - from, IsRead);
                    List<PinRichRun> part = Slice(runs, first, last + 1);
                    int lead = IsLabelled(part) ? places[places.FindLastIndex(first + part[0].Text.Length - 1, IsRead)] + 1 : places[first];
                    bool isFixed = part.All(static run => run.Style.HasFlag(PinRichTextStyle.Monospace) || string.IsNullOrWhiteSpace(run.Text));
                    map._parts.Add(new(places[first], lead, places[last] + 1, isCode || isFixed, isCell));
                }
                from = end;
            }
        }
    }

    private static bool IsRead(int place) => place >= 0;

    /// <summary>The line breaks between two looks: a title over its text, or the next "Name: value".</summary>
    private static IEnumerable<int> LookChanges(IReadOnlyList<PinRichRun> runs)
    {
        PinRichRun? before = null;
        int position = 0, lineBreak = -1;
        foreach (PinRichRun run in runs)
        {
            PinRichRun look = LookOf(run);
            foreach (char shown in run.Text)
            {
                if (shown == '\n') lineBreak = position;
                else if (!char.IsWhiteSpace(shown))
                {
                    if (lineBreak >= 0 && before is not null && before != look) yield return lineBreak;
                    (before, lineBreak) = (look, -1);
                }
                position++;
            }
        }
    }

    /// <summary>Whether the first run is a short label that a colon or a dash sets apart from the text after it, or a bold sentence.</summary>
    private static bool IsLabelled(List<PinRichRun> runs)
    {
        if (runs.Count < 2 || LookOf(runs[0]) == LookOf(runs[1]) || runs[0].Text.Length > MaxLabelLength || runs[0].Text.Contains('\n')) return false;
        ReadOnlySpan<char> next = runs[1].Text.AsSpan().TrimStart();
        return runs[0].Text.AsSpan().TrimEnd()[^1] switch
        {
            ':' or '\uFF1A' => true,
            '.' or '!' or '?' or '\u3002' => runs[0].Style.HasFlag(PinRichTextStyle.Bold) && !runs[1].Style.HasFlag(PinRichTextStyle.Bold),
            _ => next.StartsWith(":") || next.StartsWith("\uFF1A") || next.StartsWith("\u2013") || next.StartsWith("\u2014") || next.StartsWith("- "),
        };
    }

    /// <summary>
    /// The document with <paramref name="replacements"/>, which are in order and each inside one <see cref="Part"/>, or null
    /// when the result is more than a pin can show.
    /// </summary>
    public PinRichDocument? Replace(IReadOnlyList<PinTextReplacement> replacements)
    {
        ArgumentNullException.ThrowIfNull(replacements);
        int text = 0, next = 0;
        var blocks = new List<PinRichBlock>(_document.Blocks.Count);
        foreach (PinRichBlock block in _document.Blocks)
        {
            blocks.Add(block.Kind == PinRichBlockKind.Rule ? block
                : block.Table is null ? block with { Runs = Replaced(block.Runs) }
                : block with
                {
                    Table = new PinRichTable([.. block.Table.Rows.Select(row =>
                        new PinRichRow([.. row.Cells.Select(cell => cell with { Runs = Replaced(cell.Runs) })]))]),
                });
        }
        PinRichDocument document = _document with { Blocks = blocks };
        return next == replacements.Count && document.IsValid() ? document : null;

        IReadOnlyList<PinRichRun> Replaced(IReadOnlyList<PinRichRun> runs)
        {
            int[] places = _places[text++];
            int last = Array.FindLastIndex(places, static place => place >= 0);
            if (last < 0 || next == replacements.Count || replacements[next].Start > places[last]) return runs;
            var shown = new List<PinRichRun>();
            int at = 0;
            for (; next < replacements.Count && replacements[next].Start <= places[last]; next++)
            {
                (int start, int length, string replacement) = replacements[next];
                int from = at;
                while (from <= last && places[from] < start) from++;
                int end = from;
                for (int index = from; index <= last && places[index] < start + length; index++) if (places[index] >= 0) end = index + 1;
                if (end == from) continue;
                shown.AddRange(Slice(runs, at, from));
                AddReplacement(shown, Slice(runs, from, end), replacement);
                at = end;
            }
            shown.AddRange(Slice(runs, at, places.Length));
            return shown;
        }
    }

    /// <summary>
    /// Adds a text in the look of the replaced one. A name, a number or code that both texts have keeps its own look: where the
    /// other marked words went is not known.
    /// </summary>
    private static void AddReplacement(List<PinRichRun> shown, List<PinRichRun> replaced, string text)
    {
        PinRichRun look = CommonLook(replaced);
        var kept = new List<(int Start, int End, PinRichRun Look)>();
        foreach (PinRichRun run in replaced)
        {
            string part = run.Text.Trim();
            if (LookOf(run) == look || !part.Any(char.IsLetterOrDigit)) continue;
            for (int at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + 1, StringComparison.Ordinal))
            {
                int end = at + part.Length;
                if (IsInsideWord(text, at) || IsInsideWord(text, end) || kept.Any(other => at < other.End && other.Start < end)) continue;
                kept.Add((at, end, LookOf(run)));
                break;
            }
        }
        int position = 0;
        foreach ((int start, int end, PinRichRun own) in kept.OrderBy(static part => part.Start))
        {
            if (start > position) shown.Add(look with { Text = text[position..start] });
            shown.Add(own with { Text = text[start..end] });
            position = end;
        }
        if (position < text.Length) shown.Add(look with { Text = text[position..] });
    }

    /// <summary>The look of nearly all of a text, or else the plainest one in it: a few marked words do not mark the whole.</summary>
    private static PinRichRun CommonLook(List<PinRichRun> runs)
    {
        var looks = runs.GroupBy(LookOf)
            .Select(static look => (Look: look.Key, Letters: look.Sum(static run => run.Text.Count(char.IsLetterOrDigit))))
            .Where(static look => look.Letters > 0).OrderByDescending(static look => look.Letters).ToList();
        if (looks.Count == 0) return LookOf(runs[0]);
        return looks[0].Letters >= .8 * looks.Sum(static look => look.Letters) ? looks[0].Look : looks.MinBy(static look => Marks(look.Look)).Look;
    }

    private static int Marks(PinRichRun look) => BitOperations.PopCount((uint)look.Style) + (look.Link is null ? 0 : 1)
        + (look.Color is null ? 0 : 1) + (look.Background is null ? 0 : 1) + (look.Size is null ? 0 : 1);

    private static bool IsInsideWord(string text, int index) => index > 0 && index < text.Length
        && char.IsAsciiLetterOrDigit(text[index - 1]) && char.IsAsciiLetterOrDigit(text[index]);

    private static PinRichRun LookOf(PinRichRun run) => run with { Text = string.Empty };

    /// <summary>The characters [from, end) of the runs' text.</summary>
    private static List<PinRichRun> Slice(IReadOnlyList<PinRichRun> runs, int from, int end)
    {
        var slice = new List<PinRichRun>();
        int start = 0;
        foreach (PinRichRun run in runs)
        {
            int first = Math.Max(from, start), last = Math.Min(end, start + run.Text.Length);
            if (last > first) slice.Add(last - first == run.Text.Length ? run : run with { Text = run.Text[(first - start)..(last - start)] });
            start += run.Text.Length;
        }
        return slice;
    }
}
