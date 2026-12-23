using System.Text.RegularExpressions;

namespace MyCapture.App.Pinning;

/// <summary>Finds the columns of a table that hold numbers, which are read from their last digit and so end at the right.</summary>
internal static class NumberColumns
{
    // Signs, currency, grouped thousands, decimals, percent and the accounting forms (1,234) and △1,234. A
    // leading zero marks a code or a telephone number, and a date has more than one part; neither is a number.
    private static readonly Regex Number = new(
        @"^\(?[+\-\u2212\u2013\u25B3\u25B2\u25BC]?\s?[$\u20A9\uFFE6\u20AC\u00A3\u00A5]?\s?[+\-\u2212]?(?:(?:[1-9][0-9]{0,2}(?:,[0-9]{3})+|[1-9][0-9]*|0)(?:\.[0-9]+)?|\.[0-9]+)\s?(?:%|[\u20AC]|(?:\uCC9C|\uB9CC|\uC5B5)?\uC6D0)?\)?$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(100));
    private const int MaxNumberLength = 32;

    internal static bool IsNumber(string text)
    {
        string value = text.Trim();
        return value.Length is > 0 and <= MaxNumberLength && value.StartsWith('(') == value.EndsWith(')') && Number.IsMatch(value);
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
}
