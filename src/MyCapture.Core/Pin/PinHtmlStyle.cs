using System.Collections.Frozen;
using System.Globalization;
using MyCapture.Core.Themes;

namespace MyCapture.Core.Pin;

internal enum CssProperty
{
    Color, BackgroundColor, Background, FontWeight, FontStyle, FontSize, FontFamily, Font, LineHeight, TextDecoration, TextAlign,
    WhiteSpace, Display, Visibility, ListStyle, Margin, MarginTop, MarginBottom, TextTransform, FontVariant, VerticalAlign,
    UserSelect, MsoList, MsoHide, MsoHighlight, MsoElement, MsoSpecialCharacter, MsoTabCount,
}

internal readonly record struct CssDeclaration(CssProperty Property, string Value);

/// <summary>
/// The declarations a pin can show, from inline styles and from the simple rules of a style
/// element: Word names its paragraphs' fonts and margins only there. Nothing is loaded.
/// </summary>
internal sealed class PinHtmlStyleSheet
{
    // Each element can use every rule, so a small text can ask for any amount of work. What fits in a pin needs less than
    // a tenth of each.
    private const int MaxSelectors = 16_384;
    private const int MaxDeclarations = 65_536;
    private const int MaxSteps = 2_097_152;
    private const int MaxSelectorLength = 80;

    private static readonly FrozenDictionary<string, CssProperty>.AlternateLookup<ReadOnlySpan<char>> Properties =
        new Dictionary<string, CssProperty>
        {
            ["color"] = CssProperty.Color,
            ["background-color"] = CssProperty.BackgroundColor,
            ["background"] = CssProperty.Background,
            ["font-weight"] = CssProperty.FontWeight,
            ["font-style"] = CssProperty.FontStyle,
            ["font-size"] = CssProperty.FontSize,
            ["font-family"] = CssProperty.FontFamily,
            ["font"] = CssProperty.Font,
            ["line-height"] = CssProperty.LineHeight,
            ["text-decoration"] = CssProperty.TextDecoration,
            ["text-decoration-line"] = CssProperty.TextDecoration,
            ["text-align"] = CssProperty.TextAlign,
            ["white-space"] = CssProperty.WhiteSpace,
            ["white-space-collapse"] = CssProperty.WhiteSpace,
            ["display"] = CssProperty.Display,
            ["visibility"] = CssProperty.Visibility,
            ["list-style"] = CssProperty.ListStyle,
            ["list-style-type"] = CssProperty.ListStyle,
            ["margin"] = CssProperty.Margin,
            ["margin-block"] = CssProperty.Margin,
            ["margin-top"] = CssProperty.MarginTop,
            ["margin-block-start"] = CssProperty.MarginTop,
            ["margin-bottom"] = CssProperty.MarginBottom,
            ["margin-block-end"] = CssProperty.MarginBottom,
            ["text-transform"] = CssProperty.TextTransform,
            ["font-variant"] = CssProperty.FontVariant,
            ["vertical-align"] = CssProperty.VerticalAlign,
            ["user-select"] = CssProperty.UserSelect,
            ["-webkit-user-select"] = CssProperty.UserSelect,
            ["mso-list"] = CssProperty.MsoList,
            ["mso-hide"] = CssProperty.MsoHide,
            ["mso-highlight"] = CssProperty.MsoHighlight,
            ["mso-element"] = CssProperty.MsoElement,
            ["mso-special-character"] = CssProperty.MsoSpecialCharacter,
            ["mso-tab-count"] = CssProperty.MsoTabCount,
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase).GetAlternateLookup<ReadOnlySpan<char>>();

    private readonly Dictionary<string, List<Rule>> _rules = new(StringComparer.OrdinalIgnoreCase);
    private int _selectors, _declarations, _steps;

    // A browser writes the same long style on every paragraph, cell and token.
    private readonly Dictionary<string, CssDeclaration[]> _inline = new(StringComparer.Ordinal);

    /// <summary>The declarations of a style attribute, as it is written in the markup.</summary>
    internal ReadOnlySpan<CssDeclaration> Inline(ReadOnlySpan<char> attribute)
    {
        if (attribute.IsEmpty) return [];
        Dictionary<string, CssDeclaration[]>.AlternateLookup<ReadOnlySpan<char>> inline = _inline.GetAlternateLookup<ReadOnlySpan<char>>();
        if (inline.TryGetValue(attribute, out CssDeclaration[]? known)) return known;
        var declarations = new List<CssDeclaration>();
        ReadDeclarations(attribute.Contains('&') ? System.Net.WebUtility.HtmlDecode(attribute.ToString()) : attribute, declarations);
        CssDeclaration[] result = declarations.ToArray();
        inline[attribute] = result;
        return result;
    }

    /// <summary>Applies the rules for an element, a class or both, which are stronger in that order.</summary>
    internal void Apply(ref HtmlLook look, ref HtmlBox box, ReadOnlySpan<char> element, ReadOnlySpan<char> className, in HtmlLook parent, bool block)
    {
        int length = element.Length + (className.IsEmpty ? 0 : 1 + className.Length);
        if (length > MaxSelectorLength) return;
        Span<char> selector = stackalloc char[MaxSelectorLength];
        element.CopyTo(selector);
        if (!className.IsEmpty)
        {
            selector[element.Length] = '.';
            className.CopyTo(selector[(element.Length + 1)..]);
        }
        if (!_rules.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(selector[..length], out List<Rule>? rules)) return;
        foreach (Rule rule in rules)
        {
            if (IsTooLarge) return;
            _steps += rule.Steps;
            PinHtmlStyle.Apply(ref look, ref box, rule.Declarations, parent, block);
        }
    }

    internal bool HasRules => _rules.Count > 0;

    /// <summary>Whether the rules are more, or are used more, than those of a copy that fits in a pin. The rest is not read.</summary>
    internal bool IsTooLarge => _selectors > MaxSelectors || _declarations > MaxDeclarations || _steps > MaxSteps;

    /// <summary>Reads rules for an element, a class, or both; other selectors and nested rules are skipped.</summary>
    internal void AddRules(ReadOnlySpan<char> css)
    {
        int position = 0;
        while (position < css.Length && !IsTooLarge)
        {
            int open = css[position..].IndexOf('{');
            if (open < 0) return;
            ReadOnlySpan<char> selectors = css.Slice(position, open);
            int body = position + open + 1, end = body, depth = 1;
            for (; end < css.Length; end++)
            {
                if (css[end] == '{') depth++;
                else if (css[end] == '}' && --depth == 0) break;
            }
            position = Math.Min(css.Length, end + 1);
            // A comment or the "<!--" around Word's rules can stand before the selectors.
            int comment = Math.Max(selectors.LastIndexOf("*/"), selectors.LastIndexOf("<!--"));
            if (comment >= 0) selectors = selectors[(comment + (selectors[comment] == '*' ? 2 : 4))..];
            selectors = selectors.Trim();
            if (selectors.IsEmpty || selectors[0] == '@') continue;
            Rule? rule = null;
            foreach (Range range in selectors.Split(','))
            {
                ReadOnlySpan<char> selector = selectors[range].Trim();
                if (!IsSimple(selector)) continue;
                if (rule is null)
                {
                    var declarations = new List<CssDeclaration>();
                    ReadDeclarations(css[body..Math.Min(end, css.Length)], declarations);
                    _declarations += declarations.Count;
                    rule = new Rule([.. declarations]);
                }
                if (rule.Declarations.Length == 0) break;
                if (++_selectors > MaxSelectors) return;
                string key = selector.ToString();
                if (_rules.TryGetValue(key, out List<Rule>? existing)) existing.Add(rule);
                else _rules[key] = [rule];
            }
        }
    }

    private static bool IsSimple(ReadOnlySpan<char> selector)
    {
        if (selector.IsEmpty || selector.Length > MaxSelectorLength || selector.Count('.') > 1) return false;
        foreach (char c in selector)
            if (!char.IsLetterOrDigit(c) && c is not ('.' or '-' or '_')) return false;
        return true;
    }

    private static void ReadDeclarations(ReadOnlySpan<char> css, List<CssDeclaration> declarations)
    {
        while (!css.IsEmpty)
        {
            int end = EndOfDeclaration(css);
            ReadOnlySpan<char> declaration = css[..end];
            css = end < css.Length ? css[(end + 1)..] : [];
            int colon = declaration.IndexOf(':');
            if (colon < 0 || !Properties.TryGetValue(declaration[..colon].Trim(), out CssProperty property)) continue;
            ReadOnlySpan<char> value = declaration[(colon + 1)..].Trim();
            if (value.EndsWith("!important", StringComparison.OrdinalIgnoreCase)) value = value[..^10].TrimEnd();
            if (!value.IsEmpty && value.Length <= 1024) declarations.Add(new(property, value.ToString()));
        }
    }

    // A semicolon inside quotes or parentheses belongs to a font name or a data address.
    private static int EndOfDeclaration(ReadOnlySpan<char> css)
    {
        char quote = '\0';
        int depth = 0;
        for (int index = 0; index < css.Length; index++)
        {
            char c = css[index];
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') quote = c;
            else if (c == '(') depth++;
            else if (c == ')') depth = Math.Max(0, depth - 1);
            else if (c == ';' && depth == 0) return index;
        }
        return css.Length;
    }

    /// <summary>What a rule declares, for all of its selectors.</summary>
    private sealed class Rule(CssDeclaration[] declarations)
    {
        internal CssDeclaration[] Declarations => declarations;

        /// <summary>What it takes to apply it once. A long value has more to read.</summary>
        internal int Steps { get; } = declarations.Sum(static declaration => 1 + declaration.Value.Length / 16);
    }
}

internal enum HtmlWhiteSpace { Normal, Pre, PreWrap, PreLine }

/// <summary>What an element passes on to the text inside it.</summary>
internal record struct HtmlLook
{
    public PinRichTextStyle Text;
    public ThemeColor? Color;
    /// <summary>The colour behind inline text, over everything below it.</summary>
    public ThemeColor? Highlight;
    /// <summary>The colour of the enclosing block, over everything below it.</summary>
    public ThemeColor? Paper;
    /// <summary>The block that gave <see cref="Paper"/> its colour, with the coloured blocks around it.</summary>
    public HtmlPaper? PaperOwner;
    /// <summary>Marked by the author, so it is never taken for the page's own colour.</summary>
    public bool IsMarked;
    public double Size;
    /// <summary>In DIP; below zero for that many times the font size, which can still change; zero when it is not stated.</summary>
    public double LineHeight;
    public string? Family;
    public string? Link;
    public bool IsCode;
    /// <summary>Text the plain text may not have, such as a button that cannot be selected.</summary>
    public bool IsOptional;
    public bool IsPicture;
    /// <summary>As in <see cref="PinRichRun"/>; only a copied pin says so.</summary>
    public bool IsMarker;
    public bool IsHidden;
    public bool IsSymbol;
    /// <summary>The dots or the line Word fills a tab with.</summary>
    public bool IsTabLeader;
    public HtmlWhiteSpace WhiteSpace;
    public PinRichAlignment? Alignment;
    public string? ListStyle;
    public char Transform;
}

internal sealed class HtmlPaper(ThemeColor color, HtmlPaper? outer)
{
    internal ThemeColor Color => color;
    internal HtmlPaper? Outer => outer;

    /// <summary>Whether this block holds the one that <paramref name="inner"/> stands for, or is it.</summary>
    internal bool Holds(HtmlPaper? inner)
    {
        for (; inner is not null; inner = inner.Outer) if (inner == this) return true;
        return false;
    }
}

/// <summary>Element-level results of a style that text does not inherit.</summary>
internal struct HtmlBox
{
    public double MarginTop, MarginBottom;
    public string? OfficeList;
}

internal static class PinHtmlStyle
{
    internal static void Apply(ref HtmlLook look, ref HtmlBox box, ReadOnlySpan<CssDeclaration> declarations, in HtmlLook parent, bool block)
    {
        foreach (CssDeclaration declaration in declarations)
        {
            string value = declaration.Value;
            // Takes back what the element itself has set, such as the colour of a link.
            bool inherits = value.Equals("inherit", StringComparison.OrdinalIgnoreCase) || value.Equals("unset", StringComparison.OrdinalIgnoreCase);
            switch (declaration.Property)
            {
                case CssProperty.Color:
                    if (inherits) look.Color = parent.Color;
                    else if (PinHtmlColor.Read(value) is { A: > 0 } color) look.Color = color;
                    break;
                case CssProperty.BackgroundColor:
                case CssProperty.Background:
                    if (ReadBackground(value) is { A: > 0 } background)
                    {
                        if (block) { SetPaper(ref look, background, parent.PaperOwner); look.Highlight = null; }
                        else look.Highlight = Over(background, look.Highlight ?? look.Paper);
                    }
                    break;
                case CssProperty.FontWeight:
                    // Hancom writes the word in quotation marks.
                    Set(ref look, PinRichTextStyle.Bold, inherits ? (parent.Text & PinRichTextStyle.Bold) != 0
                        : value.AsSpan().TrimStart('"').StartsWith("bold", StringComparison.OrdinalIgnoreCase)
                        || int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int weight) && weight >= 600);
                    break;
                case CssProperty.FontStyle:
                    Set(ref look, PinRichTextStyle.Italic, inherits ? (parent.Text & PinRichTextStyle.Italic) != 0
                        : value.AsSpan().TrimStart('"').StartsWith("italic", StringComparison.OrdinalIgnoreCase)
                        || value.StartsWith("oblique", StringComparison.OrdinalIgnoreCase));
                    break;
                case CssProperty.FontSize:
                    // A size of zero hides the gap between inline blocks; the text inside states its own.
                    if (inherits) look.Size = parent.Size;
                    else if (ReadSize(value, parent.Size) is { } size && size >= 1) look.Size = size;
                    break;
                case CssProperty.FontFamily:
                    SetFamily(ref look, value);
                    break;
                case CssProperty.Font:
                    ApplyFont(ref look, value, parent.Size);
                    break;
                case CssProperty.LineHeight:
                    look.LineHeight = inherits ? parent.LineHeight : ReadLineHeight(value);
                    break;
                case CssProperty.TextDecoration:
                    // An ancestor's line runs through its children whatever they say; only the element's own is replaced.
                    look.Text = look.Text & ~(PinRichTextStyle.Underline | PinRichTextStyle.Strikethrough)
                        | parent.Text & (PinRichTextStyle.Underline | PinRichTextStyle.Strikethrough)
                        | (value.Contains("underline", StringComparison.OrdinalIgnoreCase) ? PinRichTextStyle.Underline : 0)
                        | (value.Contains("line-through", StringComparison.OrdinalIgnoreCase) ? PinRichTextStyle.Strikethrough : 0);
                    break;
                case CssProperty.TextAlign:
                    // Excel's own word for "right for numbers"; the cell's align attribute says it to others.
                    if (!value.Equals("general", StringComparison.OrdinalIgnoreCase)) look.Alignment = ReadAlignment(value);
                    break;
                case CssProperty.WhiteSpace:
                    look.WhiteSpace = value switch
                    {
                        _ when value.StartsWith("pre-wrap", StringComparison.OrdinalIgnoreCase)
                            || value.StartsWith("break-spaces", StringComparison.OrdinalIgnoreCase) => HtmlWhiteSpace.PreWrap,
                        _ when value.StartsWith("pre-line", StringComparison.OrdinalIgnoreCase)
                            || value.StartsWith("preserve-breaks", StringComparison.OrdinalIgnoreCase) => HtmlWhiteSpace.PreLine,
                        // white-space-collapse says "preserve" for both pre and pre-wrap.
                        _ when value.StartsWith("preserve", StringComparison.OrdinalIgnoreCase) =>
                            value.Contains("nowrap", StringComparison.OrdinalIgnoreCase) ? HtmlWhiteSpace.Pre : HtmlWhiteSpace.PreWrap,
                        _ when value.StartsWith("pre", StringComparison.OrdinalIgnoreCase) => HtmlWhiteSpace.Pre,
                        _ when inherits => parent.WhiteSpace,
                        _ => HtmlWhiteSpace.Normal,
                    };
                    break;
                case CssProperty.Display:
                    if (value.Equals("none", StringComparison.OrdinalIgnoreCase)) look.IsHidden = true;
                    break;
                case CssProperty.Visibility:
                    if (value.Equals("hidden", StringComparison.OrdinalIgnoreCase) || value.Equals("collapse", StringComparison.OrdinalIgnoreCase)) look.IsHidden = true;
                    break;
                case CssProperty.ListStyle:
                    look.ListStyle = value;
                    break;
                case CssProperty.Margin:
                    ReadMargin(value, look.Size, ref box);
                    break;
                case CssProperty.MarginTop:
                    box.MarginTop = ReadSize(value, look.Size) ?? 0;
                    break;
                case CssProperty.MarginBottom:
                    box.MarginBottom = ReadSize(value, look.Size) ?? 0;
                    break;
                case CssProperty.TextTransform:
                    look.Transform = value.Equals("uppercase", StringComparison.OrdinalIgnoreCase) ? 'U'
                        : value.Equals("lowercase", StringComparison.OrdinalIgnoreCase) ? 'L'
                        : value.Equals("capitalize", StringComparison.OrdinalIgnoreCase) ? 'C' : '\0';
                    break;
                case CssProperty.FontVariant:
                    // Word copies small capitals as capitals.
                    if (value.Contains("small-caps", StringComparison.OrdinalIgnoreCase)) look.Transform = 'U';
                    break;
                case CssProperty.VerticalAlign:
                    if (value.Equals("super", StringComparison.OrdinalIgnoreCase)) look.Text = look.Text & ~PinRichTextStyle.Subscript | PinRichTextStyle.Superscript;
                    else if (value.Equals("sub", StringComparison.OrdinalIgnoreCase)) look.Text = look.Text & ~PinRichTextStyle.Superscript | PinRichTextStyle.Subscript;
                    break;
                case CssProperty.UserSelect:
                    look.IsOptional |= value.Equals("none", StringComparison.OrdinalIgnoreCase);
                    break;
                case CssProperty.MsoList:
                    box.OfficeList = value;
                    break;
                case CssProperty.MsoHide:
                    look.IsHidden |= !value.Equals("none", StringComparison.OrdinalIgnoreCase);
                    break;
                case CssProperty.MsoHighlight:
                    look.IsMarked = true;
                    break;
                case CssProperty.MsoElement:
                    // The notes and comments of a passage stand after it, but are not in its plain text.
                    look.IsHidden |= value.Equals("footnote-list", StringComparison.OrdinalIgnoreCase)
                        || value.Equals("endnote-list", StringComparison.OrdinalIgnoreCase) || value.Equals("comment-list", StringComparison.OrdinalIgnoreCase);
                    break;
                case CssProperty.MsoSpecialCharacter:
                    look.IsHidden |= value.Equals("comment", StringComparison.OrdinalIgnoreCase);
                    break;
                case CssProperty.MsoTabCount:
                    // "1" for a tab, "1 dotted" for one that is filled.
                    look.IsTabLeader = value.Contains(' ', StringComparison.Ordinal);
                    break;
            }
        }
    }

    /// <summary>The side a source chose. "start" and "justify" leave it to the text.</summary>
    internal static PinRichAlignment? ReadAlignment(ReadOnlySpan<char> value) =>
        value.EndsWith("center", StringComparison.OrdinalIgnoreCase) || value.Equals("middle", StringComparison.OrdinalIgnoreCase) ? PinRichAlignment.Center
        : value.EndsWith("right", StringComparison.OrdinalIgnoreCase) || value.Equals("end", StringComparison.OrdinalIgnoreCase) ? PinRichAlignment.Right
        : value.EndsWith("left", StringComparison.OrdinalIgnoreCase) ? PinRichAlignment.Left : null;

    internal static void Set(ref HtmlLook look, PinRichTextStyle style, bool on) =>
        look.Text = on ? look.Text | style : look.Text & ~style;

    internal static void SetPaper(ref HtmlLook look, ThemeColor color, HtmlPaper? outer)
    {
        color = Over(color, look.Paper);
        look.Paper = color;
        look.PaperOwner = new HtmlPaper(color, outer);
    }

    internal static ThemeColor Over(ThemeColor color, ThemeColor? below) =>
        // A translucent colour over an unknown page is worked out once the page's colour is known.
        color.A == 255 || below is not { A: 255 } backdrop ? color : ThemeContrast.Composite(color, backdrop);

    private static ThemeColor? ReadBackground(string value)
    {
        if (PinHtmlColor.Read(value) is { } color) return color;
        // The shorthand can hold a picture and its place beside the colour. The picture is not loaded.
        ReadOnlySpan<char> rest = value;
        while (!rest.IsEmpty)
        {
            int depth = 0, end = 0;
            for (; end < rest.Length; end++)
            {
                if (rest[end] == '(') depth++;
                else if (rest[end] == ')') depth--;
                else if (rest[end] == ' ' && depth <= 0) break;
            }
            if (PinHtmlColor.Read(rest[..end]) is { } part) return part;
            rest = end < rest.Length ? rest[(end + 1)..] : [];
        }
        return null;
    }

    private static double ReadLineHeight(string value)
    {
        if (double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double times)) return -times;
        bool isRelative = value.EndsWith('%') || value.EndsWith("em", StringComparison.OrdinalIgnoreCase) && !value.EndsWith("rem", StringComparison.OrdinalIgnoreCase);
        return isRelative ? -(ReadSize(value, 1) ?? 0) : ReadSize(value, 0) ?? 0;
    }

    private static void ReadMargin(string value, double fontSize, ref HtmlBox box)
    {
        Span<Range> parts = stackalloc Range[5];
        int count = value.AsSpan().Split(parts, ' ', StringSplitOptions.RemoveEmptyEntries);
        if (count == 0) return;
        box.MarginTop = ReadSize(value.AsSpan(parts[0]), fontSize) ?? 0;
        box.MarginBottom = count switch { 1 or 2 => box.MarginTop, _ => ReadSize(value.AsSpan(parts[2]), fontSize) ?? 0 };
    }

    private static void ApplyFont(ref HtmlLook look, string value, double parentSize)
    {
        ReadOnlySpan<char> rest = value;
        while (!rest.IsEmpty)
        {
            rest = rest.TrimStart();
            int end = rest.IndexOf(' ');
            ReadOnlySpan<char> part = end < 0 ? rest : rest[..end];
            int slash = part.IndexOf('/');
            if (part.Length > 0 && (char.IsAsciiDigit(part[0]) || part[0] == '.')
                && ReadSize(slash < 0 ? part : part[..slash], parentSize) is { } size && !part.EndsWith("00"))
            {
                look.Size = size;
                if (end > 0) SetFamily(ref look, rest[end..].Trim().ToString());
                return;
            }
            if (part.Equals("bold", StringComparison.OrdinalIgnoreCase) || part is "600" or "700" or "800" or "900") look.Text |= PinRichTextStyle.Bold;
            if (part.Equals("italic", StringComparison.OrdinalIgnoreCase)) look.Text |= PinRichTextStyle.Italic;
            rest = end < 0 ? [] : rest[(end + 1)..];
        }
    }

    internal static void SetFamily(ref HtmlLook look, string value)
    {
        if (value is "inherit" or "initial" or "unset") return;
        look.Family = value;
        Set(ref look, PinRichTextStyle.Monospace, IsMonospace(value));
        look.IsSymbol = value.Contains("Wingdings", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsMonospace(string families)
    {
        int comma = families.IndexOf(',');
        ReadOnlySpan<char> first = (comma < 0 ? families : families.AsSpan(0, comma)).Trim(" \"'");
        foreach (string name in MonospaceNames)
            if (first.Contains(name, StringComparison.OrdinalIgnoreCase)) return true;
        // The generic name says it for a page, but Excel also writes it after its Korean fonts.
        if (!families.Contains("monospace", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (string name in ProportionalNames)
            if (first.Equals(name, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private static readonly string[] MonospaceNames = ["Consolas", "Courier", "Cascadia", " Mono", "Menlo", "Monaco", "Coding", "Source Code", "Fira Code", "Lucida Console", "코딩"];
    private static readonly string[] ProportionalNames =
        ["맑은 고딕", "Malgun Gothic", "굴림", "Gulim", "돋움", "Dotum", "바탕", "Batang", "궁서", "Gungsuh", "나눔고딕", "NanumGothic", "Arial", "Calibri", "Segoe UI", "Times New Roman"];

    /// <summary>A length in DIP (CSS px). Relative units follow <paramref name="relative"/>.</summary>
    internal static double? ReadSize(ReadOnlySpan<char> value, double relative)
    {
        value = value.Trim();
        int unitStart = value.Length;
        while (unitStart > 0 && (char.IsAsciiLetter(value[unitStart - 1]) || value[unitStart - 1] == '%')) unitStart--;
        ReadOnlySpan<char> unit = value[unitStart..];
        if (unitStart == 0)
        {
            return value switch
            {
                _ when value.Equals("xx-small", StringComparison.OrdinalIgnoreCase) => 9,
                _ when value.Equals("x-small", StringComparison.OrdinalIgnoreCase) => 10,
                _ when value.Equals("small", StringComparison.OrdinalIgnoreCase) => 13,
                _ when value.Equals("medium", StringComparison.OrdinalIgnoreCase) => 16,
                _ when value.Equals("large", StringComparison.OrdinalIgnoreCase) => 18,
                _ when value.Equals("x-large", StringComparison.OrdinalIgnoreCase) => 24,
                _ when value.Equals("xx-large", StringComparison.OrdinalIgnoreCase) => 32,
                _ when value.Equals("smaller", StringComparison.OrdinalIgnoreCase) => relative / 1.2,
                _ when value.Equals("larger", StringComparison.OrdinalIgnoreCase) => relative * 1.2,
                _ => null,
            };
        }
        if (!double.TryParse(value[..unitStart], NumberStyles.Float, CultureInfo.InvariantCulture, out double number)
            || !double.IsFinite(number)) return null;
        double factor = unit switch
        {
            _ when unit.IsEmpty => number == 0 ? 0 : double.NaN,
            _ when unit.Equals("px", StringComparison.OrdinalIgnoreCase) => 1,
            _ when unit.Equals("pt", StringComparison.OrdinalIgnoreCase) => 96.0 / 72,
            _ when unit.Equals("em", StringComparison.OrdinalIgnoreCase) => relative,
            _ when unit.Equals("rem", StringComparison.OrdinalIgnoreCase) => 16,
            _ when unit.Equals("%", StringComparison.Ordinal) => relative / 100,
            _ when unit.Equals("in", StringComparison.OrdinalIgnoreCase) => 96,
            _ when unit.Equals("cm", StringComparison.OrdinalIgnoreCase) => 96 / 2.54,
            _ when unit.Equals("mm", StringComparison.OrdinalIgnoreCase) => 96 / 25.4,
            _ when unit.Equals("pc", StringComparison.OrdinalIgnoreCase) => 16,
            _ => double.NaN,
        };
        double size = number * factor;
        return double.IsFinite(size) && size is >= 0 and <= 2000 ? size : null;
    }
}
