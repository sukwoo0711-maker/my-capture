using System.Runtime.InteropServices;

namespace MyCapture.Core.Capture;

/// <summary>
/// One viewport reduced to a hash per cell, a cell being a short run of pixels in one row. Columns of
/// cells are compared on their own, so a part of the view that stays put, moves differently or
/// animates says nothing about the rest.
/// </summary>
internal sealed class ScrollCells
{
    // So many lines that have moved in one row or below each other begin what has moved.
    private const int MinLines = 3;
    // The most rows that a line is put higher or lower.
    internal const int MaxMove = 2;

    // The first pixel of each column, and the width of the view.
    private readonly int[] _lefts;
    private readonly ulong[] _hashes;
    private sbyte[]? _offsets;
    private byte[]? _rowBuffer;

    private ScrollCells(int[] lefts, int rows, ulong[]? hashes = null)
    {
        (_lefts, Rows) = (lefts, rows);
        _hashes = hashes ?? new ulong[checked(Columns * rows)];
    }

    internal int Columns => _lefts.Length - 1;

    internal int Rows { get; }

    /// <summary>The first pixel of a column, or the width of the view for the one after the last.</summary>
    internal int Left(int column) => _lefts[column];

    /// <summary>The hashes of one column of cells from the top row down.</summary>
    internal ReadOnlySpan<ulong> Column(int column) => _hashes.AsSpan(column * Rows, Rows);

    /// <summary>Whether two places in a column show the same edge, where a cell differs from the one above it.</summary>
    internal static bool SameEdge(ReadOnlySpan<ulong> left, int leftRow, ReadOnlySpan<ulong> right, int rightRow) =>
        left[leftRow] == right[rightRow] && left[leftRow - 1] == right[rightRow - 1];

    /// <summary>
    /// Whether an edge that stayed in place may as well have moved up by <paramref name="shift"/> rows, as
    /// the lines of a table do.
    /// </summary>
    internal static bool Repeats(ReadOnlySpan<ulong> before, ReadOnlySpan<ulong> after, int row, int shift) => shift > 0
        && ((row + shift < after.Length && SameEdge(after, row, before, row + shift))
            || (row - shift > 0 && SameEdge(before, row, after, row - shift)));

    /// <summary>
    /// Whether the edge at a row of the later viewport has come with the page elsewhere in the column, as the
    /// lines of a table do.
    /// </summary>
    internal static bool HasMoved(ReadOnlySpan<ulong> before, ReadOnlySpan<ulong> after, int edge, int shift)
    {
        for (int row = 1; row < after.Length - shift; row++)
            if (SameEdge(after, row, after, edge) && SameEdge(after, row, before, row + shift)) return true;
        return false;
    }

    /// <summary>What most of the cells show.</summary>
    internal static ulong MostCommon(ReadOnlySpan<ulong> cells, Dictionary<ulong, int> runs)
    {
        // A strict majority wins regardless of ties. Most text columns have one
        // background, so a vectorized count often avoids building the histogram.
        ulong common = cells[0];
        if (cells.Count(common) > cells.Length / 2) return common;
        runs.Clear();
        int most = 0;
        while (cells.Length > 0)
        {
            int run = cells.IndexOfAnyExcept(cells[0]);
            if (run < 0) run = cells.Length;
            int total = CollectionsMarshal.GetValueRefOrAddDefault(runs, cells[0], out _) += run;
            if (total > most) (most, common) = (total, cells[0]);
            cells = cells[run..];
        }

        return common;
    }

    /// <summary>Whether a row shows the same in both viewports.</summary>
    internal static bool SameRow(ScrollCells left, ScrollCells right, int row)
    {
        for (int cell = row; cell < left._hashes.Length; cell += left.Rows)
            if (left._hashes[cell] != right._hashes[cell]) return false;
        return true;
    }

    /// <summary>Whether a viewport shows the same as an earlier one, apart from small things such as a caret.</summary>
    internal bool IsSameAs(ScrollCells before)
    {
        int edges = 0, changed = 0;
        for (int cell = 1; cell < _hashes.Length; cell++)
        {
            if (_hashes[cell] == _hashes[cell - 1]) continue;
            edges++;
            if (_hashes[cell] != before._hashes[cell] || _hashes[cell - 1] != before._hashes[cell - 1]) changed++;
        }

        return changed * 16 <= edges;
    }

    /// <summary>Whether any column has an edge at a row. The top row has none above it to differ from.</summary>
    internal bool HasEdge(int row)
    {
        for (int cell = row; row > 0 && cell < _hashes.Length; cell += Rows)
            if (_hashes[cell] != _hashes[cell - 1]) return true;
        return false;
    }

    /// <summary>
    /// The first of the rows at the bottom that show the same in both viewports, as a fixed bar does.
    /// Goes no higher than such a bar may.
    /// </summary>
    internal static int FindUnchangedEnd(ScrollCells left, ScrollCells right)
    {
        int end = left.Rows;
        while (end > left.Rows - left.Rows / 4 && SameRow(left, right, end - 1)) end--;
        return end;
    }

    /// <summary>All hashes, column after column.</summary>
    internal ReadOnlySpan<ulong> All => _hashes;

    /// <summary>A viewport with the same columns that shows something else.</summary>
    internal ScrollCells With(ulong[] hashes) => new(_lefts, Rows, hashes);

    /// <summary>
    /// Reads the first viewport. Its columns, which all others share, begin where something goes straight down much of the
    /// view, such as the side of a card or of a scroll bar. So few of them show both what moves with the page and what
    /// does not. Elsewhere they are all about as wide.
    /// </summary>
    internal static ScrollCells Read(ScrollFrame frame)
    {
        int width = frame.Width;
        // Narrow selections still need several independent columns.
        int usual = width >= 256 ? 16 : width >= 64 ? 8 : Math.Max(1, width / 8);
        int[] heights = MeasureSides(frame);
        List<int> lefts = [0, width];
        foreach (int side in Enumerable.Range(1, width - 1).Where(x => heights[x] * 8 >= frame.Height).OrderByDescending(x => heights[x]))
            if (!lefts.Exists(left => Math.Abs(left - side) * 2 < usual)) lefts.Add(side);
        lefts.Sort();
        for (int index = lefts.Count - 1; index > 0; index--)
        {
            int left = lefts[index - 1], pixels = lefts[index] - left, parts = Math.Max(1, (pixels + (usual / 2)) / usual);
            for (int part = parts - 1; part > 0; part--) lefts.Insert(index, left + (pixels * part / parts));
        }

        return new ScrollCells([.. lefts], frame.Height).Fill(frame);
    }

    /// <summary>Reads a later viewport of the same size as <paramref name="first"/>, into <paramref name="reusable"/> if there is one.</summary>
    internal static ScrollCells Read(ScrollFrame frame, ScrollCells first, ScrollCells? reusable) =>
        (reusable ?? new ScrollCells(first._lefts, first.Rows)).Fill(frame);

    // Equal cells have equal hashes.
    private ScrollCells Fill(ScrollFrame frame)
    {
        _offsets = null;
        ReadOnlySpan<uint> pixels = MemoryMarshal.Cast<byte, uint>(frame.Pixels);
        for (int row = 0; row < Rows; row++)
        {
            ReadOnlySpan<uint> line = pixels.Slice(row * frame.Width, frame.Width);
            for (int column = 0, cell = row; column < Columns; column++, cell += Rows) _hashes[cell] = Hash(line[_lefts[column].._lefts[column + 1]]);
        }

        return this;
    }

    // In how many rows each pixel differs from the one to its left while both are the same as in the row above.
    private static int[] MeasureSides(ScrollFrame frame)
    {
        var heights = new int[frame.Width];
        ReadOnlySpan<uint> pixels = MemoryMarshal.Cast<byte, uint>(frame.Pixels);
        for (int row = 1; row < frame.Height; row++)
        {
            ReadOnlySpan<uint> above = pixels.Slice((row - 1) * frame.Width, frame.Width), line = pixels.Slice(row * frame.Width, frame.Width);
            for (int x = 1; x < line.Length; x++)
                if (line[x] != line[x - 1] && line[x] == above[x] && line[x - 1] == above[x - 1]) heights[x]++;
        }

        return heights;
    }

    /// <summary>
    /// The viewport with the lines that have moved a little more or less than <paramref name="shift"/> put where the
    /// others are. Between the bars at the top and the bottom, a line is moved as a whole.
    /// </summary>
    internal ScrollCells Straighten(ScrollCells before, int shift, int top, int bottom, CancellationToken cancellation)
    {
        var lines = new List<Line>();
        if (bottom == 0) bottom = Rows;
        FindAllLines();
        // Below the last row from which something has moved, the earlier viewport may show something else.
        int reach = FindReach(lines, shift);
        int[] moved = FindMovedColumns(lines, reach - shift - MaxMove);
        if (FindBar(before, shift, reach, moved) is var bar && bar < bottom)
        {
            bottom = bar;
            FindAllLines();
        }

        KeepWhole(CollectionsMarshal.AsSpan(lines), moved, before, shift, bottom, cancellation);
        // A byte per cell describes where to take the pixels from. The caller owns the input
        // frame, and even a 4K frame no longer needs a second full BGRA buffer for a few lines.
        ScrollCells? straight = null;
        foreach (Line line in lines)
        {
            if (line.Move is not { } move || move == 0 || moved[line.Column] <= 0 || line.First < Math.Abs(move)) continue;
            if (straight is null)
            {
                straight = new ScrollCells(_lefts, Rows) { _offsets = new sbyte[_hashes.Length] };
                _hashes.CopyTo(straight._hashes, 0);
            }
            int cell = line.Column * Rows;
            for (int row = Math.Min(line.First, line.First + move); row <= Math.Max(line.Last, line.Last + move); row++)
            {
                straight._hashes[cell + row] = _hashes[cell + row - move];
                straight._offsets![cell + row] = (sbyte)move;
            }
        }

        return straight ?? this;

        void FindAllLines()
        {
            lines.Clear();
            for (int column = 0; column < Columns; column++)
            {
                cancellation.ThrowIfCancellationRequested();
                FindLines(column, before, shift, top, bottom, lines);
            }
        }
    }

    // The last row from which a few lines have moved. One may only happen to be the same.
    private static int FindReach(List<Line> lines, int shift)
    {
        Span<int> last = stackalloc int[MinLines];
        last.Clear();
        foreach (Line line in lines)
        {
            if (line is not { Move: { } move, Stays: false }) continue;
            int row = line.Last + shift + move;
            for (int i = 0; i < last.Length; i++)
                if (row > last[i]) (last[i], row) = (row, last[i]);
        }

        return last[^1];
    }

    // Where a bar begins that covers the page at the bottom, or else the end of the view. It has stayed below all that has
    // moved. The lines of a list may be where others were, but have gone up as well.
    private int FindBar(ScrollCells before, int shift, int reach, int[] moved)
    {
        int bar = Rows;
        for (int column = 0; column < Columns; column++)
        {
            if (moved[column] <= 0) continue;
            ReadOnlySpan<ulong> a = before.Column(column), b = Column(column);
            for (int row = reach + 1; row < bar; row++)
                if (b[row] != b[row - 1] && SameEdge(a, row, b, row) && !HasGone(a, b, row)) bar = row;
        }

        // It may be as plain as the page.
        return bar;

        bool HasGone(ReadOnlySpan<ulong> a, ReadOnlySpan<ulong> b, int row)
        {
            for (int to = Math.Max(1, row - shift - MaxMove); to <= row - shift + MaxMove; to++)
                if (SameEdge(a, row, b, to)) return true;
            return false;
        }
    }

    internal bool HasOffsets => _offsets is not null;

    internal int SourceRow(int column, int row) => _offsets is null ? row : row - _offsets[column * Rows + row];

    // Only pane measurements and redraw detection need a contiguous row. Most cells go
    // directly from the source to the canvas, and a borrowed row lasts until the next call.
    internal ReadOnlySpan<byte> SourceLine(ReadOnlySpan<byte> pixels, int row)
    {
        int stride = _lefts[^1] * ScrollFrame.BytesPerPixel;
        if (_offsets is null) return pixels.Slice(row * stride, stride);
        _rowBuffer ??= GC.AllocateUninitializedArray<byte>(stride);
        for (int column = 0; column < Columns; column++)
        {
            int left = Left(column) * ScrollFrame.BytesPerPixel;
            int bytes = (Left(column + 1) * ScrollFrame.BytesPerPixel) - left;
            pixels.Slice((SourceRow(column, row) * stride) + left, bytes).CopyTo(_rowBuffer.AsSpan(left));
        }
        return _rowBuffer;
    }

    /// <summary>
    /// This viewport, but as the window has <paramref name="drawn"/> it where the next one still shows that, although the
    /// page has moved up. Something like a menu had stopped a row before the page did, and was taken for a line of it.
    /// </summary>
    internal ScrollCells PutBack(ScrollCells drawn, ScrollCells next, int shift)
    {
        ulong[]? hashes = null;
        for (int first = 0, end; first < Columns; first = end + 1)
        {
            int stayed = 0, others = 0;
            for (end = first; end < Columns && !Column(end).SequenceEqual(drawn.Column(end)); end++)
            {
                ReadOnlySpan<ulong> straight = Column(end), a = drawn.Column(end), b = next.Column(end);
                for (int row = 1; row < Rows; row++)
                {
                    if (a[row] == a[row - 1] || SameEdge(a, row, straight, row)) continue;
                    // The lines of a table may be both where they were and where they have gone.
                    bool stays = SameEdge(a, row, b, row);
                    for (int to = Math.Max(1, row - shift - MaxMove); to <= row - shift + MaxMove; to++) stays &= !SameEdge(a, row, b, to);
                    if (stays) stayed++;
                    else others++;
                }
            }

            if (stayed > others * 3) drawn._hashes.AsSpan((first * Rows)..(end * Rows)).CopyTo((hashes ??= [.. _hashes]).AsSpan(first * Rows));
        }

        return hashes is null ? this : With(hashes);
    }

    // What a column shows between two empty rows. Move is by how many rows it has to be moved, or null if it has not come
    // up with the others. Stays is whether it shows the same as before, as every line of an empty table does.
    private readonly record struct Line(int Column, int First, int Last, int? Move, bool Stays);

    private void FindLines(int column, ScrollCells before, int shift, int top, int bottom, List<Line> lines)
    {
        ReadOnlySpan<ulong> a = before.Column(column), b = Column(column);
        for (int first = top + 1, last; first < bottom; first = last + 1)
        {
            last = first;
            if (b[first] == b[first - 1]) continue;
            while (last + 1 < bottom && b[last + 1] != b[last]) last++;
            if (last + MaxMove >= bottom) break;
            int? move = null;
            foreach (int rows in (ReadOnlySpan<int>)[0, 1, -1, MaxMove, -MaxMove])
            {
                if (!Matches(b, a, first, last, shift + rows, bottom)) continue;
                // A short stroke may match a dot on either side. Break ties with the
                // surrounding pixels before falling back to the smallest correction.
                move ??= rows;
                if (Matches(b, a, Math.Max(top + 1, first - MaxMove), last + MaxMove, shift + rows, bottom))
                {
                    move = rows;
                    break;
                }
            }
            lines.Add(new Line(column, first, last, move, first + MaxMove < bottom - shift && Matches(b, a, first, last, 0, bottom)));
        }
    }

    // The earlier viewport shows only the beginning of what crosses the seam. That has to go on where it was, and all of it
    // together, or a letter would come apart.
    private void KeepWhole(Span<Line> lines, int[] moved, ScrollCells before, int shift, int bottom, CancellationToken cancellation)
    {
        const int choices = (MaxMove * 2) + 1;
        int end = bottom - shift;
        var cut = new List<int>();
        for (int i = 0; i < lines.Length; i++)
            if (moved[lines[i].Column] > 0 && lines[i].Last + (MaxMove * 3) >= end) cut.Add(i);
        if (cut.Count == 0) return;

        int[] groups = Join(lines, cut, cancellation);
        var comesUp = new bool[Columns];
        foreach (Line line in lines) comesUp[line.Column] |= line.Move is not null;
        // For each place that a group could go to, how many of its parts the earlier viewport shows there, and how many it
        // would have shown otherwise.
        int[] shown = new int[cut.Count * choices], against = new int[cut.Count * choices];
        var areas = new (int First, int Last, int Left, int Right)[cut.Count];
        for (int i = 0; i < cut.Count; i++)
        {
            Line line = lines[cut[i]];
            int group = groups[i], differs = 0, fits = 0;
            // The parts come column after column.
            areas[group] = areas[group] is { Last: > 0 } area ? (Math.Min(area.First, line.First), Math.Max(area.Last, line.Last), area.Left, line.Column)
                : (line.First, line.Last, line.Column, line.Column);
            // A column in which nothing has come up, such as a scroll bar, tells nothing.
            if (!comesUp[line.Column]) continue;
            for (int choice = 0; choice < choices; choice++)
            {
                if (Fits(line, choice - MaxMove) is not { } isSame) continue;
                if (isSame) fits |= 1 << choice;
                else differs |= 1 << choice;
                // The empty rows above the part are not enough.
                if (isSame && line.First < end - choice + MaxMove) shown[(group * choices) + choice]++;
            }

            // Something else, such as a card that floats there, tells nothing.
            for (int choice = 0; choice < choices && fits != 0; choice++)
                if ((differs >> choice & 1) != 0) against[(group * choices) + choice]++;
        }

        int[] telling = [.. Enumerable.Range(0, cut.Count).Where(group => against.AsSpan(group * choices, choices).ContainsAnyExcept(0))];
        var moves = new int[cut.Count];
        foreach (int group in groups.Distinct()) moves[group] = Choose(group);
        for (int i = 0; i < cut.Count; i++)
        {
            Line line = lines[cut[i]];
            if (line.Last + MaxMove >= end) lines[cut[i]] = line with { Move = moves[groups[i]] };
        }

        // Whether the earlier viewport shows the line, or that there was nothing yet, where it would have been. Null if
        // that is below the viewport.
        bool? Fits(Line line, int move)
        {
            int first = Math.Max(0, line.First - MaxMove), rows = Math.Min(line.Last + 1, end - move) - first;
            return rows <= 0 ? null
                : Column(line.Column).Slice(first, rows).SequenceEqual(before.Column(line.Column).Slice(first + shift + move, rows));
        }

        // Where a group itself does not tell, it goes with the nearest one beside it that does, such as a dash with a word.
        int Choose(int group)
        {
            (int first, int last, int from, int to) = areas[group];
            int[] beside = [.. telling.Where(other => areas[other].Last >= first && areas[other].First <= last)
                .OrderBy(other => other == group ? int.MinValue : Math.Max(areas[other].Left - to, from - areas[other].Right))];
            if (beside.Length == 0) return 0;
            List<int> left = [MaxMove, MaxMove + 1, MaxMove - 1, MaxMove * 2, 0];
            foreach (int other in beside) KeepBest(other);
            return left[0] - MaxMove;

            void KeepBest(int told)
            {
                (int, int) best = left.Min(Speaks);
                left.RemoveAll(choice => Speaks(choice) != best);

                (int Against, int Shown) Speaks(int choice) => (against[(told * choices) + choice], -shown[(told * choices) + choice]);
            }
        }
    }

    // Tells for each part that crosses the seam to which group it belongs. Those that touch in neighbouring columns do, as
    // do the parts of a letter above each other. FindLines emits disjoint runs in column and row order, so a single sweep
    // can match them without comparing every pair.
    private int[] Join(ReadOnlySpan<Line> lines, List<int> cut, CancellationToken cancellation)
    {
        int[] parent = new int[cut.Count];
        var runs = new Dictionary<ulong, int>();
        ulong background = 0;
        for (int i = 0, left = 0; i < cut.Count; i++)
        {
            if ((i & 255) == 0) cancellation.ThrowIfCancellationRequested();
            parent[i] = i;
            Line line = lines[cut[i]];
            // The border of a table does not go with the words, but by itself.
            bool isBorder = RunsOn(line);
            while (left < i)
            {
                Line previous = lines[cut[left]];
                if (previous.Column == line.Column || (previous.Column == line.Column - 1 && previous.Last + 1 >= line.First)) break;
                left++;
            }

            for (int j = left; j < i; j++)
            {
                Line beside = lines[cut[j]];
                if (beside.First > line.Last + 1 || beside.Column == line.Column) break;
                if (RunsOn(beside) == isBorder) parent[Root(j)] = Root(i);
            }

            ReadOnlySpan<ulong> cells = Column(line.Column);
            if (i == 0 || lines[cut[i - 1]].Column != line.Column)
            {
                background = MostCommon(cells, runs);
                continue;
            }

            // A solid stroke has no edges in its middle.
            Line above = lines[cut[i - 1]];
            if (!isBorder && !RunsOn(above) && cells[above.Last] != background) parent[Root(i - 1)] = Root(i);
        }

        for (int i = 0; i < parent.Length; i++) parent[i] = Root(i);
        return parent;

        // Whether the columns beside this one show the same there. No letter is as wide as that, although two columns may show
        // the same stroke of two letters. Above and below a border, the columns may differ by one that crosses it.
        bool RunsOn(Line line)
        {
            bool isLeft = ShowsSame(line, line.Column - 1), isRight = ShowsSame(line, line.Column + 1);
            return (isLeft && (isRight || ShowsSame(line, line.Column - 2))) || (isRight && ShowsSame(line, line.Column + 2));
        }

        bool ShowsSame(Line line, int column)
        {
            if (column < 0 || column >= Columns) return false;
            // The last row of a line is the first one after it.
            (int first, int rows) = line.First == line.Last ? (line.First - 1, 2) : (line.First, line.Last - line.First);
            return Column(line.Column).Slice(first, rows).SequenceEqual(Column(column).Slice(first, rows));
        }

        int Root(int index)
        {
            int root = index;
            while (parent[root] != root) root = parent[root];
            while (parent[index] != root)
            {
                int next = parent[index];
                parent[index] = root;
                index = next;
            }

            return root;
        }
    }

    // Tells for each column whether it has come up, which is more than 0, or has stayed, as a pane beside the page does.
    // One that shows the same either way has come up if the nearest one that does not, to the left or to the right, has.
    private int[] FindMovedColumns(List<Line> lines, int end)
    {
        var inRow = new int[Rows];
        foreach (Line line in lines)
            if (line is { Move: not null, Stays: false }) inRow[line.First]++;
        // The names of the columns stay at the top.
        int start = 0;
        for (int seen = 0; start < Rows && (seen += inRow[start]) < MinLines;) start++;
        var counts = new int[Columns];
        foreach (Line line in lines)
            if (line.First >= start && line.Last <= end && line.Stays == line.Move is null) counts[line.Column] += line.Stays ? -1 : 1;
        var moved = new int[Columns];
        for (int column = 0, left = 0; column < Columns; column++) moved[column] = left = counts[column] != 0 ? counts[column] : left;
        for (int column = Columns - 1, right = 0; column >= 0; column--)
        {
            if (counts[column] != 0) right = counts[column];
            else moved[column] = Math.Max(moved[column], right);
        }

        return moved;
    }

    // Whether a line of the later viewport was so many rows further down in the earlier one, as far as that shows it.
    private static bool Matches(ReadOnlySpan<ulong> after, ReadOnlySpan<ulong> before, int first, int last, int shift, int bottom)
    {
        int rows = Math.Min(last + 1, bottom - shift) - first + 1;
        return rows > 1 && first - 1 + shift >= 0 && after.Slice(first - 1, rows).SequenceEqual(before.Slice(first - 1 + shift, rows));
    }

    // What has only one color looks the same in columns of any width.
    private static ulong Hash(ReadOnlySpan<uint> pixels)
    {
        ulong hash = 0x9E3779B97F4A7C15UL;
        if (!pixels.ContainsAnyExcept(pixels[0])) return Mix(pixels[0] ^ hash, 0x8EBC6AF09C88C6E3UL);
        hash ^= (uint)pixels.Length;
        while (pixels.Length >= 4)
        {
            ReadOnlySpan<ulong> pair = MemoryMarshal.Cast<uint, ulong>(pixels[..4]);
            hash = Mix(pair[0] ^ hash, pair[1] ^ 0xE7037ED1A0B428DBUL);
            pixels = pixels[4..];
        }

        foreach (uint pixel in pixels) hash = Mix(pixel ^ hash, 0x8EBC6AF09C88C6E3UL);
        return hash;
    }

    private static ulong Mix(ulong left, ulong right)
    {
        ulong high = Math.BigMul(left, right, out ulong low);
        return high ^ low;
    }
}
