using System.Runtime.InteropServices;

namespace MyCapture.Core.Capture;

/// <summary>A rectangular, tightly packed, top-down BGRA32 frame.</summary>
public sealed class ScrollFrame
{
    public const int BytesPerPixel = 4;

    public ScrollFrame(int width, int height, byte[] pixels)
    {
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width));
        }

        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height));
        }

        ArgumentNullException.ThrowIfNull(pixels);

        long expected = checked((long)width * height * BytesPerPixel);
        if (expected > Array.MaxLength)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "The frame is too large for a managed byte array.");
        }

        if (pixels.LongLength < expected)
        {
            throw new ArgumentException(
                $"Pixel buffer is {pixels.LongLength} bytes but {expected} were expected for {width}x{height} BGRA32.",
                nameof(pixels));
        }

        Width = width;
        Height = height;
        Pixels = pixels;
    }

    public int Width { get; }

    public int Height { get; }

    public int Stride => checked(Width * BytesPerPixel);

    public byte[] Pixels { get; }
}

/// <summary>Pure pixel-space settings for deterministic scrolling-image stitching.</summary>
public readonly record struct ScrollStitchOptions(
    int MinOverlapRows = 8,
    long MaxOutputBytes = 256L * 1024 * 1024,
    int MaxOutputHeight = 32760)
{
    /// <summary>The scale of the display, 1 for 100 %. Scroll bars, shadows and the space between things are so much larger.</summary>
    public double Scale { get; init; } = 1;

    // Parameterless construction of a record struct zeroes fields instead of applying primary
    // constructor defaults, so callers use this explicit production-safe value.
    public static ScrollStitchOptions Default => new(
        MinOverlapRows: 8,
        MaxOutputBytes: 256L * 1024 * 1024,
        MaxOutputHeight: 32760);
}

public enum ScrollAppendKind
{
    Seeded,
    Appended,
    NoNewContent,
    NoOverlap,
    /// <summary>The view shows what was above the last one.</summary>
    WentBack,
    /// <summary>
    /// Something moved, but not the page: a box inside it or a pane beside it took the scroll input. The
    /// movement has no rows when all that was in the box has moved out of it.
    /// </summary>
    InnerBoxMoved,
    /// <summary>The verified next rows would exceed the configured byte or height bound.</summary>
    LimitReached,
}

public readonly record struct ScrollAppendResult(
    ScrollAppendKind Kind,
    int OverlapRows,
    int AppendedRows)
{
    /// <summary>What moved. No rows when nothing did.</summary>
    public ScrollMovement Movement { get; init; }

    /// <summary>The page stands still, but near its end something has changed. More of it may be loading.</summary>
    public bool IsLoading { get; init; }

    /// <summary>The page shows nothing at all, or it has not painted itself yet.</summary>
    public bool IsBlank { get; init; }
}

/// <summary>The part of the viewport that moved up between two viewports, in pixels.</summary>
/// <param name="Rows">How far it moved.</param>
/// <param name="IsPage">False when a box inside the page or a pane beside it moved and the page stayed.</param>
/// <param name="Left">The left edge of what moved.</param>
/// <param name="Top">Its first row.</param>
/// <param name="Right">The column after it.</param>
/// <param name="Bottom">The row after it.</param>
public readonly record struct ScrollMovement(int Rows, bool IsPage, int Left, int Top, int Right, int Bottom)
{
    /// <summary>
    /// Something around it stays, as around a box, but also as with a banner that has only now come up over the page.
    /// </summary>
    public bool MayBeBox { get; init; }

    /// <summary>What came into view is empty, or the page has not painted it yet.</summary>
    public bool IsEmpty { get; init; }

    /// <summary>How much there is to see of what came into view.</summary>
    public int Detail { get; init; }

    /// <summary>The last rows of the page in the view are empty, or the page has not painted them yet.</summary>
    public bool EndsEmpty { get; init; }

    /// <summary>Nothing of it lies in the columns that have moved with the page so far.</summary>
    public bool IsBesidePage { get; init; }

    /// <summary>The nearest row above it at which something stays, or 0.</summary>
    public int StaysAbove { get; init; }

    /// <summary>The nearest row below it at which something stays, or the height of the view.</summary>
    public int StaysBelow { get; init; }
}

/// <summary>
/// Builds the picture a window would show if it were tall enough for the whole page, from viewports
/// taken while the page scrolls. The movement between two viewports is found first
/// (<see cref="ScrollMotion"/>). What did not move with the page (<see cref="ScrollLayers"/>) then
/// appears once: bars at the top and side panes where the first viewport shows them, bars at the
/// bottom and floating buttons at the end. A viewport that cannot be aligned never changes the picture.
/// </summary>
public sealed class ScrollStitcher
{
    // Nobody sees a change of so few levels in a color.
    private const int MaxFaint = 3;

    private readonly ScrollStitchOptions _options;
    private readonly int _width;
    private readonly int _stride;
    private readonly ScrollMotion _motion = new();
    private readonly ScrollLayers _layers;
    private readonly ScrollImages _images;
    private byte[] _canvas = [];
    private int _height;
    private bool _isBox;

    // The viewport at the end of the picture, and the cells the picture itself shows there.
    private ScrollCells? _last;
    private ScrollCells? _spare;
    // The same viewport as the window has drawn it, when some of its lines had to be put back.
    private ScrollCells? _drawn;
    private ulong[] _shown = [];
    private bool[] _refreshed = [];
    // What the picture has below all that floats over its end, to go on from there.
    private readonly List<(int Column, int Row, ulong Cell)> _below = [];
    private byte[] _belowPixels = [];
    // Cells further up in the picture that nothing has shown yet.
    private readonly List<(int Column, int Row)> _missing = [];

    public ScrollStitcher(int frameWidth, ScrollStitchOptions options)
    {
        if (frameWidth <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frameWidth));
        }

        if (options.MinOverlapRows < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Minimum overlap rows must be at least one.");
        }

        if (options.MaxOutputBytes < 1 || options.MaxOutputBytes > Array.MaxLength)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Output byte limit is outside managed-array bounds.");
        }

        if (options.MaxOutputHeight < 1 || options.MaxOutputHeight > 32760)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Output height must be within WPF's safe bitmap range.");
        }

        _width = frameWidth;
        _stride = checked(frameWidth * ScrollFrame.BytesPerPixel);
        _options = options with { Scale = Math.Max(1, options.Scale) };
        _layers = new ScrollLayers(_options.Scale);
        _images = new ScrollImages(_options.Scale);
    }

    public int Height => _height;

    public int Width => _width;

    public bool HasContent => _height > 0;

    /// <summary>Rows at the top of the viewport that have not moved with the page.</summary>
    public int HeaderRows => _layers.Top;

    /// <summary>Rows of the viewport between the bars at its top and bottom that have not moved with the page.</summary>
    public int PageRows => _layers.BottomBar > _layers.Top ? _layers.BottomBar - _layers.Top : _last?.Rows ?? 0;

    /// <summary>How far the page may move at once so that all of it comes by where nothing floats over it.</summary>
    public int OpenRows => _layers.BottomBar > _layers.Top ? _layers.OpenRows : PageRows;

    /// <summary>In how many columns the first viewport has an empty box, for which the page may still be loading an image.</summary>
    public int EmptyBoxes => _images.EmptyBoxes;

    /// <summary>
    /// In how many columns the picture seems to lack an image that the page is still loading, and that begins above
    /// a row of the viewport.
    /// </summary>
    public int CountMissing(int end) => _layers.KnownPage.Length == 0 ? 0 : _images.CountMissing(_shown, end, _layers);

    /// <summary>
    /// Whether an image may still come somewhere in the viewport. The first one to do so tells how the page leaves the
    /// place of the others until then.
    /// </summary>
    public bool MayLearnFromImage => _layers.KnownPage.Length > 0 && _images.MayLearn(_shown, _layers);

    /// <summary>The first pixel column that has moved with the page, or 0 while nothing has moved.</summary>
    public int PageLeft => _last is null ? 0 : _last.Left(Math.Max(0, Array.IndexOf(_layers.Page, true)));

    /// <summary>Lets the picture begin with the next viewport instead. Nothing may have moved until then.</summary>
    public void BeginAgain() => (_last, _height) = (null, 0);

    public ScrollAppendResult Append(ScrollFrame frame) => Append(frame, 0, null, CancellationToken.None);

    /// <param name="frame">The next viewport.</param>
    /// <param name="expectedRows">The movement that the scroll input should have caused, or 0.</param>
    /// <param name="accept">Whether what moved extends the picture. Without it, only a movement of the page does.
    /// While the page stands still, whether what has changed there, given without rows, belongs in the picture.</param>
    /// <param name="cancellation">Stops before the picture changes.</param>
    public ScrollAppendResult Append(ScrollFrame frame, int expectedRows, Func<ScrollMovement, bool>? accept,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Width != _width || (_last is { } last && last.Rows != frame.Height))
        {
            throw new ArgumentException(
                $"Frame size {frame.Width}x{frame.Height} does not match the stitch size {_width}x{_last?.Rows}.",
                nameof(frame));
        }

        if (_last is null)
        {
            if (!Fits(frame.Height)) return new ScrollAppendResult(ScrollAppendKind.LimitReached, 0, 0);
            Seed(frame);
            return new ScrollAppendResult(ScrollAppendKind.Seeded, 0, _height);
        }

        ScrollCells cells = ScrollCells.Read(frame, _last, _spare), drawn = cells, before = _last;
        _spare = null;
        try
        {
            int bottom = _layers.BottomBar > 0 ? _layers.BottomBar : ScrollCells.FindUnchangedEnd(_last, cells);
            ScrollCells? same = _drawn is not null && drawn.IsSameAs(_drawn) ? _drawn : null;
            ScrollShift? found = same is null ? Find() : default(ScrollShift);
            if (_drawn is not null && found is { Rows: > 0 } first)
            {
                before = _last.PutBack(_drawn, drawn, first.Rows);
                if (before != _last) found = Find();
            }

            if (same is not null || _motion.Uneven > 0)
            {
                cells = drawn.Straighten(before, same is null ? _motion.Uneven : 0, _layers.Top, _layers.BottomBar, cancellation);
                if (same is null) found = Find();
            }

            // An image that fades in changes so little in the end that the view seemed to stand still before it was done.
            bool isFaint = found is not { Rows: not 0 } && ChangesFaintly(frame, _last, cells);
            if (found is null && !isFaint && ScrollRedraw.Find(_canvas.AsSpan((_height - cells.Rows) * _stride), _shown, _last, frame, cells,
                _layers.Top, bottom, _layers.KnownPage, expectedRows, _options.MinOverlapRows) is { } redrawn)
            {
                before = redrawn;
                found = Find();
            }

            if (found is not { Rows: > 0 } shift)
            {
                bool isBlank = ScrollMotion.IsEmpty(cells, before, _layers.Top, _layers.KnownPage, bottom);
                if (found is not { Rows: 0 } && !isFaint)
                    return new ScrollAppendResult(found is null ? ScrollAppendKind.NoOverlap : ScrollAppendKind.WentBack, 0, 0) { IsBlank = isBlank };
                ScrollMovement change = same is null ? FindChange(before, cells, out bool hasGone) : FindChange(same, drawn, out hasGone);
                // Between large bars, the page may have moved by more than it shows.
                if (hasGone && !isFaint && change.Bottom - change.Top < expectedRows + _options.MinOverlapRows)
                    return new ScrollAppendResult(ScrollAppendKind.NoOverlap, 0, 0) { IsBlank = isBlank };
                if (change.Right > 0 && !isFaint && accept is not null && !accept(change))
                    return new ScrollAppendResult(ScrollAppendKind.InnerBoxMoved, 0, 0) { Movement = change };
                Refresh(frame, before, cells, change);
                return new ScrollAppendResult(ScrollAppendKind.NoNewContent, frame.Height, 0)
                    { IsBlank = isBlank, IsLoading = !isFaint && change.Bottom * 3 > frame.Height * 2 };
            }

            ScrollMovement movement = ScrollMotion.Describe(before, cells, shift, bottom, _layers);
            int overlap = frame.Height - shift.Rows;
            if (accept is null ? !movement.IsPage : !accept(movement))
                return new ScrollAppendResult(ScrollAppendKind.InnerBoxMoved, 0, 0) { Movement = movement };
            if (!Fits(checked(_height + shift.Rows)))
                return new ScrollAppendResult(ScrollAppendKind.LimitReached, overlap, 0) { Movement = movement };

            cancellation.ThrowIfCancellationRequested();
            // The picture shows the same as this one, however that is drawn.
            for (int cell = 0; before != _last && cell < _shown.Length; cell++)
                if (_shown[cell] == _last.All[cell]) _shown[cell] = before.All[cell];
            Extend(frame, before, cells, movement);
            _drawn = drawn == cells ? null : drawn;
            (_last, cells) = (cells, _last);
            return new ScrollAppendResult(ScrollAppendKind.Appended, overlap, shift.Rows) { Movement = movement };

            ScrollShift? Find() => _motion.Find(before, cells, _layers.Top, bottom, _layers.KnownPage,
                _layers.Carried, _layers.Columns, expectedRows, _options.MinOverlapRows, cancellation);
        }
        finally
        {
            _spare = cells;
        }
    }

    public ScrollFrame ToImage() => new(_width, _height, GetImagePixels().ToArray());

    /// <summary>Borrow the packed BGRA pixels until the next append. Use ToImage for a snapshot.</summary>
    public ReadOnlySpan<byte> GetImagePixels()
    {
        if (!HasContent)
        {
            throw new InvalidOperationException("No frames have been stitched yet.");
        }

        return _canvas.AsSpan(0, checked(_height * _stride));
    }

    private bool Fits(int height) => height <= _options.MaxOutputHeight && (long)_stride * height <= _options.MaxOutputBytes;

    private void Seed(ScrollFrame frame)
    {
        Reserve(frame.Height);
        frame.Pixels.AsSpan(0, _stride * frame.Height).CopyTo(_canvas);
        _height = frame.Height;
        _last = ScrollCells.Read(frame);
        _shown = _last.All.ToArray();
        _refreshed = new bool[_shown.Length];
        _images.Begin(_last);
    }

    private void Reserve(int height)
    {
        long bytes = (long)_stride * height;
        if (_canvas.Length >= bytes) return;
        // Avoid a second near-limit allocation and full copy for just the last few rows.
        long limit = Math.Min(_options.MaxOutputBytes / _stride, _options.MaxOutputHeight) * _stride;
        long capacity = Math.Max(bytes, _canvas.Length * 2L);
        if (capacity >= limit - limit / 50) capacity = limit;
        byte[] canvas = GC.AllocateUninitializedArray<byte>((int)capacity);
        _canvas.AsSpan(0, _height * _stride).CopyTo(canvas);
        _canvas = canvas;
    }

    private void Extend(ScrollFrame frame, ScrollCells before, ScrollCells after, ScrollMovement movement)
    {
        int rows = after.Rows, shift = movement.Rows, shared = rows - shift;
        TakeOffFloating(after);
        Array.Clear(_refreshed);
        Reserve(_height + shift);
        frame.Pixels.AsSpan(shared * _stride, shift * _stride).CopyTo(_canvas.AsSpan(_height * _stride));
        _height += shift;
        for (int column = 0; column < after.Columns; column++)
        {
            if (after.HasOffsets)
            {
                for (int row = shared; row < rows; row++)
                    if (after.SourceRow(column, row) != row) CopyCell(frame, after, column, row, _height - rows + row);
            }
            Span<ulong> shown = _shown.AsSpan(column * rows, rows);
            for (int row = 0; row < shift; row++)
                if (shown[row] == ScrollLayers.Hidden) _missing.Add((column, _height - shift - rows + row));
            shown[shift..].CopyTo(shown);
            after.Column(column)[shared..].CopyTo(shown[shared..]);
        }

        if (_layers.KnownPage.Length == 0) _isBox = !movement.IsPage;
        _layers.Read(before, after, shift, _motion.Considered, _isBox);
        _layers.Choose(before, after, _shown, frame);
        _images.Learn(before.All, before, after, shift, _layers);
        for (int column = 0; column < after.Columns; column++)
        {
            ReadOnlySpan<int> sources = _layers.Sources(column);
            ReadOnlySpan<bool> hides = _layers.Hides(column);
            for (int row = 0; row < rows; row++)
            {
                if (sources[row] >= 0) Show(frame, after, column, sources[row], row);
                else if (row < _layers.Guard) ShowLate(frame, after, column, row, before.Column(column)[Math.Min(row + shift, rows - 1)]);
                if (hides[row]) _shown[column * rows + row] = ScrollLayers.Hidden;
            }
        }

        ShowMissing(frame, after);
        PutOnFloating(frame, after);
    }

    // While a pane stays, a card may float over the same part of it. That comes into view when the pane is
    // pushed away at the end of the page.
    private void ShowMissing(ScrollFrame frame, ScrollCells cells)
    {
        int top = _height - cells.Rows;
        _missing.RemoveAll(cell =>
        {
            int from = _layers.FindInPane(cell.Column, cell.Row - top);
            if (from >= 0) CopyCell(frame, cells, cell.Column, from, cell.Row);
            return from >= 0;
        });
    }

    // The picture ends as the viewport does, with all that floats over the page.
    private void PutOnFloating(ScrollFrame frame, ScrollCells cells)
    {
        _layers.FindEnd();
        for (int column = 0, at = 0; column < cells.Columns; column++)
        {
            for (int row = 0; row < cells.Rows; row++)
            {
                if (!_layers.EndsWith(column, row)) continue;
                Span<byte> pixels = PictureCell(cells, column, row);
                if (_belowPixels.Length < at + pixels.Length) Array.Resize(ref _belowPixels, Math.Max(at + pixels.Length, _belowPixels.Length * 2));
                pixels.CopyTo(_belowPixels.AsSpan(at));
                at += pixels.Length;
                _below.Add((column, row, _shown[column * cells.Rows + row]));
                Show(frame, cells, column, row, row);
            }
        }
    }

    private void TakeOffFloating(ScrollCells cells)
    {
        int at = 0;
        foreach ((int column, int row, ulong cell) in _below)
        {
            Span<byte> pixels = PictureCell(cells, column, row);
            _belowPixels.AsSpan(at, pixels.Length).CopyTo(pixels);
            _shown[column * cells.Rows + row] = cell;
            at += pixels.Length;
        }

        _below.Clear();
    }

    private Span<byte> PictureCell(ScrollCells cells, int column, int row)
    {
        int left = cells.Left(column);
        return _canvas.AsSpan((_height - cells.Rows + row) * _stride + left * ScrollFrame.BytesPerPixel,
            (cells.Left(column + 1) - left) * ScrollFrame.BytesPerPixel);
    }

    // The page stands still, but an image that loads late may have appeared since the last look. Tells as well
    // whether next to nothing is left of what had come here with the page.
    private ScrollMovement FindChange(ScrollCells before, ScrollCells after, out bool hasGone)
    {
        int left = after.Columns, top = after.Rows, right = 0, bottom = 0, kept = 0, gone = 0;
        ReadOnlySpan<bool> page = _layers.KnownPage;
        for (int column = 0; column < after.Columns; column++)
        {
            if (page.Length > 0 && !page[column]) continue;
            for (int row = _layers.Top; row < after.Rows; row++)
            {
                if (page.Length > 0 && row >= _layers.Guard && _layers.Carried[column * after.Rows + row])
                {
                    if (ScrollCells.SameEdge(before.Column(column), row, after.Column(column), row)) kept++; else gone++;
                }

                if (!HasChanged(before, after, column, row)) continue;
                (left, right) = (Math.Min(left, column), column + 1);
                (top, bottom) = (Math.Min(top, row), Math.Max(bottom, row + 1));
            }
        }

        hasGone = gone > kept * 8;
        if (right == 0) return default;
        // A box may be wider than the page.
        while (left > 0 && Changes(left - 1)) left--;
        while (right < after.Columns && Changes(right)) right++;
        (int above, int below) = ScrollMotion.FindWhatStays(before, after, 0, left, top, right, bottom);
        return new ScrollMovement(0, false, after.Left(left), top, after.Left(right), bottom)
        {
            StaysAbove = above,
            StaysBelow = below,
        };

        bool Changes(int column) => !before.Column(column)[top..bottom].SequenceEqual(after.Column(column)[top..bottom]);
    }

    // Whether all that has changed on the page did so by less than can be seen.
    private bool ChangesFaintly(ScrollFrame frame, ScrollCells before, ScrollCells after)
    {
        ReadOnlySpan<bool> page = _layers.KnownPage;
        for (int column = 0; column < after.Columns; column++)
        {
            if (page.Length > 0 && !page[column]) continue;
            for (int row = _layers.Top; row < after.Rows; row++)
            {
                if (!HasChanged(before, after, column, row)) continue;
                ReadOnlySpan<byte> shown = PictureCell(after, column, row);
                ReadOnlySpan<byte> now = frame.Pixels.AsSpan(after.SourceRow(column, row) * _stride + after.Left(column) * ScrollFrame.BytesPerPixel, shown.Length);
                for (int at = 0; at < now.Length; at++)
                    if (Math.Abs(now[at] - shown[at]) > MaxFaint) return false;
            }
        }

        return true;
    }

    private void Refresh(ScrollFrame frame, ScrollCells before, ScrollCells after, ScrollMovement change)
    {
        // The picture begins with the first view, as long as nothing has moved.
        if (_layers.KnownPage.Length == 0) return;
        _images.Learn(_shown, before, after, 0, _layers);
        for (int column = 0; column < after.Columns; column++)
        {
            for (int row = 0; row < _layers.Guard; row++) ShowLate(frame, after, column, row, _shown[column * after.Rows + row]);
            int top = Math.Max(change.Top, _layers.PageBegin(column));
            // Next to a picture there may be more of them, but also a scroll bar.
            if ((after.Left(column) < change.Left || after.Left(column) >= change.Right) && !HasDetail(after.Column(column), top, change.Bottom)) continue;
            for (int row = top; row < change.Bottom; row++)
            {
                if (!HasChanged(before, after, column, row)) continue;
                _refreshed[column * after.Rows + row] = true;
                Show(frame, after, column, row, row);
            }
        }

        static bool HasDetail(ReadOnlySpan<ulong> cells, int top, int end)
        {
            int edges = 0;
            for (int row = top + 1; row < end; row++)
                if (cells[row] != cells[row - 1]) edges++;
            return edges * 4 > end - top;
        }
    }

    // Below the bars at the top, the picture keeps what the earlier viewport shows, as one may only now have come up
    // there. No bar covers an image that has come late, unless the picture shows the image already.
    private void ShowLate(ScrollFrame frame, ScrollCells cells, int column, int row, ulong place)
    {
        int cell = column * cells.Rows + row;
        if (_layers.Floats(column, row) || (!_refreshed[cell] && (_shown[cell] != place || !_images.IsLate(column, row)))) return;
        _refreshed[cell] = true;
        Show(frame, cells, column, row, row);
    }

    // What the picture took from an earlier viewport because something covers it now has not changed.
    private bool HasChanged(ScrollCells before, ScrollCells after, int column, int row)
    {
        int cell = column * after.Rows + row;
        return after.Column(column)[row] != _shown[cell] && (_shown[cell] == before.Column(column)[row] || _refreshed[cell]);
    }

    private void Show(ScrollFrame frame, ScrollCells cells, int column, int frameRow, int row)
    {
        CopyCell(frame, cells, column, frameRow, _height - cells.Rows + row);
        _shown[column * cells.Rows + row] = cells.Column(column)[frameRow];
    }

    private void CopyCell(ScrollFrame frame, ScrollCells cells, int column, int frameRow, int canvasRow)
    {
        int left = cells.Left(column), width = cells.Left(column + 1) - left;
        MemoryMarshal.Cast<byte, uint>(frame.Pixels.AsSpan(cells.SourceRow(column, frameRow) * _stride, _stride)).Slice(left, width)
            .CopyTo(MemoryMarshal.Cast<byte, uint>(_canvas.AsSpan(canvasRow * _stride, _stride))[left..]);
    }
}
