using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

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
    int FixedHeaderHeight = 0,
    double MaxRowMismatchRatio = 0.02,
    int MinOverlapRows = 8,
    bool AutoDetectFixedHeader = true,
    double MaxAutoHeaderRatio = 0.35,
    long MaxOutputBytes = 256L * 1024 * 1024,
    int MaxOutputHeight = 32760)
{
    // Parameterless construction of a record struct zeroes fields instead of applying primary
    // constructor defaults, so callers use this explicit production-safe value.
    public static ScrollStitchOptions Default => new(
        FixedHeaderHeight: 0,
        MaxRowMismatchRatio: 0.02,
        MinOverlapRows: 8,
        AutoDetectFixedHeader: true,
        MaxAutoHeaderRatio: 0.35,
        MaxOutputBytes: 256L * 1024 * 1024,
        MaxOutputHeight: 32760);
}

public enum ScrollAppendKind
{
    Seeded,
    Appended,
    NoNewContent,
    NoOverlap,
    /// <summary>The verified next rows would exceed the configured byte or height bound.</summary>
    LimitReached,
}

public readonly record struct ScrollAppendResult(
    ScrollAppendKind Kind,
    int OverlapRows,
    int AppendedRows);

internal readonly record struct ScrollOverlapSearchStatistics(
    int CandidatesConsidered,
    long RowPairChecks,
    int PixelRowComparisons,
    int VerificationRowComparisons,
    int HeaderRowComparisons,
    int UnchangedFrameRowComparisons,
    int DistinctRowClasses,
    int WorkLimit,
    bool StoppedAtWorkLimit);

/// <summary>
/// Deterministically stitches successive scroll frames by matching each frame's leading
/// content against the current canvas tail. Automatic detection defers fixed bands while
/// frames match the seed and requires an unambiguous shift in the moving content. Exact
/// row classes and memoized tolerant comparisons bound the search on repetitive pages.
/// Only a verified append can replace the footer at the end of the canvas.
/// </summary>
public sealed class ScrollStitcher
{
    internal const int WorkLimitPerOverlapRow = 16;
    internal const int WorkLimitBase = 256;
    internal const int KillerCapacity = 4;
    internal const int DenseMemoMaxClasses = 1024;

    private readonly ScrollStitchOptions _options;
    private readonly int _width;
    private readonly int _stride;
    private readonly int _maxMismatchBytes;
    private readonly MemoryStream _canvas;
    private readonly Dictionary<ulong, int> _firstClassByHash = new();
    private readonly Dictionary<long, bool> _sparseMemo = new();
    private int[] _rowClasses = [];
    private int[] _classRepresentatives = [];
    private int[] _nextClassWithHash = [];
    private byte[] _denseMemo = [];

    private int _canvasHeight;
    private int _lastFrameHeight;
    // Only the part that could not also be moving content is certain. Keep the
    // upper bound until a later viewport disambiguates two equal-colored margins.
    private int _minFooterHeight;
    private int _maxFooterHeight = -1;
    // The previous verified movement. One wheel step moves a window by a steady amount.
    private int _lastShift;
    private readonly List<int> _fits = [];
    private readonly List<double> _fitEvidence = [];
    private readonly Dictionary<ulong, int> _rowCounts = [];
    private ulong[] _rowHashes = [];
    private double[] _rowWeights = [];
    private bool _seeded;
    private bool _headerResolved;
    private int _effectiveHeader;

    public ScrollStitcher(int frameWidth, ScrollStitchOptions options)
    {
        if (frameWidth <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frameWidth));
        }

        if (options.FixedHeaderHeight < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Fixed header height cannot be negative.");
        }

        if (options.MinOverlapRows < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Minimum overlap rows must be at least one.");
        }

        if (options.MaxRowMismatchRatio is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Row mismatch ratio must be between zero and one.");
        }

        if (options.MaxAutoHeaderRatio is < 0 or > 0.8)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Auto-header ratio must be between zero and 0.8.");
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
        _options = options;
        _maxMismatchBytes = (int)Math.Floor(_stride * _options.MaxRowMismatchRatio);
        _canvas = new MemoryStream(capacity: Math.Min((int)options.MaxOutputBytes, 4 * 1024 * 1024));
        _effectiveHeader = options.FixedHeaderHeight;
        _headerResolved = options.FixedHeaderHeight > 0 || !options.AutoDetectFixedHeader;
    }

    public int Height => _canvasHeight;

    public int Width => _width;

    public int EffectiveHeaderHeight => _effectiveHeader;

    public bool HasContent => _seeded && _canvasHeight > 0;

    /// <summary>The most recent append's search, or zeroes when no search ran.</summary>
    internal ScrollOverlapSearchStatistics LastOverlapSearch { get; private set; }

    public ScrollAppendResult Append(ScrollFrame frame) => Append(frame, CancellationToken.None);

    public ScrollAppendResult Append(ScrollFrame frame, CancellationToken cancellation) =>
        AppendCore(frame, expectedShift: null, cancellation);

    /// <summary>
    /// A repaint sample suggests a particular movement. Commit it only if the normal whole-frame
    /// overlap search agrees. A discarded early frame must not fix the header for the real one.
    /// </summary>
    public ScrollAppendResult? TryAppendShift(ScrollFrame frame, int expectedShift, CancellationToken cancellation)
    {
        if (!_seeded) throw new InvalidOperationException("Seed the stitcher before checking a shift.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedShift);

        (bool resolved, int header) = (_headerResolved, _effectiveHeader);
        bool accepted = false;
        try
        {
            ScrollAppendResult result = AppendCore(frame, expectedShift, cancellation);
            accepted = result.Kind == ScrollAppendKind.Appended;
            return accepted ? result : null;
        }
        finally
        {
            if (!accepted) (_headerResolved, _effectiveHeader) = (resolved, header);
        }
    }

    private ScrollAppendResult AppendCore(ScrollFrame frame, int? expectedShift, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        LastOverlapSearch = default;
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Width != _width)
        {
            throw new ArgumentException(
                $"Frame width {frame.Width} does not match the stitch width {_width}.",
                nameof(frame));
        }

        if (!_seeded)
        {
            if (!CanGrowTo(frame.Height))
            {
                return new ScrollAppendResult(ScrollAppendKind.LimitReached, 0, 0);
            }

            Seed(frame);
            return new ScrollAppendResult(ScrollAppendKind.Seeded, 0, _canvasHeight);
        }

        int headerRowComparisons = ResolveHeaderIfNeeded(frame, out int unchangedFrameRowComparisons);
        int header = Math.Min(_effectiveHeader, Math.Max(0, frame.Height - _options.MinOverlapRows));
        int footer = MatchFooter(frame, header, cancellation);
        if (footer < 0)
        {
            return new ScrollAppendResult(ScrollAppendKind.NoOverlap, 0, 0);
        }

        int overlap = FindOverlap(frame, header, footer, headerRowComparisons, unchangedFrameRowComparisons, cancellation);
        if (overlap < 0)
        {
            return new ScrollAppendResult(ScrollAppendKind.NoOverlap, 0, 0);
        }

        int firstNewRow = header + overlap;
        int newRows = frame.Height - footer - firstNewRow;
        if (expectedShift.HasValue && newRows != expectedShift.Value)
        {
            return new ScrollAppendResult(ScrollAppendKind.NoOverlap, 0, 0);
        }

        if (newRows <= 0)
        {
            // A duplicate cannot establish a footer, even with an explicit header.
            return new ScrollAppendResult(ScrollAppendKind.NoNewContent, overlap + footer - _minFooterHeight, 0);
        }

        if (!CanGrowTo(checked(_canvasHeight + newRows)))
        {
            return new ScrollAppendResult(ScrollAppendKind.LimitReached, overlap, 0);
        }

        // A blank margin above a fixed bar may also have matched at rest. Keep as much
        // of the verified canvas as the shifted rows explain before replacing its tail.
        int maxFooter = footer;
        int moved = CountMovedFooterRows(frame, firstNewRow, footer, _minFooterHeight);
        footer -= moved;
        firstNewRow += moved;
        overlap += moved;

        if (expectedShift.HasValue && maxFooter > 0 &&
            !HasPaintedBody(frame, frame.Height - maxFooter - newRows, newRows))
        {
            return new ScrollAppendResult(ScrollAppendKind.NoOverlap, 0, 0);
        }

        cancellation.ThrowIfCancellationRequested();
        _canvas.Position = (_canvasHeight - footer) * _stride;
        _canvas.Write(frame.Pixels, firstNewRow * _stride, (newRows + footer) * _stride);
        _canvasHeight += newRows;
        _lastFrameHeight = frame.Height;
        _minFooterHeight = footer;
        _maxFooterHeight = maxFooter;
        _lastShift = newRows;
        return new ScrollAppendResult(ScrollAppendKind.Appended, overlap, newRows);
    }

    public ScrollFrame ToImage() => new(_width, _canvasHeight, GetImagePixels().ToArray());

    /// <summary>Borrow the packed BGRA pixels until the next append. Use ToImage for a snapshot.</summary>
    public ReadOnlySpan<byte> GetImagePixels()
    {
        if (!HasContent)
        {
            throw new InvalidOperationException("No frames have been stitched yet.");
        }

        return _canvas.GetBuffer().AsSpan(0, checked(_canvasHeight * _stride));
    }

    private bool CanGrowTo(int height)
    {
        if (height <= 0 || height > _options.MaxOutputHeight)
        {
            return false;
        }

        long bytes = checked((long)_stride * height);
        return bytes <= _options.MaxOutputBytes && bytes <= Array.MaxLength;
    }

    private void Seed(ScrollFrame frame)
    {
        int bytes = checked(_stride * frame.Height);
        _canvas.Write(frame.Pixels, 0, bytes);
        _canvasHeight = frame.Height;
        _lastFrameHeight = frame.Height;
        _seeded = true;
        _effectiveHeader = Math.Min(_effectiveHeader, Math.Max(0, frame.Height - _options.MinOverlapRows));
    }

    /// <summary>
    /// Detects an unchanged leading prefix between the seed and the first changed frame,
    /// capped to a fraction of the frame. If the entire capped prefix matches, equal-height
    /// frames are checked from the bottom upward using the same row tolerance. A frame that
    /// still matches the seed leaves the header unresolved and the canvas unchanged, allowing
    /// a later repainted frame to determine the header. Prefix and unchanged-frame checks
    /// are counted separately and neither consumes the overlap search's work limit.
    /// </summary>
    private int ResolveHeaderIfNeeded(ScrollFrame frame, out int unchangedFrameRowComparisons)
    {
        unchangedFrameRowComparisons = 0;
        if (_headerResolved)
        {
            return 0;
        }

        int contentFloor = _options.MinOverlapRows;
        int ratioCap = (int)Math.Floor(frame.Height * _options.MaxAutoHeaderRatio);
        int maxRows = Math.Min(ratioCap, Math.Min(frame.Height, _canvasHeight) - contentFloor);
        if (maxRows <= 0)
        {
            _headerResolved = true;
            _effectiveHeader = 0;
            return 0;
        }

        byte[] canvas = _canvas.GetBuffer();
        int equalPrefix = 0;
        int comparisons = 0;
        for (int row = 0; row < maxRows; row++)
        {
            comparisons++;
            if (!RowsMatch(frame.Pixels.AsSpan(row * _stride, _stride),
                canvas.AsSpan(row * _stride, _stride), _maxMismatchBytes))
            {
                break;
            }

            equalPrefix++;
        }

        if (equalPrefix == maxRows && frame.Height == _canvasHeight)
        {
            bool unchanged = true;
            for (int row = frame.Height - 1; row >= maxRows; row--)
            {
                unchangedFrameRowComparisons++;
                if (!RowsMatch(frame.Pixels.AsSpan(row * _stride, _stride),
                    canvas.AsSpan(row * _stride, _stride), _maxMismatchBytes))
                {
                    unchanged = false;
                    break;
                }
            }

            if (unchanged)
            {
                return comparisons;
            }
        }

        _headerResolved = true;
        _effectiveHeader = equalPrefix;
        return comparisons;
    }

    // A fixed bar or scrollbar can make an early repaint sample look ready while
    // the newly exposed center of a virtualized list is still blank. Wait for the
    // normal capture in that case, which also permits genuine blank content.
    private static bool HasPaintedBody(ScrollFrame frame, int firstRow, int count)
    {
        int inset = frame.Width / 4;
        ReadOnlySpan<uint> pixels = MemoryMarshal.Cast<byte, uint>(frame.Pixels);
        int start = firstRow * frame.Width + inset;
        uint first = pixels[start];
        for (int i = 0; i < count; i++, start += frame.Width)
        {
            if (pixels.Slice(start, frame.Width - 2 * inset).ContainsAnyExcept(first)) return true;
        }

        return false;
    }

    // Only the first real movement can establish a footer. Never shorten a committed
    // image to accommodate a later change of layout or an unverified repaint sample.
    private int MatchFooter(ScrollFrame frame, int header, CancellationToken cancellation)
    {
        if (frame.Height != _lastFrameHeight)
        {
            return _minFooterHeight == 0 ? 0 : -1;
        }

        int limit = _maxFooterHeight;
        if (limit < 0 && _options.AutoDetectFixedHeader && _headerResolved)
        {
            limit = Math.Min((int)Math.Floor(frame.Height * _options.MaxAutoHeaderRatio),
                frame.Height - header - _options.MinOverlapRows);
        }

        int rows = 0;
        while (rows < limit)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!RowsMatch(frame.Pixels.AsSpan((frame.Height - rows - 1) * _stride, _stride),
                _canvas.GetBuffer().AsSpan((_canvasHeight - rows - 1) * _stride, _stride), _maxMismatchBytes))
            {
                break;
            }

            rows++;
        }

        return rows < _minFooterHeight ? -1 : rows;
    }

    /// <summary>
    /// Searches longest to shortest. Direct comparisons and uncached comparisons of
    /// different row classes share the work limit. Band detection and verification of
    /// the successful candidate are separate.
    /// </summary>
    private int FindOverlap(ScrollFrame frame, int header, int footer, int headerRowComparisons,
        int unchangedFrameRowComparisons, CancellationToken cancellation)
    {
        int frameContent = frame.Height - header - footer;
        int maxOverlap = Math.Min(frameContent, _canvasHeight - header - footer);
        if (maxOverlap < _options.MinOverlapRows)
        {
            return -1;
        }

        ReadOnlySpan<byte> frameRows = frame.Pixels.AsSpan(header * _stride, maxOverlap * _stride);
        ReadOnlySpan<byte> canvasRows = _canvas.GetBuffer().AsSpan(
            (_canvasHeight - footer - maxOverlap) * _stride, maxOverlap * _stride);
        bool requireUnique = _options.AutoDetectFixedHeader && frame.Height == _lastFrameHeight;
        var counters = new SearchCounters
        {
            HeaderRowComparisons = headerRowComparisons,
            UnchangedFrameRowComparisons = unchangedFrameRowComparisons,
            WorkLimit = WorkLimitPerOverlapRow * maxOverlap + WorkLimitBase,
        };

        bool tryDirect = requireUnique && unchangedFrameRowComparisons == 0;
        Span<int> frameKillers = stackalloc int[KillerCapacity];
        Span<int> canvasKillers = stackalloc int[KillerCapacity];
        int frameKillerCount = 0;
        int canvasKillerCount = 0;

        _fits.Clear();
        for (int start = 0; start <= maxOverlap - _options.MinOverlapRows; start++)
        {
            cancellation.ThrowIfCancellationRequested();
            counters.CandidatesConsidered++;
            // A direct scan usually finishes before the cost of hashing two full
            // viewports. Switch to memoization once for long runs of similar rows.
            bool? matched = tryDirect
                ? MatchDirect(frameRows, canvasRows, maxOverlap, start, ref counters) : null;
            if (matched is null)
            {
                if (counters.DistinctRowClasses == 0)
                {
                    tryDirect = false;
                    counters.DistinctRowClasses = PrepareRowClasses(frameRows, canvasRows, maxOverlap, cancellation);
                }

                matched = CandidateMatches(frameRows, canvasRows, maxOverlap, start,
                    frameKillers, ref frameKillerCount, canvasKillers, ref canvasKillerCount, ref counters);
            }

            if (matched.Value)
            {
                // Every shorter overlap of a uniform run fits too. It can only continue the
                // step already seen, or stand for a blank area that fills most of the view.
                if (requireUnique && start > 0 && IsUniformPrefix(frameRows, maxOverlap - start))
                {
                    if (_fits.Count == 0 && _lastShift >= start && _lastShift <= maxOverlap - _options.MinOverlapRows)
                        _fits.Add(_lastShift);
                    else if (_fits.Count == 0 && start * 2 <= maxOverlap)
                        _fits.Add(start);
                    break;
                }

                _fits.Add(start);
                if (!requireUnique || (start == 0 && frameRows.SequenceEqual(canvasRows))) break;
            }

            if (counters.StoppedAtWorkLimit)
            {
                break;
            }
        }

        int match = ChooseShift(frame, header, footer, maxOverlap);
        if (match < 0)
        {
            return FinishSearch(-1, counters);
        }

        int overlap = maxOverlap - match;
        return FinishSearch(VerifyOverlap(frameRows, canvasRows, match, overlap, ref counters) ? overlap : -1, counters);
    }

    private bool? MatchDirect(ReadOnlySpan<byte> frameRows, ReadOnlySpan<byte> canvasRows,
        int maxOverlap, int start, ref SearchCounters counters)
    {
        for (int row = 0; row < maxOverlap - start; row++)
        {
            // Leave the rest of the shared work limit for the memoized search.
            if (counters.PixelRowComparisons >= 3 * maxOverlap) return null;
            counters.RowPairChecks++;
            counters.PixelRowComparisons++;
            if (!RowsMatch(frameRows.Slice(row * _stride, _stride),
                canvasRows.Slice((start + row) * _stride, _stride), _maxMismatchBytes))
            {
                return false;
            }
        }

        return true;
    }

    // A run of identical rows cannot establish movement or contradict an earlier,
    // longer match. Every shorter candidate is a prefix of this same uniform run.
    private bool IsUniformPrefix(ReadOnlySpan<byte> rows, int count)
    {
        for (int row = 1; row < count; row++)
        {
            if (!RowsMatch(rows[.._stride], rows.Slice(row * _stride, _stride), _maxMismatchBytes))
                return false;
        }

        return count > 1;
    }

    /// <summary>
    /// Several shifts can fit a page with empty cells, short lines or repeated messages. Keep
    /// the one that explains clearly more distinct rows than the others. Comparable shifts mean
    /// repeating content: accept only the step already seen on this page, or an area of empty
    /// rows where a wrong count cannot drop content.
    /// </summary>
    private int ChooseShift(ScrollFrame frame, int header, int footer, int rowCount)
    {
        if (_fits.Count < 2) return _fits.Count == 0 ? -1 : _fits[0];

        PrepareEvidence(frame.Pixels.AsSpan(header * _stride, rowCount * _stride),
            _canvas.GetBuffer().AsSpan((_canvasHeight - footer - rowCount) * _stride, rowCount * _stride), rowCount);
        _fitEvidence.Clear();
        int match = -1;
        double best = -1;
        foreach (int start in _fits)
        {
            double evidence = MeasureEvidence(rowCount, start);
            _fitEvidence.Add(evidence);
            if (start > 0 && evidence > best) (best, match) = (evidence, start);
        }

        if (_fits[0] == 0 && _fitEvidence[0] * 2 >= best) return 0;

        // A repeat counts only when it covers a good part of the same overlap. One repeated
        // message at the edge of a long unique overlap is a coincidence.
        bool rival = false, steady = false;
        for (int i = 0; i < _fits.Count; i++)
        {
            int start = _fits[i];
            if (start == 0 || _fitEvidence[i] * 4 < best || (rowCount - start) * 3 < rowCount - match) continue;
            rival |= start != match;
            steady |= start == _lastShift;
        }

        if (!rival) return match;
        if (steady) return _lastShift;

        // Empty rows have to fill at least half of the view before they stand for movement.
        // Rows at the bottom that only one shift explains then settle which one it was.
        int longest = _fits[0] == 0 ? _fits[1] : _fits[0];
        if (longest * 2 > rowCount || !HasFewRowKinds(rowCount - longest)) return -1;
        int plain = longest, explained = -1;
        foreach (int start in _fits)
        {
            if (start == 0) continue;
            int rows = CountMovedFooterRows(frame, header + rowCount - start, footer, 0);
            if (rows > explained) (explained, plain) = (rows, start);
        }

        return plain;
    }

    // Rows at the bottom that the same shift also explains belong to the page, not to a fixed bar.
    private int CountMovedFooterRows(ScrollFrame frame, int firstNewRow, int footer, int minFooter)
    {
        int rows = 0;
        while (footer - rows > minFooter && RowsMatch(
            _canvas.GetBuffer().AsSpan((_canvasHeight - footer + rows) * _stride, _stride),
            frame.Pixels.AsSpan((firstNewRow + rows) * _stride, _stride), _maxMismatchBytes))
        {
            rows++;
        }

        return rows;
    }

    private bool HasFewRowKinds(int count)
    {
        Span<ulong> kinds = stackalloc ulong[4];
        int known = 0;
        foreach (ulong hash in _rowHashes.AsSpan(0, count))
        {
            if (kinds[..known].Contains(hash)) continue;
            if (known == kinds.Length) return false;
            kinds[known++] = hash;
        }

        return true;
    }

    // A row that recurs, such as an empty cell, says little about movement. Weigh each row by
    // its rarity and leave out the right edge, where a scrollbar moves against the content.
    private void PrepareEvidence(ReadOnlySpan<byte> frameRows, ReadOnlySpan<byte> canvasRows, int rowCount)
    {
        if (_rowWeights.Length < rowCount)
        {
            _rowHashes = new ulong[rowCount * 2];
            _rowWeights = new double[rowCount];
        }

        int bytes = _stride - Math.Min(_width / 8, 40) * ScrollFrame.BytesPerPixel;
        _rowCounts.Clear();
        for (int row = 0; row < rowCount * 2; row++)
        {
            ulong hash = HashRow(SearchRow(frameRows, canvasRows, rowCount, row)[..bytes]);
            _rowHashes[row] = hash;
            CollectionsMarshal.GetValueRefOrAddDefault(_rowCounts, hash, out _)++;
        }

        for (int row = 0; row < rowCount; row++) _rowWeights[row] = 1.0 / _rowCounts[_rowHashes[row]];
    }

    private double MeasureEvidence(int rowCount, int start)
    {
        ReadOnlySpan<ulong> frame = _rowHashes.AsSpan(0, rowCount - start);
        ReadOnlySpan<ulong> canvas = _rowHashes.AsSpan(rowCount + start, rowCount - start);
        double evidence = 0;
        for (int row = 0; row < frame.Length; row++)
        {
            if (frame[row] == canvas[row]) evidence += _rowWeights[row];
        }

        return evidence;
    }

    private int PrepareRowClasses(ReadOnlySpan<byte> frameRows, ReadOnlySpan<byte> canvasRows,
        int maxOverlap, CancellationToken cancellation)
    {
        int classCount = BuildRowClasses(frameRows, canvasRows, maxOverlap, cancellation);
        _sparseMemo.Clear();
        if (classCount <= DenseMemoMaxClasses)
        {
            int usedLength = classCount * classCount;
            if (_denseMemo.Length < usedLength)
            {
                _denseMemo = new byte[usedLength];
            }

            Array.Clear(_denseMemo, 0, usedLength);
        }

        return classCount;
    }

    private bool CandidateMatches(ReadOnlySpan<byte> frameRows, ReadOnlySpan<byte> canvasRows,
        int maxOverlap, int start, Span<int> frameKillers, ref int frameKillerCount,
        Span<int> canvasKillers, ref int canvasKillerCount, ref SearchCounters counters)
    {
        int overlap = maxOverlap - start;
        for (int index = 0; index < frameKillerCount; index++)
        {
            int row = frameKillers[index];
            if (row < overlap && !PairMatches(frameRows, canvasRows, maxOverlap,
                row, start + row, ref counters))
            {
                PromoteKiller(frameKillers, ref frameKillerCount, row);
                return false;
            }
        }

        for (int index = 0; index < canvasKillerCount; index++)
        {
            int row = canvasKillers[index];
            if (row >= start && !PairMatches(frameRows, canvasRows, maxOverlap,
                row - start, row, ref counters))
            {
                PromoteKiller(canvasKillers, ref canvasKillerCount, row);
                return false;
            }
        }

        for (int row = 0; row < overlap; row++)
        {
            if (!PairMatches(frameRows, canvasRows, maxOverlap, row, start + row, ref counters))
            {
                if (!counters.StoppedAtWorkLimit)
                {
                    PromoteKiller(frameKillers, ref frameKillerCount, row);
                    PromoteKiller(canvasKillers, ref canvasKillerCount, start + row);
                }

                return false;
            }
        }

        return true;
    }

    private static void PromoteKiller(Span<int> killers, ref int count, int row)
    {
        int index = 0;
        while (index < count && killers[index] != row)
        {
            index++;
        }

        if (index == count && count < killers.Length)
        {
            count++;
        }

        for (index = Math.Min(index, killers.Length - 1); index > 0; index--)
        {
            killers[index] = killers[index - 1];
        }

        killers[0] = row;
    }

    private int BuildRowClasses(ReadOnlySpan<byte> frameRows, ReadOnlySpan<byte> canvasRows,
        int rowCount, CancellationToken cancellation)
    {
        int totalRows = rowCount * 2;
        if (_rowClasses.Length < totalRows)
        {
            int capacity = Math.Max(totalRows, _rowClasses.Length * 2);
            _rowClasses = new int[capacity];
            _classRepresentatives = new int[capacity];
            _nextClassWithHash = new int[capacity];
        }

        _firstClassByHash.Clear();
        int classCount = 0;
        for (int row = 0; row < totalRows; row++)
        {
            cancellation.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> pixels = SearchRow(frameRows, canvasRows, rowCount, row);
            ulong hash = HashRow(pixels);
            int firstClass = _firstClassByHash.TryGetValue(hash, out int first) ? first : -1;
            int matchingClass = firstClass;
            while (matchingClass >= 0)
            {
                if (pixels.SequenceEqual(SearchRow(frameRows, canvasRows, rowCount,
                    _classRepresentatives[matchingClass])))
                {
                    break;
                }

                matchingClass = _nextClassWithHash[matchingClass];
            }

            if (matchingClass < 0)
            {
                matchingClass = classCount++;
                _classRepresentatives[matchingClass] = row;
                _nextClassWithHash[matchingClass] = firstClass;
                _firstClassByHash[hash] = matchingClass;
            }

            _rowClasses[row] = matchingClass;
        }

        return classCount;
    }

    private ReadOnlySpan<byte> SearchRow(ReadOnlySpan<byte> frameRows, ReadOnlySpan<byte> canvasRows,
        int rowCount, int row) => row < rowCount
            ? frameRows.Slice(row * _stride, _stride)
            : canvasRows.Slice((row - rowCount) * _stride, _stride);

    private bool PairMatches(ReadOnlySpan<byte> frameRows, ReadOnlySpan<byte> canvasRows,
        int rowCount, int frameRow, int canvasRow, ref SearchCounters counters)
    {
        counters.RowPairChecks++;
        int leftClass = _rowClasses[frameRow];
        int rightClass = _rowClasses[rowCount + canvasRow];
        if (leftClass == rightClass)
        {
            return true;
        }

        if (leftClass > rightClass)
        {
            (leftClass, rightClass) = (rightClass, leftClass);
        }

        bool dense = counters.DistinctRowClasses <= DenseMemoMaxClasses;
        int denseIndex = dense ? leftClass * counters.DistinctRowClasses + rightClass : 0;
        long key = ((long)leftClass << 32) | (uint)rightClass;
        if (dense)
        {
            byte memo = _denseMemo[denseIndex];
            if (memo != 0)
            {
                return memo == 1;
            }
        }
        else if (_sparseMemo.TryGetValue(key, out bool memo))
        {
            return memo;
        }

        if (counters.PixelRowComparisons == counters.WorkLimit)
        {
            counters.StoppedAtWorkLimit = true;
            return false;
        }

        counters.PixelRowComparisons++;
        bool matches = RowsMatch(
            SearchRow(frameRows, canvasRows, rowCount, _classRepresentatives[leftClass]),
            SearchRow(frameRows, canvasRows, rowCount, _classRepresentatives[rightClass]),
            _maxMismatchBytes);
        if (dense)
        {
            _denseMemo[denseIndex] = matches ? (byte)1 : (byte)2;
        }
        else
        {
            _sparseMemo[key] = matches;
        }

        return matches;
    }

    private bool VerifyOverlap(ReadOnlySpan<byte> frameRows, ReadOnlySpan<byte> canvasRows,
        int start, int overlap, ref SearchCounters counters)
    {
        for (int row = 0; row < overlap; row++)
        {
            counters.VerificationRowComparisons++;
            if (!RowsMatch(frameRows.Slice(row * _stride, _stride),
                canvasRows.Slice((start + row) * _stride, _stride), _maxMismatchBytes))
            {
                return false;
            }
        }

        return true;
    }

    private int FinishSearch(int overlap, SearchCounters counters)
    {
        LastOverlapSearch = new ScrollOverlapSearchStatistics(
            counters.CandidatesConsidered, counters.RowPairChecks, counters.PixelRowComparisons,
            counters.VerificationRowComparisons, counters.HeaderRowComparisons,
            counters.UnchangedFrameRowComparisons,
            counters.DistinctRowClasses, counters.WorkLimit, counters.StoppedAtWorkLimit);
        return overlap;
    }

    private struct SearchCounters
    {
        public int CandidatesConsidered;
        public long RowPairChecks;
        public int PixelRowComparisons;
        public int VerificationRowComparisons;
        public int HeaderRowComparisons;
        public int UnchangedFrameRowComparisons;
        public int DistinctRowClasses;
        public int WorkLimit;
        public bool StoppedAtWorkLimit;
    }

    /// <summary>
    /// Compares equal-length rows with the original differing-byte tolerance. Equal prefixes
    /// are skipped; remaining bytes use hardware vectors when available and a scalar tail.
    /// </summary>
    internal static bool RowsMatch(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right, int maxMismatchBytes)
    {
        if (left.Length != right.Length)
        {
            return false;
        }

        int offset = left.CommonPrefixLength(right);
        if (offset == left.Length)
        {
            return true;
        }

        // A negative limit can result from the existing NaN option conversion. As in the
        // original loop, identical rows match, but their first differing byte rejects them.
        if (maxMismatchBytes <= 0)
        {
            return false;
        }

        int mismatch = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; offset <= left.Length - Vector256<byte>.Count; offset += Vector256<byte>.Count)
            {
                Vector256<byte> equal = Vector256.Equals(
                    MemoryMarshal.Read<Vector256<byte>>(left[offset..]),
                    MemoryMarshal.Read<Vector256<byte>>(right[offset..]));
                mismatch += Vector256<byte>.Count - BitOperations.PopCount(equal.ExtractMostSignificantBits());
                if (mismatch > maxMismatchBytes)
                {
                    return false;
                }
            }
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            for (; offset <= left.Length - Vector128<byte>.Count; offset += Vector128<byte>.Count)
            {
                Vector128<byte> equal = Vector128.Equals(
                    MemoryMarshal.Read<Vector128<byte>>(left[offset..]),
                    MemoryMarshal.Read<Vector128<byte>>(right[offset..]));
                mismatch += Vector128<byte>.Count - BitOperations.PopCount(equal.ExtractMostSignificantBits());
                if (mismatch > maxMismatchBytes)
                {
                    return false;
                }
            }
        }

        for (; offset < left.Length; offset++)
        {
            if (left[offset] != right[offset] && ++mismatch > maxMismatchBytes)
            {
                return false;
            }
        }

        return true;
    }

    private static ulong HashRow(ReadOnlySpan<byte> row)
    {
        const ulong prime1 = 11400714785074694791UL;
        const ulong prime2 = 14029467366897019727UL;
        const ulong prime3 = 1609587929392839161UL;
        const ulong prime4 = 9650029242287828579UL;
        const ulong prime5 = 2870177450012600261UL;

        static ulong Round(ulong lane, ulong value) =>
            unchecked(BitOperations.RotateLeft(lane + value * prime2, 31) * prime1);

        unchecked
        {
            int offset = 0;
            ulong hash;
            if (row.Length >= 32)
            {
                ulong lane1 = prime1 + prime2;
                ulong lane2 = prime2;
                ulong lane3 = 0;
                ulong lane4 = 0UL - prime1;
                for (; offset <= row.Length - 32; offset += 32)
                {
                    lane1 = Round(lane1, BinaryPrimitives.ReadUInt64LittleEndian(row[offset..]));
                    lane2 = Round(lane2, BinaryPrimitives.ReadUInt64LittleEndian(row[(offset + 8)..]));
                    lane3 = Round(lane3, BinaryPrimitives.ReadUInt64LittleEndian(row[(offset + 16)..]));
                    lane4 = Round(lane4, BinaryPrimitives.ReadUInt64LittleEndian(row[(offset + 24)..]));
                }

                hash = BitOperations.RotateLeft(lane1, 1) + BitOperations.RotateLeft(lane2, 7)
                    + BitOperations.RotateLeft(lane3, 12) + BitOperations.RotateLeft(lane4, 18);
                hash = (hash ^ Round(0, lane1)) * prime1 + prime4;
                hash = (hash ^ Round(0, lane2)) * prime1 + prime4;
                hash = (hash ^ Round(0, lane3)) * prime1 + prime4;
                hash = (hash ^ Round(0, lane4)) * prime1 + prime4;
            }
            else
            {
                hash = prime5;
            }

            hash += (ulong)row.Length;
            for (; offset <= row.Length - 8; offset += 8)
            {
                hash ^= Round(0, BinaryPrimitives.ReadUInt64LittleEndian(row[offset..]));
                hash = BitOperations.RotateLeft(hash, 27) * prime1 + prime4;
            }

            for (; offset < row.Length; offset++)
            {
                hash ^= row[offset] * prime5;
                hash = BitOperations.RotateLeft(hash, 11) * prime1;
            }

            hash ^= hash >> 33;
            hash *= prime2;
            hash ^= hash >> 29;
            hash *= prime3;
            return hash ^ (hash >> 32);
        }
    }
}
