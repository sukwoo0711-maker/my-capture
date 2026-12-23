namespace MyCapture.Core.Pin;

/// <summary>
/// Compares formatted text with the plain text of the same copy. The plain text is what a pin
/// promises to keep, so only what applications write differently may differ: white space,
/// list markers, ruled lines, and the text of a picture.
/// </summary>
internal static class PinRichText
{
    internal enum PieceKind
    {
        /// <summary>Starts a block.</summary>
        Block,
        /// <summary>Starts a list item, which the plain text may begin with a marker.</summary>
        Item,
        /// <summary>A line across the page, which the plain text may write as dashes.</summary>
        Rule,
        /// <summary>Text both sides have.</summary>
        Text,
        /// <summary>Text shown only when the plain text has it too, such as a picture's description.</summary>
        Optional,
        /// <summary>Text the plain text may lack, such as a marker written into a table cell.</summary>
        Marker,
    }

    internal readonly record struct Piece(PieceKind Kind, string Text = "");

    internal const string CellBullet = "• ";
    internal const string CheckedBox = "☑ ";
    internal const string UncheckedBox = "☐ ";

    internal static List<Piece> PiecesOf(PinRichDocument document)
    {
        var pieces = new List<Piece>();
        foreach (PinRichBlock block in document.Blocks)
        {
            if (block.Kind == PinRichBlockKind.Rule) { pieces.Add(new(PieceKind.Rule)); continue; }
            if (block.Table is null)
            {
                pieces.Add(new(block.Marker == PinRichMarker.None ? PieceKind.Block : PieceKind.Item));
                foreach (PinRichRun run in block.Runs) pieces.Add(new(PieceKind.Text, run.Text));
                continue;
            }
            foreach (PinRichRow row in block.Table.Rows)
            foreach (PinRichCell cell in row.Cells)
            {
                pieces.Add(new(PieceKind.Block));
                bool lineStart = true;
                foreach (PinRichRun run in cell.Runs)
                {
                    AddCellText(pieces, run.Text, lineStart);
                    lineStart = run.Text.EndsWith('\n');
                }
            }
        }
        return pieces;
    }

    /// <summary>A list inside a table cell is lines of text whose markers the plain text may not have.</summary>
    private static void AddCellText(List<Piece> pieces, string text, bool lineStart)
    {
        int start = 0;
        while (start < text.Length)
        {
            int end = text.IndexOf('\n', start);
            end = end < 0 ? text.Length : end + 1;
            int marker = lineStart ? CellMarkerLength(text.AsSpan(start, end - start)) : 0;
            if (marker > 0) pieces.Add(new(PieceKind.Marker, text.Substring(start, marker)));
            if (end - start > marker) pieces.Add(new(PieceKind.Text, text[(start + marker)..end]));
            start = end;
            lineStart = true;
        }
    }

    private static int CellMarkerLength(ReadOnlySpan<char> line)
    {
        if (line.StartsWith(CellBullet) || line.StartsWith(CheckedBox) || line.StartsWith(UncheckedBox)) return CellBullet.Length;
        int digits = 0;
        while (digits < line.Length && char.IsAsciiDigit(line[digits])) digits++;
        return digits is > 0 and <= 7 && line[digits..].StartsWith(". ") ? digits + 2 : 0;
    }

    /// <summary>
    /// Whether <paramref name="pieces"/> read as <paramref name="plain"/>. The indexes of the
    /// optional pieces the plain text does not have are added to <paramref name="dropped"/>.
    /// </summary>
    /// <param name="starts">Receives the place in the plain text each piece is read from, or -1 for one it does not have.</param>
    internal static bool Align(string plain, List<Piece> pieces, HashSet<int>? dropped, int[]? starts = null)
    {
        int position = 0;
        for (int start = 0; start < pieces.Count;)
        {
            int end = start + 1;
            while (end < pieces.Count && pieces[end].Kind >= PieceKind.Text) end++;
            switch (pieces[start].Kind)
            {
                case PieceKind.Rule:
                    position = SkipRule(plain, position);
                    break;
                case PieceKind.Item:
                    position = AlignItem(plain, position, pieces, start + 1, end, dropped, starts);
                    break;
                default:
                    position = AlignBlock(plain, position, pieces, start + 1, end, dropped, starts);
                    break;
            }
            if (position < 0) return false;
            start = end;
        }
        return Skip(plain, position) == plain.Length;
    }

    private static int AlignItem(string plain, int position, List<Piece> pieces, int start, int end, HashSet<int>? dropped, int[]? starts)
    {
        position = Skip(plain, position);
        // The words after an empty item are not its marker.
        if (pieces.GetRange(start, end - start).TrueForAll(static piece => piece.Text.All(IsIgnored)))
            return AlignBlock(plain, SkipLoneMarker(plain, position), pieces, start, end, dropped, starts);
        int token = SkipToken(plain, position), afterToken = Skip(plain, token);
        int matched = -1, from = -1;
        // The text itself first, then after a marker, then after a bullet and a check box.
        foreach (int candidate in (ReadOnlySpan<int>)[position, token, SkipMarker(plain, position), SkipCheckBox(plain, afterToken), SkipToken(plain, afterToken)])
        {
            int next = AlignBlock(plain, candidate, pieces, start, end, dropped, starts);
            if (next < 0) continue;
            // "1" also begins "1. 1": prefer the reading that ends where the item does.
            if (next >= plain.Length || IsIgnored(plain[next])) return next;
            if (next > matched) (matched, from) = (next, candidate);
        }
        // Once more, for the pieces the readings after this one have moved.
        return matched < 0 ? matched : AlignBlock(plain, from, pieces, start, end, dropped, starts);
    }

    private static int AlignBlock(string plain, int position, List<Piece> pieces, int start, int end, HashSet<int>? dropped, int[]? starts)
    {
        if (position > plain.Length) return -1;
        // A description that repeats the words after it could take their place, so a failed block is read again without any.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            int next = position;
            bool optional = false;
            for (int index = start; index < end && next >= 0; index++)
            {
                Piece piece = pieces[index];
                int after = piece.Kind == PieceKind.Optional && attempt == 1 ? -1 : Match(plain, next, piece.Text);
                if (starts is not null) starts[index] = after < 0 ? -1 : next;
                if (piece.Kind == PieceKind.Text) { next = after; continue; }
                if (piece.Kind == PieceKind.Optional)
                {
                    optional = true;
                    if (after < 0) dropped?.Add(index); else dropped?.Remove(index);
                }
                if (after >= 0) next = after;
            }
            if (next >= 0 || !optional) return next;
        }
        return -1;
    }

    private static int Match(string plain, int position, string text)
    {
        foreach (char expected in text)
        {
            if (IsIgnored(expected)) continue;
            position = Skip(plain, position);
            if (position == plain.Length || !IsSame(plain[position], expected)) return -1;
            position++;
        }
        return position;
    }

    /// <summary>Adds the place of each character of a piece read from <paramref name="start"/>, or -1 for one that may be missing.</summary>
    internal static void AddPlaces(List<int> places, string plain, int start, string text)
    {
        int position = start;
        foreach (char shown in text)
        {
            if (start < 0 || IsIgnored(shown))
            {
                places.Add(-1);
                continue;
            }
            position = Skip(plain, position);
            places.Add(position++);
        }
    }

    private static int Skip(string text, int position)
    {
        while (position < text.Length && IsIgnored(text[position])) position++;
        return position;
    }

    /// <summary>White space and characters without a shape, which applications add and drop freely.</summary>
    internal static bool IsIgnored(char character) => char.IsWhiteSpace(character) || char.IsControl(character)
        || character is '\u00AD' or (>= '\u200B' and <= '\u200F') or (>= '\u2060' and <= '\u2064') or '\uFEFF' or '\uFFFC';

    private static bool IsSame(char plain, char shown) => plain == shown || Symbol(plain) == shown;

    /// <summary>A marker of at most twelve characters followed by white space.</summary>
    private static int SkipToken(string plain, int position)
    {
        int end = position;
        while (end < plain.Length && !IsIgnored(plain[end])) end++;
        return end > position && end - position <= 12 && end < plain.Length ? end : plain.Length + 1;
    }

    /// <summary>A marker written against its text: "1.Text", "(가)Text", "•Text".</summary>
    private static int SkipMarker(string plain, int position)
    {
        if (position >= plain.Length) return plain.Length + 1;
        if (plain[position] is '•' or '◦' or '▪' or '■' or '●' or '○' or '·' or '-' or '*' or '–' or '§') return position + 1;
        int index = plain[position] == '(' ? position + 1 : position;
        int start = index;
        while (index < plain.Length && index - start < 6 && char.IsLetterOrDigit(plain[index])) index++;
        return index > start && index < plain.Length && plain[index] is '.' or ')' ? index + 1 : plain.Length + 1;
    }

    /// <summary>A marker with nothing after it on its line. A short word and a full stop is a sentence.</summary>
    private static int SkipLoneMarker(string plain, int position)
    {
        int end = SkipMarker(plain, position);
        if (end > plain.Length || end - position > 2 && char.IsLetter(plain[position])) return position;
        while (end < plain.Length && plain[end] is not ('\r' or '\n') && IsIgnored(plain[end])) end++;
        return end == plain.Length || plain[end] is '\r' or '\n' ? end : position;
    }

    /// <summary>A check box written as "[ ]" or "[x]".</summary>
    private static int SkipCheckBox(string plain, int position) =>
        position + 2 < plain.Length && plain[position] == '[' && plain[position + 1] is ' ' or 'x' or 'X' && plain[position + 2] == ']' ? position + 3 : plain.Length + 1;

    private static int SkipRule(string plain, int position)
    {
        int start = Skip(plain, position), end = start;
        while (end < plain.Length && plain[end] is '-' or '_' or '=' or '*' or '–' or '—' or '─') end++;
        return end - start >= 3 && (end == plain.Length || plain[end] is '\r' or '\n') ? end : position;
    }

    /// <summary>
    /// The Unicode character for a letter shown in Wingdings, which Word uses for its arrows and
    /// marks. Its plain text keeps the letter, or the same code in the private use area.
    /// </summary>
    internal static char Symbol(char character) => (char)(character is >= '\uF020' and <= '\uF0FF' ? character & 0xFF : character) switch
    {
        'à' => '→',
        'ß' => '←',
        'á' => '↑',
        'â' => '↓',
        'è' => '➔',
        'ð' => '⇨',
        'ó' => '⇔',
        'ü' => '✓',
        'û' => '✗',
        'þ' => '☑',
        'ý' => '☒',
        '¨' => '☐',
        'l' => '●',
        'n' => '■',
        'q' => '□',
        'u' => '◆',
        'v' => '❖',
        '§' => '▪',
        'Ø' => '➢',
        'J' => '☺',
        'L' => '☹',
        _ => character,
    };
}
