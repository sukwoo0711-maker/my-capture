using System.Runtime.InteropServices;

namespace MyCapture.App.Pinning;

/// <summary>
/// Whether the clipboard holds something "Pin clipboard" can show, asked without opening the
/// clipboard: the tray menu checks it every time it opens.
/// </summary>
/// <remarks>
/// <c>IsClipboardFormatAvailable</c> reads the format list the clipboard owner announced; it does
/// not open the clipboard, render delayed data or block on another process, so it costs a few
/// microseconds. It can only say "maybe": a format that is announced but fails to render is still
/// reported by the pin command when it runs.
/// </remarks>
internal static class ClipboardAvailability
{
    private const uint CfText = 1, CfBitmap = 2, CfDib = 8, CfUnicodeText = 13, CfHDrop = 15, CfDibV5 = 17;
    private static readonly Lazy<uint> PngFormat = new(() => RegisterClipboardFormat("PNG"));
    private static readonly Lazy<uint> TokenFormat = new(() => RegisterClipboardFormat(ClipboardProvenance.Format));
    private static Func<bool>? _testOverride;

    // OLE releases the clipboard before SetDataObject returns. Do not associate a
    // replacement (e.g. another app's text) with the library item we just copied.
    private sealed record CopyStamp(uint Sequence, string Token);
    private static CopyStamp? _stamp;

    internal static uint CopiedImageVersion(string token)
    {
        uint sequence = ClipboardWriter.GetVersion();
        if (ClipboardWriter.IsTestOverrideInstalled || IsTestOverrideInstalled || sequence == 0) return sequence;
        if (!IsClipboardFormatAvailable(PngFormat.Value) || !IsClipboardFormatAvailable(TokenFormat.Value)
            || ClipboardWriter.GetVersion() != sequence) return 0;
        Volatile.Write(ref _stamp, new CopyStamp(sequence, token));
        return sequence;
    }

    // When its short-lived OLE owner exits, Windows can publish a synthesized
    // bitmap format and advance the sequence once. A sequence delta alone must
    // never associate a subsequent external copy with a gallery item.
    internal static bool SameImage(uint written, uint observed)
    {
        if (written == observed) return written != 0;
        var stamp = Volatile.Read(ref _stamp);
        if (stamp?.Sequence != written || observed == 0 || observed != unchecked(written + 1)
            || ClipboardWriter.IsTestOverrideInstalled || IsTestOverrideInstalled
            || GetClipboardOwner() != 0 || !OpenClipboard(0)) return false;
        try
        {
            // No owner means no delayed rendering. Inspect only the small,
            // private token. Do not deserialize data from the clipboard.
            if (ClipboardWriter.GetVersion() != observed || GetClipboardOwner() != 0
                || !IsClipboardFormatAvailable(PngFormat.Value)) return false;
            nint handle = GetClipboardData(TokenFormat.Value);
            nuint size = handle == 0 ? 0 : GlobalSize(handle);
            if (size is < 32 or > 512) return false;
            nint buffer = GlobalLock(handle);
            if (buffer == 0) return false;
            try
            {
                byte[] envelope = new byte[(int)size];
                Marshal.Copy(buffer, envelope, 0, envelope.Length);
                return ContainsCopyToken(envelope, stamp.Token);
            }
            finally { GlobalUnlock(handle); }
        }
        finally { CloseClipboard(); }
    }

    internal static bool ContainsCopyToken(ReadOnlySpan<byte> envelope, string token) =>
        token.Length == 32 && envelope.Length <= 512
        && envelope.IndexOf(System.Text.Encoding.ASCII.GetBytes(token)) >= 0;

    [DllImport("user32.dll")] private static extern nint GetClipboardOwner();
    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint handle);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint handle);

    internal static bool IsTestOverrideInstalled => Volatile.Read(ref _testOverride) is not null;

    // Installed before product code runs. Tests cannot reset this and accidentally resume
    // native clipboard queries; the delegate overload below remains available for fixtures.
    internal static void InstallTestOverride(Func<bool> hasPinnableContent)
    {
        ArgumentNullException.ThrowIfNull(hasPinnableContent);
        if (Interlocked.CompareExchange(ref _testOverride, hasPinnableContent, null) is not null)
            throw new InvalidOperationException("The clipboard availability test override is already installed for this process.");
    }

    /// <summary>True when the clipboard announces an image (PNG or bitmap), text, or files, one of which may be an image.</summary>
    internal static bool HasPinnableContent() =>
        Volatile.Read(ref _testOverride)?.Invoke()
        ?? HasPinnableContent(IsClipboardFormatAvailable, static () => PngFormat.Value);

    internal static bool HasPinnableContent(Func<uint, bool> hasFormat, Func<uint> getPngFormat)
    {
        try
        {
            if (hasFormat(CfUnicodeText) || hasFormat(CfText)
                || hasFormat(CfDibV5) || hasFormat(CfDib)
                || hasFormat(CfBitmap)) return true;
            uint png = getPngFormat();
            return (png != 0 && hasFormat(png)) || hasFormat(CfHDrop);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            // Without the check the command stays available; running it reports an empty clipboard.
            return true;
        }
    }

    [DllImport("user32.dll", SetLastError = false)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = false)]
    private static extern uint RegisterClipboardFormat(string format);
}
