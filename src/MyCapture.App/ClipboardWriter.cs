using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;

namespace MyCapture.App;

/// <summary>The single boundary for writes to the Windows clipboard.</summary>
internal static class ClipboardWriter
{
    private sealed record Override(Action<IDataObject, bool> SetDataObject, Action<string> SetText,
        Func<uint> GetVersion, Func<string, uint, bool> TrySetTextAtVersion);

    private static Override? _testOverride;

    internal static bool IsTestOverrideInstalled => Volatile.Read(ref _testOverride) is not null;

    // Installed by a test/tool module initializer before it can invoke product code.
    // There is deliberately no reset: another test must never restore the real clipboard.
    internal static void InstallTestOverride(Action<IDataObject, bool> setDataObject, Action<string> setText,
        Func<uint> getVersion, Func<string, uint, bool> trySetTextAtVersion)
    {
        ArgumentNullException.ThrowIfNull(setDataObject);
        ArgumentNullException.ThrowIfNull(setText);
        ArgumentNullException.ThrowIfNull(getVersion);
        ArgumentNullException.ThrowIfNull(trySetTextAtVersion);
        if (Interlocked.CompareExchange(ref _testOverride,
                new Override(setDataObject, setText, getVersion, trySetTextAtVersion), null) is not null)
            throw new InvalidOperationException("The clipboard test override is already installed for this process.");
    }

    internal static void SetDataObject(IDataObject data, bool copy)
    {
        Override? writer = Volatile.Read(ref _testOverride);
        if (writer is null) Clipboard.SetDataObject(data, copy);
        else writer.SetDataObject(data, copy);
    }

    internal static void SetText(string text)
    {
        Override? writer = Volatile.Read(ref _testOverride);
        if (writer is null) Clipboard.SetText(text);
        else writer.SetText(text);
    }

    internal static uint GetVersion() => Volatile.Read(ref _testOverride)?.GetVersion() ?? GetSystemVersion();

    // The conditional text writer compares and writes under one native lock. Keep that transaction
    // intact instead of substituting WPF SetText, which would reopen the clipboard.
    internal static bool TrySetTextAtVersion(string text, uint expectedVersion) =>
        TrySetTextAtVersion(text, expectedVersion, null, out _);

    internal static bool TrySetTextAtVersion(string text, uint expectedVersion, Func<bool>? stillCurrent, out uint writtenVersion)
    {
        writtenVersion = 0;
        Override? writer = Volatile.Read(ref _testOverride);
        if (writer is not null)
        {
            if (stillCurrent?.Invoke() == false || !writer.TrySetTextAtVersion(text, expectedVersion)) return false;
            writtenVersion = writer.GetVersion();
            return true;
        }

        using var owner = new HwndSource(new HwndSourceParameters("MyCapture text clipboard")
        { ParentWindow = new IntPtr(-3), WindowStyle = 0, Width = 0, Height = 0 });
        byte[] bytes = Encoding.Unicode.GetBytes(text + '\0');
        nint memory = GlobalAlloc(0x0002, (nuint)bytes.Length);
        if (memory == 0) return false;
        try
        {
            nint pointer = GlobalLock(memory);
            if (pointer == 0) return false;
            try { Marshal.Copy(bytes, 0, pointer, bytes.Length); }
            finally { GlobalUnlock(memory); }
            if (!OpenClipboard(owner.Handle)) return false;
            try
            {
                // The pin may have changed while this STA was preparing the Unicode buffer.
                if (GetSystemVersion() != expectedVersion || stillCurrent?.Invoke() == false || !EmptyClipboard()) return false;
                if (SetClipboardData(13, memory) == 0) return false; // CF_UNICODETEXT
                memory = 0; // Ownership transferred to Windows.
            }
            finally { CloseClipboard(); }
            // A new owner after close must not be treated as one of our own prior writes.
            uint sequence = GetSystemVersion();
            if (GetClipboardOwner() == owner.Handle) writtenVersion = sequence;
            return true;
        }
        finally { if (memory != 0) GlobalFree(memory); }
    }

    // Keep the compare and the PNG replacement under one clipboard lock. In particular,
    // never re-read an arbitrary sequence after an OLE retry and use it to authorize paste.
    internal static uint TrySetPngAtVersion(byte[] png, byte[]? dib, uint expectedVersion)
    {
        if (expectedVersion == 0) return 0;
        if (Volatile.Read(ref _testOverride) is { } writer)
        {
            if (writer.GetVersion() != expectedVersion) return 0;
            var data = new DataObject();
            using var pngStream = new System.IO.MemoryStream(png, writable: false);
            using var bitmap = dib is null ? null : new System.IO.MemoryStream(dib, writable: false);
            data.SetData("PNG", pngStream);
            if (bitmap is not null) data.SetData(DataFormats.Dib, bitmap, autoConvert: false);
            writer.SetDataObject(data, true);
            return writer.GetVersion();
        }

        uint format = RegisterClipboardFormat("PNG");
        if (format == 0) return 0;
        using var owner = new HwndSource(new HwndSourceParameters("MyCapture upload clipboard")
        { ParentWindow = new IntPtr(-3), WindowStyle = 0, Width = 0, Height = 0 });
        nint image = Allocate(png);
        nint legacy = 0;
        try
        {
            if (image == 0) return 0;
            if (dib is not null) legacy = Allocate(dib);
            if (!OpenClipboard(owner.Handle)) return 0;
            try
            {
                if (GetSystemVersion() != expectedVersion || !EmptyClipboard()) return 0;
                if (SetClipboardData(format, image) == 0) return 0;
                image = 0;
                if (legacy != 0 && SetClipboardData(8, legacy) != 0) legacy = 0;
            }
            finally { CloseClipboard(); }
            // Windows can advance the sequence when the clipboard closes. Accept it only
            // while this short-lived window still owns the published formats.
            uint sequence = GetSystemVersion();
            return GetClipboardOwner() == owner.Handle ? sequence : 0;
        }
        finally
        {
            if (image != 0) GlobalFree(image);
            if (legacy != 0) GlobalFree(legacy);
        }

        static nint Allocate(byte[] bytes)
        {
            nint memory = GlobalAlloc(0x0002, (nuint)bytes.Length);
            if (memory == 0) return 0;
            nint pointer = GlobalLock(memory);
            if (pointer == 0) { GlobalFree(memory); return 0; }
            try { Marshal.Copy(bytes, 0, pointer, bytes.Length); }
            finally { GlobalUnlock(memory); }
            return memory;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32.dll")] private static extern nint GetClipboardOwner();
    [DllImport("user32.dll", EntryPoint = "GetClipboardSequenceNumber")] private static extern uint GetSystemVersion();
    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern nint SetClipboardData(uint format, nint data);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint memory);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint memory);
}
