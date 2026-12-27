using System.Runtime.InteropServices;
using static MyCapture.Core.Capture.ScrollCells;

namespace MyCapture.Core.Capture;

/// <summary>
/// Recognizes a page whose text the browser has drawn anew. When something loads further up, the page may come to lie at
/// a fraction of a pixel. Then the edges of all letters turn from colored to gray, or back, and no cell of the text
/// looks the same any more, though each of them is as bright as it was.
/// </summary>
internal static class ScrollRedraw
{
    // By how much a cell may be brighter or darker, as if a third of a black pixel had gone to the cell beside it.
    private const int MaxDifference = 96;
    // From one row to the next, a line of text makes more of a difference than that.
    private const int MinDetail = MaxDifference * 2;
    private const int MinEdges = 64;
    // So many of them tell as much as all.
    private const int ManyEdges = 4096;
    // Fewer rows may be as bright by chance.
    private const int MinRows = 8;
    private const int Unknown = int.MinValue;

    /// <summary>
    /// The earlier viewport with the lines that have come up, or stayed, drawn as the later one draws them. Null when
    /// they are not the same, or when they would fit several movements.
    /// </summary>
    /// <param name="picture">The end of the picture, as high as a viewport.</param>
    /// <param name="shown">The cells that it shows.</param>
    /// <param name="before">The earlier viewport.</param>
    /// <param name="frame">The later viewport.</param>
    /// <param name="after">Its cells.</param>
    /// <param name="top">Rows at the top known to be covered by a fixed bar.</param>
    /// <param name="bottom">The first row of a bar at the bottom.</param>
    /// <param name="page">Columns known to move with the page; empty while nothing has moved.</param>
    /// <param name="expected">The movement to expect, or 0.</param>
    /// <param name="minOverlap">The fewest rows both viewports have to share.</param>
    internal static ScrollCells? Find(ReadOnlySpan<byte> picture, ReadOnlySpan<ulong> shown, ScrollCells before, ScrollFrame frame,
        ScrollCells after, int top, int bottom, ReadOnlySpan<bool> page, int expected, int minOverlap)
    {
        int rows = after.Rows, best = -1, most = 0, others = 0;
        int[] was = Measure(picture, before, fromCanvas: true), now = Measure(frame.Pixels, after, fromCanvas: false);
        // Something else was there than the picture shows.
        for (int cell = 0; cell < was.Length; cell++)
            if (shown[cell] != before.All[cell]) was[cell] = Unknown;
        List<int> edges = FindEdges(before, after, now, top, bottom, page);
        int step = 1 + (edges.Count / ManyEdges);
        bool isExpected = false;
        for (int shift = 0; shift <= bottom - top - minOverlap; shift++)
        {
            int fits = Count(shift);
            if (fits == 0) continue;
            isExpected |= shift == expected;
            // Next to the right one, a movement fits what goes on for some rows, such as the lines of a drawing.
            if (fits > most) (best, others, most) = (shift, best >= 0 && shift - best > 1 ? most : others, fits);
            else if (shift - best > 1) others = Math.Max(others, fits);
        }

        if (best < 0) return null;
        if (others * 2 > most)
        {
            if (!isExpected || expected == 0) return null;
            best = expected;
        }

        ulong[] cells = before.All.ToArray();
        for (int column = 0; column < after.Columns; column++)
        {
            if (page.Length > 0 && !page[column]) continue;
            ReadOnlySpan<ulong> drawn = after.Column(column);
            int cell = column * rows;
            for (int row = top, end; row < bottom - best; row = end + 1)
            {
                for (end = row; end < bottom - best && IsAsBright(was[cell + end + best], now[cell + end]);) end++;
                if (end - row >= MinRows) drawn[row..end].CopyTo(cells.AsSpan(cell + row + best));
            }
        }

        return before.With(cells);

        // The edges that a movement brought to where they are, or 0 if there are too many others. A pane beside the page stays.
        int Count(int shift)
        {
            int fits = 0, differs = 0;
            for (int index = 0; index < edges.Count; index += step)
            {
                int cell = edges[index], from = cell + shift;
                if ((cell % rows) + shift >= bottom || was[from] == Unknown || was[from - 1] == Unknown) continue;
                if (IsAsBright(was[from], now[cell]) && IsAsBright(was[from - 1], now[cell - 1])) fits++;
                else if (shift == 0 || !IsAsBright(was[cell], now[cell]) || !IsAsBright(was[cell - 1], now[cell - 1])) differs++;
            }

            return fits >= MinEdges && fits > differs * 8 ? fits : 0;
        }
    }

    private static bool IsAsBright(int was, int now) => was != Unknown && Math.Abs(was - now) <= MaxDifference;

    // Where the later viewport goes from bright to dark, or back, and does not show the same as before.
    private static List<int> FindEdges(ScrollCells before, ScrollCells after, int[] now, int top, int bottom, ReadOnlySpan<bool> page)
    {
        var edges = new List<int>();
        for (int column = 0; column < after.Columns; column++)
        {
            if (page.Length > 0 && !page[column]) continue;
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            for (int row = top + 1, cell = (column * after.Rows) + row; row < bottom; row++, cell++)
                if (Math.Abs(now[cell] - now[cell - 1]) > MinDetail && !SameEdge(a, row, b, row)) edges.Add(cell);
        }

        return edges;
    }

    // How bright each cell is, summed up over its pixels.
    private static int[] Measure(ReadOnlySpan<byte> pixels, ScrollCells cells, bool fromCanvas)
    {
        ReadOnlySpan<uint> all = MemoryMarshal.Cast<byte, uint>(pixels);
        var sums = new int[cells.All.Length];
        int width = cells.Left(cells.Columns);
        for (int row = 0; row < cells.Rows; row++)
        {
            ReadOnlySpan<uint> line = fromCanvas ? all.Slice(row * width, width)
                : MemoryMarshal.Cast<byte, uint>(cells.SourceLine(pixels, row));
            for (int column = 0, cell = row; column < cells.Columns; column++, cell += cells.Rows)
            {
                int sum = 0;
                foreach (uint pixel in line[cells.Left(column)..cells.Left(column + 1)])
                    sum += (int)((pixel & 255) + (((pixel >> 8) & 255) * 5) + (((pixel >> 16) & 255) * 2));
                sums[cell] = sum >> 3;
            }
        }

        return sums;
    }
}
