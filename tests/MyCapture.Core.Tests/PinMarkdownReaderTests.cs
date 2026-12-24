using System.Diagnostics;
using System.Text;
using MyCapture.Core.Pin;
using Xunit;

namespace MyCapture.Core.Tests;

/// <summary>What a copied Markdown text is read as: its blocks, the looks inside them and the characters that only seem to be marks.</summary>
public sealed class PinMarkdownReaderTests
{
    [Theory]
    // The names, patterns, formulas and paths of a technical text keep each character.
    [InlineData("MAX_FILE_SIZE와 file_name_v2", "MAX_FILE_SIZE와 file_name_v2")]
    [InlineData("__init__.py의 __name__과 __FILE__", "__init__.py의 __name__과 __FILE__")]
    [InlineData("파일_이름_규칙", "파일_이름_규칙")]
    [InlineData("2*3*4 = 24, 가로*세로*높이", "2*3*4 = 24, 가로*세로*높이")]
    [InlineData("2**3**2와 a * b * c", "2**3**2와 a * b * c")]
    [InlineData("*.cs, *.xaml과 src/**/bin", "*.cs, *.xaml과 src/**/bin")]
    [InlineData("artifacts/*와 src/*", "artifacts/*와 src/*")]
    [InlineData(@"C:\Temp\new_file\*.log", @"C:\Temp\new_file\*.log")]
    [InlineData(@"\\server\share\_build", @"\\server\share\_build")]
    [InlineData(@"C:\Users\Jane Doe\.ssh\config", @"C:\Users\Jane Doe\.ssh\config")]
    [InlineData(@"..\_build와 ~\.gitconfig", @"..\_build와 ~\.gitconfig")]
    [InlineData(@"%APPDATA%\_cache", @"%APPDATA%\_cache")]
    [InlineData("약 ~5분, ~/bin과 10~20%", "약 ~5분, ~/bin과 10~20%")]
    [InlineData("handlers[type](event)", "handlers[type](event)")]
    [InlineData("[선택](필수)", "[선택](필수)")]
    [InlineData("array[0][1]과 [x]", "array[0][1]과 [x]")]
    [InlineData("a < b && c > d", "a < b && c > d")]
    [InlineData("&notanentity; R&D", "&notanentity; R&D")]
    [InlineData("List<string>과 <T>", "List<string>과 <T>")]
    [InlineData("<script>alert('x')</script>", "<script>alert('x')</script>")]
    [InlineData("https://example.com/__a__/*b*/c_d_e", "https://example.com/__a__/*b*/c_d_e")]
    [InlineData("** 뒤에 빈칸 ** 이 있음", "** 뒤에 빈칸 ** 이 있음")]
    [InlineData("별표 하나 *만 있음", "별표 하나 *만 있음")]
    // The marks
    [InlineData("**굵게** *기울임* ~~지움~~ `코드`", "{b|굵게} {i|기울임} {s|지움} {m|코드}")]
    [InlineData("__굵게__ _기울임_", "{b|굵게} {i|기울임}")]
    [InlineData("***모두***", "{bi|모두}")]
    [InlineData("**굵고 *기운* 글**", "{b|굵고 }{bi|기운}{b| 글}")]
    [InlineData("**굵고 `file_name` 이름**", "{b|굵고 }{bm|file_name}{b| 이름}")]
    [InlineData("**중요**합니다. *강조*는", "{b|중요}합니다. {i|강조}는")]
    [InlineData("**\"인용\"**은 **설명:**값 **(괄호)**를", "{b|\"인용\"}은 {b|설명:}값 {b|(괄호)}를")]
    [InlineData("**Note:**text", "{b|Note:}text")]
    [InlineData("``a ` b`` `` ` ``", "{m|a ` b} {m|`}")]
    [InlineData("`**글자 그대로**`", "{m|**글자 그대로**}")]
    [InlineData("`닫히지 않음", "`닫히지 않음")]
    [InlineData(@"\*별표\* \_밑줄\_ \# \[괄호\]", "*별표* _밑줄_ # [괄호]")]
    [InlineData("&lt;div&gt; &amp;amp; &copy; &#8364;", "<div> &amp; © €")]
    [InlineData("한 줄<br>다음<br/>끝<BR />", "한 줄\\n다음\\n끝")]
    [InlineData("앞<!-- 숨긴 글 -->뒤", "앞뒤")]
    // A link says where it goes, once.
    [InlineData("[가이드](https://example.com/a_b_c)를", "{@|가이드 (https://example.com/a_b_c)}를")]
    [InlineData("[가이드](https://example.com \"제목\")", "{@|가이드 (https://example.com)}")]
    [InlineData("[**굵은** 이름](https://example.com)", "{b@|굵은}{@| 이름 (https://example.com)}")]
    [InlineData("[https://example.com](https://example.com/)", "{@|https://example.com}")]
    [InlineData("[example.com](https://example.com)", "{@|example.com}")]
    [InlineData("[위키](https://example.com/a_(b))", "{@|위키 (https://example.com/a_(b))}")]
    [InlineData("[MIT](LICENSE)", "{@|MIT (LICENSE)}")]
    [InlineData("[설치](#설치)", "{@|설치}")]
    [InlineData("<https://example.com/a>", "{@|https://example.com/a}")]
    [InlineData("![화면](images/a.png)", "{@|화면 (images/a.png)}")]
    [InlineData("[![빌드](badge.svg)](https://example.com/ci)", "{@|빌드 (https://example.com/ci)}")]
    [InlineData("[이름][참조]와 [각주][^1]", "[이름][참조]와 [각주][^1]")]
    [InlineData("https://example.com/?a=1&amp;b=2", "https://example.com/?a=1&b=2")]
    public void InlineMarks_AreReadAndNamesKeepTheirCharacters(string source, string expected) => Assert.Equal(expected, Describe(source));

    [Theory]
    [InlineData("# 하나\n###### 여섯\n####### 일곱", "h1: 하나\nh6: 여섯\n####### 일곱")]
    [InlineData("## 제목 ##\n# C#\n#해시태그", "h2: 제목\nh1: C#\n#해시태그")]
    [InlineData("제목\n===\n소제목\n---", "h1: 제목\nh2: 소제목")]
    [InlineData("문장이 끝납니다.\n---\n다음", "문장이 끝납니다.\n---\n다음")]
    [InlineData("위\n\n***\n\n_ _ _\n아래", "위\n---\n---\n아래")]
    // The lines of a paragraph stay lines.
    [InlineData("첫 줄\n둘째 줄  \n셋째 줄\\\n끝", "첫 줄\\n둘째 줄\\n셋째 줄\\n끝")]
    [InlineData("폴더 C:\\Temp\\\n다음 폴더 D:\\\n끝", "폴더 C:\\Temp\\\\n다음 폴더 D:\\\\n끝")]
    [InlineData("첫 문단\r\n\r\n둘째 문단\r\n", "첫 문단\n둘째 문단")]
    [InlineData("    네 칸 들여쓴 줄", "    네 칸 들여쓴 줄")]
    [InlineData("\uFEFF# 제목", "h1: 제목")]
    [InlineData("", "")]
    [InlineData(" \n\t\n", "")]
    public void HeadingsParagraphsAndRules(string source, string expected) => Assert.Equal(expected, Describe(source));

    [Theory]
    [InlineData("- 하나\n- 둘\n  - 안쪽\n    - 더 안쪽\n- 셋", "* 하나\n* 둘\n  * 안쪽\n    * 더 안쪽\n* 셋")]
    [InlineData("- 하나\n    - 네 칸\n\t- 탭", "* 하나\n  * 네 칸\n  * 탭")]
    [InlineData("1. 하나\n2. 둘\n   - 안쪽\n3. 셋", "1. 하나\n2. 둘\n  * 안쪽\n3. 셋")]
    // The numbers are the ones that are written, unless every item is number 1.
    [InlineData("3. 셋\n4. 넷\n7. 일곱", "3. 셋\n4. 넷\n7. 일곱")]
    [InlineData("1. 하나\n1. 둘\n1. 셋", "1. 하나\n2. 둘\n3. 셋")]
    [InlineData("0. 준비\n1. 실행", "0. 준비\n1. 실행")]
    [InlineData("3. 셋\n2. 둘\n1. 하나", "3. 셋\n2. 둘\n---\n1. 하나")]
    [InlineData("1) 하나\n2) 둘", "1. 하나\n2. 둘")]
    [InlineData("1. 하나\n2. 둘\n\n1. 다른 목록", "1. 하나\n2. 둘\n---\n1. 다른 목록")]
    [InlineData("- 하나\n\n* 다른 목록", "* 하나\n---\n* 다른 목록")]
    // An item goes on below its marker.
    [InlineData("- 하나가\n  이어집니다\n\n  둘째 문단\n- 둘", "* 하나가\\n이어집니다\n  둘째 문단\n* 둘")]
    [InlineData("- 하나\n끝난 뒤의 글", "* 하나\n끝난 뒤의 글")]
    [InlineData("1. 받기\n\n   ```bash\n   git clone x\n     cd x\n   ```\n\n2. 빌드", "1. 받기\n  code bash: git clone x\\n  cd x\\n\n2. 빌드")]
    // A copy can lose the indentation of its code.
    [InlineData("1. 받기\n   ```bash\ngit clone x\n   ```\n2. 빌드", "1. 받기\n  code bash: git clone x\\n\n2. 빌드")]
    [InlineData("  1. 하나\n2. 둘", "1. 하나\n2. 둘")]
    [InlineData("- [x] 끝냄\n- [ ] 남음\n- [X] 끝냄\n- [링크](https://a.b)", "[x] 끝냄\n[ ] 남음\n[x] 끝냄\n* {@|링크 (https://a.b)}")]
    [InlineData("1. [x] 끝냄\n2. [ ] 남음", "1. [x] 끝냄\n2. [ ] 남음")]
    [InlineData("- [ ] ```sh\n  git push\n  ```\n- 다음", "[ ] code sh: git push\\n\n* 다음")]
    [InlineData("-\n  아래에 있는 글", "* 아래에 있는 글")]
    // Dates, years, signs and dividing lines are no items.
    [InlineData("- 12. 24. 접수\n- 2026. 12. 24.", "* 12. 24. 접수\n* 2026. 12. 24.")]
    [InlineData("2026. 12. 24. 접수", "2026. 12. 24. 접수")]
    [InlineData("-5도, +82 10\n-가\n1.5배", "-5도, +82 10\\n-가\\n1.5배")]
    [InlineData("- - -\n* * *", "---\n---")]
    public void Lists(string source, string expected) => Assert.Equal(expected, Describe(source));

    [Theory]
    [InlineData("> 인용\n> 이어짐\n>\n> 둘째\n글", "> 인용\\n이어짐\n> 둘째\n글")]
    [InlineData("> 바깥\n>> 안쪽\n> - 항목", "> 바깥\n> > 안쪽\n> * 항목")]
    [InlineData(">붙여 씀", "> 붙여 씀")]
    [InlineData("> ```js\n> a();\n> ```", "> code js: a();\\n")]
    [InlineData("> [!NOTE]\n> 내용", "> {b|Note}\n> 내용")]
    [InlineData("> [!warning]- 조심할 `곳`\n> 내용", "> {b|조심할 }{bm|곳}\n> 내용")]
    [InlineData("- 항목\n\n  > 항목의 인용", "* 항목\n  > 항목의 인용")]
    public void Quotations(string source, string expected) => Assert.Equal(expected, Describe(source));

    [Theory]
    [InlineData("```csharp title=\"a.cs\"\nvar x = 1;\n\n```\n끝", "code csharp: var x = 1;\\n\\n\n끝")]
    [InlineData("~~~\n```\n~~~", "code: ```\\n")]
    [InlineData("````md\n```js\n1\n```\n````", "code md: ```js\\n1\\n```\\n")]
    [InlineData("```\r\n# 제목 아님\r\n- 항목 아님\r\n```", "code: # 제목 아님\\r\\n- 항목 아님\\r\\n")]
    [InlineData("```sh\n닫히지 않음", "code sh: 닫히지 않음")]
    [InlineData("  ```\n    들여씀\n  ```", "code:   들여씀\\n")]
    [InlineData("```한 줄 코드```", "{m|한 줄 코드}")]
    public void CodeBlocks_KeepTheirTextExactly(string source, string expected) => Assert.Equal(expected, Describe(source));

    [Theory]
    [InlineData("| 가 | 나 | 다 | 라 |\n|:--|:-:|--:|---|\n| 1 | 2 | 3 | 4 |", "table <^>.\n | 가 | 나 | 다 | 라 |\n | 1 | 2 | 3 | 4 |")]
    [InlineData("가 | 나\n--- | ---\n1 | 2\n\n글", "table ..\n | 가 | 나 |\n | 1 | 2 |\n글")]
    [InlineData("| 가 | 나 |\n|---|---|\n| 1 |\n| 1 | 2 | 3 |", "table ..\n | 가 | 나 |\n | 1 |  |\n | 1 | 2 {'|'} 3 |")]
    [InlineData("| 명령 | 뜻 |\n|---|---|\n| `a | b` | 잇기 |\n| x \\| y | `c \\| d` |", "table ..\n | 명령 | 뜻 |\n | {m|a {'|'} b} | 잇기 |\n | x {'|'} y | {m|c {'|'} d} |")]
    [InlineData("| **굵게** | [이름](https://a.b) |\n|---|---|\n| 첫 줄<br>둘째 줄 | file_name_a |", "table ..\n | {b|굵게} | {@|이름 (https://a.b)} |\n | 첫 줄\\n둘째 줄 | file_name_a |")]
    [InlineData("글 바로 아래\n| 가 | 나 |\n|---|---|", "글 바로 아래\ntable ..\n | 가 | 나 |")]
    // No dividing line, or one with other columns
    [InlineData("| 가 | 나 |\n| 1 | 2 |", "{'|'} 가 {'|'} 나 {'|'}\\n{'|'} 1 {'|'} 2 {'|'}")]
    [InlineData("| 가 | 나 |\n|---|", "{'|'} 가 {'|'} 나 {'|'}\\n{'|'}---{'|'}")]
    public void Tables(string source, string expected) => Assert.Equal(expected.Replace("{'|'}", "|", StringComparison.Ordinal), Describe(source));

    [Theory]
    [InlineData("---\ntitle: 문서\ntags: [a]\n---\n# 제목", "code yaml: title: 문서\\ntags: [a]\\n\nh1: 제목")]
    [InlineData("---\n그냥 글\n---", "---\nh2: 그냥 글")]
    [InlineData("<!-- 숨긴\n글 -->\n# 제목", "h1: 제목")]
    [InlineData("<!-- 닫히지 않음\n글", "<!-- 닫히지 않음\\n글")]
    public void SettingsAndCommentsAroundTheText(string source, string expected) => Assert.Equal(expected, Describe(source));

    [Fact]
    public void WhatIsNestedTooDeepStaysText()
    {
        string quotes = Describe(new string('>', 40) + " 끝");
        Assert.EndsWith("끝", quotes, StringComparison.Ordinal);
        Assert.Equal(40, quotes.Count(static character => character == '>'));
        string list = string.Concat(Enumerable.Range(0, 40).Select(static level => new string(' ', level * 2) + "- " + level + "\n"));
        Assert.Contains("- 39", Describe(list), StringComparison.Ordinal);
    }

    public static TheoryData<string> Repeated => new(
        "[", "]", "*", "**a", "*a_", "_", "~~", "`", "`a``", "<", "<!--", "&", "&amp", "\\", "\\*", ":", "://", "a://b", "!", "![", "[a](", "[a](b", "(", "[a](b)",
        "> ", "- ", "- ```\n", "1. ", "1. a\n", "- a\n  ", "#", "# a\n", "|", "| a ", "|-", "| a | b |\n|---|---|\n", "```\n", "~~~\n~", "<!--\n", "-->\n", "<!-- a\n- b\n",
        "---\n", "a\n---\n", "[!", "> [!a]\n", "**a** ", "[**a](b) ", "*a **b ", "C:\\a ", "a\\\n", " ", "\t", "\n", "\r", "  - a\n", "가*나", "<br>", "<br");

    /// <summary>The text of a copy is of any kind and up to 262,144 characters long. Its time grows with its length only.</summary>
    [Theory]
    [MemberData(nameof(Repeated))]
    public void TimeIsInProportionToTheText(string part)
    {
        string source = string.Concat(Enumerable.Repeat(part, 262_144 / part.Length));
        long start = Stopwatch.GetTimestamp();
        PinMarkdownReader.Read(source);
        PinMarkdownReader.IsMarkdown(source);
        PinMarkdownReader.IsDiagram(source);
        // A quarter of a million squared takes minutes; the runners of the tests are slow and shared.
        Assert.InRange(Stopwatch.GetElapsedTime(start).TotalSeconds, 0, 10);
    }

    /// <summary>Any marks in any order are read, and what is no mark is still there.</summary>
    [Fact]
    public void AnyMixOfMarksIsRead()
    {
        string[] parts = ["*", "**", "_", "__", "~~", "`", "``", "```", "[", "](", ")", "!", "<", ">", "<!--", "-->", "&", ";", "\\", "\n", "\n\n", "\r\n", "  ", "\t", "- ", "1. ", "# ", "|", "|---|", "---", "가", "a", "0", ".", ":", "//", "https://", "[x] ", "[!NOTE]"];
        var random = new Random(71);
        for (int round = 0; round < 40_000; round++)
        {
            string source = string.Concat(Enumerable.Range(0, random.Next(1, 16)).Select(_ => parts[random.Next(parts.Length)]));
            string shown = Describe(source);
            // Only a comment and what follows the name of a language are left out.
            if (!source.Contains("<!--", StringComparison.Ordinal) && !source.Contains("```", StringComparison.Ordinal) && !source.Contains("~~~", StringComparison.Ordinal))
                Assert.True(shown.Count(static character => character == '가') >= source.Count(static character => character == '가'), $"{source}\n→\n{shown}");
        }
    }

    [Theory]
    [InlineData("# 배포 확인\n본문")]
    [InlineData("본문\n\n## 다음\n본문")]
    [InlineData("- 우유\n- 달걀")]
    [InlineData("1. 준비\n2. 배포")]
    [InlineData("- [ ] 할 일")]
    [InlineData("> 인용 한 줄\n> 두 줄")]
    [InlineData("```\ncode\n```")]
    [InlineData("| 가 | 나 |\n|---|---|\n| 1 | 2 |")]
    [InlineData("# API\n값은 `null;`일 수 있습니다.\n\n```js\nconst a = 1;\n```")]
    public void DocumentsAreMarkdown(string source) => Assert.True(PinMarkdownReader.IsMarkdown(source));

    [Theory]
    [InlineData("")]
    [InlineData("일반 메모 한 줄")]
    [InlineData("**중요한 내용**")]
    [InlineData("- 한 가지 안내입니다.")]
    [InlineData("#include <stdio.h>\n#define A 1")]
    [InlineData("// - first\n// - second\nlet items = [];")]
    [InlineData("/*\n * 하나\n * 둘\n */")]
    [InlineData("#!/bin/bash\n# 준비\n# 실행\necho a")]
    public void OtherTextsAreNoMarkdown(string source) => Assert.False(PinMarkdownReader.IsMarkdown(source));

    /// <summary>
    /// The blocks a line each: "h2: " a heading, "* " and "1. " items, "> " a quotation, "code js: " code and "---" a rule or the
    /// border between two lists. In {b|...} the text is bold, i slanted, s struck, m code and @ a link.
    /// </summary>
    private static string Describe(string source)
    {
        var text = new StringBuilder();
        Append(text, PinMarkdownReader.Read(source), "");
        return text.ToString().TrimEnd('\n');
    }

    private static void Append(StringBuilder text, IReadOnlyList<PinMarkdownBlock> blocks, string margin, string? first = null)
    {
        for (int index = 0; index < blocks.Count; index++)
        {
            string start = first ?? margin;
            first = null;
            switch (blocks[index])
            {
                case PinMarkdownText paragraph:
                    text.Append(start).Append(paragraph.Heading > 0 ? "h" + paragraph.Heading + ": " : "").Append(Describe(paragraph.Runs)).Append('\n');
                    break;
                case PinMarkdownCode code:
                    text.Append(start).Append(code.Language.Length > 0 ? "code " + code.Language + ": " : "code: ").Append(Escape(code.Text)).Append('\n');
                    break;
                case PinMarkdownRule:
                    text.Append(start).Append("---\n");
                    break;
                case PinMarkdownQuote quote:
                    Append(text, quote.Blocks, margin + "> ", start + "> ");
                    break;
                case PinMarkdownList list:
                    if (index > 0 && blocks[index - 1] is PinMarkdownList) text.Append(margin).Append("---\n");
                    foreach (PinMarkdownItem item in list.Items)
                    {
                        string marker = (item.Number is { } number ? number + ". " : item.IsChecked is null ? "* " : "") + (item.IsChecked switch { true => "[x] ", false => "[ ] ", null => "" });
                        if (item.Blocks.Count == 0) text.Append(start).Append(marker.TrimEnd()).Append('\n');
                        Append(text, item.Blocks, margin + "  ", start + marker);
                        start = margin;
                    }
                    break;
                case PinMarkdownTable table:
                    text.Append(start).Append("table ");
                    foreach (PinRichAlignment? column in table.Columns)
                        text.Append(column switch { PinRichAlignment.Left => '<', PinRichAlignment.Center => '^', PinRichAlignment.Right => '>', _ => '.' });
                    foreach (IReadOnlyList<IReadOnlyList<PinMarkdownRun>> row in table.Rows)
                    {
                        Assert.Equal(table.Columns.Count, row.Count);
                        text.Append('\n').Append(margin).Append(" | ").AppendJoin(" | ", row.Select(Describe)).Append(" |");
                    }
                    text.Append('\n');
                    break;
            }
        }
    }

    private static string Describe(IReadOnlyList<PinMarkdownRun> runs) => string.Concat(runs.Select(static run =>
    {
        string look = string.Concat(run.Style.HasFlag(PinRichTextStyle.Bold) ? "b" : "", run.Style.HasFlag(PinRichTextStyle.Italic) ? "i" : "",
            run.Style.HasFlag(PinRichTextStyle.Strikethrough) ? "s" : "", run.Style.HasFlag(PinRichTextStyle.Monospace) ? "m" : "", run.IsLink ? "@" : "");
        return look.Length == 0 ? Escape(run.Text) : "{" + look + "|" + Escape(run.Text) + "}";
    }));

    private static string Escape(string text) => text.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);
}
