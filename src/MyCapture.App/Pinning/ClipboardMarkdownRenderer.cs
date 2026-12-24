using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Pin;
using MyCapture.Core.Primitives;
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
    private const int MinimumHeightDip = 80;
    private const int MaxDiagramWidth = 592;
    private const int MaxDiagramHeight = 700;

    private static readonly PinDocumentStyle Style = PinDocumentStyle.Markdown;
    internal static SolidColorBrush LinkForeground => PinDocumentStyle.Markdown.Link;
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

    /// <summary>Whether a plain text is a Markdown document, and not a script or an output that has comments, bullets and '>' too.</summary>
    internal static bool IsMarkdown(string sourceText) => PinMarkdownReader.IsDiagram(sourceText)
        || (PinMarkdownReader.IsMarkdown(sourceText) && !PlainTextFont.IsSource(sourceText));

    /// <summary>Returns exact diagram bodies, indexed in document order, without executing any content.</summary>
    internal static IReadOnlyList<MarkdownMermaidBlock> ExtractMermaidBlocks(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (IsOverLimit(source)) return [];
        if (PinMarkdownReader.IsDiagram(source)) return [new MarkdownMermaidBlock(0, source)];
        return [.. Diagrams(PinMarkdownReader.Read(source)).Select(static (diagram, index) => new MarkdownMermaidBlock(index, diagram.Text))];
    }

    private static IEnumerable<PinMarkdownCode> Diagrams(IEnumerable<PinMarkdownBlock> blocks) => blocks.SelectMany(static block => block switch
    {
        PinMarkdownCode code when IsDiagram(code) => [code],
        PinMarkdownQuote quote => Diagrams(quote.Blocks),
        PinMarkdownList list => list.Items.SelectMany(static item => Diagrams(item.Blocks)),
        _ => [],
    });

    private static bool IsDiagram(PinMarkdownCode code) => code.Language == "mermaid";

    /// <remarks>Call on an STA thread. The returned bitmap can be used across threads.</remarks>
    internal static BitmapSource Render(string sourceText) => Render(sourceText, 1);

    internal static BitmapSource Render(string sourceText, double scale) => Render(sourceText, scale, null);

    /// <param name="pageWidth">The width of the page, or null for the one that fits the text.</param>
    internal static BitmapSource Render(string sourceText, double scale,
        IReadOnlyDictionary<int, MermaidRenderResult>? results, double? pageWidth = null)
    {
        ArgumentNullException.ThrowIfNull(sourceText);
        ClipboardTextRenderer.ValidateScale(scale);
        string shown = HangulText.Compose(Limit(sourceText, MaxPreviewCharacters));
        bool formattingLimit = IsOverLimit(sourceText);
        FlowDocument document = CreateDocument(shown, results);
        if (formattingLimit)
        {
            // The extractor deliberately avoids unbounded browser work. Match that decision
            // here instead of showing a diagram placeholder which can never complete.
            document.Blocks.Clear();
            document.Blocks.Add(Style.CodeBlock(shown));
        }
        // A diagram takes the place of the note that says it is being drawn, in a picture of the same width.
        double width = results is { Count: > 0 } || (!formattingLimit && HasDiagram(shown)) ? PinDocumentLayout.MaxPageWidth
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
        if (IsOverLimit(sourceText) || HasDiagram(shown)) return null;
        return PinDocumentLayout.WidthFor(frame, width =>
        {
            FlowDocument document = CreateDocument(shown);
            PinDocumentLayout.Fit(document, width);
            return PinDocumentPicture.Height(document, width, MinimumHeightDip);
        });
    }

    private static bool HasDiagram(string source) => ExtractMermaidBlocks(source).Count > 0;

    private static bool IsOverLimit(string source)
    {
        if (source.Length > MaxDocumentCharacters) return true;
        int lines = source.EndsWith('\n') || source.EndsWith('\r') ? 0 : 1;
        foreach (char character in source.Replace("\r\n", "\n", StringComparison.Ordinal))
            if (character is '\n' or '\r' && ++lines > MaxDocumentLines) return true;
        return lines > MaxDocumentLines;
    }

    /// <summary>Creates a fresh selectable document; fenced Paragraph.Tag holds the exact code body.</summary>
    /// <remarks>Call on the owning UI/STA thread. The caller retains the unmodified original text.</remarks>
    internal static FlowDocument CreateDocument(string sourceText,
        IReadOnlyDictionary<int, MermaidRenderResult>? results = null)
    {
        sourceText = HangulText.Compose(sourceText);
        FlowDocument document = Style.CreateDocument();
        // Limit formatting complexity, never the reading/searchable payload. A single run
        // is also the safe fallback for unusually large or highly fragmented documents.
        if (IsOverLimit(sourceText))
        {
            document.Blocks.Add(new Paragraph(new Run(sourceText)));
            return document;
        }
        var builder = new Builder(results);
        document.Blocks.AddRange(PinMarkdownReader.IsDiagram(sourceText)
            ? builder.Diagram(sourceText) : builder.Blocks(PinMarkdownReader.Read(sourceText)));
        if (document.Blocks.Count == 0) document.Blocks.Add(new Paragraph());
        PinDocumentStyle.Begin(document.Blocks);
        return document;
    }

    /// <summary>Makes the document elements of the blocks that <see cref="PinMarkdownReader"/> read.</summary>
    private sealed class Builder(IReadOnlyDictionary<int, MermaidRenderResult>? results)
    {
        private int _diagrams;

        /// <param name="depth">The number of lists the blocks are in.</param>
        internal List<Block> Blocks(IReadOnlyList<PinMarkdownBlock> source, int depth = 0)
        {
            var blocks = new List<Block>();
            foreach (PinMarkdownBlock block in source)
            {
                switch (block)
                {
                    case PinMarkdownText text: blocks.Add(Text(text.Heading > 0 ? Style.Heading(text.Heading) : Style.Paragraph(), text.Runs)); break;
                    case PinMarkdownCode code when IsDiagram(code): blocks.AddRange(Diagram(code.Text)); break;
                    case PinMarkdownCode code: blocks.Add(Style.CodeBlock(code.Text)); break;
                    case PinMarkdownRule: blocks.Add(Style.Rule(PinRichBlockKind.Rule)); break;
                    case PinMarkdownQuote quote: blocks.Add(Quote(quote)); break;
                    case PinMarkdownList list: AddList(blocks, list, depth + 1); break;
                    case PinMarkdownTable table: blocks.Add(Table(table)); break;
                }
            }
            return blocks;
        }

        private Section Quote(PinMarkdownQuote source)
        {
            List<Block> blocks = Blocks(source.Blocks);
            if (blocks.Count == 0) blocks.Add(Style.Paragraph());
            Section quote = Style.Quote(blocks);
            quote.Foreground = Style.Faint;
            return quote;
        }

        private void AddList(List<Block> blocks, PinMarkdownList source, int depth)
        {
            List? list = null;
            int? next = null;
            foreach (PinMarkdownItem item in source.Items)
            {
                // The lists of WPF have no number 0.
                bool hasBullet = item.Number is null && item.IsChecked is null;
                TextMarkerStyle marker = item.Number > 0 ? TextMarkerStyle.Decimal : hasBullet ? PinDocumentStyle.BulletOf(depth) : TextMarkerStyle.None;
                if (list is null || list.MarkerStyle != marker || item.Number != next)
                {
                    // The parts of one list keep together.
                    if (list is not null) list.Margin = new Thickness(0);
                    list = Style.List(marker, Math.Max(1, item.Number ?? 1), depth > 1);
                    blocks.Add(list);
                }
                next = item.Number + 1;
                List<Block> shown = Blocks(item.Blocks, depth);
                bool hasSign = marker == TextMarkerStyle.None || item.IsChecked is not null;
                if (item.Blocks is not [PinMarkdownText, ..] && (hasSign || shown.Count == 0)) shown.Insert(0, Style.Paragraph());
                if (item.IsChecked is { } isChecked) Style.AddCheckBox((Paragraph)shown[0], isChecked, hangs: item.Number is null);
                if (item.Number == 0) Style.AddZero((Paragraph)shown[0]);
                if (hasBullet && marker == TextMarkerStyle.None) Style.AddRing((Paragraph)shown[0]);
                var shownItem = new ListItem();
                shownItem.Blocks.AddRange(shown);
                list.ListItems.Add(shownItem);
            }
        }

        private static Table Table(PinMarkdownTable source)
        {
            Table table = Style.Table(source.Columns.Count);
            TextAlignment[] alignments = [.. source.Columns.Select((alignment, column) => alignment switch
            {
                PinRichAlignment.Center => TextAlignment.Center,
                PinRichAlignment.Right => TextAlignment.Right,
                PinRichAlignment.Left => TextAlignment.Left,
                _ => NumberColumns.IsNumeric(source.Rows.Skip(1).Select(row => string.Concat(row[column].Select(static run => run.Text))), headingFirst: false)
                    ? TextAlignment.Right : TextAlignment.Left,
            })];
            for (int index = 0; index < source.Rows.Count; index++)
            {
                var row = new TableRow();
                for (int column = 0; column < alignments.Length; column++)
                    row.Cells.Add(Style.Cell(Text(Style.Paragraph(), source.Rows[index][column]), header: index == 0, alignments[column], firstColumn: column == 0, firstRow: index == 0));
                table.RowGroups[0].Rows.Add(row);
            }
            return table;
        }

        private static Paragraph Text(Paragraph paragraph, IReadOnlyList<PinMarkdownRun> runs)
        {
            foreach (PinMarkdownRun run in runs)
            {
                string[] lines = run.Text.Split('\n');
                for (int index = 0; index < lines.Length; index++)
                {
                    if (index > 0) paragraph.Inlines.Add(new LineBreak());
                    if (lines[index].Length > 0) paragraph.Inlines.Add(Format(new Run(lines[index]), run));
                }
            }
            return paragraph;
        }

        private static Inline Format(Run text, PinMarkdownRun source)
        {
            // Display destinations but never construct navigation-capable Hyperlink or Image objects.
            if (source.IsLink) (text.Foreground, text.TextDecorations) = (Style.Link, TextDecorations.Underline);
            Inline shown = text;
            if (source.Style.HasFlag(PinRichTextStyle.Monospace)) shown = new Span(shown) { FontFamily = PinDocumentStyle.CodeFont, Background = Style.Shade };
            if (source.Style.HasFlag(PinRichTextStyle.Strikethrough)) shown = new Span(shown) { TextDecorations = TextDecorations.Strikethrough };
            if (source.Style.HasFlag(PinRichTextStyle.Italic)) shown = new Italic(shown);
            return source.Style.HasFlag(PinRichTextStyle.Bold) ? new Bold(shown) : shown;
        }

        internal IEnumerable<Block> Diagram(string source)
        {
            var diagram = new MarkdownMermaidBlock(_diagrams++, source);
            if (results is null || !results.TryGetValue(diagram.Index, out MermaidRenderResult? result))
            {
                return [new Paragraph(new Run(UiText.Get("Pin_MarkdownDrawing")))
                {
                    Tag = diagram,
                    Foreground = Style.Faint,
                    Background = Style.Shade,
                    Padding = new Thickness(12),
                    Margin = new Thickness(0, 5, 0, 12),
                }];
            }
            if (result.Image is { Width: > 0, Height: > 0 } bitmap)
            {
                // As wide as the page, the list or the quotation around it allows.
                var image = new Image
                {
                    Source = bitmap,
                    MaxWidth = Math.Min(bitmap.Width, MaxDiagramWidth),
                    MaxHeight = Math.Min(bitmap.Height, MaxDiagramHeight),
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    IsHitTestVisible = false,
                    Focusable = false,
                };
                return [new BlockUIContainer(image) { Tag = diagram, Margin = new Thickness(0, 5, 0, 12) }];
            }
            return
            [
                Style.CodeBlock(source),
                new Paragraph(new Run(UiText.Get("Pin_MarkdownDiagramFallback")))
                {
                    Foreground = Style.Faint,
                    FontSize = TypeScale.Content.MarkdownFallback,
                    Margin = new Thickness(0, 0, 0, 12),
                },
            ];
        }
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
            case Paragraph { Tag: PinRichBlockKind.Rule }:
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
        // The list of a web page draws its rings.
        if (inline is Run { Text: "○\t" }) return;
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

    private static string Limit(string value, int maximum)
    {
        if (value.Length <= maximum) return value;
        if (char.IsHighSurrogate(value[maximum - 1])) maximum--;
        return value[..maximum];
    }
}
