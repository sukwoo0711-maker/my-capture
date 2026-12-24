using MyCapture.Core.Pin;
using MyCapture.Core.Themes;
using Xunit;

namespace MyCapture.Core.Tests;

public sealed class PinHtmlReaderTests
{
    private static PinRichDocument? Read(string html, string text) => PinHtmlReader.Read(html, text, PinHtmlSamples.IsInstalled);

    private static string Describe(string html, string text) =>
        Read(html, text) is { } document ? PinHtmlSamples.Describe(document).TrimEnd('\n') : "none";

    public static TheoryData<string> RichSamples => new(PinHtmlSamples.Rich.Select(static sample => sample.Name));

    private static PinHtmlSample Sample(string name) => PinHtmlSamples.Rich.Single(sample => sample.Name == name);

    [Fact]
    public void WebArticle_KeepsHeadingsInlineCodeNotesListsAndLinks() => AssertSample(PinHtmlSamples.WebArticle, "#FFFFFF", "#161616", 16, "Segoe UI", """
        h2: 포커스와 활성화
        창이 활성화되면 시스템은 {m/#F2F2F2x0.85|WM_ACTIVATE} 메시지를 보냅니다. 이때 {b|wParam의 하위 단어}가 활성 상태를 나타냅니다.
        (#EFF6FC) {b#004378|참고}
        (#EFF6FC) 다른 스레드의 창에 {m/#F2F2F2x0.85|SetFocus}를 호출하지 마십시오.
        확인할 순서는 다음과 같습니다.
        1. 활성 창의 스레드를 확인합니다.
        2. 포커스를 가진 컨트롤을 저장합니다.
        3. 창이 다시 활성화되면 저장한 컨트롤에 포커스를 돌려줍니다.
        자세한 내용은 {u#0065B3@|창 메시지}를 참조하십시오.
        """);

    [Fact]
    public void GitHubInDarkTheme_KeepsTheDarkPageCodeAndTasks() => AssertSample(PinHtmlSamples.GitHubDark, "#0D1117", "#F0F6FC", 16, "Segoe UI", """
        h2: Installation
        Install the package from NuGet. It needs {b|.NET 10} or later and runs on {m/#1F232Ax0.85|win-x64} only.
        code: (#151B23) {x0.85|dotnet add package Sample.Capture --version 2.4.0\ndotnet build -c Release   }{#9198A1x0.85|# about 40 s}
        Before you start:
        * Read {u#4493F8@|the guide}
        [x] Turn off the old service
        [ ] Copy {m/#1F232Ax0.85|settings.json} to the new folder
        """);

    [Fact]
    public void ChatAnswer_KeepsItsCodeBlockAndLeavesOutTheButtons() => AssertSample(PinHtmlSamples.ChatAnswer, "#FFFFFF", "#0D0D0D", 16, null, """
        두 방법의 차이는 {b|언제 다시 그리느냐}입니다. 창 크기가 자주 바뀌면 {m/#ECECECx0.88|Measure()}를 매번 부르는 쪽이 느립니다.
        h3: 1. 캐시를 쓰는 방법
        * 처음 한 번만 폭을 잽니다.
        * 글자가 바뀌면 {m/#ECECECx0.88|_cache}를 비웁니다.
        * 그릴 때는 저장한 값만 읽습니다.
        code: (#F9F9F9) {#5D5D5Dx0.75|csharp\n}{#0000FFx0.88|if}{x0.88| (_cache }{#0000FFx0.88|is}{x0.88| }{#A31515x0.88|null}{x0.88|)\n    _cache = Measure(text);\n}{#0000FFx0.88|return}{x0.88| _cache.Value;}
        h3: 2. 고르는 기준
        글이 자주 바뀌는 화면이라면 {i|캐시가 도움이 되지 않습니다}.
        """);

    [Fact]
    public void Notion_KeepsNestedListsAndHighlights() => AssertSample(PinHtmlSamples.NotionPage, "#FFFFFF", "#2C2C2B", 16, "Segoe UI", """
        h3: 이번 주 할 일
        * 배송지 변경 요청 {b|3건} 처리
          * 담당: 물류팀
          * 마감: {#CD3C3A|수요일}
        * 환불 규정 문구 검토
        * {/#FBF3DB|금요일까지} 재고 조사
        """);

    [Fact]
    public void Confluence_KeepsTheTableBetweenItsParagraphs() => AssertSample(PinHtmlSamples.ConfluencePage, "#FFFFFF", "#292A2E", 16, "Segoe UI", """
        h2: 배포 절차
        운영 반영은 매주 {b|목요일 오후}에 진행합니다. 담당자가 없으면 다음 주로 미룹니다.
        table:
         | !(#F0F1F2)단계 | !(#F0F1F2)담당 | !(#F0F1F2)걸리는 시간 |
         | 패키지 확인\n• 서명\n• 해시 | 김하늘 | 15분 |
         | 스테이징 반영 | 이도윤 | 40분 |
         | 운영 반영 | 박서준 | (#FDE69E)1시간 20분 |
        문제가 생기면 {m/#F0F1F2x0.88|#release} 채널에 먼저 알립니다.
        """);

    [Fact]
    public void Slack_KeepsLinesOfOneMessageTogetherAndGivesItsItemsTheirMarkers() => AssertSample(PinHtmlSamples.SlackMessage, "#F8F8F8", "#1D1C1D", 15, null, """
        {b|결제 서버} 배포 끝났습니다 {#6F6E6Fx0.85|:tada:}\n재시작은 {m#C01343/#EFEFEFx0.8|systemctl restart pay} 로 해 주세요. {s|로그는 오늘 안에 정리합니다.\n}확인한 것
        * 카드 승인 12건
        * 부분 취소 2건
        """);

    [Fact]
    public void Word_ReadsItsStyleSheetListParagraphsAndSymbols() => AssertSample(PinHtmlSamples.WordDocument, "#FFFFFF", "#000000", 13.33, "맑은 고딕", """
        h1: 1. 점검 절차
        이 문서는 {b|현장 점검} 절차를 정리한 것입니다. 점검은 {/#FFFF00|두 사람이 함께} 진행하며, 기록은 {#C00000|당일에} 제출합니다.
        1. 전원을 차단하고 표지판을 세웁니다.
        2. 밸브를 잠급니다. ({b|반드시 잔압 확인})
          * 압력계가 0을 가리키는지 봅니다.
          * 배수 밸브를 엽니다.
        3. 이상이 있으면 담당자 → 관리자 순서로 알립니다.
        table:
         | (#D9E2F3){b|항목} | (#D9E2F3){b|기준} |
         | 압력 | 0.2 MPa 이하 |
         | 온도 | 60 ℃ 이하 |
        """);

    [Theory]
    // A note and a comment, whose numbers, list and texts are only in the HTML.
    [InlineData("<p class=MsoNormal>매출은 <b>12%<a style='mso-footnote-id:\r\nftn1' href=\"#_ftn1\" name=\"_ftnref1\" title=\"\"><span class=MsoFootnoteReference><span\r\nstyle='mso-special-character:footnote'><![if !supportFootnotes]><span\r\nclass=MsoFootnoteReference><span lang=EN-US>[1]</span></span><![endif]></span></span></a></b> 늘었습니다.</p>"
        + "\r\n\r\n<p class=MsoNormal><a style='mso-comment-reference:민지_1;mso-comment-date:20261224T0619'>환율\r\n효과</a><span class=MsoCommentReference><span lang=EN-US><![if !supportAnnotations]><a\r\nclass=msocomanchor id=\"_anchor_1\" href=\"#_msocom_1\"><font face=\"맑은 고딕\">[민지1]</font></a><![endif]><span\r\nstyle='mso-special-character:comment'>&nbsp;</span></span></span>를 빼면 8%입니다.</p>"
        + "\r\n\r\n<div style='mso-element:footnote-list'><![if !supportFootnotes]><br clear=all>\r\n\r\n<hr align=left size=1 width=\"33%\">\r\n\r\n<![endif]>\r\n\r\n<div style='mso-element:footnote' id=ftn1>\r\n\r\n<p class=MsoFootnoteText>부가세 제외</p>\r\n\r\n</div>\r\n\r\n</div>"
        + "\r\n\r\n<div style='mso-element:comment-list'><![if !supportAnnotations]>\r\n\r\n<hr class=msocomoff align=left size=1 width=\"33%\">\r\n\r\n<![endif]>\r\n\r\n<div style='mso-element:comment'><![if !supportAnnotations]>\r\n\r\n<div id=\"_com_1\" class=msocomtxt><![endif]>\r\n\r\n<p class=MsoCommentText>근거 자료 확인</p>\r\n\r\n<![if !supportAnnotations]></div>\r\n\r\n<![endif]></div>\r\n\r\n</div>",
        "매출은 12% 늘었습니다.\r\n환율 효과를 빼면 8%입니다.\r\n", "매출은 {b|12%} 늘었습니다.\n환율 효과를 빼면 8%입니다.")]
    [InlineData("<p>자세한 수치는 <b>부록<span style='mso-special-character:\r\nfootnote'><![if !supportFootnotes]><span>[i]</span><![endif]></span></b>에 있습니다.</p>"
        + "<div style='mso-element:endnote-list'><![if !supportEndnotes]><br clear=all><hr><![endif]><div style='mso-element:endnote' id=edn1><p>부록 2쪽</p></div></div>",
        "자세한 수치는 부록에 있습니다.\r\n", "자세한 수치는 {b|부록}에 있습니다.")]
    // The row that keeps the columns of merged cells in place.
    [InlineData("<table><tr><td colspan=2><b>합계</b></td></tr><tr><td>가</td><td>나</td></tr><![if !supportMisalignedColumns]><tr height=0><td width=64></td><td width=80></td></tr><![endif]></table>",
        "합계\r\n가\t나\r\n", "table:\n | [2x1]{b|합계} |\n | 가 | 나 |")]
    // A condition that never ends hides nothing.
    [InlineData("<p>앞 <b>글</b><![if !supportFootnotes]> 뒤 글</p>", "앞 글 뒤 글", "앞 {b|글} 뒤 글")]
    public void Word_LeavesOutWhatStandsInForItsNotes(string html, string text, string expected) => Assert.Equal(expected, Describe(html, text));

    [Theory]
    // A line of a table of contents.
    [InlineData("<p class=MsoToc1 style='tab-stops:right dotted 450.8pt'>개요<span lang=EN-US><span style='mso-tab-count:1 dotted'>....................... </span></span><b>1</b></p>", "개요\t1\r\n", "개요    {b|1}")]
    [InlineData("<p>이름:<span style='mso-tab-count:1'>\u00A0\u00A0 </span><b>김민지</b></p>", "이름:\t김민지\r\n", "이름:   {b|김민지}")]
    // A page that shows small capitals keeps its letters as they were typed.
    [InlineData("<p><span style='font-variant:small-caps'>Chapter</span> <b>one</b></p>", "CHAPTER one\r\n", "CHAPTER {b|one}")]
    [InlineData("<p><span style='font-variant:small-caps'>Chapter</span> <b>one</b></p>", "Chapter one\r\n", "Chapter {b|one}")]
    public void Word_ReadsFilledTabsAndSmallCapitalsAsItCopiesThem(string html, string text, string expected) => Assert.Equal(expected, Describe(html, text));

    [Fact]
    public void Outlook_KeepsItsLinesAndEmptyLines() => AssertSample(PinHtmlSamples.OutlookMail, "#FFFFFF", "#000000", 14.67, "맑은 고딕", """
        안녕하세요, 구매팀 정민재입니다.\n\n요청하신 견적을 첨부합니다. 금액은 {b|부가세 별도}이며, {b#FF0000|1월 9일까지} 유효합니다.\n\n{b|확인하실 내용\n}- 수량 변경 시 단가가 달라집니다\n- 납품은 발주 후 10일입니다\n\n문의: {u@|https://example.com/quote\n\n}감사합니다.\n정민재 드림
        """);

    [Fact]
    public void GoogleDocs_IgnoresItsBoldWrapper() => AssertSample(PinHtmlSamples.GoogleDocs, "#FFFFFF", "#000000", 14.67, "Arial", """
        h1: Trip checklist
        Everything has to fit in {b|one cabin bag}.\nWe leave at {u|6:40} from platform 3.
        h2: Packing
        * Passport and tickets
        * Plug adapter
          * Type G, two of them
        * Rain jacket
        """);

    [Fact]
    public void Firefox_ReadsElementsWithoutStyles() => AssertSample(PinHtmlSamples.Firefox, "#FFFFFF", "#000000", 16, null, """
        h2: Release notes
        This version fixes {b|two crashes} and adds one setting.
        * Opening a folder with 10,000 files no longer freezes the list
        * The preview keeps its zoom
        Use {m/#F5F5F5|Settings > Advanced} to turn it off. See {u@|the full list}.
        """);

    [Fact]
    public void News_ShowsThePhotosDescriptionAsACaption() => AssertSample(PinHtmlSamples.NewsArticle, "#FFFFFF", "#333333", 18, "Malgun Gothic", """
        h1: 새 도서관, 밤 10시까지 연다
        {#777777x0.78|이서연 기자 2026.12.21 09:30}
        {#7F7F7Fx0.85|지난달 문을 연 시립 도서관\n}{#777777x0.78|지난달 문을 연 시립 도서관. 시청 제공}
        시립 도서관이 내년 1월부터 평일 운영 시간을 밤 10시까지 늘린다. 주말에는 지금처럼 오후 6시에 닫는다.
        도서관 관계자는 "퇴근 뒤에 찾는 시민이 많아 시간을 늘리기로 했다"고 말했다.
        """);

    [Fact]
    public void LightTextWithoutABackground_WasOnADarkPage() => AssertSample(PinHtmlSamples.DarkChat, "#1E1E1E", "#DBDEE1", 16, null, """
        빌드가 또 깨졌어요\n어제 올린 {b|설정} 때문인 것 같아요. 확인하고 다시 말씀드릴게요
        """);

    [Fact]
    public void Encyclopedia_KeepsSmallTextBelowAndAboveTheLine() => AssertSample(PinHtmlSamples.Encyclopedia, "#FFFFFF", "#202122", 14, null, """
        {b|물}({b|H}{b_|2}{b|O})은 {#3366CC@|산소}와 {#3366CC@|수소}가 결합한 화합물이다.{^#3366CC@|[1]} 1기압에서 100 °C에 끓는다.
        """);

    [Fact]
    public void Teams_KeepsItsNumbers() => AssertSample(PinHtmlSamples.TeamsMessage, "#FFFFFF", "#242424", 14, "Segoe UI", """
        내일 점검 순서입니다.
        1. 09:30 서버 백업
        2. 10:00 업데이트 {b|적용}
        끝나면 이 채팅에 남기겠습니다.
        """);

    [Fact]
    public void Hancom_ReadsItsQuotedWeightsAndAlignment() => AssertSample(PinHtmlSamples.HancomDocument, "#FFFFFF", "#000000", 13.33, null, """
        (Center) {bx1.6|안전 교육 결과}
        교육은 {b|12월 18일}에 진행했으며, {u|참석하지 못한 사람}은 따로 안내한다.
        table:
         | ^{b|구분} | ^{b|인원} |
         | 참석 | >42명 |
         | 불참 | >3명 |
        문의: 안전관리팀
        """);

    [Fact]
    public void TablesAlone_KeepTheLookOfTheirCells()
    {
        PinRichDocument web = Read(PinHtmlSamples.WebTable.Html, PinHtmlSamples.WebTable.Text)!;
        Assert.NotNull(web.OnlyTable);
        Assert.Equal("""
            table:
             | !<(#F3F4F6)기능 | !>(#F3F4F6)무료 | !>(#F3F4F6)팀 |
             | 저장 공간 | >5 GB | >{b#2563EB|1 TB} |
             | 사용자 | >1명 | >{b#2563EB|제한 없음} |
             | 기록 보관 | >30일 | >{b#2563EB|1년} |
            """.ReplaceLineEndings("\n"), PinHtmlSamples.Describe(web).TrimEnd('\n'));

        PinRichDocument excel = Read(PinHtmlSamples.ExcelTable.Html, PinHtmlSamples.ExcelTable.Text)!;
        // Excel writes "monospace" after its Korean fonts, which are not.
        Assert.Equal("맑은 고딕", excel.FontFamily);
        Assert.Equal("""
            table:
             | ^(#D9E1F2){b|품목} | ^(#D9E1F2){b|수량} | ^(#D9E1F2){b|단가} |
             | 27형 모니터 | >4 | >389,000 |
             | 기계식 키보드 | >6 | >129,000 |
            """.ReplaceLineEndings("\n"), PinHtmlSamples.Describe(excel).TrimEnd('\n'));

        PinRichDocument sheet = Read(PinHtmlSamples.GoogleSheet.Html, PinHtmlSamples.GoogleSheet.Text)!;
        Assert.Contains("(#434343){b#FFFFFF|Item} | ^(#434343){b#FFFFFF|Qty}", PinHtmlSamples.Describe(sheet), StringComparison.Ordinal);
        Assert.Contains(">(#FFF2CC){b|113.90}", PinHtmlSamples.Describe(sheet), StringComparison.Ordinal);
    }

    private static void AssertSample(PinHtmlSample sample, string background, string foreground, double size, string? family, string expected)
    {
        PinRichDocument? document = Read(sample.Html, sample.Text);
        Assert.NotNull(document);
        Assert.Equal(expected.ReplaceLineEndings("\n"), PinHtmlSamples.Describe(document).TrimEnd('\n'));
        Assert.Equal((background, foreground, size, family), (document.Background, document.Foreground, document.FontSizeDip, document.FontFamily));
        Assert.True(document.HasFormatting);
        Assert.Null(document.OnlyTable);
        Assert.True(document.MatchesOriginalText(sample.Text));
    }

    [Theory]
    [MemberData(nameof(RichSamples))]
    public void TextThatDiffersFromThePlainText_GivesNoDocument(string name)
    {
        PinHtmlSample sample = Sample(name);
        Assert.Null(Read(sample.Html, sample.Text + "\r\n덧붙인 글"));
        Assert.Null(Read(sample.Html, "앞에 붙은 글 " + sample.Text));
        int middle = sample.Text.IndexOf(' ', sample.Text.Length / 2);
        Assert.Null(Read(sample.Html, sample.Text[..middle] + "다른글" + sample.Text[middle..]));
    }

    [Theory]
    [InlineData(null, "글")]
    [InlineData("", "글")]
    [InlineData("<p>글</p>", "")]
    [InlineData("<p>글</p>", " \r\n")]
    [InlineData("<p></p>", "글")]
    [InlineData("글자만", "글자만")]
    public void NothingToRead_GivesNoDocument(string? html, string text) => Assert.Null(PinHtmlReader.Read(html, text, PinHtmlSamples.IsInstalled));

    [Fact]
    public void InputBeyondTheLimits_GivesNoDocument()
    {
        string text = "가나다";
        Assert.NotNull(Read("<p>" + text + "</p><!--" + new string('x', PinRichDocument.MaxHtmlLength - 100) + "-->", text));
        Assert.Null(Read("<p>" + text + "</p><!--" + new string('x', PinRichDocument.MaxHtmlLength) + "-->", text));
        string many = string.Concat(Enumerable.Repeat("<b>가</b>나", (PinRichDocument.MaxRunCount / 2) + 1));
        Assert.Null(Read(many, string.Concat(Enumerable.Repeat("가나", (PinRichDocument.MaxRunCount / 2) + 1))));
        string deep = string.Concat(Enumerable.Repeat("<div>", 20_000)) + text;
        Assert.Null(Read(deep, text));
        string wide = "<table><tr>" + string.Concat(Enumerable.Repeat("<td>가</td>", PinRichDocument.MaxTableColumns + 1)) + "</tr></table>";
        Assert.Null(Read(wide, string.Join('\t', Enumerable.Repeat("가", PinRichDocument.MaxTableColumns + 1))));
        // An empty cell takes a place in the pin too.
        string Sheet(int rows) => "<p>" + text + "</p><table><tr><td>나</td></tr>" + string.Concat(Enumerable.Repeat("<tr><td><td><td><td><td></tr>", rows)) + "</table>";
        Assert.NotNull(Read(Sheet(800), text + "\r\n나"));
        Assert.Null(Read(Sheet(900), text + "\r\n나"));
    }

    private static string Times(string part, int count) => new System.Text.StringBuilder(part.Length * count).Insert(0, part, count).ToString();

    /// <summary>What reading takes in memory. A test of time would depend on the computer.</summary>
    private static (PinRichDocument? Document, double Megabytes) Measure(string html, string text)
    {
        Assert.InRange(html.Length, 1, PinRichDocument.MaxHtmlLength);
        long before = GC.GetAllocatedBytesForCurrentThread();
        PinRichDocument? document = Read(html, text);
        return (document, (GC.GetAllocatedBytesForCurrentThread() - before) / 1048576.0);
    }

    [Fact]
    public void TheSelectorsOfARule_ShareItsDeclarations()
    {
        // Each of them had its own copy of the whole rule.
        string selectors = string.Join(',', Enumerable.Range(0, 2000).Select(static index => ".a" + index)) + ",p";
        (PinRichDocument? document, double megabytes) = Measure("<style>" + selectors + "{" + Times("font-weight:bold;", 4000) + "}</style><p>가</p><div class=a1999>나</div><div>다</div>", "가\n나\n다");
        Assert.Equal("{b|가}\n{b|나\\n}다", PinHtmlSamples.Describe(document!).TrimEnd('\n'));
        Assert.InRange(megabytes, 0, 16);
    }

    /// <summary>Styles that would take gigabytes or minutes. The number is the most megabytes that finding that out may take.</summary>
    [Theory]
    [InlineData("many selectors of many declarations", 32)]
    [InlineData("one selector many times", 32)]
    [InlineData("many rules for many elements", 32)]
    [InlineData("a long rule for many elements", 128)]
    [InlineData("one class many times", 128)]
    [InlineData("a color behind each element", 256)]
    [InlineData("long values", 512)]
    public void StylesNoCopyHas_GiveNoDocument(string styles, int most)
    {
        string html = "<style>" + styles switch
        {
            "many selectors of many declarations" => string.Join(',', Enumerable.Range(0, 100_000).Select(static index => index.ToString("x"))) + ",p{" + Times("font:a;", 60_000) + "}</style><p>가 <b>나</b></p>",
            "one selector many times" => Times("p,", 200_000) + "p{" + Times("font:a;", 60_000) + "}</style><p>가 <b>나</b></p>",
            "many rules for many elements" => Times("p{color:red}", 40_000) + "</style><b>가 나</b>" + Times("<p>", 160_000),
            "a long rule for many elements" => "p{" + Times("color:red;", 40_000) + "}</style><b>가 나</b>" + Times("<p>", 160_000),
            "one class many times" => ".a{" + Times("color:red;", 30_000) + "}</style><b>가 나</b><p class='" + Times("a ", 300_000) + "'>",
            "a color behind each element" => "div{" + Times("background:red;", 40_000) + "}</style>" + Times("<div>", 500) + "<b>가 나</b>" + Times("<div></div>", 30_000),
            _ => "p{" + Times("background:" + Times("a ", 511) + ";", 400) + "}</style><b>가 나</b>" + Times("<p>", 160_000),
        };
        (PinRichDocument? document, double megabytes) = Measure(html, "가 나");
        Assert.Null(document);
        Assert.InRange(megabytes, 0, most);
    }

    [Fact]
    public void ALongElementName_IsNotCopiedForEachClass()
    {
        (PinRichDocument? document, double megabytes) = Measure("<style>p{color:red}</style><b>가 나</b><" + Times("a", 100_000) + " class='" + Times("b ", 20_000) + "'>", "가 나");
        Assert.NotNull(document);
        Assert.InRange(megabytes, 0, 16);
    }

    /// <summary>Each part was looked for past the same white space, word or line again, which took up to half a minute.</summary>
    [Theory]
    [InlineData("<img alt=나>", 32_000, " ", 2)]
    [InlineData("<p><img alt=나></p>", 32_000, "\r\n", 2)]
    [InlineData("<ul><li><img alt=나></ul>", 32_000, "\t", 2)]
    [InlineData("<ul><li><img alt=나></ul>", 32_000, "a", 2)]
    [InlineData("<hr>", 4000, "-", 4002)]
    public void PartsTheTextDoesNotHave_AreLookedForOnce(string part, int count, string filler, int blocks)
    {
        bool isShown = !string.IsNullOrWhiteSpace(filler);
        string last = (isShown ? Times(filler, 260_000) : string.Empty) + "끝";
        PinRichDocument? document = Read("<b>가</b>" + Times(part, count) + "<p>" + last + "</p>", "가\r\n" + (isShown ? string.Empty : Times(filler, 260_000 / filler.Length)) + last);
        Assert.Equal(blocks, document?.Blocks.Count);
    }

    /// <summary>As many paragraphs and cells as a pin can have, with more styles than Word and Excel write for them.</summary>
    [Fact]
    public void TheStylesOfALargeCopy_StayWellBelowTheLimits()
    {
        const string Declarations = "margin-top:0cm;margin-right:0cm;margin-bottom:8.0pt;margin-left:0cm;text-align:justify;line-height:107%;font-size:11.0pt;font-family:\"맑은 고딕\",sans-serif;"
            + "color:black;font-weight:400;font-style:normal;text-decoration:none;vertical-align:baseline;white-space:normal;background:white;";
        string styles = "<style>" + string.Concat(Enumerable.Range(0, 1000).Select(index => $"p.S{index}, li.S{index}, div.S{index}\r\n\t{{{Declarations}}}\r\n")) + "</style>";
        string text = string.Join("\r\n", Enumerable.Repeat("가", 4000));
        PinRichDocument? document = Read(styles + string.Concat(Enumerable.Range(0, 4000).Select(static index => $"<p class=S{index % 1000}>가</p>")), text);
        Assert.Equal(4000, document?.Blocks.Count);
        styles = "<style>td{" + Declarations + "}" + string.Concat(Enumerable.Range(0, 2000).Select(index => $".xl{index}{{{Declarations}}}")) + "</style>";
        document = Read(styles + "<table>" + string.Concat(Enumerable.Range(0, 2000).Select(static index => $"<tr><td class=xl{index}>가</td><td class=xl{index}>가</td></tr>")) + "</table>", text);
        Assert.Equal(2000, document?.OnlyTable?.Rows.Count);
    }

    [Fact]
    public void DeepListsAndQuotes_StopAtTheLimit()
    {
        const int depth = 30;
        string html = string.Concat(Enumerable.Repeat("<blockquote><ul><li>", depth)) + "안쪽";
        PinRichBlock block = Assert.Single(Read(html, "안쪽")!.Blocks);
        Assert.Equal((PinRichDocument.MaxDepth, PinRichDocument.MaxDepth), (block.Quote, block.Indent));
    }

    [Fact]
    public void HiddenAndExecutableContent_IsNotText()
    {
        const string html = "<style>p{color:red}</style><script>document.write('나쁨')</script><p>보임<span style=\"display:none\">숨김</span>"
            + "<span hidden>숨김</span><span style='visibility:hidden'>숨김</span><span style='mso-hide:all'>숨김</span>"
            + "<!-- 주석 --><![if !supportEmptyParas]><![endif]><textarea>입력</textarea><svg><text>그림</text></svg><iframe>틀</iframe><noscript>없음</noscript></p>";
        PinRichDocument document = Read(html, "보임")!;
        Assert.Equal("보임", PinHtmlSamples.Describe(document).TrimEnd('\n'));
        Assert.Equal("#FF0000", document.Foreground);
    }

    [Fact]
    public void OnlyWebAddresses_BecomeLinks()
    {
        const string html = "<p><a href='https://example.com/a?b=1&amp;c=2'>웹</a> <a href='file:///C:/Windows/notepad.exe'>파일</a> "
            + "<a href='javascript:alert(1)'>코드</a> <a href='mailto:a@example.com'>메일</a> <a href='/relative'>상대</a></p>";
        PinRichDocument document = Read(html, "웹 파일 코드 메일 상대")!;
        Assert.Equal("https://example.com/a?b=1&c=2", Assert.Single(document.AllRuns(), static run => run.Link is not null).Link);
    }

    [Fact]
    public void Pictures_ShowTheirDescriptionOnlyWhenThePlainTextHasIt()
    {
        const string html = "<p>축하합니다<img src='https://example.com/party.png' alt='🎉'> 내일 뵙겠습니다</p><p><img src='https://example.com/a.png' alt='회의실 사진'></p><p>끝</p>";
        Assert.Equal("축하합니다🎉 내일 뵙겠습니다\n{#5F5F5Fx0.85|회의실 사진}\n끝", Describe(html, "축하합니다🎉 내일 뵙겠습니다\n\n회의실 사진\n\n끝"));
        Assert.Equal("축하합니다 내일 뵙겠습니다\n끝", Describe(html, "축하합니다 내일 뵙겠습니다\n\n끝"));
        // An icon beside a link, and the words of a drawing.
        Assert.Equal("table:\n | {#5F5F5Fx0.85|붙여넣기 아이콘} {u@|고급 붙여넣기} | 켜짐 |", Describe(
            "<table><tr><td><a href='https://example.com/paste'><img alt='붙여넣기 아이콘'></a> <a href='https://example.com/paste'>고급 붙여넣기</a></td><td>켜짐</td></tr></table>",
            "붙여넣기 아이콘 고급 붙여넣기\t켜짐").Replace("85@|", "85|", StringComparison.Ordinal));
        const string drawing = "<p>흐름 <svg><title>주문</title><text>시작</text></svg></p>";
        Assert.Equal("흐름 {#5F5F5Fx0.85|시작}", Describe(drawing, "흐름 시작"));
        Assert.Equal("흐름", Describe(drawing, "흐름").TrimEnd());
    }

    [Theory]
    [InlineData("<div>가</div><div><br></div><div>나</div><div><img alt='로고'></div><div>다</div>", "가\n\n나\n다", "가\\n\\n나\\n다")]
    [InlineData("<div>가</div><div>&nbsp;</div><div><img alt='로고'> <img alt='상표'></div><div>나</div>", "가\n\n나", "가\\n\\n나")]
    [InlineData("<div><img alt='로고'></div><div>가</div><div>나</div>", "가\n나", "가\\n나")]
    [InlineData("<table><tr><td><div>가</div><div><br></div><div>나</div><img alt='로고'></td><td>다</td></tr></table>", "가\n\n나\t다", "table:\n | 가\\n\\n나 | 다 |")]
    [InlineData("<table><tr><td><img alt='로고'><div><br></div><div>가</div><div><br></div><img alt='상표'></td><td>나</td></tr></table>", "가\t나", "table:\n | 가 | 나 |")]
    public void APictureThatIsLeftOut_TakesOnlyItsOwnLine(string html, string text, string expected) => Assert.Equal(expected, Describe(html, text));

    [Theory]
    [InlineData("<details><summary>자세히</summary><p>숨은 글</p></details><p>끝</p>", "자세히\n끝", "자세히\n끝")]
    [InlineData("<details><summary>자세히</summary><p>숨은 글</p></details><p>끝</p>", "자세히\n숨은 글\n끝", "자세히\n숨은 글\n끝")]
    [InlineData("<details open><summary>자세히</summary><p>보이는 글</p></details><p>끝</p>", "자세히\n보이는 글\n끝", "자세히\n보이는 글\n끝")]
    [InlineData("<details><summary>바깥</summary><details open><summary>안쪽</summary>글</details></details><p>끝</p>", "바깥\n끝", "바깥\n끝")]
    [InlineData("<details><summary>표</summary><table><tr><td>가</td><td>나</td></tr></table><hr></details><p>끝</p>", "표\n끝", "표\n끝")]
    public void ClosedSections_ShowWhatThePlainTextHas(string html, string text, string expected) => Assert.Equal(expected, Describe(html, text));

    [Theory]
    [InlineData("<span>Member</span><span>Author</span>", "Member\nAuthor", "Member Author")]
    [InlineData("<span>Member</span><span>Author</span>", "MemberAuthor", "MemberAuthor")]
    [InlineData("<a href='https://example.com/1'>하나</a><a href='https://example.com/2'>둘</a>", "하나 둘", "{u@|하나} {u@|둘}")]
    [InlineData("<p>예:</p><pre><code><span style='display:block'>a = 1;</span><span style='display:block'>b = 2;</span></code></pre>", "예:\n\na = 1;\nb = 2;", "예:\ncode: a = 1;\\nb = 2;")]
    [InlineData("<p>예:</p><pre><code><span>a</span><span> = 1;\n</span><span>b = 2;</span></code></pre>", "예:\n\na = 1;\nb = 2;", "예:\ncode: a = 1;\\nb = 2;")]
    public void PartsThatOnlyAStylePlaces_StandApartAsInThePlainText(string html, string text, string expected) => Assert.Equal(expected, Describe(html, text));

    [Theory]
    [InlineData("<ul><li>하나<li>둘</ul>", "하나\n둘", "* 하나\n* 둘")]
    [InlineData("<ol start=3><li>셋<li value=7>일곱<li>여덟</ol>", "3. 셋\n7. 일곱\n8. 여덟", "3. 셋\n7. 일곱\n8. 여덟")]
    [InlineData("<ol type=a><li>가</li></ol><ol style='list-style-type:upper-roman'><li>나</li></ol>", "a. 가\nI. 나", "LowerLetter 1. 가\nUpperRoman 1. 나")]
    [InlineData("<ul style='list-style:none'><li>메뉴</li><li>검색</li></ul>", "메뉴\n검색", "메뉴\\n검색")]
    [InlineData("<ul><li><p>첫 문단</p><p>둘째 문단</p></li></ul>", "• 첫 문단\n\n둘째 문단", "* 첫 문단\n+ 둘째 문단")]
    [InlineData("<ul><li><ul><li>안쪽</li></ul></li></ul>", "안쪽", "  * 안쪽")]
    [InlineData("<ul><li style=\"list-style-type:'가. '\">항목</li></ul>", "가. 항목", "가. 항목")]
    [InlineData("<ul data-indent='1'><li data-stringify-indent='1'>안쪽</li></ul>", "안쪽", "  * 안쪽")]
    // An editor's empty item holds a character without a shape.
    [InlineData("<ol><li>하나</li><li>&#8203;</li></ol><p>감사합니다.</p>", "하나\n\u200B\n감사합니다.", "1. 하나\n2. \u200B\n감사합니다.")]
    [InlineData("<ol><li>하나</li><li>&#8203;</li></ol><p>- 끝</p>", "1. 하나\n2.\t\u200B\n- 끝", "1. 하나\n2. \u200B\n- 끝")]
    [InlineData("<blockquote><p>인용</p><blockquote>안쪽</blockquote></blockquote>", "인용\n\n안쪽", ">인용\n>>안쪽")]
    [InlineData("<p>앞</p><hr><p>뒤</p>", "앞\n\n----------\n뒤", "앞\n---\n뒤")]
    [InlineData("<dl><dt>낱말</dt><dd>뜻</dd></dl>", "낱말\n뜻", "낱말\\n뜻")]
    public void ListsQuotesAndRules_KeepTheirStructure(string html, string text, string expected) => Assert.Equal(expected, Describe(html, text));

    [Theory]
    [InlineData("<b>굵게</b><i>기울임</i><u>밑줄</u><s>취소</s>", "굵게기울임밑줄취소", "{b|굵게}{i|기울임}{u|밑줄}{s|취소}")]
    [InlineData("<b style='font-weight:normal'>보통</b> <span style='font-weight:700'>굵게</span>", "보통 굵게", "보통 {b|굵게}")]
    [InlineData("<u>밑줄 <span style='text-decoration:none'>그대로</span></u>", "밑줄 그대로", "{u|밑줄 그대로}")]
    // A browser copies the word as it was typed. Another application can copy the word that is shown.
    [InlineData("<span style='text-transform:uppercase'>note</span> 글", "note 글", "note 글")]
    [InlineData("<span style='text-transform:uppercase'>note</span> 글", "NOTE 글", "NOTE 글")]
    [InlineData("<p style='color:#C00000'>글 <a href='https://example.com' style='color:inherit'>링크</a></p>", "글 링크", "글 {u#C00000@|링크}")]
    [InlineData("<b>굵은 <a href='https://example.com' style='font-weight:inherit;font-size:inherit'>링크</a></b> 글", "굵은 링크 글", "{b|굵은 }{bu@|링크} 글")]
    [InlineData("<br class=\"Apple-interchange-newline\"><p>앞</p><p>뒤</p>", "앞\n\n뒤", "앞\n뒤")]
    [InlineData("<p>정의</p><table><tr><td><pre>int x;</pre></td><td>(1)</td></tr></table>", "정의\nint x;\t(1)", "정의\ntable:\n | {m|int x;} | (1) |")]
    [InlineData("<p>앞<br><br>뒤</p>", "앞\n\n뒤", "앞\\n\\n뒤")]
    [InlineData("<div>한 줄</div><div>다음 줄</div>", "한 줄\n다음 줄", "한 줄\\n다음 줄")]
    [InlineData("<div style='margin-bottom:12px'>문단</div><div>다음 문단</div>", "문단\n다음 문단", "문단\n다음 문단")]
    [InlineData("<p>가&nbsp;&nbsp;나   다\n라</p>", "가  나 다 라", "가  나 다 라")]
    [InlineData("<font color=red size=5 face='맑은 고딕'>제목</font><br>본문 글이 더 길게 이어집니다", "제목\n본문 글이 더 길게 이어집니다", "{#FF0000x1.5|제목}\\n본문 글이 더 길게 이어집니다")]
    [InlineData("<mark>표시</mark>한 곳", "표시한 곳", "{/#FFFF00|표시}한 곳")]
    public void TextLooks_FollowTheMarkup(string html, string text, string expected) => Assert.Equal(expected, Describe(html, text));

    [Fact]
    public void UnreadableColors_GiveWayToTheDocuments()
    {
        // White on white, and a colour that only the page's own dark table made readable.
        Assert.Equal("보임 숨은 글 보임", Describe("<p style='background-color:#fff'>보임 <span style='color:#fefefe'>숨은 글</span> 보임</p>", "보임 숨은 글 보임"));
        PinRichRun run = Read("<p style='background-color:#fff'>보통 글이 여기에 있습니다 <span style='background-color:#111'>반전</span></p>", "보통 글이 여기에 있습니다 반전")!.AllRuns().Last();
        Assert.Equal(("#111111", "#FFFFFF"), (run.Background, run.Color));
        foreach (PinHtmlSample sample in PinHtmlSamples.Rich)
        {
            PinRichDocument document = Read(sample.Html, sample.Text)!;
            foreach (PinRichBlock block in document.Blocks)
            {
                string paper = block.Background ?? document.Background;
                foreach (PinRichRun shown in block.Runs)
                    if (shown.Link is null || shown.Color is not null)
                        Assert.True(ThemeContrast.Ratio(Color(shown.Color ?? document.Foreground), Color(shown.Background ?? paper)) >= 3, sample.Name + ": " + shown.Text);
            }
        }

        static ThemeColor Color(string value) => PinRichDocument.TryColor(value)!.Value;
    }

    [Fact]
    public void PaleColors_StayWhereTheSourceShowedThem()
    {
        // These greys have 2.8:1 and 1.9:1 on white.
        PinRichDocument pale = Read("<p style='background:#fff;color:#999'>연한 글입니다</p>", "연한 글입니다")!;
        Assert.Equal(("#999999", null), (pale.Foreground, pale.AllRuns().Single().Color));
        Assert.Equal("보통 글이 이어집니다 {#BBBBBB|연한 글}", Describe("<p style='background:#fff'>보통 글이 이어집니다 <span style='color:#bbb'>연한 글</span></p>", "보통 글이 이어집니다 연한 글"));
        // Without a colour behind it the text may have stood on a dark picture.
        Assert.Equal("보통 글이 이어집니다 연한 글", Describe("<p>보통 글이 이어집니다 <span style='color:#bbb'>연한 글</span></p>", "보통 글이 이어집니다 연한 글"));
        Assert.Equal("보통 글이 이어집니다 {u#42B883@|링크}", Describe("<p>보통 글이 이어집니다 <a href='https://example.com' style='color:#42b883'>링크</a></p>", "보통 글이 이어집니다 링크"));
        Assert.Equal("보통 글이 이어집니다\ncode: x = 1", Describe("<p>보통 글이 이어집니다</p><pre><code><span style='color:#abb2bf'>x</span> = 1</code></pre>", "보통 글이 이어집니다\n\nx = 1"));
        // A link the page's own style sheet had made white on its green.
        Assert.Equal("보통 글이 이어집니다\n(#5A8147) {u#FFFFFF@|안정}{#FFFFFF| 단계}", Describe(
            "<p style='background:#fff'>보통 글이 이어집니다</p><p style='background:#5a8147;color:#fff'><a href='https://example.com' style='color:#3e7a38'>안정</a> 단계</p>", "보통 글이 이어집니다\n\n안정 단계"));
    }

    [Theory]
    [InlineData("'맑은 고딕', sans-serif", "맑은 고딕")]
    [InlineData("-apple-system, BlinkMacSystemFont, 'Segoe UI', Arial", "Segoe UI")]
    [InlineData("'Helvetica Neue', Helvetica, Arial, sans-serif", "Arial")]
    [InlineData("'Page Web Font', Arial, sans-serif", null)]
    [InlineData("'Page Web Font', 'Segoe UI', sans-serif", "Segoe UI")]
    [InlineData("system-ui, 'Segoe UI'", null)]
    [InlineData("sans-serif", null)]
    [InlineData("굴림, Gulim, '맑은 고딕'", "맑은 고딕")]
    [InlineData("Pretendard, 'Segoe UI'", null)]
    [InlineData("Unknown", null)]
    public void Fonts_FollowTheFirstOneInstalled(string families, string? expected) =>
        Assert.Equal(expected, Read($"<h1>제목</h1><p style=\"font-family:{families}\">본문입니다</p>", "제목\n본문입니다")!.FontFamily);

    [Theory]
    [InlineData("8px", 11)]
    [InlineData("11pt", 14.67)]
    [InlineData("1.25rem", 20)]
    [InlineData("40px", 22)]
    public void FontSize_StaysReadable(string size, double expected) =>
        Assert.Equal(expected, Read($"<h1>제목</h1><p style='font-size:{size}'>본문입니다</p>", "제목\n본문입니다")!.FontSizeDip);

    [Theory]
    [InlineData("<pre>int x = 1;\nint y = 2;</pre>", "int x = 1;\nint y = 2;")]
    [InlineData("<div style='font-family:Consolas'><div>a = 1</div><div>b = 2</div></div>", "a = 1\nb = 2")]
    // The numbers of its lines, of which one is before the block.
    [InlineData("<ol style='font-family:Consolas;white-space:pre'><li>a = 1</li><li>b = 2</li></ol>", "a = 1\nb = 2")]
    [InlineData("<table><tr><td></td><td style='font-family:monospace;white-space:pre'>+ added</td></tr><tr><td></td><td style='font-family:monospace;white-space:pre'>- removed</td></tr></table>", "\t+ added\n\t- removed")]
    public void CodeAlone_StaysWithThePlainTextPin(string html, string text)
    {
        PinRichDocument document = Assert.IsType<PinRichDocument>(Read(html, text));
        Assert.False(document.HasFormatting);
        // The lines of a code view are not the rows of a table.
        Assert.False(document.HasTable);
    }

    [Fact]
    public void LayoutTables_BecomeWhatTheyHold()
    {
        Assert.Equal("제목\n본문", Describe("<table role=presentation><tr><td><p>제목</p></td></tr><tr><td><p>본문</p></td></tr></table>", "제목\n본문"));
        Assert.StartsWith("제목\ntable:", Describe("<table><tr><td>제목</td></tr><tr><td><table><tr><td>가</td><td>나</td></tr></table></td></tr></table>", "제목\n가\t나"), StringComparison.Ordinal);
    }

    [Theory]
    // A review of changes, without the numbers of its lines.
    [InlineData("<table><tr><th>이전 줄</th><th>새 줄</th><th>내용</th></tr><tr><td colspan=2></td><td>@@ -1,2 +1,2 @@</td></tr><tr><td>a = 1</td></tr><tr><td>b = 2</td></tr></table>",
        "이전 줄\t새 줄\t내용\n\t@@ -1,2 +1,2 @@\na = 1\nb = 2", "table:\n | !이전 줄 | !새 줄 | !내용 |\n | [2x1] | @@ -1,2 +1,2 @@ |\n | [3x1]a = 1 | [3x1]b = 2 |")]
    // A cell beside one that reaches down from the row above it.
    [InlineData("<table><tr><td rowspan=2>금요일</td><td>견적 확인</td></tr><tr><td>계약서 검토</td></tr></table>",
        "금요일\t견적 확인\n계약서 검토", "table:\n | [1x2]금요일 | 견적 확인 |\n | 계약서 검토 |")]
    public void ACellAloneInItsRow_HasTheWholeRow(string html, string text, string expected) =>
        Assert.Equal(expected.Replace(" | [3x1]b", " |\n | [3x1]b", StringComparison.Ordinal), Describe(html, text));

    [Theory]
    // Excel writes a heading merged over two rows with a second row of no cells.
    [InlineData("<table><tr><td colspan=3 rowspan=2>실적</td></tr><tr height=22 style='height:16.5pt'>\r\n </tr><tr><td>구분</td><td>1월</td><td>2월</td></tr><tr><td>매출</td><td>10</td><td>12</td></tr></table>",
        "실적\t\t\r\n\t\t\r\n구분\t1월\t2월\r\n매출\t10\t12\r\n", "table:\n | [3x1]실적 |\n | 구분 | 1월 | 2월 |\n | 매출 | 10 | 12 |")]
    [InlineData("<table><tr><td rowspan=4>가</td><td>1</td></tr><tr></tr><tr></tr><tr><td>2</td></tr><tr></tr><tr><td>나</td><td>3</td></tr></table>",
        "가\t1\n2\n나\t3", "table:\n | [1x2]가 | 1 |\n | 2 |\n | 나 | 3 |")]
    // A hidden row is no row: the cell beside it reaches down to the next one.
    [InlineData("<table><tr><td rowspan=2>가</td><td>1</td></tr><tr style='display:none'><td>숨김</td></tr><tr><td>2</td></tr></table>",
        "가\t1\n2", "table:\n | [1x2]가 | 1 |\n | 2 |")]
    public void ATallCell_ReachesOverTheRowsThatAreLeft(string html, string text, string expected) => Assert.Equal(expected, Describe(html, text));

    [Fact]
    public void ColumnsInWhichNoCellBegins_TakeNoPlace()
    {
        static string Row(int span, params ReadOnlySpan<string> cells)
        {
            var row = new System.Text.StringBuilder("<tr>");
            foreach (string cell in cells) row.Append(System.Globalization.CultureInfo.InvariantCulture, $"<td colspan={span}>{cell}</td>");
            return row.Append("</tr>").ToString();
        }
        string[] months = [.. Enumerable.Range(1, 10).Select(static month => month + "월")];
        // Ten cells of three columns each are ten columns.
        PinRichTable table = Read("<table>" + Row(3, months) + Row(3, months) + "</table>", string.Join('\t', months) + "\n" + string.Join('\t', months))!.OnlyTable!;
        Assert.Equal(20, table.PlacedCells().Count());
        Assert.All(table.PlacedCells(), static cell => Assert.Null(cell.Cell.ColumnSpan));
        Assert.Equal(9, table.PlacedCells().Max(static cell => cell.Column));

        // Cells that begin in different places keep them: 0, 3, 6 and so on above, and 0, 2, 4 and so on below.
        string[] weeks = [.. Enumerable.Range(1, 15).Select(static week => week + "주")];
        table = Read("<table>" + Row(3, months) + Row(2, weeks) + "</table>", string.Join('\t', months) + "\n" + string.Join('\t', weeks))!.OnlyTable!;
        Assert.Equal([0, 2, 4, 6, 8, 10, 12, 14, 16, 18], table.PlacedCells().Where(static cell => cell.Row == 0).Select(static cell => cell.Column));
        Assert.Equal(25, table.PlacedCells().Count());

        // A heading that names more columns than there are is as wide as the table.
        table = Read("<table>" + Row(100, "실적") + Row(1, months[..5]) + "</table>", "실적\n" + string.Join('\t', months[..5]))!.OnlyTable!;
        Assert.Equal([5, null, null, null, null, null], table.PlacedCells().Select(static cell => cell.Cell.ColumnSpan));

        // A cell that reaches down keeps its place among the merged columns.
        table = Read("<table><tr><td rowspan=2 colspan=4>가</td>" + Row(3, months[..8])[4..] + Row(3, months[..8]) + "</table>",
            "가\t" + string.Join('\t', months[..8]) + "\n" + string.Join('\t', months[..8]))!.OnlyTable!;
        Assert.Equal(Enumerable.Range(1, 8), table.PlacedCells().Where(static cell => cell.Row == 1).Select(static cell => cell.Column));
    }

    [Fact]
    public void ATableWiderThanAPin_GivesNoDocument()
    {
        // Every one of these columns has a cell that begins in it, and none may be left out unsaid.
        string[] cells = [.. Enumerable.Range(1, 14).Select(static number => "값" + number)];
        string html = "<table><tr>" + string.Concat(cells.Select(static cell => "<td colspan=2>" + cell + "</td>")) + "</tr><tr><td></td>"
            + string.Concat(cells.Select(static cell => "<td colspan=2>" + cell + "</td>")) + "</tr></table>";
        Assert.Null(Read(html, string.Join('\t', cells) + "\n\t" + string.Join('\t', cells)));
        PinRichRow row = new([.. cells[..10].Select(static cell => new PinRichCell([new(cell)]) { ColumnSpan = 3 })]);
        Assert.False(new PinRichDocument([new(PinRichBlockKind.Table, []) { Table = new([row]) }]).IsValid());
        Assert.True(new PinRichDocument([new(PinRichBlockKind.Table, []) { Table = new([row with { Cells = [.. row.Cells.Take(8)] }]) }]).IsValid());
    }

    /// <summary>A paragraph Word numbers by itself: the number is only in a part that other programs are told to leave out.</summary>
    private static string WordItem(string marker, string text) => "<p class=MsoListParagraph style='margin-left:20.0pt;text-indent:-20.0pt;mso-list:l0 level1 lfo1'>"
        + "<![if !supportLists]><span lang=EN-US style='mso-fareast-font-family:\"맑은 고딕\"'><span style='mso-list:Ignore'>" + marker
        + "<span style='font:7.0pt \"Times New Roman\"'>&nbsp;&nbsp;&nbsp; </span></span></span><![endif]>" + text + "</p>";

    [Theory]
    [InlineData("제 1 조")]
    [InlineData("제 12 조")]
    [InlineData("Article 1. A")]
    [InlineData("제 1 장 1 절")]
    [InlineData("가.")]
    [InlineData("1.1.")]
    public void ANumberOfSeveralWords_IsTheMarkerItIs(string marker)
    {
        string html = "<p class=MsoNormal><b>계약서</b></p>" + WordItem(marker, "이 계약은 두 회사의 <b>거래</b>를 정합니다.") + WordItem(marker, "");
        foreach (string text in new[] { "계약서\r\n" + marker + "\t이 계약은 두 회사의 거래를 정합니다.\r\n", "계약서\r\n이 계약은 두 회사의 거래를 정합니다.\r\n" })
        {
            PinRichDocument document = Read(html, text)!;
            Assert.Equal("{b|계약서}\n" + marker + " 이 계약은 두 회사의 {b|거래}를 정합니다.", PinHtmlSamples.Describe(document).TrimEnd('\n'));
            Assert.True(document.MatchesOriginalText(text));
        }
        // Words that only look like the marker are not it.
        Assert.Null(Read(html, "계약서\r\n제 9 조 갑 을\t이 계약은 두 회사의 거래를 정합니다.\r\n"));
    }

    [Theory]
    // Word gives a numbered paragraph its number in the plain text even when there is nothing or only a picture in it.
    [InlineData("<span lang=EN-US><o:p>&nbsp;</o:p></span>")]
    [InlineData("<img width=601 height=628 src='data:image/png;base64,AA==' alt='설정 화면의 첫 번째 탭'>")]
    public void ANumberWithoutText_DoesNotMakeThePinPlain(string nothing)
    {
        string first = WordItem("1.", "전원을 <b>끕니다</b>."), text = "1.\t전원을 끕니다.\r\n2.\t\r\n3.\t밸브를 잠급니다.\r\n4.\t \r\n이상이 있으면 알립니다.\r\n";
        PinRichDocument document = Read(first + WordItem("2.", nothing) + WordItem("3.", "밸브를 잠급니다.") + WordItem("4.", nothing) + "<p class=MsoNormal>이상이 있으면 알립니다.</p>", text)!;
        Assert.Equal("1. 전원을 {b|끕니다}.\n3. 밸브를 잠급니다.\n이상이 있으면 알립니다.", PinHtmlSamples.Describe(document).TrimEnd('\n'));
        Assert.True(document.MatchesOriginalText(text));
        Assert.Equal("1. 전원을 {b|끕니다}.", Describe(first + WordItem("②", nothing) + WordItem("③", nothing), "1.\t전원을 끕니다.\r\n②\t\r\n③\t"));
        // A line of the plain text that says something is still needed.
        Assert.Null(Read(first + WordItem("2.", nothing), "1.\t전원을 끕니다.\r\n2.\t잠시 기다립니다.\r\n"));
    }

    [Theory]
    [InlineData("<ul><li><img alt='배너'></li><li>배송 안내</li></ul><p>주문 <b>확인</b></p>", "배송 안내\n주문 확인", "* 배송 안내\n주문 {b|확인}")]
    [InlineData("<ul><li><img alt='배너'></li></ul><p>주문 <b>확인</b></p>", "주문 확인", "주문 {b|확인}")]
    // The text of an item can be the sign other sources mark it with.
    [InlineData("<ul><li>•</li></ul><p>•</p><p><b>확인</b></p>", "•\n•\n확인", "* •\n•\n{b|확인}")]
    public void TheWordsAfterAnItemWithoutText_AreNotItsMarker(string html, string text, string expected) => Assert.Equal(expected, Describe(html, text));

    public static TheoryData<string, string> CellMarkers => new()
    {
        { WordItem("1)", "하나") + WordItem("2)", "<b>둘</b>"), "1) 하나\\n2) {b|둘}" },
        { WordItem("가.", "하나") + WordItem("나.", "둘"), "가. 하나\\n나. 둘" },
        { WordItem("①", "하나") + WordItem("②", "둘"), "① 하나\\n② 둘" },
        { WordItem("a.", "하나") + WordItem("b.", "둘"), "a. 하나\\nb. 둘" },
        { WordItem("i.", "하나") + WordItem("ii.", "둘"), "i. 하나\\nii. 둘" },
        { WordItem("제 1 조", "하나") + WordItem("제 2 조", "둘"), "제 1 조 하나\\n제 2 조 둘" },
        { WordItem("*", "하나") + WordItem("-", "둘"), "* 하나\\n- 둘" },
        { WordItem("l", "하나") + WordItem("·", "둘"), "• 하나\\n• 둘" },
        { WordItem("3.", "하나") + WordItem("4.", "둘"), "3. 하나\\n4. 둘" },
        { "<ol type=a start=26><li>하나<li>둘</ol>", "z. 하나\\naa. 둘" },
        { "<ol type=A><li>하나<li>둘</ol>", "A. 하나\\nB. 둘" },
        { "<ol type=i start=3><li>하나<li>둘</ol>", "iii. 하나\\niv. 둘" },
        { "<ol type=I start=48><li>하나<li>둘</ol>", "XLVIII. 하나\\nXLIX. 둘" },
        { "<ol style='list-style-type:lower-roman' start=0><li>하나<li>둘</ol>", "0. 하나\\ni. 둘" },
        { "<ul><li>하나<li>둘</ul>", "• 하나\\n• 둘" },
    };

    [Theory]
    [MemberData(nameof(CellMarkers))]
    public void AListInATableCell_KeepsTheMarkersOfItsSource(string list, string expected)
    {
        string html = "<table><tr><td>순서</td><td>" + list + "</td></tr><tr><td>끝</td><td>1) 셋</td></tr></table>";
        string marked = "순서\t" + expected.Replace("{b|", string.Empty, StringComparison.Ordinal).Replace("}", string.Empty, StringComparison.Ordinal)
            .Replace(" 하나\\n", "\t하나\r\n", StringComparison.Ordinal).Replace(" 둘", "\t둘", StringComparison.Ordinal) + "\r\n끝\t1) 셋\r\n";
        foreach (string text in new[] { marked, "순서\t하나\r\n둘\r\n끝\t1) 셋\r\n" })
        {
            PinRichDocument document = Read(html, text)!;
            Assert.Equal("table:\n | 순서 | " + expected + " |\n | 끝 | 1) 셋 |", PinHtmlSamples.Describe(document).TrimEnd('\n'));
            // The session opens a pin by the same rule, and a copy of the pin is the same pin.
            Assert.True(document.MatchesOriginalText(text));
            Assert.Equal(PinHtmlSamples.Json(document), PinHtmlSamples.Json(System.Text.Json.JsonSerializer.Deserialize<PinRichDocument>(PinHtmlSamples.Json(document))));
            Assert.Equal(PinHtmlSamples.Json(document), PinHtmlSamples.Json(Read(PinHtmlWriter.WriteClipboard(document), text)));
        }
        Assert.Null(Read(html, marked.Replace("하나", "다른 말 하나", StringComparison.Ordinal)));
        // What the source wrote itself is its text, not a marker.
        Assert.Null(Read(html, marked.Replace("1) 셋", "셋", StringComparison.Ordinal)));
    }

    [Fact]
    public void ParagraphsAlone_HaveNoFormatting()
    {
        PinRichDocument document = Read(PinHtmlSamples.Clipboard("<p style='font-size:16px;color:rgb(51, 51, 51)'>첫 문단입니다.</p><p style='font-size:16px;color:rgb(51, 51, 51)'>둘째 문단입니다.</p>"), "첫 문단입니다.\n\n둘째 문단입니다.")!;
        Assert.False(document.HasFormatting);
        Assert.True((document with { FontSizeDip = 14 }).HasFormatting);
        Assert.True((document with { Background = "#1E1E1E", Foreground = "#DCDCDC" }).HasFormatting);
    }

    [Theory]
    [MemberData(nameof(RichSamples))]
    public void DamagedMarkup_NeverFails(string name)
    {
        PinHtmlSample sample = Sample(name);
        var random = new Random(71);
        for (int round = 0; round < 60; round++)
        {
            char[] html = sample.Html.ToCharArray();
            for (int change = 0; change < 12; change++) html[random.Next(html.Length)] = "<>\"'=/&; -"[random.Next(10)];
            string damaged = new string(html)[..random.Next(1, html.Length)];
            Assert.True(Read(damaged, sample.Text)?.MatchesOriginalText(sample.Text) ?? true);
        }
    }

    [Theory]
    [InlineData("#abc", 255, 170, 187, 204)]
    [InlineData("#abcd", 221, 170, 187, 204)]
    [InlineData("#1E2F3a", 255, 30, 47, 58)]
    [InlineData("#1E2F3a80", 128, 30, 47, 58)]
    [InlineData("rgb(1, 2, 3)", 255, 1, 2, 3)]
    [InlineData("rgba(1, 2, 3, 0.5)", 128, 1, 2, 3)]
    [InlineData("rgb(100% 0% 50% / 25%)", 64, 255, 0, 128)]
    [InlineData("hsl(120, 100%, 25%)", 255, 0, 128, 0)]
    [InlineData("hsl(210deg 50% 40% / .5)", 128, 51, 102, 153)]
    [InlineData("oklch(0.628 0.2577 29.23)", 255, 255, 0, 0)]
    [InlineData("oklab(100% 0 0)", 255, 255, 255, 255)]
    [InlineData("lab(54.29 80.8 69.89)", 255, 255, 0, 0)]
    [InlineData("color(srgb 0.2 0.4 0.6)", 255, 51, 102, 153)]
    [InlineData("windowtext", 0, 0, 0, 0, false)]
    [InlineData("rebeccapurple", 255, 102, 51, 153)]
    [InlineData("transparent", 0, 0, 0, 0)]
    [InlineData("inherit", 0, 0, 0, 0, false)]
    [InlineData("var(--ink)", 0, 0, 0, 0, false)]
    [InlineData("#12345", 0, 0, 0, 0, false)]
    [InlineData("rgb(1,2)", 0, 0, 0, 0, false)]
    public void Colors_ReadTheNotationsApplicationsWrite(string value, byte a, byte r, byte g, byte b, bool isColor = true)
    {
        ThemeColor? color = PinHtmlColor.Read(value);
        if (!isColor) { Assert.Null(color); return; }
        ThemeColor expected = ThemeColor.Argb(a, r, g, b);
        Assert.NotNull(color);
        Assert.InRange(color.Value.A, expected.A - 1, expected.A + 1);
        Assert.InRange(color.Value.R, expected.R - 1, expected.R + 1);
        Assert.InRange(color.Value.G, expected.G - 1, expected.G + 1);
        Assert.InRange(color.Value.B, expected.B - 1, expected.B + 1);
    }
}
