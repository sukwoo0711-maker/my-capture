namespace MyCapture.App.Pinning;

/// <summary>Finds the columns of a table that hold numbers, which are read from their last digit and so end at the right.</summary>
internal static class NumberColumns
{
    private const int MaxNumberLength = 32;

    /// <summary>
    /// Whether <paramref name="text"/> is one number: with a sign, a currency, grouped thousands, decimals or
    /// percent, also in the accounting forms (1,234) and △1,234. A leading zero marks a code or a telephone
    /// number, and a date has more than one part; neither is a number.
    /// </summary>
    internal static bool IsNumber(string text)
    {
        // Read by hand: preparing a regular expression for this held up the first table pin by about 25 ms.
        ReadOnlySpan<char> rest = text.AsSpan().Trim();
        if (rest.Length is 0 or > MaxNumberLength || (rest[0] == '(') != (rest[^1] == ')')) return false;
        if (rest[0] == '(') rest = rest[1..^1];
        SkipOne(ref rest, "+-\u2212\u2013\u25B3\u25B2\u25BC");
        SkipSpace(ref rest);
        SkipOne(ref rest, "$\u20A9\uFFE6\u20AC\u00A3\u00A5");
        SkipSpace(ref rest);
        SkipOne(ref rest, "+-\u2212");
        if (!SkipFigures(ref rest)) return false;
        SkipSpace(ref rest);
        return rest is "" or "%" or "\u20AC" or "\uC6D0" or "\uCC9C\uC6D0" or "\uB9CC\uC6D0" or "\uC5B5\uC6D0";
    }

    /// <summary>
    /// Whether the cells of a column, from top to bottom, are numbers. Empty cells and dashes do not count
    /// against it, and neither does a heading in the first one when the table does not name its headings.
    /// </summary>
    internal static bool IsNumeric(IEnumerable<string> cells, bool headingFirst)
    {
        bool any = false;
        foreach (string cell in cells)
        {
            if (IsNumber(cell)) any = true;
            else if (!headingFirst && cell.Trim() is not ("" or "-" or "\u2013" or "\u2014")) return false;
            headingFirst = false;
        }
        return any;
    }

    private static void SkipOne(ref ReadOnlySpan<char> rest, ReadOnlySpan<char> any)
    {
        if (rest.Length > 0 && any.Contains(rest[0])) rest = rest[1..];
    }

    private static void SkipSpace(ref ReadOnlySpan<char> rest)
    {
        if (rest.Length > 0 && char.IsWhiteSpace(rest[0])) rest = rest[1..];
    }

    // 1,234.5 / 1234 / 0.5 / .5
    private static bool SkipFigures(ref ReadOnlySpan<char> rest)
    {
        int whole = Digits(rest);
        bool zero = whole > 0 && rest[0] == '0';
        if (zero && whole > 1) return false;
        rest = rest[whole..];
        while (!zero && whole is > 0 and <= 3 && rest.Length > 3 && rest[0] == ',' && Digits(rest[1..]) == 3) rest = rest[4..];
        int fraction = rest.Length > 0 && rest[0] == '.' ? Digits(rest[1..]) : 0;
        if (fraction > 0) rest = rest[(fraction + 1)..];
        return whole > 0 || fraction > 0;
    }

    private static int Digits(ReadOnlySpan<char> text)
    {
        int count = 0;
        while (count < text.Length && char.IsAsciiDigit(text[count])) count++;
        return count;
    }
}
