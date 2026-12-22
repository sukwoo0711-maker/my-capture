using MyCapture.Core.Queue;
using Xunit;

namespace MyCapture.Core.Tests;

public sealed class HangulCompositionTests
{
    private const string Initials = "ㄱㄲㄴㄷㄸㄹㅁㅂㅃㅅㅆㅇㅈㅉㅊㅋㅌㅍㅎ";
    private static readonly string[] Vowels = ["ㅏ", "ㅐ", "ㅑ", "ㅒ", "ㅓ", "ㅔ", "ㅕ", "ㅖ", "ㅗ", "ㅗㅏ", "ㅗㅐ", "ㅗㅣ", "ㅛ",
        "ㅜ", "ㅜㅓ", "ㅜㅔ", "ㅜㅣ", "ㅠ", "ㅡ", "ㅡㅣ", "ㅣ"];
    private static readonly string[] Finals = ["", "ㄱ", "ㄲ", "ㄱㅅ", "ㄴ", "ㄴㅈ", "ㄴㅎ", "ㄷ", "ㄹ", "ㄹㄱ", "ㄹㅁ", "ㄹㅂ", "ㄹㅅ",
        "ㄹㅌ", "ㄹㅍ", "ㄹㅎ", "ㅁ", "ㅂ", "ㅂㅅ", "ㅅ", "ㅆ", "ㅇ", "ㅈ", "ㅊ", "ㅋ", "ㅌ", "ㅍ", "ㅎ"];

    private static readonly string[] Titles =
    [
        "사양", "사용자 설명서", "상세 설계", "사과", "사내 공지", "산출물", "값어치", "갑사", "닭갈비", "달걀", "다리", "회계 검토", "회의록",
        "외환", "읽기", "일기", "앉다", "않아", "없음", "업소", "과일", "고양이", "권한", "구름", "흙", "흐름", "의사", "꽃", "깎기", "있다",
        "떡볶이", "안녕하세요", "웨이브", "핥다", "읊다", "삶", "넓이", "잃다", "넋두리", "report 사양",
    ];

    [Fact]
    public void EveryStateOfTypingAWordFindsIt_AndTheResultsOnlyNarrow()
    {
        foreach (string word in Titles)
        {
            string[]? before = null;
            foreach ((string text, int composing) in Typing(word))
            {
                CaptureSearchQuery query = CaptureSearchQuery.Parse(text, composing);
                string[] found = Titles.Where(title => query.IsMatch(new CaptureRecord { Title = title })).ToArray();
                Assert.True(found.Contains(word), $"\"{text}\" on the way to \"{word}\" does not find it.");
                Assert.True(before is null || found.All(before.Contains),
                    $"\"{text}\" on the way to \"{word}\" brings back {string.Join(", ", found.Except(before ?? []))}.");
                before = found;
            }
        }
    }

    [Theory]
    [InlineData("사", "새 문서", false)]
    [InlineData("사", "싸움", false)]
    [InlineData("상", "사양", true)]
    [InlineData("상", "사용자", true)]
    [InlineData("상", "사과", false)]
    [InlineData("상", "사", false)]
    [InlineData("상", "상자", true)]
    [InlineData("값", "갑자기", false)]
    [InlineData("값", "값", true)]
    [InlineData("고", "괴물", true)]
    [InlineData("고", "구름", false)]
    [InlineData("보고", "보관", true)]
    [InlineData("보고", "보", false)]
    [InlineData("API 상", "api 사양", true)]
    [InlineData("보보상", "보보보사양", true)]
    public void AComposedSyllableStandsForWhatItCanBecome(string word, string text, bool expected) =>
        Assert.Equal(expected, HangulComposition.Contains(text, word));

    [Fact]
    public void OnlyTheWordBeingComposedIsLoose()
    {
        CaptureSearchQuery query = CaptureSearchQuery.Parse("상 -제목:\"검토 상\" 상", 10);
        Assert.Equal([false, true, false], query.Tokens.Select(token => token.IsComposing));
        Assert.True(query.IsComposing);
        Assert.False(CaptureSearchQuery.Parse("상").IsComposing);
        Assert.False(CaptureSearchQuery.Parse("상").IsMatch(new CaptureRecord { Title = "사양" }));
        Assert.True(CaptureSearchQuery.Parse("상", 0).IsMatch(new CaptureRecord { Title = "사양" }));
        // Latin letters and lone consonants are never a syllable in progress.
        Assert.False(CaptureSearchQuery.Parse("report", 5).IsComposing);
        Assert.False(CaptureSearchQuery.Parse("사ㄸ", 1).IsComposing);

        // Every field that is compared as text follows the syllable; an exclusion does too.
        Assert.True(CaptureSearchQuery.Parse("태그:상", 3).IsMatch(new CaptureRecord { Tags = "사용자" }));
        Assert.True(CaptureSearchQuery.Parse("상", 0).IsMatch(new CaptureRecord { OcrText = "제품 사양 안내" }));
        Assert.False(CaptureSearchQuery.Parse("-상", 1).IsMatch(new CaptureRecord { Title = "사양" }));
        // A numbered folder name is on the card and matches while it is composed too.
        Assert.True(CaptureSearchQuery.Parse("회으", 1).IsMatch(new CaptureRecord(), exportFileName: "회의록01.png"));
    }

    /// <summary>
    /// The states a two-set Korean keyboard goes through while <paramref name="word"/> is typed: the text and the
    /// syllable in composition. A lone consonant is left out, as the search box leaves it out.
    /// </summary>
    private static IEnumerable<(string Text, int Composing)> Typing(string word)
    {
        string done = string.Empty;
        foreach (char character in word)
        {
            if (!HangulComposition.IsSyllable(character))
            {
                yield return (done += character, -1);
                continue;
            }
            int code = character - '가', initial = code / 588, vowel = code / 28 % 21, final = code % 28;
            if (done.Length > 0 && HangulComposition.IsSyllable(done[^1]))
            {
                // The consonant first joins the syllable before it when it can, and starts one of its own otherwise.
                int last = (done[^1] - '가') % 28;
                int joined = Array.IndexOf(Finals, Finals[last] + Initials[initial]);
                yield return joined > 0 ? (done[..^1] + (char)(done[^1] - last + joined), done.Length - 1) : (done, -1);
            }
            for (int keys = 1; keys <= Vowels[vowel].Length; keys++)
                yield return (done + Syllable(initial, Array.IndexOf(Vowels, Vowels[vowel][..keys]), 0), done.Length);
            for (int keys = 1; keys <= Finals[final].Length; keys++)
                yield return (done + Syllable(initial, vowel, Array.IndexOf(Finals, Finals[final][..keys])), done.Length);
            done += character;
        }
        yield return (done, -1);
    }

    private static char Syllable(int initial, int vowel, int final) => (char)('가' + (initial * 21 + vowel) * 28 + final);
}
