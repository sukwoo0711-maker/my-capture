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
    // The least room between an image and the text that belongs to it.
    private readonly int _marginRows = (int)(4 * scale);
    // The most rows of a round corner, and of the shadow beside it.
    private readonly int _roundRows = (int)(24 * scale);

    // What fills the boxes that stay empty in the first viewport.
    private readonly HashSet<ulong> _empty = [];
    // Whether one of them has got its image meanwhile, so that the others may still do so.
    private bool _isLoading;
    // Per column, what it has shown in place of an image that came late, and the most rows of one.
    private ulong[] _blanks = [];
    private int[] _heights = [];
    // The first image that came late in the last viewport, column by column.
    private LateImage[] _late = [];

    /// <summary>In how many columns the first viewport has an empty box.</summary>
    internal int EmptyBoxes { get; private set; }

    /// <summary>Reads the first viewport, or a later one that takes its place.</summary>
    internal void Begin(ScrollCells first)
    {
        (_blanks, _heights, _late) = (new ulong[first.Columns], new int[first.Columns], new LateImage[first.Columns]);
        ReadOnlySpan<ulong> cells = first.All;
        int boxes = 0;
        _empty.Clear();
        for (int column = 0; column < first.Columns; column++)
        {
            for (int row = 0, next; row < first.Rows; row = next)
            {
                next = FindEnd(first.Column(column), row, first.Rows);
                int width = MeasureBox(cells, first.Rows, column, row, next, first.Rows, []);
                if (width == 0) continue;
                _empty.Add(first.Column(column)[row]);
                if (IsAlone(cells, first.Rows, column, width, row, next, first.Rows)) boxes += width;
            }
        }

        _isLoading |= boxes < EmptyBoxes;
        if (_isLoading) _empty.Clear();
        EmptyBoxes = boxes;
    }

    /// <summary>Looks for images that came late between two viewports.</summary>
    /// <param name="shown">What the picture showed before, column after column.</param>
    /// <param name="before">The earlier viewport.</param>
    /// <param name="after">The later viewport.</param>
    /// <param name="shift">How far the page moved.</param>
    /// <param name="layers">The layout.</param>
    internal void Learn(ReadOnlySpan<ulong> shown, ScrollCells before, ScrollCells after, int shift, ScrollLayers layers)
    {
        int rows = after.Rows;
        for (int column = 0, first = 0, higher = 0; column <= after.Columns; column++)
        {
            if (column < after.Columns)
                _late[column] = layers.Columns[column] == ScrollColumn.Page ? FindLate(shown.Slice(column * rows, rows), before.Column(column), after.Column(column), column, shift, layers) : default;
            if (column < after.Columns && _late[column].Last > 0)
            {
                if (_late[column].Highest < _late[column].First) higher++;
                continue;
            }

            if (column - first < MinColumns) _late.AsSpan(first..column).Clear();
            for (int each = first; each < column && _late[each].Last > 0; each++)
            {
                LateImage image = _late[each];
                _heights[each] = Math.Max(_blanks[each] == image.Blank ? _heights[each] : _minBlankRows, image.MostRows);
                _blanks[each] = image.Blank;
                // The page shows through some bars, but seldom looks the same there.
                if (higher * 4 >= (column - first) * 3) _late[each] = image with { First = image.Highest, Top = image.Highest };
            }

            (first, higher) = (column + 1, 0);
        }

        for (int column = 1; column < after.Columns; column++) Join(shown, column, column - 1);
        for (int column = after.Columns - 2; column >= 0; column--) Join(shown, column, column + 1);

        void Join(ReadOnlySpan<ulong> shown, int column, int beside)
        {
            if (_late[beside].Last == 0 || layers.Columns[column] is not (ScrollColumn.Page or ScrollColumn.Unknown)) return;
            _late[column] = AddCorners(shown.Slice(column * rows, rows), after.Column(column), _late[column], _late[beside], shift);
            // With nothing but images in it, a column shows too little that moves to be known as a part of the page.
            layers.Page[column] |= _late[column].Last > 0;
        }
    }

    /// <summary>Whether a cell of the last viewport belongs to an image that came late.</summary>
    internal bool IsLate(int column, int row) => row >= _late[column].Top && row < _late[column].End;

    // An image has corners in its first column and in its last one. They may be round, and a shadow may lie beside them.
    private LateImage AddCorners(ReadOnlySpan<ulong> shown, ReadOnlySpan<ulong> after, LateImage image, LateImage beside, int shift)
    {
        if (image.Last == 0 || image.First >= beside.Last)
        {
            // What remains between them may be too low for an image of its own.
            int middle = (beside.First + beside.Last) / 2, first = middle, last = middle, changed = 0;
            ulong blank = shown[middle + shift];
            while (first > beside.First && shown[first - 1 + shift] == blank) first--;
            while (last < beside.Last && shown[last + shift] == blank) last++;
            for (int row = first; row < last; row++)
                if (after[row] != blank) changed++;
            if (blank == ScrollLayers.Hidden || changed * 4 <= (beside.Last - beside.First) * 3) return image;
            image = new LateImage(blank, first, last) { Top = first, End = last };
        }

        return image with
        {
            Top = image.First - beside.First <= _roundRows ? Math.Min(image.Top, beside.First) : image.Top,
            End = beside.Last - image.Last <= _roundRows ? Math.Max(image.End, beside.Last) : image.End,
        };
    }

    // The first image in a column of the later viewport that the picture had left blank.
    private LateImage FindLate(ReadOnlySpan<ulong> shown, ReadOnlySpan<ulong> before, ReadOnlySpan<ulong> after,
        int column, int shift, ScrollLayers layers)
    {
        LateImage image = default;
        int mostRows = 0;
        for (int from = layers.Top + shift, next; from < layers.BottomBar; from = next)
        {
            next = FindEnd(shown, from, layers.BottomBar);
            int least = LeastRows(next, layers), top = 0, end = 0, detail = 0;
            if (next - from < least || shown[from] == ScrollLayers.Hidden) continue;
            for (int row = Math.Max(1, from - shift); row < next - shift; row++)
            {
                // What floats over the page had only hidden the image.
                if (after[row] == shown[from] || after[row] == shown[row] || layers.Floats(column, row) || layers.Floats(column, row + shift)) continue;
                // Several may have come at once.
                if (row - end >= _cornerRows && end - top >= least)
                {
                    Keep(shown, before, after, from);
                    (end, detail) = (0, 0);
                }

                if (end == 0) top = row;
                end = row + 1;
                if (after[row] != after[row - 1]) detail++;
            }

            Keep(shown, before, after, from);

            void Keep(ReadOnlySpan<ulong> shown, ReadOnlySpan<ulong> before, ReadOnlySpan<ulong> after, int from)
            {
                if (end - top < least || detail * 4 <= end - top) return;
                // What the window has shown already did not come late, but only goes its own way, such as a box that stops.
                if (before.IndexOf(after.Slice((top + end - _cornerRows) / 2, _cornerRows)) >= 0) return;
                if (mostRows == 0) image = new LateImage(shown[from], top, end);
                mostRows = Math.Max(mostRows, end - top);
            }
        }

        // The last rows above the page may only have shown nothing of it so far. A bar there has stayed as it was.
        int highest = image.First;
        while (highest > 0 && highest <= layers.Top && shown[highest - 1 + shift] == image.Blank && after[highest - 1] != before[highest - 1]) highest--;
        if (image.First - highest > _roundRows) highest = image.First;
        return image with { Top = image.First, End = image.Last, Highest = highest, MostRows = mostRows };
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
                if (row <= layers.Top || _empty.Contains(cells[row])) continue;
                int width = MeasureBox(shown, rows, column, row, next, bottom, layers.Columns);
                if (width > 0 && (cells[row] == _blanks[column] || IsAlone(shown, rows, column, width, row, next, bottom))) missing += width;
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

    // An empty box has nothing but the page around it. Beside a flat part of a picture there is the rest of it, and
    // above one of a table cell its text.
    private bool IsAlone(ReadOnlySpan<ulong> shown, int rows, int column, int width, int top, int end, int bottom)
    {
        if (!IsQuiet(shown.Slice((column - 1) * rows, rows)) || !IsQuiet(shown.Slice((column + width) * rows, rows))) return false;
        // Its first column and its last one may have round corners.
        ReadOnlySpan<ulong> inner = shown.Slice((column + 1) * rows, rows);
        ulong cell = inner[top + _cornerRows];
        while (top > 0 && inner[top - 1] == cell) top--;
        while (end < bottom && inner[end] == cell) end++;
        int above = Math.Max(0, top - _marginRows), below = end == bottom ? bottom : Math.Min(bottom, end + _marginRows);
        for (int other = column + 2; other < column + width - 1; other++)
        {
            ReadOnlySpan<ulong> cells = shown.Slice(other * rows, rows);
            if (!cells[above..(top + 1)].SequenceEqual(inner[above..(top + 1)]) || !cells[(end - 1)..below].SequenceEqual(inner[(end - 1)..below])) return false;
        }

        return true;

        bool IsQuiet(ReadOnlySpan<ulong> beside)
        {
            int edges = 0;
            for (int row = top + _cornerRows; row < end - _cornerRows; row++)
                if (beside[row] != beside[row - 1]) edges++;
            return edges * 2 <= end - top;
        }
    }

    private static int FindEnd(ReadOnlySpan<ulong> cells, int row, int end)
    {
        int length = cells[row..end].IndexOfAnyExcept(cells[row]);
        return length < 0 ? end : row + length;
    }

    // What the picture had shown in place of an image, from its first blank row to the one after the last.
    private readonly record struct LateImage(ulong Blank, int First, int Last)
    {
        // With its corners, the image goes from the top to the end.
        internal int Top { get; init; }

        internal int End { get; init; }

        // The first row that may still belong to it, although nothing has moved there so far.
        internal int Highest { get; init; }

        // Those of the largest image in the column.
        internal int MostRows { get; init; }
    }
}
