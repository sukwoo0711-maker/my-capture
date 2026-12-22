using System.Diagnostics;

namespace MyCapture.App.Pinning;

internal sealed partial class PinManager
{
    // The copy the last paste pinned and the pin it opened.
    private (uint Version, Guid Pin) _pasted;

    /// <summary>
    /// How long after the pin key a copy still belongs to it. An application writes the clipboard a moment after Ctrl+C,
    /// later when it is busy, and nobody copies something else this soon after the key.
    /// </summary>
    internal TimeSpan LateCopyLimit { get; set; } = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// The clipboard's version, or null to pin what the first read finds. The app shell sets it; tests set a stand-in.
    /// </summary>
    internal Func<uint>? ClipboardVersion { get; set; }

    /// <summary>
    /// Whether the clipboard holds another copy than the one the last paste left open. The pin key can come before the
    /// copy it is meant for: the clipboard then still holds what is pinned already, so the new copy gets a moment to
    /// arrive. Pinning the same copy twice on purpose waits for that moment too.
    /// </summary>
    private async Task<bool> HasAnotherCopyAsync(long pressed)
    {
        (uint version, Guid pinned) = _pasted;
        if (version == 0 || ClipboardVersion is not { } read || !_pins.Any(pin => pin.PracticeId == pinned && !pin.IsClosed))
            return true;
        while (read() == version)
        {
            if (Stopwatch.GetElapsedTime(pressed) >= LateCopyLimit) return false;
            await Task.Delay(TimeSpan.FromMilliseconds(15));
        }
        return true;
    }

    /// <summary>Reads the clipboard, once more when a copy arrived while it was read and the key is that recent.</summary>
    private async Task<ClipboardImageReader.PinReadAttempt> ReadLatestCopyAsync(
        Func<Task<ClipboardImageReader.PinReadAttempt>> read, long pressed)
    {
        uint before = ClipboardVersion?.Invoke() ?? 0;
        ClipboardImageReader.PinReadAttempt copy = await read();
        uint now = ClipboardVersion?.Invoke() ?? 0;
        return now == before || now == copy.ClipboardSequence || Stopwatch.GetElapsedTime(pressed) >= LateCopyLimit
            ? copy : await read();
    }
}
