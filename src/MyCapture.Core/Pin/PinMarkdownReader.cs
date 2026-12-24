using System.Text;

namespace MyCapture.Core.Pin;

/// <summary>
/// Reads Markdown the way GitHub shows it, apart from what would make a copied text differ from its source: the lines of
/// a paragraph stay lines, the numbers of a list stay the ones that are written, and names, paths and formulas that only
/// look like markup keep their characters.
/// </summary>
/// <remarks>The time is in proportion to the length of the text. Nothing is loaded, run or opened.</remarks>
public static partial class PinMarkdownReader
{
    /// <summary>How deep lists and quotations nest; what is deeper is text.</summary>
    private const int MaxDepth = PinRichDocument.MaxDepth;
    private const int MaxFrontMatterLines = 100;
    private const int MaxLooseCodeLines = 400;

    public static IReadOnlyList<PinMarkdownBlock> Read(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new BlockReader(source).Document();
    }

    /// <param name="Start">Where the text of the line begins, after the markers of the lists and quotations around it.</param>
    /// <param name="First">Its first character that is no space, or <paramref name="End"/> for an empty line.</param>
    /// <param name="Next">Where the next line begins.</param>
    /// <param name="Indent">The columns before <paramref name="First"/>.</param>
    private readonly record struct Line(int Start, int First, int End, int Next, int Indent)
    {
        internal bool IsEmpty => First >= End;
    }

    /// <param name="Number">The number of the item, or -1 for a bullet.</param>
    /// <param name="Content">Where the text of the item begins.</param>
    /// <param name="Column">The columns before <paramref name="Content"/>.</param>
    private readonly record struct Marker(char Mark, int Number, int Indent, int Content, int Column, bool IsEmpty);

    private readonly record struct Fence(char Mark, int Length, int Indent, string Language);

    private sealed partial class BlockReader
    {
        private readonly string _source;
        private readonly Line[] _lines;
        private (int From, int End) _comment = (0, -1);

        internal BlockReader(string source)
        {
            _source = source;
            var lines = new List<Line>();
            for (int start = source.StartsWith('\uFEFF') ? 1 : 0; start < source.Length;)
            {
                int length = source.AsSpan(start).IndexOfAny('\r', '\n');
                int end = length < 0 ? source.Length : start + length;
                int next = Math.Min(source.Length, end + 1);
                if (next < source.Length && source[end] == '\r' && source[next] == '\n') next++;
                lines.Add(LineFrom(start, end, next, 0));
                start = next;
            }
            _lines = [.. lines];
        }

        /// <summary>The text of a line without the space around it.</summary>
        private ReadOnlySpan<char> ShownOf(Line line) => _source.AsSpan(line.First, line.End - line.First).TrimEnd();

        private Line LineFrom(int start, int end, int next, int column)
        {
            int first = start;
            for (; first < end && _source[first] is ' ' or '\t'; first++) column += Columns(_source[first]);
            return new Line(start, _source.AsSpan(first, end - first).IsWhiteSpace() ? end : first, end, next, column);
        }

        private static int Columns(char space) => space == '\t' ? 4 : 1;

        internal List<PinMarkdownBlock> Document()
        {
            if (FrontMatterEnd() is not (> 0 and var end)) return Blocks(0, _lines.Length, 0);
            return [new PinMarkdownCode("yaml", CodeBetween(1, end, 0)), .. Blocks(end + 1, _lines.Length, 0)];
        }

        /// <summary>The line that ends the settings some documents begin with, whose last one would read as a heading.</summary>
        private int FrontMatterEnd()
        {
            if (_lines.Length < 3 || ShownOf(_lines[0]) is not "---") return -1;
            ReadOnlySpan<char> first = ShownOf(_lines[1]);
            int name = first.IndexOfAnyExcept(NameCharacters);
            if (name <= 0 || first[name] != ':') return -1;
            for (int line = 2; line < Math.Min(_lines.Length, MaxFrontMatterLines); line++)
                if (ShownOf(_lines[line]) is "---" or "...") return line;
            return -1;
        }

        /// <param name="isItem">The first line follows the marker of an item, where another marker is text: "12. 24." is a date.</param>
        private List<PinMarkdownBlock> Blocks(int at, int to, int depth, bool isItem = false)
        {
            var blocks = new List<PinMarkdownBlock>();
            for (int from = at; at < to;)
            {
                if (_lines[at].IsEmpty) at++;
                else if (PassesComment(ref at, to)) { }
                else if (FenceAt(at, depth) is { } fence) blocks.Add(ReadCode(ref at, to, fence));
                else if (IsRule(at)) { blocks.Add(new PinMarkdownRule()); at++; }
                else if (HeadingAt(at, depth) is > 0 and var level) { blocks.Add(new PinMarkdownText(Runs(HeadingText(at)), level)); at++; }
                else if (ColumnsAt(at, to) is { } columns) blocks.Add(ReadTable(ref at, to, columns));
                else if (depth < MaxDepth && IsQuote(at)) blocks.Add(ReadQuote(ref at, to, depth));
                else if (depth < MaxDepth && !(isItem && at == from) && StartsList(at, to)) blocks.Add(ReadList(ref at, to, depth));
                else blocks.Add(ReadParagraph(ref at, to, depth));
            }
            return blocks;
        }

        private PinMarkdownText ReadParagraph(ref int at, int to, int depth)
        {
            int start = at++;
            if (at < to && UnderlineAt(at, depth) is > 0 and var level && !(level == 2 && EndsSentence(start)))
            {
                at++;
                return new PinMarkdownText(Runs(TextBetween(start, start + 1, depth).Trim()), level);
            }
            while (at < to && !_lines[at].IsEmpty && !StartsBlock(at, to, depth)) at++;
            return new PinMarkdownText(Runs(TextBetween(start, at, depth)));
        }

        private bool StartsBlock(int at, int to, int depth) => FenceAt(at, depth) is not null || IsRule(at) || HeadingAt(at, depth) > 0
            || ColumnsAt(at, to) is not null || (depth < MaxDepth && (IsQuote(at) || MarkerAt(at) is { IsEmpty: false })) || CommentEnd(at, to) > 0;

        private string TextBetween(int from, int to, int depth)
        {
            var text = new StringBuilder();
            for (int line = from; line < to; line++)
            {
                if (line > from) text.Append('\n');
                ReadOnlySpan<char> shown = _source.AsSpan()[(depth == 0 ? _lines[line].Start : _lines[line].First).._lines[line].End].TrimEnd();
                text.Append(line + 1 < to && EndsWithBreak(shown) ? shown[..^1] : shown);
            }
            return text.ToString();
        }

        /// <summary>Whether the line ends with the backslash that breaks it, and not with that of a folder.</summary>
        private static bool EndsWithBreak(ReadOnlySpan<char> line)
        {
            if (line is not [.., '\\']) return false;
            ReadOnlySpan<char> word = line[(line.LastIndexOfAny(' ', '\t') + 1)..^1];
            if (word is [_, ':']) return false;
            while (word.IndexOf('\\') is >= 0 and var slash)
            {
                word = word[(slash + 1)..];
                if (!word.IsEmpty && char.IsLetterOrDigit(word[0])) return false;
            }
            return true;
        }

        /// <summary>The level of the heading the line above it is for, which a line of its own under a sentence is not.</summary>
        private int UnderlineAt(int at, int depth)
        {
            ReadOnlySpan<char> text = ShownOf(_lines[at]);
            if (text.IsEmpty || (depth == 0 && _lines[at].Indent > 3) || text.ContainsAnyExcept(text[0])) return 0;
            return text[0] == '=' && text.Length > 1 ? 1 : text[0] == '-' && text.Length > 2 ? 2 : 0;
        }

        private bool EndsSentence(int line) => ShownOf(_lines[line]) is [.., '.' or ',' or ':' or ';' or '。'];

        private int HeadingAt(int at, int depth)
        {
            ReadOnlySpan<char> text = ShownOf(_lines[at]);
            if (text is not ['#', ..] || (depth == 0 && _lines[at].Indent > 3)) return 0;
            int level = text.IndexOfAnyExcept('#');
            return level is >= 1 and <= 6 && char.IsWhiteSpace(text[level]) ? level : 0;
        }

        private ReadOnlySpan<char> HeadingText(int at)
        {
            ReadOnlySpan<char> text = ShownOf(_lines[at]).TrimStart('#').TrimStart();
            // The marks after the text only frame it, unless they are a part of its last word.
            ReadOnlySpan<char> framed = text.TrimEnd('#');
            return framed is [.., ' ' or '\t'] ? framed.TrimEnd() : text;
        }

        private bool IsRule(int at)
        {
            ReadOnlySpan<char> text = ShownOf(_lines[at]);
            return text is ['-' or '*' or '_', _, .., _] && !text.ContainsAnyExcept(text[0], ' ', '\t') && text.Count(text[0]) >= 3;
        }

        private Fence? FenceAt(int at, int depth)
        {
            ReadOnlySpan<char> all = ShownOf(_lines[at]);
            if (all is not ['`' or '~', ..] || (depth == 0 && _lines[at].Indent > 3)) return null;
            int length = all.IndexOfAnyExcept(all[0]);
            if (length < 0) length = all.Length;
            ReadOnlySpan<char> name = all[length..].TrimStart();
            // Marks around a part of a line do not start a block.
            if (length < 3 || (all[0] == '`' && name.Contains('`'))) return null;
            int end = name.IndexOfAny(' ', '\t');
            return new Fence(all[0], length, _lines[at].Indent, (end < 0 ? name : name[..end]).ToString().ToLowerInvariant());
        }

        private bool Closes(int at, Fence fence) => FenceAt(at, MaxDepth) is { Language: "" } closing
            && closing.Mark == fence.Mark && closing.Length >= fence.Length && closing.Indent <= fence.Indent + 3;

        /// <summary>The line of the fence that ends the code, or <paramref name="to"/> for code that nothing ends.</summary>
        private int CodeEnd(int at, int to, Fence fence)
        {
            while (at < to && !Closes(at, fence)) at++;
            return at;
        }

        private PinMarkdownCode ReadCode(ref int at, int to, Fence fence)
        {
            int start = at + 1, end = CodeEnd(start, to, fence);
            at = Math.Min(to, end + 1);
            return new PinMarkdownCode(fence.Language, CodeBetween(start, end, fence.Indent));
        }

        private string CodeBetween(int from, int to, int indent)
        {
            var code = new StringBuilder();
            for (int index = from; index < to; index++)
            {
                Line line = _lines[index];
                int start = line.Start, column = 0;
                for (; column < indent && start < line.End && _source[start] is ' ' or '\t'; start++) column += Columns(_source[start]);
                if (column > indent) code.Append(' ', column - indent);
                code.Append(_source, start, line.Next - start);
            }
            return code.ToString();
        }

        /// <summary>Passes a comment, which is not a part of the text.</summary>
        private bool PassesComment(ref int at, int to)
        {
            if (CommentEnd(at, to) is not (> 0 and var end)) return false;
            while (_lines[at].End < end) at++;
            _lines[at] = LineFrom(end, _lines[at].End, _lines[at].Next, 0);
            return true;
        }

        private int CommentEnd(int at, int to)
        {
            Line line = _lines[at];
            if (!ShownOf(line).StartsWith("<!--")) return -1;
            if (line.First < _comment.From || line.First > _comment.End)
            {
                int found = _source.IndexOf("-->", line.First + 4, StringComparison.Ordinal);
                _comment = (line.First, found < 0 ? int.MaxValue - 3 : found);
            }
            return _comment.End + 3 <= _lines[to - 1].End ? _comment.End + 3 : -1;
        }

        private bool IsQuote(int at) => ShownOf(_lines[at]) is ['>', ..];

        private PinMarkdownQuote ReadQuote(ref int at, int to, int depth)
        {
            int start = at;
            for (; at < to && IsQuote(at); at++)
            {
                Line line = _lines[at];
                int text = line.First + 1;
                if (text < line.End && _source[text] == ' ') text++;
                _lines[at] = LineFrom(text, line.End, line.Next, 0);
            }
            var blocks = new List<PinMarkdownBlock>();
            if (NoteTitle(start) is { } title)
            {
                blocks.Add(new PinMarkdownText([.. Runs(title).Select(static run => run with { Style = run.Style | PinRichTextStyle.Bold })]));
                start++;
            }
            blocks.AddRange(Blocks(start, at, depth + 1));
            return new PinMarkdownQuote(blocks);
        }

        /// <summary>The title of a note: "Tip" of [!TIP], or the one that is written after the name of its kind.</summary>
        private string? NoteTitle(int at)
        {
            ReadOnlySpan<char> line = ShownOf(_lines[at]);
            int end = line.IndexOf(']');
            if (end < 3 || !line.StartsWith("[!") || line[2..end].ContainsAnyExcept(NameCharacters)) return null;
            ReadOnlySpan<char> title = line[(end + 1)..].TrimStart("+-");
            if (title is not ([] or [' ' or '\t', ..])) return null;
            title = title.TrimStart();
            return title.Length > 0 ? title.ToString() : char.ToUpperInvariant(line[2]) + line[3..end].ToString().ToLowerInvariant();
        }

        private bool StartsList(int at, int to) => MarkerAt(at) is { } marker
            // A mark alone is an item when its text is below it.
            && (!marker.IsEmpty || (at + 1 < to && !_lines[at + 1].IsEmpty && _lines[at + 1].Indent >= marker.Indent + 2));

        private Marker? MarkerAt(int at)
        {
            Line line = _lines[at];
            if (line.IsEmpty) return null;
            int end = line.First, number = -1;
            if (char.IsAsciiDigit(_source[end]))
            {
                for (number = 0; end < line.End && char.IsAsciiDigit(_source[end]); end++)
                {
                    // A longer one is a year.
                    if (end - line.First == 3) return null;
                    number = (number * 10) + (_source[end] - '0');
                }
                if (end == line.End || _source[end] is not ('.' or ')')) return null;
            }
            else if (_source[end] is not ('-' or '*' or '+')) return null;
            char mark = _source[end++];
            int column = line.Indent + (end - line.First), content = end;
            for (; content < line.End && _source[content] is ' ' or '\t'; content++) column += Columns(_source[content]);
            if (content == end && content < line.End) return null;
            return IsRule(at) ? null : new Marker(mark, number, line.Indent, content, column, content == line.End);
        }

        private PinMarkdownList ReadList(ref int at, int to, int depth)
        {
            var items = new List<PinMarkdownItem>();
            Marker marker = MarkerAt(at)!.Value;
            int number = marker.Number;
            while (true)
            {
                int start = at;
                _lines[start] = LineFrom(marker.Content, _lines[start].End, _lines[start].Next, marker.Column);
                bool? isChecked = TakeTask(start);
                at = ItemEnd(start, to, marker);
                items.Add(new PinMarkdownItem(number < 0 ? null : number, isChecked, Blocks(start, at, depth + 1, isItem: true)));
                int next = at;
                while (next < to && _lines[next].IsEmpty) next++;
                if (next >= to || MarkerAt(next) is not { } following || (following.Number < 0) != (number < 0)) break;
                // Another mark after an empty line, or the number one again, starts another list.
                if (number < 0 ? next > at && following.Mark != marker.Mark : following.Number <= 1 && marker.Number > following.Number) break;
                // The number is the one that is written, unless it does not go on: many a list numbers each of its items 1.
                if (number >= 0) number = following.Number < marker.Number ? following.Number : Math.Max(number + 1, following.Number);
                marker = following;
                at = next;
            }
            return new PinMarkdownList(items);
        }

        /// <summary>The line after the last one of an item: with it goes what is indented below it, also past empty lines.</summary>
        private int ItemEnd(int start, int to, Marker marker)
        {
            int end = start + 1;
            Fence? code = FenceAt(start, MaxDepth);
            bool isLoose = code is { } first && IsLoose(start, to, first), hasList = false;
            for (int at = end; at < to; at++)
            {
                Line line = _lines[at];
                if (line.IsEmpty) continue;
                if (code is { } open)
                {
                    if (Closes(at, open)) code = null;
                    else if (!isLoose && line.Indent <= marker.Indent) break;
                }
                else
                {
                    if (MarkerAt(at) is { } inner)
                    {
                        // The next number is the next item, however far the first one was moved when it was copied.
                        if (inner.Indent <= marker.Indent || (!hasList && marker.Number > 0 && inner.Number == marker.Number + 1)) break;
                        hasList = true;
                    }
                    else if (line.Indent < marker.Indent + 2) break;
                    code = FenceAt(at, MaxDepth);
                    isLoose = code is { } opened && IsLoose(at, to, opened);
                }
                end = at + 1;
            }
            return end;
        }

        /// <summary>Whether the lines of the code are not indented as its fence is, so that only the other fence ends it.</summary>
        private bool IsLoose(int at, int to, Fence fence)
        {
            int next = at + 1;
            while (next < to && _lines[next].IsEmpty) next++;
            int end = Math.Min(to, next + MaxLooseCodeLines);
            return next < to && _lines[next].Indent < fence.Indent && !Closes(next, fence) && CodeEnd(next, end, fence) < end;
        }

        private bool? TakeTask(int at)
        {
            Line line = _lines[at];
            if (ShownOf(line) is not ['[', ' ' or 'x' or 'X', ']', .. var text] || (text.Length > 0 && !char.IsWhiteSpace(text[0]))) return null;
            _lines[at] = LineFrom(line.First + 3, line.End, line.Next, line.Indent + 3);
            return _source[line.First + 1] != ' ';
        }

        /// <summary>The columns of the table whose headings the line has, or null when the next line does not divide it so.</summary>
        private PinRichAlignment?[]? ColumnsAt(int at, int to)
        {
            if (at + 1 >= to) return null;
            ReadOnlySpan<char> headings = ShownOf(_lines[at]), divider = ShownOf(_lines[at + 1]);
            if (!divider.Contains('|') || divider.ContainsAnyExcept("|:- \t") || !headings.Contains('|')) return null;
            List<string> cells = Cells(divider);
            if (cells.Count is 0 or > PinRichDocument.MaxTableColumns || Cells(headings).Count != cells.Count) return null;
            var columns = new PinRichAlignment?[cells.Count];
            for (int column = 0; column < columns.Length; column++)
            {
                ReadOnlySpan<char> dashes = cells[column];
                bool left = dashes.StartsWith(':');
                if (left) dashes = dashes[1..];
                bool right = dashes.EndsWith(':');
                if (right) dashes = dashes[..^1];
                if (dashes.IsEmpty || dashes.ContainsAnyExcept('-')) return null;
                columns[column] = right ? left ? PinRichAlignment.Center : PinRichAlignment.Right : left ? PinRichAlignment.Left : null;
            }
            return columns;
        }

        private PinMarkdownTable ReadTable(ref int at, int to, PinRichAlignment?[] columns)
        {
            List<IReadOnlyList<IReadOnlyList<PinMarkdownRun>>> rows = [Row(at, columns.Length)];
            for (at += 2; at < to; at++)
            {
                ReadOnlySpan<char> line = ShownOf(_lines[at]);
                if (!line.Contains('|') || (line[0] != '|' && (IsQuote(at) || MarkerAt(at) is not null || HeadingAt(at, 0) > 0))) break;
                rows.Add(Row(at, columns.Length));
            }
            return new PinMarkdownTable(columns, rows);
        }

        /// <summary>The cells of a row; the last one takes what is left over.</summary>
        private List<IReadOnlyList<PinMarkdownRun>> Row(int at, int columns)
        {
            ReadOnlySpan<char> line = ShownOf(_lines[at]);
            List<string> cells = Cells(line);
            // The line in `a | b` divides nothing.
            if (cells.Count > columns && Cells(line, keepsCode: true) is { } whole && whole.Count >= columns) cells = whole;
            if (cells.Count > columns) cells = [.. cells[..(columns - 1)], string.Join(" | ", cells[(columns - 1)..])];
            var row = new List<IReadOnlyList<PinMarkdownRun>>(columns);
            for (int column = 0; column < columns; column++) row.Add(column < cells.Count ? Runs(WithoutPipeEscapes(cells[column])) : []);
            return row;
        }

        private static List<string> Cells(ReadOnlySpan<char> body, bool keepsCode = false)
        {
            var cells = new List<string>();
            int start = 0;
            for (int index = 0; index < body.Length; index++)
            {
                if (body[index] == '\\') index++;
                else if (keepsCode && body[index] == '`')
                {
                    int length = Math.Max(1, body[index..].IndexOfAnyExcept('`'));
                    int end = body[(index + length)..].IndexOf(body.Slice(index, length));
                    index += end < 0 ? length - 1 : end + (2 * length) - 1;
                }
                else if (body[index] == '|')
                {
                    if (index > 0) cells.Add(body[start..index].Trim().ToString());
                    start = index + 1;
                }
            }
            if (start < body.Length || body is not [.., '|']) cells.Add(body[Math.Min(start, body.Length)..].Trim().ToString());
            return cells;
        }

        // In code, too, the backslash before a dividing line belongs to the table.
        private static string WithoutPipeEscapes(string cell)
        {
            if (!cell.Contains("\\|", StringComparison.Ordinal)) return cell;
            var text = new StringBuilder(cell.Length);
            for (int index = 0; index < cell.Length; index++)
            {
                if (cell[index] == '\\' && index + 1 < cell.Length && cell[++index] != '|') text.Append('\\');
                text.Append(cell[index]);
            }
            return text.ToString();
        }
    }
}
