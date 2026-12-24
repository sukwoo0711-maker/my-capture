using MyCapture.App.Pinning;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>Comments, prompts and signs of scripts and tools look like the headings, quotations and bullets of Markdown.</summary>
public sealed class MarkdownOrSourceTests
{
    public static TheoryData<string, string> Sources => new()
    {
        { "commands with comments", "# 저장소를 받고 의존성을 설치합니다\ngit clone https://github.com/example/app.git\ncd app && npm ci\n\n# 개발 서버를 켭니다\nnpm run dev -- --port 3000" },
        { "commands after their prompt", "> npm install\n> npm run build\n> npm test" },
        { "python", "# 합계를 구합니다\ntotal = 0\n\n# 하나씩 더합니다\nfor item in items:\n    total += item.price" },
        { "powershell", "# 오래된 로그를 지웁니다\nGet-ChildItem C:\\logs -Filter *.log |\n    Where-Object LastWriteTime -lt (Get-Date).AddDays(-7) |\n    Remove-Item\n\n# 남은 크기\nGet-PSDrive C" },
        { "yaml", "# 배포 설정\nservices:\n  api:\n    # 포트를 엽니다\n    ports:\n      - 8080:80\n      - 8443:443" },
        { "yaml list", "# 순서대로 실행\nsteps:\n- uses: actions/checkout@v4\n- run: dotnet build\n- run: dotnet test" },
        { "env", "# 데이터베이스\nDB_HOST=localhost\nDB_PORT=5432\n\n# 메일\nSMTP_HOST=mail.example.com" },
        { "ini", "# 서버\n[server]\nport = 8080\n# 로그\n[log]\nlevel = debug" },
        { "gitignore", "# 빌드 결과\nbin/\nobj/\n\n# 개인 설정\n*.user\n.vs/" },
        { "dockerfile", "# 실행 이미지\nFROM mcr.microsoft.com/dotnet/aspnet:10.0\nWORKDIR /app\n# 결과를 옮깁니다\nCOPY --from=build /out .\nENTRYPOINT [\"dotnet\", \"App.dll\"]" },
        { "makefile", "# 전부 만듭니다\nall: build test\n\n# 지웁니다\nclean:\n\trm -rf out" },
        { "license above code", "# Copyright (c) Example\n# Licensed under the MIT license.\n# See LICENSE for details.\n\nimport os\nimport sys" },
        { "ruby", "# 주문을 저장합니다\ndef save(order)\n  store.write(order)\nend\n\n# 지웁니다\ndef remove(id)\n  store.delete(id)\nend" },
        { "sql comment", "-- 이번 달 주문\n-- 취소는 뺍니다\nSELECT * FROM orders\nWHERE status <> 'canceled'" },
        { "changed lines", " public void Save()\n {\n-    _store.Write(order);\n-    _log.Info(\"saved\");\n+    _store.Write(order, token);\n+    _log.Info(\"저장됨\");\n }" },
        { "changed markdown", "@@ -1,4 +1,4 @@\n # 제목\n \n-- 하나\n-- 둘\n+- 하나\n+- 셋" },
        { "diff", "diff --git a/a.md b/a.md\nindex 1b2c3d4..5e6f7a8 100644\n--- a/a.md\n+++ b/a.md\n@@ -1 +1 @@\n-# 가\n+# 나" },
        { "log graph", "* 3c2883c1e Merge branch 'main' into release\n|\\  \n| * 98c0198c9 feat: use a work table\n* | c59d310bb fix: remove repeated words\n|/  \n* 0a1b2c3d4 docs: describe the pins" },
        { "branches", "* main        3c2883c1e [origin/main] Merge branch 'release'\n  feature/pin 98c0198c9 feat: use a work table\n+ hotfix      c59d310bb fix: remove repeated words" },
        { "commit", "commit 3c2883c1e98c0198c9c59d310bb0a1b2c3d4e5f6 (HEAD -> main)\nAuthor: Minji Kim\nDate:   Thu Dec 24 09:12:44 2026 +0900\n\n    feat: use a work table\n\n    - 표를 바꿉니다\n    - 그림을 바꿉니다" },
        { "status", " M src/App/Main.cs\n M src/App/Orders.cs\n?? docs/pins.md" },
        { "npm", "> shop@7.1.0 build\n> tsc && vite build\n\nvite v7.1.0 building for production...\n✓ 1204 modules transformed." },
        { "gradle", "> Task :app:compileJava FAILED\n\nFAILURE: Build failed with an exception.\n\n* What went wrong:\nExecution failed for task ':app:compileJava'.\n\n* Try:\n> Run with --stacktrace option to get the stack trace." },
        { "powershell error", "Get-Item : 'C:\\none' 경로는 존재하지 않으므로 찾을 수 없습니다.\n위치 줄:1 문자:1\n+ Get-Item C:\\none\n+ ~~~~~~~~~~~~~~~~\n    + CategoryInfo          : ObjectNotFound: (C:\\none:String) [Get-Item], ItemNotFoundException\n    + FullyQualifiedErrorId : PathNotFound,Microsoft.PowerShell.Commands.GetItemCommand" },
        { "tree", "+---src\n|   +---App\n|   \\---Core\n\\---tests" },
        { "listing", "total 8\ndrwxr-xr-x 1 user staff    0 Dec 24 09:12 src\n-rw-r--r-- 1 user staff 1024 Dec 24 09:12 app.log" },
    };

    public static TheoryData<string, string> Documents => new()
    {
        { "readme", "# 앱\n\n저장소를 받은 뒤 아래 명령을 실행합니다.\n\n```\nnpm install\nnpm test\n```\n\n## 라이선스\n\nMIT" },
        { "answer about code", "## 원인\n`null`을 확인하지 않아서 납니다.\n\n```csharp\nif (order is null) return;\n```\n\n- `Save()`를 부르기 전에 확인합니다.\n- 시험을 더합니다." },
        { "steps with commands", "1. `npm install`을 실행합니다.\n2. `npm test`가 통과하는지 봅니다.\n3. 결과를 올립니다." },
        { "changes", "- feat: 핀 서식\n- fix: 글자 끊김\n- docs: 설명 보탬" },
        { "release notes", "## 7.1.0\n\n- 서식을 살린 핀\n- 또렷한 주석\n- 깨끗한 GIF" },
        { "to do", "- [x] 빌드\n- [ ] 배포\n- [ ] 공지" },
        { "quoted mail", "> 내일 2시에 뵙겠습니다.\n> 자료는 제가 준비하겠습니다.\n\n네, 감사합니다." },
        { "shopping", "- 우유 2개\n- 달걀 한 판\n- 두부 (부침용)" },
        { "minutes", "1. 배포 일정: 12월 30일\n2. 고객 문의: 지난주보다 12% 줄음\n3. 다음 회의: 1월 6일" },
        { "a dividing line of asterisks", "# 안내\n***\n내일은 쉽니다.\n***\n모레 다시 엽니다." },
        { "table of commands", "| 명령 | 뜻 |\n|---|---|\n| git pull | 받기 |\n| git push | 올리기 |" },
        { "commit in a sentence", "# 기록\n기준: 9001d18 / 0.5.3.\n결과는 아래와 같습니다." },
        { "headings and settings", "# 설정\n\n포트는 8080입니다.\n\n# 실행\n\n`dotnet run`으로 켭니다." },
        { "contacts", "# 연락처\n- 김민지: 010-1234-5678\n- 이도현: 010-2345-6789" },
        { "diagram", "flowchart TD\n    A[시작] --> B{맞음?}\n    B -->|예| C[끝]" },
    };

    [Theory]
    [MemberData(nameof(Sources))]
    public void ScriptsAndOutputsKeepTheirLinesInAFixedWidthFont(string name, string text)
    {
        Assert.False(ClipboardMarkdownRenderer.IsMarkdown(text), $"{name} is shown as a document.");
        Assert.True(PlainTextFont.NeedsFixedWidth(text), $"{name} loses its columns.");
    }

    [Theory]
    [MemberData(nameof(Documents))]
    public void DocumentsWithCodeInThemStayDocuments(string name, string text) =>
        Assert.True(ClipboardMarkdownRenderer.IsMarkdown(text), $"{name} is shown as its source.");
}
