using System.Text.RegularExpressions;

namespace MyCapture.Core.Pin;

public static partial class PinMarkdownReader
{
    private const int MaxInspectedCharacters = 16_384;

    // Comments, directives and closing braces, which no other text begins a line with, and what a sentence can look like as well.
    private const string CodeMarks = @"/{2,3}|/\*|\*/|\*[ \t]+@\w|\*[ \t]*$|#(?:include|define|if|ifdef|pragma|region)\b|\}[;,)]*\s*$";
    private const string CodeEnds = @"@\w+(?:\(.*\))?\s*$)|;\s*$|\{\s*$";
    private static readonly Regex CodeMark = Pattern(@"^\s*(?:" + CodeMarks + "|#!)");
    private static readonly Regex CodeStatement = Pattern(@"^\s*(?:(?:import|using|namespace|class|def|function|const|let|var)\s+|[\w.$]+\([^\r\n]*\)\s*;?\s*$|" + CodeEnds);
    private static readonly Regex CodeSyntaxLine = Pattern(@"^\s*(?:" + CodeMarks + "|" + CodeEnds);
    private static readonly Regex DiagramDeclaration = Pattern(
        @"^(?:(?:flowchart|graph)[ \t]+(?:TB|TD|BT|RL|LR)(?:[ \t]*;.*)?[ \t]*|(?:sequenceDiagram|classDiagram|stateDiagram(?:-v2)?|erDiagram|gantt|mindmap|timeline|journey|gitGraph|quadrantChart|requirementDiagram|C4Context|C4Container|C4Component|C4Dynamic|C4Deployment|block-beta|packet-beta|architecture-beta|sankey-beta|xychart-beta)[ \t]*|pie(?:[ \t]+(?:showData(?:[ \t]+title.*)?|title.*))?[ \t]*)$");

    /// <summary>
    /// Whether a plain text is Markdown: it has a heading, a block of code, a table or a task, or more than one item or
    /// quoted line. Marks inside a line are not enough to change how a plain text is shown.
    /// </summary>
    public static bool IsMarkdown(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        string inspected = source.Length <= MaxInspectedCharacters ? source : source[..MaxInspectedCharacters];
        return IsDiagram(inspected) || new BlockReader(inspected).IsMarkdown();
    }

    /// <summary>Whether the whole text is a Mermaid diagram, without a fence around it.</summary>
    public static bool IsDiagram(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        foreach (ReadOnlySpan<char> line in source.AsSpan().EnumerateLines())
        {
            ReadOnlySpan<char> text = line.Trim().TrimStart('\uFEFF');
            if (!text.IsEmpty && !text.StartsWith("%%")) return DiagramDeclaration.IsMatch(text);
        }
        return false;
    }

    /// <summary>Whether a line begins or ends as one of source code does: a comment, a directive, a statement or a brace.</summary>
    public static bool IsCodeLine(ReadOnlySpan<char> line) => CodeSyntaxLine.IsMatch(line);

    /// <remarks>The time is in proportion to the length of the line, so it needs no limit, which a busy computer would reach.</remarks>
    private static Regex Pattern(string pattern) => new(pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private sealed partial class BlockReader
    {
        internal bool IsMarkdown()
        {
            // The comments, bullets and '>' of a source file are no headings, lists and quotations.
            bool isCode = IsCode();
            bool hasHeadings = !isCode && _lines.Count(static line => !line.IsEmpty) >= 2;
            int items = 0, quotes = 0;
            for (int at = 0; at < _lines.Length; at++)
            {
                if (_lines[at].IsEmpty) continue;
                if (hasHeadings && HeadingAt(at, 0) > 0) return true;
                if (FenceAt(at, 0) is { } fence && CodeEnd(at + 1, _lines.Length, fence) < _lines.Length) return true;
                if (ColumnsAt(at, _lines.Length) is not null) return true;
                if (isCode) continue;
                ReadOnlySpan<char> text = ShownOf(_lines[at]);
                if (MarkerAt(at) is { IsEmpty: false } && ++items >= 2) return true;
                if (text.StartsWith("> ") && ++quotes >= 2) return true;
                if (text.TrimStart("-+*").TrimStart() is ['[', ' ' or 'x' or 'X', ']', ' ' or '\t', ..]) return true;
            }
            return false;
        }

        /// <summary>Whether the lines outside the blocks of code are code themselves. One that ends as a statement does is not enough.</summary>
        private bool IsCode()
        {
            int lines = 0, statements = 0;
            for (int at = 0; at < _lines.Length; at++)
            {
                if (_lines[at].IsEmpty) continue;
                if (FenceAt(at, 0) is { } fence) { at = CodeEnd(at + 1, _lines.Length, fence); continue; }
                ReadOnlySpan<char> line = ShownOf(_lines[at]);
                if (CodeMark.IsMatch(line)) return true;
                lines++;
                if (MarkerAt(at) is null && CodeStatement.IsMatch(line)) statements++;
            }
            return statements > 0 && statements * 4 >= lines;
        }
    }
}
