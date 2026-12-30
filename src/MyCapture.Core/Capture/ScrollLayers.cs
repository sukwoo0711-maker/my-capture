using System.Runtime.InteropServices;
using static MyCapture.Core.Capture.ScrollCells;

namespace MyCapture.Core.Capture;

/// <summary>What a column of cells shows below the fixed bars at the top.</summary>
internal enum ScrollColumn : byte
{
    /// <summary>Nothing has moved here yet: an empty margin, or something that changes all the time.</summary>
    Unknown,

    /// <summary>The page, perhaps with something floating over it.</summary>
    Page,

    /// <summary>A pane beside the page that stays or moves on its own, such as a navigation menu.</summary>
    Pane,

    /// <summary>The scroll bar of the page.</summary>
    ScrollBar,
}

/// <summary>
/// Tells the page from what lies over it and beside it, by comparing two viewports whose distance is
/// known: the page has moved, bars, panes and floating buttons have not. From that it decides what
/// the picture shows at each cell of the later viewport.
/// </summary>
/// <param name="scale">The scale of the display, 1 for 100 %.</param>
internal sealed class ScrollLayers(double scale)
{
    private const int BlockRows = 8;
    private const int MinEvidence = 4;
    // Those of its rounded ends, which are as high as half the thumb is wide.
    private readonly int _maxThumbEdges = Math.Max(24, (int)(9 * scale));
    // With the parts of a column on either side of it.
    private readonly int _maxScrollBarPixels = Math.Max(64, (int)(17 * scale) + 32);
    private readonly int _arrowRows = (int)(24 * scale);
    // How much earlier the rounded end of a thumb begins in one column than in the one beside it.
    private readonly int _roundRows = (int)(4 * scale);
    // The shadow of a floating card looks different over every background.
    private readonly int _shadowRows = (int)(32 * scale);
    // Columns further apart than this belong to different parts of the view.
    private readonly int _maxGapPixels = (int)(40 * scale);
    // The rounded corners of a window, and how many more columns than one they reach into.
    private readonly int _cornerRows = (int)Math.Ceiling(8 * scale);
    private readonly int _cornerColumns = (int)Math.Ceiling(scale / 2) - 1;

    /// <summary>
    /// Stands for a cell of the picture that nothing has shown yet, because something has floated over it
    /// since it came into view.
    /// </summary>
    internal const ulong Hidden = 1;

    // Open is decided by the blocks around it, and Edge only by one that is next to it. Blank was empty until
    // now, and what has come there is taken together with what is taken around it.
    private enum Verdict : byte { None, Keep, Take, Open, Edge, Blank }

    private readonly Dictionary<ulong, int> _runs = [];
    private readonly Queue<int> _queue = [];
    private readonly ScrollFloats _floats = new(scale);
    private int _rows;
    private int _shift;
    private int _lastShift;
    private bool _isBox;
    private int _seenTop = int.MaxValue;
    // The first of the rows at the bottom that have not changed, the same or the bar at the bottom of one
    // step ago, whichever is higher, and that bar beside the page.
    private int _unchangedEnd;
    private int _coveredEnd;
    private int _lastBar;
    private int _lastPaneBar;
    private int[] _movedInRow = [];
    private int[] _heldInRow = [];
    private int[] _stayedInRow = [];
    private int[] _sources = [];
    private bool[] _hides = [];
    // The cells at which the picture keeps what floats where it begins, and the row below the last one.
    private bool[] _begins = [];
    private int _beginsEnd;
    // Those of one column that nothing floats over.
    private ulong[] _openCells = [];
    private Verdict[] _blocks = [];

    // Per column. How far it moved, and how many rows higher the picture shows its pane than the
    // viewport does, because the pane has moved less than the page.
    private int[] _movement = [];
    private int[] _drift = [];
    // The first row of the pane, the one below it, and the first row of it that the picture does not have yet.
    private int[] _paneTop = [];
    private int[] _paneEnd = [];
    private int[] _entered = [];
    // The first of these for a pane that has not moved in the step before.
    private int[] _stayedEnd = [];
    // The row of the earlier viewport below its pane, or the height of the viewport.
    private int[] _lastEnd = [];
    // The row of the later viewport that shows nothing of the pane or the scroll bar, and what it shows.
    private int[] _plainRow = [];
    private ulong[] _plain = [];
    // Whether that has once been the background right below the pane.
    private bool[] _isPlain = [];
    // The first row of what came into view where nothing has moved with the page since.
    private int[] _unsure = [];
    // The row below the track of a scroll bar.
    private int[] _trackEnd = [];
    // Whether the page has moved below the pane.
    private bool[] _pageBelow = [];
    // Whether a column still shows only the scroll bar that it has shown one step ago.
    private bool[] _isBar = [];
    // Whether something here has once stayed as it was while the page moved, as its scroll bar never does.
    private bool[] _stood = [];
    // Whether the column turned out to be a part of the pane beside it only now.
    private bool[] _joined = [];
    // Whether something above has pushed the column down while the page moved. The picture still goes on
    // with it higher than the viewport does.
    private bool[] _pushed = [];
    private bool[] _open = [];
    // The first row that may tell more than the earlier viewport did.
    private int[] _first = [];
    // Per cell of the later viewport.
    private bool[] _carried = [];

    internal ScrollColumn[] Columns { get; private set; } = [];

    /// <summary>The most common cell of each column: the background of the page or the pane.</summary>
    internal ulong[] Backgrounds { get; private set; } = [];

    /// <summary>Columns that have moved with the page at least once.</summary>
    internal bool[] Page { get; private set; } = [];

    /// <summary>The same, or empty while nothing has moved.</summary>
    internal ReadOnlySpan<bool> KnownPage => Page.AsSpan().Contains(true) ? Page : [];

    /// <summary>The same without those that now show a pane or that something floats over, unless there are no others.</summary>
    internal ReadOnlySpan<bool> OpenPage => _open.AsSpan().Contains(true) ? _open : KnownPage;

    /// <summary>The edges of the later viewport, column after column, that have come there with the page.</summary>
    internal ReadOnlySpan<bool> Carried => _carried;

    /// <summary>The first row of the later viewport that has only come into view with it.</summary>
    internal int FirstNew => _rows - _shift;

    /// <summary>How far each column moved in the last step.</summary>
    internal ReadOnlySpan<int> Movements => _movement;

    /// <summary>Rows at the top that have never shown moving content.</summary>
    internal int Top => _seenTop == int.MaxValue ? 0 : _seenTop;

    /// <summary>Rows at the top of the later viewport that may be covered.</summary>
    internal int Guard { get; private set; }

    /// <summary>Rows at the top of the later viewport that a bar covers, which may have come up only now.</summary>
    internal int Covered { get; private set; }

    /// <summary>The first row of a bar at the bottom of the page, or the height of the viewport.</summary>
    internal int BottomBar { get; private set; }

    /// <summary>The same beside the page, which a status bar spans but an input box does not.</summary>
    internal int PaneBottomBar { get; private set; }

    /// <summary>The most rows of the page in one place that nothing floats over.</summary>
    internal int OpenRows => _floats.FindOpenRows(Page, Top, BottomBar);

    /// <summary>
    /// For each row of a column at the end of the picture, the row of the later viewport to show
    /// there, or -1 to keep what it shows. Set by <see cref="Choose"/>.
    /// </summary>
    internal ReadOnlySpan<int> Sources(int column) => _sources.AsSpan(column * _rows, _rows);

    /// <summary>Which of these rows stay <see cref="Hidden"/>. Set by <see cref="Choose"/>.</summary>
    internal ReadOnlySpan<bool> Hides(int column) => _hides.AsSpan(column * _rows, _rows);

    /// <summary>
    /// The row of the later viewport with a part of a pane that the picture has further up than the viewport
    /// begins, or -1. The row in the picture is given from the top of the viewport, and so less than 0.
    /// </summary>
    internal int FindInPane(int column, int row)
    {
        int place = row + _drift[column];
        return place >= _paneTop[column] && place < Math.Min(_paneEnd[column], _entered[column]) && !_floats.Covers(column, place) ? place : -1;
    }

    /// <summary>
    /// Whether something floats over a cell of the later viewport. The picture ends with it, and goes on
    /// without it. Around it, a pane that has moved less than the page is somewhere else in the picture.
    /// </summary>
    internal bool Floats(int column, int row) => _floats.Covers(column, row) && (!Drifts(column, row) || _floats.Fills(column, row));

    /// <summary>The first row of the later viewport at which a column shows the page below what stays, or the height of the viewport.</summary>
    internal int PageBegin(int column) =>
        Page[column] ? Guard : Columns[column] == ScrollColumn.ScrollBar ? _rows : Math.Max(Guard, _paneEnd[column]);

    /// <summary>Whether the picture ends with what floats over a cell. It has not to where it begins with that, or with the bar at the top.</summary>
    internal bool EndsWith(int column, int row) => row >= Top && Floats(column, row) && !_floats.IsLeftOut(column, row);

    /// <summary>Finds what floats at the end of the picture.</summary>
    internal void FindEnd() => _floats.LeaveOut(Top);

    /// <summary>Reads the layout from the viewports before and after the page moved by <paramref name="shift"/>.</summary>
    /// <param name="before">The earlier viewport.</param>
    /// <param name="after">The later viewport.</param>
    /// <param name="shift">How far the page moved.</param>
    /// <param name="considered">Movements that parts of the view may have made instead.</param>
    /// <param name="isBox">Whether only a box inside the window moves, and so nothing beside it.</param>
    internal void Read(ScrollCells before, ScrollCells after, int shift, IReadOnlyList<ScrollShift> considered, bool isBox)
    {
        _isBox = isBox;
        int columns = after.Columns;
        if (Columns.Length != columns) Allocate(after);
        _lastShift = _shift == 0 ? _rows : _shift;
        _shift = shift;
        int reach = FindGuard(before, after), lastPage = -1;
        for (int column = 0; column < columns; column++)
        {
            Backgrounds[column] = MostCommon(after.Column(column)[Math.Min(Guard, _rows / 2)..], _runs);
            _stayedEnd[column] = Columns[column] == ScrollColumn.Pane && _movement[column] == 0 ? _paneEnd[column] : 0;
            _lastEnd[column] = _rows;
        }

        _floats.Find(before, after, Guard, shift, considered, Backgrounds, _stayedEnd, Columns);
        for (int column = 0; column < columns; column++)
        {
            _isBar[column] = Columns[column] == ScrollColumn.ScrollBar && (ShowsOnlyThumb(after.Column(column))
                || (column > 0 && _isBar[column - 1] && IsSideOfBar(before, after, column, mayStay: true)));
            Columns[column] = Weigh(column, before.Column(column), after.Column(column));
            if (_isBar[column] && Columns[column] == ScrollColumn.Page) Columns[column] = ScrollColumn.Unknown;
            if (Columns[column] == ScrollColumn.Page || (Page[column] && Columns[column] == ScrollColumn.Unknown)) lastPage = column;
            // A pane that stays may show next to nothing here for a while.
            if (_stayedEnd[column] > 0 && Columns[column] == ScrollColumn.Unknown) Columns[column] = ScrollColumn.Pane;
            _stood[column] |= !_isBar[column] && HasStood(before.Column(column), after.Column(column));
            _joined[column] = false;
        }

        FindScrollBars(before, after, lastPage + 1);
        for (int column = 0; column < columns; column++)
            if (Columns[column] == ScrollColumn.Pane) column = SettlePane(before, after, column, considered);
        for (int column = 0, last; column < columns; column = last + 1)
        {
            for (last = column; last < columns && Stands(last, before.Column(last), after.Column(last));) last++;
            if (last > column) last = Settle(before, after, column, last - 1, 0, scrolled: false);
        }

        for (int column = 0; column < columns; column++)
        {
            if (Columns[column] == ScrollColumn.Pane) continue;
            if (Columns[column] == ScrollColumn.Page) Page[column] = true;
            else if (Columns[column] == ScrollColumn.Unknown && Page[column]) Columns[column] = ScrollColumn.Page;
            _movement[column] = shift;
            if (_pushed[column]) continue;
            _entered[column] = _rows;
            if (_paneEnd[column] > shift) _paneEnd[column] -= shift;
            else if (_paneEnd[column] > 0) ForgetPane(column);
        }

        for (int column = 0; column < columns; column++)
            if (_pushed[column] && Columns[column] != ScrollColumn.Pane) column = CloseGap(after, column);

        FindBottomBar(before, after, reach);
        for (int column = 0; column < columns; column++)
        {
            _open[column] = Page[column] && Columns[column] != ScrollColumn.Pane && !_floats.IsOver(column);
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            Span<bool> carried = _carried.AsSpan(column * _rows, _rows);
            carried.Clear();
            for (int row = 1; row < _rows - shift; row++)
                carried[row] = b[row] != b[row - 1] && SameEdge(b, row, a, row + shift) && !SameEdge(a, row, b, row);
        }
    }

    private void Allocate(ScrollCells cells)
    {
        int columns = cells.Columns;
        _rows = cells.Rows;
        (Columns, Backgrounds, Page, PaneBottomBar) = (new ScrollColumn[columns], new ulong[columns], new bool[columns], _rows);
        (_movement, _drift, _paneEnd, _entered) = (new int[columns], new int[columns], new int[columns], new int[columns]);
        (_plainRow, _plain, _unsure, _pageBelow) = (new int[columns], new ulong[columns], new int[columns], new bool[columns]);
        (_movedInRow, _heldInRow, _stayedInRow, _sources, _openCells) = (new int[_rows], new int[_rows], new int[_rows], new int[columns * _rows], new ulong[_rows]);
        (_trackEnd, _stood, _joined, _pushed) = (new int[columns], new bool[columns], new bool[columns], new bool[columns]);
        (_hides, _stayedEnd, _open, _carried) = (new bool[columns * _rows], new int[columns], new bool[columns], new bool[columns * _rows]);
        (_begins, _beginsEnd, _isBar) = (new bool[columns * _rows], _rows, new bool[columns]);
        (_paneTop, _lastEnd, _isPlain, _first) = (new int[columns], new int[columns], new bool[columns], new int[columns]);
        Array.Fill(_unsure, _rows);
        Array.Fill(_trackEnd, _rows);
    }

    // Returns the lowest row of the earlier viewport from which something moved.
    private int FindGuard(ScrollCells before, ScrollCells after)
    {
        int shared = _rows - _shift;
        _unchangedEnd = FindUnchangedEnd(before, after);
        _coveredEnd = Math.Min(_unchangedEnd, PaneBottomBar);
        Array.Clear(_movedInRow);
        for (int column = 0; column < after.Columns; column++)
        {
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            for (int row = 1; row < shared; row++)
            {
                if (b[row] == b[row - 1] || !SameEdge(b, row, a, row + _shift) || SameEdge(a, row, b, row)) continue;
                _movedInRow[row]++;
            }
        }

        // A few edges may only happen to be the same, such as those of a number that goes up in a bar.
        int first = 0, last = shared - 1;
        for (int seen = 0; first < shared && (seen += _movedInRow[first]) < MinEvidence;) first++;
        for (int seen = 0; last >= first && (seen += _movedInRow[last]) < MinEvidence;) last--;
        int reach = last + _shift;
        if (first == shared)
        {
            // An empty view does not tell what covers it. What has gone was not covered, and what the bar at the
            // bottom covered is in view now.
            int bar = Math.Min(_unchangedEnd, BottomBar == 0 ? _rows : BottomBar);
            (first, reach) = FindGone(before, after);
            Guard = Math.Min(first, Math.Max(Top, bar - _shift));
            Covered = Math.Clamp(Guard, Top, Top + (_rows / 6));
            return reach;
        }

        first = FindCoveredEnd(before, after, first);
        // An edge lies between two rows, and both have moved.
        if (first > 0) first--;
        Covered = Guard = _seenTop == int.MaxValue || IsBar(before, after, first) ? first : _seenTop;
        _seenTop = Math.Min(_seenTop, first);
        return reach;
    }

    // A bar at the top may show something else each time, as an editor does that keeps the first line of a
    // function in view. A few edges of it happen to agree with the movement, but far more do not. Returns the
    // first row below it that has moved.
    private int FindCoveredEnd(ScrollCells before, ScrollCells after, int first)
    {
        int limit = Math.Min(first + (_rows / 6), _rows - _shift), end = first, most = MinEvidence, columns = 0;
        Array.Clear(_heldInRow);
        Array.Clear(_stayedInRow);
        for (int column = 0; column < after.Columns; column++)
        {
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            int moved = 0;
            for (int row = limit; row < _rows - _shift; row++)
                if (b[row] != b[row - 1]) moved += SameEdge(b, row, a, row + _shift) ? 1 : -1;
            // A pane beside the page covers nothing.
            if (moved <= 0) continue;
            columns++;
            for (int row = first; row < limit; row++)
            {
                if (b[row] == b[row - 1] || SameEdge(b, row, a, row + _shift)) continue;
                _heldInRow[row]++;
                if (SameEdge(b, row, a, row)) _stayedInRow[row]++;
            }
        }

        for (int row = first, held = 0; row < limit; row++)
        {
            // What has stayed is a card, or a line of the bar.
            held += _heldInRow[row] - _stayedInRow[row] - _movedInRow[row];
            // A line across the page may lie below what happens to have moved. If it only changed on the page, the
            // picture keeps what the earlier viewport shows above it, which is the same.
            if (held > most || (columns >= MinEvidence && _heldInRow[row] * 4 > columns * 3)) (most, end) = (Math.Max(held, most), row + 1);
        }

        while (end < limit && _movedInRow[end] == 0) end++;
        return end;
    }

    // A bar can slide in while the page moves. A taller stretch without movement of its own is rather a picture
    // that has only now been loaded, unless it stays, or ends with a line across the page and hides what was there.
    private bool IsBar(ScrollCells before, ScrollCells after, int end)
    {
        Array.Clear(_heldInRow);
        int columns = 0, stay = 0, hide = 0, plain = 0;
        for (int column = 0; column < after.Columns; column++)
        {
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            bool stays = false, hides = false;
            for (int row = Top + 1; row <= end; row++)
            {
                if (b[row] != b[row - 1])
                {
                    _heldInRow[row]++;
                    stays |= a[row] != a[row - 1] && a[row - 1] == b[row - 1];
                }

                hides |= a[row + _shift] != a[row + _shift - 1] && !SameEdge(b, row, a, row + _shift);
            }

            if (!Page[column]) continue;
            columns++;
            if (stays) stay++;
            if (hides) hide++;
            if (!b[Top..Math.Min(Top + BlockRows, _rows)].ContainsAnyExcept(b[Top])) plain++;
        }

        int last = end;
        for (int edges = 0; last > Top && (edges += _heldInRow[last]) < MinEvidence;) last--;
        return last - Top <= _rows / 6 || stay * 4 > columns * 3
            || (last - Top <= _rows / 3 && _heldInRow[last] * 4 > columns * 3 && plain * 4 > columns * 3 && hide * 4 > columns);
    }

    private (int First, int Last) FindGone(ScrollCells before, ScrollCells after)
    {
        int first = _rows - _shift, last = 0;
        for (int row = 1, gone = 0; row < Math.Min(_rows, Top + _shift); row++)
        {
            int start = row;
            for (int column = 0; column < after.Columns; column++)
            {
                ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
                if (a[row] == a[row - 1] || SameEdge(a, row, b, row)) continue;
                (gone, last) = (gone + 1, row);
                // It may have begun right below the bar at the top.
                if (a[row - 1] != b[row - 1]) start = row - 1;
            }

            if (gone >= MinEvidence) first = Math.Min(first, start);
        }

        return (first, last);
    }

    // Whether the page's movement explains a column by itself. What contradicts it may be a pane, but not
    // where the page comes out from under a bar.
    private ScrollColumn Weigh(int column, ReadOnlySpan<ulong> before, ReadOnlySpan<ulong> after)
    {
        int moved = 0, against = 0, near = 0;
        // The page below a pane has come no further up than this, and says nothing about the pane.
        int below = Columns[column] == ScrollColumn.Pane && _paneEnd[column] < _rows ? _paneEnd[column] - _shift : 0;
        for (int row = Guard + 1; row < _coveredEnd - _shift; row++)
        {
            if (row == below && moved + against > 1) break;
            if (after[row] == after[row - 1] || _floats.Covers(column, row)) continue;
            bool stayed = SameEdge(before, row, after, row);
            // What comes out from below something that floats has not been seen before.
            if (_floats.Covers(column, row + _shift) && (!stayed || HasMoved(before, after, row, _shift))) continue;
            if (SameEdge(after, row, before, row + _shift))
            {
                if (!stayed) moved++;
            }
            else if (stayed && row <= Guard + BlockRows) near++;
            else against++;
        }

        // The last rows of a shadow below the bar at the top.
        if (near > MinEvidence) against += near;
        return moved > 1 && moved > against ? ScrollColumn.Page
            : against > 1 || (_isBox && !Page[column] && moved == 0) ? ScrollColumn.Pane : ScrollColumn.Unknown;
    }

    // Whether a column beside the page shows the same at the same place, although all of it is too far down
    // to tell whether the page would have moved it there. Near the bottom it may as well float.
    private bool Stands(int column, ReadOnlySpan<ulong> before, ReadOnlySpan<ulong> after)
    {
        if (Page[column] || Columns[column] != ScrollColumn.Unknown) return false;
        int edges = 0, end = 0;
        for (int row = Guard + 1; row < _coveredEnd; row++)
        {
            if (before[row] != after[row]) return false;
            if (after[row] == after[row - 1] || !SameEdge(before, row, after, row) || HasMoved(before, after, row, _shift)) continue;
            // The shadow of what floats beside it, or a part of that.
            for (int beside = Math.Max(0, column - 1); beside <= Math.Min(column + 1, Page.Length - 1); beside++)
                if (_floats.Covers(beside, row)) return false;
            // The frame of a window has corners as well.
            if (row < _coveredEnd - BlockRows) (edges, end) = (edges + 1, row);
        }

        return edges >= MinEvidence && end < _rows * 3 / 4;
    }

    // Whether something floats over a cell of the later viewport, or has floated over it before it moved.
    private bool IsCovered(int column, int row, int movement) =>
        _floats.Covers(column, row) || (row + movement < _rows && _floats.Covers(column, row + movement));

    // The arrows at the ends of a scroll bar always stay.
    private bool HasStood(ReadOnlySpan<ulong> before, ReadOnlySpan<ulong> after)
    {
        int start = Guard + _arrowRows, end = _unchangedEnd - _arrowRows;
        return start < end && before[Guard.._unchangedEnd].SequenceEqual(after[Guard.._unchangedEnd])
            && after[start..end].ContainsAnyExcept(after[start]);
    }

    // Decides what the neighbouring columns from the first one on are that the page's movement does
    // not explain, and returns the last of them.
    private int SettlePane(ScrollCells before, ScrollCells after, int first, IReadOnlyList<ScrollShift> considered)
    {
        int last = FindLastOfPane(before, after, first);
        int movement = FindPaneMovement(before, after, first, last, considered);
        // One that has a scroll bar of its own may have been scrolled by itself. Then it stays where it is.
        bool scrolled = movement != 0 && _stood[last] && IsScrollBar(before.Column(last), after.Column(last), Guard, _coveredEnd, exact: true);
        if (scrolled && (movement < 0 || movement == _shift)) movement = 0;
        // All that it shows may be too far down to tell whether the page would have moved it there.
        if (movement < 0 && _stayedEnd[first] > 0 && ShowsTheSame(before, after, first, last, _stayedEnd[first])) movement = 0;
        if (movement < 0 || movement == _shift)
        {
            for (int column = first; column <= last; column++)
                Columns[column] = movement == _shift ? ScrollColumn.Page : ScrollColumn.Unknown;
            return last;
        }

        // The text of a pane may have come up with the page before it stuck, while its frame showed nothing yet.
        while (movement >= 0 && last + 1 < after.Columns && Columns[last + 1] == ScrollColumn.Pane && WereOne(last, last + 1)
            && FindLastOfPane(before, after, last + 1) is var next
            && FindPaneMovement(before, after, last + 1, next, considered) == movement) last = next;
        return Settle(before, after, first, last, movement, scrolled);
    }

    // Whether two columns were parts of the same pane in the step before, or neither showed one.
    private bool WereOne(int column, int other) => _paneEnd[column] <= Guard ? _paneEnd[other] <= Guard
        : _paneEnd[column] == _paneEnd[other] && _drift[column] == _drift[other];

    // The last one of the neighbouring columns that belong together with the first one.
    private int FindLastOfPane(ScrollCells before, ScrollCells after, int first)
    {
        int last = first, near = first;
        for (int column = first + 1; column < Columns.Length && Page[column] == Page[first]; column++)
        {
            if (Columns[column] == ScrollColumn.Pane) last = near = column;
            else if (Columns[column] != ScrollColumn.Unknown || after.Left(column) - after.Left(near) > _maxGapPixels) break;
            else if (Stays(before.Column(column), after.Column(column))) near = column;
        }

        return last;
    }

    // Whether the few lines that a column shows have all stayed, such as the ends of long ones in a list.
    private bool Stays(ReadOnlySpan<ulong> before, ReadOnlySpan<ulong> after)
    {
        bool shows = false;
        for (int row = Guard + 1; row < _coveredEnd; row++)
        {
            if (after[row] == after[row - 1]) continue;
            if (!SameEdge(before, row, after, row)) return false;
            shows = true;
        }

        return shows;
    }

    private int Settle(ScrollCells before, ScrollCells after, int first, int last, int movement, bool scrolled)
    {
        if (first > 0 && Columns[first - 1] == ScrollColumn.Pane && _movement[first - 1] == movement
            && (_paneEnd[first] <= Guard || _drift[first] + _shift - movement == _drift[first - 1]))
        {
            // The pane to the left, which shows something here for the first time. Another pane right beside it
            // has a place of its own in the picture.
            for (int column = first; column <= last; column++)
            {
                Columns[column] = ScrollColumn.Pane;
                _joined[column] = _drift[column] != _drift[first - 1];
                (_movement[column], _drift[column]) = (movement, _drift[first - 1]);
                (_paneTop[column], _paneEnd[column], _lastEnd[column]) = (_paneTop[first - 1], _paneEnd[first - 1], _lastEnd[first - 1]);
                (_entered[column], _pushed[column]) = (_entered[first - 1], _pushed[first - 1]);
            }

            return last;
        }

        while (first > 0 && (StillBelongs(before, after, first - 1, first) || GoesAlong(before, after, first - 1, movement))) first--;
        while (last + 1 < after.Columns && (StillBelongs(before, after, last + 1, last) || GoesAlong(before, after, last + 1, movement))) last++;
        ForgetGone(first, last, movement);
        int top = FindPaneTop(before, after, first, last, movement);
        int end = scrolled ? _paneEnd[first] : FindPaneEnd(before, after, first, last, movement);
        // A pane that reaches the bottom goes on to show its own content until it sticks.
        int entered = movement > 0 && end >= _rows - movement - (_rows / 8)
            ? FindPaneReach(before, after, first, last, movement) + 1 - movement : _rows;
        int goesOn = entered < _rows ? FindBand(after, first, last, entered, _rows) : _rows;
        // What a bar at the bottom has covered comes into view with the pane.
        bool isMap = FindLikelyMovement(first) is > 0 and var likely && Math.Abs(movement - likely) <= 1;
        if (_paneEnd[first] > Guard && movement > 0 && (scrolled || end >= _coveredEnd - movement - _shadowRows))
            end = FindBand(after, first, last, Math.Min(end, _paneEnd[first] - movement) - 1, isMap ? _coveredEnd : end);
        for (int column = first; column <= last; column++)
        {
            bool had = _paneEnd[column] > Guard, stuck = had && !_pushed[column];
            int drift = had ? _drift[column] : 0;
            Columns[column] = ScrollColumn.Pane;
            if (had) _lastEnd[column] = _paneEnd[column];
            (_movement[column], _drift[column], _paneTop[column]) = (movement, drift + _shift - movement, top);
            (_paneEnd[column], _entered[column]) = stuck || entered == _rows ? (end, _rows) : (goesOn, entered);
            _pushed[column] = !stuck && entered < _rows && goesOn == _rows && _drift[column] > 0;
            // The picture had no room for these when the pane moved further than the page.
            if (drift < 0) (_paneEnd[column], _entered[column]) = (_rows, Math.Min(_entered[column], _rows + drift - movement));
            if (movement == 0) _floats.Stay(column);
        }

        if (movement == 0) _floats.Cross(first, last, before, after, Backgrounds);
        return last;
    }

    // A pane that has gone tells nothing about the next one. Nor does the shadow of a bar at the top, which has
    // stayed in the few columns that the edges of a pane share with it, once that pane moves on its own.
    private void ForgetGone(int first, int last, int movement)
    {
        int others = 0;
        for (int column = first; column <= last; column++)
            if (_paneEnd[column] > Guard) others++;
        bool isNew = movement > 0 && others * 4 <= last - first + 1;
        for (int column = first; column <= last; column++)
            if (_paneEnd[column] > 0 && (isNew || _paneEnd[column] <= Guard)) ForgetPane(column);
    }

    private void ForgetPane(int column) => (_paneEnd[column], _plain[column], _isPlain[column]) = (0, 0, false);

    private bool ShowsTheSame(ScrollCells before, ScrollCells after, int first, int last, int end)
    {
        bool shows = false;
        for (int column = first; column <= last; column++)
        {
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            for (int row = Guard + 1; row < Math.Min(end, _rows); row++)
            {
                if (a[row] != b[row]) return false;
                shows |= b[row] != b[row - 1] && SameEdge(a, row, b, row) && !_floats.Covers(column, row);
            }
        }

        return shows;
    }

    // Whether a column that shows too little to tell was a part of the pane beside it so far, and nothing in it
    // has moved with the page.
    private bool StillBelongs(ScrollCells before, ScrollCells after, int column, int beside)
    {
        if (Columns[column] != ScrollColumn.Unknown || _paneEnd[column] <= Guard || !WereOne(column, beside)) return false;
        ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
        for (int row = Guard + 1; row < Math.Min(_paneEnd[column], _coveredEnd) - _shift; row++)
            if (b[row] != b[row - 1] && SameEdge(b, row, a, row + _shift) && !SameEdge(a, row, b, row)) return false;
        return true;
    }

    // Whether the few lines that a column shows have moved with the pane beside it, and none with the page.
    private bool GoesAlong(ScrollCells before, ScrollCells after, int column, int movement)
    {
        if (movement <= 0 || Columns[column] != ScrollColumn.Unknown) return false;
        ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
        int moved = 0;
        for (int row = Guard + 1; row < _coveredEnd - movement; row++)
        {
            if (b[row] == b[row - 1] || SameEdge(a, row, b, row) || _floats.Covers(column, row)) continue;
            bool isPane = SameEdge(b, row, a, row + movement), isPage = row + _shift < _rows && SameEdge(b, row, a, row + _shift);
            if (isPage && !isPane) return false;
            if (isPane && !isPage) moved++;
        }

        return moved > 0;
    }

    // How far a pane that has moved less than the page goes on to move, as the small map of a text does beside
    // it: by the same part of what the page does. No rows for any other pane.
    private int FindLikelyMovement(int column) => _movement[column] > 0 && _movement[column] < _lastShift
        ? ((_movement[column] * _shift) + (_lastShift / 2)) / _lastShift : 0;

    /// <summary>
    /// The movement that explains most of the upper part of these columns, or -1. Only the upper part
    /// counts: a button or a chat window floats over the lower part of a page that moves, and below a
    /// pane that stays the end of the page comes into view.
    /// </summary>
    private int FindPaneMovement(ScrollCells before, ScrollCells after, int first, int last, IReadOnlyList<ScrollShift> considered)
    {
        int edges = 0, best = -1, most = 0, next = 0, near = 0;
        for (int column = first; column <= last; column++)
        {
            ReadOnlySpan<ulong> b = after.Column(column);
            for (int row = Guard + 1; row < _coveredEnd - _shift; row++)
                if (b[row] != b[row - 1] && !IsCovered(column, row, _shift)) edges++;
        }

        int limit = Math.Max(24, edges / 2);
        bool isFound = FindBest();
        if (!isFound && limit < edges)
        {
            // A menu may mark another item in the upper part than before. Then the rest of it has to tell.
            limit = edges;
            isFound = FindBest();
        }

        return isFound ? best : _isBox && edges == 0 ? 0 : -1;

        bool FindBest()
        {
            (best, most, next, near) = (-1, 0, 0, 0);
            // The lines of a table fit both, and belong to the page.
            Try(_shift);
            Try(0);
            foreach (ScrollShift other in considered)
                if (other.Rows != _shift) Try(other.Rows);
            if (FindLikelyMovement(first) is > 0 and var likely)
                for (int rows = likely - 1; rows <= likely + 1; rows++) Try(rows);
            int enough = Math.Min(limit, edges);
            // Every line of a small map is placed on a whole pixel, so some move one more than others. Text is drawn
            // differently once its pane sticks, so a part is enough if nothing else fits.
            return (most + near) * 2 > enough || (most * 4 > enough && most > next * 2);
        }

        void Try(int movement)
        {
            int seen = 0, explained = 0;
            for (int row = Guard + 1; row < _coveredEnd - Math.Max(movement, _shift) && seen < limit; row++)
            {
                for (int column = first; column <= last; column++)
                {
                    ReadOnlySpan<ulong> b = after.Column(column);
                    if (b[row] == b[row - 1] || IsCovered(column, row, movement)) continue;
                    seen++;
                    if (SameEdge(b, row, before.Column(column), row + movement)) explained++;
                }
            }

            bool isNear = best > 0 && movement > 0 && Math.Abs(movement - best) == 1;
            if (explained > most) (most, best, next, near) = (explained, movement, isNear ? next : most, isNear ? most : 0);
            else if (isNear) near = Math.Max(near, explained);
            else next = Math.Max(next, explained);
        }
    }

    // The first row of the later viewport that moved with the pane. The page may have gone on above it, such as
    // the color behind a menu that is about to stick.
    private int FindPaneTop(ScrollCells before, ScrollCells after, int first, int last, int movement)
    {
        int top = _rows;
        for (int column = first; column <= last; column++)
        {
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            for (int row = Guard + 1; row < Math.Min(top, _rows - Math.Max(_shift, movement)); row++)
                if (b[row] != b[row - 1] && SameEdge(b, row, a, row + movement) && !SameEdge(b, row, a, row + _shift)) top = row;
        }

        return top < _rows ? top - 1 : Guard;
    }

    // The row of the later viewport below the last one that moved with the pane, before a long stretch
    // that did not: a button at the very bottom floats. Below it only the page may follow. Where
    // something else has changed, such as a submenu that has opened, the pane goes on.
    private int FindPaneEnd(ScrollCells before, ScrollCells after, int first, int last, int movement)
    {
        int end = Guard, moved = 0, changed = 0;
        // Nothing else stays like a pane does, so parts of it may be further apart.
        int stays = movement == 0 ? FindPageBelow(before, after, first, last) : 0;
        for (int row = Guard + 1; row < _rows - movement && (end == Guard || row - end <= _rows / 8 || row < stays); row++)
        {
            for (int column = first; column <= last; column++)
            {
                ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
                // Every line of text is placed on a whole pixel, so some move one more than others.
                if (b[row] == b[row - 1] || _floats.Covers(column, row) || !(SameEdge(b, row, a, row + movement)
                    || (movement > 0 && SameEdge(b, row, a, row + movement - 1))
                    || (movement > 0 && row + movement + 1 < _rows && SameEdge(b, row, a, row + movement + 1)))) continue;
                end = row + 1;
                break;
            }
        }

        if (movement == 0 && end > Guard) end = FindRecoloredEnd(before, after, first, last, end);
        int shadow = end, changedEnd = end, below = 0;
        for (int column = first; column <= last; column++)
        {
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            // The shadow of what lies beside the pane reaches into its outermost columns.
            bool isInner = last - first < MinEvidence || (column > first && column < last);
            _pageBelow[column] = false;
            for (int row = end + 1; row < _rows - _shift; row++)
            {
                if (b[row] == b[row - 1] || SameEdge(a, row, b, row) || IsCovered(column, row, _shift)) continue;
                if (SameEdge(b, row, a, row + _shift))
                {
                    moved++;
                    _pageBelow[column] = true;
                }
                else if (row < end + _shadowRows) shadow = Math.Max(shadow, row + 1);
                else if (isInner) (changed, changedEnd) = (changed + 1, Math.Max(changedEnd, row + 1));
            }
        }

        if (_isBox) return _rows;
        if (changed <= moved) return shadow;
        for (int column = first; column <= last; column++)
        {
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            for (int row = changedEnd; row < _rows - _shift; row++)
                if (b[row] != b[row - 1] && SameEdge(b, row, a, row + _shift) && !IsCovered(column, row, _shift)) below++;
        }

        return below >= MinEvidence ? changedEnd : _rows;
    }

    // What marks the current line of a menu gives it other colors, but every edge keeps its place.
    private int FindRecoloredEnd(ScrollCells before, ScrollCells after, int first, int last, int stayed)
    {
        int end = stayed;
        for (int next = end; ; end = next)
        {
            int kept = 0, others = 0;
            for (int row = end; row < Math.Min(Math.Max(end + _shadowRows, _stayedEnd[first]), _coveredEnd); row++)
            {
                int same = 0, different = 0;
                for (int column = first; column <= last; column++)
                {
                    ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
                    bool was = a[row] != a[row - 1], now = b[row] != b[row - 1];
                    if (!was && !now) continue;
                    if (was && now && !(row + _shift < _rows && SameEdge(b, row, a, row + _shift))
                        && !(row - _shift > Guard && SameEdge(a, row, b, row - _shift))) same++;
                    else different++;
                }

                // The color behind the line begins and ends in a row of its own.
                if (same > different) (kept, next) = (kept + 1, row + 1);
                else if (different > 0) others++;
            }

            if (next == end || kept < MinEvidence || kept < others * 2) break;
        }

        if (end == stayed) return end;
        // The color behind that line may go on below its text.
        int below = end;
        for (int column = first; column <= last; column++)
        {
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            for (int row = end; row < Math.Min(end + BlockRows, _coveredEnd) && b[row] == b[row - 1] && a[row] != b[row];) below = Math.Max(below, ++row);
        }

        return below;
    }

    // The first row of the later viewport where the page moves in these columns.
    private int FindPageBelow(ScrollCells before, ScrollCells after, int first, int last)
    {
        int end = _coveredEnd;
        for (int column = first; column <= last; column++)
        {
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            for (int row = Guard + 1; row < Math.Min(end, _rows - _shift); row++)
                if (b[row] != b[row - 1] && SameEdge(b, row, a, row + _shift) && !SameEdge(a, row, b, row)) end = row;
        }

        return end;
    }

    // The first row from the given one on where something wider than the pane begins, or else the other one.
    private int FindBand(ScrollCells after, int first, int last, int start, int otherwise)
    {
        for (int row = Math.Max(1, start); row < _coveredEnd; row++)
            if (IsBand(after, first, last, row)) return row;
        return otherwise;
    }

    // Whether something wider than these columns begins at a row, such as the footer of the page. It looks the
    // same from one of them to what moves with the page, unlike cards that happen to end side by side. A card
    // may float over a part of it.
    private bool IsBand(ScrollCells after, int first, int last, int row)
    {
        int left = -1, right = -1;
        for (int column = first; column <= last; column++)
        {
            if (_floats.Covers(column, row)) continue;
            if (!Begins(column)) return false;
            if (left < 0) left = column;
            right = column;
        }

        return left >= 0 && (ReachesPage(left, -1) || ReachesPage(right, 1));

        bool Begins(int column) => after.Column(column)[row] != after.Column(column)[row - 1];

        bool ReachesPage(int from, int step)
        {
            for (int column = from + step; column >= 0 && column < after.Columns; column += step)
            {
                if (_floats.Covers(column, row) || Columns[column] == ScrollColumn.ScrollBar) continue;
                if (after.Column(column)[row] != after.Column(from)[row] || !Begins(column)) return false;
                if (Page[column]) return true;
            }

            return false;
        }
    }

    // Columns that something has pushed down, such as an advertisement that has loaded above them, and that
    // go with the page again. The space it has taken belongs where they show nothing, or above what is wider
    // than they are. Returns the last of them.
    private int CloseGap(ScrollCells after, int first)
    {
        int last = first, plain = 0, row = _rows - _shift;
        while (last + 1 < after.Columns && _pushed[last + 1] && _drift[last + 1] == _drift[first] && Columns[last + 1] != ScrollColumn.Pane) last++;
        for (; row < _rows && plain < BlockRows && !IsBand(after, first, last, row); row++) plain = IsPlain(row) ? plain + 1 : 0;
        for (int column = first; column <= last; column++)
            (_paneEnd[column], _entered[column], _pushed[column]) = (row, _rows - _shift, row == _rows);
        return last;

        bool IsPlain(int row)
        {
            for (int column = first; column <= last; column++)
                if (after.Column(column)[row] != _plain[column]) return false;
            return true;
        }
    }

    // The lowest row of the earlier viewport that moved with the pane. What the pane holds at its own
    // bottom, such as a button that collapses it, is below.
    private int FindPaneReach(ScrollCells before, ScrollCells after, int first, int last, int movement)
    {
        int reach = movement;
        for (int column = first; column <= last; column++)
        {
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            for (int row = _rows - 1; row > reach; row--)
                if (a[row] != a[row - 1] && SameEdge(b, row - movement, a, row) && !SameEdge(a, row, b, row)) reach = row;
        }

        return reach;
    }

    // Beside the page, a thumb of plain color moves along its track. The bar is narrow.
    private void FindScrollBars(ScrollCells before, ScrollCells after, int column)
    {
        for (int next; column < after.Columns; column = Math.Max(next, column + 1))
        {
            for (next = column; next < after.Columns && (_isBar[next] || (!_stood[next] && !_floats.Moves(next)))
                && (_isBar[next] || IsScrollBar(before.Column(next), after.Column(next), Guard, _unchangedEnd, exact: false)
                    || ComesOut(before.Column(next), after.Column(next))
                    ? next == column || ChangesWithBar(before, after, next) : next > column && IsSideOfBar(before, after, next, mayStay: false));) next++;
            if (after.Left(next) - after.Left(column) > _maxScrollBarPixels) continue;
            if (next > column && (GoesOn(before, after, column, column - 1) || GoesOn(before, after, next - 1, next))) continue;
            Columns.AsSpan(column, next - column).Fill(ScrollColumn.ScrollBar);
            for (int bar = column; bar < next; bar++) _floats.Remove(bar);
        }
    }

    // Whether a column shows nothing but a thumb on its track. While the page grows, the thumb goes up again, or stays
    // where it is.
    private bool ShowsOnlyThumb(ReadOnlySpan<ulong> cells)
    {
        int first = 0, last = 0, edges = 0;
        for (int row = Guard + _arrowRows + 1; row < _unchangedEnd - _arrowRows; row++)
        {
            if (cells[row] == cells[row - 1]) continue;
            if (edges++ == 0) first = row;
            last = row;
        }

        return edges <= _maxThumbEdges && (last - first <= _roundRows || (cells[first - 1] == cells[last] && IsThumb(cells, first, last)));
    }

    // Whether a thumb reaches below the bars at the top only now. They cover the page, but not the scroll bar beside it.
    private bool ComesOut(ReadOnlySpan<ulong> before, ReadOnlySpan<ulong> after)
    {
        int end = _unchangedEnd - _arrowRows;
        return Guard < end && !before[Guard..end].ContainsAnyExcept(before[Guard]) && after[Guard..end].ContainsAnyExcept(before[Guard])
            && IsScrollBar(before, after, 0, _unchangedEnd, exact: false);
    }

    // Whether what has changed in a column lies beside what has changed in the one before it, or the other way around. What
    // marks the current line of a menu may reach as far as the scroll bar.
    private bool ChangesWithBar(ScrollCells before, ScrollCells after, int column)
    {
        ReadOnlySpan<ulong> was = before.Column(column), now = after.Column(column);
        ReadOnlySpan<ulong> barWas = before.Column(column - 1), bar = after.Column(column - 1);
        int here = 0, there = 0;
        for (int row = Guard + 1; row < _unchangedEnd - _arrowRows; row++)
        {
            if (was[row] == now[row]) there += barWas[row] == bar[row] ? 0 : 1;
            else if (barWas[row] == bar[row]) here++;
        }

        return Math.Min(here, there) <= _roundRows;
    }

    // The side of a thumb may share a column with the outline of the window, which hardly ever looks the same from one row
    // to the next. All that has changed there lies beside what has changed of the thumb, and where that is not, there
    // is only its track.
    private bool IsSideOfBar(ScrollCells before, ScrollCells after, int column, bool mayStay)
    {
        ReadOnlySpan<ulong> was = before.Column(column), now = after.Column(column);
        ReadOnlySpan<ulong> barWas = before.Column(column - 1), bar = after.Column(column - 1);
        ulong track = Backgrounds[column - 1];
        int changed = 0, edges = 0;
        for (int row = Guard + 1; row < _unchangedEnd - _arrowRows; row++)
        {
            if (was[row] == now[row]) continue;
            if (barWas[row] == bar[row]) return false;
            changed++;
            if (bar[row] == track ? now[row] != now[row - 1] : barWas[row] == track && was[row] != was[row - 1]) edges++;
        }

        return (changed > 0 || mayStay) && edges * 4 <= changed;
    }

    // Whether both ends of what has moved in a column go on in the one beside it, as what marks the current
    // line of a menu does. A thumb is narrow.
    private bool GoesOn(ScrollCells before, ScrollCells after, int column, int other)
    {
        if (other < 0 || other >= after.Columns) return false;
        ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column), c = after.Column(other);
        int ends = 0;
        for (int row = Guard + 2; row < _unchangedEnd - _arrowRows; row++)
        {
            if (b[row] == b[row - 1] || SameEdge(a, row, b, row)) continue;
            if (c[row] == c[row - 1] || c[row - 1] != c[row - 2] || c[row] != c[row + 1]) return false;
            ends++;
        }

        return ends > 1;
    }

    // A thumb has one color between its ends, or the same above and below a mark in its middle. The strokes of
    // a few letters are shorter, and between two lines of text there is only the background.
    private static bool IsThumb(ReadOnlySpan<ulong> cells, int top, int end)
    {
        ulong track = cells[top - 1];
        int plain = 0, rows = 0;
        for (int row = top, next; row < end; row = next)
        {
            for (next = row + 1; next < end && cells[next] == cells[row];) next++;
            if (cells[row] == track) continue;
            rows += next - row;
            if (next - row >= BlockRows) plain += next - row;
        }

        return plain > 0 && plain * 2 >= rows;
    }

    // A few edges leave their places for as few others: the thumb moves down, and less than the page moves up.
    private bool IsScrollBar(ReadOnlySpan<ulong> before, ReadOnlySpan<ulong> after, int start, int end, bool exact)
    {
        Span<int> left = stackalloc int[_maxThumbEdges], entered = stackalloc int[_maxThumbEdges];
        int lefts = 0, enters = 0, held = 0, shared = 0, followed = 0, down = 0, up = 0, moved = 0;
        bool isOne = true;
        // A bar at the bottom may show text that has changed.
        if (_floats.End is > 0 and var bar && bar < end && after[bar] != after[bar - 1] && SameEdge(before, bar, after, bar)) end = bar;
        for (int row = start + 1; row < end - _arrowRows; row++)
        {
            if (SameEdge(before, row, after, row))
            {
                if (after[row] != after[row - 1] && row > Guard + _arrowRows && ++held > MinEvidence) return false;
                continue;
            }

            if (before[row] != before[row - 1])
            {
                if (lefts == _maxThumbEdges) return false;
                left[lefts++] = row;
            }

            if (after[row] == after[row - 1]) continue;
            if (enters == _maxThumbEdges) return false;
            entered[enters++] = row;
            if (row >= _rows - _shift) continue;
            shared++;
            if (before[row + _shift] != before[row + _shift - 1]) followed++;
        }

        if (lefts == 0 || enters == 0) return false;
        int lowest = Math.Max(0, end - _arrowRows - 1);
        if (!IsThumb(after, entered[0], lowest + 1)) return false;
        // Two views that share a part of the page have thumbs that do so as well. A line of text that has come
        // into view may be anywhere.
        if (!exact && before[left[0] - 1] == before[lowest] && entered[0] > left[lefts - 1]) return false;
        foreach (int from in left[..lefts])
        {
            foreach (int to in entered[..enters])
            {
                if (!SameEdge(before, from, after, to)) continue;
                if (IsThumbMovement(to - from)) down++; else up++;
                isOne &= moved == 0 || moved == to - from;
                moved = to - from;
            }
        }

        // The ends of a thumb between two pixels look different each time. At the end of the page the lower one
        // lies next to the arrow.
        return down + up > 0 ? down > up && (isOne || !exact) : !exact && lefts > 1 && enters > 1 && followed * 2 <= shared
            && IsThumbMovement(entered[0] - left[0])
            && (before[lowest] != after[lowest] || IsThumbMovement(entered[enters - 1] - left[lefts - 1]));

        bool IsThumbMovement(int rows) => rows > 0 && rows < _shift;
    }

    private void FindBottomBar(ScrollCells before, ScrollCells after, int reach)
    {
        int others = 0, spanned = 0;
        (_lastBar, _lastPaneBar) = (BottomBar == 0 ? _rows : BottomBar, PaneBottomBar);
        BottomBar = PaneBottomBar = _rows;
        for (int column = 0; column < after.Columns; column++)
        {
            if (Columns[column] != ScrollColumn.Page) continue;
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            for (int row = Math.Max(reach + 1, Guard + 1); row < BottomBar; row++)
            {
                if (_floats.Covers(column, row) && row < _floats.WideTop) continue;
                if (b[row] != b[row - 1] && SameEdge(a, row, b, row) && !Repeats(a, b, row, _shift)) BottomBar = row;
            }
        }

        // In every column the page may have text right above it.
        if (BottomBar == _rows && _lastBar < _rows && HasStayedFrom(_lastBar)) BottomBar = _lastBar;
        if (BottomBar == _rows) return;
        while (BottomBar > reach + 1 && IsBarRow(before, after, BottomBar - 1)) BottomBar--;
        for (int column = 0; column < after.Columns; column++)
        {
            if (Columns[column] == ScrollColumn.Page) continue;
            others++;
            // Its edge is a line or a color of its own, unlike one of text. Text may show through the shadow
            // above the bar, so any edge that the page has as well will do.
            int beside = FindPageBeside(column);
            ReadOnlySpan<ulong> b = after.Column(column), page = beside < 0 ? b : after.Column(beside);
            ReadOnlySpan<ulong> left = after.Column(Math.Max(0, column - 1)), right = after.Column(Math.Min(column + 1, after.Columns - 1));
            for (int row = Math.Max(1, BottomBar - 2); row < _rows; row++)
            {
                if (b[row] == b[row - 1] || b[row] == Backgrounds[column] || (b[row] != left[row] && b[row] != right[row])) continue;
                if (row >= BottomBar + 3 && (b[row] != page[row] || page[row] == page[row - 1])) continue;
                spanned++;
                break;
            }
        }

        if (others > 0 && spanned * 4 >= others * 3) PaneBottomBar = BottomBar;

        bool HasStayedFrom(int row)
        {
            for (int column = 0; column < after.Columns; column++)
                if (Columns[column] != ScrollColumn.ScrollBar && !before.Column(column)[row..].SequenceEqual(after.Column(column)[row..])) return false;
            return true;
        }
    }

    // The content above a bar hides its first edge where both viewports show something else there.
    private bool IsBarRow(ScrollCells before, ScrollCells after, int row)
    {
        int bar = 0, plain = 0;
        for (int column = 0; column < after.Columns; column++)
        {
            if (Columns[column] != ScrollColumn.Page) continue;
            ulong cell = after.Column(column)[row];
            if (cell != before.Column(column)[row]) return false;
            if (cell == Backgrounds[column]) plain++; else bar++;
        }

        return bar > plain;
    }

    /// <summary>Decides what the end of the picture shows, one viewport high.</summary>
    /// <param name="before">The earlier viewport.</param>
    /// <param name="after">The later viewport.</param>
    /// <param name="shown">What it shows so far, its new rows taken from the later viewport.</param>
    /// <param name="frame">The pixels of the later viewport.</param>
    internal void Choose(ScrollCells before, ScrollCells after, Span<ulong> shown, ScrollFrame frame)
    {
        Array.Fill(_sources, -1);
        FindBeginning();
        ForgetFloating(before, after, shown);
        // With no drifting pane the source and destination have the same row.
        // If it already matches, no block can vote to replace a single cell.
        if (_paneEnd.AsSpan().ContainsAnyExcept(0) || !shown.SequenceEqual(after.All))
            ChooseWhereMoved(before, after, shown);
        ClearFloating(before, after, shown);
        FindPlainRows(before, after, frame);
        for (int column = 0; column < after.Columns; column++)
        {
            ReadOnlySpan<ulong> now = after.Column(column), there = shown.Slice(column * _rows, _rows);
            int unsure = Math.Max(0, _unsure[column] - _shift);
            if (Columns[column] == ScrollColumn.ScrollBar) ClearScrollBar(column, before, after, there, unsure);
            else if (_paneEnd[column] > 0) ChooseWherePane(column, before.Column(column), after, shown, unsure);
            _unsure[column] = Columns[column] switch
            {
                ScrollColumn.Unknown => Math.Min(unsure, _rows - _shift),
                ScrollColumn.Pane when _paneEnd[column] < _rows => _rows - _shift,
                _ => _rows,
            };
        }

        HideCovered(after, shown);
        for (int cell = 0; cell < _begins.Length && _beginsEnd > 0; cell++)
            if (_begins[cell]) (_sources[cell], _hides[cell]) = (-1, false);
    }

    // What floats near the top of the first viewport stays where it is in the picture while the view moves on.
    private void FindBeginning()
    {
        if (_beginsEnd <= 0) return;
        if (_lastShift == _rows)
        {
            _floats.MarkFirst(Top, _begins);
        }
        else
        {
            for (int column = 0; column < Columns.Length; column++)
            {
                Span<bool> cells = _begins.AsSpan(column * _rows, _rows);
                cells[_shift..].CopyTo(cells);
                cells[^_shift..].Clear();
            }
        }

        _beginsEnd -= _shift;
    }

    // Whether the picture shows a row of a pane higher than the later viewport does.
    private bool Drifts(int column, int row) => row < _paneEnd[column] && _drift[column] != 0;

    // The first row of a bar at the bottom of the earlier viewport.
    private int FindLastBar(int column) =>
        Columns[column] == ScrollColumn.Page ? Math.Min(BottomBar, _lastBar) : Math.Min(PaneBottomBar, _lastPaneBar);

    // What floats over the later viewport may only now have turned out to float. The picture has it from the
    // earlier one, and does not know what is below. Under the bars at the top no later viewport shows that. Nor
    // does the picture know it where something floats over the last place of a bar at the bottom.
    private void ForgetFloating(ScrollCells before, ScrollCells after, Span<ulong> shown)
    {
        for (int column = 0; column < after.Columns; column++)
        {
            ReadOnlySpan<ulong> a = before.Column(column);
            Span<ulong> there = shown.Slice(column * _rows, _rows);
            int bar = FindLastBar(column);
            for (int row = _shift; row < _rows; row++)
            {
                if (_begins[column * _rows + row - _shift]) continue;
                if ((_floats.Covers(column, row) && !_floats.HasCovered(column, row) && there[row - _shift] == a[row] && (row - _shift >= Guard || _floats.IsKnown(column, row)))
                    || (row >= bar && _floats.Covers(column, row - _shift))) there[row - _shift] = Hidden;
            }
        }
    }

    // What floats over rows that the picture does not have yet hides them until a later viewport shows them.
    // That may never happen, and so nothing of it stays at its last place.
    private void HideCovered(ScrollCells after, ReadOnlySpan<ulong> shown)
    {
        Array.Clear(_hides);
        for (int column = 0; column < Columns.Length; column++)
        {
            int plain = -1, bar = FindLastBar(column);
            for (int row = Guard; row < _rows; row++)
            {
                if (!_floats.Covers(column, row)) continue;
                bool drifts = Drifts(column, row), fills = _floats.Fills(column, row);
                bool wasBar = row + _shift >= bar && row + _shift < _rows;
                int last = column * _rows + row - _shift;
                if (row >= _shift && fills && shown[last] == Hidden && _sources[last] < 0
                    && (row - _shift >= Guard || _floats.IsKnown(column, row)))
                {
                    if (plain < 0) plain = FindOpenBackground(column, after.Column(column));
                    (_sources[last], _hides[last]) = (plain, true);
                }

                int place = drifts ? row - _drift[column] : row, cell = column * _rows + place;
                if (place < 0 || place >= _rows || (row < (drifts ? _entered[column] : _rows - _shift) && shown[cell] != Hidden)) continue;
                _hides[cell] = true;
                // What comes out from below a card or a bar shows through its shadow, in case no later viewport
                // shows it.
                if (drifts || (!fills && row + _shift < _rows && (wasBar || _floats.Fills(column, row + _shift))))
                    _sources[cell] = fills ? _plainRow[column] : row;
                else if (wasBar && !_floats.IsKnown(column, row))
                    _sources[cell] = row;
                else if (wasBar)
                    _sources[cell] = plain = plain < 0 ? FindOpenBackground(column, after.Column(column)) : plain;
            }
        }
    }

    // The last row that shows the background of the page beside what floats over it.
    private int FindOpenBackground(int column, ReadOnlySpan<ulong> cells)
    {
        int count = 0;
        for (int row = Guard; row < _rows; row++)
            if (!_floats.Covers(column, row)) _openCells[count++] = cells[row];
        ulong background = count > 0 ? MostCommon(_openCells.AsSpan(0, count), _runs) : Backgrounds[column];
        return Guard + cells[Guard..].LastIndexOf(background);
    }

    // Beside the page, what stays between two edges floats. Where the last step has added it again and
    // it now comes under the bars at the top, no later viewport shows what the picture should have there.
    private void ClearFloating(ScrollCells before, ScrollCells after, ReadOnlySpan<ulong> shown)
    {
        int added = Math.Max(_shift, _rows - _lastShift);
        if (_lastShift == _rows) return;
        for (int column = 0; column < after.Columns; column++)
        {
            if (Page[column] || Columns[column] != ScrollColumn.Unknown) continue;
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            ulong background = Backgrounds[column];
            int plain = b.LastIndexOf(background);
            bool floats = false;
            for (int row = Guard + 1; row < Math.Min(_shift + Guard, _rows); row++)
            {
                if (a[row] != b[row] || a[row] == background) floats = false;
                else if (a[row - 1] == background && b[row - 1] == background) floats = !HasMoved(a, b, row, _shift);
                if (floats && row >= added && (shown[column * _rows + row - _shift] == a[row] || shown[column * _rows + row - _shift] == Hidden))
                    _sources[column * _rows + row - _shift] = plain;
            }
        }
    }

    // The picture keeps the scroll bar as the first viewport shows it, without the arrow at its end, and
    // goes on with the empty track.
    private void ClearScrollBar(int column, ScrollCells before, ScrollCells after, ReadOnlySpan<ulong> shown, int unsure)
    {
        ReadOnlySpan<ulong> now = after.Column(column);
        int plain = _plainRow[column], page = FindPageBeside(column);
        int end = FindTrackEnd(before.Column(column), now, now[plain], page < 0 ? default : after.Column(page));
        if (column > 0 && Columns[column - 1] == ScrollColumn.ScrollBar)
        {
            // The side of the arrow may lie next to the corner of the window. In the column before, the track goes on below it.
            ReadOnlySpan<ulong> beside = after.Column(column - 1);
            int below = _trackEnd[column - 1];
            while (below > end && beside[below - 1] == beside[_plainRow[column - 1]]) below--;
            end = Math.Max(end, below);
        }

        // The arrow lies above the bar at the bottom, or above a scroll bar across the page on top of that.
        int start = Math.Min(unsure, Math.Min(Math.Min(end, _trackEnd[column]), Math.Min(BottomBar, _lastBar)) - _shift) - _arrowRows;
        for (int row = Math.Max(0, start); row < end; row++)
            if (shown[row] != now[plain]) _sources[column * _rows + row] = plain;
        for (int row = end; row < _rows - _shift; row++)
            if (shown[row] != now[row]) _sources[column * _rows + row] = row;
        _trackEnd[column] = end;
    }

    // A bar at the bottom may span the scroll bar as well. Its first row may be a rounded corner beside the
    // arrow at the end of the track. Its line may go on over the page, with the color of the track below it.
    private int FindTrackEnd(ReadOnlySpan<ulong> was, ReadOnlySpan<ulong> now, ulong track, ReadOnlySpan<ulong> page)
    {
        for (int row = Math.Max(1, BottomBar - 2); row < _rows; row++)
        {
            if (now[row] != was[row] || now[row] == now[row - 1] || was[row] == was[row - 1]) continue;
            if (now[row..].Count(track) * 4 >= _rows - row && (page.IsEmpty || !SameEdge(now, row, page, row))) continue;
            int highest = Math.Max(1, row - _arrowRows);
            while (row > highest && now[row - 1] == was[row - 1] && now[row - 1] != track) row--;
            return row;
        }

        return _rows;
    }

    private int FindPageBeside(int column)
    {
        for (int distance = 1; distance < Columns.Length; distance++)
        {
            if (column >= distance && Columns[column - distance] == ScrollColumn.Page) return column - distance;
            if (column + distance < Columns.Length && Columns[column + distance] == ScrollColumn.Page) return column + distance;
        }

        return -1;
    }

    // The next column in one direction that is not a part of a pane, or -1.
    private int FindBesidePane(int column, int step)
    {
        do column += step;
        while (column >= 0 && column < Columns.Length && Columns[column] is ScrollColumn.Pane or ScrollColumn.ScrollBar);
        return column < Columns.Length ? column : -1;
    }

    // A pane stays where the picture first shows it. Below it the picture has only its background,
    // until the page comes into view there.
    private void ChooseWherePane(int column, ReadOnlySpan<ulong> was, ScrollCells after, ReadOnlySpan<ulong> picture, int unsure)
    {
        ReadOnlySpan<ulong> now = after.Column(column), shown = picture.Slice(column * _rows, _rows);
        ReadOnlySpan<int> beside = [FindPageBeside(column), FindBesidePane(column, -1), FindBesidePane(column, 1)];
        int shared = _rows - _shift, drift = _drift[column];
        int held = Columns[column] == ScrollColumn.Pane && _movement[column] > 0 ? drift + _movement[column] : _rows;
        int bar = Columns[column] == ScrollColumn.Page ? _rows : PaneBottomBar, plain = _plainRow[column];
        int corner = bar < _rows && IsCorner(column, now, now[plain]) ? _cornerRows : 0;
        int end = Math.Min(_paneEnd[column], bar - corner), lastBar = Math.Min(bar, _lastPaneBar) - corner;
        Span<int> sources = _sources.AsSpan(column * _rows, _rows);
        for (int row = Math.Max(_entered[column], drift); row < Math.Min(end, bar + drift); row++) sources[row - drift] = row;
        bool isBand = false;
        for (int row = Math.Max(0, end - drift), known = row; row < end; row++)
        {
            if (shown[row] == now[plain]) continue;
            if (row >= known)
            {
                isBand = false;
                for (known = row; known < end && shown[known] != now[plain]; known++) isBand = isBand || GoesOn(known, after, picture, beside);
            }

            // New rows, the last place of a bar at the bottom, what seemed to come with the page but
            // has not moved with it since, and the end of what floated over the pane.
            if (row >= shared || shown[row] == Hidden || (lastBar < _rows && row >= lastBar - _shift)
                || (row >= unsure && shown[row] != now[row] && !IsPage(row, isBand, was, after, picture, beside))
                || (row + held < _rows && shown[row] == was[row + held] && was[row + held] == now[row + held])) sources[row] = plain;
        }

        for (int row = bar; row < shared; row++)
            if (shown[row] != now[row]) sources[row] = row;

        // A small pane covers what passes below it: a band or a line that is wider than the pane, or
        // anything else that is no longer where it was. So are the rounded corners above and below a band.
        bool IsPage(int row, bool isBand, ReadOnlySpan<ulong> was, ScrollCells after, ReadOnlySpan<ulong> picture, ReadOnlySpan<int> beside) =>
            ((isBand || _pageBelow[column]) && row + _shift >= end && was[row + _shift] != after.Column(column)[row + _shift])
            || GoesOn(row, after, picture, beside);

        bool GoesOn(int row, ScrollCells after, ReadOnlySpan<ulong> picture, ReadOnlySpan<int> beside)
        {
            foreach (int other in beside)
            {
                if (other < 0 || Shown(other, row, after, picture) != picture[column * _rows + row]) continue;
                int next = column + Math.Sign(other - column);
                if (next == other || Shown(next, row, after, picture) != after.Column(next)[_plainRow[next]]) return true;
            }

            return false;
        }

        ulong Shown(int column, int row, ScrollCells after, ReadOnlySpan<ulong> picture) =>
            _sources[column * _rows + row] is >= 0 and var source ? after.Column(column)[source] : picture[column * _rows + row];
    }

    // Whether a column has nothing but a corner of the window above the bar at the bottom, which may be its frame.
    private bool IsCorner(int column, ReadOnlySpan<ulong> cells, ulong plain) => IsAtSide(column) && PaneBottomBar >= 2 * _cornerRows
        && !cells.Slice(PaneBottomBar - (2 * _cornerRows), _cornerRows).ContainsAnyExcept(plain);

    // Whether the rounded corners of the window reach into a column.
    private bool IsAtSide(int column) => Math.Min(column, Columns.Length - 1 - column) <= _cornerColumns;

    // For each pane the row that shows the least of it: right below it, or else the lowest gap in it.
    // For a scroll bar, a row without its thumb.
    private void FindPlainRows(ScrollCells before, ScrollCells after, ScrollFrame frame)
    {
        for (int first = 0, last; first < after.Columns; first = last + 1)
        {
            bool bar = Columns[first] == ScrollColumn.ScrollBar;
            for (last = first; last + 1 < after.Columns && _paneEnd[last + 1] == _paneEnd[first]
                && (Columns[last + 1] == ScrollColumn.ScrollBar) == bar;) last++;
            if (!bar && _paneEnd[first] == 0) continue;
            int plainest = FindPlainRow(before, after, frame, first, last, bar);
            for (int column = first; column <= last; column++)
            {
                // It stays the same all the way down, whatever comes into view below the pane.
                ReadOnlySpan<ulong> was = before.Column(column), now = after.Column(column);
                int same = _plain[column] == 0 ? -1 : now[Guard..].LastIndexOf(_plain[column]);
                bool fits = !bar && IsPlain(column, now), isPlain = fits && (same < 0 || !_isPlain[column]) && IsPlain(column, was);
                _isPlain[column] |= isPlain;
                bool isUsual = fits && same < 0 && now.Count(Backgrounds[column]) * 2 > _rows;
                _plainRow[column] = isPlain || isUsual ? _paneEnd[column] : same >= 0 ? Guard + same : plainest;
                _plain[column] = now[_plainRow[column]];
            }
        }
    }

    // Whether a column shows only its background right below the pane.
    private bool IsPlain(int column, ReadOnlySpan<ulong> cells)
    {
        int end = _paneEnd[column] + BlockRows;
        return end <= PaneBottomBar && !_floats.Covers(column, _paneEnd[column]) && !_floats.Covers(column, end - 1)
            && !cells[_paneEnd[column]..end].ContainsAnyExcept(Backgrounds[column]);
    }

    private int FindPlainRow(ScrollCells before, ScrollCells after, ScrollFrame frame, int first, int last, bool bar)
    {
        // Without the arrows at the ends of a scroll bar, and the rounded corners of the window.
        int bottom = bar ? BottomBar : PaneBottomBar - _cornerRows;
        int start = bar ? Math.Min(Guard + _arrowRows, _rows - 1) : Math.Max(_paneTop[first], Top + _cornerRows);
        int end = bar ? Math.Max(start + 1, BottomBar - _arrowRows) : _paneEnd[first], best = Math.Min(end, _rows) - 1, most = -1, usual = 0;
        long least = long.MaxValue;
        for (int row = Math.Min(end + (bar ? 0 : BlockRows), bottom) - 1; row >= start; row--)
        {
            int plain = 0, stays = 0, common = 0;
            for (int column = first; column <= last; column++)
            {
                if (column > first && after.Column(column)[row] == after.Column(column - 1)[row]) plain++;
                if (after.Column(column)[row] == before.Column(column)[row]) stays++;
                if (after.Column(column)[row] == Backgrounds[column]) common++;
            }

            // What floats over the page and over the end of a pane beside it may be plainer than the pane.
            if (bar || row >= end || !(IsFloating(first - 1, row) || IsFloating(last + 1, row))) plain += last - first + 1;
            // What has come into view below the pane is not its background.
            if (plain < most || (row >= end && stays <= last - first)) continue;
            long change = MeasureChange(frame, after, row, after.Left(first), after.Left(last + 1));
            // The colors change as much along a rounded corner at the bottom.
            if (plain == most && (change > least || (change == least && common <= usual))) continue;
            (most, least, usual, best) = (plain, change, common, row);
        }

        return best;

        bool IsFloating(int column, int row) => column >= 0 && column < Columns.Length && _floats.Covers(column, row);
    }

    // How much the colors change along a row, from the pixel before the first to the one after the last.
    private static long MeasureChange(ScrollFrame frame, ScrollCells after, int row, int left, int right)
    {
        ReadOnlySpan<byte> line = after.SourceLine(frame.Pixels, row);
        long change = 0;
        for (int x = Math.Max(1, left); x < Math.Min(right + 1, frame.Width); x++)
        {
            int at = x * ScrollFrame.BytesPerPixel;
            for (int channel = 0; channel < 3; channel++) change += Math.Abs(line[at + channel] - line[at + channel - ScrollFrame.BytesPerPixel]);
        }

        return change;
    }

    /// <summary>
    /// Goes through the cells that both viewports show and that differ from the picture. Something
    /// that floats over the page stays at its place in both viewports. What is left has changed, such
    /// as an image that has loaded, and then the later viewport is right.
    /// </summary>
    private void ChooseWhereMoved(ScrollCells before, ScrollCells after, ReadOnlySpan<ulong> shown)
    {
        int blocks = (_rows + BlockRows - 1) / BlockRows;
        if (_blocks.Length == 0) _blocks = new Verdict[after.Columns * blocks];
        Array.Clear(_blocks);
        _queue.Clear();
        FindFirstRows(before, after);
        for (int column = 0; column < after.Columns; column++)
        {
            int unsure = Columns[column] == ScrollColumn.Page ? 0 : _unsure[column] - _shift;
            int bar = BottomBar - (IsAtSide(column) ? _cornerRows : 0);
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column), p = shown.Slice(column * _rows, _rows);
            for (int block = 0; block < blocks; block++)
            {
                int keep = 0, take = 0, open = 0, edge = 0, blank = 0;
                for (int row = block * BlockRows; row < Math.Min(_rows, (block + 1) * BlockRows); row++)
                {
                    if (!TryFindMoved(column, row, out int place, out int from) || p[place] == b[row] || _floats.Covers(column, row)) continue;
                    if (p[place] == Hidden || (_joined[column] && row < _paneEnd[column]))
                    {
                        _sources[column * _rows + place] = row;
                        continue;
                    }

                    if (row < _first[column]) continue;
                    // The same line, drawn a row higher or lower, has not changed. It may be behind the bar at the top now.
                    if (after.HasOffsets && from < bar && (row < Top + MaxMove
                        || (IsNear(b, row, p[place]) && IsNear(p, place, b[row])))) continue;
                    // If the picture shows there what has stayed itself, or the bar at the bottom and a corner of the
                    // window above it, that has to go.
                    if (_floats.Stays(column, row) && from < bar && (_lastShift == _rows || p[place] != a[from] || a[from] != b[from] || a[from] == Backgrounds[column]))
                    {
                        keep++;
                        continue;
                    }

                    // In a pane, and where nothing has moved yet, only what stayed in place is known to float.
                    bool settled = place == row && row >= unsure;
                    if (!settled && a[from] != b[from])
                    {
                        edge++;
                        if (p[place] == a[from] && !IsDetail(a, from) && IsDetail(b, row)) blank++;
                    }
                    else if (!settled && a[from] == a[from - 1]) open++;
                    else if (Judge(a, b, row, from) is var verdict && verdict == Verdict.Keep) keep++;
                    else if (verdict == Verdict.Take) take++;
                    else open++;
                }

                if (keep + take + open + edge == 0) continue;
                int index = column * blocks + block;
                _blocks[index] = edge > keep + take + open ? (blank * 2 > edge ? Verdict.Blank : Verdict.Edge)
                    : keep + take == 0 ? Verdict.Open : keep > take ? Verdict.Keep : Verdict.Take;
                if (_blocks[index] is Verdict.Keep or Verdict.Take) _queue.Enqueue(index);
            }
        }

        bool IsNear(ReadOnlySpan<ulong> cells, int row, ulong cell) =>
            cells[Math.Max(0, row - MaxMove)..Math.Min(_rows, row + MaxMove + 1)].Contains(cell);

        SettleOpenBlocks(after.Columns, blocks);
        for (int column = 0; column < after.Columns; column++)
        {
            for (int row = _first[column]; row < _rows; row++)
            {
                Verdict verdict = _blocks[column * blocks + row / BlockRows];
                ulong now = after.Column(column)[row];
                if (_floats.Covers(column, row) || (verdict != Verdict.Take && (verdict != Verdict.Open || now != Backgrounds[column]))) continue;
                if (TryFindMoved(column, row, out int place, out _) && shown[column * _rows + place] != now) _sources[column * _rows + place] = row;
            }
        }
    }

    // Finds the first row of each column that may tell more than the earlier viewport did. A thin bar at the top that
    // shows how far the page has been read grows to the side with every step, and the corners of a window may be rounded.
    private void FindFirstRows(ScrollCells before, ScrollCells after)
    {
        for (int column = 0; column < after.Columns; column++)
            _first[column] = FindThinBar(before.Column(column), after.Column(column), Backgrounds[column]);
        for (int column = 0, end; column < after.Columns; column = end)
        {
            for (end = column + 1; end < after.Columns && _first[end] == _first[column];) end++;
            // The mark of something else ends higher in one column than in the next.
            if (column > 0 && end - column < MinEvidence) _first.AsSpan(column, end - column).Clear();
            // The bar ends within the next one, where text may be beside it.
            else if (_first[column] > 0 && end < after.Columns) _first[end++] = _first[column];
        }

        int corner = Math.Min(Top + _cornerRows, _rows - _shift), last = Math.Min(_cornerColumns, after.Columns - 1);
        _first.AsSpan(0, last + 1).Fill(corner);
        _first.AsSpan(after.Columns - 1 - last).Fill(corner);
    }

    // The row below a thin bar at the very top of a column, or 0.
    private int FindThinBar(ReadOnlySpan<ulong> before, ReadOnlySpan<ulong> after, ulong background)
    {
        int limit = Math.Min(Top + _cornerRows + 2, _rows - _shift), row = Top + 1;
        if (after[Top] == background) return 0;
        while (row < limit && after[row] == after[Top]) row++;
        int end = row;
        while (row < limit && after[row] != after[row - 1] && !SameEdge(after, row, before, row + _shift)) row++;
        return row == end || row == limit ? 0 : row - 1;
    }

    // Where the picture and the earlier viewport show what the later one shows in a row, if it has
    // moved: a pane by its own movement, and what is below it by that of the page. What a pane that scrolls
    // by itself only now shows at its end is in neither of them.
    private bool TryFindMoved(int column, int row, out int place, out int from)
    {
        bool pane = row < _paneEnd[column];
        place = pane ? row - _drift[column] : row;
        from = row + (pane ? _movement[column] : _shift);
        return row >= (pane ? _paneTop[column] : Guard) && from > row && from < (pane ? _lastEnd[column] : _rows) && place >= 0 && place < _rows
            && row < _entered[column] && Columns[column] != ScrollColumn.ScrollBar;
    }

    private Verdict Judge(ReadOnlySpan<ulong> before, ReadOnlySpan<ulong> after, int row, int from)
    {
        ulong now = after[row], was = before[from];
        bool nowStays = now == before[row], wasStays = was == after[from];
        if (now == was) return nowStays ? Verdict.Open : Verdict.Take;
        if (from >= BottomBar || !nowStays) return Verdict.Take;

        // Plain areas look as if they stayed even when they moved. Detail that stays does float.
        bool nowDetail = IsDetail(after, row), wasDetail = IsDetail(before, from);
        // What has not moved with the page since it came into view, and is gone now, floated.
        if (!wasStays) return nowDetail || from < _rows - _lastShift ? Verdict.Keep : Verdict.Take;
        return nowDetail == wasDetail ? Verdict.Open : nowDetail ? Verdict.Keep : Verdict.Take;
    }

    // The plain inside of a floating card goes with its outline.
    private void SettleOpenBlocks(int columns, int blocks)
    {
        while (_queue.TryDequeue(out int index))
        {
            int column = index / blocks, block = index % blocks;
            Settle(column - 1, block);
            Settle(column + 1, block);
            Settle(column, block - 1);
            Settle(column, block + 1);

            void Settle(int c, int r)
            {
                if (c < 0 || r < 0 || c >= columns || r >= blocks) return;
                ref Verdict verdict = ref _blocks[c * blocks + r];
                if (verdict is not (Verdict.Open or Verdict.Edge or Verdict.Blank)) return;
                if (verdict == Verdict.Open || (verdict == Verdict.Blank && _blocks[index] == Verdict.Take)) _queue.Enqueue(c * blocks + r);
                verdict = _blocks[index];
            }
        }
    }

    private static bool IsDetail(ReadOnlySpan<ulong> cells, int row) =>
        (row > 0 && cells[row - 1] != cells[row]) || (row + 1 < cells.Length && cells[row + 1] != cells[row]);
}
