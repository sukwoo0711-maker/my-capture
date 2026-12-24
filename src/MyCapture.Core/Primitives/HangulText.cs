using System.Text;

namespace MyCapture.Core.Primitives;

/// <summary>
/// Korean whose syllables are written letter by letter, as a Mac writes the names of files: U+1112 U+1161 U+11AB for 한.
/// WPF does not put these letters together; it draws them beside each other.
/// </summary>
public static class HangulText
{
    private const int Vowels = 21, Finals = 28;

    /// <summary>The text with whole syllables, which is the same string where it has no separate letters.</summary>
    public static string Compose(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        int first = text.AsSpan().IndexOfAnyInRange('\u1100', '\u1112');
        if (first < 0) return text;
        var composed = new StringBuilder(text, 0, first, text.Length);
        for (int index = first; index < text.Length;)
        {
            int letters = SyllableAt(text, index, out char syllable);
            composed.Append(letters > 0 ? syllable : text[index]);
            index += Math.Max(1, letters);
        }
        return composed.ToString();
    }

    /// <summary>The number of letters at <paramref name="index"/> that make one syllable, or 0.</summary>
    public static int SyllableAt(string text, int index, out char syllable)
    {
        ArgumentNullException.ThrowIfNull(text);
        syllable = '\0';
        if (text[index] is not (>= '\u1100' and <= '\u1112') || index + 1 >= text.Length || text[index + 1] is not (>= '\u1161' and <= '\u1175')) return 0;
        int final = index + 2 < text.Length && text[index + 2] is >= '\u11A8' and <= '\u11C2' ? text[index + 2] - '\u11A7' : 0;
        syllable = (char)('\uAC00' + ((((text[index] - '\u1100') * Vowels) + text[index + 1] - '\u1161') * Finals) + final);
        return final > 0 ? 3 : 2;
    }
}
