using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Threading.Tasks;

namespace MyCapture.App.Recording;

/// <summary>
/// Chooses the pixels the next image of a screen recording repaints, for candidates whose
/// colours come from <see cref="GifScreenQuantizer"/>.
/// </summary>
/// <remarks>
/// <para>
/// A recording is compressed video: where nothing happens on the screen, its pixels still drift
/// from frame to frame. In MyCapture's own recordings 99% of them stay within 4 levels in flat
/// areas, but within 10 to 30 beside text and in texture. The error of the platform codec
/// drowned that. A candidate that is close to the source does not: it follows the drift, and
/// repainting whatever it improves would make still areas shimmer and the file grow with time.
/// So a pixel is repainted because it changed, not because it could be closer.
/// </para>
/// <para>
/// A pixel has changed when the source has moved, from the value the pixel was last judged by,
/// further than the noise of the place, and the colour on screen is off by more than that noise
/// too. How noisy a place is follows from how far the pixel, or everything around it, bends away
/// from its neighbours. Three things single pixels cannot tell are read from their neighbours.
/// A hover or a shadow changes a flat area by less than the noise beside text, but all of it the
/// same way. One pixel that changed a little by itself is most likely noise. And the doubtful
/// pixels around a changed flat one are repainted with it, or an outline of the old picture
/// would stay behind.
/// </para>
/// <para>
/// A pixel can also be wrong without having moved, when an earlier image had no colour for it.
/// It is repainted once a candidate has the exact colour. Until then it may stay, as may a lone
/// pixel, up to <see cref="GifBoundedCanvas.MaximumExtraDeviation"/> levels further off than the
/// candidate's. In a video every pixel changes from frame to frame, and the candidate's colours
/// are only near as well: there even a changed pixel may stay, up to as many levels further off
/// in texture and up to <see cref="CalmExcess"/> outside it, but not in a flat area whose exact
/// colour the candidate has, nor in one that moved as a whole to a colour the candidate matches.
/// Where the picture has so many strong colours that the candidate's own are far off, following
/// every change gains little and costs much: there somewhat more may stay outside texture too.
/// </para>
/// <para>
/// So where a pixel is kept, the candidate's colour was closer by no more than the noise of the
/// place, which is 2 levels in a flat area and at most <see cref="LargestNoise"/> anywhere, or by
/// those levels. The work runs on a few thread-pool threads over fixed rows and is exact integer
/// arithmetic, so the output does not depend on the number of threads.
/// </para>
/// </remarks>
internal sealed unsafe class GifScreenRepaint
{
    /// <summary>Levels a kept colour may be further off anywhere: too few to see.</summary>
    private const int UnseenLevels = 2;

    // The noise of a place: 2 levels, and half of the pixel's own bend, then or now, whichever is
    // less, or three times the mean bend of the calmest 4x4 block at the pixel.
    private const int FlatNoise = 2;
    private const int BlockNoise = 3;
    internal const int LargestNoise = 24;

    /// <summary>Largest bend of a flat area, and of a smooth one.</summary>
    private const int FlatBend = 1;
    private const int SmoothBend = 4;

    /// <summary>Levels nine neighbours must have moved by in all, the same way: more than three each.</summary>
    private const int CommonMove = 27;

    /// <summary>A change this little beyond the noise needs a changed neighbour.</summary>
    private const int SlightExcess = 8;

    /// <summary>
    /// Levels a changed pixel of a photo or a video may stay further off outside texture: two
    /// thirds of what the candidate's own colours are off on average, but at least and at most these.
    /// </summary>
    private const int CalmExcess = 8;
    private const int LargestCalmExcess = 12;

    /// <summary>That average is taken over one in so many rows.</summary>
    private const int ErrorRows = 8;

    // The state of a pixel by itself.
    private const int Changed = 1;
    private const int Doubtful = 2;
    private const int Slight = 4;
    private const int FlatChange = 8;
    private const int Judged = 16; // the source becomes the value to judge by
    private const int Far = 32;    // too far off to stay, changed or not
    private const int Hidden = 64; // stays though it changed

    private const int Lanes = 8;        // pixels in a vector of colours
    private const int StateLanes = 32;  // and in one of states
    private const int StateMargin = 2;  // rows of zero states above and below
    private const int BlockSize = 4;

    // Compiled fully on first use, as in GifScreenQuantizer.
    private const MethodImplOptions PerPixel = MethodImplOptions.AggressiveOptimization;

    private readonly int _width;
    private readonly int _height;
    private readonly int _stateStride;
    private readonly int _blockStride;
    private readonly uint[] _judged;
    private readonly byte[] _states;
    private readonly byte[] _settled; // the bends of the source, until the states are settled
    private readonly byte[] _blocks;
    private readonly bool[] _kept;
    private readonly Band[] _bands;
    private int _calmExcess;

    internal GifScreenRepaint(int width, int height)
    {
        _width = width;
        _height = height;
        _stateStride = ((width + StateLanes - 1) & ~(StateLanes - 1)) + (2 * StateLanes);
        _blockStride = ((width + BlockSize - 1) / BlockSize) + 2;
        _judged = new uint[checked(width * height)];
        _states = new byte[checked(_stateStride * (height + (2 * StateMargin)))];
        _settled = new byte[_states.Length];
        _blocks = new byte[_blockStride * (((height + BlockSize - 1) / BlockSize) + 2)];
        _blocks.AsSpan().Fill(byte.MaxValue);
        _kept = new bool[_judged.Length];
        int bands = Math.Clamp(height / 32, 1, 8);
        _bands = new Band[bands];
        for (int band = 0; band < bands; band++)
        {
            // Whole blocks of rows, so that no two bands share one.
            int first = (band * height / bands) & ~(BlockSize - 1);
            int end = band + 1 == bands ? height : ((band + 1) * height / bands) & ~(BlockSize - 1);
            _bands[band] = new Band(this, first, end);
        }
    }

    /// <summary>The pixels <see cref="Choose"/> kept last.</summary>
    internal bool[] Kept => _kept;

    /// <summary>Judges every pixel by this source from now on: the whole canvas has been drawn from it.</summary>
    internal void Reset(byte[] source, int stride)
    {
        for (int row = 0; row < _height; row++)
        {
            Buffer.BlockCopy(source, row * stride, _judged, row * _width * 4, _width * 4);
        }
    }

    /// <summary>
    /// Chooses the pixels to repaint with the colours of <paramref name="candidate"/>, made from
    /// <paramref name="source"/> (32-bit BGRA rows), and returns the rectangle around them, empty
    /// when there are none. <see cref="Kept"/> tells the others.
    /// </summary>
    internal GifPixelRect Choose(uint[] shown, GifIndexedImage candidate, byte[] source, int stride)
    {
        var frame = new Frame(shown, candidate, source, stride);
        _ = Parallel.ForEach(_bands, band => band.MeasureBends(frame));
        long error = 0, measured = (long)((_height + ErrorRows - 1) / ErrorRows) * _width;
        foreach (Band band in _bands)
        {
            error += band.Error;
        }

        _calmExcess = (int)Math.Clamp(error * 2 / (measured * 3), CalmExcess, LargestCalmExcess);
        _ = Parallel.ForEach(_bands, band => band.Judge(frame));
        _ = Parallel.ForEach(_bands, band => band.DropLonePixels());
        _ = Parallel.ForEach(_bands, band => band.Settle(frame));
        int left = _width, top = _height, right = -1, bottom = -1;
        foreach (Band band in _bands)
        {
            if (band.Right >= 0)
            {
                left = Math.Min(left, band.Left);
                right = Math.Max(right, band.Right);
                top = Math.Min(top, band.Top);
                bottom = Math.Max(bottom, band.Bottom);
            }
        }

        return right < 0 ? default : new GifPixelRect(left, top, right - left + 1, bottom - top + 1);
    }

    private int StateAt(int y) => ((y + StateMargin) * _stateStride) + StateLanes;

    private int BlockAt(int row) => ((row + 1) * _blockStride) + 1;

    private readonly record struct Frame(uint[] Shown, GifIndexedImage Candidate, byte[] Source, int Stride);

    /// <summary>One fixed band of rows, its row buffers and the rectangle it repaints.</summary>
    private sealed class Band
    {
        private const int SourceRows = 0; // three rows each, row y in number y % 3
        private const int JudgedRows = 3;
        private const int ShownRow = 6;
        private const int FreshRow = 7;

        private readonly GifScreenRepaint _canvas;
        private readonly int _firstRow;
        private readonly int _endRow;
        private readonly int _padded;
        private readonly uint[] _rows;
        private readonly short[] _moves;
        private readonly int[] _around;

        internal Band(GifScreenRepaint canvas, int firstRow, int endRow)
        {
            _canvas = canvas;
            _firstRow = firstRow;
            _endRow = endRow;

            // Whole vectors run past the last pixel, and a row needs a pixel on either side.
            _padded = ((canvas._width + Lanes - 1) & ~(Lanes - 1)) + (3 * Lanes);
            _rows = new uint[8 * _padded];
            _moves = new short[3 * 4 * _padded];
            _around = new int[_padded];
        }

        internal int Left { get; private set; }

        internal int Top { get; private set; }

        internal int Right { get; private set; }

        internal int Bottom { get; private set; }

        /// <summary>Levels the colours of a photo or a video are off in all along every eighth row.</summary>
        internal long Error { get; private set; }

        /// <summary>
        /// Notes how far every pixel bends away from its neighbours, the mean of every 4x4 block,
        /// and how far off the candidate's colours are.
        /// </summary>
        [MethodImpl(PerPixel)]
        internal void MeasureBends(Frame frame)
        {
            int width = _canvas._width, last = _canvas._height - 1;
            Error = 0;
            fixed (uint* rows = _rows)
            fixed (int* sums = _around)
            fixed (byte* source = frame.Source)
            fixed (byte* bends = _canvas._settled)
            fixed (byte* blocks = _canvas._blocks)
            {
                CopyRow(source, frame.Stride, Math.Max(_firstRow - 1, 0), rows);
                CopyRow(source, frame.Stride, _firstRow, rows);
                new Span<int>(sums, _padded).Clear();
                for (int y = _firstRow; y < _endRow; y++)
                {
                    CopyRow(source, frame.Stride, Math.Min(y + 1, last), rows);
                    uint* above = Row(rows, SourceRows, Math.Max(y - 1, 0));
                    uint* here = Row(rows, SourceRows, y);
                    uint* below = Row(rows, SourceRows, Math.Min(y + 1, last));
                    byte* target = bends + _canvas.StateAt(y);
                    for (int x = 0; x < width; x += Lanes)
                    {
                        Vector256<int> bend = GifScreenQuantizer.Bends(here + x, above + x, below + x);
                        Store(bend, target + x);
                        if (x + Lanes > width)
                        {
                            bend &= Vector256.LessThan(Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7), Vector256.Create(width - x));
                        }

                        (Vector256.Load(sums + x) + bend).Store(sums + x);
                    }

                    if (y % ErrorRows == 0 && frame.Candidate.ManyColours)
                    {
                        Error += MeasureError(here, frame.Candidate, y);
                    }

                    if (y == last || y % BlockSize == BlockSize - 1)
                    {
                        int high = (y % BlockSize) + 1;
                        byte* block = blocks + _canvas.BlockAt(y / BlockSize);
                        for (int x = 0; x < width; x += BlockSize)
                        {
                            int* sum = sums + x;
                            *block++ = (byte)((sum[0] + sum[1] + sum[2] + sum[3]) / (high * Math.Min(BlockSize, width - x)));
                        }

                        new Span<int>(sums, _padded).Clear();
                    }
                }
            }
        }

        /// <summary>Gives every pixel the state it has by itself.</summary>
        [MethodImpl(PerPixel)]
        internal void Judge(Frame frame)
        {
            int width = _canvas._width, last = _canvas._height - 1;
            Vector256<int> one = Vector256.Create(1);
            Vector256<int> photo = Vector256.Create(frame.Candidate.ManyColours ? Hidden : 0);

            // The sign bit tells the colours that can be exact.
            uint[] colours = frame.Candidate.Palette;
            uint* palette = stackalloc uint[colours.Length];
            for (int entry = 0; entry < colours.Length; entry++)
            {
                palette[entry] = (colours[entry] & 0xFFFFFF) | (entry < frame.Candidate.FlatColours ? 1u << 31 : 0);
            }

            fixed (uint* rows = _rows)
            fixed (short* moves = _moves)
            fixed (int* around = _around)
            fixed (byte* source = frame.Source)
            fixed (uint* judged = _canvas._judged)
            fixed (uint* shown = frame.Shown)
            fixed (byte* indices = frame.Candidate.Indices)
            fixed (byte* states = _canvas._states)
            fixed (byte* bends = _canvas._settled)
            fixed (byte* blocks = _canvas._blocks)
            {
                uint* kept = Row(rows, ShownRow, 0), fresh = Row(rows, FreshRow, 0);
                MeasureMoves(source, frame.Stride, judged, Math.Max(_firstRow - 1, 0), rows, moves);
                MeasureMoves(source, frame.Stride, judged, _firstRow, rows, moves);
                for (int y = _firstRow; y < _endRow; y++)
                {
                    if (y < last)
                    {
                        MeasureMoves(source, frame.Stride, judged, y + 1, rows, moves);
                    }

                    if (y % BlockSize == 0)
                    {
                        SpreadBlocks(blocks + _canvas.BlockAt(y / BlockSize), around, width);
                    }

                    new ReadOnlySpan<uint>(shown + ((long)y * width), width).CopyTo(new Span<uint>(kept, width));
                    byte* index = indices + ((long)y * width);
                    for (int x = 0; x < width; x++)
                    {
                        fresh[x] = palette[index[x]];
                    }

                    uint* now = Row(rows, SourceRows, y), before = Row(rows, JudgedRows, y);
                    uint* beforeAbove = Row(rows, JudgedRows, Math.Max(y - 1, 0));
                    uint* beforeBelow = Row(rows, JudgedRows, Math.Min(y + 1, last));
                    short* movesAbove = Moves(moves, Math.Max(y - 1, 0));
                    short* movesHere = Moves(moves, y);
                    short* movesBelow = Moves(moves, Math.Min(y + 1, last));
                    byte* bend = bends + _canvas.StateAt(y);
                    byte* state = states + _canvas.StateAt(y);
                    for (int x = 0; x < width; x += Lanes)
                    {
                        Vector256<byte> colour = Vector256.Load(now + x).AsByte();
                        Vector256<byte> keptOff = GifScreenQuantizer.Difference(Vector256.Load(kept + x).AsByte(), colour);
                        Vector256<byte> freshOff = GifScreenQuantizer.Difference(Vector256.Load(fresh + x).AsByte(), colour);
                        Vector256<int> freshLevels = GifScreenQuantizer.LargestChannel(freshOff);
                        Vector256<int> extra = GifScreenQuantizer.LargestChannel(keptOff) - freshLevels;
                        Vector256<int> moved = GifScreenQuantizer.LargestChannel(
                            GifScreenQuantizer.Difference(Vector256.Load(before + x).AsByte(), colour));
                        Vector256<int> bendNow = Load(bend + x), bendAround = Vector256.Load(around + x);
                        Vector256<int> bendBefore = GifScreenQuantizer.Bends(before + x, beforeAbove + x, beforeBelow + x);
                        Vector256<int> noise = Vector256.Min(
                            Vector256.Create(LargestNoise),
                            Vector256.Create(FlatNoise) + Vector256.Max(Vector256.Min(bendNow, bendBefore) >> 1, bendAround * BlockNoise));

                        Vector256<int> flat = Vector256.LessThanOrEqual(bendNow, Vector256.Create(FlatBend));
                        Vector256<int> common = MovedTogether(movesAbove + (4 * x), movesHere + (4 * x), movesBelow + (4 * x));
                        Vector256<int> together = common & flat & Vector256.GreaterThan(moved, one);
                        Vector256<int> left = Vector256.GreaterThan(moved, noise);
                        Vector256<int> wrong = Vector256.GreaterThan(extra, noise);
                        Vector256<int> near = Vector256.LessThanOrEqual(freshLevels, one);
                        Vector256<int> exact = near & (Vector256.Load((int*)(fresh + x)) >> 31);

                        // A mask is -1 where it holds: an area that moved together must be a level closer.
                        Vector256<int> close = Vector256.LessThanOrEqual(SquaredLength(keptOff), SquaredLength(freshOff))
                            | Vector256.LessThanOrEqual(extra, Vector256.Create(UnseenLevels) + together);
                        Vector256<int> changed = together | (wrong & (left | exact));
                        Vector256<int> slight = left & Vector256.LessThanOrEqual(extra, noise + Vector256.Create(SlightExcess));
                        Vector256<int> far = Vector256.GreaterThan(extra, Vector256.Create(GifBoundedCanvas.MaximumExtraDeviation));
                        Vector256<int> calm = Vector256.LessThanOrEqual(extra, Vector256.Create(_canvas._calmExcess));

                        // Texture hides more, unless a smooth part of it has moved as a whole.
                        Vector256<int> hidden = Vector256.ConditionalSelect(
                            Vector256.GreaterThan(bendAround, one),
                            calm | ~(far | (common & Vector256.LessThanOrEqual(bendNow, Vector256.Create(SmoothBend)))),
                            Vector256.AndNot(calm, exact | (near & together)));
                        Vector256<int> off = Vector256.ConditionalSelect(
                                changed,
                                Vector256.Create(Changed) | (flat & Vector256.Create(FlatChange)) | (slight & Vector256.Create(Slight)),
                                (exact | Vector256.GreaterThan(moved, Vector256.Create(UnseenLevels))) & Vector256.Create(Doubtful))
                            | (wrong & far & Vector256.Create(Far))
                            | (hidden & photo);
                        Store(Vector256.ConditionalSelect(close, (left | together) & Vector256.Create(Judged), off), state + x);
                    }
                }
            }
        }

        /// <summary>A slightly changed pixel without a changed neighbour is only doubtful.</summary>
        [MethodImpl(PerPixel)]
        internal void DropLonePixels()
        {
            int stride = _canvas._stateStride;
            Vector256<byte> slightChange = Vector256.Create((byte)(Changed | Slight));
            Vector256<byte> changed = Vector256.Create((byte)Changed);
            fixed (byte* states = _canvas._states)
            fixed (byte* settled = _canvas._settled)
            {
                for (int y = _firstRow; y < _endRow; y++)
                {
                    byte* row = states + _canvas.StateAt(y), target = settled + _canvas.StateAt(y);
                    for (int x = 0; x < _canvas._width; x += StateLanes)
                    {
                        byte* at = row + x;
                        Vector256<byte> state = Vector256.Load(at);
                        Vector256<byte> lone = Vector256.Equals(state & slightChange, slightChange);
                        if (lone != Vector256<byte>.Zero)
                        {
                            byte* above = at - stride, below = at + stride;
                            Vector256<byte> beside = Vector256.Load(at - 1) | Vector256.Load(at + 1)
                                | Vector256.Load(above - 1) | Vector256.Load(above) | Vector256.Load(above + 1)
                                | Vector256.Load(below - 1) | Vector256.Load(below) | Vector256.Load(below + 1);
                            lone &= Vector256.Equals(beside & changed, Vector256<byte>.Zero);
                            state = Vector256.ConditionalSelect(
                                lone,
                                Vector256.AndNot(state, Vector256.Create((byte)(Changed | FlatChange))) | Vector256.Create((byte)Doubtful),
                                state);
                        }

                        state.Store(target + x);
                    }
                }
            }
        }

        /// <summary>
        /// Takes the doubtful pixels within two of a changed flat one along, marks the pixels kept,
        /// and judges the others and those that settled by this source from now on.
        /// </summary>
        [MethodImpl(PerPixel)]
        internal void Settle(Frame frame)
        {
            int width = _canvas._width, stride = _canvas._stateStride;
            int left = width, top = int.MaxValue, right = -1, bottom = -1;
            fixed (byte* states = _canvas._settled)
            fixed (bool* kept = _canvas._kept)
            fixed (uint* judged = _canvas._judged)
            fixed (byte* source = frame.Source)
            {
                for (int y = _firstRow; y < _endRow; y++)
                {
                    byte* row = states + _canvas.StateAt(y);
                    bool* keep = kept + ((long)y * width);
                    uint* judge = judged + ((long)y * width);
                    uint* now = (uint*)(source + ((long)y * frame.Stride));
                    new Span<bool>(keep, width).Fill(true);
                    for (int x = 0; x < width; x += StateLanes)
                    {
                        byte* at = row + x;
                        Vector256<byte> state = Vector256.Load(at);
                        if (state == Vector256<byte>.Zero)
                        {
                            continue;
                        }

                        Vector256<byte> changed = Has(state, Changed), doubtful = Has(state, Doubtful);
                        if (doubtful != Vector256<byte>.Zero)
                        {
                            Vector256<byte> near = Vector256<byte>.Zero;
                            for (byte* line = at - (2 * stride); line <= at + (2 * stride); line += stride)
                            {
                                near |= Vector256.Load(line - 2) | Vector256.Load(line - 1) | Vector256.Load(line)
                                    | Vector256.Load(line + 1) | Vector256.Load(line + 2);
                            }

                            changed |= doubtful & Has(near, FlatChange);
                        }

                        // Past the end of the row no pixel is repainted, but one may have settled.
                        uint repaint = (Vector256.AndNot(changed, Has(state, Hidden)) | Has(state, Far)).ExtractMostSignificantBits();
                        uint settled = (repaint | Has(state, Judged).ExtractMostSignificantBits())
                            & (uint.MaxValue >> Math.Max(x + StateLanes - width, 0));
                        for (; settled != 0; settled &= settled - 1)
                        {
                            int lane = BitOperations.TrailingZeroCount(settled);
                            judge[x + lane] = now[x + lane];
                            keep[x + lane] = (repaint & (1u << lane)) == 0;
                        }

                        if (repaint != 0)
                        {
                            left = Math.Min(left, x + BitOperations.TrailingZeroCount(repaint));
                            right = Math.Max(right, x + BitOperations.Log2(repaint));
                            top = Math.Min(top, y);
                            bottom = y;
                        }
                    }
                }
            }

            (Left, Top, Right, Bottom) = (left, top, right, bottom);

            static Vector256<byte> Has(Vector256<byte> states, int bit) =>
                ~Vector256.Equals(states & Vector256.Create((byte)bit), Vector256<byte>.Zero);
        }

        /// <summary>Levels the candidate's colours are off in all along a row of the source.</summary>
        [MethodImpl(PerPixel)]
        private long MeasureError(uint* row, GifIndexedImage candidate, int y)
        {
            int width = _canvas._width;
            uint[] palette = candidate.Palette;
            ReadOnlySpan<byte> indices = candidate.Indices.AsSpan(y * width, width);
            long error = 0;
            for (int x = 0; x < indices.Length; x++)
            {
                error += GifScreenQuantizer.ChannelDistance(row[x], palette[indices[x]]);
            }

            return error;
        }

        private uint* Row(uint* rows, int group, int y) => rows + (((group + (y % 3)) * _padded) + Lanes);

        private short* Moves(short* moves, int y) => moves + (4 * (((y % 3) * _padded) + Lanes));

        /// <summary>Copies a row of the source with its outermost pixels repeated.</summary>
        private void CopyRow(byte* source, int stride, int y, uint* rows) =>
            CopyRow((uint*)(source + ((long)y * stride)), Row(rows, SourceRows, y));

        private void CopyRow(uint* from, uint* to)
        {
            int width = _canvas._width;
            new ReadOnlySpan<uint>(from, width).CopyTo(new Span<uint>(to, width));
            to[-1] = from[0];
            to[width] = from[width - 1];
        }

        /// <summary>Reads a row of the source and of the values it is judged by, and the difference of every channel.</summary>
        [MethodImpl(PerPixel)]
        private void MeasureMoves(byte* source, int stride, uint* judged, int y, uint* rows, short* moves)
        {
            int width = _canvas._width;
            uint* now = Row(rows, SourceRows, y), before = Row(rows, JudgedRows, y);
            CopyRow((uint*)(source + ((long)y * stride)), now);
            CopyRow(judged + ((long)y * width), before);
            short* move = Moves(moves, y);
            Vector256<uint> colours = Vector256.Create(0xFFFFFFu);
            for (int x = -Lanes; x <= width; x += Lanes)
            {
                Vector256<byte> to = (Vector256.Load(now + x) & colours).AsByte(), from = (Vector256.Load(before + x) & colours).AsByte();
                (Vector256.WidenLower(to) - Vector256.WidenLower(from)).AsInt16().Store(move + (4 * x));
                (Vector256.WidenUpper(to) - Vector256.WidenUpper(from)).AsInt16().Store(move + (4 * x) + 16);
            }
        }

        /// <summary>For every pixel, the mean bend of its 4x4 block or of one beside, above or below it, whichever is least.</summary>
        private void SpreadBlocks(byte* blocks, int* around, int width)
        {
            int stride = _canvas._blockStride;
            for (int x = 0; x < width; x += BlockSize, blocks++)
            {
                int least = Math.Min(
                    blocks[0],
                    Math.Min(Math.Min(blocks[-1], blocks[1]), Math.Min(blocks[-stride], blocks[stride])));
                Vector128.Create(least).Store(around + x);
            }
        }

        /// <summary>Whether the nine pixels around each of eight have moved the same way in some channel.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<int> MovedTogether(short* above, short* here, short* below)
        {
            return Vector256.Narrow(Four(0), Four(16)).AsInt32();

            Vector256<long> Four(int at)
            {
                Vector256<short> sum = Three(above + at) + Three(here + at) + Three(below + at);
                return ~Vector256.Equals(
                    Vector256.GreaterThan(Vector256.Abs(sum), Vector256.Create((short)CommonMove)).AsInt64(),
                    Vector256<long>.Zero);
            }

            static Vector256<short> Three(short* moves) =>
                Vector256.Load(moves - 4) + Vector256.Load(moves) + Vector256.Load(moves + 4);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<int> SquaredLength(Vector256<byte> difference)
        {
            Vector256<ushort> pairs = difference.AsUInt16();
            Vector256<ushort> blueRed = pairs & Vector256.Create((ushort)0xFF), green = pairs >> 8;
            Vector256<uint> squares = (blueRed * blueRed).AsUInt32(), low = Vector256.Create(0xFFFFu);
            return ((squares & low) + (squares >> 16) + ((green * green).AsUInt32() & low)).AsInt32();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<int> Load(byte* values)
        {
            Vector128<ushort> wide = Vector128.WidenLower(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(values)).AsByte());
            return Vector256.Create(Vector128.WidenLower(wide), Vector128.WidenUpper(wide)).AsInt32();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Store(Vector256<int> values, byte* target)
        {
            Vector128<ushort> narrow = Vector128.Narrow(values.GetLower().AsUInt32(), values.GetUpper().AsUInt32());
            Unsafe.WriteUnaligned(target, Vector128.Narrow(narrow, narrow).AsUInt64().ToScalar());
        }
    }
}
