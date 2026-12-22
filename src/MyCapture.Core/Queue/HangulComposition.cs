namespace MyCapture.Core.Queue;

/// <summary>
/// What a Korean syllable that an input method is still composing can become. On the way to "사양" the box
/// reads "사", "상", "사야" and then "사양", so looking for each of these as written drops the capture and
/// brings it back with every key. Following the possible next keys instead only ever narrows the results.
/// </summary>
/// <remarks>
/// A syllable is one code point: 19 initials × 21 vowels × 28 finals from U+AC00, the last index being the final
/// consonant and 0 meaning none. Compound vowels (ㅗ → ㅘ ㅙ ㅚ) and compound finals (ㄹ → ㄺ … ㅀ) follow their
/// first part in that order, so each case below is one contiguous range.
/// </remarks>
public static class HangulComposition
{
    private const char First = '가';
    private const char Last = '힣';
    private const int Finals = 28;
    private const int Vowels = 21;

    // For each final: the final that stays when the next vowel takes the consonant along ("값" → "갑사"),
    // and the initial it becomes.
    private static ReadOnlySpan<sbyte> StayingFinal => [0, 0, 0, 1, 0, 4, 4, 0, 0, 8, 8, 8, 8, 8, 8, 8, 0, 0, 17, 0, 0, 0, 0, 0, 0, 0, 0, 0];
    private static ReadOnlySpan<sbyte> MovedInitial => [-1, 0, 1, 9, 2, 12, 18, 3, 5, 0, 6, 7, 9, 16, 17, 18, 6, 7, 9, 9, 10, 11, 12, 14, 15, 16, 17, 18];

    public static bool IsSyllable(char character) => character is >= First and <= Last;

    /// <summary>A consonant or a vowel on its own (U+3131–U+3163), which is not part of a word yet.</summary>
    public static bool IsJamo(char character) => character is >= 'ㄱ' and <= 'ㅣ';

    /// <summary>
    /// True when <paramref name="text"/> holds <paramref name="word"/>, or what it can still turn into while its
    /// last syllable is being composed. The rest of the word is compared ignoring case.
    /// </summary>
    public static bool Contains(string text, string word)
    {
        ReadOnlySpan<char> before = word.AsSpan(0, word.Length - 1);
        char syllable = word[^1];
        int code = syllable - First;
        int final = code % Finals;
        // An open syllable can take any final consonant, and its vowel can grow into a compound one.
        int reach = final == 0 ? Finals * CompoundVowels(code / Finals % Vowels) : CompoundFinals(final);
        char open = (char)(syllable - final + StayingFinal[final]);
        int next = MovedInitial[final];
        for (int at = 0; at + before.Length < text.Length; at++)
        {
            if (before.Length > 0)
            {
                int found = text.AsSpan(at).IndexOf(before, StringComparison.OrdinalIgnoreCase);
                if (found < 0) return false;
                at += found;
                if (at + before.Length >= text.Length) return false;
            }
            char candidate = text[at + before.Length];
            if ((uint)(candidate - syllable) < (uint)reach) return true;
            if (next >= 0 && candidate == open && at + word.Length < text.Length
                && Initial(text[at + word.Length]) == next) return true;
        }
        return false;
    }

    private static int Initial(char character) =>
        IsSyllable(character) ? (character - First) / (Vowels * Finals) : -1;

    private static int CompoundVowels(int vowel) => vowel switch
    {
        8 or 13 => 4, // ㅗ, ㅜ
        18 => 2,      // ㅡ
        _ => 1,
    };

    private static int CompoundFinals(int final) => final switch
    {
        1 or 4 => 3, // ㄱ, ㄴ
        8 => 8,      // ㄹ
        17 => 2,     // ㅂ
        _ => 1,
    };
}
