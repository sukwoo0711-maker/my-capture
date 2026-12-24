using System.Buffers;
using System.Windows.Media;
using MyCapture.Core.Pin;

namespace MyCapture.App.Pinning;

/// <summary>
/// The font of a plain-text pin, for its picture and for the selectable text over it (F2). Only text
/// whose columns have to line up, or that reads as code or terminal output, needs a fixed-width font:
/// Korean and English sentences get wide, uneven word gaps in one. Everything else is drawn in the
/// app's reading font.
/// </summary>
/// <remarks>
/// Doubtful text stays fixed width. A sentence in Consolas is only loose; code in a proportional
/// font loses the shape it is read by.
/// </remarks>
internal static class PlainTextFont
{
    private const int MaxInspectedCharacters = 16_384;

    private enum Evidence
    {
        None,
        /// <summary>Seen in code and in ordinary text; it takes several such lines to decide.</summary>
        Hint,
        Code,
    }

    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdef");
    private static readonly SearchValues<char> Quotes = SearchValues.Create("\"'`");
    private static readonly SearchValues<char> Operators = SearchValues.Create("{}[]()<>;=+*/\\|&^%$#@~`_\"'");

    private static readonly string[] CodePrefixes =
    [
        "#!", "#undef ", "#ifndef ", "#endif", "#endregion", "<!--", "<?xml", "<?php", "<!DOCTYPE", "<!doctype", "{%", "<%", "```", "\"\"\"",
        "@media ", "@import ", "@font-face", "@keyframes ", "diff --git ", "@@ -", "+++ b/", "--- a/", "Traceback (most recent call last)",
        "Exception in thread", "Unhandled exception", "Caused by: ", "npm ERR!", "npm error ", "$env:", "@echo ", "-----BEGIN ",
    ];

    // Operators no sentence contains, and the brackets of an empty call, list or block.
    private static readonly string[] CodeOperators =
        ["=>", "&&", "||", "::", "==", "!=", "+=", "-=", "*=", "/=", ":=", "??", "?.", "++", "()", "[]", "{}", "</", "/>", "${", " = "];

    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> Declarations = Words(
        "public private protected internal static sealed abstract async extern virtual override readonly final export declare pub mut impl "
        + "int long short char float double bool boolean void unsigned signed string String object size_t int8_t int16_t int32_t int64_t uint8_t "
        + "uint16_t uint32_t uint64_t byte typedef template inline volatile const let var val auto return throw yield await raise new delete");

    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> Modifiers = Words(
        "public private protected internal static sealed abstract async extern virtual override readonly final export partial class struct interface enum record");

    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> Assembly = Words("mov lea xor cmp jmp jne jnz nop ret syscall");

    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> Dockerfile = Words("RUN COPY CMD ENTRYPOINT ENV EXPOSE WORKDIR ARG ADD VOLUME");

    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> SqlWords = Words(
        "SELECT INSERT UPDATE DELETE CREATE ALTER DROP TRUNCATE MERGE FROM WHERE JOIN LEFT RIGHT INNER OUTER CROSS GROUP ORDER HAVING VALUES UNION "
        + "LIMIT OFFSET WITH SET ON AND OR AS BY INTO TABLE INDEX VIEW EXEC DECLARE BEGIN END GO");

    // Commands that are not everyday words, and those that are and so also need an option or a path.
    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> Commands = Words(
        "git npm npx yarn pnpm pip pip3 dotnet docker kubectl cargo brew apt apt-get choco winget helm terraform adb ffmpeg curl wget ssh scp chmod "
        + "cd ls chown mkdir sudo conda uv gh aws gcloud az nuget msbuild cmake gradle mvn systemctl journalctl grep sed awk tar pwsh powershell ipconfig ping");

    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> PlainCommands = Words(
        "make go node python python3 java ruby perl cat echo export rm cp mv bash sh code touch kill start set type copy del dir find sort source cmd");

    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> SentenceWords = Words(
        "is was are were will would can could may might must should has have had does did do makes make lets uses gives and or for the a an to of in on "
        + "with not than that this it they you we but if when while because so as at by from");

    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> LogLevels = Words(
        "INFO WARN WARNING ERROR ERR DEBUG TRACE FATAL CRIT CRITICAL NOTICE VERBOSE info warn warning error debug trace fatal");

    internal static FontFamily FixedWidth { get; } = new("Consolas");

    /// <summary>Whether <paramref name="text"/> has to be drawn in a fixed-width font.</summary>
    internal static bool NeedsFixedWidth(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        ReadOnlySpan<char> sample = text.AsSpan(0, Math.Min(text.Length, MaxInspectedCharacters));
        if (sample.Contains('\t') || IsDiff(sample)) return true;
        int lines = 0, indented = 0, columns = 0, code = 0, hints = 0, paths = 0, marks = 0;
        foreach (ReadOnlySpan<char> raw in sample.EnumerateLines())
        {
            ReadOnlySpan<char> line = raw.Trim();
            // A rule between two parts of a notice says nothing about the text around it.
            if (line.IsEmpty || IsDivider(line)) continue;
            if (HasBoxDrawing(line) || IsToolOutput(line)) return true;
            lines++;
            // A chat window copies "  2:10 PM" under or beside a name; that is not a column.
            if (raw.Length > 2 && raw[0] == ' ' && raw[1] == ' ' && !IsClockTime(line)) indented++;
            if (HasColumnGap(line)) columns++;
            if (IsPath(line) || IsChangedFile(line)) paths++;
            // A comment, a prompt or a commit, where Markdown has a heading, a quotation or an item.
            if (line.Length > 1 && line[1] == ' ' && line[0] is '#' or '>' or '*' or '+' or '-') marks++;
            switch (Inspect(line))
            {
                case Evidence.Code: code++; break;
                case Evidence.Hint: hints++; break;
            }
        }
        // One line has nothing to line up with. A command or two inside a long message leaves it a message.
        return indented >= 2 || columns >= 2
            || (code > 0 && (code + hints) * 5 >= lines)
            || (hints >= 2 && hints * 10 >= lines * 3)
            || (paths >= 2 && paths * 2 >= lines)
            || (marks > 0 && IsSource(text));
    }

    /// <summary>
    /// Whether the signs at the start of lines belong to a script, a settings file, a diff or the output of a tool and not to
    /// Markdown. A block of commands that is copied without its fence has comments for headings.
    /// </summary>
    internal static bool IsSource(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        ReadOnlySpan<char> sample = text.AsSpan(0, Math.Min(text.Length, MaxInspectedCharacters));
        if (IsDiff(sample)) return true;
        int lines = 0, code = 0, items = 0, comments = 0, stacked = 0, described = 0, above = 0;
        foreach (ReadOnlySpan<char> raw in sample.EnumerateLines())
        {
            ReadOnlySpan<char> line = raw.Trim();
            // A block of code or a table: the text around it is Markdown.
            if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal) || line is ['|', .., '|']) return false;
            if (!line.IsEmpty && IsDivider(line)) continue;
            if (!line.IsEmpty && IsToolOutput(line)) return true;
            // The number signs of a comment or a heading.
            int signs = line.Length - line.TrimStart('#').Length;
            if (signs > 0 && signs < line.Length && !char.IsWhiteSpace(line[signs])) signs = 0;
            if (signs > 0)
            {
                comments++;
                // No heading has another one of its kind right below it.
                if (signs == above) stacked++;
            }
            else if (!line.IsEmpty)
            {
                lines++;
                if (IsCommitLine(raw) || IsSourceLine(line))
                {
                    if (line.StartsWith("- ", StringComparison.Ordinal)) items++;
                    else code++;
                    if (above > 0) described++;
                }
            }
            above = signs;
        }
        if (stacked > 0 && stacked * 2 >= comments && lines > 0) return true;
        // Without another setting, "- name: value" is an item of a list.
        return code > 0 && ((code + items) * 2 >= lines || (comments > 0 && described * 2 >= comments && (code + items) * 4 >= lines));
    }

    /// <summary>
    /// The changed lines of a file and those around them, or the branches of a repository: every line starts with a sign or a
    /// space, and '+' is one of the signs. The first line can have been selected from its middle.
    /// </summary>
    private static bool IsDiff(ReadOnlySpan<char> text)
    {
        int lines = 0, added = 0, others = 0;
        foreach (ReadOnlySpan<char> line in text.EnumerateLines())
        {
            if (line.IsWhiteSpace()) continue;
            // +82 10, -5 %
            bool signed = line[0] is '+' or '-' or '*' && (line.Length == 1 || !char.IsAsciiDigit(line[1]));
            if (signed && line[0] == '+') added++;
            // "+ text" can be an item of a list.
            if (signed && (line[0] != '+' || (line.Length > 2 && (line[1] != ' ' || line[2] == ' ')))) others++;
            if (lines++ > 0 && line[0] is not ('+' or '-' or '*' or ' ' or '\\')) return false;
        }
        return lines > 1 && added > 0 && others > 0;
    }

    /// <summary>A line only a tool writes: git, npm, Gradle, PowerShell's errors, "ls -l" and "tree".</summary>
    private static bool IsToolOutput(ReadOnlySpan<char> line)
    {
        switch (line[0])
        {
            case 'd' when line.StartsWith("diff --git ", StringComparison.Ordinal):
            case '@' when line.StartsWith("@@ -", StringComparison.Ordinal):
            case '*' when line is "* What went wrong:" or "* Try:":
                return true;
            case 'c' when line.StartsWith("commit ", StringComparison.Ordinal):
                return HashLength(line[7..]) is > 0 and var length && (length + 7 == line.Length || line[(length + 7)..].StartsWith(" (", StringComparison.Ordinal));
            case '>' when line.StartsWith("> ", StringComparison.Ordinal):
                // > Task :app:compileKotlin, > my-app@1.4.2 build
                ReadOnlySpan<char> name = line[2..];
                if (name.StartsWith("Task :", StringComparison.Ordinal)) return true;
                name = name[..Math.Max(0, name.IndexOf(' '))];
                return name.LastIndexOf('@') is > 0 and var version && (version + 1 == name.Length || char.IsAsciiDigit(name[version + 1]));
            case '+':
                ReadOnlySpan<char> detail = line[1..].TrimStart();
                return detail.StartsWith("CategoryInfo ", StringComparison.Ordinal) || detail.StartsWith("FullyQualifiedErrorId ", StringComparison.Ordinal)
                    || (detail.StartsWith('~') && detail.TrimEnd('~').IsEmpty) || line.StartsWith("+---", StringComparison.Ordinal);
            case '\\':
                return line.StartsWith("\\---", StringComparison.Ordinal);
            case '-' or 'd' or 'l':
                // drwxr-xr-x
                return line.Length > 10 && line[1] is 'r' or '-' && !line[1..10].ContainsAnyExcept("-rwxsStT") && line[1..10].Contains('r') && line[10] is ' ' or '+' or '.' or '@';
        }
        return false;
    }

    /// <summary>The length of the commit id at the start of <paramref name="text"/>, or 0.</summary>
    private static int HashLength(ReadOnlySpan<char> text)
    {
        int length = text.IndexOfAnyExcept(HexDigits);
        if (length < 0) length = text.Length;
        return length is >= 7 and <= 40 && text[..length].ContainsAnyInRange('0', '9') && text[..length].ContainsAnyInRange('a', 'f') ? length : 0;
    }

    /// <summary>"* | 3c2883c1e Merge branch 'main'" and "* main  3c2883c1e [origin/main] Merge", as git lists commits and branches.</summary>
    private static bool IsCommitLine(ReadOnlySpan<char> line)
    {
        ReadOnlySpan<char> entry = line.TrimStart("*+|/\\_ ");
        // The lines between commits, and not a dividing line of asterisks
        if (entry.IsEmpty) return line.Contains('|');
        int length = HashLength(entry);
        if (length == 0 && (line[0] is '*' or '+' || line.StartsWith("  ", StringComparison.Ordinal)) && entry.IndexOf(' ') is > 0 and var name)
        {
            entry = entry[name..].TrimStart();
            length = HashLength(entry);
        }
        return length > 0 && length < entry.Length && entry[length] == ' ';
    }

    private static bool IsSourceLine(ReadOnlySpan<char> line)
    {
        // A command after the prompt of its shell
        if (line.StartsWith("> ", StringComparison.Ordinal) && line[2..].Trim() is { IsEmpty: false } command) return Inspect(command) == Evidence.Code;
        // An item, a tag, a link, a picture, bold text or code in a sentence
        if (line[0] == '<' || line.StartsWith("* ", StringComparison.Ordinal) || line.Contains("](", StringComparison.Ordinal)
            || line.Contains("][", StringComparison.Ordinal) || line.Contains("![", StringComparison.Ordinal) || HasPair(line, "**") || HasPair(line, "`")) return false;
        if (line.IndexOf(" #", StringComparison.Ordinal) is > 0 and var comment) line = line[..comment].TrimEnd();
        if (Inspect(line) != Evidence.None || line.EndsWith(" \\", StringComparison.Ordinal) || line.EndsWith(" `", StringComparison.Ordinal)) return true;
        if (line[0] is '"' or '\'' && line is [.., '"' or '\'', ',']) return true;
        // name, exists = find(path); next unless pods.include?(name)
        if (line[^1] != '.' && WordCount(line) <= 8 && !line.Contains("://", StringComparison.Ordinal) && !HasCjk(line) && HasCodeShape(line)) return true;
        return !line.Contains(' ') && (IsPath(line.TrimStart('!')) || line[0] is '.' or '/' or '!' || line.Contains('*'));
    }

    private static bool HasPair(ReadOnlySpan<char> line, string mark) =>
        line.IndexOf(mark, StringComparison.Ordinal) is >= 0 and var first && line[(first + mark.Length)..].Contains(mark, StringComparison.Ordinal);

    private static Evidence Inspect(ReadOnlySpan<char> line)
    {
        foreach (string prefix in CodePrefixes)
            if (line.StartsWith(prefix, StringComparison.Ordinal)) return Evidence.Code;
        bool latin = !HasCjk(line);
        char first = line[0], last = line[^1];
        // The Markdown renderer's marks of a source line that starts with a sign: comments, directives and attributes.
        bool syntax = first is '/' or '#' or '*' or '@' && line.Length <= 512 && PinMarkdownReader.IsCodeLine(line);
        if (first == '}' || (syntax && first is '/' or '#')) return Evidence.Code;
        if (IsPrompt(line) || IsStackFrame(line) || IsColumnRuler(line) || IsHexBytes(line)) return Evidence.Code;
        if (InspectLog(line) is var log and not Evidence.None) return log;
        if (InspectData(line, latin) is var data and not Evidence.None) return data;
        if (InspectMarkup(line) is var markup and not Evidence.None) return markup;
        if (syntax && (first == '*' || (first == '@' && char.IsAsciiLetter(line[1])))) return Evidence.Hint;
        if (InspectStatement(line, latin, first, last) is var statement and not Evidence.None) return statement;
        if (latin && InspectCommand(line) is var command and not Evidence.None) return command;
        return latin ? InspectSigns(line) : Evidence.None;
    }

    /// <summary>A line of source code: how it starts, how it ends and what stands between.</summary>
    private static Evidence InspectStatement(ReadOnlySpan<char> line, bool latin, char first, char last)
    {
        ReadOnlySpan<char> word = Identifier(line);
        ReadOnlySpan<char> rest = line[word.Length..];
        bool shaped = HasCodeShape(line);
        if (last == '{') return latin || shaped ? Evidence.Code : Evidence.Hint;
        if (last == ';')
        {
            if (shaped || Declarations.Contains(word) || (latin && word.Length > 0 && rest.IndexOfAny(".:_") >= 0 && WordCount(line) <= 3)) return Evidence.Code;
            ReadOnlySpan<char> statement = line.TrimEnd("; ");
            // An empty statement.
            if (statement.IsEmpty) return Evidence.Hint;
            Evidence start = InspectStatement(statement, latin, first, statement[^1]);
            // A clause of a contract ends with a semicolon too.
            return start != Evidence.None ? start : latin && WordCount(line) <= 4 ? Evidence.Hint : Evidence.None;
        }
        // .card { padding: 16px; }
        if (last == '}' && latin && line.IndexOf('{') is var open and >= 0 && line[open..].IndexOfAny(":;(=$") >= 0) return Evidence.Code;
        // \begin{equation}
        if (first == '\\' && line.Length > 1 && char.IsAsciiLetter(line[1]) && latin) return Evidence.Code;
        if (first == '.' && line.Length > 2 && char.IsAsciiLetter(line[1]) && line.Contains('(')) return Evidence.Code;
        // $total = 3, $item.Price; "$USD 20" is a price
        if (first == '$' && Identifier(line[1..]) is { Length: > 0 } variable
            && (shaped || (line.Length > variable.Length + 1 && line[variable.Length + 1] is '=' or '.' or '[' or ':'))) return Evidence.Code;
        if (word.IsEmpty) return Evidence.None;
        if (InspectSql(line, word) is var sql and not Evidence.None) return sql;

        ReadOnlySpan<char> tail = rest.TrimStart();
        bool call = rest.Length > 0 && rest[0] == '(';
        switch (word)
        {
            case "import":
                if (rest.IndexOfAny(Quotes) >= 0 || rest.Contains('{')) return Evidence.Code;
                return latin && (WordCount(line) == 2 || rest.Contains(" as ", StringComparison.Ordinal)) ? Evidence.Hint : Evidence.None;
            case "from":
                // from .model import Model
                ReadOnlySpan<char> module = tail.TrimStart('.');
                return WordCount(line) >= 4 && (module.Length < tail.Length || Identifier(module).Length > 0)
                    && module[DottedName(module).Length..].TrimStart().StartsWith("import ", StringComparison.Ordinal) ? Evidence.Code : Evidence.None;
            case "using" or "namespace" or "package" or "module":
                return latin && WordCount(line) == 2 ? tail.Contains('.') ? Evidence.Code : Evidence.Hint : Evidence.None;
            case "class" or "struct" or "interface" or "enum" or "trait":
                // "class starts at nine (room 3)" is a sentence: what follows the name decides.
                ReadOnlySpan<char> heritage = tail[Identifier(tail).Length..];
                if (!latin || heritage.Length == tail.Length) return Evidence.None;
                if (heritage.StartsWith(':') || heritage.StartsWith('(') || heritage.StartsWith('<') || heritage.StartsWith(" : ", StringComparison.Ordinal)
                    || heritage.StartsWith(" extends ", StringComparison.Ordinal) || heritage.StartsWith(" implements ", StringComparison.Ordinal)) return Evidence.Code;
                return heritage.IsEmpty ? Evidence.Hint : Evidence.None;
            case "def" or "fn" or "func" or "fun" or "function" or "sub":
                return HasCall(rest) || tail.StartsWith('(') ? Evidence.Code : latin && WordCount(line) == 2 ? Evidence.Hint : Evidence.None;
            case "if" or "for" or "while" or "switch" or "foreach" or "catch" or "elif" or "elseif" or "with" or "except" or "until" or "unless":
                if (tail.StartsWith('(') && last is ')' or ':' or '}') return Evidence.Code;
                if (line.EndsWith("; then", StringComparison.Ordinal) || line.EndsWith("; do", StringComparison.Ordinal)) return Evidence.Code;
                if (last != ':' || !latin) return Evidence.None;
                return shaped || rest.Contains(" in ", StringComparison.Ordinal) || rest.Contains(" not ", StringComparison.Ordinal) || rest.IndexOfAny("_<>=") >= 0
                    ? Evidence.Code : Evidence.Hint;
            case "else" or "try" or "finally" or "do":
                return rest is ":" ? Evidence.Code : rest.IsEmpty ? Evidence.Hint : Evidence.None;
            case "fi" or "done" or "esac" or "end" or "begin" or "pass" or "then":
                return rest.IsEmpty ? Evidence.Hint : Evidence.None;
        }
        if (Assembly.Contains(word) && WordCount(line) <= 4) return Evidence.Code;
        if (Dockerfile.Contains(word) && latin && rest.StartsWith(' ')) return Evidence.Hint;
        if (Declarations.Contains(word) && !call)
        {
            // public static class Order
            return shaped || HasCall(rest) || (Modifiers.Contains(word) && Modifiers.Contains(Identifier(tail))) ? Evidence.Code : Evidence.None;
        }

        ReadOnlySpan<char> name = DottedName(line);
        ReadOnlySpan<char> after = line[name.Length..];
        if (after.Length > 1 && after[0] == '(' && last == ')')
        {
            // "Seoul(Korea)" is a place; print("x"), main() and list.Add(item) are calls.
            ReadOnlySpan<char> arguments = after[1..^1];
            bool literal = arguments.IsEmpty || arguments.IndexOfAny(Quotes) >= 0;
            return literal || (latin && (char.IsAsciiLetterLower(first) || name.Contains('.') || name.Contains('_'))) ? Evidence.Code : Evidence.None;
        }
        return InspectAssignment(name, after);
    }

    private static Evidence InspectAssignment(ReadOnlySpan<char> name, ReadOnlySpan<char> after)
    {
        if (after.IsEmpty) return Evidence.None;
        if (after[0] == '[' && after.IndexOf(']') is var close and > 0) after = after[(close + 1)..];
        ReadOnlySpan<char> sign = after.TrimStart();
        foreach (string compound in CompoundAssignments)
            if (sign.StartsWith(compound, StringComparison.Ordinal)) return Evidence.Code;
        if (!sign.StartsWith('=') || sign.StartsWith("==", StringComparison.Ordinal)) return Evidence.None;
        ReadOnlySpan<char> value = sign[1..].TrimStart();
        // "MODE=1로 실행하면 …" is a sentence about a setting.
        if (after[0] == '=' && name.Length > 1 && !name.ContainsAnyExcept(SettingName)) return HasCjk(value) && value.Contains(' ') ? Evidence.None : Evidence.Code;
        // self.handle = None; "Radius.Control = 6 is the control radius" is a sentence.
        if (name.IndexOfAny('.', '_') > 0 && !HasCjk(value) && WordCount(value) <= 3) return Evidence.Code;
        return value.Length > 0 && (value[0] is '"' or '\'' or '[' or '{' || HasCall(value)) ? Evidence.Code : Evidence.Hint;
    }

    private static readonly string[] CompoundAssignments = ["+=", "-=", "*=", "/=", ":=", "?=", "|=", "&=", "??="];
    private static readonly SearchValues<char> SettingName = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_");

    private static Evidence InspectSql(ReadOnlySpan<char> line, ReadOnlySpan<char> word)
    {
        bool upper = SqlWords.Contains(word);
        if (upper)
        {
            int keywords = 0;
            foreach (Range range in line.Split(' '))
                if (SqlWords.Contains(line[range].Trim("(),;")) && ++keywords >= 2) return Evidence.Code;
            return word.Length > 3 ? Evidence.Hint : Evidence.None;
        }
        // Lower-case SQL starts like a sentence: "select a file from the list".
        ReadOnlySpan<char> rest = line[word.Length..];
        bool signs = line.IndexOfAny("*=<>;_(") >= 0;
        return word switch
        {
            "select" => rest.Contains(" from ", StringComparison.Ordinal) ? signs ? Evidence.Code : Evidence.Hint
                : signs || rest.Contains(',') ? Evidence.Hint : Evidence.None,
            "insert" => rest.StartsWith(" into ", StringComparison.Ordinal) ? signs ? Evidence.Code : Evidence.Hint : Evidence.None,
            "update" => rest.Contains(" set ", StringComparison.Ordinal) && signs ? Evidence.Code : Evidence.None,
            "delete" => rest.StartsWith(" from ", StringComparison.Ordinal) ? signs ? Evidence.Code : Evidence.Hint : Evidence.None,
            "create" or "alter" or "drop" => rest.StartsWith(" table ", StringComparison.Ordinal) || rest.StartsWith(" index ", StringComparison.Ordinal)
                ? Evidence.Hint : Evidence.None,
            "from" => WordCount(line) <= 3 && !rest.Contains('.') && line[^1] is not ('!' or '?') ? Evidence.Hint : Evidence.None,
            "where" or "having" => signs ? Evidence.Code : Evidence.None,
            "order" or "group" => rest.StartsWith(" by ", StringComparison.Ordinal) && WordCount(line) <= 4 ? Evidence.Hint : Evidence.None,
            "join" or "inner" or "left" or "right" or "cross" => rest.Contains(" on ", StringComparison.Ordinal) && signs ? Evidence.Code : Evidence.None,
            _ => Evidence.None,
        };
    }

    /// <summary>JSON, YAML, INI and .env lines, and mail-style headers of a protocol dump.</summary>
    private static Evidence InspectData(ReadOnlySpan<char> line, bool latin)
    {
        char first = line[0], last = line[^1];
        if (first is '"' or '\'')
        {
            int close = line[1..].IndexOf(first);
            if (close > 0)
            {
                ReadOnlySpan<char> value = line[(close + 2)..].TrimStart();
                if (value.StartsWith(':') && value[1..].TrimStart() is { Length: > 0 } item
                    && (item[0] is '"' or '\'' or '{' or '[' or '-' || char.IsAsciiDigit(item[0]) || item.StartsWith("true", StringComparison.Ordinal)
                        || item.StartsWith("false", StringComparison.Ordinal) || item.StartsWith("null", StringComparison.Ordinal))) return Evidence.Code;
            }
            // The items of a list: "a.json", "b.json",
            if (latin && last == ',' && line.Length > 2 && line[^2] is '"' or '\'' or ')' or ']') return Evidence.Hint;
        }
        if (first is '{' or '[' && line.Length > 1)
        {
            char inner = line[1..].TrimStart() is { Length: > 0 } body ? body[0] : last;
            if (last is '}' or ']' or ',' && (inner is '"' or '{' || (first == '{' && latin && line.Contains(':')))) return Evidence.Code;
            // [InlineData(1)]
            if (first == '[' && Identifier(line[1..]) is { Length: > 0 } attribute && line.Length > attribute.Length + 1 && line[attribute.Length + 1] == '(') return Evidence.Code;
            // [section]; "[공지]" is a heading.
            if (first == '[' && last == ']' && latin && !line[1..^1].ContainsAny("[]") && WordCount(line) <= 2) return Evidence.Hint;
        }
        if (line.TrimStart("[]{}(),").IsEmpty) return line.ContainsAny("{}") ? Evidence.Code : Evidence.Hint;
        ReadOnlySpan<char> entry = line.StartsWith("- ", StringComparison.Ordinal) ? line[2..].TrimStart() : line;
        int length = 0;
        while (length < entry.Length && (char.IsAsciiLetterLower(entry[length]) || (length > 0 && (char.IsAsciiLetterOrDigit(entry[length]) || entry[length] is '_' or '-' or '.')))) length++;
        // "name: api"; what follows the name in a list of explanations is a sentence.
        if (length > 0 && length < entry.Length && entry[length] == ':' && (length + 1 == entry.Length || entry[length + 1] == ' ')
            && WordCount(entry[(length + 1)..]) <= (latin ? 6 : 3)) return Evidence.Hint;
        return Evidence.None;
    }

    private static Evidence InspectMarkup(ReadOnlySpan<char> line)
    {
        if (line[0] != '<' || line.Length < 3) return Evidence.None;
        int at = line[1] == '/' ? 2 : 1;
        if (!char.IsAsciiLetter(line[at])) return Evidence.None;
        while (at < line.Length && (char.IsAsciiLetterOrDigit(line[at]) || line[at] is '-' or ':' or '.')) at++;
        if (at == line.Length || !(line[at] is '>' or '/' || line[at] == ' ')) return Evidence.None;
        if (at == line.Length - 1 && line[..at].ContainsAny(".:")) return Evidence.Code;
        if (!line.Contains('>')) return line.Contains("=\"", StringComparison.Ordinal) ? Evidence.Code : Evidence.Hint;
        return line[1] == '/' || line.Contains("</", StringComparison.Ordinal) || line.Contains("/>", StringComparison.Ordinal)
            || line.Contains("=\"", StringComparison.Ordinal) ? Evidence.Code : Evidence.Hint;
    }

    /// <summary>A log line: a clock time with seconds, or a level at the start.</summary>
    private static Evidence InspectLog(ReadOnlySpan<char> line)
    {
        // 3c2883c1e Merge branch 'main'
        if (HashLength(line) is > 0 and var hash && hash < line.Length && line[hash] == ' ') return Evidence.Hint;
        ReadOnlySpan<char> body = line.TrimStart("[(");
        bool bracketed = body.Length < line.Length;
        int level = LevelLength(body);
        if (level > 0 && level < body.Length)
        {
            char next = body[level];
            if (bracketed && next == ']') return Evidence.Code;
            if (char.IsAsciiLetterUpper(body[0]) && next is ' ' or ':') return Evidence.Hint;
            if (next == ':' && body.Length > level + 1 && body[level + 1] == ' ') return Evidence.Hint;
        }
        if (line.Contains("): error ", StringComparison.Ordinal) || line.Contains("): warning ", StringComparison.Ordinal)
            || line.Contains(" HTTP/1.", StringComparison.Ordinal) || (line.StartsWith("HTTP/1.", StringComparison.Ordinal) && WordCount(line) <= 4)) return Evidence.Code;
        int time = TimestampLength(body);
        if (time == 0) return Evidence.None;
        ReadOnlySpan<char> message = body[time..].TrimStart("])}|:- ");
        if (LevelLength(message.TrimStart("[(")) > 0) return Evidence.Code;
        // A chat export also starts its lines with a date and a time, then a name.
        return HasCjk(message) ? Evidence.None : Evidence.Hint;
    }

    private static int LevelLength(ReadOnlySpan<char> text)
    {
        ReadOnlySpan<char> word = Identifier(text);
        return LogLevels.Contains(word) ? word.Length : 0;
    }

    /// <summary>The length of "2026-12-23 10:11:12.345", "10:11:12" or "Dec 23 10:11:12" at the start, or 0.</summary>
    private static int TimestampLength(ReadOnlySpan<char> text)
    {
        int at = 0;
        while (at < text.Length && at < 32)
        {
            // hh:mm:ss
            if (at + 8 <= text.Length && Digits(text.Slice(at, 2)) && text[at + 2] == ':' && Digits(text.Slice(at + 3, 2)) && text[at + 5] == ':'
                && Digits(text.Slice(at + 6, 2)))
            {
                if (at > 0 && text[at - 1] is not (' ' or 'T')) return 0;
                at += 8;
                while (at < text.Length && (char.IsAsciiDigit(text[at]) || text[at] is '.' or ',' or 'Z')) at++;
                return at;
            }
            if (!(char.IsAsciiLetterOrDigit(text[at]) || text[at] is '-' or '/' or ' ' or '.')) return 0;
            at++;
        }
        return 0;

        static bool Digits(ReadOnlySpan<char> value) => char.IsAsciiDigit(value[0]) && char.IsAsciiDigit(value[1]);
    }

    private static bool IsStackFrame(ReadOnlySpan<char> line)
    {
        if (line.StartsWith("at ", StringComparison.Ordinal))
        {
            ReadOnlySpan<char> frame = line[3..];
            int open = frame.IndexOf('(');
            return open > 0 && frame[..open].Contains('.') && !frame[..open].Contains(' ');
        }
        if (line.StartsWith("File \"", StringComparison.Ordinal)) return line.Contains("\", line ", StringComparison.Ordinal);
        // System.NullReferenceException: …, TypeError: …
        ReadOnlySpan<char> name = DottedName(line);
        return name.Length >= 8 && (name.EndsWith("Exception", StringComparison.Ordinal) || name.EndsWith("Error", StringComparison.Ordinal))
            && (name.Length == line.Length ? name.Contains('.') : line[name.Length] == ':');
    }

    private static bool IsPrompt(ReadOnlySpan<char> line)
    {
        if (line.Length < 2) return false;
        // "$ 20" is a price.
        if (line[0] == '$' && line[1] == ' ') return line.Length > 2 && (char.IsAsciiLetter(line[2]) || line[2] is '.' or '/' or '~');
        if (line.StartsWith(">>> ", StringComparison.Ordinal)) return !HasCjk(line) || line.IndexOfAny(Quotes) >= 0;
        if (line.StartsWith("\u276F ", StringComparison.Ordinal) || line.StartsWith("\u279C ", StringComparison.Ordinal)) return line.Length > 2 && line[2] < 0x80;
        int close = line.IndexOf('>');
        if (close > 0 && line.StartsWith("PS ", StringComparison.Ordinal)) return line[..close].ContainsAny("\\/~");
        if (close > 2 && char.IsAsciiLetter(line[0]) && line[1] == ':' && line[2] == '\\') return !line[..close].Contains('<');
        // user@host:~$ command, [user@host dir]# command
        int at = line.IndexOf('@');
        if (at <= 0 || Identifier(line.TrimStart('[')).IsEmpty || line[..at].Contains(' ')) return false;
        int sign = line.IndexOfAny("$#%");
        return sign > at + 1 && sign - at < 80 && !char.IsAsciiDigit(line[sign - 1]) && (sign + 1 == line.Length || line[sign + 1] == ' ') && line[at..sign].ContainsAny(":~]");
    }

    private static Evidence InspectCommand(ReadOnlySpan<char> line)
    {
        int space = line.IndexOf(' ');
        // A sentence can start with a command's name: "make sure it works."
        if (line.Contains(" && ", StringComparison.Ordinal) || line.StartsWith("& ", StringComparison.Ordinal)) return Evidence.Code;
        if (space <= 0 || line[^1] is '?' or '!' || (line[^1] == '.' && char.IsAsciiLetterOrDigit(line[^2]))) return Evidence.None;
        ReadOnlySpan<char> command = line[..space], arguments = line[(space + 1)..].TrimStart();
        bool option = arguments.StartsWith('-') && arguments.Length > 1 && arguments[1] is '-' or >= 'A' and <= 'z'
            || arguments.Contains(" --", StringComparison.Ordinal) || HasOption(arguments);
        int end = arguments.IndexOf(' ');
        ReadOnlySpan<char> next = end < 0 ? arguments : arguments[..end];
        if (Commands.Contains(command)) return option || !SentenceWords.Contains(next) ? Evidence.Code : Evidence.None;
        if (PlainCommands.Contains(command)) return option || next.ContainsAny("/\\$\"'=~.") ? Evidence.Code : Evidence.None;
        // Get-ChildItem -Recurse
        if (command.IndexOf('-') is var dash and > 1 && dash + 1 < command.Length && char.IsAsciiLetterUpper(command[0]) && char.IsAsciiLetterUpper(command[dash + 1])
            && (option || arguments.Contains('$'))) return Evidence.Code;
        return arguments.Contains(" --", StringComparison.Ordinal) && !command.ContainsAnyExceptInRange('!', '~') && char.IsAsciiLetterLower(command[0]) ? Evidence.Hint : Evidence.None;
    }

    private static bool HasOption(ReadOnlySpan<char> arguments)
    {
        for (int at = arguments.IndexOf(" -", StringComparison.Ordinal); at >= 0;)
        {
            if (at + 2 < arguments.Length && char.IsAsciiLetter(arguments[at + 2])) return true;
            int next = arguments[(at + 2)..].IndexOf(" -", StringComparison.Ordinal);
            if (next < 0) break;
            at += next + 2;
        }
        return false;
    }

    private static bool HasCodeShape(ReadOnlySpan<char> line)
    {
        foreach (string sign in CodeOperators)
            if (line.Contains(sign, StringComparison.Ordinal)) return true;
        return HasCall(line);
    }

    /// <summary>A Latin name directly followed by a parenthesis, apart from the plural of "item(s)".</summary>
    private static bool HasCall(ReadOnlySpan<char> text)
    {
        for (int at = 1; at < text.Length; at++)
            if (text[at] == '(' && (char.IsAsciiLetterOrDigit(text[at - 1]) || text[at - 1] is '_' or '>')
                && !text[at..].StartsWith("(s)", StringComparison.Ordinal) && !text[at..].StartsWith("(es)", StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>A line made largely of signs: an expression or, when half of it is, a pattern such as "^(\\d{3})-(\\d{4})$".</summary>
    private static Evidence InspectSigns(ReadOnlySpan<char> line)
    {
        if (line.Length < 8 || line.Contains("://", StringComparison.Ordinal)) return Evidence.None;
        int signs = 0, characters = 0;
        foreach (char character in line)
        {
            if (character == ' ') continue;
            characters++;
            if (Operators.Contains(character)) signs++;
        }
        if (signs * 4 < characters) return Evidence.None;
        return signs * 5 >= characters * 2 && line.Contains('\\') ? Evidence.Code : Evidence.Hint;
    }

    /// <summary>Boxes, trees and bars. A line drawn only with horizontal strokes is a rule or decorates a heading.</summary>
    private static bool HasBoxDrawing(ReadOnlySpan<char> line)
    {
        foreach (char character in line)
            if (character is >= '\u2500' and <= '\u259F' && character is not ('\u2500' or '\u2501' or '\u2504' or '\u2505' or '\u2508' or '\u2509'
                or '\u254C' or '\u254D' or '\u2550')) return true;
        return false;
    }

    private static bool IsDivider(ReadOnlySpan<char> line)
    {
        if (line.Length < 3) return false;
        foreach (char character in line)
            if (character != ' ' && !(character == line[0] && !char.IsLetterOrDigit(character) && character is not ('{' or '}' or '[' or ']' or '(' or ')' or ';'))) return false;
        return !IsColumnRuler(line);
    }

    /// <summary>The line under a table's headings: "----  ------", "----+-----" or "+---+---+".</summary>
    private static bool IsColumnRuler(ReadOnlySpan<char> line)
    {
        if (line[0] is not ('-' or '+' or '=' or '|')) return false;
        if (line.ContainsAnyExcept("-+=| ")) return false;
        int groups = 0;
        for (int at = 0; at < line.Length;)
        {
            int length = 0;
            while (at + length < line.Length && line[at + length] is '-' or '=') length++;
            if (length >= 2) groups++;
            at += Math.Max(1, length);
        }
        return groups >= 2 || (groups == 1 && line.Contains('+'));
    }

    /// <summary>Two or more spaces between words, or cells between bars, as in a table laid out with spaces.</summary>
    private static bool HasColumnGap(ReadOnlySpan<char> line)
    {
        if (line.Count('|') >= 2) return true;
        for (int at = line.IndexOf("  ", StringComparison.Ordinal); at > 0;)
        {
            int end = at + 2;
            while (end < line.Length && line[end] == ' ') end++;
            // Two spaces after a sentence are typing, not a column, and so is the time after a chat name.
            bool sentence = end - at == 2 && line[at - 1] is '.' or '!' or '?' or ':' or ';' or ',' or '\u2026' or '\u3002' or ')' or '"' or '\'' or '\u201D' or '\u2019';
            if (!sentence && !IsClockTime(line[end..])) return true;
            int next = line[end..].IndexOf("  ", StringComparison.Ordinal);
            if (next < 0) return false;
            at = end + next;
        }
        return false;
    }

    /// <summary>"오후 2:10", "2:10 PM" or "14:10", alone.</summary>
    private static bool IsClockTime(ReadOnlySpan<char> text)
    {
        if (text.Length > 12) return false;
        int colon = text.IndexOf(':');
        if (colon <= 0 || colon + 2 >= text.Length || !char.IsAsciiDigit(text[colon - 1]) || !char.IsAsciiDigit(text[colon + 1])) return false;
        foreach (char character in text)
            if (!(char.IsAsciiDigit(character) || character is ':' or ' ' or '.' or 'A' or 'P' or 'M' or 'a' or 'p' or 'm' or '오' or '전' or '후')) return false;
        return true;
    }

    /// <summary>A line that is only a file or folder path.</summary>
    private static bool IsPath(ReadOnlySpan<char> line)
    {
        if (line.Length < 3 || line.Contains("://", StringComparison.Ordinal)) return false;
        if (char.IsAsciiLetter(line[0]) && line[1] == ':' && line[2] is '\\' or '/') return true;
        if (line.StartsWith("\\\\", StringComparison.Ordinal)) return true;
        if (line.Contains(' ') || HasCjk(line)) return false;
        // bin/ and *.user, as in a .gitignore
        if ((line[^1] == '/' && line[0] != '/') || (line[0] == '*' && line[1] == '.')) return true;
        if (line[0] == '/' || line.StartsWith("./", StringComparison.Ordinal) || line.StartsWith("../", StringComparison.Ordinal)
            || line.StartsWith("~/", StringComparison.Ordinal)) return line[1..].Contains('/') || line[0] == '.';
        // src/app/main.cs
        int slash = line.IndexOfAny("/\\");
        return slash > 0 && line.LastIndexOf('.') > slash;
    }

    /// <summary>" M src/main.cs" and "?? bin/", as "git status -s" lists them.</summary>
    private static bool IsChangedFile(ReadOnlySpan<char> line)
    {
        int status = line.IndexOf(' ');
        return status is 1 or 2 && !line[..status].ContainsAnyExcept("MADRCU?!") && IsPath(line[(status + 1)..].TrimStart());
    }

    private static bool IsHexBytes(ReadOnlySpan<char> line)
    {
        int bytes = 0;
        foreach (Range range in line.Split(' '))
        {
            ReadOnlySpan<char> part = line[range];
            if (part.IsEmpty) continue;
            if (part.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) part = part[2..].TrimEnd(',');
            if (part.Length != 2 || !char.IsAsciiHexDigit(part[0]) || !char.IsAsciiHexDigit(part[1])) return false;
            bytes++;
        }
        return bytes >= 4 && line.ContainsAnyExceptInRange('0', '9');
    }

    /// <summary>The Latin name at the start of <paramref name="text"/>, empty when it starts with anything else.</summary>
    private static ReadOnlySpan<char> Identifier(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty || !(char.IsAsciiLetter(text[0]) || text[0] == '_')) return [];
        int length = 1;
        while (length < text.Length && (char.IsAsciiLetterOrDigit(text[length]) || text[length] == '_')) length++;
        return text[..length];
    }

    private static ReadOnlySpan<char> DottedName(ReadOnlySpan<char> text)
    {
        int length = Identifier(text).Length;
        while (length > 0 && length + 1 < text.Length && text[length] == '.' && Identifier(text[(length + 1)..]) is { Length: > 0 } next) length += 1 + next.Length;
        return text[..length];
    }

    private static int WordCount(ReadOnlySpan<char> line)
    {
        int words = 0;
        bool inside = false;
        foreach (char character in line)
        {
            bool space = character == ' ';
            if (!space && !inside) words++;
            inside = !space;
        }
        return words;
    }

    private static bool HasCjk(ReadOnlySpan<char> text) => text.IndexOfAnyInRange('\u1100', '\u11FF') >= 0
        || text.IndexOfAnyInRange('\u3041', '\uD7AF') >= 0;

    private static HashSet<string>.AlternateLookup<ReadOnlySpan<char>> Words(string words) =>
        new HashSet<string>(words.Split(' '), StringComparer.Ordinal).GetAlternateLookup<ReadOnlySpan<char>>();
}
