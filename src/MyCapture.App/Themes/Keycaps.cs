using System.Windows.Media;

namespace MyCapture.App.Themes;

/// <summary>
/// The emoji of a telephone key, such as the boxed 1 that numbers the steps of a message: the character, mostly U+FE0F and
/// the box, U+20E3. WPF takes the box from the font of the character, and the fonts of the app have none.
/// </summary>
internal static class Keycaps
{
    private const char Box = '\u20E3', EmojiStyle = '\uFE0F';

    internal static FontFamily Font { get; } = new("Segoe UI Emoji");

    /// <summary>The number of characters of the one at <paramref name="index"/>, or 0.</summary>
    internal static int LengthAt(string text, int index)
    {
        if (!char.IsAsciiDigit(text[index]) && text[index] is not ('#' or '*')) return 0;
        int box = index + 1 < text.Length && text[index + 1] == EmojiStyle ? index + 2 : index + 1;
        return box < text.Length && text[box] == Box ? box + 1 - index : 0;
    }

    internal static IEnumerable<(int Start, int Length)> In(string text) => In(text, 0, text.Length);

    /// <summary>The ones between <paramref name="start"/> and <paramref name="end"/>, in their order.</summary>
    internal static IEnumerable<(int Start, int Length)> In(string text, int start, int end)
    {
        while (start < end && text.IndexOf(Box, start, end - start) is >= 0 and var box)
        {
            int key = box > start && text[box - 1] == EmojiStyle ? box - 2 : box - 1;
            if (key >= start && LengthAt(text, key) is > 0 and var length) yield return (key, length);
            start = box + 1;
        }
    }

    /// <summary>Draws the ones in the text with their own font.</summary>
    internal static void Show(FormattedText text)
    {
        foreach ((int start, int length) in In(text.Text)) text.SetFontFamily(Font, start, length);
    }

    /// <summary>One character that looks like it, for a control that has one font.</summary>
    internal static char Circled(char key) => key switch
    {
        '0' => '\u24EA',
        >= '1' and <= '9' => (char)('\u2460' + key - '1'),
        _ => key,
    };
}
