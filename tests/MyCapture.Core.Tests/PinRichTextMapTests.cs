using System.Text;
using MyCapture.Core.Pin;
using Xunit;

namespace MyCapture.Core.Tests;

/// <summary>Where the words of a formatted pin are in its plain text, and the words a translation puts in their place.</summary>
public sealed class PinRichTextMapTests
{
    private const PinRichTextStyle Bold = PinRichTextStyle.Bold;

    public static TheoryData<PinHtmlSample> RichSamples => new(PinHtmlSamples.Rich);

    private static PinRichBlock Paragraph(params PinRichRun[] runs) => new(PinRichBlockKind.Paragraph, runs);

    private static PinRichDocument Read(PinHtmlSample sample) => PinHtmlReader.Read(sample.Html, sample.Text, PinHtmlSamples.IsInstalled)!;

    private static PinRichDocument ReadHtml(string html, string text) => PinHtmlReader.Read(PinHtmlSamples.Clipboard(html), text, PinHtmlSamples.IsInstalled)!;

    /// <summary>Each part as "label|text", with "code " before code and "cell " before a cell.</summary>
    private static string[] Parts(PinRichDocument document, string text) => [.. PinRichTextMap.Of(document, text)!.Parts.Select(part =>
        (part.IsCode ? "code " : string.Empty) + (part.IsCell ? "cell " : string.Empty)
        + (part.Lead > part.Start ? text[part.Start..part.Lead] + "|" : string.Empty) + text[part.Lead..part.End].Trim().Replace("\r\n", "/", StringComparison.Ordinal))];

    private static PinRichDocument? Replace(PinRichDocument document, string text, params (string From, string To)[] words) =>
        PinRichTextMap.Of(document, text)!.Replace([.. words.Select(word =>
            new PinTextReplacement(text.IndexOf(word.From, StringComparison.Ordinal), word.From.Length, word.To))]);

    private static string Runs(PinRichDocument document, int block = 0) => string.Join(' ', document.Blocks[block].Runs.Select(static run =>
        "[" + run.Text.Replace("\n", "/", StringComparison.Ordinal) + (run.Style == 0 ? string.Empty : ":" + run.Style)
        + (run.Link is null ? string.Empty : ":link") + (run.Color is null ? string.Empty : ":" + run.Color) + "]"));

    [Fact]
    public void Parts_AreTheParagraphsItemsCellsAndCodeWithoutTheirMarkers()
    {
        const string text = "Install the tool\r\n\r\n1. Open the page.\r\n2. Note: Save first.\r\n\r\nnpm install\r\nnpm start\r\n\r\nStep\tTime\r\nRead the file\t0.4 s\r\n";
        PinRichDocument document = ReadHtml("<h2>Install the tool</h2><ol><li>Open the page.</li><li><b>Note:</b> Save first.</li></ol><pre>npm install\nnpm start</pre>"
            + "<table><tr><th>Step</th><th>Time</th></tr><tr><td>Read the file</td><td>0.4 s</td></tr></table>", text);
        Assert.Equal(["Install the tool", "Open the page.", "Note:|Save first.", "code npm install/npm start", "cell Step", "cell Time", "cell Read the file", "cell 0.4 s"], Parts(document, text));
    }

    [Theory]
    [InlineData("a.\tOpen the valve\r\nb.\tRead the gauge")]
    [InlineData("Open the valve\r\nRead the gauge")]
    public void AListInACell_IsLinesOfTheirOwnThatKeepTheirMarkers(string list)
    {
        string text = "Step\tWork\r\nFirst\t" + list + "\r\n";
        PinRichDocument document = ReadHtml("<table><tr><td>Step</td><td>Work</td></tr><tr><td>First</td><td><ol type=a><li>Open the valve</li><li>Read the gauge</li></ol></td></tr></table>", text);
        Assert.Equal(["cell Step", "cell Work", "cell First", "cell Open the valve", "cell Read the gauge"], Parts(document, text));
        PinRichDocument translated = Replace(document, text, ("Open the valve", "밸브 열기"), ("Read the gauge", "압력계 읽기"))!;
        Assert.Equal("a. 밸브 열기\nb. 압력계 읽기", string.Concat(translated.OnlyTable!.Rows[1].Cells[1].Runs.Select(static run => run.Text)));
        Assert.True(translated.MatchesOriginalText(text.Replace("Open the valve", "밸브 열기", StringComparison.Ordinal).Replace("Read the gauge", "압력계 읽기", StringComparison.Ordinal)));
    }

    [Fact]
    public void Lines_AreApartOnlyWhereTheirLookChanges()
    {
        const string text = "Meeting\r\nPlease read the plan\r\nbefore the meeting.\r\n\r\nPlace: Second floor\r\nTime: Three";
        PinRichDocument document = ReadHtml("<p><b>Meeting</b><br>Please read the plan<br>before the meeting.</p><p><b>Place:</b> Second floor<br><b>Time:</b> Three</p>", text);
        Assert.Equal(["Meeting", "Please read the plan/before the meeting.", "Place:|Second floor", "Time:|Three"], Parts(document, text));
    }

    [Theory]
    [InlineData("Note:", " Save first.", "Note:|Save first.")]
    [InlineData("Note", ": Save first.", "Note|: Save first.")]
    [InlineData("Note", " \u2013 Save first.", "Note|\u2013 Save first.")]
    [InlineData("Save first.", " Then close it.", "Save first.|Then close it.")]
    [InlineData("Save", " the file first.", "Save the file first.")]
    [InlineData("A bold sentence that is much too long to be taken for a label:", " and more.", "A bold sentence that is much too long to be taken for a label: and more.")]
    public void ALabel_IsApartFromTheTextAfterIt(string first, string second, string expected)
    {
        var document = new PinRichDocument([Paragraph(new PinRichRun(first) { Style = Bold }, new PinRichRun(second))]);
        Assert.Equal([expected], Parts(document, first + second));
    }

    [Fact]
    public void AnAbbreviationBeforeABoldWord_IsNoSentence()
    {
        var document = new PinRichDocument([Paragraph(new PinRichRun("See Fig. "), new PinRichRun("3") { Style = Bold })]);
        Assert.Equal(["See Fig. 3"], Parts(document, "See Fig. 3"));
    }

    [Theory]
    [MemberData(nameof(RichSamples))]
    public void EverySample_ShowsTheTextThatTakesThePlaceOfItsOwn(PinHtmlSample sample)
    {
        PinRichDocument document = Read(sample);
        PinRichTextMap map = PinRichTextMap.Of(document, sample.Text)!;
        Assert.NotEmpty(map.Parts);
        var replacements = new List<PinTextReplacement>();
        var output = new StringBuilder();
        int end = 0;
        foreach (PinRichTextMap.Part part in map.Parts)
        {
            Assert.True(part.Start >= end && part.Lead >= part.Start && part.End > part.Lead, part.ToString());
            Assert.False(char.IsWhiteSpace(sample.Text[part.Start]) || char.IsWhiteSpace(sample.Text[part.End - 1]), part.ToString());
            string text = part.IsCode ? sample.Text[part.Start..part.End] : "글 " + replacements.Count;
            if (!part.IsCode) replacements.Add(new(part.Start, part.End - part.Start, text));
            output.Append(sample.Text, end, part.Start - end).Append(text);
            end = part.End;
        }
        output.Append(sample.Text, end, sample.Text.Length - end);

        PinRichDocument? replaced = map.Replace(replacements);
        Assert.NotNull(replaced);
        Assert.True(replaced.MatchesOriginalText(output.ToString()), PinHtmlSamples.Describe(replaced));
        Assert.Equal(document.Blocks.Select(static block => (block.Kind, block.Level, block.Marker, block.Indent, block.Quote, block.Background)),
            replaced.Blocks.Select(static block => (block.Kind, block.Level, block.Marker, block.Indent, block.Quote, block.Background)));
        Assert.Equal((document.Background, document.Foreground, document.FontFamily, document.FontSizeDip),
            (replaced.Background, replaced.Foreground, replaced.FontFamily, replaced.FontSizeDip));
    }

    [Fact]
    public void ReplacedText_TakesTheLookOfTheWholeAndNotOfAFewWords()
    {
        var document = new PinRichDocument(
        [
            Paragraph(new PinRichRun("Choose "), new PinRichRun("what a pin shows") { Style = Bold }, new PinRichRun(".")),
            Paragraph(new PinRichRun("Choose what a pin shows") { Style = Bold }, new PinRichRun(".")),
            Paragraph(new PinRichRun("Open "), new PinRichRun("the installation guide for this computer") { Link = "https://example.com/", Style = PinRichTextStyle.Underline }),
        ]);
        const string text = "Choose what a pin shows.\nChoose what a pin shows.\nOpen the installation guide for this computer";
        string[] lines = text.Split('\n');
        PinRichDocument replaced = PinRichTextMap.Of(document, text)!.Replace(
        [
            new(0, lines[0].Length, "표시할 내용을 선택합니다."), new(lines[0].Length + 1, lines[1].Length, "표시할 내용을 선택합니다."),
            new(lines[0].Length + lines[1].Length + 2, lines[2].Length, "이 컴퓨터의 설치 안내서를 엽니다."),
        ])!;
        Assert.Equal("[표시할 내용을 선택합니다.]", Runs(replaced, 0));
        Assert.Equal("[표시할 내용을 선택합니다.:Bold]", Runs(replaced, 1));
        Assert.Equal("[이 컴퓨터의 설치 안내서를 엽니다.:Underline:link]", Runs(replaced, 2));
    }

    [Fact]
    public void NamesNumbersAndCodeInBothTexts_KeepTheirLook()
    {
        var code = new PinRichRun("npm install") { Style = PinRichTextStyle.Monospace };
        var document = new PinRichDocument([Paragraph(new PinRichRun("Run "), code, new PinRichRun(" in "), new PinRichRun("3") { Style = Bold }, new PinRichRun(" of 30 folders."))]);
        const string text = "Run npm install in 3 of 30 folders.";
        Assert.Equal("[폴더 30개 가운데 ] [3:Bold] [개에서 ] [npm install:Monospace] [을 실행합니다.]",
            Runs(Replace(document, text, (text, "폴더 30개 가운데 3개에서 npm install을 실행합니다."))!));
    }

    [Fact]
    public void ALabelAndItsText_KeepTheirOwnLooks()
    {
        var document = new PinRichDocument([Paragraph(new PinRichRun("Note:") { Style = Bold }, new PinRichRun(" Save first.\nThen close it."))]);
        Assert.Equal("[참고::Bold] [ ] [먼저 저장합니다.] [/Then close it.]",
            Runs(Replace(document, "Note: Save first.\r\nThen close it.", ("Note:", "참고:"), ("Save first.", "먼저 저장합니다."))!));
    }

    [Fact]
    public void AnotherText_HasNoMap()
    {
        var document = new PinRichDocument([Paragraph(new PinRichRun("Save first."))]);
        Assert.Null(PinRichTextMap.Of(document, "Save it first."));
        Assert.Null(PinRichTextMap.Of(document, "Save first. Then close it."));
    }

    [Fact]
    public void ReplacementsThatDoNotFit_GiveNoDocument()
    {
        var document = new PinRichDocument([Paragraph(new PinRichRun("Save first."))]);
        PinRichTextMap map = PinRichTextMap.Of(document, "Save first.\r\n")!;
        Assert.Null(map.Replace([new(40, 4, "글")]));
        Assert.Null(map.Replace([new(0, 11, new string('가', PinRichDocument.MaxTextLength + 1))]));
        Assert.Same(document.Blocks[0].Runs[0], map.Replace([])!.Blocks[0].Runs[0]);
    }
}
