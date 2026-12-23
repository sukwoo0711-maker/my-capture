using System.Net;
using System.Text;
using MyCapture.Core.Pin;

namespace MyCapture.Tests;

/// <summary>One copy as an application publishes it: the plain text and the HTML of the same selection.</summary>
public sealed record PinHtmlSample(string Name, string Text, string Html)
{
    public override string ToString() => Name;
}

/// <summary>
/// Copies written in the shape real applications use: a browser repeats every computed style on
/// each element, Word names its looks in a style sheet and writes lists as paragraphs, and
/// Firefox sends bare elements. The words are made up.
/// </summary>
public static class PinHtmlSamples
{
    /// <summary>The fonts these tests treat as installed, whatever the PC that runs them has.</summary>
    public static bool IsInstalled(string font) => font is "Segoe UI" or "맑은 고딕" or "Malgun Gothic" or "Arial" or "Calibri" or "Georgia" or "Consolas" or "굴림";

    public static string Clipboard(string fragment, string? url = null) =>
        "Version:0.9\r\nStartHTML:0000000105\r\nEndHTML:0000009999\r\nStartFragment:0000000141\r\nEndFragment:0000009963\r\n"
        + (url is null ? string.Empty : "SourceURL:" + url + "\r\n")
        + "<html>\r\n<body>\r\n<!--StartFragment-->" + fragment + "<!--EndFragment-->\r\n</body>\r\n</html>";

    /// <summary>The style a Chromium browser writes on a copied block: the page's rules and everything the block inherits.</summary>
    private static string Browser(string color, string background, string family, string size, string own = "") =>
        "box-sizing: border-box; " + own + "color: " + color + "; font-family: " + family.Replace("\"", "&quot;") + "; font-size: " + size
        + "; font-style: normal; font-variant-ligatures: normal; font-variant-caps: normal; font-weight: 400; letter-spacing: normal; orphans: 2; "
        + "text-align: start; text-indent: 0px; text-transform: none; widows: 2; word-spacing: 0px; -webkit-text-stroke-width: 0px; "
        + "white-space: normal; background-color: " + background + "; text-decoration-thickness: initial; text-decoration-style: initial; text-decoration-color: initial;";

    private const string LearnFonts = "\"Segoe UI\", SegoeUI, \"Helvetica Neue\", Helvetica, Arial, sans-serif";
    private const string GitHubFonts = "-apple-system, BlinkMacSystemFont, \"Segoe UI\", \"Noto Sans\", Helvetica, Arial, sans-serif, \"Apple Color Emoji\", \"Segoe UI Emoji\"";
    private const string GitHubMono = "ui-monospace, SFMono-Regular, &quot;SF Mono&quot;, Menlo, Consolas, &quot;Liberation Mono&quot;, monospace";

    public static PinHtmlSample WebArticle { get; } = CreateWebArticle();
    public static PinHtmlSample GitHubDark { get; } = CreateGitHubDark();
    public static PinHtmlSample ChatAnswer { get; } = CreateChatAnswer();
    public static PinHtmlSample NotionPage { get; } = CreateNotionPage();
    public static PinHtmlSample ConfluencePage { get; } = CreateConfluencePage();
    public static PinHtmlSample SlackMessage { get; } = CreateSlackMessage();
    public static PinHtmlSample WordDocument { get; } = CreateWordDocument();
    public static PinHtmlSample OutlookMail { get; } = CreateOutlookMail();
    public static PinHtmlSample GoogleDocs { get; } = CreateGoogleDocs();
    public static PinHtmlSample Firefox { get; } = CreateFirefox();
    public static PinHtmlSample NewsArticle { get; } = CreateNewsArticle();
    public static PinHtmlSample DarkChat { get; } = CreateDarkChat();
    public static PinHtmlSample WebTable { get; } = CreateWebTable();
    public static PinHtmlSample ExcelTable { get; } = CreateExcelTable();
    public static PinHtmlSample Encyclopedia { get; } = CreateEncyclopedia();
    public static PinHtmlSample TeamsMessage { get; } = CreateTeamsMessage();
    public static PinHtmlSample HancomDocument { get; } = CreateHancomDocument();
    public static PinHtmlSample GoogleSheet { get; } = CreateGoogleSheet();

    /// <summary>Every sample that becomes a rich pin.</summary>
    public static IReadOnlyList<PinHtmlSample> Rich { get; } =
    [
        WebArticle, GitHubDark, ChatAnswer, NotionPage, ConfluencePage, SlackMessage, WordDocument, OutlookMail,
        GoogleDocs, Firefox, NewsArticle, DarkChat, Encyclopedia, TeamsMessage, HancomDocument,
    ];

    private static PinHtmlSample CreateWebArticle()
    {
        string Style(string own = "", string size = "16px") => Browser("rgb(22, 22, 22)", "rgb(255, 255, 255)", LearnFonts, size, own);
        const string code = "<code style=\"box-sizing: inherit; font-family: SFMono-Regular, Consolas, &quot;Liberation Mono&quot;, Menlo, Courier, monospace; font-size: 13.6px; direction: ltr; border: 1px solid rgb(230, 230, 230); background-color: rgb(242, 242, 242); border-radius: 3px; padding: 0.1em 0.2em;\">";
        return new("웹 문서",
            "포커스와 활성화\r\n\r\n창이 활성화되면 시스템은 WM_ACTIVATE 메시지를 보냅니다. 이때 wParam의 하위 단어가 활성 상태를 나타냅니다.\r\n\r\n참고\r\n\r\n다른 스레드의 창에 SetFocus를 호출하지 마십시오.\r\n\r\n확인할 순서는 다음과 같습니다.\r\n\r\n활성 창의 스레드를 확인합니다.\r\n포커스를 가진 컨트롤을 저장합니다.\r\n창이 다시 활성화되면 저장한 컨트롤에 포커스를 돌려줍니다.\r\n자세한 내용은 창 메시지를 참조하십시오.",
            Clipboard($"<h2 id=\"focus\" class=\"heading-anchor\" style=\"{Style("margin: 32px 0px 12px; line-height: 1.3; ", "28px").Replace("font-weight: 400", "font-weight: 600")}\">포커스와 활성화</h2>"
                + $"<p style=\"{Style("margin: 1em 0px 0px; padding: 0px; ")}\">창이 활성화되면 시스템은 {code}WM_ACTIVATE</code> 메시지를 보냅니다. 이때 <strong style=\"box-sizing: inherit; font-weight: 600;\">wParam의 하위 단어</strong>가 활성 상태를 나타냅니다.</p>"
                + $"<div class=\"NOTE\" style=\"{Style("margin-top: 16px; padding: 16px; border-radius: 4px; ").Replace("rgb(255, 255, 255)", "rgb(239, 246, 252)")}\"><p style=\"box-sizing: inherit; margin: 0px; font-weight: 600; color: rgb(0, 67, 120);\">참고</p><p style=\"box-sizing: inherit; margin: 8px 0px 0px;\">다른 스레드의 창에 {code}SetFocus</code>를 호출하지 마십시오.</p></div>"
                + $"<p style=\"{Style("margin: 1em 0px 0px; padding: 0px; ")}\">확인할 순서는 다음과 같습니다.</p>"
                + $"<ol style=\"{Style("margin: 16px 0px 0px 38px; padding: 0px; ")}\"><li style=\"box-sizing: inherit; margin: 0px; list-style: decimal; padding: 0px;\">활성 창의 스레드를 확인합니다.</li><li style=\"box-sizing: inherit; list-style: decimal;\">포커스를 가진 컨트롤을 저장합니다.</li><li style=\"box-sizing: inherit; list-style: decimal;\">창이 다시 활성화되면 저장한 컨트롤에 포커스를 돌려줍니다.</li></ol>"
                + $"<p style=\"{Style("margin: 1em 0px 0px; padding: 0px; ")}\">자세한 내용은 <a href=\"https://learn.microsoft.com/ko-kr/windows/win32/winmsg/window-notifications\" data-linktype=\"relative-path\" style=\"box-sizing: inherit; outline-color: inherit; color: rgb(0, 101, 179); cursor: pointer; text-decoration: underline; overflow-wrap: break-word;\">창 메시지</a>를 참조하십시오.</p>",
                "https://learn.microsoft.com/ko-kr/windows/win32/winmsg/wm-activate"));
    }

    private static PinHtmlSample CreateGitHubDark()
    {
        string Style(string own = "") => Browser("rgb(240, 246, 252)", "rgb(13, 17, 23)", GitHubFonts, "16px", own);
        const string code = "<code style=\"box-sizing: border-box; font-family: " + GitHubMono + "; font-size: 13.6px; padding: 0.2em 0.4em; margin: 0px; white-space: break-spaces; background-color: rgba(101, 108, 118, 0.2); border-radius: 6px;\">";
        return new("GitHub 어두운 문서",
            "Installation\r\nInstall the package from NuGet. It needs .NET 10 or later and runs on win-x64 only.\r\n\r\ndotnet add package Sample.Capture --version 2.4.0\r\ndotnet build -c Release   # about 40 s\r\nBefore you start:\r\n\r\nRead the guide\r\n Turn off the old service\r\n Copy settings.json to the new folder",
            Clipboard($"<h2 dir=\"auto\" style=\"{Style("margin-top: 24px; margin-bottom: 16px; line-height: 1.25; padding-bottom: 0.3em; border-bottom: 1px solid rgba(61, 68, 77, 0.7); ").Replace("font-size: 16px", "font-size: 1.5em").Replace("font-weight: 400", "font-weight: 600")}\">Installation</h2>"
                + $"<p dir=\"auto\" style=\"{Style("margin-top: 0px; margin-bottom: 16px; ")}\">Install the package from NuGet. It needs <strong style=\"box-sizing: border-box; font-weight: 600;\">.NET 10</strong> or later and runs on {code}win-x64</code> only.</p>"
                + $"<div class=\"highlight highlight-source-shell notranslate position-relative overflow-auto\" dir=\"auto\" style=\"{Style("position: relative !important; overflow: auto !important; margin-bottom: 16px; display: flex; justify-content: space-between; ")}\"><pre style=\"box-sizing: border-box; font-family: {GitHubMono}; font-size: 13.6px; margin-top: 0px; margin-bottom: 0px; overflow-wrap: normal; padding: 16px; overflow: auto; line-height: 1.45; color: rgb(240, 246, 252); background-color: rgb(21, 27, 35); border-radius: 6px; word-break: normal; min-height: 52px;\">dotnet add package Sample.Capture --version 2.4.0\ndotnet build -c Release   <span class=\"pl-c\" style=\"box-sizing: border-box; color: rgb(145, 152, 161);\"><span class=\"pl-c\" style=\"box-sizing: border-box; color: rgb(145, 152, 161);\">#</span> about 40 s</span></pre></div>"
                + $"<p dir=\"auto\" style=\"{Style("margin-top: 0px; margin-bottom: 16px; ")}\">Before you start:</p>"
                + $"<ul class=\"contains-task-list\" dir=\"auto\" style=\"{Style("padding-left: 2em; margin-top: 0px; margin-bottom: 16px; ")}\"><li style=\"box-sizing: border-box;\">Read <a href=\"https://github.com/example/sample/blob/main/docs/guide.md\" style=\"box-sizing: border-box; background-color: rgba(0, 0, 0, 0); color: rgb(68, 147, 248); text-decoration: underline; text-underline-offset: 0.2rem;\">the guide</a></li><li class=\"task-list-item\" style=\"box-sizing: border-box; list-style-type: none; margin-top: 0.25em;\"><input type=\"checkbox\" id=\"\" disabled=\"\" class=\"task-list-item-checkbox\" checked=\"\" style=\"box-sizing: border-box; margin: 0px 0.2em 0.25em -1.4em;\"><span> </span>Turn off the old service</li><li class=\"task-list-item\" style=\"box-sizing: border-box; list-style-type: none; margin-top: 0.25em;\"><input type=\"checkbox\" id=\"\" disabled=\"\" class=\"task-list-item-checkbox\"><span> </span>Copy {code}settings.json</code> to the new folder</li></ul>",
                "https://github.com/example/sample"));
    }

    private static PinHtmlSample CreateChatAnswer()
    {
        const string fonts = "ui-sans-serif, -apple-system, system-ui, \"Segoe UI\", Helvetica, \"Apple Color Emoji\", Arial, sans-serif, \"Segoe UI Emoji\", \"Segoe UI Symbol\"";
        string Style(string own = "", string size = "16px") => Browser("rgb(13, 13, 13)", "rgb(255, 255, 255)", fonts, size, own);
        const string code = "<code data-start=\"1\" data-end=\"9\" style=\"font-family: ui-monospace, SFMono-Regular, &quot;SF Mono&quot;, Menlo, Consolas, monospace; font-size: 0.875em; font-weight: 500; background-color: rgb(236, 236, 236); border-radius: 0.25rem; padding: 0.15rem 0.3rem;\">";
        const string mono = "font-family: ui-monospace, SFMono-Regular, &quot;SF Mono&quot;, Menlo, Consolas, monospace";
        return new("대화형 답변",
            "두 방법의 차이는 언제 다시 그리느냐입니다. 창 크기가 자주 바뀌면 Measure()를 매번 부르는 쪽이 느립니다.\r\n\r\n1. 캐시를 쓰는 방법\r\n처음 한 번만 폭을 잽니다.\r\n\r\n글자가 바뀌면 _cache를 비웁니다.\r\n\r\n그릴 때는 저장한 값만 읽습니다.\r\n\r\ncsharp\r\nif (_cache is null)\r\n    _cache = Measure(text);\r\nreturn _cache.Value;\r\n2. 고르는 기준\r\n글이 자주 바뀌는 화면이라면 캐시가 도움이 되지 않습니다.",
            Clipboard($"<p data-start=\"0\" data-end=\"66\" data-is-last-node=\"\" style=\"{Style("border: 0px solid rgba(13, 13, 13, 0.1); margin-top: 0px; margin-bottom: 1rem; ")}\">두 방법의 차이는 <strong data-start=\"11\" data-end=\"26\" style=\"font-weight: 600;\">언제 다시 그리느냐</strong>입니다. 창 크기가 자주 바뀌면 {code}Measure()</code>를 매번 부르는 쪽이 느립니다.</p>"
                + $"<h3 data-start=\"68\" style=\"{Style("margin-top: 1rem; margin-bottom: 0.5rem; ", "18px").Replace("font-weight: 400", "font-weight: 600")}\">1. 캐시를 쓰는 방법</h3>"
                + $"<ul data-start=\"82\" style=\"{Style("list-style-type: disc; margin: 0.5rem 0px 1.25rem; padding: 0px 0px 0px 1.625rem; ")}\"><li data-start=\"82\"><p data-start=\"84\" style=\"margin-top: 0px; margin-bottom: 0px;\">처음 한 번만 폭을 잽니다.</p></li><li><p style=\"margin-top: 0.5em; margin-bottom: 0px;\">글자가 바뀌면 {code}_cache</code>를 비웁니다.</p></li><li><p style=\"margin-top: 0.5em; margin-bottom: 0px;\">그릴 때는 저장한 값만 읽습니다.</p></li></ul>"
                + $"<pre class=\"overflow-visible!\" style=\"{Style("margin: 0px; ").Replace("font-family", "font-feature-settings: normal; font-family").Replace("white-space: normal", "white-space: pre")}\"><div class=\"contain-inline-size rounded-2xl relative bg-token-sidebar-surface-primary\" style=\"border-radius: 1rem; background-color: rgb(249, 249, 249); {mono};\"><div class=\"flex items-center text-xs font-sans justify-between h-9\" style=\"align-items: center; display: flex; height: 2.25rem; font-size: 0.75rem; color: rgb(93, 93, 93);\">csharp</div><div class=\"sticky top-9\"><div class=\"absolute end-0 bottom-0\"><button class=\"flex gap-1 items-center select-none py-1\" aria-label=\"복사\" style=\"user-select: none; font-size: 12px;\">코드 복사</button></div></div><div class=\"overflow-y-auto p-4\" dir=\"ltr\" style=\"overflow-y: auto; padding: 1rem;\"><code class=\"whitespace-pre! language-csharp\" style=\"{mono}; font-size: 14px; white-space: pre !important;\"><span><span class=\"hljs-keyword\" style=\"color: rgb(0, 0, 255);\">if</span><span> (_cache </span><span class=\"hljs-keyword\" style=\"color: rgb(0, 0, 255);\">is</span><span> </span><span class=\"hljs-literal\" style=\"color: rgb(163, 21, 21);\">null</span><span>)\n    _cache = Measure(text);\n</span><span class=\"hljs-keyword\" style=\"color: rgb(0, 0, 255);\">return</span><span> _cache.Value;\n</span></span></code></div></div></pre>"
                + $"<h3 style=\"{Style("margin-top: 1rem; margin-bottom: 0.5rem; ", "18px").Replace("font-weight: 400", "font-weight: 600")}\">2. 고르는 기준</h3>"
                + $"<p data-start=\"301\" style=\"{Style("margin-top: 0px; margin-bottom: 0px; ")}\">글이 자주 바뀌는 화면이라면 <em data-start=\"318\" style=\"font-style: italic;\">캐시가 도움이 되지 않습니다</em>.</p>"));
    }

    private static PinHtmlSample CreateNotionPage()
    {
        const string fonts = "ui-sans-serif, -apple-system, BlinkMacSystemFont, \"Segoe UI Variable Display\", \"Segoe UI\", Helvetica, Arial, sans-serif";
        string Style(string own = "") => Browser("rgb(44, 44, 43)", "rgb(255, 255, 255)", fonts, "16px", own);
        return new("Notion 목록",
            "이번 주 할 일\r\n배송지 변경 요청 3건 처리\r\n담당: 물류팀\r\n마감: 수요일\r\n환불 규정 문구 검토\r\n금요일까지 재고 조사",
            Clipboard($"<h3 style=\"{Style("margin: 0px; ").Replace("font-size: 16px", "font-size: 1.25em").Replace("font-weight: 400", "font-weight: 600")}\">이번 주 할 일</h3>"
                + $"<ul style=\"{Style()}\"><li>배송지 변경 요청 <span style=\"font-weight: 600;\">3건</span> 처리<ul><li>담당: 물류팀</li><li>마감: <span style=\"color: rgb(205, 60, 58);\">수요일</span></li></ul></li><li>환불 규정 문구 검토</li><li><span style=\"background: rgb(251, 243, 219);\">금요일까지</span> 재고 조사</li></ul>",
                "https://www.notion.so/example"));
    }

    private static PinHtmlSample CreateConfluencePage()
    {
        const string fonts = "\"Atlassian Sans\", ui-sans-serif, -apple-system, BlinkMacSystemFont, \"Segoe UI\", Ubuntu, \"Helvetica Neue\", sans-serif";
        string Style(string own = "") => Browser("rgb(41, 42, 46)", "rgb(255, 255, 255)", fonts, "16px", own);
        const string head = "<th rowspan=\"1\" colspan=\"1\" class=\"pm-table-header-content-wrap\" style=\"border-width: 1px 0px 0px 1px; padding: 8px; min-width: 48px; font-weight: normal; vertical-align: top; background-color: rgb(240, 241, 242); position: relative;\"><p data-local-id=\"1\" style=\"font-size: 1em; margin: 0px;\"><strong data-renderer-mark=\"true\">";
        const string cell = "<td rowspan=\"1\" colspan=\"1\" style=\"border-width: 1px 0px 0px 1px; padding: 8px; vertical-align: top;\"><p style=\"font-size: 1em; margin: 0px;\">";
        return new("Confluence 글과 표",
            "배포 절차\r\n운영 반영은 매주 목요일 오후에 진행합니다. 담당자가 없으면 다음 주로 미룹니다.\r\n\r\n단계\t담당\t걸리는 시간\r\n패키지 확인\r\n\r\n서명\r\n\r\n해시\r\n\r\n김하늘\t15분\r\n스테이징 반영\t이도윤\t40분\r\n운영 반영\t박서준\t1시간 20분\r\n문제가 생기면 #release 채널에 먼저 알립니다.",
            Clipboard($"<h2 data-renderer-start-pos=\"2\" style=\"{Style("margin: 0px; ").Replace("font-size: 16px", "font-size: 1.42857em").Replace("font-weight: 400", "font-weight: 653")}\">배포 절차</h2>"
                + $"<p data-renderer-start-pos=\"9\" style=\"{Style("margin: 0.75rem 0px 0px; ")}\">운영 반영은 매주 <strong data-renderer-mark=\"true\" style=\"font-weight: bolder;\">목요일 오후</strong>에 진행합니다. 담당자가 없으면 다음 주로 미룹니다.</p>"
                + $"<div class=\"pm-table-container\" style=\"{Style("margin: 0px auto 16px; ")}\"><div class=\"pm-table-wrapper\"><table data-number-column=\"false\" style=\"border-collapse: collapse; margin: 24px 0px 0px; width: 760px; font-size: 16px;\"><colgroup><col style=\"width: 253px;\"><col style=\"width: 253px;\"><col style=\"width: 253px;\"></colgroup><tbody style=\"border-bottom: none;\">"
                + $"<tr>{head}단계</strong></p></th>{head}담당</strong></p></th>{head}걸리는 시간</strong></p></th></tr>"
                + $"<tr>{cell}패키지 확인</p><ul style=\"margin: 12px 0px 0px;\"><li><p style=\"margin: 0px;\">서명</p></li><li><p style=\"margin: 4px 0px 0px;\">해시</p></li></ul></td>{cell}김하늘</p></td>{cell}15분</p></td></tr>"
                + $"<tr>{cell}스테이징 반영</p></td>{cell}이도윤</p></td>{cell}40분</p></td></tr>"
                + $"<tr>{cell}운영 반영</p></td>{cell}박서준</p></td><td rowspan=\"1\" colspan=\"1\" style=\"padding: 8px; background-color: rgb(253, 230, 158);\"><p style=\"margin: 0px;\">1시간 20분</p></td></tr></tbody></table></div></div>"
                + $"<p style=\"{Style("margin: 0.75rem 0px 0px; ")}\">문제가 생기면 <code style=\"font-family: &quot;Atlassian Mono&quot;, ui-monospace, Menlo, monospace; font-size: 0.875em; background-color: rgba(5, 21, 36, 0.06); border-radius: 3px; padding: 2px 0.5ch;\">#release</code> 채널에 먼저 알립니다.</p>",
                "https://example.atlassian.net/wiki/spaces/OPS/pages/1"));
    }

    private static PinHtmlSample CreateSlackMessage()
    {
        const string look = "color: rgb(29, 28, 29); font-family: Slack-Lato, Slack-Fractions, appleLogo, sans-serif; font-size: 15px; font-style: normal; font-variant-ligatures: common-ligatures; font-weight: 400; letter-spacing: normal; text-align: left; white-space: normal; background-color: rgb(248, 248, 248); display: inline !important; float: none;";
        return new("Slack 메시지",
            "결제 서버 배포 끝났습니다 :tada:\r\n재시작은 systemctl restart pay 로 해 주세요. 로그는 오늘 안에 정리합니다.\r\n확인한 것\r\n카드 승인 12건\r\n부분 취소 2건",
            Clipboard($"<meta charset='utf-8'><b data-stringify-type=\"bold\" style=\"box-sizing: inherit; {look.Replace("font-weight: 400", "font-weight: 700").Replace("display: inline !important; float: none;", "")}\">결제 서버</b><span style=\"{look}\"> 배포 끝났습니다 </span><img src=\"https://a.slack-edge.com/production-standard-emoji-assets/14.0/google-medium/1f389.png\" aria-label=\"tada 이모티콘\" alt=\":tada:\" data-stringify-type=\"emoji\" style=\"box-sizing: inherit; width: 22px;\"><br style=\"box-sizing: inherit; color: rgb(29, 28, 29);\">"
                + $"<span style=\"{look}\">재시작은 </span><code data-stringify-type=\"code\" class=\"c-mrkdwn__code\" style=\"box-sizing: inherit; font-variant-ligatures: none; tab-size: 4; font-size: 12px; font-family: Monaco, Menlo, Consolas, &quot;Courier New&quot;, monospace !important; white-space: pre-wrap; border: 1px solid rgba(29, 28, 29, 0.13); color: rgb(192, 19, 67); background-color: rgba(29, 28, 29, 0.04);\">systemctl restart pay</code><span style=\"{look}\"> 로 해 주세요. </span><s data-stringify-type=\"strike\" style=\"box-sizing: inherit; {look.Replace("display: inline !important; float: none;", "")}\">로그는 오늘 안에 정리합니다.</s>"
                + $"<div class=\"p-rich_text_section\" style=\"box-sizing: inherit; {look.Replace("display: inline !important; float: none;", "")}\">확인한 것</div><ul data-stringify-type=\"unordered-list\" class=\"p-rich_text_list p-rich_text_list__bullet\" data-indent=\"0\" style=\"box-sizing: inherit; margin: 0px; padding: 0px; list-style-type: none; {look.Replace("display: inline !important; float: none;", "")}\"><li data-stringify-indent=\"0\" style=\"box-sizing: inherit; margin-left: 28px; list-style-type: disc;\">카드 승인 12건</li><li data-stringify-indent=\"0\" style=\"box-sizing: inherit; margin-left: 28px; list-style-type: disc;\">부분 취소 2건</li></ul>"));
    }

    private static PinHtmlSample CreateWordDocument()
    {
        const string runs = "mso-ascii-theme-font:minor-fareast;mso-hansi-theme-font:minor-fareast";
        string Item(string level, string marker, string font, string text) =>
            $"<p class=MsoListParagraph style='margin-left:{(level == "1" ? "38.0" : "60.0")}pt;mso-para-margin-left:\r\n0gd;text-indent:-18.0pt;mso-list:l0 level{level} lfo1'><![if !supportLists]><span\r\nlang=EN-US style='{font}'><span style='mso-list:Ignore'>{marker}<span\r\nstyle='font:7.0pt \"Times New Roman\"'>&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;\r\n</span></span></span><![endif]>{text}<span lang=EN-US><o:p></o:p></span></p>\r\n\r\n";
        string Cell(string text, string look) =>
            $"  <td width=200 valign=top style='width:150.2pt;border:solid windowtext 1.0pt;\r\n  mso-border-alt:solid windowtext .5pt;{look}padding:0cm 5.4pt 0cm 5.4pt'>\r\n  <p class=MsoNormal style='margin-bottom:0cm;line-height:normal'>{text}<span\r\n  lang=EN-US><o:p></o:p></span></p>\r\n  </td>\r\n";
        return new("Word 문서",
            "1.\t점검 절차\r\n이 문서는 현장 점검 절차를 정리한 것입니다. 점검은 두 사람이 함께 진행하며, 기록은 당일에 제출합니다.\r\n1.\t전원을 차단하고 표지판을 세웁니다.\r\n2.\t밸브를 잠급니다. (반드시 잔압 확인)\r\n·\t압력계가 0을 가리키는지 봅니다.\r\n·\t배수 밸브를 엽니다.\r\n3.\t이상이 있으면 담당자 à 관리자 순서로 알립니다.\r\n항목\t기준\r\n압력\t0.2 MPa 이하\r\n온도\t60 ℃ 이하\r\n",
            "Version:1.0\r\nStartHTML:0000000105\r\nEndHTML:0000048999\r\nStartFragment:0000044000\r\nEndFragment:0000048900\r\n\r\n"
            + "<html xmlns:v=\"urn:schemas-microsoft-com:vml\"\r\nxmlns:o=\"urn:schemas-microsoft-com:office:office\"\r\nxmlns:w=\"urn:schemas-microsoft-com:office:word\"\r\nxmlns=\"http://www.w3.org/TR/REC-html40\">\r\n\r\n<head>\r\n<meta http-equiv=Content-Type content=\"text/html; charset=utf-8\">\r\n<meta name=ProgId content=Word.Document>\r\n<meta name=Generator content=\"Microsoft Word 15\">\r\n<link rel=File-List\r\nhref=\"file:///C:/Users/user/AppData/Local/Temp/msohtmlclip1/01/clip_filelist.xml\">\r\n"
            + "<!--[if gte mso 9]><xml>\r\n <w:WordDocument>\r\n  <w:View>Normal</w:View>\r\n  <w:Zoom>0</w:Zoom>\r\n </w:WordDocument>\r\n</xml><![endif]-->\r\n"
            + "<style>\r\n<!--\r\n /* Font Definitions */\r\n @font-face\r\n\t{font-family:Wingdings;\r\n\tpanose-1:5 0 0 0 0 0 0 0 0 0;}\r\n@font-face\r\n\t{font-family:\"맑은 고딕\";\r\n\tpanose-1:2 11 5 3 2 0 0 2 0 4;}\r\n /* Style Definitions */\r\n p.MsoNormal, li.MsoNormal, div.MsoNormal\r\n\t{mso-style-unhide:no;\r\n\tmso-style-qformat:yes;\r\n\tmso-style-parent:\"\";\r\n\tmargin-top:0cm;\r\n\tmargin-right:0cm;\r\n\tmargin-bottom:8.0pt;\r\n\tmargin-left:0cm;\r\n\ttext-align:justify;\r\n\ttext-justify:inter-ideograph;\r\n\tline-height:107%;\r\n\tmso-pagination:none;\r\n\ttext-autospace:none;\r\n\tword-break:break-hangul;\r\n\tfont-size:10.0pt;\r\n\tmso-bidi-font-size:11.0pt;\r\n\tfont-family:\"맑은 고딕\";\r\n\tmso-ascii-font-family:\"맑은 고딕\";}\r\nh1\r\n\t{mso-style-priority:9;\r\n\tmargin-top:14.0pt;\r\n\tmargin-bottom:4.0pt;\r\n\tpage-break-after:avoid;\r\n\tfont-size:14.0pt;\r\n\tfont-family:\"맑은 고딕\";\r\n\tcolor:black;\r\n\tfont-weight:normal;}\r\np.MsoListParagraph, li.MsoListParagraph, div.MsoListParagraph\r\n\t{mso-style-priority:34;\r\n\tmargin-top:0cm;\r\n\tmargin-bottom:8.0pt;\r\n\tmargin-left:40.0pt;\r\n\tmso-para-margin-left:4.0gd;\r\n\ttext-align:justify;\r\n\tfont-size:10.0pt;\r\n\tfont-family:\"맑은 고딕\";}\r\n /* Page Definitions */\r\n @page WordSection1\r\n\t{size:595.3pt 841.9pt;\r\n\tmargin:3.0cm 72.0pt 72.0pt 72.0pt;}\r\ndiv.WordSection1\r\n\t{page:WordSection1;}\r\n /* List Definitions */\r\n @list l0\r\n\t{mso-list-id:1167984;\r\n\tmso-list-type:hybrid;}\r\n@list l0:level1\r\n\t{mso-level-tab-stop:none;\r\n\tmso-level-number-position:left;}\r\nol\r\n\t{margin-bottom:0cm;}\r\nul\r\n\t{margin-bottom:0cm;}\r\n-->\r\n</style>\r\n"
            + "<!--[if gte mso 10]>\r\n<style>\r\n /* Style Definitions */\r\n table.MsoNormalTable\r\n\t{font-size:10.0pt;}\r\n</style>\r\n<![endif]-->\r\n</head>\r\n\r\n<body lang=KO style='tab-interval:40.0pt;word-wrap:break-word;text-justify-trim:\r\npunctuation'>\r\n<!--StartFragment-->\r\n\r\n"
            + "<h1 style='margin-left:20.0pt;text-indent:-20.0pt;mso-list:l1 level1 lfo2'><![if !supportLists]><span\r\nlang=EN-US><span style='mso-list:Ignore'>1.<span style='font:7.0pt \"Times New Roman\"'>&nbsp;&nbsp;\r\n</span></span></span><![endif]>점검 절차<span lang=EN-US><o:p></o:p></span></h1>\r\n\r\n"
            + $"<p class=MsoNormal>이 문서는 <b><span style='{runs}'>현장\r\n점검</span></b> 절차를 정리한 것입니다<span lang=EN-US>. </span>점검은 <span\r\nstyle='background:yellow;mso-highlight:yellow'>두 사람이 함께</span> 진행하며<span\r\nlang=EN-US>, </span>기록은 <span style='color:#C00000'>당일에</span> 제출합니다<span\r\nlang=EN-US>.<o:p></o:p></span></p>\r\n\r\n"
            + Item("1", "1.", "mso-bidi-font-family:\"맑은 고딕\"", "전원을 차단하고 표지판을 세웁니다<span lang=EN-US>.</span>")
            + Item("1", "2.", "mso-bidi-font-family:\"맑은 고딕\"", "밸브를 잠급니다<span lang=EN-US>. (</span><b>반드시 잔압 확인</b><span\r\nlang=EN-US>)</span>")
            + Item("2", "·", "font-family:Symbol;mso-fareast-font-family:Symbol", "압력계가 <span lang=EN-US>0</span>을 가리키는지 봅니다<span lang=EN-US>.</span>")
            + Item("2", "·", "font-family:Symbol;mso-fareast-font-family:Symbol", "배수 밸브를 엽니다<span lang=EN-US>.</span>")
            + Item("1", "3.", "mso-bidi-font-family:\"맑은 고딕\"", "이상이 있으면 담당자 <span lang=EN-US\r\nstyle='font-family:Wingdings;mso-ascii-font-family:\"맑은 고딕\";mso-char-type:\r\nsymbol;mso-symbol-font-family:Wingdings'><span style='mso-char-type:symbol;\r\nmso-symbol-font-family:Wingdings'>à</span></span> 관리자 순서로 알립니다<span lang=EN-US>.</span>")
            + "<table class=MsoTableGrid border=1 cellspacing=0 cellpadding=0\r\n style='border-collapse:collapse;border:none;mso-border-alt:solid windowtext .5pt'>\r\n <tr style='mso-yfti-irow:0;mso-yfti-firstrow:yes'>\r\n"
            + Cell("<b>항목</b>", "background:#D9E2F3;") + Cell("<b>기준</b>", "background:#D9E2F3;") + " </tr>\r\n <tr style='mso-yfti-irow:1'>\r\n"
            + Cell("압력", "") + Cell("<span lang=EN-US>0.2 MPa </span>이하", "") + " </tr>\r\n <tr style='mso-yfti-irow:2;mso-yfti-lastrow:yes'>\r\n"
            + Cell("온도", "") + Cell("<span lang=EN-US>60 </span>℃ 이하", "") + " </tr>\r\n</table>\r\n\r\n<!--EndFragment-->\r\n</body>\r\n\r\n</html>\r\n");
    }

    private static PinHtmlSample CreateOutlookMail()
    {
        string Line(string text) => $"<p class=MsoNormal>{text}<span lang=EN-US><o:p></o:p></span></p>\r\n\r\n";
        const string empty = "<p class=MsoNormal><span lang=EN-US><o:p>&nbsp;</o:p></span></p>\r\n\r\n";
        return new("Outlook 메일",
            "안녕하세요, 구매팀 정민재입니다.\r\n\r\n요청하신 견적을 첨부합니다. 금액은 부가세 별도이며, 1월 9일까지 유효합니다.\r\n\r\n확인하실 내용\r\n- 수량 변경 시 단가가 달라집니다\r\n- 납품은 발주 후 10일입니다\r\n\r\n문의: https://example.com/quote\r\n\r\n감사합니다.\r\n정민재 드림\r\n",
            "Version:1.0\r\nStartHTML:0000000105\r\nEndHTML:0000009999\r\nStartFragment:0000000141\r\nEndFragment:0000009963\r\n\r\n<html xmlns:o=\"urn:schemas-microsoft-com:office:office\" xmlns=\"http://www.w3.org/TR/REC-html40\">\r\n<head>\r\n<meta name=Generator content=\"Microsoft Word 15 (filtered medium)\">\r\n<style><!--\r\n/* Style Definitions */\r\np.MsoNormal, li.MsoNormal, div.MsoNormal\r\n\t{margin:0cm;\r\n\tfont-size:11.0pt;\r\n\tfont-family:\"맑은 고딕\";}\r\na:link, span.MsoHyperlink\r\n\t{mso-style-priority:99;\r\n\tcolor:#0563C1;\r\n\ttext-decoration:underline;}\r\n--></style>\r\n</head>\r\n<body lang=KO link=\"#0563C1\" vlink=\"#954F72\" style='word-wrap:break-word'>\r\n<!--StartFragment-->\r\n\r\n"
            + Line("안녕하세요<span lang=EN-US>, </span>구매팀 정민재입니다<span lang=EN-US>.</span>") + empty
            + Line("요청하신 견적을 첨부합니다<span lang=EN-US>. </span>금액은 <b>부가세 별도</b>이며<span lang=EN-US>, <b><span style='color:red'>1</span></b></span><b><span style='color:red'>월 <span lang=EN-US>9</span>일까지</span></b> 유효합니다<span lang=EN-US>.</span>") + empty
            + Line("<b>확인하실 내용</b>") + Line("<span lang=EN-US>- </span>수량 변경 시 단가가 달라집니다") + Line("<span lang=EN-US>- </span>납품은 발주 후 <span lang=EN-US>10</span>일입니다") + empty
            + Line("문의<span lang=EN-US>: <a href=\"https://example.com/quote\">https://example.com/quote</a></span>") + empty
            + Line("감사합니다<span lang=EN-US>.</span>") + Line("정민재 드림")
            + "<!--EndFragment-->\r\n</body>\r\n</html>\r\n");
    }

    private static PinHtmlSample CreateGoogleDocs()
    {
        string Text(string text, string own = "font-weight:400;", string size = "11pt") =>
            $"<span style=\"font-size:{size};font-family:Arial,sans-serif;color:#000000;background-color:transparent;{own}font-style:normal;font-variant:normal;text-decoration:none;vertical-align:baseline;white-space:pre;white-space:pre-wrap;\">{text}</span>";
        const string line = "<p dir=\"ltr\" style=\"line-height:1.38;margin-top:0pt;margin-bottom:0pt;\">";
        const string item = "<li dir=\"ltr\" style=\"list-style-type:disc;font-size:11pt;font-family:Arial,sans-serif;color:#000000;background-color:transparent;font-weight:400;font-style:normal;font-variant:normal;text-decoration:none;vertical-align:baseline;white-space:pre;\" aria-level=\"1\"><p dir=\"ltr\" style=\"line-height:1.38;margin-top:0pt;margin-bottom:0pt;\" role=\"presentation\">";
        return new("Google 문서",
            "Trip checklist\r\nEverything has to fit in one cabin bag.\r\nWe leave at 6:40 from platform 3.\r\n\r\nPacking\r\nPassport and tickets\r\nPlug adapter\r\nType G, two of them\r\nRain jacket",
            Clipboard("<meta charset='utf-8'><meta charset=\"utf-8\"><b style=\"font-weight:normal;\" id=\"docs-internal-guid-0e2f5c1a-7fff-1111-2222-333344445555\">"
                + $"<h1 dir=\"ltr\" style=\"line-height:1.38;margin-top:20pt;margin-bottom:6pt;\">{Text("Trip checklist", size: "20pt")}</h1>"
                + line + Text("Everything has to fit in ") + Text("one cabin bag", "font-weight:700;") + Text(".") + "</p>"
                + line + Text("We leave at ") + Text("6:40", "font-weight:400;").Replace("text-decoration:none", "text-decoration:underline") + Text(" from platform 3.") + "</p><br />"
                + $"<h2 dir=\"ltr\" style=\"line-height:1.38;margin-top:18pt;margin-bottom:6pt;\">{Text("Packing", size: "16pt")}</h2>"
                + $"<ul style=\"margin-top:0;margin-bottom:0;padding-inline-start:48px;\">{item}{Text("Passport and tickets")}</p></li>{item}{Text("Plug adapter")}</p></li><ul style=\"margin-top:0;margin-bottom:0;padding-inline-start:48px;\">{item.Replace("disc", "circle").Replace("aria-level=\"1\"", "aria-level=\"2\"")}{Text("Type G, two of them")}</p></li></ul>{item}{Text("Rain jacket")}</p></li></ul></b><br class=\"Apple-interchange-newline\">"));
    }

    private static PinHtmlSample CreateFirefox() => new("Firefox",
        "Release notes\r\n\r\nThis version fixes two crashes and adds one setting.\r\n\r\n    Opening a folder with 10,000 files no longer freezes the list\r\n    The preview keeps its zoom\r\n\r\nUse Settings > Advanced to turn it off. See the full list.",
        Clipboard("<h2 id=\"release-notes\">Release notes</h2>\n<p>This version fixes <strong>two crashes</strong> and adds one setting.</p>\n<ul>\n<li>Opening a folder with 10,000 files no longer freezes the list</li>\n<li>The preview keeps its zoom</li>\n</ul>\n<p>Use <code>Settings &gt; Advanced</code> to turn it off. See <a href=\"https://example.com/changes\">the full list</a>.</p>"));

    private static PinHtmlSample CreateNewsArticle()
    {
        const string fonts = "\"Noto Sans KR\", \"Malgun Gothic\", \"맑은 고딕\", Dotum, sans-serif";
        string Style(string own = "") => Browser("rgb(51, 51, 51)", "rgb(255, 255, 255)", fonts, "18px", own);
        return new("기사",
            "새 도서관, 밤 10시까지 연다\r\n이서연 기자 2026.12.21 09:30\r\n지난달 문을 연 시립 도서관\r\n지난달 문을 연 시립 도서관. 시청 제공\r\n시립 도서관이 내년 1월부터 평일 운영 시간을 밤 10시까지 늘린다. 주말에는 지금처럼 오후 6시에 닫는다.\r\n\r\n도서관 관계자는 \"퇴근 뒤에 찾는 시민이 많아 시간을 늘리기로 했다\"고 말했다.",
            Clipboard($"<h1 style=\"{Style("margin: 0px 0px 12px; line-height: 1.4; ").Replace("font-size: 18px", "font-size: 32px").Replace("font-weight: 400", "font-weight: 700")}\">새 도서관, 밤 10시까지 연다</h1>"
                + $"<div class=\"byline\" style=\"{Style("margin: 0px; padding: 0px; ").Replace("font-size: 18px", "font-size: 14px").Replace("rgb(51, 51, 51)", "rgb(119, 119, 119)")}\">이서연 기자 <span>2026.12.21 09:30</span></div>"
                + $"<figure style=\"{Style("margin: 24px 0px; ")}\"><img src=\"https://news.example.com/photo/1.jpg\" alt=\"지난달 문을 연 시립 도서관\" width=\"720\"><figcaption style=\"font-size: 14px; color: rgb(119, 119, 119);\">지난달 문을 연 시립 도서관. 시청 제공</figcaption></figure>"
                + $"<p style=\"{Style("margin: 0px 0px 24px; line-height: 1.8; ")}\">시립 도서관이 내년 1월부터 평일 운영 시간을 밤 10시까지 늘린다. 주말에는 지금처럼 오후 6시에 닫는다.</p>"
                + $"<p style=\"{Style("margin: 0px; line-height: 1.8; ")}\">도서관 관계자는 \"퇴근 뒤에 찾는 시민이 많아 시간을 늘리기로 했다\"고 말했다.</p>",
                "https://news.example.com/1"));
    }

    private static PinHtmlSample CreateDarkChat()
    {
        // The message list paints its own backdrop, so the copied spans name no background.
        const string look = "color: rgb(219, 222, 225); font-family: &quot;gg sans&quot;, &quot;Noto Sans&quot;, &quot;Helvetica Neue&quot;, Helvetica, Arial, sans-serif; font-size: 16px; font-weight: 400; letter-spacing: normal; text-align: left; white-space: break-spaces; display: inline !important; float: none;";
        return new("어두운 채팅",
            "빌드가 또 깨졌어요\r\n어제 올린 설정 때문인 것 같아요. 확인하고 다시 말씀드릴게요",
            Clipboard($"<meta charset='utf-8'><span style=\"{look}\">빌드가 또 깨졌어요\n어제 올린 <strong style=\"font-weight: 700;\">설정</strong> 때문인 것 같아요. 확인하고 다시 말씀드릴게요</span>"));
    }

    private static PinHtmlSample CreateWebTable()
    {
        const string cell = "padding: 10px 16px; border-bottom: 1px solid rgb(229, 231, 235);";
        return new("웹 표",
            "기능\t무료\t팀\r\n저장 공간\t5 GB\t1 TB\r\n사용자\t1명\t제한 없음\r\n기록 보관\t30일\t1년",
            Clipboard($"<table style=\"border-collapse: collapse; color: rgb(17, 24, 39); font-family: Pretendard, sans-serif; font-size: 14px; background-color: rgb(255, 255, 255);\"><thead><tr style=\"background-color: rgb(243, 244, 246);\"><th style=\"{cell} text-align: left;\">기능</th><th style=\"{cell} text-align: right;\">무료</th><th style=\"{cell} text-align: right;\">팀</th></tr></thead><tbody>"
                + $"<tr><td style=\"{cell}\">저장 공간</td><td style=\"{cell} text-align: right;\">5 GB</td><td style=\"{cell} text-align: right; font-weight: 700; color: rgb(37, 99, 235);\">1 TB</td></tr>"
                + $"<tr><td style=\"{cell}\">사용자</td><td style=\"{cell} text-align: right;\">1명</td><td style=\"{cell} text-align: right; font-weight: 700; color: rgb(37, 99, 235);\">제한 없음</td></tr>"
                + $"<tr><td style=\"{cell}\">기록 보관</td><td style=\"{cell} text-align: right;\">30일</td><td style=\"{cell} text-align: right; font-weight: 700; color: rgb(37, 99, 235);\">1년</td></tr></tbody></table>",
                "https://example.com/pricing"));
    }

    private static PinHtmlSample CreateExcelTable() => new("Excel 표",
        "품목\t수량\t단가\r\n27형 모니터\t4\t389,000\r\n기계식 키보드\t6\t129,000\r\n",
        "Version:1.0\r\nStartHTML:0000000105\r\nEndHTML:0000002000\r\nStartFragment:0000001200\r\nEndFragment:0000001900\r\n\r\n<html xmlns:x=\"urn:schemas-microsoft-com:office:excel\"\r\nxmlns=\"http://www.w3.org/TR/REC-html40\">\r\n\r\n<head>\r\n<meta http-equiv=Content-Type content=\"text/html; charset=utf-8\">\r\n<meta name=ProgId content=Excel.Sheet>\r\n<style>\r\n<!--table\r\n\t{mso-displayed-decimal-separator:\"\\.\";}\r\n@page\r\n\t{margin:.75in .7in .75in .7in;}\r\ntr\r\n\t{mso-height-source:auto;}\r\nbr\r\n\t{mso-data-placement:same-cell;}\r\ntd\r\n\t{padding-top:1px;\r\n\tcolor:black;\r\n\tfont-size:11.0pt;\r\n\tfont-weight:400;\r\n\tfont-family:\"맑은 고딕\", monospace;\r\n\ttext-align:general;\r\n\twhite-space:nowrap;}\r\n.xl65\r\n\t{font-weight:700;\r\n\ttext-align:center;\r\n\tbackground:#D9E1F2;\r\n\tmso-pattern:black none;}\r\n.xl66\r\n\t{mso-number-format:\"\\#\\,\\#\\#0\";}\r\n-->\r\n</style>\r\n</head>\r\n\r\n<body link=\"#0563C1\" vlink=\"#954F72\">\r\n\r\n<table border=0 cellpadding=0 cellspacing=0 width=276 style='border-collapse:\r\n collapse;width:207pt'>\r\n<!--StartFragment-->\r\n <col width=132 style='width:99pt'>\r\n <col width=72 span=2 style='width:54pt'>\r\n <tr height=22 style='height:16.5pt'>\r\n  <td height=22 class=xl65 width=132 style='height:16.5pt;width:99pt'>품목</td>\r\n  <td class=xl65 width=72 style='width:54pt'>수량</td>\r\n  <td class=xl65 width=72 style='width:54pt'>단가</td>\r\n </tr>\r\n <tr height=22 style='height:16.5pt'>\r\n  <td height=22 style='height:16.5pt'>27형 모니터</td>\r\n  <td align=right>4</td>\r\n  <td class=xl66 align=right>389,000</td>\r\n </tr>\r\n <tr height=22 style='height:16.5pt'>\r\n  <td height=22 style='height:16.5pt'>기계식 키보드</td>\r\n  <td align=right>6</td>\r\n  <td class=xl66 align=right>129,000</td>\r\n </tr>\r\n<!--EndFragment-->\r\n</table>\r\n\r\n</body>\r\n\r\n</html>\r\n");

    private static PinHtmlSample CreateEncyclopedia()
    {
        const string fonts = "sans-serif";
        string Style(string own = "") => Browser("rgb(32, 33, 34)", "rgb(255, 255, 255)", fonts, "14px", own);
        const string link = "style=\"text-decoration: none; color: rgb(51, 102, 204); background: none; overflow-wrap: break-word;\"";
        return new("백과사전",
            "물(H2O)은 산소와 수소가 결합한 화합물이다.[1] 1기압에서 100 °C에 끓는다.",
            Clipboard($"<p style=\"{Style("margin: 0.5em 0px 1em; ")}\"><b>물</b>(<b>H<sub style=\"line-height: 1; font-size: 11.2px;\">2</sub>O</b>)은 <a href=\"https://ko.example.org/wiki/%EC%82%B0%EC%86%8C\" title=\"산소\" {link}>산소</a>와 <a href=\"https://ko.example.org/wiki/%EC%88%98%EC%86%8C\" title=\"수소\" {link}>수소</a>가 결합한 화합물이다.<sup id=\"cite_ref-1\" class=\"reference\" style=\"line-height: 1; unicode-bidi: isolate; white-space: nowrap; font-weight: normal; font-style: normal; font-size: 11.2px;\"><a href=\"https://ko.example.org/wiki/%EB%AC%BC#cite_note-1\" {link}><span class=\"cite-bracket\">[</span>1<span class=\"cite-bracket\">]</span></a></sup> 1기압에서 100 °C에 끓는다.</p>",
                "https://ko.example.org/wiki/물"));
    }

    private static PinHtmlSample CreateTeamsMessage() => new("Teams 메시지",
        "내일 점검 순서입니다.\r\n\r\n09:30 서버 백업\r\n10:00 업데이트 적용\r\n\r\n끝나면 이 채팅에 남기겠습니다.",
        Clipboard("<div style=\"font-family: &quot;Segoe UI&quot;, system-ui, &quot;Apple Color Emoji&quot;, &quot;Segoe UI Emoji&quot;, sans-serif; font-size: 14px; color: rgb(36, 36, 36); background-color: rgb(255, 255, 255);\"><p style=\"margin: 0px;\">내일 점검 순서입니다.</p><p style=\"margin: 0px;\">&nbsp;</p><ol style=\"margin: 0px;\"><li>09:30 서버 백업</li><li>10:00 업데이트 <span style=\"font-weight: 600;\">적용</span></li></ol><p style=\"margin: 0px;\">&nbsp;</p><p style=\"margin: 0px;\">끝나면 이 채팅에 남기겠습니다.</p></div>"));

    private static PinHtmlSample CreateHancomDocument()
    {
        const string normal = "\r\n\t{style-name:\"바탕글\"; margin-left:0.0pt; margin-right:0.0pt; margin-top:0.0pt; margin-bottom:0.0pt; text-align:justify; text-indent:0.0pt; line-height:160%; font-size:10.0pt; font-family:함초롬바탕; letter-spacing:0.0pt; font-weight:\"normal\"; font-style:\"normal\"; color:#000000;}\r\n";
        string Line(string text, string own = "") => $"<P CLASS=HStyle0{own}>{text}</P>\r\n\r\n";
        const string cell = "<TD valign=\"middle\" style='width:200;height:28;border-left:solid #000000 0.4pt;border-right:solid #000000 0.4pt;border-top:solid #000000 0.4pt;border-bottom:solid #000000 0.4pt;padding:1.4pt 5.1pt 1.4pt 5.1pt'>\r\n\t";
        return new("한글 문서",
            "안전 교육 결과\r\n\r\n교육은 12월 18일에 진행했으며, 참석하지 못한 사람은 따로 안내한다.\r\n\r\n구분\r\n인원\r\n참석\r\n42명\r\n불참\r\n3명\r\n\r\n문의: 안전관리팀\r\n",
            "Version:1.0\r\nStartHTML:0000000105\r\nEndHTML:0000009999\r\nStartFragment:0000000141\r\nEndFragment:0000009963\r\n<!DOCTYPE HTML PUBLIC \"-//W3C//DTD HTML 4.0 Transitional//EN\">\r\n<HTML>\r\n<HEAD>\r\n<META NAME=\"Generator\" CONTENT=\"Hancom HWP 11.0.0.1\">\r\n<TITLE></TITLE>\r\n<STYLE type=\"text/css\">\r\n<!--\r\np.HStyle0" + normal + "li.HStyle0" + normal + "div.HStyle0" + normal + "-->\r\n</STYLE>\r\n</HEAD>\r\n<BODY>\r\n<!--StartFragment-->\r\n"
            + Line("<SPAN STYLE='font-size:16.0pt;font-family:\"함초롬돋움\";font-weight:\"bold\";line-height:160%'>안전 교육 결과</SPAN>", " STYLE='text-align:center;'")
            + Line("<BR>")
            + Line("교육은 <SPAN STYLE='font-weight:\"bold\"'>12월 18일</SPAN>에 진행했으며, <SPAN STYLE='text-decoration:underline'>참석하지 못한 사람</SPAN>은 따로 안내한다.")
            + Line("<BR>")
            + "<P CLASS=HStyle0>\r\n<TABLE border=\"1\" cellspacing=\"0\" cellpadding=\"0\" style='border-collapse:collapse;border:none'>\r\n<TR>\r\n\t"
            + cell + Line("<SPAN STYLE='font-weight:\"bold\"'>구분</SPAN>", " STYLE='text-align:center;'") + "\t</TD>\r\n\t" + cell + Line("<SPAN STYLE='font-weight:\"bold\"'>인원</SPAN>", " STYLE='text-align:center;'") + "\t</TD>\r\n</TR>\r\n<TR>\r\n\t"
            + cell + Line("참석") + "\t</TD>\r\n\t" + cell + Line("42명", " STYLE='text-align:right;'") + "\t</TD>\r\n</TR>\r\n<TR>\r\n\t"
            + cell + Line("불참") + "\t</TD>\r\n\t" + cell + Line("3명", " STYLE='text-align:right;'") + "\t</TD>\r\n</TR>\r\n</TABLE></P>\r\n"
            + Line("<BR>") + Line("문의: 안전관리팀") + "<!--EndFragment-->\r\n</BODY>\r\n</HTML>\r\n");
    }

    private static PinHtmlSample CreateGoogleSheet()
    {
        string Row(params string[] cells) => "<tr style=\"height:21px;\">" + string.Concat(cells) + "</tr>";
        string Cell(string text, string own = "") => $"<td style=\"overflow:hidden;padding:2px 3px 2px 3px;vertical-align:bottom;{own}\">{text}</td>";
        const string head = "background-color:#434343;font-weight:bold;color:#ffffff;";
        return new("Google 시트",
            "Item\tQty\tPrice\r\nDesk lamp\t12\t24.90\r\nMonitor arm\t3\t89.00\r\nTotal\t15\t113.90",
            Clipboard("<meta charset='utf-8'><google-sheets-html-origin><style type=\"text/css\"><!--td {border: 1px solid #cccccc;}br {mso-data-placement:same-cell;}--></style><table xmlns=\"http://www.w3.org/1999/xhtml\" cellspacing=\"0\" cellpadding=\"0\" dir=\"ltr\" border=\"1\" style=\"table-layout:fixed;font-size:10pt;font-family:Arial;width:0px;border-collapse:collapse;border:none\" data-sheets-root=\"1\"><colgroup><col width=\"120\"/><col width=\"60\"/><col width=\"80\"/></colgroup><tbody>"
                + Row(Cell("Item", head), Cell("Qty", head + "text-align:center;"), Cell("Price", head + "text-align:center;"))
                + Row(Cell("Desk lamp"), Cell("12", "text-align:right;"), Cell("24.90", "text-align:right;"))
                + Row(Cell("Monitor arm"), Cell("3", "text-align:right;"), Cell("89.00", "text-align:right;"))
                + Row(Cell("Total", "font-weight:bold;"), Cell("15", "font-weight:bold;text-align:right;"), Cell("113.90", "background-color:#fff2cc;font-weight:bold;text-align:right;"))
                + "</tbody></table>"));
    }

    /// <summary>
    /// A document as short lines: what starts a line is the block, and braces hold the looks a run
    /// has beyond the document's ("b" bold, "i" italic, "u" underline, "s" strike, "m" monospace).
    /// </summary>
    public static string Describe(PinRichDocument document)
    {
        var text = new StringBuilder();
        foreach (PinRichBlock block in document.Blocks)
        {
            text.Append('>', block.Quote).Append(' ', Math.Max(0, block.Indent - 1) * 2);
            text.Append(block.Marker switch
            {
                PinRichMarker.None => block.Indent > 0 ? "+ " : string.Empty,
                PinRichMarker.Bullet => "* ",
                PinRichMarker.Checked => "[x] ",
                PinRichMarker.Unchecked => "[ ] ",
                PinRichMarker.Label => block.Label + " ",
                PinRichMarker.Number => block.Number + ". ",
                _ => block.Marker + " " + block.Number + ". ",
            });
            text.Append(block.Kind switch
            {
                PinRichBlockKind.Heading => "h" + block.Level + ": ",
                PinRichBlockKind.Code => "code: ",
                PinRichBlockKind.Rule => "---",
                PinRichBlockKind.Table => "table:",
                _ => string.Empty,
            });
            if (block.Alignment != PinRichAlignment.Left) text.Append('(').Append(block.Alignment).Append(") ");
            if (block.Background is not null) text.Append('(').Append(block.Background).Append(") ");
            Append(text, block.Runs);
            if (block.Table is not null)
                foreach (PinRichRow row in block.Table.Rows)
                {
                    text.Append('\n').Append(" |");
                    foreach (PinRichCell cell in row.Cells)
                    {
                        text.Append(' ');
                        if (cell.IsHeader) text.Append('!');
                        if (cell.Alignment is { } alignment) text.Append(alignment switch { PinRichAlignment.Left => "<", PinRichAlignment.Right => ">", _ => "^" });
                        if (cell.Background is not null) text.Append('(').Append(cell.Background).Append(')');
                        if (cell.ColumnSpan is not null || cell.RowSpan is not null) text.Append('[').Append(cell.ColumnSpan ?? 1).Append('x').Append(cell.RowSpan ?? 1).Append(']');
                        Append(text, cell.Runs);
                        text.Append(" |");
                    }
                }
            text.Append('\n');
        }
        return text.ToString();
    }

    private static void Append(StringBuilder text, IReadOnlyList<PinRichRun> runs)
    {
        foreach (PinRichRun run in runs)
        {
            string look = string.Concat(
                run.Style.HasFlag(PinRichTextStyle.Bold) ? "b" : "", run.Style.HasFlag(PinRichTextStyle.Italic) ? "i" : "",
                run.Style.HasFlag(PinRichTextStyle.Underline) ? "u" : "", run.Style.HasFlag(PinRichTextStyle.Strikethrough) ? "s" : "",
                run.Style.HasFlag(PinRichTextStyle.Monospace) ? "m" : "", run.Style.HasFlag(PinRichTextStyle.Superscript) ? "^" : "",
                run.Style.HasFlag(PinRichTextStyle.Subscript) ? "_" : "", run.Color, run.Background is null ? "" : "/" + run.Background,
                run.Size is { } size ? "x" + size.ToString(System.Globalization.CultureInfo.InvariantCulture) : "", run.Link is null ? "" : "@");
            string shown = run.Text.Replace("\n", "\\n", StringComparison.Ordinal);
            text.Append(look.Length == 0 ? shown : "{" + look + "|" + shown + "}");
        }
    }

    /// <summary>The same document as saved text, for comparing two documents.</summary>
    public static string Json(PinRichDocument? document) => document is null ? "null" : System.Text.Json.JsonSerializer.Serialize(document);

    public static string Encode(string text) => WebUtility.HtmlEncode(text);
}
