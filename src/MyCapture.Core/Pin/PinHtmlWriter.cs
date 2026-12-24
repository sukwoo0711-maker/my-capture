using System.Globalization;
using System.Text;

namespace MyCapture.Core.Pin;

/// <summary>
/// Writes a rich pin as clipboard HTML, so what a pin shows can be pasted with its looks and
/// pinned again as the same pin. Only the model is written; the markup it came from is not kept.
/// </summary>
public static class PinHtmlWriter
{
    private const string Fixed = "font-family:Consolas,monospace";

    /// <summary>The value of the clipboard's "HTML Format".</summary>
    public static string WriteClipboard(PinRichDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        const string header = "Version:0.9\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n";
        const string before = "<html>\r\n<body>\r\n<!--StartFragment-->", after = "<!--EndFragment-->\r\n</body>\r\n</html>";
        string fragment = Write(document);
        // The offsets count bytes of UTF-8, not characters.
        int start = string.Format(CultureInfo.InvariantCulture, header, 0, 0, 0, 0).Length;
        int startFragment = start + before.Length, endFragment = startFragment + Encoding.UTF8.GetByteCount(fragment);
        return string.Format(CultureInfo.InvariantCulture, header, start, endFragment + after.Length, startFragment, endFragment) + before + fragment + after;
    }

    internal static string Write(PinRichDocument document)
    {
        var writer = new Writer(document);
        foreach (PinRichBlock block in document.Blocks) writer.Add(block);
        return writer.Finish();
    }

    private sealed class Writer
    {
        private readonly StringBuilder _html = new();
        private readonly Stack<(PinRichMarker Marker, int Next)> _lists = new();
        private int _quote;
        // A space after another one, or at the start of a line, would not show.
        private bool _afterSpace;

        internal Writer(PinRichDocument document)
        {
            var style = new StringBuilder();
            // The pin's own font and paper are not the text's: without them it takes those of where it is pasted.
            if (document.FontFamily is { } family) Append(style, "font-family", "'" + family + "',sans-serif");
            Append(style, "font-size", Number(document.FontSizeDip) + "px");
            bool onPaper = document.Background == PinRichDocument.LightBackground;
            if (!onPaper || document.Foreground != PinRichDocument.LightForeground) Append(style, "color", document.Foreground);
            if (!onPaper) Append(style, "background-color", document.Background);
            _html.Append("<div ").Append(PinHtmlReader.PinAttribute).Append("=\"1\"");
            AppendStyle(style);
            _html.Append('>');
        }

        internal string Finish()
        {
            CloseLists(0);
            SetQuote(0);
            return _html.Append("</div>").ToString();
        }

        internal void Add(PinRichBlock block)
        {
            if (block.Quote != _quote)
            {
                CloseLists(0);
                SetQuote(block.Quote);
            }
            bool startsItem = OpenItem(block);
            _afterSpace = true;
            switch (block.Kind)
            {
                case PinRichBlockKind.Rule:
                    _html.Append("<hr>");
                    break;
                case PinRichBlockKind.Table:
                    AddTable(block.Table!);
                    break;
                case PinRichBlockKind.Code:
                    var code = new StringBuilder(Fixed);
                    Append(code, "background-color", block.Background);
                    _html.Append("<pre");
                    AppendStyle(code);
                    _html.Append('>');
                    // The first line break after the tag belongs to the markup.
                    if (block.Runs is [{ Text: ['\n', ..] }, ..]) _html.Append('\n');
                    foreach (PinRichRun run in block.Runs) AddRun(run, preformatted: true);
                    _html.Append("</pre>");
                    break;
                default:
                    var style = new StringBuilder();
                    if (block.Alignment != PinRichAlignment.Left) Append(style, "text-align", Name(block.Alignment));
                    Append(style, "background-color", block.Background);
                    // An item's own line needs no paragraph, which would put space around it elsewhere.
                    string? tag = block.Kind == PinRichBlockKind.Heading ? "h" + block.Level.ToString(CultureInfo.InvariantCulture)
                        : startsItem && style.Length == 0 ? null : "p";
                    if (tag is not null)
                    {
                        _html.Append('<').Append(tag);
                        AppendStyle(style);
                        _html.Append('>');
                    }
                    if (block.Marker is PinRichMarker.Checked or PinRichMarker.Unchecked) _html.Append(block.Marker == PinRichMarker.Checked ? PinRichText.CheckedBox : PinRichText.UncheckedBox);
                    foreach (PinRichRun run in block.Runs) AddRun(run, preformatted: false);
                    if (tag is not null) _html.Append("</").Append(tag).Append('>');
                    break;
            }
        }

        private void SetQuote(int depth)
        {
            for (; _quote > depth; _quote--) _html.Append("</blockquote>");
            for (; _quote < depth; _quote++) _html.Append("<blockquote>");
        }

        private void CloseLists(int depth)
        {
            while (_lists.Count > depth) _html.Append(IsOrdered(_lists.Pop().Marker) ? "</li></ol>" : "</li></ul>");
        }

        /// <summary>Moves to the block's list depth. Returns whether the block begins an item there.</summary>
        private bool OpenItem(PinRichBlock block)
        {
            CloseLists(block.Indent);
            if (block.Indent == 0) return false;
            // Levels without an item of their own still count.
            while (_lists.Count < block.Indent - 1) OpenList(PinRichMarker.None, 0);
            if (block.Marker == PinRichMarker.None)
            {
                if (_lists.Count == block.Indent) return false;
                OpenList(PinRichMarker.None, 0);
                return true;
            }
            PinRichMarker kind = ListKind(block.Marker);
            if (_lists.Count == block.Indent && _lists.Peek().Marker != kind) CloseLists(block.Indent - 1);
            if (_lists.Count < block.Indent) { OpenList(kind, block.Number, block); return true; }
            (_, int next) = _lists.Pop();
            _html.Append("</li><li");
            if (IsOrdered(kind) && block.Number != next) _html.Append(" value=\"").Append(Number(block.Number)).Append('"');
            AppendItemStyle(block);
            _html.Append('>');
            _lists.Push((kind, block.Number + 1));
            return true;
        }

        private void OpenList(PinRichMarker kind, int number, PinRichBlock? block = null)
        {
            if (IsOrdered(kind))
            {
                _html.Append("<ol");
                if (kind != PinRichMarker.Number)
                    _html.Append(" type=\"").Append(kind switch { PinRichMarker.LowerLetter => 'a', PinRichMarker.UpperLetter => 'A', PinRichMarker.LowerRoman => 'i', _ => 'I' }).Append('"');
                if (number != 1) _html.Append(" start=\"").Append(Number(number)).Append('"');
                _html.Append("><li");
            }
            else _html.Append("<ul><li");
            if (block is null) _html.Append(" style=\"list-style-type:none\""); else AppendItemStyle(block);
            _html.Append('>');
            _lists.Push((kind, number + 1));
        }

        private void AppendItemStyle(PinRichBlock block)
        {
            if (block.Marker is PinRichMarker.Checked or PinRichMarker.Unchecked) _html.Append(" style=\"list-style-type:none\"");
            else if (block.Marker == PinRichMarker.Label)
                _html.Append(" style=\"list-style-type:'").Append(Encode(block.Label!.Replace("'", string.Empty, StringComparison.Ordinal))).Append(" '\"");
        }

        private void AddTable(PinRichTable table)
        {
            _html.Append("<table style=\"border-collapse:collapse\">");
            foreach (PinRichRow row in table.Rows)
            {
                _html.Append("<tr>");
                foreach (PinRichCell cell in row.Cells)
                {
                    string tag = cell.IsHeader ? "th" : "td";
                    _html.Append('<').Append(tag);
                    if (cell.ColumnSpan is { } columns) _html.Append(" colspan=\"").Append(Number(columns)).Append('"');
                    if (cell.RowSpan is { } rows) _html.Append(" rowspan=\"").Append(Number(rows)).Append('"');
                    var style = new StringBuilder("border:1px solid #D3D3D3;padding:6px 9px");
                    Append(style, "text-align", cell.Alignment is { } alignment ? Name(alignment) : cell.IsHeader ? "start" : null);
                    Append(style, "background-color", cell.Background);
                    AppendStyle(style);
                    _html.Append('>');
                    _afterSpace = true;
                    foreach (PinRichRun run in cell.Runs) AddRun(run, preformatted: false);
                    _html.Append("</").Append(tag).Append('>');
                }
                _html.Append("</tr>");
            }
            _html.Append("</table>");
        }

        private void AddRun(PinRichRun run, bool preformatted)
        {
            var style = new StringBuilder();
            bool monospace = run.Style.HasFlag(PinRichTextStyle.Monospace);
            if (monospace) Append(style, "font-family", "Consolas,monospace");
            if (run.Size is { } size) Append(style, "font-size", Number(size) + "em");
            Append(style, "color", run.Color);
            Append(style, "background-color", run.Background);
            if (run.Link is not null && !run.Style.HasFlag(PinRichTextStyle.Underline)) Append(style, "text-decoration", "none");
            string? tag = run.Link is not null ? "a" : monospace && run.Background is not null ? "code" : style.Length > 0 || run.IsMarker ? "span" : null;
            if (tag is not null)
            {
                _html.Append('<').Append(tag);
                if (run.Link is not null) _html.Append(" href=\"").Append(Encode(run.Link)).Append('"');
                if (run.IsMarker) _html.Append(' ').Append(PinHtmlReader.MarkerAttribute).Append("=\"1\"");
                AppendStyle(style);
                _html.Append('>');
            }
            ReadOnlySpan<(PinRichTextStyle Style, string Tag)> tags =
            [
                (PinRichTextStyle.Bold, "b"), (PinRichTextStyle.Italic, "i"),
                (run.Link is null ? PinRichTextStyle.Underline : PinRichTextStyle.None, "u"), (PinRichTextStyle.Strikethrough, "s"),
                (PinRichTextStyle.Superscript, "sup"), (PinRichTextStyle.Subscript, "sub"),
            ];
            foreach ((PinRichTextStyle look, string name) in tags)
                if (look != PinRichTextStyle.None && run.Style.HasFlag(look)) _html.Append('<').Append(name).Append('>');
            if (preformatted) _html.Append(Encode(run.Text)); else AddText(run.Text);
            for (int index = tags.Length - 1; index >= 0; index--)
                if (tags[index].Style != PinRichTextStyle.None && run.Style.HasFlag(tags[index].Style)) _html.Append("</").Append(tags[index].Tag).Append('>');
            if (tag is not null) _html.Append("</").Append(tag).Append('>');
        }

        /// <summary>Writes text whose spaces must survive a reader that collapses them.</summary>
        private void AddText(string text)
        {
            for (int index = 0; index < text.Length; index++)
            {
                char c = text[index];
                if (c == '\n') _html.Append("<br>");
                else if (c == '\t') _html.Append("<span style=\"white-space:pre\">\t</span>");
                else if (c == ' ') _html.Append(_afterSpace || index + 1 < text.Length && text[index + 1] == '\n' ? "&nbsp;" : " ");
                else if (c is '<' or '>' or '&' or '"') _html.Append(Encode(c.ToString()));
                else _html.Append(c);
                _afterSpace = c is ' ' or '\n';
            }
        }

        private void AppendStyle(StringBuilder style)
        {
            if (style.Length > 0) _html.Append(" style=\"").Append(style).Append('"');
        }

        private static void Append(StringBuilder style, string property, string? value)
        {
            if (value is null) return;
            if (style.Length > 0) style.Append(';');
            style.Append(property).Append(':').Append(value);
        }

        private static bool IsOrdered(PinRichMarker marker) => marker is >= PinRichMarker.Number and <= PinRichMarker.UpperRoman;

        private static PinRichMarker ListKind(PinRichMarker marker) => IsOrdered(marker) ? marker : PinRichMarker.Bullet;

        private static string Name(PinRichAlignment alignment) => alignment switch
        {
            PinRichAlignment.Center => "center",
            PinRichAlignment.Right => "right",
            _ => "left",
        };

        private static string Number(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

        private static string Encode(string text) => text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal);
    }
}
