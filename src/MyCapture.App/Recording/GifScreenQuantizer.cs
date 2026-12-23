using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace MyCapture.App.Recording;

/// <summary>
/// An opaque image in GIF colours: at most 255 BGRA palette entries and one index per pixel.
/// <paramref name="ManyColours"/> tells a photo or a video, whose colours can only be
/// approximated, from a screen of few colours. Of its palette the first
/// <paramref name="FlatColours"/> entries are the exact colours of flat areas; the others are
/// averages that equal a pixel only by chance. On a screen of few colours all of them count as
/// exact.
/// </summary>
internal sealed record GifIndexedImage(uint[] Palette, byte[] Indices, bool ManyColours, int FlatColours);

/// <summary>
/// Chooses the GIF colours of one opaque 32-bit frame of a screen recording.
/// </summary>
/// <remarks>
/// <para>
/// A screen is mostly areas of exactly one colour. The platform codec fits its palette to the
/// average of everything on screen and spreads the difference over the neighbouring pixels, so
/// a plain window background became a field of dots that LZW could not compress. Here the
/// colours that fill areas enter the palette unchanged, and pixels of a palette colour neither
/// give nor take any error.
/// </para>
/// <para>
/// The entries left over are fitted to the other colours: the box whose split removes most
/// squared error is split until the palette is full or no split would show (Wu's criterion),
/// followed by one k-means step. An error counts most in smooth areas, where the eye finds it,
/// and least at edges and in texture. Some entries go to colours that never win a split: on a
/// screen of few colours small things in a colour of their own, such as a blue label on a grey
/// page, and in a photo the shades no mix of the palette comes to. A small dark green lawn among
/// greys would otherwise turn grey.
/// </para>
/// <para>
/// Colours are mixed only where that hides something. On a screen of few colours a smooth area
/// without a palette colour of its own, a gradient, would show bands: it takes four palette
/// colours in a fixed 2x2 pattern (Knoll's pattern dithering), or eight in a 4x4 pattern where
/// four do not average out to the colour, so equal pixels stay equal from frame to frame. Text
/// and edges get the nearest colour alone. The palette is too sparse for that in a photo or a
/// video, where any fixed pattern shows as a grid: there every pixel passes seven eighths of
/// what its palette colour misses on to its neighbours (error diffusion), except the pixels of
/// a palette colour, and those a level or two off the colour of a flat area, so the page around
/// a photo stays plain.
/// </para>
/// <para>
/// Every decision is an exact integer function of the pixels or a fixed sequence of double
/// operations on exact sums, so equal pixels give equal output on every thread and machine.
/// One entry of the 256 a GIF image can hold always stays free for the transparent index
/// <see cref="GifBoundedCanvas"/> needs.
/// </para>
/// </remarks>
internal static unsafe class GifScreenQuantizer
{
    internal const int MaximumPalette = 255;

    /// <summary>
    /// Distinct colours handled one by one. A photo has more: its palette is fitted to the
    /// averages of small colour cells.
    /// </summary>
    internal const int MaximumColours = 1 << 14;

    /// <summary>
    /// Palette an image with more colours than that starts from. Entries past this number add
    /// little to a photo unless it lacks their tint, and make the file larger: more colours in
    /// turn mean shorter LZW matches.
    /// </summary>
    private const int ManyColoursPalette = 144;

    /// <summary>The largest image the 32-bit sums can hold; no video this app reads comes near it.</summary>
    private const int MaximumPixels = 1 << 26;

    // A colour is kept exactly when flat areas of it cover 1/128 of the image, or 1/4096 while
    // no similar colour covers a comparable area.
    private const int WideShare = 128;
    private const int AloneShare = 4096;
    private const int AloneRadius = 3;
    private const int MinimumFlatPixels = 16;
    private const int MinimumFittedColours = 64;
    private const int MaximumFixedCandidates = 512;

    /// <summary>A colour this <see cref="Nearest(Workspace, int, int, int)">near</see> to a fixed one asks for no entry of its own.</summary>
    private const int CoveredDistance = 36;

    // An area takes its nearest entry alone, without mixing, when the distance is this small and
    // the brightness, where a band shows first, is within a level and a half (in 256ths).
    private const int PlainDistance = 72;
    private const int PlainBrightness = 384;

    /// <summary>Weighted squared error per pixel a split has to remove; less would not show.</summary>
    private const int VisibleError = 70;

    // Colours further than about 20 levels from every entry, or 14 in tint alone (a brown that
    // turns green shows sooner than one that is too dark), in blocks of 32 levels that fill at
    // least 1/8192 of the image, share this many entries on a screen of few colours.
    private const int MissedDistance = 1200;
    private const int MissedTint = 200;
    private const int MissedShare = 8192;
    private const int MissedBlockBits = 3;
    private const int MaximumMissedColours = 64;

    // In a photo, colours that every mix of the palette misses by more than four levels, in
    // blocks of 16 levels that fill as much, get up to this many. One of them often serves the
    // blocks beside it too, so they are added in rounds.
    private const int UnreachedDistance = 16;
    private const int UnreachedBlockBits = 4;
    private const int UnreachedRounds = 3;
    private const int MaximumUnreachedColours = 64;
    private const int MaximumUnreachedBlocks = 768;

    // A smooth pixel differs from its neighbours by small steps and lies near their middle.
    private const int SmoothStep = 48;
    private const int SmoothBend = 4;

    /// <summary>
    /// What the colours of a mix so far miss together counts up to this many half levels per
    /// channel; more would bring in colours that do not belong there. A mix of four that still
    /// misses this much takes four more.
    /// </summary>
    private const int MaximumMissing = 40;

    /// <summary>
    /// A pixel no more levels than this from the colour of a flat area in any channel takes that
    /// colour as it is, also in a photo: what is between them is the noise a recording leaves, and
    /// would come out as dots. What a pixel misses of another colour is passed on however little
    /// it is, or a sky would get steps.
    /// </summary>
    private const int NearLevels = 2;

    /// <summary>Errors are passed on in eighths of a level, so that small ones are not lost.</summary>
    private const int LevelBits = 3;

    private const int Axes = 3; // brightness, red against blue, green against both
    private const int TableBits = 15;
    private const int CellBits = 6;
    private const int CellCount = 1 << (3 * CellBits);
    private const int MaximumFinePoints = 1 << 14;
    private const int BlockBits = 15; // 16-level blocks of colours, 5 bits per channel
    private const int ExactBits = 12;
    private const int Lanes = 8;
    private const int GroupInts = 4 * Lanes;
    private const int FarLevel = 600;

    // What the squared difference of a channel counts in a distance: about how much of it is seen.
    private const int BlueShare = 2;
    private const int GreenShare = 4;
    private const int RedShare = 3;

    // A mix holds eight palette entries, each plus one, darkest first; zero is a mix not made
    // yet. These are the shifts to the entries of the columns x & 3, a byte each, for the rows
    // y & 3: a 4x4 pattern of eight colours, a 2x2 pattern of four colours that come twice.
    private static ReadOnlySpan<uint> PatternShifts => [0x28082000, 0x18381030, 0x20002808, 0x10301838];

    // Compiled fully on first use: an export is over before the runtime would have promoted them.
    private const MethodImplOptions PerPixel = MethodImplOptions.AggressiveOptimization;

    [ThreadStatic]
    private static Workspace? t_workspace;
    private static int s_failures;

    private enum Scan
    {
        Complete,
        TooManyColours,
        NotOpaque,
    }

    /// <summary>Images that could not be quantised in this process; tests assert that none did.</summary>
    internal static int Failures => Volatile.Read(ref s_failures);

    /// <summary>
    /// <see cref="Quantize"/>, or null also when it fails (out of memory, say): the caller then
    /// has the platform encoder, which needs none of these buffers.
    /// </summary>
    internal static GifIndexedImage? TryQuantize(byte[] pixels, int stride, int width, int height)
    {
        try
        {
            return Quantize(pixels, stride, width, height);
        }
        catch (Exception ex) when (ex is not ArgumentException)
        {
            t_workspace = null;
            _ = Interlocked.Increment(ref s_failures);
            return null;
        }
    }

    /// <summary>
    /// Returns the image in at most <see cref="MaximumPalette"/> colours, unchanged when it has
    /// no more than that, or null when a pixel is not opaque or there are more than
    /// <see cref="MaximumPixels"/>. Usable from any thread.
    /// </summary>
    internal static GifIndexedImage? Quantize(byte[] pixels, int stride, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        if (stride < checked(width * 4) || pixels.Length < checked((stride * (height - 1)) + (width * 4)))
        {
            throw new ArgumentException("The pixel buffer is too small for the image and stride.", nameof(pixels));
        }

        long area = (long)width * height;
        if (area > MaximumPixels)
        {
            return null;
        }

        Workspace work = t_workspace ??= new Workspace();
        work.ReserveRow(width);
        fixed (byte* first = pixels)
        {
            var source = new Source(first, stride, width, height);
            Scan scan = CountColours(work, source);
            bool manyColours = scan == Scan.TooManyColours;
            if (scan == Scan.NotOpaque || (manyColours && !CountCells(work, source)))
            {
                return null;
            }

            work.StartPalette();
            if (manyColours)
            {
                FixWideColours(work, area, MaximumPalette - MaximumUnreachedColours);
                CollectCells(work);
                FitRemainingColours(work, area, Math.Max(ManyColoursPalette, work.FixedCount + MinimumFittedColours), 0);
                AddUnreachedColours(work, area);
            }
            else if (work.ColourCount > MaximumPalette)
            {
                FixWideColours(work, area, MaximumPalette);
                CollectColours(work);
                FitRemainingColours(work, area, MaximumPalette, MaximumMissedColours);
                SnapToFlatColours(work);
            }
            else
            {
                for (int slot = 0; slot < work.ColourCount; slot++)
                {
                    work.AddPaletteEntry(work.Colours[slot]);
                }
            }

            byte[] indices = GC.AllocateUninitializedArray<byte>((int)area);
            work.ForgetEntries();
            if (manyColours)
            {
                SpreadErrors(work, source, indices);
            }
            else
            {
                AssignColours(work);
                MapColours(work, source, indices);
            }

            uint[] palette = work.Palette.AsSpan(0, work.PaletteCount).ToArray();
            return new GifIndexedImage(palette, indices, manyColours, manyColours ? work.FixedCount : palette.Length);
        }
    }

    /// <summary>
    /// Counts every distinct colour: its pixels, their weights, and the pixels that continue it
    /// both from the left and from above, the measure of how much flat area it fills.
    /// </summary>
    [MethodImpl(PerPixel)]
    private static Scan CountColours(Workspace work, in Source source)
    {
        work.ClearColours();
        fixed (uint* keys = work.Keys)
        fixed (ushort* slots = work.KeySlots)
        fixed (int* counts = work.Counts)
        fixed (int* sums = work.Weights)
        fixed (int* flats = work.Flats)
        fixed (int* weights = work.RowWeights)
        {
            int width = source.Width;
            for (int y = 0; y < source.Height; y++)
            {
                ReadRows(work, source, y);
                MeasureWeights(work, width);
                uint* row = source.Row(y);
                uint* above = source.Row(Math.Max(0, y - 1));
                for (int x = 0; x < width;)
                {
                    uint colour = row[x];
                    if (colour >> 24 != 255)
                    {
                        return Scan.NotOpaque;
                    }

                    int end = x + 1, flat = 0, weight = weights[x];
                    if (end < width && row[end] == colour)
                    {
                        end = RunEnd(row, above, weights, colour, end, width, ref flat, ref weight);
                    }

                    uint at = Hash(colour, TableBits);
                    while (keys[at] != colour)
                    {
                        if (keys[at] == 0)
                        {
                            if (work.ColourCount == MaximumColours)
                            {
                                return Scan.TooManyColours;
                            }

                            work.AddColour(at, colour);
                            break;
                        }

                        at = (at + 1) & ((1u << TableBits) - 1);
                    }

                    int slot = slots[at];
                    counts[slot] += end - x;
                    sums[slot] += weight;
                    flats[slot] += y > 0 ? flat : 0;
                    x = end;
                }
            }
        }

        return Scan.Complete;
    }

    /// <summary>
    /// For an image with too many colours: the pixels, weights and colour sums of every cell of
    /// 4x4x4 colours, and the flat pixels of the colours that have any. False when a pixel is
    /// not opaque.
    /// </summary>
    [MethodImpl(PerPixel)]
    private static bool CountCells(Workspace work, in Source source)
    {
        work.ClearColours();
        work.ClearCells();
        uint all = uint.MaxValue;
        fixed (int* slots = work.CellSlots)
        fixed (int* weights = work.RowWeights)
        {
            int width = source.Width;
            for (int y = 0; y < source.Height; y++)
            {
                ReadRows(work, source, y);
                MeasureWeights(work, width);
                work.ReserveCells(width);
                uint* row = source.Row(y);
                uint* above = source.Row(Math.Max(0, y - 1));
                fixed (ulong* sums = work.CellSums)
                fixed (int* counts = work.CellPixels)
                {
                    for (int x = 0; x < width;)
                    {
                        uint colour = row[x];
                        int end = x + 1, weight = weights[x];
                        if (end < width && row[end] == colour)
                        {
                            int flat = 0;
                            end = RunEnd(row, above, weights, colour, end, width, ref flat, ref weight);
                            if (y > 0 && flat != 0)
                            {
                                work.AddFlatPixels(colour, flat);
                            }
                        }

                        all &= colour;
                        int cell = CellOf(colour), slot = slots[cell];
                        if (slot == 0)
                        {
                            slots[cell] = slot = ++work.UsedCells;
                            counts[slot] = 0;
                            sums[slot * 2] = sums[(slot * 2) + 1] = 0;
                        }

                        // The weight and the blue remainder, then the green and red remainders,
                        // in 32 bits each.
                        counts[slot] += end - x;
                        ulong* sum = sums + (slot * 2);
                        sum[0] += (ulong)weight * ((1UL << 32) | (colour & 3));
                        sum[1] += (ulong)weight * (((ulong)((colour >> 8) & 3) << 32) | ((colour >> 16) & 3));
                        x = end;
                    }
                }
            }
        }

        return all >> 24 == 255;
    }

    /// <summary>
    /// End of the run of <paramref name="colour"/> that includes <paramref name="x"/>, adding
    /// its weights to <paramref name="weight"/> and its pixels with the same colour above them
    /// to <paramref name="flat"/>.
    /// </summary>
    [MethodImpl(PerPixel)]
    private static int RunEnd(uint* row, uint* above, int* weights, uint colour, int x, int width, ref int flat, ref int weight)
    {
        Vector256<uint> wanted = Vector256.Create(colour);
        Vector256<int> sum = Vector256<int>.Zero;
        while (x <= width - Lanes && Vector256.Load(row + x) == wanted)
        {
            flat += BitOperations.PopCount(Vector256.Equals(Vector256.Load(above + x), wanted).ExtractMostSignificantBits());
            sum += Vector256.Load(weights + x);
            x += Lanes;
        }

        weight += Vector256.Sum(sum);
        for (; x < width && row[x] == colour; x++)
        {
            flat += above[x] == colour ? 1 : 0;
            weight += weights[x];
        }

        return x;
    }

    /// <summary>
    /// Starts the palette with the colours that fill areas: wide ones always, smaller ones when
    /// they stand alone. A gradient's many slightly different narrow bands are left to the fit,
    /// where a few entries serve them all.
    /// </summary>
    private static void FixWideColours(Workspace work, long area, int palette)
    {
        long wide = Math.Max(MinimumFlatPixels, area / WideShare);
        long alone = Math.Max(MinimumFlatPixels, area / AloneShare);
        List<int> candidates = work.Candidates;
        candidates.Clear();
        for (int slot = 0; slot < work.ColourCount; slot++)
        {
            if (work.Flats[slot] >= alone)
            {
                candidates.Add(slot);
            }
        }

        candidates.Sort((first, second) =>
        {
            int order = work.Flats[second].CompareTo(work.Flats[first]);
            return order != 0 ? order : work.Colours[first].CompareTo(work.Colours[second]);
        });
        int count = Math.Min(candidates.Count, MaximumFixedCandidates);
        for (int index = 0; index < count && work.PaletteCount < palette - MinimumFittedColours; index++)
        {
            int slot = candidates[index];
            uint colour = work.Colours[slot];
            if (work.Flats[slot] < wide)
            {
                long similar = 0;
                for (int other = 0; other < count; other++)
                {
                    if (other != index && ChannelDistance(work.Colours[candidates[other]], colour) <= AloneRadius)
                    {
                        similar += work.Flats[candidates[other]];
                    }
                }

                if (similar * 2 >= work.Flats[slot])
                {
                    continue;
                }
            }

            work.AddPaletteEntry(colour);
        }

        work.FixedCount = work.PaletteCount;
    }

    /// <summary>Takes the colours no fixed colour already stands for as the points to fit.</summary>
    private static void CollectColours(Workspace work)
    {
        work.StartPoints(work.ColourCount);
        for (int slot = 0; slot < work.ColourCount; slot++)
        {
            uint colour = work.Colours[slot];
            int blue = (int)(colour & 255), green = (int)((colour >> 8) & 255), red = (int)((colour >> 16) & 255);
            double weight = work.Weights[slot];
            work.AddPoint(work.Counts[slot], blue, green, red, Vector256.Create(weight, weight * blue, weight * green, weight * red));
        }
    }

    /// <summary>
    /// Takes the averages of the used cells as the points to fit; eight neighbouring cells
    /// together when there are more than the fit needs.
    /// </summary>
    [MethodImpl(PerPixel)]
    private static void CollectCells(Workspace work)
    {
        int[] slots = work.CellSlots, counts = work.CellPixels;
        ulong[] sums = work.CellSums;
        work.StartPoints(Math.Min(work.UsedCells, CellCount / 8));
        int side = work.UsedCells > MaximumFinePoints ? 2 : 1;
        for (int red = 0; red < 1 << CellBits; red += side)
        {
            for (int green = 0; green < 1 << CellBits; green += side)
            {
                for (int blue = 0; blue < 1 << CellBits; blue += side)
                {
                    if (side == 1 && blue % Lanes == 0
                        && Vector256.LoadUnsafe(ref slots[blue | (green << CellBits) | (red << (2 * CellBits))]) == Vector256<int>.Zero)
                    {
                        blue += Lanes - 1;
                        continue;
                    }

                    int pixels = 0;
                    long weight = 0, blueSum = 0, greenSum = 0, redSum = 0;
                    for (int part = 0; part < side * side * side; part++)
                    {
                        int partBlue = blue + (part & 1), partGreen = green + ((part >> 1) & 1), partRed = red + (part >> 2);
                        int slot = slots[partBlue | (partGreen << CellBits) | (partRed << (2 * CellBits))];
                        if (slot == 0)
                        {
                            continue;
                        }

                        ulong low = sums[slot * 2], high = sums[(slot * 2) + 1];
                        long partWeight = (long)(low >> 32);
                        pixels += counts[slot];
                        weight += partWeight;
                        blueSum += (partBlue * 4 * partWeight) + (uint)low;
                        greenSum += (partGreen * 4 * partWeight) + (long)(high >> 32);
                        redSum += (partRed * 4 * partWeight) + (uint)high;
                    }

                    if (pixels != 0)
                    {
                        long half = weight / 2;
                        work.AddPoint(
                            pixels,
                            (int)((blueSum + half) / weight),
                            (int)((greenSum + half) / weight),
                            (int)((redSum + half) / weight),
                            Vector256.Create((double)weight, blueSum, greenSum, redSum));
                    }
                }
            }
        }
    }

    /// <summary>
    /// Fills the rest of the palette from the points: the best splits first, then up to
    /// <paramref name="missedColours"/> colours those miss by far, then one k-means step.
    /// </summary>
    [MethodImpl(PerPixel)]
    private static void FitRemainingColours(Workspace work, long area, int palette, int missedColours)
    {
        int wanted = palette - work.FixedCount;
        if (work.PointCount == 0)
        {
            return;
        }

        work.Boxes[0] = Box.Whole(work.PointCount);
        MeasureBox(work, ref work.Boxes[0]);
        int held = Math.Min(missedColours, wanted / 2);
        int boxes = SplitBoxes(work, 1, wanted - held);
        int missed = held == 0 ? 0 : FindMissedColours(work, area, boxes, held);
        boxes = SplitBoxes(work, boxes, wanted - missed);
        for (int box = 0; box < boxes; box++)
        {
            work.AddPaletteEntry(Average(work.Boxes[box].Sum));
        }

        for (int colour = 0; colour < missed; colour++)
        {
            work.AddPaletteEntry(work.MissedColours[colour]);
        }

        // One k-means step: every fitted colour moves to the mean of the points nearest to it.
        // The fixed colours take part, so points beside them do not pull the others, but stay.
        Vector256<double>[] sums = work.ClusterSums;
        Array.Clear(sums);
        for (int point = 0; point < work.PointCount; point++)
        {
            ref Point current = ref work.Points[point];
            sums[Nearest(work, current.Blue, current.Green, current.Red) & 255] += current.Sum;
        }

        int filled = work.PaletteCount;
        work.CutPalette(work.FixedCount);
        for (int entry = work.FixedCount; entry < filled; entry++)
        {
            if (sums[entry].ToScalar() > 0)
            {
                work.AddPaletteEntry(Average(sums[entry]));
            }
        }
    }

    /// <summary>Splits the box that gains most, again and again, until there are enough or none gains.</summary>
    private static int SplitBoxes(Workspace work, int count, int wanted)
    {
        Box[] boxes = work.Boxes;
        for (; count < wanted; count++)
        {
            int best = 0;
            for (int box = 1; box < count; box++)
            {
                best = boxes[box].Gain > boxes[best].Gain ? box : best;
            }

            if (boxes[best].Gain <= 0)
            {
                break;
            }

            boxes[count] = Split(work, ref boxes[best]);
            MeasureBox(work, ref boxes[best]);
            MeasureBox(work, ref boxes[count]);
        }

        return count;
    }

    /// <summary>
    /// Finds the split of a box across one axis that removes the most squared error; its gain is
    /// zero when that is too little to show.
    /// </summary>
    [MethodImpl(PerPixel)]
    private static void MeasureBox(Workspace work, ref Box box)
    {
        fixed (Vector256<double>* bins = work.Bins)
        fixed (Point* points = work.Points)
        fixed (byte* lows = box.Low)
        fixed (byte* highs = box.High)
        {
            for (int axis = 0; axis < Axes; axis++)
            {
                new Span<Vector256<double>>(bins + (axis * 256) + lows[axis], highs[axis] - lows[axis] + 1).Clear();
            }

            Vector256<double> whole = Vector256<double>.Zero;
            double pixels = 0;
            for (Point* point = points + box.Start; point < points + box.End; point++)
            {
                Vector256<double> sum = point->Sum;
                whole += sum;
                pixels += point->Pixels;
                bins[point->Light] += sum;
                bins[256 + point->Warm] += sum;
                bins[512 + point->Lime] += sum;
            }

            box.Sum = whole;
            box.Axis = -1;
            double best = VisibleError * pixels;
            double unsplit = SquaredLength(whole) / whole.ToScalar();
            for (int axis = 0; axis < Axes; axis++)
            {
                Vector256<double>* levels = bins + (axis * 256);
                int low = lows[axis], high = highs[axis];
                while (low < high && levels[low].ToScalar() == 0)
                {
                    low++;
                }

                while (high > low && levels[high].ToScalar() == 0)
                {
                    high--;
                }

                lows[axis] = (byte)low;
                highs[axis] = (byte)high;
                Vector256<double> below = Vector256<double>.Zero;
                for (int level = low; level < high; level++)
                {
                    if (levels[level].ToScalar() == 0)
                    {
                        continue;
                    }

                    below += levels[level];
                    Vector256<double> above = whole - below;
                    double gain = (SquaredLength(below) / below.ToScalar()) + (SquaredLength(above) / above.ToScalar()) - unsplit;
                    if (gain > best)
                    {
                        best = gain;
                        box.Axis = axis;
                        box.Cut = level;
                    }
                }
            }

            box.Gain = box.Axis < 0 ? 0 : best;
        }
    }

    /// <summary>Keeps the points up to the cut in <paramref name="box"/> and returns the box of the others.</summary>
    [MethodImpl(PerPixel)]
    private static Box Split(Workspace work, ref Box box)
    {
        int low = box.Start, high = box.End - 1, cut = box.Cut, axis = box.Axis;
        fixed (Point* points = work.Points)
        {
            while (low <= high)
            {
                if ((&points[low].Light)[axis] <= cut)
                {
                    low++;
                }
                else
                {
                    (points[low], points[high]) = (points[high], points[low]);
                    high--;
                }
            }
        }

        Box others = box;
        others.Start = low;
        others.Low[axis] = (byte)(cut + 1);
        box.End = low;
        box.High[axis] = (byte)cut;
        return others;
    }

    /// <summary>
    /// Finds colours far from every fixed one and every box average, as the averages of coarse
    /// blocks of colours, those with the largest error first, and returns their number.
    /// </summary>
    [MethodImpl(PerPixel)]
    private static int FindMissedColours(Workspace work, long area, int boxes, int wanted)
    {
        for (int box = 0; box < boxes; box++)
        {
            work.AddPaletteEntry(Average(work.Boxes[box].Sum));
        }

        double[] errors = work.MissedErrors;
        Vector256<double>[] sums = work.MissedSums;
        Array.Clear(errors);
        Array.Clear(sums);
        for (int point = 0; point < work.PointCount; point++)
        {
            ref Point current = ref work.Points[point];
            int blue = current.Blue, green = current.Green, red = current.Red;
            int nearest = Nearest(work, blue, green, red), distance = nearest >> 8;
            uint entry = work.Palette[nearest & 255];
            if (distance > MissedDistance
                || TintDistance((int)(entry & 255) - blue, (int)((entry >> 8) & 255) - green, (int)((entry >> 16) & 255) - red) > MissedTint)
            {
                const int Shift = 8 - MissedBlockBits;
                int block = (blue >> Shift) | ((green >> Shift) << MissedBlockBits) | ((red >> Shift) << (2 * MissedBlockBits));
                double pixels = current.Pixels;
                errors[block] += distance * pixels;
                sums[block] += Vector256.Create(pixels, pixels * blue, pixels * green, pixels * red);
            }
        }

        work.CutPalette(work.FixedCount);
        double smallest = Math.Max(MinimumFlatPixels, area / (double)MissedShare);
        int found = 0;
        for (; found < wanted; found++)
        {
            int worst = -1;
            for (int block = 0; block < errors.Length; block++)
            {
                if (errors[block] > 0 && sums[block].ToScalar() >= smallest && (worst < 0 || errors[block] > errors[worst]))
                {
                    worst = block;
                }
            }

            if (worst < 0)
            {
                break;
            }

            work.MissedColours[found] = Average(sums[worst]);
            errors[worst] = 0;
        }

        return found;
    }

    /// <summary>
    /// Adds to the palette of a photo the colours that no mix of it comes to. Passing errors on
    /// makes up for them only while there are palette colours on every side. Past the outermost
    /// one all pixels miss the same way, and what they pass on is lost. So the average of every
    /// block of colours is mixed here as <see cref="SpreadErrors"/> would mix an area of it. The
    /// blocks whose mix is furthest off, counting their pixels, get an entry, as far beyond the
    /// average as the mix fell short of it: a few pixels of that make up for the others.
    /// </summary>
    [MethodImpl(PerPixel)]
    private static void AddUnreachedColours(Workspace work, long area)
    {
        const int Shift = 8 - UnreachedBlockBits;
        Vector256<double>[] sums = work.UnreachedSums;
        Array.Clear(sums);
        for (int point = 0; point < work.PointCount; point++)
        {
            ref Point current = ref work.Points[point];
            int blue = current.Blue, green = current.Green, red = current.Red;
            int block = (blue >> Shift) | ((green >> Shift) << UnreachedBlockBits) | ((red >> Shift) << (2 * UnreachedBlockBits));
            double pixels = current.Pixels;
            sums[block] += Vector256.Create(pixels, pixels * blue, pixels * green, pixels * red);
        }

        int[] blocks = work.UnreachedBlocks;
        double[] errors = work.UnreachedErrors;
        uint[] colours = work.UnreachedColours;
        double smallest = Math.Max(MinimumFlatPixels, area / (double)MissedShare);
        int count;
        do
        {
            // Only the larger blocks when there are very many: the others would hardly get an entry.
            count = 0;
            for (int block = 0; block < sums.Length; block++)
            {
                if (sums[block].ToScalar() >= smallest)
                {
                    blocks[count++] = block;
                }
            }

            smallest *= 2;
        }
        while (count > MaximumUnreachedBlocks);

        int left = Math.Min(MaximumUnreachedColours, MaximumPalette - work.PaletteCount);
        for (int rounds = UnreachedRounds; rounds > 0 && left > 0; rounds--)
        {
            work.ForgetEntries();
            int unreached = 0;
            for (int index = 0; index < count; index++)
            {
                Vector256<double> sum = sums[blocks[index]];
                double distance = MixDistance(work, sum, out uint beyond);
                if (distance > UnreachedDistance << (2 * LevelBits))
                {
                    blocks[unreached] = blocks[index];
                    errors[unreached] = distance * sum.ToScalar();
                    colours[unreached++] = beyond;
                }
            }

            count = unreached;
            int before = work.PaletteCount;
            for (int wanted = Math.Min(count, (left + rounds - 1) / rounds); wanted > 0; wanted--)
            {
                int worst = 0;
                for (int index = 1; index < count; index++)
                {
                    worst = errors[index] > errors[worst] ? index : worst;
                }

                work.AddPaletteEntry(colours[worst]);
                errors[worst] = 0;
            }

            left -= work.PaletteCount - before;
        }
    }

    /// <summary>
    /// How far off an area of one colour, the average of <paramref name="sum"/>, looks once
    /// mixed: sixteen pixels of it, each of which passes on what its palette colour misses. In
    /// squared eighths of a level. <paramref name="beyond"/> is the colour as far on its other side.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MixDistance(Workspace work, Vector256<double> sum, out uint beyond)
    {
        const int PixelBits = 4; // sixteen times at most 255 * 8 still fits
        double scale = (1 << LevelBits) / sum.ToScalar();
        Vector128<short> most = Vector128.Create((short)(255 << LevelBits));
        Vector128<short> own = Vector128.Create(
            (short)((sum.GetElement(1) * scale) + 0.5),
            (short)((sum.GetElement(2) * scale) + 0.5),
            (short)((sum.GetElement(3) * scale) + 0.5),
            0,
            0,
            0,
            0,
            0);
        Vector128<short> total = Vector128<short>.Zero, passed = Vector128<short>.Zero;
        for (int pixel = 0; pixel < 1 << PixelBits; pixel++)
        {
            Vector128<short> wanted = Vector128.Min(Vector128.Max(own + passed, Vector128<short>.Zero), most);
            int entry = EntryOf(work, CellOfLevels(wanted.AsUInt64().ToScalar()));
            Vector128<short> given = Vector128.CreateScalar(work.PaletteLevels[entry]).AsInt16();
            Vector128<short> missed = wanted - given;
            total += given;
            passed = ((missed << 3) - missed) >> 3;
        }

        Vector128<short> off = own - (total >> PixelBits);
        Vector128<short> half = Vector128.Create((short)(1 << (LevelBits - 1)));
        Vector128<ushort> other = ((Vector128.Min(Vector128.Max(own + off, Vector128<short>.Zero), most) + half) >> LevelBits).AsUInt16();
        beyond = 0xFF000000u | other.GetElement(0) | ((uint)other.GetElement(1) << 8) | ((uint)other.GetElement(2) << 16);
        int blue = off.GetElement(0), green = off.GetElement(1), red = off.GetElement(2);
        int light = ((BlueShare * blue) + (GreenShare * green) + (RedShare * red)) / (BlueShare + GreenShare + RedShare);
        return TintDistance(blue, green, red) + (light * light);
    }

    /// <summary>
    /// What a difference in red and blue comes to beside the one in green, squared: nothing for a
    /// grey that is too light.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int TintDistance(int blue, int green, int red) =>
        ((red - green) * (red - green)) + ((blue - green) * (blue - green) / 2);

    /// <summary>
    /// Replaces a fitted colour by a flat colour it mostly stands for, so small panels, buttons
    /// and icons that were not wide enough to be fixed still come out exactly.
    /// </summary>
    [MethodImpl(PerPixel)]
    private static void SnapToFlatColours(Workspace work)
    {
        int[] flattest = work.Flattest;
        long[] pixels = work.ClusterPixels;
        Array.Fill(flattest, -1);
        Array.Clear(pixels);
        for (int slot = 0; slot < work.ColourCount; slot++)
        {
            int entry = Nearest(work, work.Colours[slot]) & 255;
            pixels[entry] += work.Counts[slot];
            int flat = work.Flats[slot];
            int known = flattest[entry];
            if (flat > 0 && (known < 0 || flat > work.Flats[known] || (flat == work.Flats[known] && work.Colours[slot] < work.Colours[known])))
            {
                flattest[entry] = slot;
            }
        }

        int fitted = work.PaletteCount;
        uint[] previous = work.PreviousPalette;
        work.Palette.AsSpan(0, fitted).CopyTo(previous);
        work.CutPalette(work.FixedCount);
        for (int entry = work.FixedCount; entry < fitted; entry++)
        {
            int slot = flattest[entry];
            work.AddPaletteEntry(slot >= 0 && work.Flats[slot] * 4L >= pixels[entry] ? work.Colours[slot] : previous[entry]);
        }
    }

    /// <summary>The nearest palette entry of every colour, and whether smooth areas of it are mixed.</summary>
    [MethodImpl(PerPixel)]
    private static void AssignColours(Workspace work)
    {
        for (int slot = 0; slot < work.ColourCount; slot++)
        {
            uint colour = work.Colours[slot];
            int nearest = Nearest(work, colour);
            work.Nearest[slot] = (byte)nearest;
            work.Mixed[slot] = !IsPlain(work, nearest, 2 * (int)(colour & 255), 2 * (int)((colour >> 8) & 255), 2 * (int)((colour >> 16) & 255));
            work.Mixes[slot] = 0;
        }
    }

    /// <summary>Writes the index of every pixel of an image whose colours were counted one by one.</summary>
    [MethodImpl(PerPixel)]
    private static void MapColours(Workspace work, in Source source, byte[] indices)
    {
        int width = source.Width;
        fixed (byte* output = indices)
        fixed (uint* keys = work.Keys)
        fixed (ushort* slots = work.KeySlots)
        fixed (byte* nearest = work.Nearest)
        fixed (bool* mixed = work.Mixed)
        fixed (ulong* mixes = work.Mixes)
        fixed (int* edges = work.RowEdges)
        {
            for (int y = 0; y < source.Height; y++)
            {
                uint* row = source.Row(y);
                byte* target = output + ((long)y * width);
                uint shifts = PatternShifts[y & 3];
                bool edgesKnown = false;
                for (int x = 0; x < width;)
                {
                    uint colour = row[x];
                    int end = x + 1;
                    while (end < width && row[end] == colour)
                    {
                        end++;
                    }

                    uint at = Hash(colour, TableBits);
                    while (keys[at] != colour)
                    {
                        at = (at + 1) & ((1u << TableBits) - 1);
                    }

                    int slot = slots[at];
                    byte near = nearest[slot];
                    if (!mixed[slot])
                    {
                        Fill(target, x, end, near);
                        x = end;
                        continue;
                    }

                    if (!edgesKnown)
                    {
                        ReadRows(work, source, y);
                        FindEdges(work, width);
                        edgesKnown = true;
                    }

                    ulong mix = mixes[slot];
                    if (mix == 0)
                    {
                        mixes[slot] = mix = Mix(work, 2 * (int)(colour & 255), 2 * (int)((colour >> 8) & 255), 2 * (int)((colour >> 16) & 255));
                    }

                    for (; x < end; x++)
                    {
                        target[x] = edges[x] != 0 ? near : EntryAt(mix, shifts, x);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Writes the index of every pixel of an image with too many colours to list: the palette
    /// colour nearest to the pixel's own plus what the pixels before and above it passed on.
    /// Seven eighths of what that colour still misses are passed on in turn, to the next pixel
    /// and the three below. All of it would bring in dots of colours far from the pixel's own.
    /// </summary>
    [MethodImpl(PerPixel)]
    private static void SpreadErrors(Workspace work, in Source source, byte[] indices)
    {
        int width = source.Width, stride = width + 2, flats = work.FixedCount;
        work.ListExactColours();
        Vector128<short> near = Vector128.Create((short)(NearLevels << LevelBits));
        Vector128<short> most = Vector128.Create((short)(255 << LevelBits));
        Vector128<short> half = Vector128.Create((short)8);
        fixed (byte* output = indices)
        fixed (ulong* levels = work.PaletteLevels)
        fixed (ulong* errors = work.RowErrors)
        {
            new Span<ulong>(errors, 2 * stride).Clear();
            for (int y = 0; y < source.Height; y++)
            {
                uint* row = source.Row(y);
                byte* target = output + ((long)y * width);
                ulong* here = errors + ((y & 1) * stride) + 1;
                ulong* below = errors + ((~y & 1) * stride) + 1;
                new Span<ulong>(below - 1, stride).Clear();
                Vector128<short> passed = Vector128<short>.Zero;
                for (int x = 0; x < width; x++)
                {
                    uint colour = row[x];
                    int exact = work.ExactEntry(colour);
                    if (exact >= 0)
                    {
                        int end = x + 1;
                        while (end < width && row[end] == colour)
                        {
                            end++;
                        }

                        Fill(target, x, end, (byte)exact);
                        passed = Vector128<short>.Zero;
                        x = end - 1;
                        continue;
                    }

                    // All ones unless the nearest colour is that of a flat area and next to the
                    // pixel's own. Not a branch, which nothing in a photo would let the processor
                    // foresee.
                    Vector128<short> own = Vector128.WidenLower(Vector128.CreateScalar(colour & 0xFFFFFF).AsByte()).AsInt16() << LevelBits;
                    int nearest = EntryOf(work, CellOf(colour));
                    Vector128<short> off = own - Vector128.CreateScalar(levels[nearest]).AsInt16();
                    ulong over = Vector128.GreaterThan(Vector128.Abs(off), near).AsUInt64().ToScalar() | (ulong)((long)(flats - 1 - nearest) >> 63);
                    Vector128<short> apart = Vector128.CreateScalar((ulong)((long)(over | (0 - over)) >> 63)).AsInt16();

                    // The next pixel gets 6/16 of the error, those below it 3/16, 4/16 and 1/16.
                    Vector128<short> error = (Vector128.CreateScalar(here[x]).AsInt16() + passed + half) >> 4;
                    Vector128<short> wanted = Vector128.Min(Vector128.Max(own + (error & apart), Vector128<short>.Zero), most);
                    int entry = EntryOf(work, CellOfLevels(wanted.AsUInt64().ToScalar()));
                    target[x] = (byte)entry;
                    Vector128<short> missed = (wanted - Vector128.CreateScalar(levels[entry]).AsInt16()) & apart;
                    passed = (missed << 1) + (missed << 2);
                    below[x - 1] = (Vector128.CreateScalar(below[x - 1]).AsInt16() + missed + (missed << 1)).AsUInt64().ToScalar();
                    below[x] = (Vector128.CreateScalar(below[x]).AsInt16() + (missed << 2)).AsUInt64().ToScalar();
                    below[x + 1] = missed.AsUInt64().ToScalar();
                }
            }
        }
    }

    /// <summary>The palette entry nearest to the middle of a 4x4x4 cell, found when it is first asked for.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EntryOf(Workspace work, int cell)
    {
        ref byte known = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(work.CellEntries), cell);
        return known != 0 ? known - 1 : Find(work, cell, ref known);

        static int Find(Workspace work, int cell, ref byte known)
        {
            const int Mask = (1 << CellBits) - 1;
            int entry = Nearest(work, ((cell & Mask) << 2) + 2, (((cell >> CellBits) & Mask) << 2) + 2, ((cell >> (2 * CellBits)) << 2) + 2) & 255;
            known = (byte)(entry + 1);
            return entry;
        }
    }

    /// <summary>The palette entry a mix has at a column of the row the shifts are for.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte EntryAt(ulong mix, uint shifts, int x) => (byte)((mix >> (int)(shifts >> (8 * (x & 3)))) - 1);

    /// <summary>
    /// For every pixel of the row <see cref="ReadRows"/> read last: not zero at an edge or in
    /// texture, where a mix would show as dots.
    /// </summary>
    [MethodImpl(PerPixel)]
    private static void FindEdges(Workspace work, int width)
    {
        fixed (uint* rows = work.PaddedRows)
        fixed (int* edges = work.RowEdges)
        {
            uint* row = rows + work.PaddedStride + Lanes;
            for (int x = 0; x < width; x += Lanes)
            {
                Vector256<int> step = Steps(row + x, work.PaddedStride);
                Vector256<int> bend = Bends(row + x, row + x - work.PaddedStride, row + x + work.PaddedStride);
                (Vector256.GreaterThan(step, Vector256.Create(SmoothStep)) | Vector256.GreaterThan(bend, Vector256.Create(SmoothBend))).Store(edges + x);
            }
        }
    }

    /// <summary>
    /// The weight of the error of every pixel of the row <see cref="ReadRows"/> read last: 16
    /// where the area is smooth, half of it each time the bend passes 2, 4, 8 and 16.
    /// </summary>
    [MethodImpl(PerPixel)]
    private static void MeasureWeights(Workspace work, int width)
    {
        fixed (uint* rows = work.PaddedRows)
        fixed (int* weights = work.RowWeights)
        {
            uint* row = rows + work.PaddedStride + Lanes;
            for (int x = 0; x < width; x += Lanes)
            {
                Vector256<int> bend = Bends(row + x, row + x - work.PaddedStride, row + x + work.PaddedStride);
                (Vector256.Create(1)
                    + (Vector256.LessThanOrEqual(bend, Vector256.Create(16)) & Vector256.Create(1))
                    + (Vector256.LessThanOrEqual(bend, Vector256.Create(8)) & Vector256.Create(2))
                    + (Vector256.LessThanOrEqual(bend, Vector256.Create(4)) & Vector256.Create(4))
                    + (Vector256.LessThanOrEqual(bend, Vector256.Create(2)) & Vector256.Create(8))).Store(weights + x);
            }
        }
    }

    /// <summary>
    /// Copies a row and the rows beside it, with their outermost pixels and the outermost rows
    /// repeated, so that every pixel has four neighbours.
    /// </summary>
    [MethodImpl(PerPixel)]
    private static void ReadRows(Workspace work, in Source source, int y)
    {
        int width = source.Width;
        fixed (uint* rows = work.PaddedRows)
        {
            for (int offset = -1; offset <= 1; offset++)
            {
                uint* from = source.Row(Math.Clamp(y + offset, 0, source.Height - 1));
                uint* to = rows + ((offset + 1) * work.PaddedStride) + Lanes;
                new ReadOnlySpan<uint>(from, width).CopyTo(new Span<uint>(to, width));
                to[-1] = from[0];
                to[width] = from[width - 1];
            }
        }
    }

    /// <summary>The largest channel difference of eight pixels to any of their four neighbours.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Steps(uint* pixels, int stride)
    {
        Vector256<byte> centre = Vector256.Load(pixels).AsByte();
        return LargestChannel(Vector256.Max(
            Vector256.Max(
                Difference(centre, Vector256.Load(pixels - 1).AsByte()),
                Difference(centre, Vector256.Load(pixels + 1).AsByte())),
            Vector256.Max(
                Difference(centre, Vector256.Load(pixels - stride).AsByte()),
                Difference(centre, Vector256.Load(pixels + stride).AsByte()))));
    }

    /// <summary>
    /// How far each of eight pixels is from the middle of the neighbours on either side of it,
    /// across or down, whichever is more: close to nothing on a gradient however steep, much at
    /// an edge and in texture.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<int> Bends(uint* pixels, uint* above, uint* below)
    {
        Vector256<byte> centre = Vector256.Load(pixels).AsByte();
        return LargestChannel(Vector256.Max(
            Difference(centre, Middle(Vector256.Load(pixels - 1).AsByte(), Vector256.Load(pixels + 1).AsByte())),
            Difference(centre, Middle(Vector256.Load(above).AsByte(), Vector256.Load(below).AsByte()))));

        static Vector256<byte> Middle(Vector256<byte> first, Vector256<byte> second) =>
            (first & second) + (((first ^ second) >> 1) & Vector256.Create((byte)0x7F));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<byte> Difference(Vector256<byte> first, Vector256<byte> second) =>
        Vector256.Max(first, second) - Vector256.Min(first, second);

    /// <summary>The largest of the three colour channels of each of eight pixels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<int> LargestChannel(Vector256<byte> pixels)
    {
        Vector256<uint> channels = pixels.AsUInt32(), mask = Vector256.Create(255u);
        return Vector256.Max(Vector256.Max(channels & mask, (channels >> 8) & mask), (channels >> 16) & mask).AsInt32();
    }

    /// <summary>
    /// The palette entries to spread over an area of a colour given in half levels: one, four,
    /// or eight where four miss the colour. Each further one is the nearest to the colour plus
    /// what those so far miss it by.
    /// </summary>
    [MethodImpl(PerPixel)]
    private static ulong Mix(Workspace work, int blue, int green, int red)
    {
        int nearest = Nearest(work, (blue + 1) >> 1, (green + 1) >> 1, (red + 1) >> 1);
        if (IsPlain(work, nearest, blue, green, red))
        {
            return (ulong)((nearest & 255) + 1) * 0x0101010101010101UL;
        }

        int* picks = stackalloc int[8];
        int entry = nearest & 255, picked = 0;
        ref int brightness = ref MemoryMarshal.GetArrayDataReference(work.Brightness);
        ref Vector128<int> palette = ref MemoryMarshal.GetArrayDataReference(work.PaletteChannels);
        Vector128<int> wanted = Vector128.Create(blue, green, red, 0), missing = Vector128<int>.Zero;
        while (true)
        {
            picks[picked++] = Unsafe.Add(ref brightness, entry);
            missing += wanted - (Unsafe.Add(ref palette, entry) << 1);
            missing = Vector128.Min(Vector128.Max(missing, Vector128.Create(-MaximumMissing)), Vector128.Create(MaximumMissing));
            if (picked == 8)
            {
                return InOrder(picks);
            }

            if (picked == 4 && Vector128.LessThanAll(Vector128.Abs(missing), Vector128.Create(MaximumMissing)))
            {
                Vector128.Load(picks).Store(picks + 4);
                return InOrder(picks);
            }

            // Three quarters of what is missing keep the dots of the small pattern faint.
            Vector128<int> part = picked < 4 ? missing + (missing << 1) : missing << 2;
            Vector128<int> aim = ((wanted << 2) + part + Vector128.Create(4)) >> 3;
            aim = Vector128.Min(Vector128.Max(aim, Vector128<int>.Zero), Vector128.Create(255));
            entry = EntryOf(work, CellOf((uint)(aim[0] | (aim[1] << 8) | (aim[2] << 16))));
        }

        static ulong InOrder(int* picks)
        {
            Vector256<int> all = Vector256.Load(picks);
            ulong mix = 0;
            for (int pick = 0; pick < 8; pick++)
            {
                Vector256<int> own = Vector256.Create(picks[pick]);
                uint before = Vector256.LessThan(all, own).ExtractMostSignificantBits()
                    | (Vector256.Equals(all, own).ExtractMostSignificantBits() & ((1u << pick) - 1));
                mix |= (ulong)((picks[pick] & 255) + 1) << (8 * BitOperations.PopCount(before));
            }

            return mix;
        }
    }

    /// <summary>Whether the nearest entry can stand alone for an area of a colour given in half levels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsPlain(Workspace work, int nearest, int blue, int green, int red) =>
        nearest >> 8 <= PlainDistance
        && Math.Abs((2 * (work.Brightness[nearest & 255] >> 8)) - Brightness(blue, green, red)) <= 2 * PlainBrightness;

    /// <summary>The brightness of a colour in 256ths of the unit its channels are given in.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Brightness(int blue, int green, int red) => (29 * blue) + (150 * green) + (77 * red);

    private static int Nearest(Workspace work, uint colour) =>
        Nearest(work, (int)(colour & 255), (int)((colour >> 8) & 255), (int)((colour >> 16) & 255));

    /// <summary>
    /// The palette entry nearest to a colour, the first of equals: its distance, the sum of the
    /// weighted squares, in the upper bits and its index in the low byte.
    /// </summary>
    private static int Nearest(Workspace work, int blue, int green, int red)
    {
        int list = Shortlist(work, blue, green, red);
        return Nearest(
            ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(work.ShortlistEntries), (list >> 6) * GroupInts),
            list & 63,
            blue,
            green,
            red);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Nearest(ref int entries, int groups, int blue, int green, int red)
    {
        Vector256<int> wantedBlue = Vector256.Create(blue);
        Vector256<int> wantedGreen = Vector256.Create(green);
        Vector256<int> wantedRed = Vector256.Create(red);
        Vector256<int> best = Vector256.Create(int.MaxValue);
        ref int group = ref entries;
        do
        {
            Vector256<int> offBlue = Vector256.LoadUnsafe(ref group) - wantedBlue;
            Vector256<int> offGreen = Vector256.LoadUnsafe(ref group, Lanes) - wantedGreen;
            Vector256<int> offRed = Vector256.LoadUnsafe(ref group, 2 * Lanes) - wantedRed;
            Vector256<int> squares = (offBlue * offBlue * BlueShare) + (offGreen * offGreen * GreenShare) + (offRed * offRed * RedShare);
            best = Vector256.Min(best, (squares << 8) | Vector256.LoadUnsafe(ref group, 3 * Lanes));
            group = ref Unsafe.Add(ref group, GroupInts);
        }
        while (--groups > 0);

        Vector128<int> smallest = Vector128.Min(best.GetLower(), best.GetUpper());
        smallest = Vector128.Min(smallest, Vector128.Shuffle(smallest, Vector128.Create(2, 3, 0, 1)));
        smallest = Vector128.Min(smallest, Vector128.Shuffle(smallest, Vector128.Create(1, 0, 3, 2)));
        return smallest.ToScalar();
    }

    /// <summary>
    /// The palette entries worth comparing with a colour, as the number of their first group of
    /// eight times 64 plus the number of groups.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Shortlist(Workspace work, int blue, int green, int red)
    {
        int block = (blue >> 4) | ((green >> 4) << 5) | ((red >> 4) << 10);
        int list = work.Shortlists[block];
        return list != 0 ? list : BuildShortlist(work, block);
    }

    /// <summary>
    /// Collects the palette entries that can be nearest to some colour of a 16-level block: those
    /// no further from its closest point than the entry whose furthest point is closest. The
    /// nearest entry of the whole palette is therefore always among them.
    /// </summary>
    [MethodImpl(PerPixel)]
    private static int BuildShortlist(Workspace work, int block)
    {
        Vector256<int> lowBlue = Vector256.Create((block & 31) << 4), highBlue = lowBlue + Vector256.Create(15);
        Vector256<int> lowGreen = Vector256.Create(((block >> 5) & 31) << 4), highGreen = lowGreen + Vector256.Create(15);
        Vector256<int> lowRed = Vector256.Create((block >> 10) << 4), highRed = lowRed + Vector256.Create(15);
        int* closest = stackalloc int[256];
        int count = work.PaletteCount;
        fixed (int* blues = work.PaletteBlues)
        fixed (int* greens = work.PaletteGreens)
        fixed (int* reds = work.PaletteReds)
        {
            Vector256<int> reach = Vector256.Create(int.MaxValue);
            for (int entry = 0; entry < count; entry += Lanes)
            {
                Vector256<int> near = Vector256<int>.Zero, far = Vector256<int>.Zero;
                Extend(BlueShare, Vector256.Load(blues + entry), lowBlue, highBlue, ref near, ref far);
                Extend(GreenShare, Vector256.Load(greens + entry), lowGreen, highGreen, ref near, ref far);
                Extend(RedShare, Vector256.Load(reds + entry), lowRed, highRed, ref near, ref far);
                near.Store(closest + entry);
                reach = Vector256.Min(reach, far);
            }

            int limit = int.MaxValue;
            for (int lane = 0; lane < Lanes; lane++)
            {
                limit = Math.Min(limit, reach.GetElement(lane));
            }

            int start = work.ShortlistGroups;
            work.ReserveShortlist(count);
            int found = 0;
            fixed (int* groups = &work.ShortlistEntries[start * GroupInts])
            {
                int last = 0;
                for (int entry = 0; entry < count; entry += Lanes)
                {
                    uint kept = Vector256.LessThanOrEqual(Vector256.Load(closest + entry), Vector256.Create(limit)).ExtractMostSignificantBits();
                    for (; kept != 0; kept &= kept - 1)
                    {
                        last = entry + BitOperations.TrailingZeroCount(kept);
                        Put(groups, found++, last);
                    }
                }

                // The lanes after the last entry repeat it.
                int used = found;
                for (int lane = found; lane % Lanes != 0; lane++)
                {
                    Put(groups, lane, last);
                }

                int length = (used + Lanes - 1) / Lanes;
                work.ShortlistGroups = start + length;
                return work.Shortlists[block] = (start << 6) | length;
            }

            void Put(int* groups, int position, int entry)
            {
                int* lane = groups + (position / Lanes * GroupInts) + (position % Lanes);
                lane[0] = work.PaletteBlues[entry];
                lane[Lanes] = work.PaletteGreens[entry];
                lane[2 * Lanes] = work.PaletteReds[entry];
                lane[3 * Lanes] = entry;
            }
        }

        static void Extend(int share, Vector256<int> level, Vector256<int> low, Vector256<int> high, ref Vector256<int> near, ref Vector256<int> far)
        {
            Vector256<int> below = low - level, above = level - high;
            Vector256<int> outside = Vector256.Max(Vector256<int>.Zero, Vector256.Max(below, above));
            Vector256<int> across = Vector256.Max(-below, -above);
            near += outside * outside * share;
            far += across * across * share;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Hash(uint colour, int bits) => (colour * 0x9E3779B1u) >> (32 - bits);

    /// <summary>The cell of 4x4x4 colours a colour is in.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CellOf(uint colour) =>
        (int)(((colour >> 2) & 0x3F) | ((colour >> 4) & 0xFC0) | ((colour >> 6) & 0x3F000));

    /// <summary>The same of a colour in eighths of a level, 16 bits per channel.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CellOfLevels(ulong channels) =>
        (int)(((channels >> (LevelBits + 2)) & 0x3F) | ((channels >> (LevelBits + 12)) & 0xFC0) | ((channels >> (LevelBits + 22)) & 0x3F000));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fill(byte* target, int start, int end, byte value)
    {
        if (end - start >= 16)
        {
            new Span<byte>(target + start, end - start).Fill(value);
            return;
        }

        for (; start < end; start++)
        {
            target[start] = value;
        }
    }

    /// <summary>The largest difference of two colours in any channel.</summary>
    internal static int ChannelDistance(uint first, uint second) =>
        Math.Max(
            Math.Abs((int)(first & 255) - (int)(second & 255)),
            Math.Max(
                Math.Abs((int)((first >> 8) & 255) - (int)((second >> 8) & 255)),
                Math.Abs((int)((first >> 16) & 255) - (int)((second >> 16) & 255))));

    // Sums hold a weight and the blue, green and red totals: whole numbers far below 2^53, so
    // adding them is exact in any order.

    /// <summary>
    /// The squared length of a colour sum, with a difference in tint counting twice as much as
    /// one in brightness: a colour cast is seen from further away than a slightly wrong shade.
    /// </summary>
    private static double SquaredLength(Vector256<double> sum)
    {
        double blue = sum.GetElement(1), green = sum.GetElement(2), red = sum.GetElement(3);
        double light = blue + green + red, warm = red - blue, lime = (2 * green) - red - blue;
        return (((light * light) + (lime * lime)) / 3) + (warm * warm);
    }

    private static uint Average(Vector256<double> sum)
    {
        double weight = sum.ToScalar();
        return (uint)((sum.GetElement(1) / weight) + 0.5)
            | ((uint)((sum.GetElement(2) / weight) + 0.5) << 8)
            | ((uint)((sum.GetElement(3) / weight) + 0.5) << 16)
            | 0xFF000000u;
    }

    private readonly struct Source(byte* pixels, int stride, int width, int height)
    {
        internal int Width { get; } = width;

        internal int Height { get; } = height;

        internal uint* Row(int y) => (uint*)(pixels + ((long)y * stride));
    }

    private struct Point
    {
        internal Vector256<double> Sum;
        internal int Pixels;
        internal byte Blue;
        internal byte Green;
        internal byte Red;
        internal byte Light; // the three axes in this order, for Split
        internal byte Warm;
        internal byte Lime;
    }

    /// <summary>A range of points, the levels they span on every axis, and the best split.</summary>
    private struct Box
    {
        internal Vector256<double> Sum;
        internal double Gain;
        internal int Start;
        internal int End;
        internal int Axis;
        internal int Cut;
        internal fixed byte Low[Axes];
        internal fixed byte High[Axes];

        internal static Box Whole(int points)
        {
            var box = new Box { End = points };
            new Span<byte>(box.High, Axes).Fill(255);
            return box;
        }
    }

    /// <summary>Buffers one thread reuses from image to image; they go with the thread.</summary>
    private sealed class Workspace
    {
        internal readonly uint[] Keys = new uint[1 << TableBits];
        internal readonly ushort[] KeySlots = new ushort[1 << TableBits];
        internal readonly uint[] Colours = new uint[MaximumColours];
        internal readonly int[] Counts = new int[MaximumColours];
        internal readonly int[] Weights = new int[MaximumColours];
        internal readonly int[] Flats = new int[MaximumColours];
        internal readonly byte[] Nearest = new byte[MaximumColours];
        internal readonly bool[] Mixed = new bool[MaximumColours];
        internal readonly ulong[] Mixes = new ulong[MaximumColours];
        internal readonly List<int> Candidates = [];
        internal readonly Box[] Boxes = new Box[MaximumPalette];
        internal readonly Vector256<double>[] Bins = new Vector256<double>[Axes * 256];
        internal readonly double[] MissedErrors = new double[1 << (3 * MissedBlockBits)];
        internal readonly Vector256<double>[] MissedSums = new Vector256<double>[1 << (3 * MissedBlockBits)];
        internal readonly uint[] MissedColours = new uint[MaximumMissedColours];
        internal readonly Vector256<double>[] UnreachedSums = new Vector256<double>[1 << (3 * UnreachedBlockBits)];
        internal readonly int[] UnreachedBlocks = new int[1 << (3 * UnreachedBlockBits)];
        internal readonly double[] UnreachedErrors = new double[1 << (3 * UnreachedBlockBits)];
        internal readonly uint[] UnreachedColours = new uint[1 << (3 * UnreachedBlockBits)];
        internal readonly Vector256<double>[] ClusterSums = new Vector256<double>[MaximumPalette];
        internal readonly long[] ClusterPixels = new long[MaximumPalette];
        internal readonly int[] Flattest = new int[MaximumPalette];
        internal readonly uint[] Palette = new uint[MaximumPalette];
        internal readonly uint[] PreviousPalette = new uint[MaximumPalette];
        internal readonly int[] PaletteBlues = new int[MaximumPalette + 1];
        internal readonly int[] PaletteGreens = new int[MaximumPalette + 1];
        internal readonly int[] PaletteReds = new int[MaximumPalette + 1];
        internal readonly int[] Brightness = new int[MaximumPalette];
        internal readonly Vector128<int>[] PaletteChannels = new Vector128<int>[MaximumPalette];
        internal readonly ulong[] PaletteLevels = new ulong[MaximumPalette];
        internal readonly int[] Shortlists = new int[1 << BlockBits];
        internal readonly uint[] ExactKeys = new uint[1 << ExactBits];
        internal readonly byte[] ExactEntries = new byte[1 << ExactBits];

        // The colour cells an image has pixels in, numbered from one as they come up: all of them
        // would take 5 MB on each thread, and few pictures have a tenth of them.
        internal int[] CellSlots = [];
        internal ulong[] CellSums = [];
        internal int[] CellPixels = [];
        internal int UsedCells;
        internal byte[] CellEntries = [];
        internal int[] ShortlistEntries = new int[256 * GroupInts];
        internal Point[] Points = [];
        internal uint[] PaddedRows = [];
        internal int[] RowWeights = [];
        internal int[] RowEdges = [];
        internal ulong[] RowErrors = [];
        internal int ColourCount;
        internal int PointCount;
        internal int PaletteCount;
        internal int FixedCount;
        internal int ShortlistGroups;
        internal int PaddedStride;

        internal void ClearColours()
        {
            Array.Clear(Keys);
            ColourCount = 0;
        }

        internal void AddColour(uint at, uint colour)
        {
            Keys[at] = colour;
            KeySlots[at] = (ushort)ColourCount;
            Colours[ColourCount] = colour;
            Counts[ColourCount] = 0;
            Weights[ColourCount] = 0;
            Flats[ColourCount] = 0;
            ColourCount++;
        }

        /// <summary>Counts flat pixels of a colour; past the table's size, new colours are too narrow to matter.</summary>
        internal void AddFlatPixels(uint colour, int pixels)
        {
            uint at = Hash(colour, TableBits);
            while (Keys[at] != colour)
            {
                if (Keys[at] == 0)
                {
                    if (ColourCount == MaximumColours)
                    {
                        return;
                    }

                    AddColour(at, colour);
                    break;
                }

                at = (at + 1) & ((1u << TableBits) - 1);
            }

            Flats[KeySlots[at]] += pixels;
        }

        internal void ClearCells()
        {
            if (CellSlots.Length == 0)
            {
                CellSlots = new int[CellCount];
            }

            Array.Clear(CellSlots);
            UsedCells = 0;
        }

        /// <summary>Makes room for up to this many more cells.</summary>
        internal void ReserveCells(int more)
        {
            int needed = Math.Min(UsedCells + more, CellCount) + 1;
            if (CellPixels.Length < needed)
            {
                int length = Math.Clamp(CellPixels.Length * 2, needed, CellCount + 1);
                Array.Resize(ref CellPixels, length);
                Array.Resize(ref CellSums, length * 2);
            }
        }

        internal void StartPoints(int capacity)
        {
            PointCount = 0;
            if (Points.Length < capacity)
            {
                Points = new Point[BitOperations.RoundUpToPowerOf2((uint)capacity)];
            }
        }

        /// <summary>Adds a point unless a fixed colour already stands for it.</summary>
        internal void AddPoint(int pixels, int blue, int green, int red, Vector256<double> sum)
        {
            if (FixedCount > 0 && GifScreenQuantizer.Nearest(this, blue, green, red) >> 8 <= CoveredDistance)
            {
                return;
            }

            ref Point point = ref Points[PointCount++];
            point.Sum = sum;
            point.Pixels = pixels;
            point.Blue = (byte)blue;
            point.Green = (byte)green;
            point.Red = (byte)red;
            point.Light = (byte)((blue + green + red) / 3);
            point.Warm = (byte)((red - blue + 255) >> 1);
            point.Lime = (byte)(((2 * green) - red - blue + 510) >> 2);
        }

        internal void StartPalette()
        {
            FixedCount = 0;
            CutPalette(0);
        }

        internal void CutPalette(int count)
        {
            // Whole vectors read past the last entry; nothing there may look near any colour.
            PaletteCount = count;
            PaletteBlues.AsSpan(count).Fill(FarLevel);
            PaletteGreens.AsSpan(count).Fill(FarLevel);
            PaletteReds.AsSpan(count).Fill(FarLevel);
            ForgetShortlists();
        }

        internal void AddPaletteEntry(uint colour)
        {
            if (Array.IndexOf(Palette, colour, 0, PaletteCount) >= 0)
            {
                return;
            }

            int blue = (int)(colour & 255), green = (int)((colour >> 8) & 255), red = (int)((colour >> 16) & 255);
            Palette[PaletteCount] = colour;
            PaletteBlues[PaletteCount] = blue;
            PaletteGreens[PaletteCount] = green;
            PaletteReds[PaletteCount] = red;
            PaletteChannels[PaletteCount] = Vector128.Create(blue, green, red, 0);
            PaletteLevels[PaletteCount] = ((uint)blue | ((ulong)(uint)green << 16) | ((ulong)(uint)red << 32)) << LevelBits;
            Brightness[PaletteCount] = (GifScreenQuantizer.Brightness(blue, green, red) << 8) | PaletteCount;
            PaletteCount++;
            ForgetShortlists();
        }

        private void ForgetShortlists()
        {
            if (ShortlistGroups != 0)
            {
                Array.Clear(Shortlists);
                ShortlistGroups = 0;
            }
        }

        internal void ReserveShortlist(int entries)
        {
            int needed = (ShortlistGroups + ((entries + Lanes - 1) / Lanes)) * GroupInts;
            if (ShortlistEntries.Length < needed)
            {
                Array.Resize(ref ShortlistEntries, Math.Max(needed, ShortlistEntries.Length * 2));
            }
        }

        internal void ReserveRow(int width)
        {
            // Whole vectors run past the last pixel, and a row needs a pixel on either side.
            int padded = ((width + Lanes) & ~(Lanes - 1)) + Lanes;
            if (RowEdges.Length < padded)
            {
                PaddedStride = padded + Lanes;
                PaddedRows = new uint[PaddedStride * 3];
                RowWeights = new int[padded];
                RowEdges = new int[padded];
                RowErrors = new ulong[2 * (padded + 2)];
            }
        }

        /// <summary>Forgets the nearest entries found in the previous palette.</summary>
        internal void ForgetEntries()
        {
            if (CellEntries.Length == 0)
            {
                CellEntries = new byte[CellCount];
            }

            Array.Clear(CellEntries);
        }

        /// <summary>Lists the palette's colours for <see cref="ExactEntry"/>.</summary>
        internal void ListExactColours()
        {
            Array.Clear(ExactKeys);
            for (int entry = 0; entry < PaletteCount; entry++)
            {
                uint at = Hash(Palette[entry], ExactBits);
                while (ExactKeys[at] != 0)
                {
                    at = (at + 1) & ((1u << ExactBits) - 1);
                }

                ExactKeys[at] = Palette[entry];
                ExactEntries[at] = (byte)entry;
            }
        }

        /// <summary>The palette entry of exactly this colour, or -1.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int ExactEntry(uint colour)
        {
            uint at = Hash(colour, ExactBits);
            while (ExactKeys[at] != colour)
            {
                if (ExactKeys[at] == 0)
                {
                    return -1;
                }

                at = (at + 1) & ((1u << ExactBits) - 1);
            }

            return ExactEntries[at];
        }
    }
}
