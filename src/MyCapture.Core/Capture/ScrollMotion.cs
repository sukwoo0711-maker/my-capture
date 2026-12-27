using System.Numerics;
using static MyCapture.Core.Capture.ScrollCells;

namespace MyCapture.Core.Capture;

/// <summary>How well one upward movement of the content explains the changes between two viewports.</summary>
/// <param name="Rows">The movement in rows.</param>
/// <param name="Votes">What rare patterns say, independent of how detailed a single column is.</param>
/// <param name="Explained">Edges that the movement puts where they are.</param>
/// <param name="Moved">Those of them that staying in place does not explain as well.</param>
/// <param name="Unexplained">Edges that neither the movement nor staying in place explains.</param>
/// <param name="MovedBands">Bands of a few rows of a column in which something moved.</param>
/// <param name="HeldBands">Those in the same columns in which something stayed in place, above or below all that moved.</param>
/// <param name="Reach">The lowest row of the earlier viewport from which something moved.</param>
/// <param name="Columns">Columns that voted for the movement.</param>
internal readonly record struct ScrollShift(
    int Rows, int Votes, int Explained, int Moved, int Unexplained, int MovedBands, int HeldBands, int Reach, int Columns)
{
    /// <summary>
    /// Only a part of the page moved, such as a box inside it, while the page above or below that stayed.
    /// On a page that moves, what a floating button or a pane holds in place is a small fraction of what
    /// moves beside it. Bands count a line of text as much as a part of a picture, which has far more edges.
    /// </summary>
    internal bool IsInnerBox => HeldBands * 5 > MovedBands;
}

/// <summary>
/// Finds how far a page moved between two viewports. Small patterns that are rare in their column
/// each vote for the distance to the place they came from. Fixed bars, side panes, animations and
/// images that load late cast no common vote, so they do not have to be recognised first.
/// </summary>
internal sealed class ScrollMotion
{
    private const int PatternRows = 4;
    private const int BandRows = 8;
    private const int MaxRepeats = 4;
    // One vote of a pattern that occurs once. Divisible by every allowed number of repeats.
    private const int Vote = 12;
    // Fewer different patterns than this can agree by chance.
    private const int MinVotes = 8 * Vote;
    // A narrow pane full of detail, such as a code editor's minimap, must not outvote the text beside it.
    private const int MaxColumnVotes = 24 * Vote;
    private const int MaxCandidates = 6;
    private const int MinEvidence = 4;
    // When far more than this is left unexplained, only the frame of a box happens to fit: the page has
    // laid itself out anew. Images that load late and videos leave up to 16 times as much.
    private const int MaxUnexplained = 32;
    // Fewer columns than this may be the thumb of a scroll bar.
    private const int MinColumns = 3;
    // The background and the lines of a table.
    private const int MaxBlankKinds = 4;
    private const int BlockColumns = 8;
    private const int BlockRows = 32;
    // Where the page draws its text anew, up to 14 times as many blocks differ as the expected movement explains.
    private const int MaxDifferent = 16;
    // So many do not fit another movement by chance, even if a pane beside them lays itself out again.
    private const int ManyBlocks = 16;
    private ulong[] _keys = [];
    private int[] _heads = [];
    private int[] _counts = [];
    private int[] _stamps = [];
    private int _keyShift;
    private readonly List<int> _touched = [];
    private readonly List<ScrollShift> _found = [];
    private int _stamp;
    // The first row of the bar at the bottom, once the page is known.
    private int _bar;
    private int[] _next = [];
    // How many edges moved from each row of the earlier viewport, and in how many columns something stayed in each
    // band of the later one.
    private int[] _movedRows = [];
    private int[] _heldInBand = [];
    // The bands of one column in which something stayed.
    private int[] _columnBands = [];
    // By movement. Those that go down come first, so index 0 stands for going down by the whole view.
    private int[] _votes = [];
    private int[] _voters = [];
    private int[] _columnVotes = [];
    // Those of them that the column to the left does not cast as well, for a line that runs through both.
    private int[] _ownVotes = [];
    private int[] _ownColumnVotes = [];

    /// <summary>What the last search considered, the most voted first.</summary>
    internal IReadOnlyList<ScrollShift> Considered => _found;

    /// <summary>
    /// How far most lines have moved when others have gone a row more or less, or 0. A program that lays its lines
    /// out at fractions of a pixel draws each of them in the nearest row.
    /// </summary>
    internal int Uneven { get; private set; }

    /// <summary>
    /// The movement from <paramref name="before"/> to <paramref name="after"/>, one of 0 rows when the
    /// content stayed, a negative one when it went back down, or null when they cannot be aligned.
    /// Repeating content fits several movements; then only <paramref name="expected"/> is accepted, the
    /// one the wheel input should have caused.
    /// </summary>
    /// <param name="before">The earlier viewport.</param>
    /// <param name="after">The later viewport.</param>
    /// <param name="top">Rows at the top known to be covered by a fixed bar.</param>
    /// <param name="bottom">The first row of a bar at the bottom, or of what is the same in both while nothing has moved.</param>
    /// <param name="page">Columns known to move with the page; empty while nothing has moved.</param>
    /// <param name="carried">Edges of the earlier viewport that had come with the page.</param>
    /// <param name="kinds">What each column showed in the step before.</param>
    /// <param name="expected">The movement to expect, or 0.</param>
    /// <param name="minOverlap">The fewest rows both viewports have to share.</param>
    /// <param name="cancellation">Stops the search.</param>
    internal ScrollShift? Find(ScrollCells before, ScrollCells after, int top, int bottom, ReadOnlySpan<bool> page,
        ReadOnlySpan<bool> carried, ReadOnlySpan<ScrollColumn> kinds, int expected, int minOverlap, CancellationToken cancellation)
    {
        int rows = before.Rows, limit = rows - top - minOverlap;
        _bar = page.Length > 0 ? bottom : rows;
        if (_next.Length != rows)
        {
            (_next, _movedRows) = (new int[rows], new int[rows]);
            (_heldInBand, _columnBands) = (new int[rows / BandRows + 1], new int[rows / BandRows + 1]);
            (_votes, _voters, _columnVotes) = (new int[rows * 2], new int[rows * 2], new int[rows * 2]);
            (_ownVotes, _ownColumnVotes) = (new int[rows * 2], new int[rows * 2]);
        }

        Uneven = 0;
        _found.Clear();
        Array.Clear(_votes);
        Array.Clear(_ownVotes);
        Array.Clear(_voters);
        if (TryExactShift(before, after, limit, expected, cancellation) is > 0 and int exact)
        {
            ScrollShift match = Measure(before, after, exact, top, []);
            _found.Add(match);
            return match;
        }

        ScrollShift? found = Search(before, after, top, bottom, page, carried, kinds, expected, limit, cancellation);
        // After a step of a row or two, a line that stayed would look like one that went a little less.
        if (Uneven == 0 && found is { Rows: > MaxMove and int up } && HasUnevenLines(before, after, up, top)) Uneven = up;
        return found;
    }

    // The lines of a table repeat too often to vote. Some of them have gone as far as the text, and others a row or two
    // more or less. All those of a pane that stays beside the page would be as many rows off.
    private static bool HasUnevenLines(ScrollCells before, ScrollCells after, int shift, int top)
    {
        int uneven = 0;
        for (int column = 0; column < before.Columns && uneven < MinColumns; column++)
        {
            (int exact, int near, int others) = CountEdges(before, after, column, shift, top);
            if (near > 1 && exact >= MinEvidence && near + exact > others * 4) uneven++;
        }

        return uneven >= MinColumns;
    }

    // How many of the edges in a column have gone exactly so far, a row or two more or less, or elsewhere.
    private static (int Exact, int Near, int Others) CountEdges(ScrollCells before, ScrollCells after, int column, int shift, int top)
    {
        ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
        int exact = 0, near = 0, others = 0;
        for (int row = top + 1; row < b.Length - shift - MaxMove; row++)
        {
            if (b[row] == b[row - 1]) continue;
            if (SameEdge(b, row, a, row + shift)) exact++;
            else if (!IsNear(b, a, row, shift)) others++;
            // A bar that has just stuck to the top went a little less as well, but nothing above it has moved.
            else if (exact > 0) near++;
        }

        return (exact, near, others);

        static bool IsNear(ReadOnlySpan<ulong> b, ReadOnlySpan<ulong> a, int row, int shift)
        {
            for (int more = 1; more <= MaxMove; more++)
                if (SameEdge(b, row, a, row + shift - more) || SameEdge(b, row, a, row + shift + more)) return true;
            return false;
        }
    }

    private ScrollShift? Search(ScrollCells before, ScrollCells after, int top, int bottom, ReadOnlySpan<bool> page,
        ReadOnlySpan<bool> carried, ReadOnlySpan<ScrollColumn> kinds, int expected, int limit, CancellationToken cancellation)
    {
        int rows = before.Rows;
        // One column can contain a distinct pattern at every row. Linear probing
        // must always have an empty slot, including on viewports over 8192 rows.
        if (_keys.Length < rows * 2)
        {
            int size = (int)BitOperations.RoundUpToPowerOf2((uint)rows * 2);
            _keyShift = 64 - BitOperations.Log2((uint)size);
            (_keys, _heads, _counts, _stamps) = (new ulong[size], new int[size], new int[size], new int[size]);
        }
        bool changed = false;
        for (int column = 0; column < before.Columns; column++)
        {
            cancellation.ThrowIfCancellationRequested();
            changed |= CountVotes(before, after, column);
        }

        if (!changed) return default(ScrollShift);
        while (_found.Count < MaxCandidates)
        {
            int best = 0;
            for (int shift = 1; shift <= limit; shift++)
                if (_votes[rows + shift] > _votes[rows + best] && !_found.Exists(f => f.Rows == shift)) best = shift;
            if (best == 0) break;
            // An adjacent peak can be another baseline of the same text.
            // A few votes in an otherwise different direction can also come from a video.
            if (_found.Count == 0)
            {
                int adjacent = rows + best + (_votes[rows + best - 1] > _votes[rows + best + 1] ? -1 : 1);
                int next = best < BandRows ? 0 : _votes[adjacent];
                int forward = _votes[rows + best], back = _votes.Take(rows).Max();
                // Some viewports have just one line that rounded differently. Continue
                // correcting it if the previous view did, with independent column evidence.
                int divisor = before.HasOffsets && _voters[adjacent] >= MinColumns ? 32 : 16;
                if (forward >= back && next >= Math.Max(MinVotes * 2, forward / divisor)) Uneven = best;
                if (back > forward || (expected > 0 && Math.Abs(best - expected) > Math.Max(2, expected / 16)))
                {
                    int close = NeighbouringShift(rows, limit, expected, forward);
                    if (close > 0 && (Uneven == 0 || Misfit(close) <= Misfit(best))) Uneven = close;
                }
            }

            _found.Add(Measure(before, after, best, top, []));
        }

        double Misfit(int shift)
        {
            int all = 0, others = 0;
            for (int column = 0; column < before.Columns; column++)
            {
                (int exact, int near, int other) = CountEdges(before, after, column, shift, top);
                (all, others) = (all + exact + near + other, others + other);
            }

            return others / Math.Max(1.0, all);
        }

        // A column that stopped a row or two before the page has other edges than the page.
        if (Uneven > 0 && HasUnevenLines(before, after, Uneven, top)) Uneven = MiddleOf(Uneven);

        int known = _found.FindIndex(f => f.Rows == expected);
        // Where lines are not a whole number of rows high, a step can be a row off what its notches add up to.
        if (known < 0 && expected > 0) known = _found.FindIndex(f => Math.Abs(f.Rows - expected) <= MaxMove);
        if (known >= 0) expected = _found[known].Rows;
        ScrollShift? steady = known >= 0 ? _found[known]
            : expected > 0 && expected <= limit ? Measure(before, after, expected, top, []) : null;
        ScrollShift? chosen = Choose(before, after, steady, top);
        // When the page has gone further than the view shows, something on it still fits some movement, such as a
        // heading that comes again, while most of it does not.
        if (chosen is { Rows: > 0 } likely)
        {
            bool isOdd = expected > 0 && Math.Abs(likely.Rows - expected) * 16 > expected;
            if (isOdd || likely.Unexplained > likely.Explained)
            {
                (int fits, int differs) = CountBlocks(before, after, likely.Rows, top, bottom, page, isOdd ? 1 : MaxRepeats);
                if (isOdd ? fits <= differs && (fits < ManyBlocks || fits * 3 < differs)
                    : differs > fits * MaxDifferent + MinEvidence) chosen = null;
            }
        }

        // The thumb of a scroll bar moves as well: down when the page goes up, and up when it has grown.
        if (chosen is { Rows: > 0 } up && (up.Columns >= MinColumns || page.Length == 0
            || Measure(before, after, up.Rows, top, page).Moved > 0)) return up;

        if (steady is not null && CompareToStaying(before, after, expected, top, bottom, page) is var (gone, held) && held <= gone)
        {
            // Rows that repeat many times, or an empty stretch: the expected movement has to explain the
            // page, except for a row that the edge of the view cuts, and staying in place must not. An image that
            // loads late beside a text changes more than the text has to show.
            ScrollShift fit = Measure(before, after, expected, top, page, bottom);
            if (fit.Unexplained * 20 <= fit.Explained && held <= fit.Explained && gone >= fit.Unexplained + MinEvidence) return fit;
            // Only now the page shows what it had left empty, so nothing speaks against the movement.
            if (IsEmpty(before, after, top + expected, page, bottom) && !IsEmpty(after, before, top, page)
                && !StayedPut(before, after, top, page, kinds, 0)) return fit;
        }

        // An icon that loads late pushes down the lines below it, while the rest of the page stays.
        if (chosen is { Rows: < 0, IsInnerBox: true }) return default(ScrollShift);
        ScrollShift? hidden = FindInBlank(before, after, top, limit);
        if (StayedPut(before, after, top, page, kinds, hidden?.Rows ?? 0) || ChangedInStrip(before, after, top, bottom, page, carried)
            || ChangedWhereEmpty(before, after, top, bottom, page, carried)) return default(ScrollShift);
        return chosen is { Rows: < 0, Columns: >= MinColumns } ? chosen : hidden;
    }

    // Neighbouring distances often have as many votes. The one in the middle of all that they explain leaves the least
    // to be corrected, which would otherwise add up from step to step.
    private int MiddleOf(int uneven)
    {
        List<ScrollShift> close = _found.FindAll(f => Math.Abs(f.Rows - uneven) <= MaxMove);
        if (!close.Exists(f => f.Rows == uneven)) return uneven;
        close.Sort((a, b) => a.Rows.CompareTo(b.Rows));
        int left = close.Sum(f => f.Explained) / 2, at = 0;
        while (at < close.Count - 1 && left >= close[at].Explained) left -= close[at++].Explained;
        return close[at].Rows;
    }

    // Rounding a fractional line height can split evidence across three consecutive
    // distances. A repeated phrase a line below may then beat any one of them. Only
    // propose a correction here. The corrected viewport still has to pass Find again.
    private int NeighbouringShift(int rows, int limit, int expected, int strongest)
    {
        int best = 0, support = 0;
        if (expected < 0) return 0;
        int tolerance = expected > 0 ? Math.Max(2, expected / 16) : limit;
        for (int shift = Math.Max(BandRows, expected - tolerance); shift <= Math.Min(limit, rows - 2); shift++)
        {
            if (shift > (long)expected + tolerance) break;
            int at = rows + shift, own = _votes[at], left = _votes[at - 1], right = _votes[at + 1];
            if (_voters[at] < MinColumns || own < MinVotes * 2 || Math.Max(left, right) < Math.Max(MinVotes * 2, own / 4)) continue;
            int total = left + own + right;
            if (total > support || (total == support && own > _votes[rows + best])) (best, support) = (shift, total);
        }

        if (best == 0 || support <= strongest) return 0;
        for (int at = 1; at < rows; at++)
            if (_votes[at - 1] + _votes[at] + _votes[at + 1] >= support) return 0;
        return best;
    }

    // A page can move as one exact rectangle, sometimes beside a fixed navigation pane.
    // Require independent, unique strips and then verify the entire overlap.
    // Repetition, a redraw, a reverse match or a different expected step uses the full search.
    private static int TryExactShift(ScrollCells before, ScrollCells after, int limit, int expected, CancellationToken cancellation)
    {
        const int depth = 32;
        if (before.Rows < depth * 4 || before.Columns < MinColumns * 2 || expected < 0) return 0;
        int required = Math.Max(MinColumns, before.Columns / 8);
        int shift = 0, count = 0;
        for (int column = 0; column < before.Columns && count < required; column++)
        {
            cancellation.ThrowIfCancellationRequested();
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column), strip = b[..depth];
            if (a[..depth].SequenceEqual(strip) || (column > 0 && strip.SequenceEqual(after.Column(column - 1)[..depth]))) continue;
            int edges = 0;
            for (int row = 1; row < depth && edges < MinEvidence; row++)
                if (strip[row] != strip[row - 1]) edges++;
            if (edges < MinEvidence) continue;
            int at = a.IndexOf(strip);
            if (at < BandRows || at > limit || at * 2 >= a.Length || (expected > 0 && at != expected)) return 0;
            if (a[(at + 1)..].IndexOf(strip) >= 0 || b[1..].IndexOf(strip) >= 0 || b.IndexOf(a[..depth]) >= 0) return 0;
            if (shift != 0 && shift != at) return 0;
            shift = at;
            count++;
        }
        if (count < required) return 0;
        int first = before.Columns, last = -1;
        bool pastPage = false;
        for (int column = 0; column < before.Columns; column++)
        {
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            if (a.SequenceEqual(b))
            {
                if (last >= 0 && !a[shift..].SequenceEqual(b[..^shift])) pastPage = true;
                continue;
            }
            if (pastPage || !a[shift..].SequenceEqual(b[..^shift])) return 0;
            first = Math.Min(first, column);
            last = column;
        }

        // A small scrolling box or independently moving panes need the general search.
        return (last - first + 1) * 2 >= before.Columns ? shift : 0;
    }

    private ScrollShift? Choose(ScrollCells before, ScrollCells after, ScrollShift? steady, int top)
    {
        int rows = before.Rows, back = 0;
        for (int shift = 1; shift < rows - top; shift++)
            if (_votes[rows - shift] > _votes[rows - back]) back = shift;
        int up = _found.Count > 0 ? _found[0].Votes : 0, votes = Math.Max(up, _votes[rows - back]);
        if (votes < MinVotes) return null;
        // A bar that is about to stick has edges across the window. The wider that is, the more columns vote for how far the
        // bar has moved, although all of them see the same line.
        int own = Math.Max(MinVotes, _found.Count > 0 ? _found.Max(f => _ownVotes[rows + f.Rows]) : 0);
        if (up >= MinVotes && steady is { } expected && _found.Exists(f => f.Rows == expected.Rows && IsClose(f, up))) return expected;
        List<ScrollShift> close = _found.FindAll(f => IsClose(f, votes));
        // The content may as well have gone back down.
        if (_votes[rows - back] * 2 >= votes) close.Add(Measure(before, after, -back, top, []));
        close.RemoveAll(f => f.Unexplained > Math.Max(f.Explained, MinEvidence) * MaxUnexplained);
        if (close.Count <= 1) return close.Count == 0 ? null : close[0];

        // Parts of a page can move differently. A pane that is about to stick moves less than the
        // page beside it, and content that loads above pushes back what is below it. The part that
        // reaches the end of the picture decides where the next rows belong.
        int reach = close.Max(f => f.Reach);
        ScrollShift best = close.Where(f => f.Reach >= reach - rows / 8).MaxBy(f => f.Rows);
        foreach (ScrollShift other in close)
        {
            if (other.Rows == best.Rows) continue;
            (int shared, int onlyBest, int onlyOther) = Compare(before, after, best.Rows, other.Rows, top);
            if (other.Rows > 0 && shared * 3 <= Math.Min(best.Moved, other.Moved)) continue;
            // Both explain the same places, so the content repeats, like the frames of cards or the lines of
            // a table. The right one also explains what does not repeat, such as the text or the row numbers.
            (int forBest, int forOther) = CompareColumns(before, after, best.Rows, other.Rows, top);
            if (forBest >= MinColumns && forBest >= forOther * 4) continue;
            if (forOther < MinColumns || forOther < forBest * 4)
            {
                if (onlyBest >= MinEvidence && onlyBest >= onlyOther * 4) continue;
                if (onlyOther < MinEvidence || onlyOther < onlyBest * 4) return null;
            }

            best = other;
        }

        return best;

        bool IsClose(ScrollShift f, int most) => f.Votes * 2 >= most || _ownVotes[rows + f.Rows] * 2 >= own;
    }

    // Counts the blocks of the later viewport that a movement brought to where they are, and those that show
    // something else. Each takes the side of most of its patterns that do not repeat, so that a video counts no
    // more than the text beside it. An image may have loaded where nothing was before.
    private (int Fits, int Differs) CountBlocks(ScrollCells before, ScrollCells after, int shift, int top, int bottom,
        ReadOnlySpan<bool> page, int maxRepeats)
    {
        int down = after.Rows / BlockRows + 1;
        var blocks = new int[(after.Columns / BlockColumns + 1) * down];
        for (int column = 0; column < after.Columns; column++)
        {
            if (page.Length > 0 && !page[column]) continue;
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            _stamp++;
            for (int row = top; row <= bottom - PatternRows; row++)
                if (Pattern(b, row) is not 0 and ulong key) _counts[Occupy(key)]++;
            for (int row = top; row <= bottom - shift - PatternRows; row++)
            {
                if (Pattern(b, row) is not (not 0 and ulong key) || _counts[Slot(key)] > maxRepeats) continue;
                ReadOnlySpan<ulong> shown = b.Slice(row, PatternRows);
                if (shown.SequenceEqual(a.Slice(row, PatternRows))) continue;
                int vote = shown.SequenceEqual(a.Slice(row + shift, PatternRows)) ? 1 : Pattern(a, row + shift) == 0 ? 0 : -1;
                blocks[column / BlockColumns * down + (row - top) / BlockRows] += vote;
            }
        }

        return (blocks.Count(votes => votes > 0), blocks.Count(votes => votes < 0));
    }

    // Returns whether the column changed at all.
    private bool CountVotes(ScrollCells earlier, ScrollCells later, int column)
    {
        ReadOnlySpan<ulong> before = earlier.Column(column), after = later.Column(column);
        if (before.SequenceEqual(after)) return false;
        ReadOnlySpan<ulong> beforeLeft = earlier.Column(Math.Max(0, column - 1)), afterLeft = later.Column(Math.Max(0, column - 1));
        _stamp++;
        int last = before.Length - PatternRows;
        for (int row = 1; row <= last; row++)
        {
            if (Pattern(before, row) is not (not 0 and ulong key)) continue;
            int slot = Occupy(key);
            _next[row] = _heads[slot];
            _heads[slot] = row;
            _counts[slot]++;
        }

        for (int row = 0; row < last; row++)
        {
            if (after.Slice(row, PatternRows).SequenceEqual(before.Slice(row, PatternRows))) continue;
            if (Pattern(after, row) is not (not 0 and ulong key)) continue;
            int slot = Slot(key);
            if (_stamps[slot] != _stamp || _counts[slot] > MaxRepeats) continue;
            ReadOnlySpan<ulong> beside = afterLeft.Slice(row, PatternRows);
            bool mayBeLine = column > 0 && after.Slice(row, PatternRows).SequenceEqual(beside);
            for (int from = _heads[slot]; from >= 0; from = _next[from])
            {
                int movement = before.Length + from - row, vote = Vote / _counts[slot];
                if (_columnVotes[movement] == 0) _touched.Add(movement);
                _columnVotes[movement] += vote;
                if (!mayBeLine || !beforeLeft.Slice(from, PatternRows).SequenceEqual(beside)) _ownColumnVotes[movement] += vote;
            }
        }

        foreach (int movement in _touched)
        {
            _votes[movement] += Math.Min(_columnVotes[movement], MaxColumnVotes);
            _ownVotes[movement] += Math.Min(_ownColumnVotes[movement], MaxColumnVotes);
            _voters[movement]++;
            _columnVotes[movement] = _ownColumnVotes[movement] = 0;
        }

        _touched.Clear();
        return true;
    }

    private int Occupy(ulong key)
    {
        int slot = Slot(key);
        if (_stamps[slot] != _stamp) (_stamps[slot], _keys[slot], _heads[slot], _counts[slot]) = (_stamp, key, -1, 0);
        return slot;
    }

    private int Slot(ulong key)
    {
        int slot = (int)(key >> _keyShift);
        while (_stamps[slot] == _stamp && _keys[slot] != key) slot = (slot + 1) & (_keys.Length - 1);
        return slot;
    }

    // Zero stands for a flat pattern, which looks the same wherever it is.
    private static ulong Pattern(ReadOnlySpan<ulong> column, int row)
    {
        ulong first = column[row], second = column[row + 1], third = column[row + 2], fourth = column[row + 3];
        if (first == second && second == third && third == fourth) return 0;
        ulong key = unchecked((((first * 0x9E3779B97F4A7C15UL + second) * 0xBF58476D1CE4E5B9UL + third)
            * 0x94D049BB133111EBUL + fourth) * 0xD6E8FEB86659FD93UL);
        return (key ^ (key >> 32)) | 1;
    }

    // Counts edges, where a cell differs from the one above it. Flat areas agree with any movement.
    // Counts in all columns unless some are known to move with the page, and down to a bar at the bottom.
    private ScrollShift Measure(ScrollCells before, ScrollCells after, int shift, int top, ReadOnlySpan<bool> page, int bottom = int.MaxValue)
    {
        int explained = 0, moved = 0, unexplained = 0, movedBands = 0, heldBands = 0;
        // Bars at the top and the bottom stay on any page.
        int first = Math.Max(top, before.Rows / 5), end = Math.Min(before.Rows - before.Rows / 8, _bar);
        Array.Clear(_movedRows);
        Array.Clear(_heldInBand);
        for (int column = 0; column < before.Columns; column++)
        {
            if (page.Length > 0 && !page[column]) continue;
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            int columnMoved = 0, columnHeld = 0, lastMoved = -1;
            for (int row = top + 1 - Math.Min(0, shift); row < Math.Min(b.Length, bottom) - Math.Max(0, shift); row++)
            {
                bool edge = b[row] != b[row - 1];
                if (!edge && a[row + shift] == a[row + shift - 1]) continue;
                bool stayed = SameEdge(a, row, b, row);
                if (SameEdge(b, row, a, row + shift))
                {
                    explained++;
                    if (stayed) continue;
                    columnMoved++;
                    _movedRows[row + shift]++;
                    if (row / BandRows != lastMoved) (movedBands, lastMoved) = (movedBands + 1, row / BandRows);
                }
                // What stays in place, such as a side pane, neither supports nor contradicts a movement.
                else if (edge ? !stayed : !SameEdge(a, row + shift, b, row + shift)) unexplained++;
                else if (edge && row >= first && row < end && (columnHeld == 0 || row / BandRows != _columnBands[columnHeld - 1])
                    && !Repeats(a, b, row, shift)) _columnBands[columnHeld++] = row / BandRows;
            }

            moved += columnMoved;
            if (columnMoved <= 1) continue;
            foreach (int band in _columnBands.AsSpan(0, columnHeld)) _heldInBand[band]++;
        }

        int reach = before.Rows - 1;
        for (int seen = 0; reach > 0 && (seen += _movedRows[reach]) < MinEvidence;) reach--;
        // A picture that floats over the page stays beside what moves. A few edges happen to agree with the
        // movement anywhere.
        int few = Math.Max(MinEvidence, moved / 50), upper = 0, lower = before.Rows - 1;
        for (int seen = 0; upper < lower && (seen += _movedRows[upper]) < few;) upper++;
        for (int seen = 0; lower > upper && (seen += _movedRows[lower]) < few;) lower--;
        (upper, lower) = (Math.Min(upper, upper - shift), Math.Max(lower, lower - shift));
        for (int band = 0; band < _heldInBand.Length; band++)
            if ((band + 1) * BandRows <= upper || band * BandRows > lower) heldBands += _heldInBand[band];
        return new ScrollShift(shift, _votes[before.Rows + shift], explained, moved, unexplained, movedBands, heldBands, reach, _voters[before.Rows + shift]);
    }

    /// <summary>
    /// What part of the view moved by <paramref name="shift"/> rows, and whether that is the page. The
    /// <paramref name="layers"/> are those of the earlier viewport, and a bar at the bottom begins at row
    /// <paramref name="bottom"/>.
    /// </summary>
    internal static ScrollMovement Describe(ScrollCells before, ScrollCells after, ScrollShift shift, int bottom, ScrollLayers layers)
    {
        ReadOnlySpan<bool> page = layers.KnownPage, open = layers.OpenPage, carried = layers.Carried;
        int columns = before.Columns, top = layers.Covered, most = 0, pageMoved = 0, pageStayed = 0, explained = 0, unexplained = 0;
        // A bar may stick to the top at any time. One at the bottom is known once the page has moved.
        int first = Math.Max(top + 1, before.Rows / 5), end = page.Length > 0 ? bottom : before.Rows - before.Rows / 8;
        var found = new (int Moved, int First, int End)[columns];
        for (int column = 0; column < columns; column++)
        {
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            (int moved, int stayedHere, int upperRow, int lowerRow) = (0, 0, 0, 0);
            bool isPage = open.Length > 0 && open[column];
            for (int row = top + 1; row < b.Length - shift.Rows; row++)
            {
                if (b[row] == b[row - 1]) continue;
                bool stayed = SameEdge(a, row, b, row);
                if (!SameEdge(b, row, a, row + shift.Rows))
                {
                    if (!stayed && isPage) unexplained++;
                    // What has not come here with the page may be a banner that has only now come up.
                    if (stayed && row >= first && row + shift.Rows < end && (carried.Length == 0 || carried[column * b.Length + row])) stayedHere++;
                }
                else if (!stayed)
                {
                    if (moved++ == 0) upperRow = row;
                    lowerRow = row + shift.Rows;
                }
            }

            found[column] = (moved, upperRow, lowerRow);
            if (isPage) explained += moved;
            most = Math.Max(most, moved);
            // Each column counts once. A picture beside the text has far more edges than the text.
            if (isPage && stayedHere > moved) pageStayed++;
            else if (isPage && moved > 0) pageMoved++;
        }

        // A column in which a few edges happen to agree is not part of what moved.
        (int left, int right, int upper, int lower) = (columns, 0, before.Rows, 0);
        for (int column = 0; column < columns; column++)
        {
            if (found[column].Moved < Math.Max(1, most / 16)) continue;
            (left, right) = (Math.Min(left, column), column + 1);
            (upper, lower) = (Math.Min(upper, found[column].First), Math.Max(lower, found[column].End));
        }

        if (right == 0) (left, right, upper, lower) = (0, columns, top, before.Rows);
        // The page has moved on all sides of what floats over it, however large that is, such as a chat window.
        int firstPage = open.IndexOf(true), endPage = open.LastIndexOf(true) + 1;
        bool isWholePage = firstPage >= 0 && (Math.Min(right, endPage) - Math.Max(left, firstPage)) * 8 >= (endPage - firstPage) * 7
            && (upper - top) * 8 <= before.Rows && (Math.Min(bottom, before.Rows) - lower) * 8 <= before.Rows;
        bool isFramed = IsFramed(before, after, shift.Rows, first, end, upper, lower, open);
        bool alignedPage = isWholePage && pageMoved >= MinColumns && pageStayed == 0 && unexplained * 16 <= explained;
        (int around, int beside, int edged) = CountStopped(before, after, shift.Rows, first, bottom, layers, alignedPage);
        (int above, int below) = FindWhatStays(before, after, shift.Rows, left, upper, right, lower);
        bool isBox = around >= MinColumns || (!isWholePage && (pageStayed > pageMoved || (page.Length == 0 && (shift.IsInnerBox || isFramed))));
        return new ScrollMovement(shift.Rows, !isBox,
            before.Left(left), upper, before.Left(right), lower)
        {
            MayBeBox = isBox || isFramed || edged >= MinColumns || (!isWholePage && (shift.IsInnerBox || around + beside >= MinColumns)),
            Detail = CountDetail(after, before, after.Rows - shift.Rows, after.Rows, page, out int filled, out int seen),
            IsEmpty = filled * 8 <= seen,
            EndsEmpty = CountDetail(after, before, Math.Max(after.Rows - shift.Rows, bottom - after.Rows / 16), bottom, page, out _, out _) == 0,
            IsBesidePage = page.Length > 0 && !page[left..right].Contains(true),
            StaysAbove = above,
            StaysBelow = below,
        };
    }

    /// <summary>The nearest rows above and below a part of the view at which something stays in its place.</summary>
    internal static (int Above, int Below) FindWhatStays(ScrollCells before, ScrollCells after, int shift,
        int left, int top, int right, int bottom)
    {
        (int above, int below) = (0, after.Rows);
        for (int column = left; column < right; column++)
        {
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            for (int row = Math.Min(top, b.Length - 1); row > above; row--)
                if (Stays(a, b, row)) above = row;
            for (int row = Math.Max(bottom, 1); row < below; row++)
                if (Stays(a, b, row)) below = row;
        }

        return (above, below);

        bool Stays(ReadOnlySpan<ulong> a, ReadOnlySpan<ulong> b, int row) =>
            b[row] != b[row - 1] && SameEdge(a, row, b, row) && !Repeats(a, b, row, shift);
    }

    // Around a box that scrolls by itself stays what had come there with the page in the step before. Counts
    // the columns of the box with that above or below it, and those beside the box. What sticks to the top
    // of the view stops as well, but seldom right at the end of a step. Such a bar would be above the first row,
    // and so the columns with nothing else count on their own. So do those with no more than a line below
    // what moved, when it goes across the page. That may also be a banner that has only now come up.
    private static (int Around, int Beside, int Edged) CountStopped(ScrollCells before, ScrollCells after, int shift,
        int first, int bottom, ScrollLayers layers, bool alignedPage)
    {
        ReadOnlySpan<bool> open = layers.OpenPage, carried = layers.Carried;
        (int around, int beside, int high, int lined, int all) = (0, 0, 0, 0, 0);
        for (int column = 0; column < open.Length; column++)
        {
            if (!open[column]) continue;
            all++;
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            (int upper, int above, int below, int fresh, int moved) = (0, 0, 0, 0, 0);
            for (int row = layers.Top + 1; row < b.Length; row++)
            {
                if (b[row] == b[row - 1]) continue;
                if (!SameEdge(a, row, b, row))
                {
                    if (row + shift < b.Length && SameEdge(b, row, a, row + shift)) (moved, below, fresh) = (moved + 1, 0, 0);
                }
                else if (!Repeats(a, b, row, shift))
                {
                    // For a step over half the visible page, a narrow band can be outside
                    // the overlap in both directions. The same text there may be a repeat
                    // that neither viewport can verify. It cannot by itself frame a box
                    // when the whole visible overlap aligns with the known page.
                    if (alignedPage && row + shift >= b.Length && row - shift <= layers.Top) continue;
                    if (row >= layers.FirstNew) fresh += row < bottom ? 1 : 0;
                    else if (!carried[column * b.Length + row]) continue;
                    else if (row <= first) upper++;
                    else if (moved == 0) above++;
                    else below++;
                }
            }

            if (moved > 1 && below + fresh > 0) lined++;
            if (above + below > 1) (around, beside) = moved > 1 ? (around + 1, beside) : (around, beside + 1);
            else if (upper > 1 && moved > 1) high++;
        }

        return (around, beside, lined * 4 >= all * 3 ? Math.Max(high, lined) : high);
    }

    // What stays right above and below a box tells the box apart from a page. It may also be a banner that
    // has only now come up over the page.
    private static bool IsFramed(ScrollCells before, ScrollCells after, int shift, int first, int end, int upper, int lower,
        ReadOnlySpan<bool> open)
    {
        int moved = 0, around = 0;
        for (int column = 0; column < before.Columns; column++)
        {
            if (open.Length > 0 && !open[column]) continue;
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            int columnMoved = 0, columnAround = 0;
            for (int row = 1; row < end; row++)
            {
                if (b[row] == b[row - 1]) continue;
                bool stayed = SameEdge(a, row, b, row);
                if (row + shift < b.Length && SameEdge(b, row, a, row + shift)) columnMoved += stayed ? 0 : 1;
                else if (stayed && row >= first && (row < upper || row >= lower) && !Repeats(a, b, row, shift)) columnAround++;
            }

            moved += columnMoved;
            if (columnMoved > 1) around += columnAround;
        }

        return around >= MinEvidence && around * 20 > moved;
    }

    /// <summary>
    /// Whether the page shows next to nothing below <paramref name="top"/>, apart from what is in the same
    /// place in the <paramref name="other"/> viewport from row <paramref name="bar"/> on.
    /// </summary>
    internal static bool IsEmpty(ScrollCells cells, ScrollCells other, int top, ReadOnlySpan<bool> page, int bar = 0)
    {
        CountDetail(cells, other, top, cells.Rows, page, out int filled, out int columns, bar);
        return filled * 8 <= columns;
    }

    // Counts the edges on the page between two rows, and the columns that have one.
    private static int CountDetail(ScrollCells cells, ScrollCells other, int top, int end, ReadOnlySpan<bool> page,
        out int filled, out int columns, int bar = 0)
    {
        int detail = 0;
        (filled, columns) = (0, 0);
        for (int column = 0; column < cells.Columns; column++)
        {
            if (page.Length > 0 && !page[column]) continue;
            columns++;
            ReadOnlySpan<ulong> a = cells.Column(column), b = other.Column(column);
            int edges = 0;
            for (int row = top + 1; row < end; row++)
                if (a[row] != a[row - 1] && (row < bar || !SameEdge(a, row, b, row))) edges++;
            detail += edges;
            if (edges > 0) filled++;
        }

        return detail;
    }

    // Counts the edges that both movements explain, and those that only one of them does although
    // nothing covers the place that the other one takes them from.
    internal static (int Shared, int OnlyFirst, int OnlySecond) Compare(ScrollCells before, ScrollCells after,
        int first, int second, int top)
    {
        (int shared, int onlyFirst, int onlySecond) = (0, 0, 0);
        for (int column = 0; column < before.Columns; column++)
        {
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            for (int row = top + 1 - Math.Min(0, Math.Min(first, second)); row < b.Length - Math.Max(0, Math.Max(first, second)); row++)
            {
                if (b[row] == b[row - 1] || SameEdge(a, row, b, row)) continue;
                bool isFirst = SameEdge(b, row, a, row + first), isSecond = SameEdge(b, row, a, row + second);
                if (isFirst && isSecond) shared++;
                else if (isFirst && !SameEdge(a, row + second, b, row + second)) onlyFirst++;
                else if (isSecond && !SameEdge(a, row + first, b, row + first)) onlySecond++;
            }
        }

        return (shared, onlyFirst, onlySecond);
    }

    // Counts the columns that one movement explains far better than the other. Unlike for single edges,
    // the two do not have to come from places that are both in view.
    private static (int First, int Second) CompareColumns(ScrollCells before, ScrollCells after, int first, int second, int top)
    {
        (int forFirst, int forSecond) = (0, 0);
        int firstRows = before.Rows - top - Math.Abs(first), secondRows = before.Rows - top - Math.Abs(second);
        for (int column = 0; column < before.Columns; column++)
        {
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            int one = CountMoved(a, b, first, top) * secondRows, two = CountMoved(a, b, second, top) * firstRows;
            if (one > two * 2 + MinEvidence * secondRows) forFirst++;
            else if (two > one * 2 + MinEvidence * firstRows) forSecond++;
        }

        return (forFirst, forSecond);
    }

    private static int CountMoved(ReadOnlySpan<ulong> before, ReadOnlySpan<ulong> after, int shift, int top)
    {
        int moved = 0;
        for (int row = top + 1 - Math.Min(0, shift); row < after.Length - Math.Max(0, shift); row++)
            if (after[row] != after[row - 1] && !SameEdge(before, row, after, row) && SameEdge(after, row, before, row + shift)) moved++;
        return moved;
    }

    // Counts the edges on the page that are no longer where they were, and those that are although the
    // movement would have taken them away.
    private static (int Gone, int Held) CompareToStaying(ScrollCells before, ScrollCells after, int shift, int top,
        int bottom, ReadOnlySpan<bool> page)
    {
        int gone = 0, held = 0;
        for (int column = 0; column < before.Columns; column++)
        {
            if (page.Length > 0 && !page[column]) continue;
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            for (int row = top + 1; row < bottom; row++)
            {
                if (b[row] == b[row - 1] && a[row] == a[row - 1]) continue;
                if (!SameEdge(a, row, b, row)) gone++;
                else if (row + shift < a.Length && !SameEdge(b, row, a, row + shift)) held++;
            }
        }

        return (gone, held);
    }

    /// <summary>
    /// The page stands still although something on it changed, such as a video or an image that has
    /// loaded. Bars at the top and the bottom stay in place in any case, so only the middle of the page
    /// says anything, and what repeats after <paramref name="shift"/> rows does not. Nor does a pane beside the page
    /// that has gone with it until it stuck.
    /// </summary>
    private static bool StayedPut(ScrollCells before, ScrollCells after, int top, ReadOnlySpan<bool> page, ReadOnlySpan<ScrollColumn> kinds, int shift)
    {
        int margin = (before.Rows - top) / 4, still = 0, changed = 0;
        for (int column = 0; column < before.Columns; column++)
        {
            if (page.Length > 0 && (!page[column] || kinds[column] == ScrollColumn.Pane)) continue;
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            int columnStill = 0, columnChanged = 0;
            for (int row = top + margin + 1; row < b.Length - margin; row++)
            {
                if (a[row] == a[row - 1]) continue;
                if (!SameEdge(a, row, b, row)) columnChanged++;
                else if (!Repeats(a, b, row, shift)) columnStill++;
            }

            if (columnChanged > columnStill) changed++; else if (columnStill > 0) still++;
        }

        return still > 0 && still * 3 >= changed;
    }

    // All that has changed is a low strip across the page, as when a box that shows less than one step has
    // been scrolled. What had come with the page above or below it has stayed.
    private static bool ChangedInStrip(ScrollCells before, ScrollCells after, int top, int bottom,
        ReadOnlySpan<bool> page, ReadOnlySpan<bool> carried)
    {
        int first = bottom, end = top, still = 0;
        for (int column = 0; column < before.Columns && top < bottom; column++)
        {
            if (page.Length > 0 && !page[column]) continue;
            ReadOnlySpan<ulong> a = before.Column(column)[top..bottom], b = after.Column(column)[top..bottom];
            int same = a.CommonPrefixLength(b);
            if (same == a.Length) continue;
            first = Math.Min(first, top + same);
            for (int row = bottom - 1; row >= end; row--)
                if (a[row - top] != b[row - top]) end = row + 1;
        }

        if (end <= first || (end - first) * 3 > bottom - top) return false;
        for (int column = 0; column < before.Columns; column++)
        {
            if (page.Length > 0 && !page[column]) continue;
            ReadOnlySpan<ulong> b = after.Column(column);
            int edges = 0;
            for (int row = top + 1; row < bottom; row++)
                if (b[row] != b[row - 1] && (row < first || row > end) && (page.Length == 0 || carried[column * b.Length + row])) edges++;
            if (edges > 1) still++;
        }

        return still >= MinColumns;
    }

    // All that has changed on the page was empty, as where large images have loaded, apart from the round corners of
    // their places. What had come with the page has stayed.
    private static bool ChangedWhereEmpty(ScrollCells before, ScrollCells after, int top, int bottom,
        ReadOnlySpan<bool> page, ReadOnlySpan<bool> carried)
    {
        int still = 0, filled = 0, changed = 0;
        for (int column = 0; column < page.Length; column++)
        {
            if (!page[column]) continue;
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            int edges = 0;
            for (int row = top, end; row < bottom; row = end)
            {
                int same = a[row..bottom].IndexOfAnyExcept(a[row]), differs = 0;
                end = same < 0 ? bottom : row + same;
                if (row > top && carried[column * a.Length + row] && SameEdge(a, row, b, row)) edges++;
                for (int each = row; each < end; each++)
                    if (a[each] != b[each]) differs++;
                if (end == bottom || end - row >= BandRows * 2) filled += differs; else changed += differs;
            }

            if (edges > 1) still++;
        }

        return still >= MinColumns && changed * 8 <= filled;
    }

    // A tall empty area shows no movement of its own, and neither does one with only the lines of an empty
    // table. The rows that left it still do: take the smallest movement that hides them, where a wrong
    // count can only drop empty rows.
    private ScrollShift? FindInBlank(ScrollCells before, ScrollCells after, int top, int limit)
    {
        if (limit < 2) return null;
        // Below the bars at the top, which are not known before the first movement. What has gone may be
        // behind them.
        int first = top, end = top + limit / 2, last = 0;
        while (first < end && SameRow(before, after, first)) first++;
        if (first == end) first = top;
        int bar = first;
        while (bar > top && !after.HasEdge(bar - 1)) bar--;
        for (int column = 0; column < after.Columns; column++)
            if (HasManyKinds(after.Column(column)[first..end]) && !before.Column(column).SequenceEqual(after.Column(column))) return null;
        for (int shift = 1; shift * 2 <= limit; shift++)
        {
            if (!Hides(last, shift)) continue;
            int column = 0;
            while (column < after.Columns && Hides(column, shift)) column++;
            if (column == after.Columns && Measure(before, after, shift, bar, []) is { Unexplained: 0 } found) return found;
            // The column that shows most of what has gone tells soonest that a movement is too small.
            if (column < after.Columns) last = column;
        }

        return null;

        bool Hides(int column, int shift)
        {
            ReadOnlySpan<ulong> a = before.Column(column), b = after.Column(column);
            for (int row = first + 1; row < end; row++)
            {
                bool edge = b[row] != b[row - 1];
                if (!edge && a[row + shift] == a[row + shift - 1]) continue;
                if (!SameEdge(b, row, a, row + shift) && (edge || !SameEdge(a, row + shift, b, row + shift))) return false;
            }

            return true;
        }
    }

    private static bool HasManyKinds(ReadOnlySpan<ulong> cells)
    {
        Span<ulong> kinds = stackalloc ulong[MaxBlankKinds];
        int known = 0;
        foreach (ulong cell in cells)
        {
            if (kinds[..known].Contains(cell)) continue;
            if (known == kinds.Length) return true;
            kinds[known++] = cell;
        }

        return false;
    }
}
