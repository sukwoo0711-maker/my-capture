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
    private const int MaxMove = 2;

    // The first pixel of each column, and the width of the view.
    private readonly int[] _lefts;
    private readonly ulong[] _hashes;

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
    internal (ScrollCells Cells, ScrollFrame Frame) Straighten(ScrollFrame frame, ScrollCells before, int shift, int top, int bottom)
    {
        var pixels = (byte[])frame.Pixels.Clone();
        ReadOnlySpan<uint> from = MemoryMarshal.Cast<byte, uint>(frame.Pixels);
        Span<uint> to = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan());
        var straight = new ScrollCells(_lefts, Rows);
        _hashes.CopyTo(straight._hashes, 0);
        var lines = new List<Line>();
        for (int column = 0; column < Columns; column++) FindLines(column, before, shift, top, bottom, lines);
        int[] moved = FindMovedColumns(lines);
        LeavePanes(lines, moved);
        KeepWhole(lines, moved, bottom - shift);
        foreach (Line line in lines)
        {
            if (line.Move is not { } move || move == 0 || moved[line.Column] <= 0) continue;
            int left = Left(line.Column), width = Left(line.Column + 1) - left, cell = line.Column * Rows;
            for (int row = Math.Min(line.First, line.First + move); row <= Math.Max(line.Last, line.Last + move); row++)
            {
                straight._hashes[cell + row] = _hashes[cell + row - move];
                from.Slice(((row - move) * frame.Width) + left, width).CopyTo(to[((row * frame.Width) + left)..]);
            }
        }

        return (straight, new ScrollFrame(frame.Width, frame.Height, pixels));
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
            foreach (int rows in (ReadOnlySpan<int>)[-MaxMove, MaxMove, -1, 1, 0])
                if (Matches(b, a, first, last, shift + rows, bottom)) move = rows;
            lines.Add(new Line(column, first, last, move, first + MaxMove < bottom - shift && Matches(b, a, first, last, 0, bottom)));
        }
    }

    // The end of the earlier viewport goes through a line of the page. The parts of the line that had not come up by then
    // go by as many rows as those beside them.
    private static void KeepWhole(List<Line> lines, int[] moved, int end)
    {
        int[] cut = [.. Enumerable.Range(0, lines.Count).Where(index => moved[lines[index].Column] > 0 && lines[index].Last + MaxMove >= end)
            .OrderBy(index => lines[index].First)];
        var votes = new int[(MaxMove * 2) + 1];
        foreach (int index in cut)
        {
            Line line = lines[index];
            // A few rows may be the same by chance.
            if (line.Move is { } own && Math.Min(line.Last + 1, end - own) - line.First > MinLines) continue;
            Array.Clear(votes);
            foreach (int other in cut)
                if (lines[other] is { Move: { } move } beside && beside.First <= line.Last && beside.Last >= line.First) votes[move + MaxMove]++;
            int most = votes.Max(), rows = votes.AsSpan().IndexOf(most) - MaxMove;
            if (most == 0)
            {
                // The next line begins below what the earlier viewport shows.
                if (line.First >= end || line.First < end - MaxMove) continue;
                rows = end - line.First;
            }

            lines[index] = line with { Move = rows };
        }
    }

    // Tells for each column whether it has come up, which is more than 0, or has stayed, as a pane beside the page does.
    // One that shows the same either way has come up if the nearest one that does not, to the left or to the right, has.
    private int[] FindMovedColumns(List<Line> lines)
    {
        var inRow = new int[Rows];
        foreach (Line line in lines)
            if (line is { Move: not null, Stays: false }) inRow[line.First]++;
        // The names of the columns stay at the top.
        int start = 0;
        for (int seen = 0; start < Rows && (seen += inRow[start]) < MinLines;) start++;
        var counts = new int[Columns];
        foreach (Line line in lines)
            if (line.First >= start && line.Stays == line.Move is null) counts[line.Column] += line.Stays ? -1 : 1;
        var moved = new int[Columns];
        for (int column = 0, left = 0; column < Columns; column++) moved[column] = left = counts[column] != 0 ? counts[column] : left;
        for (int column = Columns - 1, right = 0; column >= 0; column--)
        {
            if (counts[column] != 0) right = counts[column];
            else moved[column] = Math.Max(moved[column], right);
        }

        return moved;
    }

    // A menu may stop a row before the page does. Its lines have gone as far as each other, but not as far as what the
    // page shows beside them. The parts of a line of the page have gone as far as the rest of it.
    private void LeavePanes(List<Line> lines, int[] moved)
    {
        const int kinds = (MaxMove * 2) + 1;
        var counts = new int[Columns, kinds];
        foreach (Line line in lines)
            if (line is { Move: { } move, Stays: false }) counts[line.Column, move + MaxMove]++;
        // How far most lines of a column have to be moved.
        var most = new int[Columns];
        for (int column = 0; column < Columns; column++)
        {
            int all = 0;
            for (int kind = 0; kind < kinds; kind++) all += counts[column, kind];
            for (int kind = 0; kind < kinds; kind++)
                if (counts[column, kind] * 2 > all) most[column] = kind - MaxMove;
        }

        var inRow = new int[Rows, kinds];
        foreach (Line line in lines)
        {
            if (line is not { Move: { } move, Stays: false } || most[line.Column] != 0) continue;
            for (int row = line.First; row <= line.Last; row++) inRow[row, move + MaxMove]++;
        }

        var against = new int[Columns];
        foreach (Line line in lines)
        {
            if (line is not { Move: { } move, Stays: false } || move == 0 || move != most[line.Column]) continue;
            for (int row = line.First; row <= line.Last; row++)
                for (int kind = 0; kind < kinds; kind++) against[line.Column] += kind == move + MaxMove ? -inRow[row, kind] : inRow[row, kind];
        }

        for (int first = 0, end; first < Columns; first = end)
        {
            int sum = against[first];
            for (end = first + 1; end < Columns && most[end] == most[first]; end++) sum += against[end];
            if (most[first] != 0 && sum > 0) moved.AsSpan(first..end).Clear();
        }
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
