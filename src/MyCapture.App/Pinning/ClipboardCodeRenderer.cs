using MyCapture.App.Themes;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;
using System.Xml.Linq;
using MyCapture.Core.Pin;
using MyCapture.Core.Primitives;

namespace MyCapture.App.Pinning;

/// <summary>Renders a bounded subset of editor HTML as local WPF text, never a web page.</summary>
internal static class ClipboardCodeRenderer
{
    internal const string FontFamilyName = "Consolas";
    internal const double FontSizeDip = TypeScale.Content.CodeText;
    internal const double LineHeightDip = 23;
    internal const int HorizontalPaddingDip = 24;
    internal const int VerticalPaddingDip = 20;

    internal static bool IsCodeHtml(string? html) => html is not null
        && !html.Contains("<table", StringComparison.OrdinalIgnoreCase)
        && (html.Contains("<pre", StringComparison.OrdinalIgnoreCase)
            || html.Contains("<code", StringComparison.OrdinalIgnoreCase)
            || KeepsColumns(html)
            || (html.Contains("monospace", StringComparison.OrdinalIgnoreCase)
                && (html.Contains("white-space: pre", StringComparison.OrdinalIgnoreCase)
                    || html.Contains("white-space:pre", StringComparison.OrdinalIgnoreCase))))
        // An editor writes lines. Paragraphs, lists and headings are a page or an answer with code in it.
        && !ParagraphTags.Any(tag => HasTag(html, tag));

    private static readonly string[] ParagraphTags = ["p", "li", "blockquote", "h1", "h2", "h3", "h4", "h5", "h6"];

    /// <summary>
    /// Whether the style shows text as typed, in lines that do not wrap. <c>pre-wrap</c> and <c>pre-line</c> also keep
    /// the line breaks of chat messages and posts, which are not code.
    /// </summary>
    private static bool KeepsColumns(string css)
    {
        for (int at = 0; (at = css.IndexOf("white-space:", at, StringComparison.OrdinalIgnoreCase)) >= 0;)
        {
            at += "white-space:".Length;
            ReadOnlySpan<char> value = css.AsSpan(at).TrimStart();
            if (value.StartsWith("pre", StringComparison.OrdinalIgnoreCase)
                && (value.Length == 3 || value[3] != '-' && !char.IsAsciiLetter(value[3]))) return true;
        }
        return false;
    }

    private static bool HasTag(string html, string name)
    {
        for (int at = 0; (at = html.IndexOf("<" + name, at, StringComparison.OrdinalIgnoreCase)) >= 0;)
        {
            at += name.Length + 1;
            if (at < html.Length && (html[at] is '>' or '/' || char.IsWhiteSpace(html[at]))) return true;
        }
        return false;
    }

    /// <summary>Whether the element shows its text as code. The names of attributes may be in capitals.</summary>
    private static bool IsCodeElement(XElement element, string tag)
    {
        if (tag is "pre" or "code") return true;
        string? style = element.Attributes().FirstOrDefault(static attribute =>
            attribute.Name.LocalName.Equals("style", StringComparison.OrdinalIgnoreCase))?.Value;
        return style is not null && (KeepsColumns(style)
            || (ReadDeclaration(style, "font-family") is { } families && PinHtmlReader.IsMonospace(families)));
    }

    internal static BitmapSource? TryRender(string originalText, string? html) =>
        TryRender(originalText, html, 1);

    internal static BitmapSource? TryRender(string originalText, string? html, double scale)
    {
        ClipboardTextRenderer.ValidateScale(scale);
        try
        {
            PinCodeDocument? document = TryParse(originalText, html);
            return document is null ? null : Render(document, scale);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Detaches bounded text and colours from the clipboard HTML exactly once.</summary>
    internal static PinCodeDocument? TryParse(string originalText, string? html) =>
        IsCodeHtml(html) ? TryParseEditor(originalText, html!) ?? ReadPageCode(originalText, html) : null;

    /// <summary>The code of a web page, which has more ways than an editor to colour, place and name things.</summary>
    internal static PinCodeDocument? ReadPageCode(string originalText, string? html) =>
        PinHtmlReader.ReadCode(html, originalText, ReadFontFamilies);

    /// <summary>
    /// Code as an editor writes it: one block with its colours and font, and coloured words. Null as soon as the HTML
    /// says something else, so that nothing it says is lost.
    /// </summary>
    private static PinCodeDocument? TryParseEditor(string originalText, string html)
    {
        if (html.Length > 65_536 || originalText.Length > PinCodeDocument.MaxOriginalTextLength) return null;
        try
        {
            int start = html.IndexOf("<!--StartFragment-->", StringComparison.Ordinal);
            int end = html.IndexOf("<!--EndFragment-->", StringComparison.Ordinal);
            string fragment = start >= 0 && end > start
                ? html[(start + "<!--StartFragment-->".Length)..end] : html;
            fragment = fragment.Replace("&nbsp;", "&#160;", StringComparison.Ordinal);
            fragment = Regex.Replace(fragment, "<br\\s*/?>", "<br/>", RegexOptions.IgnoreCase,
                TimeSpan.FromMilliseconds(100));
            using var reader = XmlReader.Create(new StringReader("<root>" + fragment + "</root>"),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 70_000 });
            XElement root = XElement.Load(reader);
            var text = new StringBuilder();
            var colors = new List<PinCodeRun>();
            string foreground = "#DCDCDC";
            string background = "#1E1E1E";
            double? fontSize = null, lineHeight = null;
            string? fontFamily = null;
            bool metricsRead = false, hasPaper = false, hasColor = false, isUnread = false;
            int visitedNodes = 0, shown = 0, code = 0;
            void Visit(XNode node, string? inherited, bool isCode, int depth = 0)
            {
                if (depth > 64 || ++visitedNodes > 4096)
                {
                    throw new FormatException("Clipboard markup exceeds the preview complexity limit.");
                }
                if (node is XText value)
                {
                    string decoded = value.Value.Replace('\u00a0', ' ').Replace("\t", "    ", StringComparison.Ordinal);
                    colors.Add(new PinCodeRun(text.Length, decoded.Length, inherited ?? foreground));
                    text.Append(decoded);
                    int characters = decoded.Count(static character => !char.IsWhiteSpace(character));
                    shown += characters;
                    if (isCode) code += characters;
                    return;
                }
                if (node is not XElement element) return;
                string tag = element.Name.LocalName.ToLowerInvariant();
                if (tag is not ("root" or "div" or "span" or "pre" or "code" or "br")) return;
                if (tag == "br") { text.Append('\n'); return; }
                string style = (string?)element.Attribute("style") ?? "";
                isUnread |= ReadDeclaration(style, "background") is not null;
                if (tag is "div" or "pre" or "code" && ReadColor(style, "background-color", background) is { } fill)
                {
                    hasPaper = true;
                    background = fill;
                    // A browser can provide just the paper colour, leaving text to the reader.
                    uint rgb = uint.Parse(fill.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    foreground = (rgb >> 16) * 299 + ((rgb >> 8) & 255) * 587 + (rgb & 255) * 114 > 128000
                        ? "#202020" : "#DCDCDC";
                }
                string? own = ReadColor(style, "color", background);
                hasColor |= own is not null;
                isUnread |= own is null && ReadDeclaration(style, "color") is not null;
                string? color = own ?? inherited;
                isCode = isCode || IsCodeElement(element, tag);
                // The editor's block names its font once, on the outermost element that sets one.
                if (!metricsRead && tag is ("div" or "pre" or "code") && ReadDeclaration(style, "font-size") is not null)
                {
                    metricsRead = true;
                    (fontSize, lineHeight, fontFamily) = ReadMetrics(style);
                }
                foreach (XNode child in element.Nodes()) Visit(child, color, isCode, depth + 1);
                if (tag == "div" && text.Length > 0 && text[^1] != '\n') text.Append('\n');
            }
            Visit(root, null, isCode: false);
            // A sentence that names a command is not code. Colours say little without the paper they were chosen for.
            if (code * 10 < shown * 9 || isUnread || hasColor && !hasPaper) return null;
            string preview = text.ToString().TrimEnd('\r', '\n');
            // Markup must describe the Unicode payload. Hidden/script text cannot replace it.
            static string Compact(string value) => string.Concat(value.Where(static c => !char.IsWhiteSpace(c)));
            if (preview.Length == 0 || Compact(preview) != Compact(originalText)) return null;
            // A page can start its lines with styles, which are not read here.
            if (CountLines(preview) < CountLines(originalText)) return null;
            var runs = new List<PinCodeRun>(colors.Count);
            foreach (var run in colors)
            {
                int length = Math.Min(run.Length, preview.Length - run.Start);
                if (length > 0) runs.Add(run with { Length = length });
            }
            return new PinCodeDocument(preview, Array.AsReadOnly(runs.ToArray()), background, foreground)
            {
                FontSizeDip = fontSize,
                LineHeightDip = lineHeight,
                FontFamily = fontFamily,
            };
        }
        catch (Exception ex) when (ex is XmlException or ArgumentException or InvalidOperationException or FormatException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static int CountLines(string text) => text.AsSpan().Trim().Count('\n');

    internal static BitmapSource Render(PinCodeDocument document, double scale = 1)
    {
        ArgumentNullException.ThrowIfNull(document);
        ClipboardTextRenderer.ValidateScale(scale);
        if (!document.IsValid())
        {
            throw new ArgumentException("The code document is invalid.", nameof(document));
        }
        document = WithWholeSyllables(document);
        var typeface = new Typeface(FontFamilyFor(document), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        // No picture is tall enough for more lines than these.
        int length = EndOfLines(document.DisplayText, 0, (int)Math.Ceiling(852 / LineHeightFor(document)) + 2);
        FormattedText formatted = Format(document, typeface, 0, length);
        // Measure one extra line because wrapping and editor line height decide the actual cut.
        formatted.MaxTextHeight = 852 + LineHeightFor(document);
        FormattedText? continuation = null;
        if (formatted.Height > 852)
        {
            formatted.MaxTextHeight = 820;
            continuation = new FormattedText(UiText.Get("Pin_MarkdownContinued"), UiText.Culture, FlowDirection.LeftToRight,
                new Typeface(SystemFonts.MessageFontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                TypeScale.Content.MarkdownFallback, ColorBrush(document.Foreground), 1);
        }
        double textWidth = Math.Max(formatted.WidthIncludingTrailingWhitespace, continuation?.Width ?? 0);
        int width = Math.Clamp((int)Math.Ceiling(textWidth) + (2 * HorizontalPaddingDip), 240, 1200);
        int height = Math.Clamp((int)Math.Ceiling(formatted.Height) + (2 * VerticalPaddingDip) + (continuation is null ? 0 : 32), 80, 900);
        scale = ClipboardTextRenderer.BoundedScale(width, height, scale);
        var visual = new DrawingVisual();
        using (DrawingContext drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(ColorBrush(document.Background), null, ClipboardTextRenderer.PixelBounds(width, height, scale));
            var origin = new Point(HorizontalPaddingDip, VerticalPaddingDip);
            if (document.Marks is { Count: > 0 } marks)
            {
                List<Line> lines = Lines(document, typeface, origin, formatted.Height);
                foreach (PinCodeMark mark in marks) DrawMark(drawing, mark, lines, width, scale);
            }
            drawing.DrawText(formatted, origin);
            if (continuation is not null)
                drawing.DrawText(continuation, new Point(HorizontalPaddingDip, height - VerticalPaddingDip - continuation.Height));
        }
        return ClipboardTextRenderer.RenderFrozen(visual, width, height, scale);
    }

    /// <summary>The code as <see cref="HangulText"/> composes it, with its colours on the same words.</summary>
    private static PinCodeDocument WithWholeSyllables(PinCodeDocument document)
    {
        string text = document.DisplayText, composed = HangulText.Compose(text);
        if (composed.Length == text.Length) return document;
        int[] places = new int[text.Length + 1];
        for (int index = 0, place = 0; index < text.Length; place++)
        {
            int letters = Math.Max(1, HangulText.SyllableAt(text, index, out _));
            Array.Fill(places, place, index, letters);
            index += letters;
        }
        places[^1] = composed.Length;
        return document with
        {
            DisplayText = composed,
            Runs = [.. document.Runs.Select(run => run with { Start = places[run.Start], Length = LengthOf(run.Start, run.Length) }).Where(static run => run.Length > 0)],
            Marks = document.Marks is null ? null
                : [.. document.Marks.Select(mark => mark with { Start = places[mark.Start], Length = LengthOf(mark.Start, mark.Length) }).Where(static mark => mark.Length > 0)],
        };

        int LengthOf(int start, int length) => places[start + length] - places[start];
    }

    /// <summary>The characters of the code from <paramref name="start"/> to <paramref name="end"/> in their colours.</summary>
    /// <remarks>
    /// Ideal DIP metrics preserve the original wrapping and trimming at every target DPI.
    /// The drawing retains vector glyphs until RenderTargetBitmap rasterises them.
    /// </remarks>
    private static FormattedText Format(PinCodeDocument document, Typeface typeface, int start, int end)
    {
        var text = new FormattedText(document.DisplayText[start..end], CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            typeface, FontSizeFor(document), ColorBrush(document.Foreground), 1)
        { MaxTextWidth = 1152, LineHeight = LineHeightFor(document), Trimming = TextTrimming.CharacterEllipsis };
        foreach (PinCodeRun run in document.Runs)
        {
            if (run.Start >= end) break;
            int from = Math.Max(start, run.Start), to = Math.Min(end, run.Start + run.Length);
            if (from < to) text.SetForegroundBrush(ColorBrush(run.Color), from - start, to - from);
        }
        Keycaps.Show(text);
        return text;
    }

    private static int EndOfLines(string text, int start, int count)
    {
        for (; count > 0 && start < text.Length; count--)
            start = text.IndexOf('\n', start) is >= 0 and var end ? end + 1 : text.Length;
        return start;
    }

    /// <summary>A line of the code, which can be more than one line of the picture.</summary>
    private readonly record struct Line(int Start, int End, Point Origin, FormattedText Text);

    /// <summary>The lines in the first <paramref name="height"/> of the text.</summary>
    /// <remarks>A FormattedText lays out all of its lines for each shape it is asked for, so here each line is a text of its own.</remarks>
    private static List<Line> Lines(PinCodeDocument document, Typeface typeface, Point origin, double height)
    {
        // The sums of the line heights can differ in their last digit.
        double bottom = origin.Y + height + 0.01;
        var lines = new List<Line>();
        for (int start = 0; start < document.DisplayText.Length && bottom - origin.Y > 0.02;)
        {
            int end = EndOfLines(document.DisplayText, start, 1);
            FormattedText text = Format(document, typeface, start, end);
            text.MaxTextHeight = bottom - origin.Y;
            lines.Add(new Line(start, end, origin, text));
            origin.Y += text.Height;
            start = end;
        }
        return lines;
    }

    private static void DrawMark(DrawingContext drawing, PinCodeMark mark, List<Line> lines, int width, double scale)
    {
        Geometry? words = null;
        foreach (Line line in lines)
        {
            int start = Math.Max(mark.Start, line.Start), end = Math.Min(mark.Start + mark.Length, line.End);
            if (start >= end || line.Text.BuildHighlightGeometry(line.Origin, start - line.Start, end - start) is not { } part) continue;
            words = words is null ? part : Geometry.Combine(words, part, GeometryCombineMode.Union, null);
        }
        // Nothing for lines below the cut.
        if (words is null || words.Bounds.IsEmpty) return;
        if (!mark.IsLine)
        {
            drawing.DrawGeometry(ColorBrush(mark.Color), null, words);
            return;
        }
        double top = Math.Round(words.Bounds.Top * scale) / scale, bottom = Math.Round(words.Bounds.Bottom * scale) / scale;
        drawing.DrawRectangle(ColorBrush(mark.Color), null, new Rect(0, top, width, Math.Max(0, bottom - top)));
    }

    private static Brush ColorBrush(string value)
    {
        uint rgb = uint.Parse(value.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }

    /// <summary>The font size the pin draws <paramref name="document"/> with: its source's, or the default.</summary>
    internal static double FontSizeFor(PinCodeDocument? document) => document?.FontSizeDip ?? FontSizeDip;

    /// <summary>The line height the pin draws <paramref name="document"/> with: its source's, or the default.</summary>
    internal static double LineHeightFor(PinCodeDocument? document) => document?.LineHeightDip ?? LineHeightDip;

    /// <summary>
    /// The source's installed families first, then the default code font, as one WPF fallback list.
    /// </summary>
    internal static FontFamily FontFamilyFor(PinCodeDocument? document) =>
        document?.FontFamily is { } families && PinCodeDocument.IsFontFamilyList(families)
            ? new FontFamily(families + ", " + FontFamilyName)
            : new FontFamily(FontFamilyName);

    /// <summary>
    /// Reads an editor's font size, line height and family from one CSS declaration list. CSS
    /// px are DIP and pt are 96/72 DIP. A size outside <see cref="PinCodeDocument.MinFontSizeDip"/>
    /// to <see cref="PinCodeDocument.MaxFontSizeDip"/>, or in any other unit, keeps every default.
    /// A missing or unusable line height follows the size at a typical editor spacing.
    /// </summary>
    internal static (double? FontSize, double? LineHeight, string? FontFamily) ReadMetrics(string style)
    {
        double? size = ReadLength(ReadDeclaration(style, "font-size"));
        if (size is not { } fontSize || fontSize < PinCodeDocument.MinFontSizeDip || fontSize > PinCodeDocument.MaxFontSizeDip)
            return (null, null, null);
        string? lineValue = ReadDeclaration(style, "line-height");
        double? line = ReadLength(lineValue);
        if (line is null && lineValue is not null
            && double.TryParse(lineValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double factor)
            && double.IsFinite(factor) && factor > 0)
        {
            line = fontSize * factor;
        }
        if (line is not { } lineHeight || lineHeight < fontSize
            || lineHeight < PinCodeDocument.MinLineHeightDip || lineHeight > PinCodeDocument.MaxLineHeightDip)
        {
            line = Math.Clamp(Math.Round(fontSize * DefaultLineSpacing), PinCodeDocument.MinLineHeightDip, PinCodeDocument.MaxLineHeightDip);
        }
        return (fontSize, line, ReadFontFamilies(ReadDeclaration(style, "font-family")));
    }

    // VS Code's default editor line height for a 14 px font is 19 px.
    private const double DefaultLineSpacing = 1.35;

    private static readonly string[] GenericFamilies =
    [
        "monospace", "serif", "sans-serif", "cursive", "fantasy", "system-ui", "ui-monospace",
        "ui-serif", "ui-sans-serif", "ui-rounded", "emoji", "math", "fangsong", "inherit", "initial",
        "unset", "revert", "-apple-system", "blinkmacsystemfont",
    ];

    /// <summary>Plain family names from a CSS font-family list, without generic or unsafe entries.</summary>
    internal static string? ReadFontFamilies(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var families = new List<string>();
        foreach (string entry in value.Split(','))
        {
            string name = entry.Trim().Trim('"', '\'').Trim();
            if (name.Length is 0 or > 64 || GenericFamilies.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            if (name.Equals(FontFamilyName, StringComparison.OrdinalIgnoreCase)) break;
            if (!PinCodeDocument.IsFontFamilyList(name) || families.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            families.Add(name);
            if (families.Count == 4) break;
        }
        string joined = string.Join(", ", families);
        return families.Count == 0 || joined.Length > PinCodeDocument.MaxFontFamilyLength - FontFamilyName.Length - 2
            ? null : joined;
    }

    private static double? ReadLength(string? value)
    {
        if (value is null) return null;
        double unit;
        string number;
        if (value.EndsWith("px", StringComparison.OrdinalIgnoreCase)) { unit = 1; number = value[..^2]; }
        else if (value.EndsWith("pt", StringComparison.OrdinalIgnoreCase)) { unit = 96.0 / 72.0; number = value[..^2]; }
        else return null;
        return double.TryParse(number.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double length)
               && double.IsFinite(length) && length > 0
            ? length * unit : null;
    }

    private static string? ReadDeclaration(string style, string property)
    {
        foreach (string declaration in style.Split(';'))
        {
            string[] pair = declaration.Split(':', 2);
            if (pair.Length == 2 && pair[0].Trim().Equals(property, StringComparison.OrdinalIgnoreCase))
            {
                string value = pair[1].Trim();
                if (value.EndsWith("!important", StringComparison.OrdinalIgnoreCase)) value = value[..^"!important".Length].Trim();
                return value.Length == 0 ? null : value;
            }
        }
        return null;
    }

    private static string? ReadColor(string style, string property, string backdrop)
    {
        string? value = ReadDeclaration(style, property);
        if (value is null) return null;
        if (value.Length == 7 && value[0] == '#' && uint.TryParse(value.AsSpan(1),
                NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint rgb))
            return $"#{rgb:X6}";

        int prefix = value.StartsWith("rgb(", StringComparison.OrdinalIgnoreCase) ? 4
            : value.StartsWith("rgba(", StringComparison.OrdinalIgnoreCase) ? 5 : 0;
        if (prefix == 0 || !value.EndsWith(')') || value.Length > 128) return null;
        string channels = value[prefix..^1];
        string[] parts;
        if (channels.Contains(','))
        {
            parts = channels.Split(',', StringSplitOptions.TrimEntries);
        }
        else
        {
            string[] pair = channels.Split('/');
            parts = pair[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3 || pair.Length > 2) return null;
            if (pair.Length == 2) parts = [.. parts, pair[1].Trim()];
        }

        if (parts.Length is not (3 or 4)) return null;
        Span<double> rgba = stackalloc double[] { 0, 0, 0, 1 };
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            bool percent = part.EndsWith('%');
            double limit = i == 3 ? 1 : 255;
            if (!double.TryParse(percent ? part[..^1] : part, NumberStyles.Float, CultureInfo.InvariantCulture, out double number)
                || !double.IsFinite(number) || number < 0 || number > (percent ? 100 : limit)) return null;
            rgba[i] = percent ? number * limit / 100 : number;
        }

        // Persist an opaque #RRGGBB run. F2, zoom rendering and session restore all use that same colour.
        int result = 0;
        for (int i = 0; i < 3; i++)
        {
            int under = int.Parse(backdrop.AsSpan(1 + i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            result = (result << 8) | (int)Math.Round(rgba[i] * rgba[3] + under * (1 - rgba[3]), MidpointRounding.AwayFromZero);
        }
        return $"#{result:X6}";
    }
}
