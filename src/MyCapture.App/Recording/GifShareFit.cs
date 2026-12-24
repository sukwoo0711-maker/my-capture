namespace MyCapture.App.Recording;

/// <summary>The outcome of fitting a GIF export under a share limit.</summary>
/// <param name="Quality">The setting whose encode is the best one found.</param>
/// <param name="Bytes">The size of that encode.</param>
/// <param name="Fits">Whether <paramref name="Bytes"/> is at most the upper limit.</param>
/// <param name="Encodes">Encodes spent, the one already made by the caller included.</param>
internal sealed record GifShareFitResult(GifExportQuality Quality, long Bytes, bool Fits, int Encodes);

/// <summary>
/// Keeps a GIF export strictly under the chosen share limit. The recommendation only estimates;
/// the real size is checked after the encode, and a file over the limit is encoded again at a
/// smaller setting: down the preset ladder to the first that fits, then a bisection of the
/// long edge between that preset and the one above it, so the result lands just under the limit
/// instead of a whole preset below it. Every candidate that fits is larger than the one before
/// it, so the last one that fits is the result.
/// </summary>
internal static class GifShareFit
{
    /// <summary>Encodes one export may spend, the first included; bounds the extra time.</summary>
    internal const int MaximumEncodes = 7;

    /// <summary>The bisection stops when the long edge is known to within this many pixels.</summary>
    internal const int LongEdgeStep = 16;

    /// <summary>
    /// A result that fills this share of the limit is good enough: the pixels another encode could
    /// still win, at most 2.5% of the long edge, are not visible.
    /// </summary>
    internal const double EnoughFill = 0.95;

    /// <summary>
    /// Encodes an export over its limit takes on average, the first included: 3.4 to 3.9 for sizes
    /// that follow the 1.3rd to the 2.4th power of the long edge, as those of recordings do.
    /// </summary>
    private const double UsualEncodes = 3.5;

    /// <summary>
    /// Encodes to expect before the first is made. Its share of the bar is what an export that
    /// fits at once fills, so an estimate under the limit leaves only a little room for more.
    /// </summary>
    /// <param name="estimate">The size expected of the first encode, or null before a sample tells.</param>
    internal static double ExpectedEncodes(GifSizeEstimate? estimate, long target)
    {
        long limit = UpperLimit(target);
        return estimate is not { } size ? 2 : size.HighBytes <= limit ? 1.05 : size.LowBytes > limit ? UsualEncodes : 2;
    }

    /// <summary>Encodes to expect once <paramref name="made"/> of them were over or could be larger.</summary>
    internal static double ExpectedEncodes(int made) =>
        made >= MaximumEncodes - 1 ? 1 : Math.Max(1.5, UsualEncodes - made);

    /// <summary>
    /// The most bytes a result may take for <paramref name="target"/>: below it by 0.01% of the
    /// target or 1,024 bytes, whichever is more, so a site that rejects "10 MB or more" accepts it.
    /// </summary>
    internal static long UpperLimit(long target) => target - Math.Max(target / 10_000, 1_024);

    /// <summary>Safety factor on the first guess from the square law, so it lands under the limit.</summary>
    private const double GuessMargin = 0.98;

    /// <summary>The smallest long edge a preset uses; the frame rate is lowered instead of going below it.</summary>
    internal static int MinimumLongEdge { get; } = GifSharePolicy.Presets.Min(preset => preset.LongEdge);

    /// <summary>Frame rates the presets use, highest first.</summary>
    private static IReadOnlyList<int> PresetRates { get; } =
        GifSharePolicy.Presets.Select(preset => preset.FramesPerSecond).Distinct().OrderByDescending(rate => rate).ToList();

    /// <summary>
    /// Fits an export whose first encode (<paramref name="start"/>, <paramref name="startBytes"/>)
    /// is already made. <paramref name="encode"/> encodes a setting and returns the file's size.
    /// The frame rate is kept and the long edge alone is searched, assuming bytes follow its
    /// square: a first guess from that law, then the guess is corrected by each result until one
    /// fills <see cref="EnoughFill"/> of the limit or the largest edge that fits is known to within
    /// <see cref="LongEdgeStep"/>. Only when even the smallest preset edge is over does the frame
    /// rate drop to the next preset rate. A clip whose smallest edge fits at the lowest rate always
    /// gets a file.
    /// </summary>
    /// <param name="sourceLongEdge">The recording's own long edge, which no setting enlarges.</param>
    internal static GifShareFitResult Fit(GifExportQuality start, long startBytes, long target,
        Func<GifExportQuality, long> encode, int sourceLongEdge = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(encode);
        long limit = UpperLimit(target);
        int encodes = 1;
        if (startBytes <= limit)
        {
            return new GifShareFitResult(start, startBytes, true, encodes);
        }

        GifExportQuality last = start;
        long lastBytes = startBytes;
        int fps = start.FramesPerSecond;
        // A smaller recording was encoded at its own size, so nothing between that and the
        // setting's edge is worth an encode.
        int made = Math.Min(start.LongEdge, sourceLongEdge);
        int largest = Math.Max(made, MinimumLongEdge);
        int high = made; // smallest edge known to be over
        // The next guess starts from this edge and its size, at a new rate the size expected there.
        double refEdge = made;
        double refBytes = Math.Max(1d, startBytes);
        while (true)
        {
            int low = 0; // largest edge known to fit; 0 = none yet
            GifExportQuality? best = null;
            long bestBytes = 0;
            int lowerRates = PresetRates.Count(rate => rate < fps);
            while (encodes < MaximumEncodes)
            {
                int next = MinimumLongEdge;
                // The last encodes are for the smallest edge at this rate and at each lower one.
                if (best is not null || MaximumEncodes - encodes > lowerRates + 1)
                {
                    next = SnapDown(refEdge * Math.Sqrt(limit / refBytes) * (best is null ? GuessMargin : 1.0));
                    // The first edge was over at its own rate only; keeping it leaves a small recording unscaled.
                    if (high > largest && next > largest - LongEdgeStep) next = largest;
                    else if (next >= high) next = high - LongEdgeStep;
                    next = Math.Max(next, low == 0 ? MinimumLongEdge : low + LongEdgeStep);
                }

                if (next >= high || (low != 0 && high - low <= LongEdgeStep))
                {
                    break;
                }

                var candidate = new GifExportQuality($"{next} px · {fps} fps", next, fps);
                long bytes = encode(candidate);
                encodes++;
                last = candidate;
                lastBytes = bytes;
                refEdge = next;
                refBytes = Math.Max(1d, bytes);
                if (bytes <= limit)
                {
                    low = next;
                    best = candidate;
                    bestBytes = bytes;
                    if (bytes >= limit * EnoughFill)
                    {
                        break;
                    }
                }
                else
                {
                    high = next;
                    if (next <= MinimumLongEdge)
                    {
                        break;
                    }
                }
            }

            if (best is not null)
            {
                return new GifShareFitResult(best, bestBytes, true, encodes);
            }

            if (lowerRates == 0)
            {
                return new GifShareFitResult(last, lastBytes, false, encodes);
            }

            // Even the smallest edge is over at this rate: drop the rate. Half the frames take 55% to
            // 90% of the bytes, since each keeps only what changed; the square root lies between.
            int lower = PresetRates.First(rate => rate < fps);
            refBytes *= Math.Sqrt((double)lower / fps);
            fps = lower;
            high = largest + 1;
        }
    }

    private static int SnapDown(double edge) => (int)Math.Floor(edge / LongEdgeStep) * LongEdgeStep;
}
