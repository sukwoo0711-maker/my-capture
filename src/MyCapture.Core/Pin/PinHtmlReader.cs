using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Text;
using MyCapture.Core.Themes;

namespace MyCapture.Core.Pin;

/// <summary>
/// Turns the HTML of a copy into a <see cref="PinRichDocument"/>. It reads what browsers, Office
/// and messengers write, keeps only structure and looks, and never loads, runs or resolves
/// anything the markup names. Markup it cannot follow gives no document, and the pin shows the
/// plain text of the same copy.
/// </summary>
public sealed partial class PinHtmlReader
{
    /// <summary>Marks the HTML a rich pin writes, so pinning a copied pin gives the same pin.</summary>
    internal const string PinAttribute = "data-mycapture-pin";

    /// <summary>Marks the text of a rich pin that is the marker of a list in a table cell.</summary>
    internal const string MarkerAttribute = "data-mycapture-marker";

    private const int MaxOpenElements = 512;
    private const int MaxSourceRuns = 32_768;
    /// <summary>The most columns a browser takes for one cell.</summary>
    private const int MaxSourceColumns = 1000;
    private const double BodyMargin = 16;

    private enum Tag
    {
        Inline, Block, Void, Hidden, RawText, Style,
        A, Big, Blockquote, Br, Button, Caption, Center, Code, Dd, Del, Details, Dl, Dt, Em, Font,
        H1, H2, H3, H4, H5, H6, Hr, Img, Input, Li, List, Mark, Ol, P, Pre, Small, Strong, Sub, Summary, Sup, Svg,
        Table, TableHead, TableBody, Td, Th, Tr, U,
    }

    private static readonly FrozenDictionary<string, Tag>.AlternateLookup<ReadOnlySpan<char>> Tags = CreateTags();

    private readonly string _html;
    // A browser copies the words as they were typed, not in the capitals the page shows them in, and leaves out what a
    // closed section holds. Another application may have written what is shown, or all of it.
    private readonly bool _isSecondReading;
    private readonly PinHtmlStyleSheet _styles = new();
    private readonly List<Element> _open = [];
    private readonly List<SourceBlock> _root = [];
    private readonly StringBuilder _line = new();
    private readonly List<(int Length, RunLook Look)> _lineRuns = [];
    private readonly StringBuilder _officeMarker = new();
    private Context _context;
    private HtmlLook? _pin;
    // White space at the start of a line, or after more of it, does not show.
    private bool _collapsing = true;
    private double _gap;
    private int _codeBlocks;
    private int _runCount;
    private bool _inFragment;
    private bool _canReadAgain;
    /// <summary>No condition ends in the rest of the markup, so there is no need to look for the end of another.</summary>
    private bool _hasOpenCondition;
    private bool _failed;

    private PinHtmlReader(string html, bool isSecondReading)
    {
        _html = html;
        _isSecondReading = isSecondReading;
        _inFragment = !html.Contains("<!--StartFragment", StringComparison.OrdinalIgnoreCase);
        _context.Sink = _root;
        _context.Look.Size = PinRichDocument.DefaultFontSizeDip;
    }

    /// <summary>
    /// The formatted text of a copy, or null when the HTML cannot be read or does not say what
    /// <paramref name="plainText"/> says.
    /// </summary>
    public static PinRichDocument? Read(string? html, string plainText, Func<string, bool> isFontInstalled)
    {
        ArgumentNullException.ThrowIfNull(plainText);
        ArgumentNullException.ThrowIfNull(isFontInstalled);
        if (string.IsNullOrEmpty(html) || html.Length > PinRichDocument.MaxHtmlLength
            || plainText.Length > PinRichDocument.MaxTextLength || string.IsNullOrWhiteSpace(plainText)) return null;
        var reader = new PinHtmlReader(html, isSecondReading: false);
        PinRichDocument? document = reader.Read(plainText, isFontInstalled);
        return document is null && reader is { _canReadAgain: true, _failed: false }
            ? new PinHtmlReader(html, isSecondReading: true).Read(plainText, isFontInstalled) : document;
    }

    private PinRichDocument? Read(string plainText, Func<string, bool> isFontInstalled)
    {
        ReadMarkup();
        PinRichDocument? document = _failed ? null : CreateDocument(plainText, isFontInstalled);
        return document?.IsValid() == true ? document : null;
    }

    /// <summary>Whether a rich pin wrote this HTML.</summary>
    public static bool IsPin(string? html) => html?.Contains(PinAttribute, StringComparison.Ordinal) == true;

    /// <summary>Whether a CSS <c>font-family</c> list asks for a typewriter font.</summary>
    public static bool IsMonospace(string families)
    {
        ArgumentNullException.ThrowIfNull(families);
        return PinHtmlStyle.IsMonospace(families);
    }

    private void ReadMarkup()
    {
        int position = _html.IndexOf('<');
        while (position >= 0 && position < _html.Length && !_failed)
        {
            int open = _html.IndexOf('<', position);
            if (open < 0) open = _html.Length;
            if (open > position) AddText(_html.AsSpan(position, open - position));
            position = open < _html.Length ? ReadTag(open) : open;
        }
        while (_open.Count > 0) Close(_open.Count - 1);
        EndLine();
    }

    /// <summary>Reads the markup at <paramref name="start"/> and returns where the text after it begins.</summary>
    private int ReadTag(int start)
    {
        ReadOnlySpan<char> rest = _html.AsSpan(start);
        if (rest.StartsWith("<!--"))
        {
            // Word's notes and old browsers' conditions are comments as well.
            int end = _html.IndexOf("-->", start + 4, StringComparison.Ordinal);
            if (rest.StartsWith("<!--StartFragment", StringComparison.OrdinalIgnoreCase)) _inFragment = true;
            else if (rest.StartsWith("<!--EndFragment", StringComparison.OrdinalIgnoreCase)) { EndLine(); _inFragment = false; }
            return end < 0 ? _html.Length : end + 3;
        }
        if (rest.Length < 2) { AddText(rest); return _html.Length; }
        if (rest[1] is '!' or '?')
        {
            int end = _html.IndexOf('>', start);
            return end < 0 ? _html.Length : SkipSubstitute(rest, end + 1);
        }
        bool closing = rest[1] == '/';
        int name = start + (closing ? 2 : 1), position = name;
        if (name >= _html.Length || !char.IsAsciiLetter(_html[name])) { AddText(rest[..1]); return start + 1; }
        while (position < _html.Length && _html[position] is not ('>' or '/') && !char.IsWhiteSpace(_html[position])) position++;
        ReadOnlySpan<char> tagName = _html.AsSpan(name, position - name);
        if (!Tags.TryGetValue(tagName, out Tag tag)) tag = Tag.Inline;
        if (closing)
        {
            int end = _html.IndexOf('>', position);
            if (tag == Tag.Br) AddBreak(); else CloseTag(tag, name, position - name);
            return end < 0 ? _html.Length : end + 1;
        }
        Attributes attributes = ReadAttributes(ref position);
        if (tag is Tag.RawText or Tag.Style)
        {
            int end = position;
            while (true)
            {
                end = _html.IndexOf("</", end, StringComparison.Ordinal);
                if (end < 0) return _html.Length;
                if (_html.AsSpan(end + 2).StartsWith(tagName, StringComparison.OrdinalIgnoreCase)) break;
                end += 2;
            }
            if (tag == Tag.Style)
            {
                _styles.AddRules(_html.AsSpan(position, end - position));
                _failed |= _styles.IsTooLarge;
            }
            int close = _html.IndexOf('>', end);
            return close < 0 ? _html.Length : close + 1;
        }
        Open(tag, name, tagName, attributes);
        return position;
    }

    /// <summary>
    /// Word writes the numbers of its notes and comments, and the row that keeps merged cells in place, for programs without
    /// them. The text it copies has none of these.
    /// </summary>
    private int SkipSubstitute(ReadOnlySpan<char> declaration, int next)
    {
        const string Condition = "<![if !support", End = "<![endif]>";
        if (_hasOpenCondition || !declaration.StartsWith(Condition, StringComparison.OrdinalIgnoreCase)) return next;
        ReadOnlySpan<char> feature = declaration[Condition.Length..];
        if (!feature.StartsWith("Footnotes", StringComparison.OrdinalIgnoreCase) && !feature.StartsWith("Endnotes", StringComparison.OrdinalIgnoreCase)
            && !feature.StartsWith("Annotations", StringComparison.OrdinalIgnoreCase)
            && !feature.StartsWith("Misaligned", StringComparison.OrdinalIgnoreCase)) return next;
        int end = _html.IndexOf(End, next, StringComparison.OrdinalIgnoreCase);
        _hasOpenCondition = end < 0;
        return end < 0 ? next : end + End.Length;
    }

    private Attributes ReadAttributes(ref int position)
    {
        var attributes = new Attributes();
        ReadOnlySpan<char> html = _html;
        while (position < html.Length)
        {
            while (position < html.Length && (char.IsWhiteSpace(html[position]) || html[position] == '/')) position++;
            if (position >= html.Length) break;
            if (html[position] == '>') { position++; break; }
            int start = position;
            while (position < html.Length && html[position] is not ('=' or '>' or '/') && !char.IsWhiteSpace(html[position])) position++;
            // A stray "=" would otherwise never be passed.
            if (position == start) { position++; continue; }
            ReadOnlySpan<char> name = html[start..position], value = [];
            int next = position;
            while (next < html.Length && char.IsWhiteSpace(html[next])) next++;
            if (next < html.Length && html[next] == '=')
            {
                next++;
                while (next < html.Length && char.IsWhiteSpace(html[next])) next++;
                if (next < html.Length && html[next] is '"' or '\'')
                {
                    int end = html[(next + 1)..].IndexOf(html[next]);
                    end = end < 0 ? html.Length : next + 1 + end;
                    value = html[(next + 1)..end];
                    position = Math.Min(html.Length, end + 1);
                }
                else
                {
                    int end = next;
                    while (end < html.Length && html[end] != '>' && !char.IsWhiteSpace(html[end])) end++;
                    value = html[next..end];
                    position = end;
                }
            }
            attributes.Set(name, value);
        }
        return attributes;
    }

    private void Open(Tag tag, int name, ReadOnlySpan<char> tagName, scoped in Attributes attributes)
    {
        switch (tag)
        {
            case Tag.Br:
                // WebKit and Chromium mark the edge of a copy with one; the page has no line there.
                if (!attributes.Class.Contains("Apple-interchange-newline", StringComparison.Ordinal)) AddBreak();
                return;
            case Tag.Hr: AddRule(); return;
            case Tag.Img: AddPicture(attributes); return;
            case Tag.Input: AddInput(attributes); return;
            case Tag.Void: return;
        }
        CloseImplied(tag);
        if (_open.Count >= MaxOpenElements) { _failed = true; return; }

        Context outer = _context;
        HtmlLook look = outer.Look;
        var box = new HtmlBox();
        bool block = IsBlock(tag);
        ApplyDefaults(tag, ref look, ref box);
        ApplyAttributes(tag, attributes, ref look);
        ReadOnlySpan<CssDeclaration> inline = _styles.Inline(attributes.Style);
        if (tag is not (Tag.Table or Tag.TableHead or Tag.TableBody or Tag.Tr or Tag.Td or Tag.Th))
        {
            // A list item or a paragraph laid out in a row reads as part of its line.
            foreach (CssDeclaration declaration in inline)
            {
                if (declaration.Property != CssProperty.Display) continue;
                if (declaration.Value.StartsWith("inline", StringComparison.OrdinalIgnoreCase)) block = false;
                else if (declaration.Value is "block" or "flex" or "grid" or "list-item" or "flow-root" or "table") block = true;
            }
        }
        if (_styles.HasRules)
        {
            _styles.Apply(ref look, ref box, tagName, [], outer.Look, block);
            foreach (Range range in attributes.Class.Split(' '))
            {
                ReadOnlySpan<char> className = attributes.Class[range].Trim();
                if (className.IsEmpty) continue;
                _styles.Apply(ref look, ref box, [], className, outer.Look, block);
                _styles.Apply(ref look, ref box, tagName, className, outer.Look, block);
            }
            if (_styles.IsTooLarge) { _failed = true; return; }
        }
        PinHtmlStyle.Apply(ref look, ref box, inline, outer.Look, block);
        if (attributes.IsHidden) look.IsHidden = true;
        look.IsMarker |= attributes.IsMarker && _pin is not null;

        if (block) EndLine();
        _open.Add(new Element(tag, name, tagName.Length, block, box.MarginBottom, outer));
        _context.Look = look;
        if (block) _gap = Math.Max(_gap, box.MarginTop);
        if (attributes.IsPin && _pin is null) _pin = look;
        OpenStructure(tag, attributes, box);
    }

    private void OpenStructure(Tag tag, scoped in Attributes attributes, scoped in HtmlBox box)
    {
        switch (tag)
        {
            case >= Tag.H1 and <= Tag.H6:
                _context.Heading = tag - Tag.H1 + 1;
                break;
            case Tag.Blockquote:
                _context.Quote = Math.Min(PinRichDocument.MaxDepth, _context.Quote + 1);
                break;
            case Tag.List or Tag.Ol:
                _context.List = new ListContext(tag == Tag.Ol, _context.List, ReadInteger(attributes.Start) ?? 1,
                    _context.Look.ListStyle ?? ReadListType(attributes.Type));
                // The type belongs to this list; a list inside it starts with its own.
                _context.Look.ListStyle = null;
                break;
            case Tag.Li:
                _context.List ??= new ListContext(IsOrdered: false, Outer: null, First: 1, Style: null);
                _context.Item = _context.List.Next(ReadInteger(attributes.Value), _context.Look.ListStyle, _context.Item);
                _context.Item.Depth = ReadInteger(attributes.ListDepth) ?? 0;
                _context.Look.ListStyle = null;
                break;
            case Tag.Details when !attributes.IsOpen:
                _canReadAgain = true;
                _context.IsClosed = !_isSecondReading;
                break;
            case Tag.Summary when _open.Count > 1 && _open[^2] is { Tag: Tag.Details } section:
                _context.IsClosed = section.Outer.IsClosed;
                break;
            case Tag.Table:
                _context.Table = new SourceTable { IsLayout = attributes.Role is "presentation" or "none" };
                _context.Look.Alignment = null;
                break;
            case Tag.TableHead:
                _context.InTableHead = true;
                break;
            case Tag.Tr:
                // A cell that reaches down passes over a row that does not show.
                if (_context is { Look.IsHidden: false, IsClosed: false }) _context.Table?.Rows.Add([]);
                break;
            case Tag.Td or Tag.Th:
                if (_context.Table is not { } table) break;
                if (table.Rows.Count == 0) table.Rows.Add([]);
                var cell = new SourceCell
                {
                    IsHeader = tag == Tag.Th || _context.InTableHead,
                    ColumnSpan = Math.Clamp(ReadInteger(attributes.ColumnSpan) ?? 1, 1, MaxSourceColumns),
                    RowSpan = Math.Clamp(ReadInteger(attributes.RowSpan) ?? 1, 1, PinRichDocument.MaxBlockCount),
                    Paper = _context.Look.Highlight ?? _context.Look.Paper,
                    Alignment = _context.Look.Alignment,
                };
                if (_context is { Look.IsHidden: false, IsClosed: false }) table.Rows[^1].Add(cell);
                _context.Sink = cell.Blocks;
                (_context.List, _context.Item, _context.Heading, _context.Quote, _context.Code, _context.OfficeLevel) = (null, null, 0, 0, 0, 0);
                _context.Table = null;
                _gap = 0;
                break;
        }
        if (attributes.Role is "heading" && _context.Heading == 0) _context.Heading = Math.Clamp(ReadInteger(attributes.Level) ?? 2, 1, 6);
        if (_context.Code == 0 && _open[^1].IsBlock && _context.Look.WhiteSpace is HtmlWhiteSpace.Pre or HtmlWhiteSpace.PreWrap
            && (tag == Tag.Pre || (_context.Look.Text & PinRichTextStyle.Monospace) != 0))
            _context.Code = ++_codeBlocks;
        if (box.OfficeList is not { } office) return;
        // Word writes a list as paragraphs: the level is here, and the marker is the text of an "Ignore" span inside.
        if (office.StartsWith("Ignore", StringComparison.OrdinalIgnoreCase)) _context.IsOfficeMarker = true;
        else if (office.IndexOf("level", StringComparison.OrdinalIgnoreCase) is >= 0 and int level)
        {
            int digits = level + 5;
            while (digits < office.Length && char.IsAsciiDigit(office[digits])) digits++;
            _context.OfficeLevel = Math.Clamp(ReadInteger(office.AsSpan((level + 5)..digits)) ?? 1, 1, PinRichDocument.MaxDepth);
            _officeMarker.Clear();
        }
    }

    private void CloseTag(Tag tag, int name, int length)
    {
        ReadOnlySpan<char> html = _html;
        for (int index = _open.Count - 1; index >= 0; index--)
        {
            Element element = _open[index];
            if (element.Tag == tag && html.Slice(element.Name, element.NameLength).Equals(html.Slice(name, length), StringComparison.OrdinalIgnoreCase))
            {
                Close(index);
                return;
            }
            // An end tag never reaches out of the cell or the list it stands in.
            if (element.Tag is Tag.Table && tag != Tag.Table
                || element.Tag is Tag.Td or Tag.Th or Tag.Caption && tag is not (Tag.Tr or Tag.TableHead or Tag.TableBody or Tag.Table)
                || element.Tag is Tag.List or Tag.Ol && tag == Tag.Li) return;
        }
    }

    /// <summary>Ends what the next element ends without saying so, as a list item ends the one before it.</summary>
    private void CloseImplied(Tag tag)
    {
        for (int index = _open.Count - 1; index >= 0; index--)
        {
            Tag open = _open[index].Tag;
            bool ends = tag switch
            {
                Tag.Li => open == Tag.Li,
                Tag.P => open == Tag.P,
                Tag.Dt or Tag.Dd => open is Tag.Dt or Tag.Dd,
                Tag.Td or Tag.Th => open is Tag.Td or Tag.Th,
                Tag.Tr => open == Tag.Tr,
                Tag.TableHead or Tag.TableBody => open is Tag.TableHead or Tag.TableBody or Tag.Tr,
                _ => false,
            };
            if (ends)
            {
                Close(index);
                if (tag is Tag.TableHead or Tag.TableBody) continue;
                return;
            }
            bool stops = tag switch
            {
                Tag.Li => open is Tag.List or Tag.Ol or Tag.Table,
                Tag.P => _open[index].IsBlock,
                Tag.Dt or Tag.Dd => open is Tag.Dl or Tag.Table,
                Tag.Td or Tag.Th => open is Tag.Tr or Tag.Table,
                Tag.Tr or Tag.TableHead or Tag.TableBody => open == Tag.Table,
                _ => true,
            };
            if (stops) return;
        }
    }

    private void Close(int index)
    {
        for (int last = _open.Count - 1; last >= index; last--)
        {
            Element element = _open[last];
            if (element.IsBlock) EndLine();
            SourceTable? table = element.Tag == Tag.Table ? _context.Table : null;
            _context = element.Outer;
            _open.RemoveAt(last);
            if (element.Tag is Tag.Td or Tag.Th) _gap = 0;
            if (table is not null) AddTable(table);
            if (element.IsBlock) _gap = Math.Max(_gap, element.MarginBottom);
        }
    }

    private static void ApplyDefaults(Tag tag, ref HtmlLook look, ref HtmlBox box)
    {
        switch (tag)
        {
            case Tag.P or Tag.Dl: box.MarginTop = box.MarginBottom = BodyMargin; break;
            case Tag.List or Tag.Ol:
                box.MarginTop = box.MarginBottom = BodyMargin;
                break;
            case Tag.Blockquote: box.MarginTop = box.MarginBottom = BodyMargin; break;
            case >= Tag.H1 and <= Tag.H6:
                look.Text |= PinRichTextStyle.Bold;
                box.MarginTop = box.MarginBottom = BodyMargin;
                break;
            case Tag.Strong or Tag.Th: look.Text |= PinRichTextStyle.Bold; break;
            case Tag.Em: look.Text |= PinRichTextStyle.Italic; break;
            case Tag.U: look.Text |= PinRichTextStyle.Underline; break;
            case Tag.Del: look.Text |= PinRichTextStyle.Strikethrough; break;
            case Tag.Pre:
                look.WhiteSpace = HtmlWhiteSpace.Pre;
                look.Text |= PinRichTextStyle.Monospace;
                box.MarginTop = box.MarginBottom = BodyMargin;
                break;
            case Tag.Code:
                look.Text |= PinRichTextStyle.Monospace;
                look.IsCode = true;
                break;
            case Tag.Mark:
                look.Highlight = ThemeColor.Rgb(255, 255, 0);
                look.Color = ThemeColor.Rgb(0, 0, 0);
                look.IsMarked = true;
                break;
            case Tag.Small: look.Size /= 1.2; break;
            case Tag.Big: look.Size *= 1.2; break;
            case Tag.Sub: look.Text = look.Text & ~PinRichTextStyle.Superscript | PinRichTextStyle.Subscript; break;
            case Tag.Sup: look.Text = look.Text & ~PinRichTextStyle.Subscript | PinRichTextStyle.Superscript; break;
            case Tag.Center: look.Alignment = PinRichAlignment.Center; break;
            case Tag.Button: look.IsOptional = true; break;
            // The words in a drawing stand for it, as the description of a picture does.
            case Tag.Svg: look.IsOptional = look.IsPicture = true; break;
            case Tag.Hidden: look.IsHidden = true; break;
        }
    }

    private static void ApplyAttributes(Tag tag, scoped in Attributes attributes, ref HtmlLook look)
    {
        if (!attributes.Align.IsEmpty && tag is not (Tag.Table or Tag.Img))
            look.Alignment = PinHtmlStyle.ReadAlignment(attributes.Align);
        if (!attributes.BackgroundColor.IsEmpty && PinHtmlColor.Read(attributes.BackgroundColor) is { A: > 0 } background)
            PinHtmlStyle.SetPaper(ref look, background, look.PaperOwner);
        if (tag == Tag.Font)
        {
            if (PinHtmlColor.Read(attributes.Color) is { } color) look.Color = color;
            if (!attributes.Face.IsEmpty) PinHtmlStyle.SetFamily(ref look, WebUtility.HtmlDecode(attributes.Face.ToString()));
            if (attributes.Size.Length == 1 && attributes.Size[0] is >= '1' and <= '7')
                look.Size = (attributes.Size[0] - '0') switch { 1 => 10, 2 => 13, 3 => 16, 4 => 18, 5 => 24, 6 => 32, _ => 48 };
        }
        if (tag == Tag.A && !attributes.Address.IsEmpty)
        {
            string address = WebUtility.HtmlDecode(attributes.Address.ToString()).Trim();
            look.Link = PinRichDocument.IsLink(address) ? address : null;
            look.Text |= PinRichTextStyle.Underline;
            // Without a colour of its own a link takes the pin's.
            if (look.Link is not null) look.Color = null;
        }
    }

    private bool IsLeftOut => !_inFragment || _context.Look.IsHidden || _context.IsClosed;

    private void AddText(ReadOnlySpan<char> markup)
    {
        if (IsLeftOut) return;
        if (markup.Contains('&')) markup = WebUtility.HtmlDecode(markup.ToString());
        if (_context.IsOfficeMarker) { _officeMarker.Append(markup); return; }
        if (_context.Look.IsTabLeader) markup = "\u00A0\u00A0\u00A0\u00A0";
        HtmlWhiteSpace mode = _context.Look.WhiteSpace;
        char transform = _context.Look.Transform;
        if (transform != default && !_isSecondReading)
        {
            transform = default;
            _canReadAgain = true;
        }
        int start = _line.Length;
        bool wordStart = start == 0 || char.IsWhiteSpace(_line[^1]);
        for (int index = 0; index < markup.Length; index++)
        {
            char c = markup[index];
            if (c is ' ' or '\t' or '\n' or '\r' or '\f')
            {
                wordStart = true;
                if (c is '\n' or '\r' && mode != HtmlWhiteSpace.Normal)
                {
                    // The line break right after the tag that opens preformatted text is part of the markup.
                    bool belongsToTag = index == 0 && _line.Length == 0 && _open.Count > 0 && _open[^1].Tag == Tag.Pre;
                    if (c == '\r' && index + 1 < markup.Length && markup[index + 1] == '\n') index++;
                    if (belongsToTag) continue;
                    if (mode == HtmlWhiteSpace.PreLine) TrimSpace(ref start);
                    _line.Append('\n');
                    _collapsing = true;
                    continue;
                }
                if (mode is HtmlWhiteSpace.Normal or HtmlWhiteSpace.PreLine)
                {
                    if (_collapsing) continue;
                    _collapsing = true;
                    _line.Append(' ');
                    continue;
                }
                _line.Append(c);
                _collapsing = false;
                continue;
            }
            _collapsing = false;
            if (c == '\u00A0') { _line.Append(' '); wordStart = true; continue; }
            if (c is '\uFEFF' or '\0') continue;
            if (_context.Look.IsSymbol) c = PinRichText.Symbol(c);
            _line.Append(transform switch
            {
                'U' => char.ToUpperInvariant(c),
                'L' => char.ToLowerInvariant(c),
                'C' when wordStart => char.ToUpperInvariant(c),
                _ => c,
            });
            wordStart = false;
        }
        // Two parts of a page can stand apart without a space between them, which the plain text then has.
        bool isApart = start > 0 && start < _line.Length && _runCount < MaxSourceRuns / 2
            && (_context.Code > 0 || !char.IsWhiteSpace(_line[start - 1]) && !char.IsWhiteSpace(_line[start]));
        AddRun(_line.Length - start, isApart);
    }

    private void TrimSpace(ref int start)
    {
        if (_line.Length == 0 || _line[^1] != ' ' || !_collapsing) return;
        _line.Length--;
        if (start > _line.Length) { start = _line.Length; ShortenLastRun(); }
    }

    private void ShortenLastRun()
    {
        (int length, RunLook look) = _lineRuns[^1];
        if (length == 1) _lineRuns.RemoveAt(_lineRuns.Count - 1);
        else _lineRuns[^1] = (length - 1, look);
    }

    private void AddRun(int length, bool isApart = false)
    {
        if (length <= 0) return;
        var look = new RunLook(_context.Look);
        if (!isApart && _lineRuns.Count > 0 && _lineRuns[^1].Look == look) _lineRuns[^1] = (_lineRuns[^1].Length + length, look);
        else
        {
            _lineRuns.Add((length, look));
            if (++_runCount > MaxSourceRuns) _failed = true;
        }
    }

    private void AddBreak()
    {
        if (IsLeftOut) return;
        int start = _line.Length;
        TrimSpace(ref start);
        _line.Append('\n');
        _collapsing = true;
        AddRun(1);
    }

    private void AddRule()
    {
        if (IsLeftOut) return;
        EndLine();
        _context.Sink.Add(new SourceBlock { Kind = PinRichBlockKind.Rule, Quote = _context.Quote, HasGap = true });
        _gap = BodyMargin;
    }

    /// <summary>
    /// A picture is never fetched. Browsers put its description into the plain text, where an emoji
    /// drawn as a picture is that emoji, so the description shows exactly when the plain text has it.
    /// </summary>
    private void AddPicture(scoped in Attributes attributes)
    {
        ReadOnlySpan<char> description = attributes.Description.IsEmpty ? attributes.Title : attributes.Description;
        if (description.IsWhiteSpace() || description.Length > 1000) return;
        HtmlLook look = _context.Look;
        _context.Look.IsOptional = _context.Look.IsPicture = true;
        AddText(description);
        _context.Look = look;
    }

    private void AddInput(scoped in Attributes attributes)
    {
        if (!_inFragment || _context.Item is not { IsUsed: false } item || _line.Length > 0
            || !attributes.Type.Equals("checkbox", StringComparison.OrdinalIgnoreCase)) return;
        item.Marker = attributes.IsChecked ? PinRichMarker.Checked : PinRichMarker.Unchecked;
        item.HasCheckBox = true;
    }

    /// <summary>Finishes the line being read, if it has any text or a line break.</summary>
    private void EndLine()
    {
        if (_line.Length == 0) return;
        bool preformatted = _context.Code > 0;
        int end = _line.Length;
        if (!preformatted) while (end > 0 && _line[end - 1] == ' ') end--;
        // The last break of a block ends its last line and does not begin another.
        if (end > 0 && _line[end - 1] == '\n') end--;
        if (!preformatted) while (end > 0 && _line[end - 1] == ' ') end--;

        var block = new SourceBlock
        {
            Kind = preformatted ? PinRichBlockKind.Code : _context.Heading > 0 ? PinRichBlockKind.Heading : PinRichBlockKind.Paragraph,
            Level = preformatted ? 0 : _context.Heading,
            Quote = _context.Quote,
            Code = _context.Code,
            HasGap = _gap >= 2,
            Alignment = _context.Look.Alignment,
            Paper = _context.Look.Paper,
            PaperOwner = _context.Look.PaperOwner,
            LineHeight = _context.Look.LineHeight,
        };
        int position = 0;
        foreach ((int length, RunLook look) in _lineRuns)
        {
            int count = Math.Min(length, end - position);
            if (count <= 0) break;
            block.Runs.Add(new SourceRun(_line.ToString(position, count), look));
            position += length;
        }
        _line.Clear();
        _lineRuns.Clear();
        _collapsing = true;
        _gap = 0;
        block.IsBlank = block.Runs.TrueForAll(static run => string.IsNullOrWhiteSpace(run.Text));
        PlaceInList(block);
        _context.Sink.Add(block);
    }

    private void PlaceInList(SourceBlock block)
    {
        int depth = 0;
        for (ListContext? list = _context.List; list is not null; list = list.Outer)
            if (list.HasMarkers) depth++;
        if (_context.Item is { HasCheckBox: true, List.HasMarkers: false }) depth++;
        if (depth > 0) depth += _context.Item?.Depth ?? 0;
        block.Indent = Math.Min(depth, PinRichDocument.MaxDepth);
        if (block.IsBlank) return;
        if (_context.OfficeLevel > 0)
        {
            ReadOfficeMarker(block);
            return;
        }
        if (_context.Item is not { IsUsed: false } item) return;
        for (ItemContext? used = item; used is not null; used = used.Outer) used.IsUsed = true;
        if (_pin is not null) ReadPinCheckBox(item, block);
        if (item.Marker == PinRichMarker.None || block.Indent == 0) return;
        block.Marker = item.Marker;
        block.Label = item.Label;
        block.Number = item.Marker is >= PinRichMarker.Number and <= PinRichMarker.UpperRoman ? item.Number : 0;
    }

    /// <summary>A pin writes its check boxes as characters, because Office turns the elements into controls.</summary>
    private static void ReadPinCheckBox(ItemContext item, SourceBlock block)
    {
        if (item.Marker != PinRichMarker.None || block.Runs is not [{ } first, ..]) return;
        bool isChecked = first.Text.StartsWith(PinRichText.CheckedBox, StringComparison.Ordinal);
        if (!isChecked && !first.Text.StartsWith(PinRichText.UncheckedBox, StringComparison.Ordinal)) return;
        item.Marker = isChecked ? PinRichMarker.Checked : PinRichMarker.Unchecked;
        string rest = first.Text[PinRichText.CheckedBox.Length..];
        if (rest.Length == 0) block.Runs.RemoveAt(0); else block.Runs[0] = first with { Text = rest };
    }

    private void ReadOfficeMarker(SourceBlock block)
    {
        string marker = _officeMarker.ToString().Trim(' ', '\u00A0', '\t', '\r', '\n');
        _officeMarker.Clear();
        if (block.Kind == PinRichBlockKind.Heading)
        {
            // A numbered heading keeps its number in the text; it is not an item of a list.
            if (marker.Length > 0 && block.Runs.Count > 0) block.Runs.Insert(0, new SourceRun(marker + " ", block.Runs[0].Look));
            return;
        }
        block.Indent = _context.OfficeLevel;
        if (marker.Length == 0) return;
        if (marker.Length == 1 && (marker[0] is '·' or '•' or 'o' or '§' or 'Ø' or 'ü' or 'v' or 'q' or 'n' or 'l' or 'u' or '●' or '○' or '■' or '▪'
            || marker[0] is >= '\uE000' and <= '\uF8FF'))
            block.Marker = PinRichMarker.Bullet;
        else if (marker[^1] == '.' && int.TryParse(marker.AsSpan(0, marker.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture, out int number))
            (block.Marker, block.Number) = (PinRichMarker.Number, number);
        else if (marker.Length <= PinRichDocument.MaxLabelLength && !marker.Any(char.IsControl))
            (block.Marker, block.Label) = (PinRichMarker.Label, marker);
        else block.Marker = PinRichMarker.Bullet;
    }

    /// <summary>Adds a table, or what is in it when the table only places things on the page.</summary>
    private void AddTable(SourceTable table)
    {
        foreach (List<SourceCell> row in table.Rows)
            foreach (SourceCell cell in row)
            {
                TrimBlank(cell.Blocks);
                cell.Alignment ??= cell.Blocks.FirstOrDefault()?.Alignment;
            }
        RemoveEmptyRows(table.Rows);
        bool fits = FitColumns(table.Rows);
        int columns = CountUsedColumns(table);
        if (columns == 0) return;
        bool nested = table.Rows.Any(static row => row.Any(static cell => cell.Blocks.Any(static block => block.Table is not null)));
        // One column of paragraphs, lists or code, as a page or a code view lays them out, is not a table.
        bool single = columns == 1 && (table.Rows.Count == 1
            || table.Rows.Any(static row => row.Any(static cell => cell.Blocks.Any(static block => block.HasGap || block.Marker != PinRichMarker.None
                || block.Kind != PinRichBlockKind.Paragraph || block.Runs.TrueForAll(static run => (run.Look.Text & PinRichTextStyle.Monospace) != 0)))));
        if (table.IsLayout || nested || single)
        {
            foreach (List<SourceCell> row in table.Rows)
                foreach (SourceCell cell in row)
                {
                    if (cell.Blocks.Count > 0) cell.Blocks[0].HasGap = true;
                    foreach (SourceBlock block in cell.Blocks)
                    {
                        block.Quote = Math.Min(PinRichDocument.MaxDepth, block.Quote + _context.Quote);
                        _context.Sink.Add(block);
                    }
                }
            _gap = BodyMargin;
            return;
        }
        // A pin never leaves a cell out unsaid: the plain text has them all.
        if (!fits) _failed = true;
        var result = new SourceBlock { Kind = PinRichBlockKind.Table, Table = table, HasGap = true, Quote = _context.Quote };
        PlaceInList(result);
        _context.Sink.Add(result);
        _gap = BodyMargin;
    }

    /// <summary>Removes the rows without cells. A cell that reaches down over one of them covers a row less.</summary>
    private static void RemoveEmptyRows(List<List<SourceCell>> rows)
    {
        var removed = new int[rows.Count + 1];
        for (int row = 0; row < rows.Count; row++) removed[row + 1] = removed[row] + (rows[row].Count == 0 ? 1 : 0);
        if (removed[^1] == 0) return;
        for (int row = 0; row < rows.Count; row++)
            foreach (SourceCell cell in rows[row]) cell.RowSpan -= removed[Math.Min(rows.Count, row + cell.RowSpan)] - removed[row];
        rows.RemoveAll(static row => row.Count == 0);
    }

    /// <summary>
    /// Leaves out the columns in which no cell begins, to which a browser gives no width, when a table has more columns than a
    /// pin shows: a page can give every cell three. Returns whether the ones that are left fit.
    /// </summary>
    private static bool FitColumns(List<List<SourceCell>> rows)
    {
        // The row in which each column is free again, as in PinRichTable.PlacedCells.
        Span<int> free = stackalloc int[MaxSourceColumns];
        var places = new List<(SourceCell Cell, int Start, int End)>();
        var starts = new SortedSet<int>();
        int width = 0;
        for (int row = 0; row < rows.Count; row++)
        {
            int column = 0;
            foreach (SourceCell cell in rows[row])
            {
                while (column < free.Length && free[column] > row) column++;
                if (column == free.Length || starts.Add(column) && starts.Count > PinRichDocument.MaxTableColumns) return false;
                int start = column;
                for (int end = Math.Min(free.Length, column + cell.ColumnSpan); column < end; column++) free[column] = row + cell.RowSpan;
                places.Add((cell, start, column));
                width = Math.Max(width, column);
            }
        }
        if (width <= PinRichDocument.MaxTableColumns) return true;
        foreach ((SourceCell cell, int start, int end) in places) cell.ColumnSpan = starts.Count(column => column >= start && column < end);
        return true;
    }

    /// <summary>The columns that hold any text; a column of line numbers or spacers can be empty.</summary>
    private static int CountUsedColumns(SourceTable table)
    {
        uint used = 0;
        foreach (List<SourceCell> row in table.Rows)
        {
            int column = 0;
            foreach (SourceCell cell in row)
            {
                if (cell.Blocks.Count > 0) used |= 1u << Math.Min(column, 31);
                column += cell.ColumnSpan;
            }
        }
        return System.Numerics.BitOperations.PopCount(used);
    }

    private static void TrimBlank(List<SourceBlock> blocks)
    {
        int last = blocks.FindLastIndex(static block => !block.IsBlank);
        blocks.RemoveRange(last + 1, blocks.Count - last - 1);
        int first = blocks.FindIndex(static block => !block.IsBlank);
        if (first > 0) blocks.RemoveRange(0, first);
    }

    private static bool IsBlock(Tag tag) => tag is Tag.Block or Tag.Blockquote or Tag.Caption or Tag.Center or Tag.Dd or Tag.Dl or Tag.Dt
        or Tag.Details or >= Tag.H1 and <= Tag.H6 or Tag.Li or Tag.List or Tag.Ol or Tag.P or Tag.Pre or Tag.Summary
        or Tag.Table or Tag.TableHead or Tag.TableBody or Tag.Tr or Tag.Td or Tag.Th;

    private static int? ReadInteger(ReadOnlySpan<char> value) =>
        int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int number) && number <= 1_000_000 ? number : null;

    private static string? ReadListType(ReadOnlySpan<char> type) => type switch
    {
        "a" => "lower-alpha",
        "A" => "upper-alpha",
        "i" => "lower-roman",
        "I" => "upper-roman",
        "1" => "decimal",
        _ => null,
    };

    private static FrozenDictionary<string, Tag>.AlternateLookup<ReadOnlySpan<char>> CreateTags()
    {
        var tags = new Dictionary<string, Tag>();
        void Add(Tag tag, params ReadOnlySpan<string> names) { foreach (string name in names) tags.Add(name, tag); }
        Add(Tag.Block, "address", "article", "aside", "body", "dialog", "div", "fieldset", "figcaption", "figure", "footer", "form",
            "header", "hgroup", "html", "legend", "main", "nav", "search", "section");
        Add(Tag.Void, "area", "base", "basefont", "bgsound", "col", "embed", "frame", "keygen", "link", "meta", "param", "source", "track", "wbr");
        Add(Tag.Hidden, "audio", "canvas", "datalist", "iframe", "map", "noframes", "noscript", "object", "rp", "select", "template", "video", "xml");
        Add(Tag.RawText, "script", "textarea", "title", "xmp");
        Add(Tag.Style, "style");
        Add(Tag.A, "a");
        Add(Tag.Big, "big");
        Add(Tag.Blockquote, "blockquote");
        Add(Tag.Br, "br");
        Add(Tag.Button, "button");
        Add(Tag.Caption, "caption");
        Add(Tag.Center, "center");
        Add(Tag.Code, "code", "kbd", "samp", "tt");
        Add(Tag.Dd, "dd");
        Add(Tag.Del, "del", "s", "strike");
        Add(Tag.Details, "details");
        Add(Tag.Dl, "dl");
        Add(Tag.Dt, "dt");
        Add(Tag.Em, "em", "i", "cite", "dfn", "var");
        Add(Tag.Font, "font");
        Add(Tag.H1, "h1");
        Add(Tag.H2, "h2");
        Add(Tag.H3, "h3");
        Add(Tag.H4, "h4");
        Add(Tag.H5, "h5");
        Add(Tag.H6, "h6");
        Add(Tag.Hr, "hr");
        Add(Tag.Img, "img");
        Add(Tag.Input, "input");
        Add(Tag.Li, "li");
        Add(Tag.List, "ul", "menu", "dir");
        Add(Tag.Mark, "mark");
        Add(Tag.Ol, "ol");
        Add(Tag.P, "p");
        Add(Tag.Pre, "pre", "listing", "plaintext");
        Add(Tag.Small, "small");
        Add(Tag.Strong, "strong", "b");
        Add(Tag.Sub, "sub");
        Add(Tag.Summary, "summary");
        Add(Tag.Sup, "sup");
        Add(Tag.Svg, "svg");
        Add(Tag.Table, "table");
        Add(Tag.TableHead, "thead");
        Add(Tag.TableBody, "tbody", "tfoot");
        Add(Tag.Td, "td");
        Add(Tag.Th, "th");
        Add(Tag.Tr, "tr");
        Add(Tag.U, "u", "ins");
        return tags.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase).GetAlternateLookup<ReadOnlySpan<char>>();
    }

    private ref struct Attributes
    {
        public ReadOnlySpan<char> Style, Class, Address, Type, Start, Value, Align, BackgroundColor, Color, Size, Face, ColumnSpan, RowSpan, Description, Title, Role, Level, ListDepth;
        public bool IsChecked, IsHidden, IsOpen, IsPin, IsMarker;

        internal void Set(ReadOnlySpan<char> name, ReadOnlySpan<char> value)
        {
            Span<char> lower = stackalloc char[24];
            if (name.Length > lower.Length) return;
            name.ToLowerInvariant(lower);
            switch (lower[..name.Length])
            {
                case "style": Style = value; break;
                case "class": Class = value; break;
                case "href": Address = value; break;
                case "type": Type = value; break;
                case "start": Start = value; break;
                case "value": Value = value; break;
                case "align": Align = value; break;
                case "bgcolor": BackgroundColor = value; break;
                case "color": Color = value; break;
                case "size": Size = value; break;
                case "face": Face = value; break;
                case "colspan": ColumnSpan = value; break;
                case "rowspan": RowSpan = value; break;
                case "alt": Description = value; break;
                case "title": Title = value; break;
                case "role": Role = value; break;
                case "aria-level": Level = value; break;
                case "data-stringify-indent": ListDepth = value; break;
                case "checked": IsChecked = true; break;
                case "hidden": IsHidden = !value.Equals("until-found", StringComparison.OrdinalIgnoreCase); break;
                case "open": IsOpen = true; break;
                case PinAttribute: IsPin = true; break;
                case MarkerAttribute: IsMarker = true; break;
            }
        }
    }

    /// <summary>What the elements around the current position have set. Leaving an element restores the one before it.</summary>
    private struct Context
    {
        public HtmlLook Look;
        public List<SourceBlock> Sink;
        public ListContext? List;
        public ItemContext? Item;
        public SourceTable? Table;
        public int Heading, Quote, Code, OfficeLevel;
        public bool InTableHead, IsClosed, IsOfficeMarker;
    }

    private readonly record struct Element(Tag Tag, int Name, int NameLength, bool IsBlock, double MarginBottom, Context Outer);

    private sealed record ListContext(bool IsOrdered, ListContext? Outer, int First, string? Style)
    {
        private int _next = First;

        internal bool HasMarkers { get; private set; } = Style is null || !Style.Contains("none", StringComparison.OrdinalIgnoreCase);

        internal ItemContext Next(int? value, string? style, ItemContext? outer)
        {
            int number = value ?? _next;
            _next = number + 1;
            PinRichMarker marker = MarkerFor(style ?? Style);
            // Slack takes the markers off its list and gives them back to each item.
            HasMarkers |= marker != PinRichMarker.None;
            return new ItemContext(this, number, outer) { Marker = marker, Label = marker == PinRichMarker.Label ? LabelOf(style ?? Style) : null };
        }

        /// <summary>The text of a marker given as a string, as in list-style-type: "가. ".</summary>
        private static string? LabelOf(string? style)
        {
            if (style is not ['"' or '\'', ..]) return null;
            int end = style.IndexOf(style[0], 1);
            string label = end < 0 ? string.Empty : style[1..end].Trim();
            return label.Length is > 0 and <= PinRichDocument.MaxLabelLength && !label.Any(char.IsControl) ? label : null;
        }

        private PinRichMarker MarkerFor(string? style)
        {
            if (style is null) return IsOrdered ? PinRichMarker.Number : PinRichMarker.Bullet;
            if (LabelOf(style) is { } label) return label is "•" or "-" ? PinRichMarker.Bullet : PinRichMarker.Label;
            bool Has(string name) => style.Contains(name, StringComparison.OrdinalIgnoreCase);
            return Has("none") ? PinRichMarker.None
                : Has("lower-alpha") || Has("lower-latin") ? PinRichMarker.LowerLetter
                : Has("upper-alpha") || Has("upper-latin") ? PinRichMarker.UpperLetter
                : Has("lower-roman") ? PinRichMarker.LowerRoman
                : Has("upper-roman") ? PinRichMarker.UpperRoman
                : Has("decimal") ? PinRichMarker.Number
                : Has("disc") || Has("circle") || Has("square") ? PinRichMarker.Bullet
                : IsOrdered ? PinRichMarker.Number : PinRichMarker.Bullet;
        }
    }

    private sealed record ItemContext(ListContext List, int Number, ItemContext? Outer)
    {
        internal PinRichMarker Marker { get; set; }
        internal string? Label { get; init; }
        /// <summary>The depth a messenger states instead of nesting its lists.</summary>
        internal int Depth { get; set; }
        internal bool HasCheckBox { get; set; }
        internal bool IsUsed { get; set; }
    }

    /// <summary>The part of a look that text keeps.</summary>
    private readonly record struct RunLook(PinRichTextStyle Text, ThemeColor? Color, ThemeColor? Highlight, bool IsMarked, double Size,
        string? Family, string? Link, bool IsCode, bool IsOptional, bool IsPicture, bool IsMarker)
    {
        internal RunLook(in HtmlLook look) : this(look.Text, look.Color, look.Highlight, look.IsMarked, look.Size,
            look.Family, look.Link, look.IsCode, look.IsOptional, look.IsPicture, look.IsMarker) { }
    }

    private sealed record SourceRun(string Text, RunLook Look)
    {
        internal bool IsDropped { get; set; }
        /// <summary>Where the plain text goes on with this text, or -1.</summary>
        internal int Start { get; set; } = -1;
        /// <summary>What only the plain text has between this text and the one before it: a space, or a line break in code.</summary>
        internal char? Separator { get; set; }
    }

    private sealed class SourceBlock
    {
        internal PinRichBlockKind Kind;
        internal List<SourceRun> Runs { get; } = [];
        internal int Level, Quote, Indent, Code, Number;
        internal PinRichMarker Marker;
        internal string? Label;
        internal PinRichAlignment? Alignment;
        internal ThemeColor? Paper;
        internal HtmlPaper? PaperOwner;
        /// <summary>As in <see cref="HtmlLook"/>.</summary>
        internal double LineHeight;
        internal SourceTable? Table;
        /// <summary>Space stands between this block and the one before it, so the two are not lines of one paragraph.</summary>
        internal bool HasGap;
        internal bool IsBlank;
    }

    private sealed class SourceTable
    {
        internal List<List<SourceCell>> Rows { get; } = [];
        internal bool IsLayout;
    }

    private sealed class SourceCell
    {
        internal List<SourceBlock> Blocks { get; } = [];
        internal bool IsHeader;
        internal int ColumnSpan, RowSpan;
        internal PinRichAlignment? Alignment;
        internal ThemeColor? Paper;
    }
}
