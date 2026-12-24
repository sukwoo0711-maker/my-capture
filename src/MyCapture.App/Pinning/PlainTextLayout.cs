using System.Buffers;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.TextFormatting;
using MyCapture.App.Themes;

namespace MyCapture.App.Pinning;

/// <summary>
/// The lines of a plain-text pin. The picture draws them and the selectable text over it (F2) shows the
/// same ones, so nothing moves when selection starts.
/// </summary>
/// <remarks>
/// <para>
/// Prose is broken here, once, from the glyph advances of the reading font: at spaces, so no Korean word
/// is cut in two (the text formatter breaks between any two syllables), between ideographs and kana, and
/// inside a word only when it is longer than a line, as an address can be. It costs no text formatting,
/// so the selectable view breaks a long text without holding its window.
/// </para>
/// <para>
/// Fixed-width text keeps the lines <see cref="FormattedText"/> gives its picture; <see cref="FixedWidthLines"/>
/// asks the same formatter for them.
/// </para>
/// </remarks>
internal static class PlainTextLayout
{
    internal const double FontSizeDip = TypeScale.Content.PlainText;
    internal const int LineHeightDip = 24;
    // The font's line box holds its glyphs a little low. With these the space above and below the ink of a
    // line matches the space beside it.
    internal const int TopPaddingDip = 19;
    internal const int BottomPaddingDip = 21;
    /// <summary>The lines a picture at the height limit of 900 DIP holds.</summary>
    internal const int MaxPictureLines = 36;
    internal const double MaxLineWidth = 1152;

    // A comfortable reading width first; a text too tall for the picture gets wider lines.
    private static readonly double[] ReadingWidths = [680, 860, MaxLineWidth];
    // No glyph run this long fits a line; the bound only stops a text of zero-width characters.
    private const int MaxLineCharacters = 1_024;
    private const int MaxWordLength = 64;

    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("ko-KR");
    private static readonly ITextAdvances ProseAdvances = new SizedAdvances(TextAdvances.Prose, FontSizeDip);
    private static readonly ITextAdvances FixedWidthAdvances = new SizedAdvances(TextAdvances.FixedWidth, FontSizeDip);

    /// <summary>The style of prose, without the ligatures that rewrite "0x1F" and "1280x720".</summary>
    internal static readonly SingleStyleText.RunProperties Prose = Properties(ThemeFonts.Ui, literal: true);
    internal static readonly SingleStyleText.RunProperties FixedWidth = Properties(PlainTextFont.FixedWidth, literal: false);

    private static SingleStyleText.RunProperties Properties(FontFamily family, bool literal) => new(
        new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
        FontSizeDip, ClipboardTextRenderer.TextForeground, Culture, pixelsPerDip: 1, new TextTypography(FontNumeralAlignment.Normal, literal));

    /// <summary>
    /// The line shows [Start, End); the next one begins at Next, past the spaces at its end and the line break.
    /// </summary>
    internal readonly record struct Line(int Start, int End, int Next);

    /// <summary>
    /// The prose lines of <paramref name="text"/>, up to <paramref name="maximum"/> of them. The blank lines
    /// around the text take none.
    /// </summary>
    /// <param name="pageWidth">The width of the text with its side padding, or null for a comfortable reading width.</param>
    internal static List<Line> ProseLines(string text, int maximum = int.MaxValue, double? pageWidth = null)
    {
        ReadOnlySpan<char> all = text;
        int length = all.TrimEnd().Length;
        // The first line keeps its own indentation.
        int start = all[..(all.Length - all.TrimStart().Length)].LastIndexOfAny(ClipboardTextRenderer.LineBreaks) + 1;
        List<Line> lines = [];
        if (length == 0) return lines;
        if (pageWidth is { } page)
        {
            Break(lines, text, start, length, page - (2 * PinDocumentLayout.SidePadding), maximum, ProseAdvances);
            return lines;
        }
        foreach (double width in ReadingWidths)
        {
            lines.Clear();
            Break(lines, text, start, length, width, MaxPictureLines + 1, ProseAdvances);
            if (lines.Count <= MaxPictureLines) return lines;
        }
        if (maximum > lines.Count) Break(lines, text, lines[^1].Next, length, MaxLineWidth, maximum, ProseAdvances);
        return lines;
    }

    /// <summary>Adds the lines of [start, length) at <paramref name="width"/>, until there are <paramref name="maximum"/>.</summary>
    internal static void Break(List<Line> lines, string text, int start, int length, double width, int maximum, ITextAdvances advances)
    {
        while (start < length && lines.Count < maximum)
        {
            int end = HardLineEnd(text, start, length, out int next);
            if (start == end) lines.Add(new Line(start, end, next));
            while (start < end && lines.Count < maximum)
            {
                int wrap = NextLine(text, start, end, width, advances);
                lines.Add(new Line(start, VisibleEnd(text, start, wrap), start = wrap == end ? next : wrap));
            }
            start = lines[^1].Next;
        }
    }

    /// <summary>
    /// The end of a line without the spaces after its last word. A table from a console fills each of its lines with them,
    /// and with them the picture would be as wide as that console.
    /// </summary>
    private static int VisibleEnd(string text, int start, int end)
    {
        while (end > start && IsSpace(text[end - 1])) end--;
        return end;
    }

    /// <summary>The end of the source line at <paramref name="start"/> and, in <paramref name="next"/>, the start of the one after it.</summary>
    private static int HardLineEnd(string text, int start, int length, out int next)
    {
        int found = text.AsSpan(start, length - start).IndexOfAny(ClipboardTextRenderer.LineBreaks);
        if (found < 0) return next = length;
        int end = start + found;
        next = end + (text[end] == '\r' && end + 1 < length && text[end + 1] == '\n' ? 2 : 1);
        return end;
    }

    /// <summary>The index after the characters of [start, end) that go on one line.</summary>
    private static int NextLine(string text, int start, int end, double width, ITextAdvances advances)
    {
        double used = 0;
        int wrap = -1;
        int limit = Math.Min(end, start + MaxLineCharacters);
        for (int index = start; index < limit;)
        {
            if (index > start && CanBreak(text, index)) wrap = index;
            double advance = advances.At(text, index, out int length);
            // Spaces at the end of a line hang past it unseen.
            if (used + advance > width && !IsSpace(text[index])) return wrap > start ? wrap : BreakInside(text, start, index);
            used += advance;
            index += length;
        }
        while (limit < end && limit > start + 1 && IsAttached(text, limit)) limit--;
        return limit;
    }

    /// <summary>A word longer than a line: broken after one of its separators when one is near the end, else where it stops fitting.</summary>
    private static int BreakInside(string text, int start, int stop)
    {
        for (int index = stop; index > start + 1 && index > start + (stop - start) * 2 / 3; index--)
        {
            // Not inside a number: 10.0, 2026-12-23
            if (Separators.Contains(text[index - 1]) && !Separators.Contains(text[index])
                && !(char.IsAsciiDigit(text[index]) && char.IsAsciiDigit(text[index - 2]))) return index;
        }
        while (stop > start && IsAttached(text, stop)) stop--;
        return stop > start ? stop : start + StringInfo.GetNextTextElementLength(text, start);
    }

    /// <summary>Whether a line may end before <paramref name="index"/>.</summary>
    internal static bool CanBreak(string text, int index)
    {
        char previous = text[index - 1], next = text[index];
        if (IsSpace(next)) return false;
        if (IsSpace(previous) || previous == '\u200B') return true;
        if (IsHangul(previous) || IsHangul(next)) return false;
        if (IsIdeographic(previous) || IsIdeographic(next)) return !NeverFirst.Contains(next) && !NeverLast.Contains(previous) && !IsAttached(text, index);
        // well-known, but not 2026-12-23, --option or a path
        return previous is '-' or '\u2010' && index > 1 && char.IsLetter(text[index - 2]) && char.IsLetter(next) && IsWord(text, index)
            || (previous == '\u2014' && index > 1 && !IsSpace(text[index - 2]));
    }

    /// <summary>Whether the run of characters around <paramref name="index"/> is only letters and hyphens.</summary>
    private static bool IsWord(string text, int index)
    {
        // Every hyphen of a run without spaces asks, so a very long run is not read to its ends.
        int first = Math.Max(0, index - MaxWordLength), end = Math.Min(text.Length, index + MaxWordLength);
        for (int at = index - 1; at >= first && !IsSpace(text[at]) && !ClipboardTextRenderer.LineBreaks.Contains(text[at]); at--)
            if (!char.IsLetter(text[at]) && text[at] is not ('-' or '\u2010' or '\'' or '\u2019' or '(' or '"' or '\u201C')) return false;
        for (int at = index; at < end && !IsSpace(text[at]) && !ClipboardTextRenderer.LineBreaks.Contains(text[at]); at++)
            if (!char.IsLetter(text[at]) && text[at] is not ('-' or '\u2010' or '\'' or '\u2019' or ')' or '"' or '\u201D' or ',' or '.' or '!' or '?' or ':' or ';')) return false;
        return true;
    }

    /// <summary>Whether the character at <paramref name="index"/> belongs to the glyph before it.</summary>
    private static bool IsAttached(string text, int index) =>
        char.IsLowSurrogate(text[index]) || TextAdvances.IsZeroWidth(text[index]) || text[index - 1] == '\u200D';

    private static readonly SearchValues<char> Separators = SearchValues.Create("/\\?&=-_.,;:#%+|\u00B7");
    // Characters Chinese and Japanese text does not start or end a line with.
    private static readonly SearchValues<char> NeverFirst = SearchValues.Create(
        "!%),.:;?]}\u2019\u201D\u2026\u2025\u3001\u3002\u3005\u3009\u300B\u300D\u300F\u3011\u3015\u3017\u3019\u301C\u301F\u309B\u309C\u309D\u309E\u30FB\u30FC\u30FD\u30FE"
        + "\u3041\u3043\u3045\u3047\u3049\u3063\u3083\u3085\u3087\u308E\u3095\u3096\u30A1\u30A3\u30A5\u30A7\u30A9\u30C3\u30E3\u30E5\u30E7\u30EE\u30F5\u30F6"
        + "\uFF01\uFF05\uFF09\uFF0C\uFF0E\uFF1A\uFF1B\uFF1F\uFF3D\uFF5D\uFF5E\uFF60\uFF61\uFF63\uFF64\uFF65");
    private static readonly SearchValues<char> NeverLast = SearchValues.Create(
        "([{\u2018\u201C\u3008\u300A\u300C\u300E\u3010\u3014\u3016\u3018\u301D\uFF08\uFF3B\uFF5B\uFF5F\uFF62\uFFE5\uFF04");

    internal static bool IsSpace(char character) =>
        character is ' ' or '\t' or '\u3000' or '\u1680' or >= '\u2000' and <= '\u200A' and not '\u2007' or '\u205F';

    internal static bool IsHangul(char character) => character is >= '\uAC00' and <= '\uD7AF'
        or >= '\u1100' and <= '\u11FF' or >= '\u3130' and <= '\u318F' or >= '\uA960' and <= '\uA97F';

    // Without the squared units (\u33A1), which belong to the number before them.
    internal static bool IsIdeographic(char character) => character is >= '\u2E80' and <= '\u312F' or >= '\u3190' and <= '\u31FF'
        or >= '\u3400' and <= '\u9FFF' or >= '\uF900' and <= '\uFAFF' or >= '\uFF01' and <= '\uFFEF' or >= '\uD840' and <= '\uD88F';

    /// <summary>
    /// The lines <see cref="FormattedText"/> gives fixed-width text at its width limit. Only a line that may
    /// be too long is formatted.
    /// </summary>
    internal static List<Line> FixedWidthLines(string text)
    {
        var lines = new List<Line>();
        var source = new SingleStyleText(text, FixedWidth);
        using TextFormatter formatter = TextFormatter.Create(TextFormattingMode.Ideal);
        for (int start = 0; start < text.Length;)
        {
            int end = HardLineEnd(text, start, text.Length, out int next);
            if (!MayWrap(text.AsSpan(start, end - start))) lines.Add(new Line(start, VisibleEnd(text, start, end), next));
            else
            {
                while (start < end && lines.Count < MaxPictureLines)
                {
                    using TextLine line = source.Format(formatter, start, end, MaxLineWidth, TextWrapping.WrapWithOverflow, LineHeightDip);
                    int wrap = Math.Min(end, start + Math.Max(1, line.Length));
                    lines.Add(new Line(start, VisibleEnd(text, start, wrap), wrap == end ? next : wrap));
                    start = wrap;
                }
                // Below the picture nothing has to match, and a long log must not hold the window.
                if (start < end)
                {
                    Break(lines, text, start, end, MaxLineWidth, int.MaxValue, FixedWidthAdvances);
                    lines[^1] = lines[^1] with { Next = next };
                }
            }
            start = next;
        }
        return lines;
    }

    // Consolas is 0.55 em wide; the fonts behind it draw Korean and symbols up to a full em wide.
    private static bool MayWrap(ReadOnlySpan<char> line)
    {
        if (line.Length * FontSizeDip <= MaxLineWidth) return false;
        double width = 0;
        foreach (char character in line)
            if ((width += (character < 0x0250 ? .55 : 1.4) * FontSizeDip) > MaxLineWidth) return true;
        return false;
    }
}
