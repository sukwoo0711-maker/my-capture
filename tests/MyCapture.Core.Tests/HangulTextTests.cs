using System.Text;
using System.Text.Json;
using MyCapture.Core.Primitives;
using MyCapture.Core.Queue;
using MyCapture.Core.Serialization;
using Xunit;

namespace MyCapture.Core.Tests;

/// <summary>Korean written letter by letter, as in the file names of a Mac.</summary>
public sealed class HangulTextTests
{
    [Fact]
    public void EverySyllableIsPutTogether()
    {
        string syllables = string.Concat(Enumerable.Range('\uAC00', 11_172).Select(static code => (char)code));
        string letters = syllables.Normalize(NormalizationForm.FormD);
        Assert.True(letters.Length > 2 * syllables.Length);
        Assert.Equal(syllables, HangulText.Compose(letters));
    }

    [Theory]
    [InlineData("")]
    [InlineData("보고서.xlsx")]
    [InlineData("Re\u0301sume\u0301 1\uFE0F\u20E3 が ㄱㄴㅏ")]
    public void OtherTextIsTheSameString(string text) => Assert.Same(text, HangulText.Compose(text));

    [Theory]
    // Without a vowel, without an initial, and with the letters of an old word.
    [InlineData("\u1112", "\u1112")]
    [InlineData("\u1112\u1112\u1161", "\u1112하")]
    [InlineData("\u1161\u11AB", "\u1161\u11AB")]
    [InlineData("\u1112\u119E\u11AB", "\u1112\u119E\u11AB")]
    // A consonant after a syllable is either its end or the start of the next one.
    [InlineData("a\u1112\u1161\u11AB \u1100\u1173\u1105\u1175\u11B7.png", "a한 그림.png")]
    [InlineData("\u1112\u1161\u11AB\u11AB", "한\u11AB")]
    public void LettersThatMakeNoSyllableStay(string letters, string text) => Assert.Equal(text, HangulText.Compose(letters));

    [Fact]
    public void TheNamesOfACaptureHaveWholeSyllablesAlsoInAnOlderLibrary()
    {
        string file = "보고서.png".Normalize(NormalizationForm.FormD), window = (file + " - 사진").Normalize(NormalizationForm.FormD);
        var record = new CaptureRecord { Title = file, ImportedFileName = file, SourceWindowTitle = window };
        string saved = JsonSerializer.Serialize(record, JsonDefaults.Readable).Replace("보고서", file[..^4], StringComparison.Ordinal);
        Assert.Contains(file, saved, StringComparison.Ordinal);
        foreach (CaptureRecord shown in new[] { record, JsonSerializer.Deserialize<CaptureRecord>(saved, JsonDefaults.Readable)! })
        {
            Assert.Equal("보고서.png", shown.Title);
            Assert.Equal("보고서.png", shown.ImportedFileName);
            Assert.Equal("보고서.png - 사진", shown.SourceWindowTitle);
        }
        Assert.Null(JsonSerializer.Deserialize<CaptureRecord>(JsonSerializer.Serialize(new CaptureRecord(), JsonDefaults.Readable), JsonDefaults.Readable)!.ImportedFileName);
    }
}
