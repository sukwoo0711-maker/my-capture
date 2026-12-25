namespace MyCapture.Core.Capture;

/// <summary>
/// Tells that the picture still lacks an image, on a page that loads them only once they come into view. Until
/// then, most pages show an empty box. Others leave the place as it is, and that is known once an image has come
/// late there.
/// </summary>
/// <param name="scale">The scale of the display, 1 for 100 %.</param>
internal sealed class ScrollImages(double scale)
{
    private const int MinColumns = 4;
    private readonly int _minBoxRows = (int)(48 * scale);
    // Pages leave less room between other things.
    private readonly int _minBlankRows = (int)(100 * scale);
    // Those of the box, or the first ones of an image that is already there.
    private readonly int _cornerRows = (int)(12 * scale);

    // What fills the empty boxes of the first viewport, which had time to load its images.
    private readonly HashSet<ulong> _empty = [];
    // Per column, what it has shown in place of an image that came late, and the most rows of one.
    private ulong[] _blanks = [];
    private int[] _heights = [];
    // The same of the last step, with the first row of the image and the one after it.
    private (ulong Blank, int Top, int End)[] _late = [];

    /// <summary>Reads the first viewport.</summary>
    internal void Begin(ScrollCells first)
    {
        (_blanks, _heights, _late) = (new ulong[first.Columns], new int[first.Columns], new (ulong, int, int)[first.Columns]);
        ulong[] cells = first.ToArray();
        for (int column = 0; column < first.Columns; column++)
        {
            for (int row = 0, next; row < first.Rows; row = next)
            {
                next = FindEnd(first.Column(column), row, first.Rows);
                if (MeasureBox(cells, first.Rows, column, row, next, first.Rows, []) > 0) _empty.Add(first.Column(column)[row]);
            }
        }
    }

    /// <summary>Looks for images that came late between the viewports before and after the page moved by <paramref name="shift"/>.</summary>
    internal void Learn(ScrollCells before, ScrollCells after, int shift, ScrollLayers layers)
    {
        for (int column = 0, first = 0; column < after.Columns; column++)
        {
            _late[column] = layers.Columns[column] == ScrollColumn.Page ? FindLate(before.Column(column), after.Column(column), column, shift, layers) : default;
            if (_late[column].End == 0) first = column + 1;
            for (int each = first; column - first + 1 >= MinColumns && each <= column; each++)
            {
                (ulong blank, int top, int end) = _late[each];
                _heights[each] = Math.Max(_blanks[each] == blank ? _heights[each] : _minBlankRows, end - top);
                _blanks[each] = blank;
            }
        }
    }

    // The largest image in a column of the later viewport that the earlier one had left blank.
    private (ulong Blank, int Top, int End) FindLate(ReadOnlySpan<ulong> before, ReadOnlySpan<ulong> after, int column, int shift, ScrollLayers layers)
    {
        (ulong Blank, int Top, int End) largest = default;
        for (int from = layers.Guard + shift, next; from < layers.BottomBar; from = next)
        {
            next = FindEnd(before, from, layers.BottomBar);
            int least = LeastRows(next, layers), top = 0, end = 0, detail = 0;
            if (next - from < least) continue;
            for (int row = Math.Max(1, from - shift); row < next - shift; row++)
            {
                // What floats over the page had only hidden the image.
                if (after[row] == before[from] || after[row] == before[row] || layers.Floats(column, row) || layers.Floats(column, row + shift)) continue;
                // Several may have come at once.
                if (row - end >= _cornerRows && end - top >= least)
                {
                    Keep(before[from]);
                    (end, detail) = (0, 0);
                }

                if (end == 0) top = row;
                end = row + 1;
                if (after[row] != after[row - 1]) detail++;
            }

            Keep(before[from]);

            void Keep(ulong blank)
            {
                if (end - top >= least && end - top > largest.End - largest.Top && detail * 4 > end - top) largest = (blank, top, end);
            }
        }

        return largest;
    }

    /// <summary>In how many columns the picture seems to lack an image that begins above a row of the viewport.</summary>
    /// <param name="shown">What the picture shows in the viewport, column after column.</param>
    /// <param name="end">The row.</param>
    /// <param name="layers">The layout.</param>
    internal int CountMissing(ReadOnlySpan<ulong> shown, int end, ScrollLayers layers)
    {
        int rows = shown.Length / _heights.Length, bottom = layers.BottomBar, missing = 0, blank = 0;
        // The rows below the bar at the top, where its shadow may be, are taken from the step before.
        end = Math.Min(end + _minBoxRows, bottom);
        for (int column = 0; column < _heights.Length; column++)
        {
            bool isBlank = false;
            for (int row = layers.Top, next; row < end && layers.Columns[column] == ScrollColumn.Page; row = next)
            {
                ReadOnlySpan<ulong> cells = shown.Slice(column * rows, rows);
                next = FindEnd(cells, row, bottom);
                isBlank |= _heights[column] > 0 && cells[row] == _blanks[column] && next - row >= Math.Min(_heights[column], (bottom - layers.Top) / 2);
                if (row > layers.Top && !_empty.Contains(cells[row])) missing += MeasureBox(shown, rows, column, row, next, bottom, layers.Columns);
            }

            blank = isBlank ? blank + 1 : 0;
            if (blank >= MinColumns) missing += blank == MinColumns ? MinColumns : 1;
        }

        return missing;
    }

    /// <summary>
    /// Whether the page has images and an empty place below something else, but none has come late yet.
    /// </summary>
    /// <param name="shown">What the picture shows in the viewport, column after column.</param>
    /// <param name="layers">The layout.</param>
    internal bool MayLearn(ReadOnlySpan<ulong> shown, ScrollLayers layers)
    {
        if (_heights.AsSpan().ContainsAnyExcept(0)) return false;
        int rows = shown.Length / _heights.Length, images = 0, mostImages = 0, places = 0, mostPlaces = 0;
        for (int column = 0; column < _heights.Length; column++)
        {
            bool hasImage = false, hasPlace = false;
            for (int row = layers.Top, next, detail = 0; row < layers.BottomBar && layers.Columns[column] == ScrollColumn.Page; row = next)
            {
                next = FindEnd(shown.Slice(column * rows, rows), row, layers.BottomBar);
                // Between the lines of a text some rows are the same.
                detail = next - row == 1 ? detail + 1 : 0;
                hasImage |= detail >= _minBoxRows;
                hasPlace |= row > layers.Top && next - row >= LeastRows(next, layers);
            }

            (images, places) = (hasImage ? images + 1 : 0, hasPlace ? places + 1 : 0);
            (mostImages, mostPlaces) = (Math.Max(mostImages, images), Math.Max(mostPlaces, places));
        }

        return mostImages >= MinColumns && mostPlaces >= MinColumns;
    }

    // The rest of what goes on to the end of the viewport may be out of view.
    private int LeastRows(int end, ScrollLayers layers) => end < layers.BottomBar ? _minBlankRows : _minBoxRows;

    // How many columns the empty box has that begins with this one, or 0. All of it is as high, so it is not what lies
    // below text, and nothing beside it has its color, so it is not what lies next to text.
    private int MeasureBox(ReadOnlySpan<ulong> shown, int rows, int column, int top, int end, int bottom, ReadOnlySpan<ScrollColumn> kinds)
    {
        int columns = shown.Length / rows, middle = end - top - (2 * _cornerRows), last = column;
        ulong cell = shown[column * rows + top];
        if (end - top < _minBoxRows || column == 0 || !IsBeside(shown, column - 1)) return 0;
        while (last + 1 < columns && IsPart(shown, last + 1, kinds)) last++;
        return last + 1 < columns && IsBeside(shown, last + 1) && last - column + 1 >= MinColumns ? last - column + 1 : 0;

        bool IsBeside(ReadOnlySpan<ulong> shown, int other) => !shown.Slice(other * rows + top + _cornerRows, middle).Contains(cell);

        bool IsPart(ReadOnlySpan<ulong> shown, int other, ReadOnlySpan<ScrollColumn> kinds)
        {
            ReadOnlySpan<ulong> cells = shown.Slice(other * rows, rows);
            return (kinds.Length == 0 || kinds[other] == ScrollColumn.Page) && !cells.Slice(top + _cornerRows, middle).ContainsAnyExcept(cell)
                && cells[Math.Max(0, top - _cornerRows)..top].ContainsAnyExcept(cell)
                && (end + _cornerRows > bottom || cells.Slice(end, _cornerRows).ContainsAnyExcept(cell));
        }
    }

    private static int FindEnd(ReadOnlySpan<ulong> cells, int row, int end)
    {
        int length = cells[row..end].IndexOfAnyExcept(cells[row]);
        return length < 0 ? end : row + length;
    }
}
