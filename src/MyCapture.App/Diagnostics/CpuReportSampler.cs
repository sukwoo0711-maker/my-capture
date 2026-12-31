using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;

namespace MyCapture.App.Diagnostics;

internal readonly record struct CpuTimes(long App, long Kernel, long? Ui, long? Idle, long? Machine);

/// <summary>Compute percentages from counter deltas, never from process lifetime or a nominal sample period.</summary>
internal sealed class CpuWindow
{
    private readonly CpuTimes _initial;
    private CpuTimes _last;
    private long _currentHighTicks;
    internal int Processors { get; }
    internal long HighTicks { get; private set; }
    internal long LongestHighTicks { get; private set; }
    internal int IndexingElevated { get; private set; }
    internal double? MaxUiDelayMs { get; private set; }

    internal CpuWindow(int processors, CpuTimes initial)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(processors);
        Processors = processors;
        _initial = _last = initial;
    }

    internal long AppTicks => _last.App - _initial.App;
    internal long KernelTicks => _last.Kernel - _initial.Kernel;
    internal long ElapsedTicks { get; private set; }
    internal double Average => Percent(AppTicks);
    internal double Peak { get; private set; }
    internal int Samples { get; private set; }
    internal int Elevated { get; private set; }
    internal int Delayed { get; private set; }
    internal int ActivitySamples { get; private set; }
    internal int Indexing { get; private set; }
    internal int Scrolling { get; private set; }
    internal int Recording { get; private set; }
    internal int Recognition { get; private set; }
    internal int Saving { get; private set; }
    internal int ReadingSource { get; private set; }
    internal int RecoveringEdits { get; private set; }
    internal double? Ui => _last.Ui - _initial.Ui is >= 0 and long ticks ? Percent(ticks) : null;
    internal double? UiShare => AppTicks > 0 && _last.Ui - _initial.Ui is >= 0 and long ticks && ticks <= AppTicks
        ? 100d * ticks / AppTicks : null;
    internal double? Machine => Processors <= 64 && _last.Machine - _initial.Machine is > 0 and long total &&
        _last.Idle - _initial.Idle is >= 0 and long idle && idle <= total ? 100d * (total - idle) / total : null;

    internal double Percent(long ticks) => Percent(ticks, ElapsedTicks);
    private double Percent(long ticks, long wall) => Math.Min(100, 100d * ticks / wall / Processors);

    internal void Add(long elapsedTicks, CpuTimes current, AppActivity? activity, double? uiDelayMs = null)
    {
        long wall = elapsedTicks - ElapsedTicks, cpu = current.App - _last.App;
        if (wall <= 0 || cpu < 0 || current.Kernel < _last.Kernel)
            throw new InvalidOperationException("CPU counters moved backwards.");
        double percent = Percent(cpu, wall);
        ElapsedTicks = elapsedTicks;
        _last = current;
        Samples++;
        Peak = Math.Max(Peak, percent);
        if (percent >= 10)
        {
            Elevated++;
            HighTicks += wall;
            _currentHighTicks += wall;
            LongestHighTicks = Math.Max(LongestHighTicks, _currentHighTicks);
        }
        else _currentHighTicks = 0;
        if (wall > TimeSpan.TicksPerSecond * 3 / 2) Delayed++;
        if (activity is not { } state) return;
        ActivitySamples++;
        if (uiDelayMs is { } delay && (MaxUiDelayMs is null || delay > MaxUiDelayMs)) MaxUiDelayMs = delay;
        if ((state & AppActivity.Indexing) != 0)
        {
            Indexing++;
            if (percent >= 10) IndexingElevated++;
        }
        if ((state & AppActivity.ScrollingCapture) != 0) Scrolling++;
        if ((state & AppActivity.RecordingSession) != 0) Recording++;
        if ((state & (AppActivity.TextCapture | AppActivity.RecognizingText)) != 0) Recognition++;
        if ((state & AppActivity.SavingCapture) != 0) Saving++;
        if ((state & AppActivity.ReadingSource) != 0) ReadingSource++;
        if ((state & AppActivity.RecoveringEdits) != 0) RecoveringEdits++;
    }
}

internal readonly record struct CpuResources(long? WorkingSet, long? PrivateBytes, int? ThreadCount,
    int? Handles, long Allocated, TimeSpan GcPause)
{
    internal TimeSpan? Uptime { get; init; }

    internal static CpuResources Read(Process process)
    {
        process.Refresh();
        // Even for our own process .NET reads the system-wide process list for these fields.
        // A restricted account must still get CPU times, GC counters and activity samples.
        var sample = new CpuResources(null, null, null, null, GC.GetTotalAllocatedBytes(precise: true),
            GC.GetTotalPauseDuration());
        try
        {
            sample = sample with { Uptime = DateTime.UtcNow - process.StartTime.ToUniversalTime() };
            return sample with
            {
                WorkingSet = process.WorkingSet64, PrivateBytes = process.PrivateMemorySize64,
                ThreadCount = process.Threads.Count, Handles = process.HandleCount,
            };
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception
            or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException)
        {
            return sample;
        }
    }
}

/// <summary>All work except the inexpensive activity read runs off the dispatcher, and only on request.</summary>
internal static partial class CpuReportSampler
{
    internal const int Seconds = 30;
    internal const AppActivity Observed = AppActivity.Indexing | AppActivity.ScrollingCapture |
        AppActivity.RecordingSession | AppActivity.TextCapture | AppActivity.RecognizingText |
        AppActivity.SavingCapture | AppActivity.ReadingSource | AppActivity.RecoveringEdits;

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("kernel32.dll")]
    private static partial uint GetActiveProcessorCount(ushort group);

    [LibraryImport("kernel32.dll")]
    private static partial int GetSystemTimes(out long idle, out long kernel, out long user);

    [LibraryImport("kernel32.dll")]
    private static partial SafeFileHandle OpenThread(uint access, int inherit, uint id);

    [LibraryImport("kernel32.dll")]
    private static partial int GetThreadTimes(SafeFileHandle thread, out long created, out long exited,
        out long kernel, out long user);

    [LibraryImport("kernel32.dll")]
    private static partial int GetProcessTimes(nint process, out long created, out long exited,
        out long kernel, out long user);

    private static CpuTimes Read(SafeFileHandle ui)
    {
        if (GetProcessTimes(-1, out _, out _, out long kernel, out long user) == 0)
            throw new InvalidOperationException("Process CPU time unavailable.");
        long? thread = !ui.IsInvalid && GetThreadTimes(ui, out _, out _, out long k, out long u) != 0 ? k + u : null;
        bool system = GetSystemTimes(out long idle, out long sk, out long su) != 0;
        return new(kernel + user, kernel, thread, system ? idle : null, system ? sk + su : null);
    }

    internal static Task<string> SaveAsync(Dispatcher dispatcher, Func<AppActivity> readActivity,
        bool shortcutsPaused, int pinCount, CancellationToken token, string? directory = null, int seconds = Seconds)
    {
        dispatcher.VerifyAccess();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(seconds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(seconds, Seconds);
        uint uiId = GetCurrentThreadId();
        return Task.Run(async () =>
        {
            // Let the menu close and the initial notification settle before the baseline.
            await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            int processors = (int)GetActiveProcessorCount(ushort.MaxValue);
            if (processors <= 0) throw new InvalidOperationException("Processor count unavailable.");
            using SafeFileHandle ui = OpenThread(0x0800 /* THREAD_QUERY_LIMITED_INFORMATION */, 0, uiId);
            var processes = new CpuProcessMeter();
            processes.Sample();
            using var currentProcess = Process.GetCurrentProcess();
            CpuResources before = CpuResources.Read(currentProcess);
            var window = new CpuWindow(processors, Read(ui));
            long start = Stopwatch.GetTimestamp();
            DispatcherOperation<(AppActivity State, double DelayMs)>? pending = null;
            try
            {
                for (int i = 0; i < seconds; i++)
                {
                    // A hung dispatcher cannot block the sampler or accumulate a backlog.
                    if (pending is null)
                    {
                        long queued = Stopwatch.GetTimestamp();
                        pending = dispatcher.InvokeAsync(() => (readActivity(), Stopwatch.GetElapsedTime(queued).TotalMilliseconds),
                            DispatcherPriority.Background, token);
                    }
                    await Task.Delay(1000, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    processes.Sample();
                    CpuTimes current = Read(ui);
                    (AppActivity State, double DelayMs)? observed = null;
                    if (pending.Task.IsCompleted)
                    {
                        if (pending.Task.IsCompletedSuccessfully) observed = pending.Task.Result;
                        else _ = pending.Task.Exception;
                        pending = null;
                    }
                    window.Add(Stopwatch.GetElapsedTime(start).Ticks, current, observed?.State, observed?.DelayMs);
                }
            }
            finally { pending?.Abort(); }
            string report = CpuReport.Format(window, processes.Ranking, before, CpuResources.Read(currentProcess),
                shortcutsPaused, pinCount);
            token.ThrowIfCancellationRequested();
            return CpuReport.Save(report, directory ?? CpuReport.DefaultDirectory);
        }, token);
    }
}
