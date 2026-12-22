using System.Diagnostics.CodeAnalysis;
using MyCapture.Core.Settings;

namespace MyCapture.Core.Pin;

/// <summary>
/// Memory accounting for the closed-pin restore history.
/// </summary>
public static class ClosedPinMemory
{
    /// <summary>
    /// Upper bound on the estimated bytes the closed-pin history may retain (256 MiB).
    /// </summary>
    /// <remarks>
    /// The count limit alone says nothing about size: the maximum of 100 closed 4K pins
    /// (3840 x 2160 x 4 B, about 31.6 MiB each) would keep about 3.1 GiB of invisible pixels
    /// alive in a resident tray process. 256 MiB still holds the default 20 closed pins of a
    /// full-HD region (1920 x 1080 x 4 B, about 7.9 MiB each, about 158 MiB in total) or eight
    /// full 4K screens, which covers the "I closed that a moment ago" case the feature exists
    /// for while bounding the worst case. Oldest entries are dropped first.
    /// </remarks>
    public const long DefaultMaxRetainedBytes = 256L * 1024 * 1024;

    /// <summary>
    /// Decoded size of a bitmap: one stride (rounded up to whole bytes) per row. An unknown
    /// format (0 bits per pixel) is counted as 32-bit BGRA, the format screen captures use,
    /// so the budget never under-counts an image whose format is not yet resolved.
    /// </summary>
    public static long EstimatePixelBytes(int pixelWidth, int pixelHeight, int bitsPerPixel)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0)
        {
            return 0;
        }

        long bits = (long)pixelWidth * (bitsPerPixel > 0 ? bitsPerPixel : 32);
        long stride = (bits + 7) / 8;
        return stride * pixelHeight;
    }

    /// <summary>UTF-16 size of a retained source string (text and table pins).</summary>
    public static long EstimateTextBytes(string? text) =>
        string.IsNullOrEmpty(text) ? 0 : (long)text.Length * sizeof(char);
}

/// <summary>The entries one command closes at once, counted before the first of them is pushed.</summary>
public sealed class ClosedTogether(int count)
{
    /// <summary>Number of entries the command closes.</summary>
    public int Count { get; } = Math.Max(1, count);
}

/// <summary>
/// The most recently closed pins, bounded both by the user's
/// <see cref="PinSettings.ClosedWindowRestoreLimit"/> and by a retained-byte budget.
/// </summary>
/// <remarks>
/// <para>
/// Restoring is last in, first out: the pin closed most recently comes back first. Each
/// entry keeps the pin's original content (the frozen source pixels or source text) so a
/// restored pin saves, copies and runs OCR on exactly what it showed before it closed.
/// Entries one command closed together (<see cref="ClosedTogether"/>) count as one closing against the
/// limit and are what <see cref="PeekNewest"/> gives back at once.
/// </para>
/// <para>
/// A limit of 0 turns the feature off and discards anything already kept. Lowering the
/// limit trims the oldest entries on the next access, so a settings change takes effect
/// without a restart. An entry larger than the whole byte budget is never retained.
/// </para>
/// <para>
/// The history lives in memory only and is never written to disk. A pinned screen is often
/// sensitive (a chat, a document, a credential on screen), and persisting it would keep
/// pixels the user deliberately closed. Exiting the app discards it.
/// </para>
/// <para>
/// Not thread-safe: the owning pin manager runs entirely on the WPF dispatcher thread.
/// </para>
/// </remarks>
/// <typeparam name="T">The retained entry, for example a pin's content plus placement.</typeparam>
public sealed class ClosedPinHistory<T>
    where T : class
{
    // Oldest first, newest last. The entries of one ClosedTogether are neighbours.
    private readonly LinkedList<(T Item, long Bytes, ClosedTogether? Together)> _entries = new();
    private readonly Func<int> _limit;
    private long _retainedBytes;

    /// <param name="limit">Reads the current count limit; clamped to the settings range.</param>
    /// <param name="maxRetainedBytes">Total byte budget across all retained entries.</param>
    public ClosedPinHistory(Func<int> limit, long maxRetainedBytes = ClosedPinMemory.DefaultMaxRetainedBytes)
    {
        _limit = limit ?? throw new ArgumentNullException(nameof(limit));
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetainedBytes);
        MaxRetainedBytes = maxRetainedBytes;
    }

    /// <summary>Total byte budget across all retained entries.</summary>
    public long MaxRetainedBytes { get; }

    /// <summary>The current count limit, clamped to the supported settings range.</summary>
    public int Limit => Math.Clamp(
        _limit(),
        SettingsRanges.ClosedWindowRestoreLimit.Min,
        SettingsRanges.ClosedWindowRestoreLimit.Max);

    /// <summary>Number of restorable entries under the current limit.</summary>
    public int Count
    {
        get
        {
            Trim();
            return _entries.Count;
        }
    }

    /// <summary>Estimated bytes currently retained under the current limit.</summary>
    public long RetainedBytes
    {
        get
        {
            Trim();
            return _retainedBytes;
        }
    }

    /// <summary>
    /// Remembers a closed entry as the newest one, then drops the oldest entries until both
    /// the count limit and the byte budget hold.
    /// </summary>
    /// <param name="together">Shared by the entries the same command closes, pushed one after another.</param>
    /// <returns><see langword="false"/> when the entry was not retained.</returns>
    public bool Push(T item, long estimatedBytes, ClosedTogether? together = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        long bytes = Math.Max(0, estimatedBytes);
        // The compressed sizes come later (UpdateRetainedBytes). Until then each entry counts as at most its share of the
        // budget, so pixels still waiting for compression cannot push out the others closed with them.
        if (together is not null) bytes = Math.Min(bytes, MaxRetainedBytes / together.Count);

        if (Limit == 0)
        {
            Clear();
            return false;
        }

        if (bytes > MaxRetainedBytes)
        {
            // Keeping it would evict everything else and still break the budget.
            Trim();
            return false;
        }

        _entries.AddLast((item, bytes, together));
        _retainedBytes += bytes;
        Trim();
        return true;
    }

    /// <summary>Removes and returns the most recently closed entry.</summary>
    public bool TryPop([MaybeNullWhen(false)] out T item)
    {
        Trim();
        if (_entries.Last is not { } newest)
        {
            item = null;
            return false;
        }

        _entries.RemoveLast();
        _retainedBytes -= newest.Value.Bytes;
        item = newest.Value.Item;
        return true;
    }

    /// <summary>Inspects the next restore target without consuming or reordering it.</summary>
    public bool TryPeek([MaybeNullWhen(false)] out T item)
    {
        Trim();
        item = _entries.Last is { } last ? last.Value.Item : null;
        return item is not null;
    }

    /// <summary>
    /// What the newest closing left, oldest first, without consuming it: one entry, or every kept entry one command
    /// closed together. Empty when nothing is kept.
    /// </summary>
    public IReadOnlyList<T> PeekNewest()
    {
        Trim();
        var newest = new List<T>();
        for (var node = _entries.Last; node is not null; node = IsWithPrevious(node) ? node.Previous : null)
        {
            newest.Add(node.Value.Item);
        }

        newest.Reverse();
        return newest;
    }

    /// <summary>Discards every retained entry.</summary>
    public void Clear()
    {
        _entries.Clear();
        _retainedBytes = 0;
    }

    /// <summary>Updates an asynchronously compressed entry without changing its closing order.</summary>
    public bool UpdateRetainedBytes(T item, long estimatedBytes)
    {
        for (var node = _entries.First; node is not null; node = node.Next)
        {
            if (!ReferenceEquals(node.Value.Item, item)) continue;
            _retainedBytes -= node.Value.Bytes;
            long bytes = Math.Max(0, estimatedBytes);
            if (bytes > MaxRetainedBytes) _entries.Remove(node);
            else
            {
                node.Value = (item, bytes, node.Value.Together);
                _retainedBytes += bytes;
            }
            Trim();
            return bytes <= MaxRetainedBytes && _entries.Any(entry => ReferenceEquals(entry.Item, item));
        }
        return false;
    }

    /// <summary>Removes a failed pending entry without disturbing newer entries.</summary>
    public bool Remove(T item)
    {
        for (var node = _entries.First; node is not null; node = node.Next)
        {
            if (!ReferenceEquals(node.Value.Item, item)) continue;
            _retainedBytes -= node.Value.Bytes;
            _entries.Remove(node);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Applies the current count limit and byte budget now, dropping the oldest entries.
    /// Called after settings change so lowering the limit (or turning it off with 0)
    /// releases retained screen pixels immediately rather than on the next use.
    /// </summary>
    public void Trim()
    {
        int limit = Limit;
        int closings = 0;
        for (var node = _entries.First; node is not null; node = node.Next)
        {
            if (!IsWithPrevious(node)) closings++;
        }

        while (_entries.First is { } oldest
               && (closings > limit || _retainedBytes > MaxRetainedBytes))
        {
            if (oldest.Next is not { } next || !IsWithPrevious(next)) closings--;
            _entries.RemoveFirst();
            _retainedBytes -= oldest.Value.Bytes;
        }
    }

    // The same command closed this entry and the one before it.
    private static bool IsWithPrevious(LinkedListNode<(T Item, long Bytes, ClosedTogether? Together)> node) =>
        node.Value.Together is { } together && ReferenceEquals(together, node.Previous?.Value.Together);
}
