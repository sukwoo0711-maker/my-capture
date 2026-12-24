using MyCapture.App.Pinning;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>Which pasted text is drawn in the reading font and which keeps a fixed-width one.</summary>
public sealed class PlainTextFontTests
{
    public static TheoryData<string, string> Prose => new()
    {
        { "first run example", "오늘 확인할 내용\n화면에 남겨 두고 다른 창에서 작업합니다." },
        { "messenger", "내일 회의 2시로 옮겼어요\n장소는 3층 대회의실이고\n지난주 자료 최신본으로 챙겨 주세요\n확인하시면 답장 부탁드립니다" },
        { "messenger export", "[김민지] [오후 2:10] 견적서 받으셨나요?\n[이도현] [오후 2:12] 네, 내일까지 검토하겠습니다.\n[김민지] [오후 2:12] 감사합니다 :)" },
        { "chat with times", "김민지  오후 2:10\n견적서 최신본 올렸습니다.\n이도현  오후 2:14\n확인했습니다. 단가만 다시 보겠습니다." },
        { "slack", "Minji Kim\n  2:10 PM\nThe deck is updated. See slide 4.\nDohyun Lee\n  2:14 PM\nLooks good, thanks!" },
        { "mail", "안녕하세요, 김민지입니다.\n\n지난주에 말씀드린 일정이 바뀌어 다시 안내드립니다.\n\n- 일시: 12월 28일(월) 14:00\n- 장소: 본사 3층 대회의실\n\n감사합니다.\n김민지 드림" },
        { "mail header", "보낸 사람: 김민지\n받는 사람: 이도현\n날짜: 2026년 12월 23일 수요일 오전 9:12\n제목: 견적서 검토 요청\n\n첨부한 견적서를 확인해 주십시오." },
        { "english mail", "Hi Dohyun,\n\nThe meeting has moved to 2 PM tomorrow.\nPlease bring the latest version of the deck\nand reply once you have seen this.\n\nThanks,\nMinji" },
        { "english mail header", "From: Minji Kim\nSent: Wednesday, December 23, 2026 9:12 AM\nTo: Dohyun Lee\nSubject: Updated quote\n\nPlease find the updated quote attached." },
        { "minutes", "주간 회의록 (12/23)\n참석: 김민지, 이도현, 박서연\n\n1. 배포 일정\n   12월 30일로 확정했습니다.\n2. 고객 문의\n지난주보다 12% 줄었습니다." },
        { "list", "장보기\n- 우유 2개\n- 달걀 한 판\n- 대파\n- 두부 (부침용)" },
        { "bullets", "이번 주 할 일\n• 배송지 변경 요청 3건 처리\n• 환불 규정 문구 검토\n• 금요일까지 재고 조사" },
        { "address", "서울특별시 중구 세종대로 110\n서울시청 본관 3층 (태평로1가)\n우편번호 04524\n전화 02-120" },
        { "english address", "Suite 400, 1200 Harbor Street\nSpringfield, OR 97477\nUnited States\nTel. +1 (555) 010-1234" },
        { "poem", "바람이 분다\n    나무가 흔들리고\n그 아래 앉은 사람도\n조금 흔들린다" },
        { "quote", "\"작은 일도 끝까지 하면 큰일이 된다.\"\n— 어느 목수의 말" },
        { "sentences with two spaces", "The first sentence ends here.  The second begins after two spaces.\nAnother line does the same.  It is still prose." },
        { "one line", "배포 전에 태그와 패키지 이름을 확인합니다." },
        { "one english line", "Remember to update the calendar before Friday." },
        { "url", "https://learn.microsoft.com/dotnet/desktop/wpf/" },
        { "urls", "참고 자료\nhttps://learn.microsoft.com/dotnet/desktop/wpf/\nhttps://github.com/dotnet/wpf/issues?q=is%3Aopen&sort=updated" },
        { "one path", "C:\\Users\\Public\\Documents\\견적서.xlsx" },
        { "literal signs", "0x1F 1280x720 --> != <= :) 는 원문 그대로 보여야 합니다." },
        { "sentence about code", "설정 파일에서 timeout 값을 30으로 바꾸고 서비스를 다시 시작하십시오.\nSetFocus(hwnd)를 다른 스레드의 창에 호출하지 마십시오." },
        { "howto with one command", "저장소를 받은 뒤 아래 명령을 실행하십시오.\n\ngit clone https://example.com/app.git\n\n설치가 끝나면 앱을 엽니다.\n설정 창에서 언어를 고릅니다.\n오른쪽 위의 저장을 누르면 끝입니다.\n문제가 있으면 담당자에게 알려 주십시오." },
        { "prices", "결제 금액\n상품 438,000원\n배송비 3,000원\n합계 441,000원" },
        { "dollar", "$ 20 for the ticket\n$ 5 for the locker\nPaid in cash" },
        { "questions", "Q. 환불은 언제 되나요?\nA. 영업일 기준 3~5일 걸립니다.\nQ. 부분 환불도 되나요?\nA. 네, 됩니다." },
        { "schedule", "09:00 접수\n09:30 개회\n10:00 발표 1부\n12:00 점심\n13:30 발표 2부" },
        { "headings", "[공지]\n연말 휴무 안내\n[기간]\n12월 31일부터 1월 2일까지" },
        { "divider", "주문 확인\n──────────────\n주문 번호 20261223-0142\n담당 김민지" },
        { "dashes", "Release notes\n-------------\nFaster start and a calmer library.\nThe reader keeps its place." },
        { "japanese", "日本語の文章は文字の間で折り返されます。\n句読点は行頭に来ません。" },
        { "chinese", "会议改到明天下午两点。\n请带上最新版本的资料。" },
        { "tweet", "New build is out! #release @minji\nTell us what you think → https://example.com/feedback" },
        { "contact", "담당: 김민지\n이메일: minji@example.com\n전화: 010-1234-5678\n시간: 평일 9시~18시" },
        { "english contact", "Name: Minji Kim\nEmail: minji@example.com\nPhone: +82 10-1234-5678" },
        { "note with colon", "note: the shop opens at nine\nBring the receipt and the old charger." },
        { "make sentence", "make sure the lid is closed\nand let it rest for ten minutes" },
        { "go sentence", "go to the second floor and turn left\nthe room is next to the kitchen" },
        { "from sentence", "from next week we open at ten\nif you need the key, ask at the desk" },
        { "class sentence", "class starts at nine (room 3)\nreturn the form before Friday" },
        { "select sentence", "Select a file from the list and press Open.\nUpdate the name if needed." },
        { "error report", "Error: the printer is out of paper.\nAdd paper and press Resume." },
        { "ratings", "맛 ★★★★☆\n서비스 ★★★☆☆\n다시 갈 의향 있음" },
        { "form fields", "이름 (필수)\n연락처 (선택)\n문의 내용 (500자 이내)" },
        { "legal", "제1조 (목적)\n이 약관은 서비스 이용에 필요한 사항을 정합니다.\n제2조 (정의)\n\"회원\"이란 이 약관에 동의한 사람을 말합니다." },
        { "translation", "창이 활성화되면 시스템은 WM_ACTIVATE 메시지를 보냅니다.\n이때 wParam의 하위 단어가 활성 상태를 나타냅니다." },
        { "contract clauses", "the Buyer shall pay the price within thirty days;\nthe Seller shall deliver the goods to the named place; and\neither party may end this agreement by written notice." },
        { "short clauses", "The room is quiet;\nthe road is not." },
        { "resume", "김민지\n제품 기획자, 8년\n2019–2023 온라인 서점 서비스 기획\n2023–현재 결제 서비스 총괄" },
        { "recipe", "재료 (2인분)\n두부 1모, 간장 2큰술, 물 200ml\n팬을 달군 뒤 두부를 노릇하게 굽습니다." },
        { "specification", "CPU: 8코어 3.2GHz\nRAM: 16GB\n저장 장치: 512GB SSD\n무게: 1.2kg" },
        { "models with sizes", "iPhone(256GB) 2대\nGalaxy(512GB) 1대\n충전기 3개" },
        { "phone numbers", "김민지 010-1234-5678\n이도현 010-2345-6789" },
        { "hashtags", "#카페 #서울 #디저트\n#주말나들이 #한강" },
        { "novel", "\u201C이제 가야 해.\u201D\n그가 문을 열었다. 바깥은 아직 어두웠다.\n\u201C조심해.\u201D" },
        { "subtitle times", "0:00 소개\n1:23 설치\n10:05 결과" },
        { "whatsapp", "[23/12/2026, 14:10:05] Minji: The quote is ready.\n[23/12/2026, 14:12:41] Dohyun: Thanks, I will check it." },
        { "teams", "[2:10 PM] Minji Kim\nThe quote is ready.\n[2:12 PM] Dohyun Lee\nThanks!" },
        { "commit subject", "feat(practice): use a work table as the practice picture" },
        { "emphasis", "***** 공지 *****\n내일은 쉽니다." },
        { "menu bar", "홈 | 소개 | 문의\n오늘의 새 글을 모았습니다." },
        { "question in English", "Can you update the file and send it from your account?\nPlease delete the old one." },
        { "poem in English", "from the hill\nwhere the river bends\nthe town looks small" },
        { "do list", "do the dishes\nif time allows, call the bank\nthen rest" },
        { "math sentence", "합계 = 단가 x 수량입니다.\n예: 3,000 x 4 = 12,000원" },
        { "one assignment", "Total = 441,000" },
        { "blank", "\n  \n" },
    };

    public static TheoryData<string, string> FixedWidth => new()
    {
        { "c++", "if (hwnd == NULL)\n{\n    return FALSE;\n}\nfor (int i = 0; i < count; i++)\n{\n    total += items[i].price;\n}" },
        { "csharp", "public sealed class Order\n{\n    public int Id { get; init; }\n}" },
        { "csharp one line", "var total = items.Where(x => x.Ok).Sum(x => x.Price);" },
        { "csharp statement", "await _store.SaveAsync(order, token);" },
        { "csharp with Korean comments", "// 주문을 저장합니다.\nawait _store.SaveAsync(order, token);\n// 끝나면 알립니다.\n_notifier.Send(\"저장됨\");" },
        { "python", "def total(items):\n    return sum(item.price for item in items)\n\nprint(total(cart))" },
        { "python flat", "import os\nimport sys\nfrom pathlib import Path\nprint(\"done\")" },
        { "javascript", "const total = items\n  .filter(x => x.ok)\n  .length;" },
        { "javascript import", "import { useState } from \"react\";\nexport default App;" },
        { "typescript", "interface Order {\n  id: number;\n  note?: string;\n}" },
        { "sql", "SELECT id, name, price\nFROM orders\nWHERE status = 'paid'\nORDER BY price DESC" },
        { "sql one line", "select * from orders where status = 'paid'" },
        { "yaml", "name: api\nimage: registry.example.com/api:7.1\nreplicas: 3\nenv: production" },
        { "yaml nested", "services:\n  api:\n    image: api:7.1\n    ports:\n      - \"8080:80\"" },
        { "json", "{\n  \"id\": 42,\n  \"name\": \"모니터\",\n  \"tags\": [\"new\", \"sale\"]\n}" },
        { "json one line", "{\"id\": 42, \"name\": \"모니터\"}" },
        { "ini", "[server]\nhost=127.0.0.1\nport=8080\n\n[log]\nlevel=debug" },
        { "env", "API_URL=https://example.com/api\nLOG_LEVEL=info" },
        { "log", "2026-12-23 09:12:44.102 INFO  Started in 312 ms\n2026-12-23 09:12:45.870 WARN  Cache is empty\n2026-12-23 09:12:46.001 ERROR Upload failed" },
        { "bracket log", "[INFO] Build started\n[WARN] Package is old\n[ERROR] Upload failed" },
        { "syslog", "Dec 23 09:12:44 host sshd[812]: Accepted publickey for deploy\nDec 23 09:12:45 host systemd[1]: Started Session 4" },
        { "stack trace", "System.InvalidOperationException: Sequence contains no elements\n   at System.Linq.ThrowHelper.ThrowNoElementsException()\n   at Shop.Orders.First(Int32 id) in C:\\src\\Orders.cs:line 42" },
        { "python trace", "Traceback (most recent call last):\n  File \"app.py\", line 12, in <module>\n    main()\nValueError: invalid literal for int()" },
        { "java trace", "Exception in thread \"main\" java.lang.NullPointerException\n\tat com.example.App.main(App.java:14)" },
        { "shell", "$ git status\nOn branch main\nYour branch is up to date with 'origin/main'.\n\nnothing to commit, working tree clean" },
        { "powershell", "PS C:\\src\\app> dotnet build\n빌드했습니다.\n    경고 0개\n    오류 0개" },
        { "cmd", "C:\\src\\app>dir /b\nReadme.md\nsrc" },
        { "ssh prompt", "deploy@web-01:~$ uptime\n 09:12:44 up 12 days,  3:02,  1 user,  load average: 0.08, 0.03, 0.01" },
        { "python prompt", ">>> 3 * 7\n21\n>>> \"안녕\".encode()\nb'\\xec\\x95\\x88\\xeb\\x85\\x95'" },
        { "one command", "git push origin main --force-with-lease" },
        { "commands", "npm install\nnpm run build\nnpm test" },
        { "curl", "curl -sS https://example.com/api/orders | jq '.items[]'" },
        { "diff", "diff --git a/app.cs b/app.cs\n@@ -10,6 +10,7 @@\n-    old();\n+    next();" },
        { "aligned output", "NAME                READY   STATUS    AGE\napi-7d4b9c          1/1     Running   3d\nworker-55f8         0/1     Pending   12s" },
        { "ascii table", "+----+--------+\n| id | name   |\n+----+--------+\n|  1 | monitor|\n+----+--------+" },
        { "psql table", " id | name\n----+---------\n  1 | monitor\n  2 | keyboard" },
        { "box table", "┌────┬──────┐\n│ id │ name │\n└────┴──────┘" },
        { "tree", "src\n├── App\n│   └── Main.cs\n└── Core" },
        { "progress bar", "download ██████░░░░ 60%" },
        { "paths", "C:\\src\\app\\Program.cs\nC:\\src\\app\\Orders.cs\nC:\\src\\app\\bin\\Release" },
        { "relative paths", "src/app/main.ts\nsrc/app/orders.ts\ntests/orders.test.ts" },
        { "html", "<div class=\"card\">\n<p>합계</p>\n</div>" },
        { "xml", "<Order Id=\"42\">\n<Name>모니터</Name>\n</Order>" },
        { "css", ".card {\n  padding: 16px;\n  color: #1f2937;\n}" },
        { "preprocessor", "#include <stdio.h>\r\n#define MAX_LEN 256\r\n" },
        { "shebang", "#!/bin/bash\nset -e\necho done" },
        { "bash", "for f in *.png; do\necho \"$f\"\ndone" },
        { "dockerfile-like", "FROM mcr.microsoft.com/dotnet/sdk:10.0\nCOPY . /src\nRUN dotnet publish -c Release" },
        { "regex", "^(\\d{3})-(\\d{4})$" },
        { "assembly", "mov eax, [ebp+8]\nadd eax, 4\nret" },
        { "hex", "48 65 6C 6C 6F 20 57 6F\n72 6C 64 21 0A 00 00 00" },
        { "compiler error", "Orders.cs(42,17): error CS0103: The name 'total' does not exist in the current context" },
        { "http", "GET /api/orders HTTP/1.1\nHost: example.com\nAccept: application/json" },
        { "tab", "품목\t수량" },
        { "indented outline", "대분류\n    중분류\n        소분류" },
        { "two columns", "모니터     4\n키보드     6\n도크       4" },
        { "one call", "print(\"hello\")" },
        { "constant", "WM_ACTIVATE = 0x0006\nWM_SETFOCUS = 0x0007" },
        { "graphql", "query Orders($first: Int!) {\n  orders(first: $first) { id }\n}" },
        { "go", "func main() {\n\tfmt.Println(\"hi\")\n}" },
        { "rust", "fn main() {\n    println!(\"hi\");\n}" },
        { "swift", "let total = items.reduce(0) { $0 + $1.price }" },
        { "java one line", "private final Map<String, Order> orders = new HashMap<>();" },
        { "comment block", "/*\n * 주문을 저장합니다.\n */" },
        { "latex", "\\begin{equation}\nE = mc^2\n\\end{equation}" },
        { "css one line", ".card { padding: 16px; color: #1f2937; }" },
        { "sql lower case", "select id, name\nfrom orders\nwhere status = 'paid'\norder by price" },
        { "cmdlet", "Get-ChildItem -Recurse | Where-Object Length -gt 1MB" },
        { "chained commands", "cd src && make install" },
        { "shell lines", "cd src\nls -la\n./run.sh" },
        { "git log", "3c2883c1e Merge branch 'main' into release\n98c0198c9 feat(practice): use a work table\nc59d310bb fix(tutorials): remove repeated words" },
        { "key block", "-----BEGIN CERTIFICATE-----\nMIIDazCCAlOgAwIBAgIUX\n-----END CERTIFICATE-----" },
        { "batch", "@echo off\nset OUT=bin\nrobocopy src %OUT%" },
        { "python comments", "# 합계를 구합니다\ntotal = 0\nprint(total)" },
        { "kubernetes", "apiVersion: v1\nkind: Pod\nreplicas: 2" },
        { "toml", "[package]\nname = \"shop\"\nversion = \"1.2.0\"" },
        { "guitar tab", "e|---0-----3---|\nB|--1--1--0----|" },
        { "ls", "total 8\n-rw-r--r--  1 user  staff  1024 Dec 23 09:12 app.log\n-rw-r--r--  1 user  staff   312 Dec 23 09:12 run.sh" },
        { "ruby", "def total\n  items.sum\nend" },
        { "gitignore", "bin/\nobj/\n*.user\n.vs/" },
    };

    [Theory]
    [MemberData(nameof(Prose))]
    public void SentencesUseTheReadingFont(string name, string text) =>
        Assert.False(PlainTextFont.NeedsFixedWidth(text), $"{name} is prose, and a fixed-width font spreads its words.");

    [Theory]
    [MemberData(nameof(FixedWidth))]
    public void CodeAndAlignedTextKeepAFixedWidthFont(string name, string text) =>
        Assert.True(PlainTextFont.NeedsFixedWidth(text), $"{name} loses its shape in a proportional font.");

    /// <summary>A copy can hold any signs in any order.</summary>
    [Fact]
    public void AnyRunOfSignsIsJudged()
    {
        const string signs = " ;:.,-_=+*/\\|&^%$#@~`'\"()[]{}<>?!0aZ가";
        var random = new Random(71);
        for (int round = 0; round < 50_000; round++)
            PlainTextFont.NeedsFixedWidth(string.Concat(Enumerable.Range(0, random.Next(1, 12)).Select(_ => signs[random.Next(signs.Length)])));
        foreach (char sign in signs)
        {
            PlainTextFont.NeedsFixedWidth(new string(sign, 20_000));
            PlainTextFont.NeedsFixedWidth("a" + new string(sign, 20_000) + "a");
        }
    }
}
