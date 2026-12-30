using static MyCapture.Core.Capture.ScrollCells;

namespace MyCapture.Core.Capture;

/// <summary>
/// Finds what floats over the page, such as a chat button or a card that asks for something: it stays
/// at its place in the window while the page goes on above it.
/// </summary>
/// <param name="scale">The scale of the display, 1 for 100 %.</param>
internal sealed class ScrollFloats(double scale)
{
    // Further apart than this, two things that stay do not belong together.
    private readonly int _gapRows = (int)(64 * scale);
    private const int GapColumns = 2;
    private const int MinEdges = 4;
    // Two lines of the page may happen to come to the same place.
    private readonly int _minRows = (int)(8 * scale);
    // The least height of a card that is half as wide as the view.
    private readonly int _cardRows = (int)(40 * scale);
    // In how many columns there is nothing of a card but its side.
    private const int MostSides = 2;
    // How far the shadow of a card reaches, which looks different over every background.
    private readonly int _shadowAbove = (int)(16 * scale);
    private readonly int _shadowBelow = (int)(32 * scale);

    // What stays in one column, from its first edge to its last one, and whether the page moves above it. After
    // a few edges that lie by themselves, the next one. It is known to stay where the view also shows that the
    // page has not brought it. It may go on to the end of the view, where nothing changes below its last edge. Or
    // it is what a pane beside the page has shown before.
    private readonly record struct Run(int Column, int Top, int End, int Edges, bool Floats, int Next = 0, bool IsKnown = false,
        bool Reaches = false, bool IsPane = false);

    // The columns and rows that one thing takes up, the last column included. The page has gone behind it for certain
    // where it hides what was below it.
    private readonly record struct Area(int Left, int Right, int Top, int End, bool IsKnown, bool IsAlone, bool Hides = false)
    {
        internal bool Overlaps(Area other) =>
            Left <= other.Right && other.Left <= Right && Top < other.End && other.Top < End;

        internal Area With(Area other) => new(Math.Min(Left, other.Left), Math.Max(Right, other.Right),
            Math.Min(Top, other.Top), Math.Max(End, other.End), IsKnown || other.IsKnown, IsAlone && other.IsAlone, Hides || other.Hides);
    }

    // What stays may float, or belong to a pane.
    private enum Cover : byte { None, Stays, Shadow, Full }

    private readonly List<Run> _runs = [];
    private readonly List<Run> _stays = [];
    private readonly List<Area> _others = [];
    private readonly List<Area> _panes = [];
    private List<Area> _areas = [];
    private List<Area> _lastAreas = [];
    private Cover[] _covers = [];
    private Cover[] _last = [];
    private bool[] _isLeftOut = [];
    // What a pane that stays has shown, for as long as it looks the same.
    private bool[] _ofPane = [];
    // How far what has not stayed in each column moved, and how far it may have where only a few edges tell.
    private int[] _movement = [];
    private int[] _likely = [];
    // The first row below the bars at the top that has not stayed as it was.
    private int[] _changed = [];
    private int _shift;
    private int _columns;
    private int _rows;
    private int _end;

    /// <summary>The first row of a bar across the bottom, or the height of the viewport.</summary>
    internal int End => _end;

    /// <summary>The first row of something that floats across most of the view, or the height of the viewport.</summary>
    internal int WideTop { get; private set; }

    /// <summary>Whether something that floats, or its shadow, covers the page at a cell of the later viewport.</summary>
    internal bool Covers(int column, int row) => _covers[column * _rows + row] >= Cover.Shadow;

    /// <summary>Whether something covers a cell that has stayed at its place, though the page does not tell that it floats.</summary>
    internal bool Stays(int column, int row) => _covers[column * _rows + row] == Cover.Stays;

    /// <summary>Whether the picture need not end with what floats over a cell.</summary>
    internal bool IsLeftOut(int column, int row) => _isLeftOut[column * _rows + row];

    /// <summary>Whether something was known to float over a cell of the earlier viewport.</summary>
    internal bool HasCovered(int column, int row) => _last[column * _rows + row] >= Cover.Shadow;

    /// <summary>The same without the shadow around it.</summary>
    internal bool Fills(int column, int row) => _covers[column * _rows + row] == Cover.Full;

    /// <summary>
    /// Whether something that floats has certainly been at its place in the earlier viewport as well. After a long
    /// step a word may only happen to lie where the same word did before.
    /// </summary>
    internal bool IsKnown(int column, int row)
    {
        foreach (Area area in _areas)
        {
            if (area.IsKnown && column >= area.Left - 1 && column <= area.Right + 1
                && row >= area.Top - _shadowAbove && row < area.End + _shadowBelow) return true;
        }

        return false;
    }

    /// <summary>The most rows above or below what floats over the page, where all of that comes by.</summary>
    /// <param name="page">Which columns show the page.</param>
    /// <param name="top">The first row of the page in the view.</param>
    /// <param name="end">The row below it.</param>
    internal int FindOpenRows(ReadOnlySpan<bool> page, int top, int end)
    {
        int open = end - top;
        foreach (Area area in _areas)
            if (area.Hides || page[area.Left..(area.Right + 1)].Contains(true))
                open = Math.Min(open, Math.Max(area.Top - _shadowAbove - top, end - area.End - _shadowBelow));
        return open;
    }

    /// <summary>
    /// Marks what floats near the top of the first viewport, at its place in the later one. The picture begins with it,
    /// and what a part of it covers may never come into view.
    /// </summary>
    /// <param name="top">The first row below a bar at the top.</param>
    /// <param name="marks">The cells of the later viewport.</param>
    internal void MarkFirst(int top, Span<bool> marks)
    {
        foreach (Area area in _areas)
            if (IsHigh(area, top)) Mark(area, _shift, marks);
    }

    /// <summary>Finds what floats near the top. The picture begins with it, and need not end with it as well.</summary>
    /// <param name="top">The first row below a bar at the top.</param>
    internal void LeaveOut(int top)
    {
        Array.Clear(_isLeftOut);
        foreach (Area area in _areas)
            if (IsHigh(area, top)) Mark(area, 0, _isLeftOut);
    }

    private bool IsHigh(Area area, int top) => area.Top - top < _end - area.End;

    // Marks what floats and its shadow, some rows higher.
    private void Mark(Area area, int higher, Span<bool> marks)
    {
        int first = Math.Max(higher, area.Top - _shadowAbove), end = Math.Min(area.End + _shadowBelow, _end);
        for (int column = Math.Max(0, area.Left - 1); column <= Math.Min(area.Right + 1, _columns - 1) && first < end; column++)
            marks.Slice((column * _rows) + first - higher, end - first).Fill(true);
    }

    /// <summary>Whether something floats over a part of a column.</summary>
    internal bool IsOver(int column) => _covers.AsSpan(column * _rows, _rows).Contains(Cover.Full);

    /// <summary>Whether what has not stayed in a column went up, along with the page or some other part of the view.</summary>
    internal bool Moves(int column) => _movement[column] > 0;

    /// <summary>What stays in a column turned out not to float.</summary>
    internal void Remove(int column)
    {
        _covers.AsSpan(column * _rows, _rows).Clear();
        for (int index = _areas.Count - 1; index >= 0; index--)
        {
            Area area = _areas[index];
            if (area.Left == column) area = area with { Left = column + 1 };
            else if (area.Right == column) area = area with { Right = column - 1 };
            if (area.Left <= area.Right) _areas[index] = area; else _areas.RemoveAt(index);
        }
    }

    /// <summary>All of a pane that stays seems to float. Only what has floated over it before does, and what is far below it.</summary>
    internal void Stay(int column)
    {
        _last.AsSpan(column * _rows, _rows).CopyTo(_covers.AsSpan(column * _rows, _rows));
        foreach (Area area in _areas)
            if (area.IsAlone) Fill(area, column);
    }

    /// <summary>
    /// What floats over the page may go on over a pane that stays beside it: there it has the same edge at its
    /// top, and looks the same below that.
    /// </summary>
    internal void Cross(int first, int last, ScrollCells before, ScrollCells after, ReadOnlySpan<ulong> backgrounds)
    {
        foreach (Area area in _areas)
        {
            if (area.IsAlone) continue;
            if (area.Left <= last + 1 && area.Right > last) GoOn(area, last + 1, first, -1, backgrounds);
            if (area.Right >= first - 1 && area.Left < first) GoOn(area, first - 1, last, 1, backgrounds);
        }

        void GoOn(Area area, int beside, int end, int step, ReadOnlySpan<ulong> backgrounds)
        {
            ReadOnlySpan<ulong> there = after.Column(beside);
            int top = area.Top, bottom = area.End;
            while (top < area.End && !IsShared(top, beside, beside + step)) top++;
            for (int column = beside + step, sides = 0; column != end + step && top < area.End && sides < MostSides; column += step)
            {
                ReadOnlySpan<ulong> now = after.Column(column);
                bool isShared = IsShared(top, beside, column);
                if (!isShared && !IsSide(column, top, area.End, backgrounds[column])) break;
                for (bottom = isShared ? area.End : bottom; isShared && bottom < Math.Min(_end, area.End + _shadowBelow)
                    && now[bottom] == there[bottom] && now[bottom] != backgrounds[column];) bottom++;
                Fill(area with { Left = column, Right = column, Top = top, End = bottom }, column);
                // Its outline and the shadow beside that may reach into one more column.
                if (!isShared) sides++;
            }
        }

        bool IsShared(int row, int column, int other)
        {
            if (!Stays(column, row) || !Stays(other, row)) return false;
            int same = 0;
            for (int next = row; next < Math.Min(row + _minRows, _rows); next++)
                if (after.Column(column)[next] == after.Column(other)[next]) same++;
            return same * 2 > _minRows;
        }

        // Its side begins where the rest of it does, and looks like nothing else between its rounded corners.
        bool IsSide(int column, int top, int end, ulong background)
        {
            ReadOnlySpan<ulong> now = after.Column(column);
            int corner = Math.Clamp((end - top) / 4, _minRows, _shadowBelow), row = top;
            while (row < top + corner && !Stays(column, row)) row++;
            (top, end) = (top + corner, end - corner);
            return row < top && top < end && now[top] != background && !now[top..end].ContainsAnyExcept(now[top]);
        }

        bool Stays(int column, int row) => row > 0 && after.Column(column)[row] != after.Column(column)[row - 1]
            && SameEdge(before.Column(column), row, after.Column(column), row);
    }

    /// <summary>Looks for what floats in the later one of two viewports.</summary>
    /// <param name="before">The earlier viewport.</param>
    /// <param name="after">The later viewport.</param>
    /// <param name="guard">Rows at the top that may be covered by a fixed bar.</param>
    /// <param name="shift">How far the page moved.</param>
    /// <param name="considered">Movements that parts of the view may have made instead.</param>
    /// <param name="backgrounds">The most common cell of each column.</param>
    /// <param name="paneEnds">The first row below the pane that has stayed in each column so far.</param>
    /// <param name="kinds">What each column showed in the step before.</param>
    internal void Find(ScrollCells before, ScrollCells after, int guard, int shift, IReadOnlyList<ScrollShift> considered,
        ReadOnlySpan<ulong> backgrounds, ReadOnlySpan<int> paneEnds, ReadOnlySpan<ScrollColumn> kinds)
    {
        (_columns, _rows) = (after.Columns, after.Rows);
        bool isFirst = _covers.Length == 0;
        if (isFirst)
        {
            (_covers, _last) = (new Cover[_columns * _rows], new Cover[_columns * _rows]);
            (_isLeftOut, _ofPane) = (new bool[_columns * _rows], new bool[_columns * _rows]);
            (_movement, _likely, _changed) = (new int[_columns], new int[_columns], new int[_columns]);
            _end = _rows;
        }

        _shift = shift;
        (_covers, _last, _areas, _lastAreas) = (_last, _covers, _lastAreas, _areas);
        Array.Clear(_covers);
        _runs.Clear();
        _stays.Clear();
        _areas.Clear();
        _others.Clear();
        _panes.Clear();
        WideTop = _rows;
        _end = FindBar(before, after, guard, _end);
        for (int column = 0; column < _columns; column++)
            _movement[column] = FindMovement(before.Column(column), after.Column(column), guard, considered, out _likely[column]);
        // The margin of a card has no edges but those of the card.
        for (int column = 1; column < _columns; column++)
            if (_likely[column] > 0 && _likely[column] == _movement[column - 1]) _movement[column] = _likely[column];
        for (int column = _columns - 2; column >= 0; column--)
            if (_likely[column] > 0 && _likely[column] == _movement[column + 1]) _movement[column] = _likely[column];
        FindPanes(before, after, guard, paneEnds, kinds);
        for (int column = 0; column < _columns; column++)
            FindRuns(column, before.Column(column), after.Column(column), guard, backgrounds[column], paneEnds[column]);

        // Above a card, a line of the page may happen to come to the place of another one.
        for (int index = 0; index < _runs.Count; index++)
            if (_runs[index] is { Next: > 0 } run && !_runs.Exists(other => other.Column != run.Column
                && Math.Abs(other.Column - run.Column) <= GapColumns && Math.Abs(other.Top - run.Top) <= _minRows)) _runs[index] = run with { Top = run.Next };
        _stays.AddRange(_runs);
        // The tallest one takes in all that belongs to it.
        _runs.Sort((left, right) => (right.End - right.Top).CompareTo(left.End - left.Top));
        for (int index = 0; index < _runs.Count; index++)
            if (_runs[index].Floats && Grow(index) is { } area && !IsOfPane(area, before, after)) _areas.Add(area);
        for (int index = 0; index < _runs.Count; index++)
        {
            bool isPane = _runs[index].IsPane;
            if (_runs[index].Edges == 0 || Grow(index) is not { } area) continue;
            if (!isPane && IsAlone(area, guard, paneEnds)) _areas.Add(area with { IsAlone = true });
            else if (HidesPage(area, before, after, guard, paneEnds, isPane)) _areas.Add(area with { Hides = true });
            else (isPane ? _panes : _others).Add(area);
        }

        // The page may tell only of a part of a card. The title and the button stay above and below that. What stays above
        // something at the bottom of the view may as well be a menu, which hides nothing.
        for (int index = 0; index < _others.Count; index++)
        {
            int whole = -1;
            for (int each = 0; each < _areas.Count && whole < 0; each++)
                if (!_areas[each].IsAlone && IsOne(_areas[each], _others[index], before, after) && (_others[index].End > _areas[each].Top
                    || HidesPage(_areas[each].With(_others[index]), before, after, guard, paneEnds, isPane: false))) whole = each;
            if (whole < 0) continue;
            _areas[whole] = _areas[whole].With(_others[index]);
            _others.RemoveAt(index);
            index = -1;
        }

        for (int index = _areas.Count - 1; index > 0; index--)
        {
            int whole = _areas.FindIndex(0, index, area => IsOne(area, _areas[index], before, after));
            if (whole < 0) continue;
            _areas[whole] = _areas[whole].With(_areas[index]);
            _areas.RemoveAt(index);
            // What it is now may belong to one more.
            index = _areas.Count;
        }

        _areas.RemoveAll(area => !(area.IsAlone || area.Hides || IsOverPage(area, before, after, guard)));
        for (int index = 0; index < _areas.Count; index++)
            foreach (Area last in _lastAreas)
                if (last.Overlaps(_areas[index]) && HasStayedAround(_areas[index], last, before, after)) _areas[index] = _areas[index].With(last);
        for (int index = 0; index < _areas.Count; index++) _areas[index] = Widen(_areas[index], before, after, backgrounds);
        // Where the bar at the top may hide more than itself, nothing tells whether what floated there still does.
        foreach (Area last in _lastAreas)
            if (last.Top <= guard && !_areas.Exists(last.Overlaps)) _areas.Add(last);
        _others.AddRange(_panes);
        foreach (Area other in _others)
        {
            // Near the end of the view, there is more to tell of it.
            if (!IsHigh(other, guard)) continue;
            Area area = Widen(other, before, after, backgrounds);
            for (int column = area.Left; column <= area.Right; column++)
            {
                // What lies beside the page is known already.
                if (paneEnds[column] > other.Top) continue;
                // The picture begins with all of it, though the later viewport shows what was behind it.
                int top = isFirst ? Math.Max(0, area.Top - FindMovementAround(column)) : area.Top;
                _covers.AsSpan(column * _rows, _rows)[top..Math.Min(area.End, _end)].Fill(Cover.Stays);
            }
        }

        // The bar at the top may seem to reach into something right below it. The rest of that stays as well.
        for (int column = 0; column < _columns; column++)
        {
            ReadOnlySpan<ulong> was = before.Column(column), now = after.Column(column);
            int movement = FindMovementAround(column), end = guard;
            while (end + movement < _end && now[end] == was[end] && now[end] != backgrounds[column]) end++;
            if (end == guard) continue;
            int side = CoversMore(now[guard..end], was.Slice(guard + movement, end - guard)) ? 1 : 0;
            for (int beside = Math.Max(0, column - side); beside <= Math.Min(column + side, _columns - 1); beside++)
                _covers.AsSpan(beside * _rows, _rows)[guard..end].Fill(Cover.Stays);
        }

        foreach (Area area in _areas)
        {
            if ((area.Right - area.Left + 1) * 2 >= _columns) WideTop = Math.Min(WideTop, area.Top);
            for (int column = Math.Max(0, area.Left - 1); column <= Math.Min(area.Right + 1, _columns - 1); column++) Fill(area, column);
        }
    }

    // Whether what stays in a column may cover a part of those beside it, as a button does. Most of that has one color,
    // which the page would not have brought. What is fixed behind the page may go from one color to another.
    private static bool CoversMore(ReadOnlySpan<ulong> stays, ReadOnlySpan<ulong> page)
    {
        ulong color = 0;
        int more = 0;
        foreach (ulong cell in stays)
        {
            if (more == 0) color = cell;
            more += cell == color ? 1 : -1;
        }

        return stays.Count(color) * 2 > stays.Length && page.Count(color) * 2 <= page.Length;
    }

    // Around its text, a button has no edge that stays where the page behind it has others every time. It is plain
    // and stays the same where the page would have brought something else.
    private Area Widen(Area area, ScrollCells before, ScrollCells after, ReadOnlySpan<ulong> backgrounds)
    {
        int side = area.Right - area.Left > MostSides ? 1 : 0, top = area.Top, end = area.End;
        while (top > 1 && StaysPlain(top - 1, area.Top - 1, backgrounds)) top--;
        while (end < _end && StaysPlain(end, area.End, backgrounds)) end++;
        area = area with { Top = top, End = end };
        while (area.Left > 0 && Stays(area.Left - 1)) area = area with { Left = area.Left - 1 };
        while (area.Right + 1 < _columns && Stays(area.Right + 1)) area = area with { Right = area.Right + 1 };
        return area;

        // Whether a row looks like the one right beside the area in both viewports.
        bool StaysPlain(int row, int beside, ReadOnlySpan<ulong> backgrounds)
        {
            for (int column = area.Left + side; column <= area.Right - side; column++)
            {
                ReadOnlySpan<ulong> was = before.Column(column), now = after.Column(column);
                if (now[row] != now[beside] || was[row] != now[row] || now[row] == backgrounds[column]) return false;
            }

            return true;
        }

        bool Stays(int column)
        {
            ReadOnlySpan<ulong> was = before.Column(column), now = after.Column(column)[..Math.Min(area.End, _end)];
            int movement = FindMovementAround(column), others = 0;
            if (now[area.Top..].ContainsAnyExcept(now[area.Top]) || was[area.Top..now.Length].ContainsAnyExcept(now[area.Top])) return false;
            for (int row = area.Top; row < Math.Min(now.Length, _rows - movement); row++)
                if (was[row + movement] != now[row]) others++;
            return others * 2 > now.Length - area.Top;
        }
    }

    // Its outline looks different where the page behind it has changed color, but the rest of it does not.
    private bool HasStayed(Area area, ScrollCells before, ScrollCells after)
    {
        int stayed = 0, end = Math.Min(area.End, _end), side = area.Right - area.Left > MostSides ? 1 : 0;
        for (int column = area.Left + side; column <= area.Right - side; column++)
        {
            ReadOnlySpan<ulong> was = before.Column(column), now = after.Column(column);
            for (int row = area.Top; row < end; row++)
                if (was[row] == now[row]) stayed++;
        }

        return stayed * 8 >= (area.Right - area.Left + 1 - (side * 2)) * (end - area.Top) * 7;
    }

    // Before, it may have taken in something above or below it that stayed only for that step.
    private bool HasStayedAround(Area area, Area last, ScrollCells before, ScrollCells after) =>
        (last.Top >= area.Top || HasStayed(last with { End = area.Top }, before, after))
        && (last.End <= area.End || HasStayed(last with { Top = area.End }, before, after));

    // While a pane beside the page still moves until it sticks, what it holds at its own bottom, such as a
    // button that collapses it, already stays. That is as wide as the pane. The mark behind the current line
    // of a menu that scrolls by itself stays as well. It reaches further than the lines, and shows another one.
    private bool IsOfPane(Area area, ScrollCells before, ScrollCells after)
    {
        int first = area.Left, last = area.Right, changed = 0;
        while (first > 0 && _movement[first - 1] != _shift) first--;
        while (last + 1 < _columns && _movement[last + 1] != _shift) last++;
        while (first < last && _movement[first] == 0) first++;
        while (last > first && _movement[last] == 0) last--;
        if (first == last || _movement.AsSpan(first, last - first + 1).Contains(_shift)
            || (area.Right - area.Left + 1) * 4 < (last - first + 1) * 3) return false;
        for (int column = Math.Max(first, area.Left); column <= Math.Min(last, area.Right); column++)
            if (!before.Column(column)[area.Top..area.End].SequenceEqual(after.Column(column)[area.Top..area.End])) changed++;
        return (area.Left >= first - 1 && area.Right <= last + 1) || changed * 2 > last - first + 1;
    }

    // Whether the page moves above and below something that stays. In a column with no more than a bit of some
    // letters, a few edges of a menu may happen to agree with that, but not in the ones beside it.
    private bool IsOverPage(Area area, ScrollCells before, ScrollCells after, int guard)
    {
        if (_lastAreas.Exists(area.Overlaps)) return true;
        int moved = 0, others = 0;
        for (int column = area.Left; column <= area.Right; column++)
        {
            ReadOnlySpan<ulong> was = before.Column(column), now = after.Column(column);
            int movement = FindMovementAround(column);
            for (int row = guard + 1; row < _end - movement; row++)
            {
                // What it has covered says nothing.
                if (now[row] == now[row - 1] || IsBehind(row) || IsBehind(row + movement) || SameEdge(was, row, now, row)) continue;
                if (SameEdge(now, row, was, row + movement)) moved++; else others++;
            }
        }

        return moved > others;

        bool IsBehind(int row) => row > area.Top - _shadowAbove && row < area.End + _shadowBelow;
    }

    // Beside the page nothing moves behind a card. It lies near the bottom of the view, far below a menu.
    private bool IsAlone(Area area, int guard, ReadOnlySpan<int> paneEnds)
    {
        if ((area.Top - guard) * 2 <= _rows - guard || area.End < _end - (_rows / 4)) return false;
        int left = Math.Max(0, area.Left - GapColumns), right = Math.Min(area.Right + GapColumns, _columns - 1);
        foreach (int end in paneEnds[left..(right + 1)])
            if (end > area.Top) return false;
        foreach (Run run in _stays)
            if (run.Column >= left && run.Column <= right && run.Top < area.Top && run.End > area.Top - (_rows / 8)) return false;
        return true;
    }

    // Near the top of the view the page may never be seen above a card. It has gone behind the card, or behind the bar at the
    // top, where what was right below that is gone. The end of a menu may be gone behind the footer.
    private bool HidesPage(Area area, ScrollCells before, ScrollCells after, int guard, ReadOnlySpan<int> paneEnds, bool isPane)
    {
        int hiding = 0, end = area.End;
        foreach (int stayed in paneEnds[area.Left..(area.Right + 1)]) end = Math.Max(end, stayed);
        for (int column = area.Left; column <= area.Right; column++)
        {
            ReadOnlySpan<ulong> was = before.Column(column), now = after.Column(column);
            // Where nothing of the page can be seen in the column, a pane may only have changed, a menu may have marked or
            // moved one of its lines, and the thumb of a scroll bar may have left its button.
            if (_movement[column] == 0 && (isPane || area.Right - area.Left <= MostSides)) continue;
            int movement = FindMovementAround(column), hidden = 0, least = _movement[column] > 0 ? 1 : MinEdges;
            for (int from = end + 1; from < Math.Min(area.End + movement, _end) && hidden < least; from++)
            {
                int row = from - movement;
                if (was[from] != was[from - 1] && !SameEdge(was, from, now, from) && (row <= guard || (row > area.Top && !SameEdge(now, row, was, from)))
                    && (least == 1 || (now[from] == now[from - 1] && IsGone(was, from, now)))) hidden++;
            }

            if (hidden == least) hiding++;
        }

        // What stays beside the page may reach a little behind it.
        return hiding * 4 > area.Right - area.Left + 1 && HasStayed(area, before, after);

        static bool IsGone(ReadOnlySpan<ulong> was, int row, ReadOnlySpan<ulong> now)
        {
            for (int at = 1; at < now.Length; at++)
                if (SameEdge(was, row, now, at)) return false;
            return true;
        }
    }

    // Between the title of a card and its button there may be nothing, but there the page does not show
    // through either.
    private static bool IsOne(Area one, Area other, ScrollCells before, ScrollCells after)
    {
        int left = Math.Max(one.Left, other.Left), right = Math.Min(one.Right, other.Right);
        if ((right - left + 1) * 2 <= Math.Max(one.Right - one.Left, other.Right - other.Left)) return false;
        int top = Math.Min(one.End, other.End), end = Math.Max(one.Top, other.Top), side = right - left > MostSides ? 1 : 0;
        for (int column = left + side; column <= right - side && top < end; column++)
            if (!before.Column(column)[top..end].SequenceEqual(after.Column(column)[top..end])) return false;
        return true;
    }

    // The first row of a bar across the bottom, which is not a part of what floats above it. A wide card stays
    // above such an edge, and the page goes on below it, even where nothing of it can be seen there.
    private int FindBar(ScrollCells before, ScrollCells after, int guard, int lastEnd)
    {
        for (int column = 0; column < _columns; column++)
            _changed[column] = guard + before.Column(column)[guard..].CommonPrefixLength(after.Column(column)[guard..]);
        for (int row = Math.Max(1, _rows - (_rows / 4)); row < _rows; row++)
        {
            int edges = 0, open = 0, solid = 0;
            for (int column = 0; column < _columns; column++)
            {
                ReadOnlySpan<ulong> was = before.Column(column), now = after.Column(column);
                if (now[row] != was[row] || now[row] == now[row - 1] || was[row] == was[row - 1] || Repeats(was, now, row, _shift)
                    || (_changed[column] < row && IsInside(was, now, row))) continue;
                edges++;
                int above = Math.Max(0, row - _cardRows);
                if (was[above..row].SequenceEqual(now[above..row])) solid++;
                ReadOnlySpan<Cover> last = _last.AsSpan(column * _rows, _rows);
                if (!was[row..].SequenceEqual(now[row..]) || (last[row - 1] == Cover.Full && last[lastEnd - 1] != Cover.Full)) open++;
            }

            if (edges * 2 >= _columns && (open * 4 < edges || solid * 8 < edges * 7)) return row;
        }

        return _rows;
    }

    // Whether an edge lies below another one of something that has stayed over the page, such as a picture in a banner.
    private bool IsInside(ReadOnlySpan<ulong> was, ReadOnlySpan<ulong> now, int row)
    {
        for (int above = row - 1; above > Math.Max(0, row - _cardRows) && was[above] == now[above]; above--)
            if (now[above] != now[above - 1] && !Repeats(was, now, above, _shift)) return was[above - 1] == now[above - 1];
        return false;
    }

    // How far what has not stayed in a column went: along with the page, or like some other part of the view.
    // No rows when nothing there has moved.
    private int FindMovement(ReadOnlySpan<ulong> was, ReadOnlySpan<ulong> now, int guard, IReadOnlyList<ScrollShift> considered, out int likely)
    {
        likely = 0;
        // If every shared row agrees, no other movement can explain more.
        if (was[_shift..].SequenceEqual(now[..^_shift]))
        {
            int moved = 0;
            for (int row = guard + 1; row < _end - _shift; row++)
                if (now[row] != now[row - 1] && !SameEdge(was, row, now, row) && ++moved == 2) return _shift;
            return 0;
        }

        int most = Count(was, now, _shift), best = most > 1 ? _shift : 0, stayed = 0, others = 0;
        for (int row = guard + 1; row < _end; row++)
        {
            if (SameEdge(was, row, now, row))
            {
                if (now[row] != now[row - 1]) stayed++;
                continue;
            }

            if (now[row] != now[row - 1] && row + _shift < _end && !SameEdge(now, row, was, row + _shift)) others++;
            if (was[row] != was[row - 1] && row - _shift > guard && !SameEdge(was, row, now, row - _shift)) others++;
        }

        // Nothing went another way than the page. The few words in a column of a table only happen to lie some
        // other way apart as well.
        if (others * 4 <= most) return best;
        // When a menu marks another of its lines, a few of them happen to agree with some movement. So do the edges
        // of the mark.
        most = Math.Max(most, stayed);
        foreach (ScrollShift other in considered)
            if (other.Rows > 0 && other.Rows != _shift && Count(was, now, other.Rows) is var count && count > most)
                (likely, most) = (other.Rows, count);
        return likely > 0 && most > MinEdges ? likely : best;

        int Count(ReadOnlySpan<ulong> was, ReadOnlySpan<ulong> now, int rows)
        {
            int count = 0;
            for (int row = guard + 1; row < _end - rows; row++)
                if (now[row] != now[row - 1] && SameEdge(now, row, was, row + rows) && !SameEdge(was, row, now, row)) count++;
            return count;
        }
    }

    // What floats over a column may leave too little of it to tell how far it went, but goes no further than
    // the pane or the page below.
    private int FindMovementAround(int column)
    {
        for (int distance = 0; distance < _columns; distance++)
        {
            if (column >= distance && _movement[column - distance] > 0) return _movement[column - distance];
            if (column + distance < _columns && _movement[column + distance] > 0) return _movement[column + distance];
        }

        return _shift;
    }

    // What a pane beside the page has shown belongs to that as long as it stays, even where the pane seems to end before it.
    private void FindPanes(ScrollCells before, ScrollCells after, int guard, ReadOnlySpan<int> paneEnds, ReadOnlySpan<ScrollColumn> kinds)
    {
        for (int first = 0, last; first < _columns; first = last + 1)
        {
            last = first;
            while (last + 1 < _columns && paneEnds[last + 1] == paneEnds[first]) last++;
            int end = IsPane(first, last, Math.Min(paneEnds[first], _rows)) ? paneEnds[first] : 0;
            for (int column = first; column <= last; column++)
            {
                ReadOnlySpan<ulong> was = before.Column(column), now = after.Column(column);
                Span<bool> ofPane = _ofPane.AsSpan(column * _rows, _rows);
                bool mayStay = kinds[column] is ScrollColumn.Pane or ScrollColumn.Page;
                for (int row = 0; row < _rows; row++) ofPane[row] = row < end || (mayStay && ofPane[row] && now[row] == was[row]);
            }
        }

        // The page still moves above a card, and a button is not as tall.
        bool IsPane(int first, int last, int end)
        {
            for (int row = guard + 1; row < end; row++)
            {
                bool stays = false;
                for (int column = first; column <= last; column++)
                {
                    if (before.Column(column)[row] != after.Column(column)[row]) return false;
                    stays |= after.Column(column)[row] != after.Column(column)[row - 1];
                }

                if (stays) return end - row >= _rows / 4;
            }

            return false;
        }
    }

    private void FindRuns(int column, ReadOnlySpan<ulong> was, ReadOnlySpan<ulong> now, int guard, ulong background, int paneEnd)
    {
        int moved = 0, changed = guard, movement = FindMovementAround(column);
        Run run = default;
        ReadOnlySpan<bool> ofPane = _ofPane.AsSpan(column * _rows, _rows);
        for (int row = guard + 1; row < _end; row++)
        {
            if (now[row] != was[row]) changed = row;
            if (now[row] == now[row - 1]) continue;
            if (!SameEdge(was, row, now, row))
            {
                if (row + movement < _rows && SameEdge(now, row, was, row + movement)) moved++;
                continue;
            }

            if (Repeats(was, now, row, movement) || Repeats(was, now, row, _shift)) continue;
            bool isOpen = row + movement < _end || row - movement > guard;
            // A frame or a plain area in between belongs to it as well.
            bool goesOn = run.Edges > 0 && (row - run.End <= _gapRows || (changed < run.End && now[row - 1] != background));
            if (!goesOn)
            {
                Add(run);
                bool floats = _last[column * _rows + row] == Cover.Full || (row >= paneEnd && !ofPane[row] && moved > 1);
                run = new Run(column, row, row, 0, floats, IsPane: !floats && ofPane[row]);
            }

            if (run is { Edges: > 0 and < MinEdges, Next: 0 } && row - run.End > _minRows) run = run with { Next = row };
            run = run with { End = row, Edges = run.Edges + 1, IsKnown = run.IsKnown || isOpen };
        }

        Add(run with { Reaches = changed < run.End && now[_end - 1] != background });
    }

    private void Add(Run run)
    {
        if (run.Edges > 0) _runs.Add(run);
    }

    // Takes in what stays beside a run and within its rows. A menu beside the page is taller, but the sides of
    // a card begin where the card does. What such a pane has shown is not a part of a card.
    private Area? Grow(int index)
    {
        Run seed = _runs[index];
        int left = seed.Column, right = left, top = seed.Top, end = seed.End, edges = 0, count = 0, reaches = 0;
        bool isKnown = false;
        for (bool grows = true; grows;)
        {
            grows = false;
            for (int other = 0; other < _runs.Count; other++)
            {
                Run run = _runs[other];
                if (run.Edges == 0 || run.IsPane != seed.IsPane || run.Column < left - GapColumns || run.Column > right + GapColumns
                    || run.Top < top - _gapRows || (run.End > end + _gapRows && Math.Abs(run.Top - top) > _minRows)) continue;
                (left, right) = (Math.Min(left, run.Column), Math.Max(right, run.Column));
                (top, end) = (Math.Min(top, run.Top), Math.Max(end, run.End));
                edges += run.Edges;
                count++;
                if (run.Reaches) reaches++;
                isKnown |= run.IsKnown;
                _runs[other] = default;
                grows = true;
            }
        }

        // Below something that ends before, the page may be plain in some columns, but not in most of them.
        if (reaches * 2 > count) end = _end;
        return edges >= MinEdges && end - top >= _minRows ? new Area(left, right, top, end, isKnown, false) : null;
    }

    private void Fill(Area area, int column)
    {
        if (column < area.Left - 1 || column > area.Right + 1) return;
        Span<Cover> covers = _covers.AsSpan(column * _rows, _rows);
        for (int row = Math.Max(0, area.Top - _shadowAbove); row < Math.Min(area.End + _shadowBelow, _end); row++)
        {
            if (row >= area.Top && row < area.End && column >= area.Left && column <= area.Right) covers[row] = Cover.Full;
            else if (covers[row] < Cover.Shadow) covers[row] = Cover.Shadow;
        }
    }
}
