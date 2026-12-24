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
        /// <summary>Starts a list item. Its text is the marker, which the plain text may have, write in another way or lack.</summary>
        Item,
        /// <summary>A line across the page, which the plain text may write as dashes.</summary>
        Rule,
        /// <summary>An <see cref="Item"/> that is a line of the cell before it.</summary>
        CellItem,
        /// <summary>Text both sides have.</summary>
        Text,
        /// <summary>Text shown only when the plain text has it too, such as a picture's description.</summary>
        Optional,
    }

    internal readonly record struct Piece(PieceKind Kind, string Text = "");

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
                pieces.Add(StartOf(block.Marker, block.Number, block.Label));
                foreach (PinRichRun run in block.Runs) pieces.Add(new(PieceKind.Text, run.Text));
                continue;
            }
            foreach (PinRichRow row in block.Table.Rows)
            foreach (PinRichCell cell in row.Cells)
            {
                pieces.Add(new(PieceKind.Block));
                foreach (PinRichRun run in cell.Runs) pieces.Add(new(run.IsMarker ? PieceKind.CellItem : PieceKind.Text, run.Text));
            }
        }
        return pieces;
    }

    internal static Piece StartOf(PinRichMarker marker, int number, string? label) =>
        marker == PinRichMarker.None ? new(PieceKind.Block) : new(PieceKind.Item, MarkerText(marker, number, label));

    /// <summary>The marker of a list item as its source shows it, except for the shape of a bullet.</summary>
    internal static string MarkerText(PinRichMarker marker, int number, string? label) => marker switch
    {
        PinRichMarker.Bullet => "• ",
        PinRichMarker.Checked => CheckedBox,
        PinRichMarker.Unchecked => UncheckedBox,
        PinRichMarker.Label => label + " ",
        PinRichMarker.LowerLetter => Letters(number).ToLowerInvariant() + ". ",
        PinRichMarker.UpperLetter => Letters(number) + ". ",
        PinRichMarker.LowerRoman => Roman(number).ToLowerInvariant() + ". ",
        PinRichMarker.UpperRoman => Roman(number) + ". ",
        _ => Digits(number) + ". ",
    };

    private static string Digits(int number) => number.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A to Z, then AA. A number no letters stand for is written as it is, as in Roman numerals.</summary>
    private static string Letters(int number)
    {
        if (number < 1) return Digits(number);
        string letters = string.Empty;
        for (int left = number; left > 0; left = (left - 1) / 26) letters = (char)('A' + (left - 1) % 26) + letters;
        return letters;
    }

    private static string Roman(int number)
    {
        if (number is < 1 or > 3999) return Digits(number);
        var roman = new System.Text.StringBuilder();
        foreach ((int value, string numeral) in (ReadOnlySpan<(int, string)>)[(1000, "M"), (900, "CM"), (500, "D"), (400, "CD"),
            (100, "C"), (90, "XC"), (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I")])
            for (; number >= value; number -= value) roman.Append(numeral);
        return roman.ToString();
    }

    /// <summary>
    /// Whether <paramref name="pieces"/> read as <paramref name="plainText"/>. The indexes of the
    /// optional pieces the plain text does not have are added to <paramref name="dropped"/>.
    /// </summary>
    /// <param name="starts">Receives the place in the plain text each piece is read from, or -1 for one it does not have.</param>
    internal static bool Align(string plainText, List<Piece> pieces, HashSet<int>? dropped, int[]? starts = null)
    {
        var plain = new PlainText(plainText);
        int position = 0, skipped = 0;
        for (int start = 0; start < pieces.Count;)
        {
            int end = start + 1;
            while (end < pieces.Count && pieces[end].Kind >= PieceKind.Text) end++;
            int next;
            while ((next = AlignPart(plain, position, pieces, start, end, dropped, starts)) < 0)
                if (!SkipEmptyItem(plain, ref position, ref skipped)) return false;
            position = next;
            start = end;
        }
        while ((position = plain.Skip(position)) < plain.Length)
            if (!SkipEmptyItem(plain, ref position, ref skipped)) return false;
        return true;
    }

    /// <summary>
    /// A text and, for each place in it, the next character that is not ignored. Many pictures the text does not describe can
    /// be looked for in one place, each past the same white space.
    /// </summary>
    private readonly struct PlainText
    {
        private readonly string _text;
        private readonly int[] _shown;

        internal PlainText(string text)
        {
            _text = text;
            _shown = new int[text.Length + 1];
            _shown[text.Length] = text.Length;
            for (int index = text.Length - 1; index >= 0; index--) _shown[index] = IsIgnored(text[index]) ? _shown[index + 1] : index;
        }

        internal int Length => _text.Length;
        internal char this[int index] => _text[index];
        internal int Skip(int position) => position < _shown.Length ? _shown[position] : position;
    }

    /// <summary>The place after the block, list item or line across the page of pieces [start, end), or -1 when the text there is another.</summary>
    private static int AlignPart(PlainText plain, int position, List<Piece> pieces, int start, int end, HashSet<int>? dropped, int[]? starts) => pieces[start].Kind switch
    {
        PieceKind.Rule => SkipRule(plain, position),
        PieceKind.Item or PieceKind.CellItem => AlignItem(plain, position, pieces, start + 1, end, dropped, starts),
        _ => AlignBlock(plain, position, pieces, start + 1, end, dropped, starts),
    };

    /// <summary>How many list items without text the plain text may have. After each one, the text to come is read from a new place.</summary>
    private const int MaxEmptyItems = 64;

    /// <summary>Goes past the number of a list item without text, which Word has in the plain text and a pin does not show.</summary>
    private static bool SkipEmptyItem(PlainText plain, ref int position, ref int skipped)
    {
        int start = plain.Skip(position);
        position = SkipLoneMarker(plain, start);
        return position > start && ++skipped <= MaxEmptyItems;
    }

    private static int AlignItem(PlainText plain, int position, List<Piece> pieces, int start, int end, HashSet<int>? dropped, int[]? starts)
    {
        position = plain.Skip(position);
        bool isEmpty = true;
        for (int index = start; index < end && isEmpty; index++) isEmpty = pieces[index].Kind == PieceKind.Optional || pieces[index].Text.All(IsIgnored);
        int marker = Match(plain, position, pieces[start - 1].Text), token = SkipToken(plain, position), afterToken = plain.Skip(token);
        int matched = -1, from = -1;
        // The text itself first, then after the marker its source gives it, then after another marker, then after a bullet and a check box.
        foreach (int candidate in (ReadOnlySpan<int>)[position, marker < 0 ? plain.Length + 1 : marker, token, SkipMarker(plain, position),
            SkipCheckBox(plain, afterToken), SkipToken(plain, afterToken)])
        {
            int next = AlignBlock(plain, candidate, pieces, start, end, dropped, starts);
            if (next < 0 || isEmpty && next == candidate) continue;
            // "1" also begins "1. 1": prefer the reading that ends where the item does.
            if (next >= plain.Length || IsIgnored(plain[next])) return next;
            if (next > matched) (matched, from) = (next, candidate);
        }
        if (matched < 0 && !isEmpty) return -1;
        // The words after an item of nothing, or of a picture the plain text does not describe, are not its marker.
        if (matched < 0) from = position;
        // Once more, for the pieces the readings after this one have moved.
        return AlignBlock(plain, from, pieces, start, end, dropped, starts);
    }

    private static int AlignBlock(PlainText plain, int position, List<Piece> pieces, int start, int end, HashSet<int>? dropped, int[]? starts)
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
                optional = true;
                if (after < 0) { dropped?.Add(index); continue; }
                dropped?.Remove(index);
                next = after;
            }
            if (next >= 0 || !optional) return next;
        }
        return -1;
    }

    private static int Match(PlainText plain, int position, string text)
    {
        foreach (char expected in text)
        {
            if (IsIgnored(expected)) continue;
            position = plain.Skip(position);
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
    private static int SkipToken(PlainText plain, int position)
    {
        int end = position;
        while (end < plain.Length && end - position <= 12 && !IsIgnored(plain[end])) end++;
        return end > position && end - position <= 12 && end < plain.Length ? end : plain.Length + 1;
    }

    /// <summary>A marker written against its text: "1.Text", "(가)Text", "•Text".</summary>
    private static int SkipMarker(PlainText plain, int position)
    {
        if (position >= plain.Length) return plain.Length + 1;
        if (plain[position] is '•' or '◦' or '▪' or '■' or '●' or '○' or '·' or '-' or '*' or '–' or '§') return position + 1;
        int index = plain[position] == '(' ? position + 1 : position;
        int start = index;
        while (index < plain.Length && index - start < 6 && char.IsLetterOrDigit(plain[index])) index++;
        return index > start && index < plain.Length && plain[index] is '.' or ')' ? index + 1 : plain.Length + 1;
    }

    /// <summary>A marker with nothing after it on its line. A short word and a full stop is a sentence.</summary>
    private static int SkipLoneMarker(PlainText plain, int position)
    {
        int end = SkipMarker(plain, position);
        // "①", or a bullet of Wingdings.
        if (end > plain.Length && position < plain.Length && !char.IsLetterOrDigit(plain[position])) end = position + 1;
        if (end > plain.Length || end - position > 2 && char.IsLetter(plain[position])) return position;
        while (end < plain.Length && plain[end] is not ('\r' or '\n') && IsIgnored(plain[end])) end++;
        return end == plain.Length || plain[end] is '\r' or '\n' ? end : position;
    }

    /// <summary>A check box written as "[ ]" or "[x]".</summary>
    private static int SkipCheckBox(PlainText plain, int position) =>
        position + 2 < plain.Length && plain[position] == '[' && plain[position + 1] is ' ' or 'x' or 'X' && plain[position + 2] == ']' ? position + 3 : plain.Length + 1;

    /// <summary>More than any program writes for a line across the page.</summary>
    private const int MaxRuleLength = 1024;

    private static int SkipRule(PlainText plain, int position)
    {
        int start = plain.Skip(position), end = start;
        while (end < plain.Length && end - start < MaxRuleLength && plain[end] is '-' or '_' or '=' or '*' or '–' or '—' or '─') end++;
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
