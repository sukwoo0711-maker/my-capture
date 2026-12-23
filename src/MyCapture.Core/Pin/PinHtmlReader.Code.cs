using System.Text;
using MyCapture.Core.Themes;

namespace MyCapture.Core.Pin;

public sealed partial class PinHtmlReader
{
    /// <summary>An editor's usual spacing of lines, for a source that states none.</summary>
    private const double CodeLineSpacing = 1.35;

    /// <summary>
    /// A copy of nothing but code, in the colours its page shows it in. Null when there is more than code, when the HTML
    /// cannot be read, and when it says nothing about colours.
    /// </summary>
    /// <param name="chooseFonts">Turns the source's list of fonts into the pin's, or into null for the pin's own.</param>
    public static PinCodeDocument? ReadCode(string? html, string plainText, Func<string?, string?> chooseFonts)
    {
        ArgumentNullException.ThrowIfNull(plainText);
        ArgumentNullException.ThrowIfNull(chooseFonts);
        if (string.IsNullOrEmpty(html) || html.Length > PinRichDocument.MaxHtmlLength
            || plainText.Length > PinCodeDocument.MaxOriginalTextLength || string.IsNullOrWhiteSpace(plainText)) return null;
        var reader = new PinHtmlReader(html, isSecondReading: false);
        reader.ReadMarkup();
        PinCodeDocument? code = reader._failed ? null : reader.CreateCode(plainText, chooseFonts);
        return code?.IsValid() == true ? code : null;
    }

    private PinCodeDocument? CreateCode(string plainText, Func<string?, string?> chooseFonts)
    {
        TrimBlank(_root);
        if (_root.Exists(static block => block.Table is not null) || !KeepPlainTextOnly(plainText)) return null;
        var runs = new List<(SourceRun Run, ThemeColor? Paper)>();
        var lineHeights = new Dictionary<double, int>();
        int all = 0, code = 0;
        bool hasColor = false;
        foreach (SourceBlock block in _root)
        {
            foreach (SourceRun run in block.Runs)
            {
                int length = CountShown(run.Text);
                if (length == 0 || run.Start < 0) continue;
                runs.Add((run, block.Paper));
                all += length;
                if (block.Kind == PinRichBlockKind.Code || (run.Look.Text & PinRichTextStyle.Monospace) != 0) code += length;
                hasColor |= (run.Look.Color ?? run.Look.Highlight ?? block.Paper) is not null;
                Add(lineHeights, block.LineHeight, length);
            }
        }
        // A sentence that names a command is not code.
        if (!hasColor || code * 10 < all * 9) return null;

        Page page = ReadPage(chooseFonts, ofCode: true);
        double? size = page.Size is >= PinCodeDocument.MinFontSizeDip and <= PinCodeDocument.MaxFontSizeDip ? page.Size : null;
        double lineHeight = Most(lineHeights, 0);
        if (lineHeight < 0) lineHeight *= -page.Size;
        if (lineHeight < page.Size || lineHeight is < PinCodeDocument.MinLineHeightDip or > PinCodeDocument.MaxLineHeightDip)
            lineHeight = Math.Max(PinCodeDocument.MinLineHeightDip, Math.Round(page.Size * CodeLineSpacing));
        (string text, List<PinCodeRun> colors, List<PinCodeMark> marks) = ColorText(plainText, runs, page);
        return new PinCodeDocument(text, colors, Hex(page.Background), Hex(page.Foreground))
        {
            Marks = marks.Count > 0 ? marks : null,
            FontSizeDip = size,
            LineHeightDip = size is null ? null : Math.Round(lineHeight, 2),
            FontFamily = size is null ? null : page.Family,
        };
    }

    /// <summary>The colour of the innermost block that holds all of the text.</summary>
    private ThemeColor? CommonPaper()
    {
        HtmlPaper? common = null;
        bool isFirst = true;
        foreach (SourceBlock block in _root)
        {
            if (block.IsBlank) continue;
            if (isFirst) common = block.PaperOwner;
            isFirst = false;
            while (common is not null && !common.Holds(block.PaperOwner)) common = common.Outer;
        }
        return common?.Color;
    }

    /// <summary>
    /// The plain text in the colours of the markup. It has the lines and the indentation as they were shown, which the
    /// markup may only place with styles.
    /// </summary>
    private static (string Text, List<PinCodeRun> Colors, List<PinCodeMark> Marks) ColorText(
        string plainText, List<(SourceRun Run, ThemeColor? Paper)> runs, Page page)
    {
        int end = plainText.AsSpan().TrimEnd().Length;
        // Empty lines before the code go; the indentation of its first line stays.
        int index = plainText.AsSpan(0, end).IndexOfAnyExcept(" \t\r\n\u00A0");
        while (index > 0 && plainText[index - 1] is not ('\r' or '\n')) index--;
        var text = new StringBuilder(end - index);
        var colors = new List<PinCodeRun>();
        var papers = new LinePapers(page.Background);
        string color = Hex(page.Foreground);
        ThemeColor paper = page.Background, behind = paper;
        int start = 0, next = 0;
        void Finish()
        {
            if (text.Length > start) colors.Add(new PinCodeRun(start, text.Length - start, color));
            start = text.Length;
        }
        for (; index < end; index++)
        {
            for (; next < runs.Count && runs[next].Run.Start <= index; next++)
            {
                RunLook look = runs[next].Run.Look;
                paper = PaperOf(runs[next].Paper, page);
                behind = Behind(look, runs[next].Paper, page);
                string own = CodeColor(look, behind, page);
                if (own == color) continue;
                Finish();
                color = own;
            }
            char character = plainText[index];
            switch (character)
            {
                case '\r' when index + 1 < end && plainText[index + 1] == '\n':
                    break;
                case '\r' or '\n':
                    papers.EndLine(text.Length);
                    text.Append('\n');
                    break;
                case '\t':
                    text.Append(' ', 4);
                    break;
                case ' ' or '\u00A0':
                    text.Append(' ');
                    break;
                default:
                    papers.Add(text.Length, paper, behind);
                    text.Append(character);
                    break;
            }
        }
        Finish();
        papers.EndLine(text.Length);
        return (text.ToString(), colors, papers.ToMarks());
    }

    /// <summary>Tells the lines that stand on a colour of their own from words that do.</summary>
    private sealed class LinePapers(ThemeColor page)
    {
        private readonly List<(int Start, int End, ThemeColor? Color)> _lines = [];
        private readonly List<PinCodeMark> _words = [];
        // The words of the line so far that share what is behind them, with the paper of their block.
        private readonly List<(int Start, int End, ThemeColor Paper, ThemeColor Behind)> _parts = [];
        private int _lineStart;

        internal void Add(int position, ThemeColor paper, ThemeColor behind)
        {
            if (_parts.Count > 0 && _parts[^1] is var last && last.Paper == paper && last.Behind == behind) _parts[^1] = last with { End = position + 1 };
            else _parts.Add((position, position + 1, paper, behind));
        }

        internal void EndLine(int end)
        {
            ThemeColor? line = _parts.Count == 0 ? null
                : _parts.TrueForAll(part => part.Behind == _parts[0].Behind) ? _parts[0].Behind
                : _parts.TrueForAll(part => part.Paper == _parts[0].Paper) ? _parts[0].Paper : page;
            foreach ((int start, int stop, _, ThemeColor behind) in _parts)
                if (behind != line) _words.Add(new PinCodeMark(start, stop - start, Hex(behind), IsLine: false));
            _lines.Add((_lineStart, end, line));
            _lineStart = end + 1;
            _parts.Clear();
        }

        internal List<PinCodeMark> ToMarks()
        {
            var marks = new List<PinCodeMark>();
            for (int first = 0; first < _lines.Count; first++)
            {
                if (_lines[first].Color is not { } color || color == page) continue;
                // An empty line has no text to say what is behind it; between two lines of one colour it has theirs.
                int last = first;
                for (int line = first + 1; line < _lines.Count && (_lines[line].Color is null || _lines[line].Color == color); line++)
                    if (_lines[line].Color is not null) last = line;
                marks.Add(new PinCodeMark(_lines[first].Start, _lines[last].End - _lines[first].Start, Hex(color), IsLine: true));
                first = last;
            }
            marks.AddRange(_words);
            return marks;
        }
    }

    /// <summary>The colour of a part of the code, or one that can be read where its own cannot be told from what is behind it.</summary>
    private static string CodeColor(in RunLook look, ThemeColor behind, Page page)
    {
        ThemeColor color = look.Color is { } own ? Opaque(own, behind) : page.Foreground;
        if (ThemeContrast.Ratio(color, behind) < LeastContrast(page.HasPaper, PinRichBlockKind.Paragraph))
            color = ThemeContrast.Ratio(page.Foreground, behind) >= ReadableContrast ? page.Foreground
                : ThemeContrast.Ratio(White, behind) >= ReadableContrast ? White : Black;
        return Hex(color);
    }
}
