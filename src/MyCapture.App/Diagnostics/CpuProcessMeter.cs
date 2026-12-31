using System.Runtime.InteropServices;

namespace MyCapture.App.Diagnostics;

/// <summary>
/// A short-lived, read-only process counter. Use one local Windows snapshot per sample,
/// without opening handles to other apps, inspecting command lines, or storing their names.
/// The app's own counter and the machine total are independent of this optional ranking.
/// </summary>
internal sealed partial class CpuProcessMeter
{
    private const int SystemProcessInformation = 5;
    private const int InfoLengthMismatch = unchecked((int)0xC0000004);
    private const int MaxBytes = 32 * 1024 * 1024;
    private byte[] _buffer = new byte[1024 * 1024];
    private readonly CpuProcessRanking _ranking = new(Environment.ProcessId);
    private bool _unavailable;

    internal CpuProcessRanking? Ranking => _unavailable ? null : _ranking;

    // Prefix of SYSTEM_PROCESS_INFORMATION through InheritedFromUniqueProcessId on Windows 10/11.
    // Only this prefix is read. NextEntryOffset skips the variable-size thread data.
    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public uint NextEntryOffset, NumberOfThreads;
        public long WorkingSetPrivateSize, HardFaultsAndThreadCount, CycleTime;
        public long CreateTime, UserTime, KernelTime;
        public ushort NameBytes, NameCapacity;
        public nint NameBuffer;
        public int BasePriority;
        public nint ProcessId, ParentId;
    }

    [LibraryImport("ntdll.dll")]
    private static partial int NtQuerySystemInformation(int infoClass, nint buffer, int capacity, out int used);

    internal void Sample()
    {
        if (_unavailable) return;
        try { _unavailable = !TrySample(); }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException
            or BadImageFormatException or InvalidOperationException)
        {
            _unavailable = true;
        }
        finally { Array.Clear(_buffer); }
    }

    private unsafe bool TrySample()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            int size;
            fixed (byte* buffer = _buffer)
            {
                int status = NtQuerySystemInformation(SystemProcessInformation, (nint)buffer, _buffer.Length, out size);
                if (status == 0)
                    return size > 0 && size <= _buffer.Length && Parse(_buffer.AsSpan(0, size), (nint)buffer);
                if (status != InfoLengthMismatch || size < 0 || size > MaxBytes || _buffer.Length == MaxBytes)
                    return false;
            }
            Array.Clear(_buffer);
            _buffer = new byte[Math.Min(MaxBytes, Math.Max(size + 65536, _buffer.Length * 2))];
        }
        return false;
    }

    private bool Parse(ReadOnlySpan<byte> data, nint start)
    {
        int count = 0;
        bool hasSelf = false;
        int headerSize = Marshal.SizeOf<Header>();
        while (MemoryMarshal.TryRead(data, out Header row))
        {
            uint next = row.NextEntryOffset;
            if (next != 0 && (next % IntPtr.Size != 0 || next < headerSize || next > data.Length - headerSize))
                return false;
            if (row.ProcessId != 0) // idle time is not a running process
            {
                if (row.ProcessId < 0 || row.KernelTime < 0 || row.UserTime < 0 || row.UserTime > long.MaxValue - row.KernelTime)
                    return false;
                count++;
                hasSelf |= row.ProcessId == Environment.ProcessId;
                // Never dereference a native name pointer. Bound the UTF-16 view to this record.
                int length = next == 0 ? data.Length : (int)next;
                nuint offset = (nuint)(row.NameBuffer - start);
                ReadOnlySpan<char> name = offset >= (nuint)headerSize && offset % 2 == 0 &&
                    row.NameBytes <= row.NameCapacity && row.NameBytes <= 512 && row.NameBytes % 2 == 0 &&
                    row.NameBytes <= length && offset <= (nuint)(length - row.NameBytes)
                    ? MemoryMarshal.Cast<byte, char>(data.Slice((int)offset, row.NameBytes)) : [];
                _ranking.Observe(row.ProcessId, row.CreateTime, row.KernelTime + row.UserTime, row.KernelTime, name,
                    row.ParentId);
            }
            if (next == 0)
            {
                if (!hasSelf) return false;
                _ranking.EndSnapshot(count);
                return true;
            }
            data = data[(int)next..];
            start += (int)next;
        }
        return false;
    }
}

/// <summary>Compare individual processes by CPU ticks over the same window, including ones that exit.</summary>
internal sealed class CpuProcessRanking(nint self)
{
    private readonly Dictionary<(nint Id, long Created), (long Cpu, long Kernel)> _baseline = [];
    private readonly long _start = DateTime.UtcNow.ToFileTimeUtc();
    private static readonly string[] PublicLabels =
    [
        "ffmpeg.exe", "ffprobe.exe", "python.exe", "pythonw.exe", "python3.exe",
        "chrome.exe", "msedge.exe", "msedgewebview2.exe", "firefox.exe", "dwm.exe",
        "explorer.exe", "svchost.exe", "SearchIndexer.exe", "MsMpEng.exe", "System",
    ];

    internal int Count { get; private set; }
    internal long TopTicks { get; private set; }
    internal long TopKernelTicks { get; private set; }
    internal string? TopLabel { get; private set; }
    private long _selfCreated, _topCreated;
    private nint _topParent;
    internal bool? TopIsChild => _selfCreated > 0 && _topParent > 0
        ? _topParent == self && _topCreated >= _selfCreated : null;

    internal void Observe(nint id, long created, long cpu, long kernel, ReadOnlySpan<char> name, nint parent = 0)
    {
        if (id == self) { _selfCreated = created; return; }
        if (id == 0 || created <= 0) return;
        var key = (id, created);
        if (!_baseline.TryGetValue(key, out var basis))
        {
            // Windows reports creation as a UTC FILETIME. A newly seen process that predates
            // the baseline may have been missed earlier. Never charge its lifetime to the window.
            basis = Count != 0 && created >= _start ? (0L, 0L) : (cpu, kernel);
            if (_baseline.Count < 65_536) _baseline.Add(key, basis);
            else throw new InvalidOperationException("Process sample limit exceeded.");
        }
        long spent = cpu - basis.Cpu, privileged = kernel - basis.Kernel;
        if (spent <= TopTicks || privileged < 0 || privileged > spent) return;
        TopTicks = spent;
        TopKernelTicks = privileged;
        _topCreated = created;
        _topParent = parent;
        TopLabel = null;
        foreach (string label in PublicLabels)
        {
            if (!name.Equals(label, StringComparison.OrdinalIgnoreCase)) continue;
            TopLabel = label;
            break;
        }
    }

    internal void EndSnapshot(int count) => Count = count;
}
