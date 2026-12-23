using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MyCapture.App.Pinning;

/// <summary>Renders a bounded Markdown subset using inert, local WPF document elements.</summary>
internal static class ClipboardMarkdownRenderer
{
    private const int MaxDocumentCharacters = 262_144;
    private const int MaxDocumentLines = 8_192;
    private const int MaxPreviewCharacters = 16_384;
    private const int MaxColumns = 24;
    private const int MinimumHeightDip = 80;

    private static readonly PinDocumentStyle Style = PinDocumentStyle.Markdown;
    internal static SolidColorBrush LinkForeground => PinDocumentStyle.Markdown.Link;
    private static readonly Regex Heading = Pattern(@"^ {0,3}(#{1,6})\s+(\S.*)$");
    private static readonly Regex ClosingHeading = Pattern(@"\s+#+\s*$");
    private static readonly Regex ListItemPattern = Pattern(@"^(?<indent>[ \t]{0,64})(?:(?<bullet>[-+*])|(?<number>\d{1,6})[.)])[ \t]+(?<body>.+)$");
    private static readonly Regex TaskItem = Pattern(@"^\[(?<done>[ xX])\]\s+(?<body>.*)$");
    private static readonly Regex SeparatorCell = Pattern(@"^:?-{3,}:?$");
    private static readonly Regex CodeStatement = Pattern(@"^\s*(?:(?:import|using|namespace|class|def|function|const|let|var)\s+|[\w.$]+\([^\r\n]*\)\s*;?\s*$|#!)");
    // Comment markers, block-comment lines, preprocessor lines and lines that end like a statement or block.
    internal static readonly Regex CodeSyntaxLine = Pattern(@"^\s*(?:/{2,3}|/\*|\*/|\*[ \t]+@\w|\*[ \t]*$|#(?:include|define|if|ifdef|pragma|region)\b|@\w+(?:\(.*\))?\s*$|\}[;,)]*\s*$)|;\s*$|\{\s*$");
    private static readonly Regex InlinePattern = Pattern(
        @"(?<escape>\\[\x21-\x2f\x3a-\x40\x5b-\x60\x7b-\x7e])|(?<code>`[^`\r\n]+`)|(?<strong>\*\*(?:\\[^\r\n]|[^*\\\r\n])+\*\*|__(?:\\[^\r\n]|[^_\\\r\n])+__)|(?<strike>~~(?:\\[^\r\n]|[^~\\\r\n])+~~)|(?<emphasis>\*(?:\\[^\r\n]|[^*\\\r\n])+\*|_(?:\\[^\r\n]|[^_\\\r\n])+_)|(?<link>!?\[(?<label>(?:\\[^\r\n]|[^\]\\\r\n])+)\]\((?<destination>(?:\\[^\r\n]|[^\s)\\\r\n])+)\))");
    private static readonly Regex MermaidDeclaration = Pattern(
        @"^(?:(?:flowchart|graph)[ \t]+(?:TB|TD|BT|RL|LR)(?:[ \t]*;.*)?[ \t]*|(?:sequenceDiagram|classDiagram|stateDiagram(?:-v2)?|erDiagram|gantt|mindmap|timeline|journey|gitGraph|quadrantChart|requirementDiagram|C4Context|C4Container|C4Component|C4Dynamic|C4Deployment|block-beta|packet-beta|architecture-beta|sankey-beta|xychart-beta)[ \t]*|pie(?:[ \t]+(?:showData(?:[ \t]+title.*)?|title.*))?[ \t]*)$");
    private static readonly Regex HtmlToken = new(
        "<!--[\\s\\S]*?-->|<(?:(?:\"[^\"]*\")|(?:'[^']*')|[^'\">])*>",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(100));
    private static readonly Regex HtmlContainer = new("^<\\s*(pre|code|div)\\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(100));
    private static readonly Regex HtmlAttribute = new(
        "([a-zA-Z][a-zA-Z0-9:-]*)\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)'|([^\\s>]+))",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(100));

    /// <summary>
    /// Recognizes an explicitly identified Markdown code container. Ordinary editor HTML
    /// and other code languages retain their source colors, even when they contain # comments.
    /// </summary>
    internal static bool IsExplicitMarkdownHtml(string? html)
    {
        if (string.IsNullOrEmpty(html) || html.Length > MaxDocumentCharacters) return false;
        bool markdown = false;
        try
        {
            foreach (Match token in HtmlToken.Matches(html))
            {
                Match container = HtmlContainer.Match(token.Value);
                if (!container.Success) continue;
                foreach (Match attribute in HtmlAttribute.Matches(token.Value[container.Length..]))
                {
                    string name = attribute.Groups[1].Value.ToLowerInvariant();
                    string value = WebUtility.HtmlDecode(attribute.Groups[2].Success ? attribute.Groups[2].Value
                        : attribute.Groups[3].Success ? attribute.Groups[3].Value : attribute.Groups[4].Value);
                    IEnumerable<string> languages = name switch
                    {
                        "data-language" or "data-lang" => [value],
                        "lang" when !container.Groups[1].Value.Equals("div", StringComparison.OrdinalIgnoreCase) => [value],
                        "class" => value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                            .Select(ClassLanguage).Where(static language => language is not null).Select(static language => language!),
                        _ => [],
                    };
                    foreach (string language in languages)
                    {
                        if (IsMarkdownLanguage(language)) markdown = true;
                        // A fragment containing mixed/other language containers is ambiguous.
                        else return false;
                    }
                }
            }
            return markdown;
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// A language name that selects the document renderer: an HTML container's language or the
    /// editor language a copy carries, such as VS Code's <c>markdown</c> or a Mermaid file's <c>mermaid</c>.
    /// </summary>
    internal static bool IsMarkdownLanguage(string? language) =>
        language is not null
        && (language.Equals("markdown", StringComparison.OrdinalIgnoreCase)
            || language.Equals("md", StringComparison.OrdinalIgnoreCase)
            || language.Equals("mermaid", StringComparison.OrdinalIgnoreCase));

    private static string? ClassLanguage(string value)
    {
        foreach (string prefix in new[] { "language-", "lang-", "highlight-source-" })
            if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return value[prefix.Length..];
        return null;
    }

    internal static bool IsMarkdown(string sourceText)
    {
        ArgumentNullException.ThrowIfNull(sourceText);
        string inspected = Limit(sourceText, MaxPreviewCharacters);
        List<SourceLine> lines = ReadLines(inspected);
        if (IsPureMermaid(lines)) return true;
        // Code outside fenced blocks is a source file, not a document: its comment markers, bullets and
        // `>` operators must not read as lists, quotes or headings. Code inside a fence is just a block.
        bool sourceCode = HasCodeOutsideFences(lines);
        bool hasHeadingContext = lines.Count(line => !string.IsNullOrWhiteSpace(line.Text)) >= 2 && !sourceCode;
        int listItems = 0;
        int quoteLines = 0;
        for (int index = 0; index < lines.Count; index++)
        {
            string line = lines[index].Text;
            if (hasHeadingContext && Heading.IsMatch(line)) return true;
            if (TryFence(line, out char marker, out int length))
            {
                if (lines.Skip(index + 1).Any(next => IsClosingFence(next.Text, marker, length))) return true;
            }
            if (index + 1 < lines.Count && TryTableHeader(line, lines[index + 1].Text, out _)) return true;
            if (sourceCode) continue;
            if (ListItemPattern.IsMatch(line) && ++listItems >= 2) return true;
            if (line.TrimStart().StartsWith("> ", StringComparison.Ordinal) && ++quoteLines >= 2) return true;
            if (TaskItem.IsMatch(line.TrimStart().TrimStart('-', '+', '*').TrimStart())) return true;
            // Inline punctuation alone is not enough evidence to change a plain-text pin.
            // An explicit Markdown clipboard language signal is handled separately.
        }
        return false;
    }

    private static bool HasCodeOutsideFences(List<SourceLine> lines)
    {
        char marker = '\0';
        int fenceLength = 0;
        foreach (SourceLine line in lines)
        {
            if (marker != '\0')
            {
                if (IsClosingFence(line.Text, marker, fenceLength)) marker = '\0';
                continue;
            }
            if (TryFence(line.Text, out marker, out fenceLength)) continue;
            marker = '\0';
            if (CodeStatement.IsMatch(line.Text) || CodeSyntaxLine.IsMatch(line.Text)) return true;
        }
        return false;
    }

    /// <summary>Returns exact diagram bodies, indexed in document order, without executing any content.</summary>
    internal static IReadOnlyList<MarkdownMermaidBlock> ExtractMermaidBlocks(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Length > MaxDocumentCharacters) return [];
        List<SourceLine> lines = ReadLines(source, MaxDocumentLines + 1);
        if (lines.Count > MaxDocumentLines) return [];
        if (IsPureMermaid(lines)) return [new MarkdownMermaidBlock(0, source)];
        var blocks = new List<MarkdownMermaidBlock>();
        for (int index = 0; index < lines.Count; index++)
        {
            if (!TryFence(lines[index].Text, out char marker, out int length)) continue;
            bool mermaid = IsMermaidFence(lines[index].Text, length);
            int start = lines[index].End;
            index++;
            while (index < lines.Count && !IsClosingFence(lines[index].Text, marker, length)) index++;
            int end = index < lines.Count ? lines[index].Start : lines[^1].End;
            if (mermaid) blocks.Add(new MarkdownMermaidBlock(blocks.Count, source[start..end]));
        }
        return blocks;
    }

    private static bool IsPureMermaid(List<SourceLine> lines)
    {
        string? first = lines.Select(line => line.Text.Trim().TrimStart('\uFEFF'))
            .FirstOrDefault(line => line.Length > 0 && !line.StartsWith("%%", StringComparison.Ordinal));
        return first is not null && MermaidDeclaration.IsMatch(first);
    }

    private static bool IsMermaidFence(string line, int markerLength) =>
        line.TrimStart()[markerLength..].Trim().Equals("mermaid", StringComparison.OrdinalIgnoreCase);

    /// <remarks>Call on an STA thread. The returned bitmap can be used across threads.</remarks>
    internal static BitmapSource Render(string sourceText) => Render(sourceText, 1);

    internal static BitmapSource Render(string sourceText, double scale) => Render(sourceText, scale, null);

    /// <param name="pageWidth">The width of the page, or null for the one that fits the text.</param>
    internal static BitmapSource Render(string sourceText, double scale,
        IReadOnlyDictionary<int, MermaidRenderResult>? results, double? pageWidth = null)
    {
        ArgumentNullException.ThrowIfNull(sourceText);
        ClipboardTextRenderer.ValidateScale(scale);
        FlowDocument document = CreateDocument(Limit(sourceText, MaxPreviewCharacters), results);
        bool formattingLimit = IsOverLimit(sourceText);
        if (formattingLimit)
        {
            // The extractor deliberately avoids unbounded browser work. Match that decision
            // here instead of showing a diagram placeholder which can never complete.
            document.Blocks.Clear();
            document.Blocks.Add(Style.CodeBlock(Limit(sourceText, MaxPreviewCharacters)));
        }
        // A diagram takes the place of the note that says it is being drawn, in a picture of the same width.
        double width = results is { Count: > 0 } || HasDiagram(document) ? PinDocumentLayout.MaxPageWidth
            : pageWidth ?? PinDocumentLayout.PageWidth(document);
        PinDocumentLayout.Fit(document, width);
        return PinDocumentPicture.Render(document, Style, width, MinimumHeightDip, sourceText.Length > MaxPreviewCharacters || formattingLimit, scale);
    }

    /// <summary>
    /// The page width for a text that takes the place of another one in <paramref name="frame"/>; null for a text whose page
    /// has a width of its own.
    /// </summary>
    /// <remarks>Call on an STA thread.</remarks>
    internal static double? PageWidthFor(string sourceText, Size frame)
    {
        ArgumentNullException.ThrowIfNull(sourceText);
        string shown = Limit(sourceText, MaxPreviewCharacters);
        if (IsOverLimit(sourceText) || HasDiagram(CreateDocument(shown))) return null;
        return PinDocumentLayout.WidthFor(frame, width =>
        {
            FlowDocument document = CreateDocument(shown);
            PinDocumentLayout.Fit(document, width);
            return PinDocumentPicture.Height(document, width, MinimumHeightDip);
        });
    }

    private static bool HasDiagram(FlowDocument document) => document.Blocks.Any(static block => block.Tag is MarkdownMermaidBlock);

    private static bool IsOverLimit(string sourceText) => sourceText.Length > MaxDocumentCharacters
        || ReadLines(sourceText, MaxDocumentLines + 1).Count > MaxDocumentLines;

    /// <summary>Creates a fresh selectable document; fenced Paragraph.Tag holds the exact code body.</summary>
    /// <remarks>Call on the owning UI/STA thread. The caller retains the unmodified original text.</remarks>
    internal static FlowDocument CreateDocument(string sourceText,
        IReadOnlyDictionary<int, MermaidRenderResult>? results = null)
    {
        ArgumentNullException.ThrowIfNull(sourceText);
        FlowDocument document = Style.CreateDocument();
        // Limit formatting complexity, never the reading/searchable payload. A single run
        // is also the safe fallback for unusually large or highly fragmented documents.
        if (sourceText.Length > MaxDocumentCharacters)
        {
            document.Blocks.Add(new Paragraph(new Run(sourceText)));
            return document;
        }
        string source = sourceText;
        List<SourceLine> lines = ReadLines(source, MaxDocumentLines + 1);
        if (lines.Count > MaxDocumentLines)
        {
            document.Blocks.Add(new Paragraph(new Run(sourceText)));
            return document;
        }
        if (IsPureMermaid(lines))
        {
            AddMermaidBlock(document.Blocks, new MarkdownMermaidBlock(0, source), results);
            return document;
        }
        int index = 0;
        int mermaidIndex = 0;
        while (index < lines.Count)
        {
            string line = lines[index].Text;
            if (string.IsNullOrWhiteSpace(line)) { index++; continue; }
            if (TryFence(line, out char fence, out int fenceLength))
            {
                bool mermaid = IsMermaidFence(line, fenceLength);
                int bodyStart = lines[index].End;
                index++;
                while (index < lines.Count && !IsClosingFence(lines[index].Text, fence, fenceLength)) index++;
                int bodyEnd = index < lines.Count ? lines[index].Start : lines[^1].End;
                string code = source[bodyStart..bodyEnd];
                if (mermaid) AddMermaidBlock(document.Blocks, new MarkdownMermaidBlock(mermaidIndex++, code), results);
                else document.Blocks.Add(Style.CodeBlock(code));
                if (index < lines.Count) index++;
                continue;
            }
            if (IsHorizontalRule(line))
            {
                document.Blocks.Add(Style.Rule(MarkdownBlockKind.HorizontalRule));
                index++;
                continue;
            }
            Match heading = Heading.Match(line);
            if (heading.Success)
            {
                Paragraph paragraph = Style.Heading(heading.Groups[1].Length);
                AddInlines(paragraph, ClosingHeading.Replace(heading.Groups[2].Value, string.Empty));
                document.Blocks.Add(paragraph);
                index++;
                continue;
            }
            if (index + 1 < lines.Count && TryTableHeader(line, lines[index + 1].Text, out string[]? headers))
            {
                string[] separators = SplitCells(lines[index + 1].Text);
                List<string[]> rows = [headers];
                index += 2;
                while (index < lines.Count && lines[index].Text.Contains('|') && !string.IsNullOrWhiteSpace(lines[index].Text))
                    rows.Add(TableRow(SplitCells(lines[index++].Text), headers.Length));
                document.Blocks.Add(MakeTable(rows, separators));
                continue;
            }
            Match item = ListItemPattern.Match(line);
            if (item.Success)
            {
                document.Blocks.Add(MakeList(lines, ref index, nested: false));
                continue;
            }
            if (line.TrimStart().StartsWith(">", StringComparison.Ordinal))
            {
                List<Block> quoted = [];
                while (index < lines.Count && lines[index].Text.TrimStart().StartsWith(">", StringComparison.Ordinal))
                    quoted.Add(MakeParagraph(lines[index++].Text.TrimStart()[1..].TrimStart()));
                Section quote = Style.Quote(quoted);
                quote.Foreground = Style.Faint;
                document.Blocks.Add(quote);
                continue;
            }
            document.Blocks.Add(MakeParagraph(line));
            index++;
        }
        if (document.Blocks.Count == 0) document.Blocks.Add(new Paragraph());
        PinDocumentStyle.Begin(document.Blocks);
        return document;
    }

    private static void AddMermaidBlock(BlockCollection blocks, MarkdownMermaidBlock block,
        IReadOnlyDictionary<int, MermaidRenderResult>? results)
    {
        if (results is null || !results.TryGetValue(block.Index, out MermaidRenderResult? result))
        {
            blocks.Add(new Paragraph(new Run(UiText.Get("Pin_MarkdownDrawing")))
            {
                Tag = block,
                Foreground = Style.Faint,
                Background = Style.Shade,
                Padding = new Thickness(12),
                Margin = new Thickness(0, 5, 0, 12),
            });
            return;
        }
        if (result.Image is { } bitmap && bitmap.Width > 0 && bitmap.Height > 0)
        {
            double fit = Math.Min(1, Math.Min(592 / bitmap.Width, 700 / bitmap.Height));
            var image = new Image
            {
                Source = bitmap,
                Width = bitmap.Width * fit,
                Height = bitmap.Height * fit,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Left,
                IsHitTestVisible = false,
                Focusable = false,
            };
            blocks.Add(new BlockUIContainer(image) { Tag = block, Margin = new Thickness(0, 5, 0, 12) });
            return;
        }
        blocks.Add(Style.CodeBlock(block.Source));
        blocks.Add(new Paragraph(new Run(UiText.Get("Pin_MarkdownDiagramFallback")))
        {
            Foreground = Style.Faint,
            FontSize = TypeScale.Content.MarkdownFallback,
            Margin = new Thickness(0, 0, 0, 12),
        });
    }

    private static System.Windows.Documents.List MakeList(List<SourceLine> lines, ref int index, bool nested)
    {
        Match first = ListItemPattern.Match(lines[index].Text);
        bool ordered = first.Groups["number"].Success;
        bool tasks = TaskItem.IsMatch(first.Groups["body"].Value);
        int indent = ListIndent(first);
        System.Windows.Documents.List list = Style.List(tasks ? TextMarkerStyle.None : ordered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
            ordered ? Math.Max(1, int.Parse(first.Groups["number"].Value, CultureInfo.InvariantCulture)) : 1, nested);
        while (index < lines.Count)
        {
            Match match = ListItemPattern.Match(lines[index].Text);
            if (!match.Success || IsHorizontalRule(lines[index].Text) || ListIndent(match) < indent) break;
            if (ListIndent(match) > indent)
            {
                if (list.ListItems.LastListItem is null) break;
                list.ListItems.LastListItem.Blocks.Add(MakeList(lines, ref index, nested: true));
                continue;
            }
            if (match.Groups["number"].Success != ordered || TaskItem.IsMatch(match.Groups["body"].Value) != tasks) break;
            string body = match.Groups["body"].Value;
            Match task = TaskItem.Match(body);
            Paragraph paragraph = MakeParagraph(task.Success ? task.Groups["body"].Value : body);
            if (task.Success) Style.AddCheckBox(paragraph, isChecked: task.Groups["done"].Value != " ");
            list.ListItems.Add(new ListItem(paragraph));
            index++;
        }
        return list;
    }

    private static int ListIndent(Match match) => match.Groups["indent"].Value.Sum(character => character == '\t' ? 4 : 1);

    private static bool IsHorizontalRule(string line)
    {
        string trimmed = line.Trim();
        if (trimmed.Length < 3 || trimmed[0] is not ('-' or '*' or '_')) return false;
        char marker = trimmed[0];
        return trimmed.Count(character => character == marker) >= 3
            && trimmed.All(character => character == marker || character is ' ' or '\t');
    }

    /// <summary>Produces safe fragment HTML from the same document; call on an STA thread.</summary>
    internal static string ToHtml(string sourceText)
    {
        var html = new StringBuilder("<div style=\"font-family:Segoe UI,sans-serif;font-size:15px;color:#202124;background-color:#ffffff\">");
        foreach (Block block in CreateDocument(sourceText).Blocks) AppendBlockHtml(html, block);
        return html.Append("</div>").ToString();
    }

    private static void AppendBlockHtml(StringBuilder html, Block block)
    {
        switch (block)
        {
            case Paragraph { Tag: MarkdownBlockKind.HorizontalRule }:
                html.Append("<hr>");
                break;
            case Paragraph { Tag: MarkdownMermaidBlock pending }:
                html.Append("<pre><code>").Append(WebUtility.HtmlEncode(pending.Source)).Append("</code></pre>");
                break;
            case Paragraph { Tag: string code }:
                html.Append("<pre style=\"font-family:Consolas,monospace;background-color:#f5f5f5;padding:12px;white-space:pre-wrap\"><code>");
                html.Append(WebUtility.HtmlEncode(code)).Append("</code></pre>");
                break;
            case Paragraph paragraph:
                string tag = paragraph.Tag is int level ? "h" + level.ToString(CultureInfo.InvariantCulture) : "p";
                html.Append('<').Append(tag).Append('>');
                foreach (Inline inline in paragraph.Inlines) AppendInlineHtml(html, inline);
                html.Append("</").Append(tag).Append('>');
                break;
            case System.Windows.Documents.List list:
                bool ordered = list.MarkerStyle == TextMarkerStyle.Decimal;
                html.Append(ordered ? "<ol start=\"" + list.StartIndex.ToString(CultureInfo.InvariantCulture) + "\">" : "<ul>");
                foreach (ListItem item in list.ListItems)
                {
                    html.Append("<li>");
                    foreach (Block child in item.Blocks) AppendBlockHtml(html, child);
                    html.Append("</li>");
                }
                html.Append(ordered ? "</ol>" : "</ul>");
                break;
            case Section section:
                html.Append("<blockquote style=\"border-left:3px solid #d3d3d3;padding-left:12px;color:#696969\">");
                foreach (Block child in section.Blocks) AppendBlockHtml(html, child);
                html.Append("</blockquote>");
                break;
            case Table table:
                html.Append("<table style=\"border-collapse:collapse\">");
                foreach (TableRowGroup group in table.RowGroups)
                foreach (TableRow row in group.Rows)
                {
                    html.Append("<tr>");
                    foreach (TableCell cell in row.Cells)
                    {
                        bool header = cell.FontWeight == FontWeights.SemiBold;
                        string cellTag = header ? "th" : "td";
                        html.Append('<').Append(cellTag).Append(" style=\"border:1px solid #d3d3d3;padding:6px 9px;text-align:left\">");
                        foreach (Block child in cell.Blocks) AppendBlockHtml(html, child);
                        html.Append("</").Append(cellTag).Append('>');
                    }
                    html.Append("</tr>");
                }
                html.Append("</table>");
                break;
        }
    }

    private static void AppendInlineHtml(StringBuilder html, Inline inline)
    {
        if (inline is Run run) { html.Append(WebUtility.HtmlEncode(run.Text)); return; }
        if (inline is LineBreak) { html.Append("<br>"); return; }
        if (inline is not Span span) return;
        string tag = span switch { Bold => "strong", Italic => "em", _ when span.TextDecorations == TextDecorations.Strikethrough => "del", _ => "span" };
        html.Append('<').Append(tag);
        if (span.FontFamily.Source == "Consolas") html.Append(" style=\"font-family:Consolas,monospace;background-color:#f5f5f5\"");
        html.Append('>');
        foreach (Inline child in span.Inlines) AppendInlineHtml(html, child);
        html.Append("</").Append(tag).Append('>');
    }

    private static Paragraph MakeParagraph(string text)
    {
        Paragraph paragraph = Style.Paragraph();
        AddInlines(paragraph, text);
        return paragraph;
    }

    private static void AddInlines(Paragraph paragraph, string text)
    {
        int offset = 0;
        foreach (Match match in InlinePattern.Matches(text))
        {
            if (match.Index > offset) paragraph.Inlines.Add(new Run(text[offset..match.Index]));
            if (match.Groups["escape"].Success) paragraph.Inlines.Add(new Run(match.Value[1..]));
            else if (match.Groups["code"].Success)
            {
                paragraph.Inlines.Add(new Span(new Run(match.Value[1..^1])) { FontFamily = PinDocumentStyle.CodeFont, Background = Style.Shade });
            }
            else if (match.Groups["strong"].Success) paragraph.Inlines.Add(new Bold(new Run(UnescapePunctuation(match.Value[2..^2]))));
            else if (match.Groups["strike"].Success) paragraph.Inlines.Add(new Span(new Run(UnescapePunctuation(match.Value[2..^2]))) { TextDecorations = TextDecorations.Strikethrough });
            else if (match.Groups["emphasis"].Success) paragraph.Inlines.Add(new Italic(new Run(UnescapePunctuation(match.Value[1..^1]))));
            else
            {
                // Display destinations but never construct navigation-capable Hyperlink or Image objects.
                string label = UnescapePunctuation(match.Groups["label"].Value);
                string destination = UnescapePunctuation(match.Groups["destination"].Value);
                paragraph.Inlines.Add(new Run(label + " (" + destination + ")") { Foreground = Style.Link, TextDecorations = TextDecorations.Underline });
            }
            offset = match.Index + match.Length;
        }
        if (offset < text.Length) paragraph.Inlines.Add(new Run(text[offset..]));
    }

    private static string UnescapePunctuation(string text)
    {
        var unescaped = new StringBuilder(text.Length);
        for (int index = 0; index < text.Length; index++)
        {
            if (text[index] == '\\' && index + 1 < text.Length
                && text[index + 1] is >= '!' and <= '/' or >= ':' and <= '@' or >= '[' and <= '`' or >= '{' and <= '~')
                index++;
            unescaped.Append(text[index]);
        }
        return unescaped.ToString();
    }

    /// <summary>The cells of a row for <paramref name="columns"/> columns; the last one takes what is left over.</summary>
    private static string[] TableRow(string[] values, int columns)
    {
        if (values.Length > columns) return [.. values[..(columns - 1)], string.Join(" | ", values[(columns - 1)..])];
        return [.. values, .. Enumerable.Repeat(string.Empty, columns - values.Length)];
    }

    private static Table MakeTable(List<string[]> rows, string[] separators)
    {
        Table table = Style.Table(separators.Length);
        TextAlignment[] alignments = separators.Select((separator, column) => (separator.StartsWith(':'), separator.EndsWith(':')) switch
        {
            (true, true) => TextAlignment.Center,
            (false, true) => TextAlignment.Right,
            (true, false) => TextAlignment.Left,
            _ => NumberColumns.IsNumeric(rows.Skip(1).Select(row => row[column]), headingFirst: false) ? TextAlignment.Right : TextAlignment.Left,
        }).ToArray();
        for (int index = 0; index < rows.Count; index++)
        {
            var row = new TableRow();
            for (int column = 0; column < separators.Length; column++)
                row.Cells.Add(Style.Cell(MakeParagraph(rows[index][column]), header: index == 0, alignments[column], firstColumn: column == 0, firstRow: index == 0));
            table.RowGroups[0].Rows.Add(row);
        }
        return table;
    }

    private static bool TryTableHeader(string header, string separator, out string[] headers)
    {
        headers = [];
        if (!header.Contains('|') || !separator.Contains('|')) return false;
        string[] cells = SplitCells(separator);
        if (cells.Length == 0 || cells.Length > MaxColumns || cells.Any(cell => !SeparatorCell.IsMatch(cell))) return false;
        headers = SplitCells(header);
        return headers.Length == cells.Length;
    }

    private static string[] SplitCells(string line)
    {
        string body = line.Trim();
        var cells = new List<string>();
        int start = 0;
        for (int index = 0; index < body.Length; index++)
        {
            if (body[index] == '\\' && index + 1 < body.Length) { index++; continue; }
            if (body[index] != '|') continue;
            if (index > 0) cells.Add(body[start..index].Trim());
            start = index + 1;
        }
        if (start < body.Length || !body.EndsWith('|')) cells.Add(body[start..].Trim());
        return cells.ToArray();
    }

    private static bool TryFence(string line, out char marker, out int length)
    {
        string trimmed = line.TrimStart();
        marker = trimmed.Length > 0 ? trimmed[0] : '\0';
        length = 0;
        if (line.Length - trimmed.Length > 3 || marker is not ('`' or '~')) return false;
        while (length < trimmed.Length && trimmed[length] == marker) length++;
        return length >= 3;
    }

    private static bool IsClosingFence(string line, char marker, int minimumLength) =>
        TryFence(line, out char actual, out int length) && actual == marker && length >= minimumLength
        && string.IsNullOrWhiteSpace(line.TrimStart()[length..]);

    private static List<SourceLine> ReadLines(string source, int maximum = int.MaxValue)
    {
        var result = new List<SourceLine>();
        int start = 0;
        for (int index = 0; index < source.Length; index++)
        {
            if (source[index] is not ('\r' or '\n')) continue;
            int end = index + 1;
            if (source[index] == '\r' && end < source.Length && source[end] == '\n') end++;
            result.Add(new SourceLine(source[start..index], start, end));
            if (result.Count == maximum) return result;
            index = end - 1;
            start = end;
        }
        if (start < source.Length || result.Count == 0) result.Add(new SourceLine(source[start..], start, source.Length));
        return result;
    }

    private static string Limit(string value, int maximum)
    {
        if (value.Length <= maximum) return value;
        if (char.IsHighSurrogate(value[maximum - 1])) maximum--;
        return value[..maximum];
    }

    private static Regex Pattern(string pattern) => new(pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(100));

    private enum MarkdownBlockKind { HorizontalRule }
    private readonly record struct SourceLine(string Text, int Start, int End);
}
