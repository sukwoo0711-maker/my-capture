using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyCapture.App.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;

namespace MyCapture.App.Diagnostics;

/// <summary>
/// Options of the resident memory and responsiveness probe (<c>--selftest-resident &lt;output&gt;</c>):
/// the whole resident app runs against an isolated data root under the output folder, beside any
/// normal instance, and a script drives its own capture, card, editor, library, OCR and pin paths.
/// </summary>
/// <remarks>
/// The probe never registers global shortcuts, never writes the Run key, never checks for updates,
/// never imports the legacy library and never writes the clipboard (the clipboard writer is replaced
/// before any product code runs). Selection frames are synthetic, at the virtual desktop's size.
/// The one step that reaches outside the data root is the large library delete
/// (<see cref="ResidentProbeLibraryDelete"/>): its synthetic captures pass through the user's Recycle
/// Bin and its Undo brings them all back, leaving there only the deletion's retired journal folder,
/// as every Undo in the app does. The probe never empties the Recycle Bin.
/// Ordinary modes retain native one-pixel/metadata prewarm. The explicit long-run preflight also
/// substitutes those input boundaries before shell startup; it does not measure native acquisition.
/// </remarks>
internal sealed class ResidentProbeOptions
{
    internal const string CommandLineSwitch = "--selftest-resident";
    internal const string ScenarioSwitch = "--resident-scenarios";
    internal const string QuickSwitch = "--resident-quick";
    internal const string AuditSwitch = "--resident-audit";
    internal const string NoIndexingSwitch = "--resident-no-indexing";
    internal const string SoftwareRenderSwitch = "--resident-software-render";
    internal const string VariantSwitch = "--resident-variant";

    /// <summary>
    /// Diagnostic variants (<c>--resident-variant a,b</c>), each removing one suspected owner of retained
    /// memory or time so a differential run shows what it costs: <c>no-overlay-prewarm</c>,
    /// <c>no-editor-prewarm</c>, <c>no-library-prewarm</c>, <c>no-engine-prewarm</c>, <c>no-flight</c> (no lifted capture flying into
    /// the card), <c>no-flight-spare</c> (each lift makes its own window), <c>no-copy-wait</c> (the card
    /// shows on the turn after the lift, before the copy reports), <c>frame-cached</c> (synthetic
    /// frames built like the real grab, BitmapSource.Create Bgr32, instead of a frozen WriteableBitmap),
    /// <c>no-reader-prewarm</c> (skip production reader prewarm).
    /// The old <c>prewarm-readers</c> flag is accepted as a no-op since warming is now the default;
    /// <c>no-reader-prewarm</c> wins when both are supplied. <c>legacy-capture-settle</c>,
    /// <c>no-idle-gc</c>, <c>legacy-flight-bounds</c> and <c>no-private-working-set</c> isolate the
    /// corresponding performance changes. <c>selector-breakdown</c> adds dispatcher tracing; the WPF
    /// path also blocks on a render-thread flush before selection. <c>receipt-breakdown</c> records receipt marks.
    /// <c>legacy-guide-write</c> restores immediate idle guide writes; <c>selector-show-owned</c> omits
    /// the native chrome show restack.
    /// These diagnostic variants change workload or timing and are never used for the release table.
    /// </summary>
    internal static readonly string[] KnownVariants =
        ["no-overlay-prewarm", "no-editor-prewarm", "no-library-prewarm", "no-engine-prewarm", "no-flight", "no-flight-spare", "no-copy-wait",
         "frame-cached", "sw-selector", "sw-card", "sw-flight", "sw-editor", "prewarm-selector-hwnd", "prewarm-readers",
         "no-reader-prewarm", "legacy-capture-settle", "no-idle-gc", "legacy-flight-bounds", "no-private-working-set",
         "selector-breakdown", "receipt-breakdown", "no-key-panel", "selector-native-dib", "selector-wpf",
         "selector-chrome-fresh", "selector-chrome-parallel", "selector-chrome-dib", "selector-elements",
         "selector-freeform", "selector-freeform-once",
         "legacy-guide-write", "selector-show-owned",
         "sw-pin", "sw-pin-aux", "sw-pin-idle", "pin-scale-linear", "pin-opaque", "pin-150", "pin-native",
         "pin-native-full", "pin-light", "pin-switch", "pin-zoom", "pin-hold-whole", "pin-move-live", "pin-reopen",
         "pin-zoom-motion", "pin-motion-small", "pin-motion-once", "pin-motion-83", "pin-motion-167", "pin-motion-trace"];

    /// <summary>
    /// The release table's steps, in order. The large library delete runs last: the captures it adds
    /// stay in the probe's library, and no earlier step is measured with them.
    /// </summary>
    internal static readonly string[] AllScenarios =
        ["capture", "editor-4k", "capture-30", "library", "ocr", "pins-10", ResidentProbeLibraryDelete.Scenario];

    internal ResidentProbeOptions(string output, IReadOnlyList<string> scenarios, bool quick, bool audit,
        IReadOnlySet<string>? variants = null)
    {
        Output = output;
        Scenarios = scenarios;
        Quick = quick;
        Audit = audit;
        if (variants is not null) Variants = variants;
    }

    /// <summary>
    /// Diagnostic only: after each step's natural samples, a forced full collection and a list of the
    /// step's windows and images still reachable. Changes every later natural sample, so the
    /// release table never uses it.
    /// </summary>
    internal bool Audit { get; }

    /// <summary>Diagnostic only: the library's automatic OCR indexing never starts.</summary>
    internal bool SkipIndexing { get; private init; }

    /// <summary>Diagnostic only: WPF renders in software, to tell render-device memory from the app's own.</summary>
    internal bool SoftwareRender { get; private init; }

    /// <summary>Diagnostic only: the differential variants of <see cref="KnownVariants"/> this run applies.</summary>
    internal IReadOnlySet<string> Variants { get; private init; } = new HashSet<string>();

    internal bool Has(string variant) => Variants.Contains(variant);

    /// <summary>The native selector is the product default; WPF remains an explicit diagnostic route.</summary>
    internal static bool UsesNativeSelector(IReadOnlySet<string> variants) => !variants.Contains("selector-wpf");

    internal static NativeSelectorChromeStrategy GetSelectorChromeStrategy(IReadOnlySet<string> variants) =>
        variants.Contains("selector-chrome-fresh") ? NativeSelectorChromeStrategy.Fresh
        : variants.Contains("selector-chrome-parallel") ? NativeSelectorChromeStrategy.Parallel
        : variants.Contains("selector-chrome-dib") ? NativeSelectorChromeStrategy.Dib : NativeSelectorChromeStrategy.Retained;

    internal string Output { get; }

    internal string DataRoot => DiagnosticOutputPaths.Child(Output, "profile");

    /// <summary>Appended to the single-instance names so the probe never meets a normal instance.</summary>
    internal string InstanceSuffix { get; } = ".ResidentProbe." + Guid.NewGuid().ToString("N");

    internal IReadOnlyList<string> Scenarios { get; }

    /// <summary>Short settle windows for development; the release table always uses the full ones.</summary>
    internal bool Quick { get; }

    internal int? LibraryFirstPageCount { get; private init; }

    internal bool LibraryFirstPage => LibraryFirstPageCount is not null;

    internal bool LongRun => ResidentLongRunContract.IsRequested(Scenarios);

    internal bool LongRunPreflight => Scenarios.Count == 1 &&
        string.Equals(Scenarios[0], ResidentLongRunContract.PreflightScenario, StringComparison.OrdinalIgnoreCase);

    internal int[] SettleSeconds => Quick ? [0, 2, 4] : [0, 10, 30];

    internal int[] StartSeconds => Quick ? [0, 2, 4] : [0, 10, 30, 60];

    internal static ResidentProbeOptions? TryParse(string[] args)
    {
        int index = Array.FindIndex(args, argument => string.Equals(argument, CommandLineSwitch, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return null;
        string output = index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal)
            ? args[index + 1]
            : Path.Combine(Path.GetTempPath(), "mycapture-resident-probe-" + Guid.NewGuid().ToString("N"));
        int scenarioIndex = Array.FindIndex(args, argument => string.Equals(argument, ScenarioSwitch, StringComparison.OrdinalIgnoreCase));
        string[] scenarios = scenarioIndex >= 0 && scenarioIndex + 1 < args.Length
            ? args[scenarioIndex + 1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : AllScenarios;
        bool quick = Array.Exists(args, argument => string.Equals(argument, QuickSwitch, StringComparison.OrdinalIgnoreCase));
        bool audit = Array.Exists(args, argument => string.Equals(argument, AuditSwitch, StringComparison.OrdinalIgnoreCase));
        IReadOnlySet<string> variants = ReadVariants(args);
        ResidentLongRunContract.ValidateOptions(scenarios, quick, audit, variants,
            Array.Exists(args, argument => string.Equals(argument, NoIndexingSwitch, StringComparison.OrdinalIgnoreCase)),
            Array.Exists(args, argument => string.Equals(argument, SoftwareRenderSwitch, StringComparison.OrdinalIgnoreCase)));
        int? libraryCount = GalleryFirstPageProbe.ValidateOptions(scenarios, quick, audit, variants,
            Array.Exists(args, argument => string.Equals(argument, NoIndexingSwitch, StringComparison.OrdinalIgnoreCase)),
            Array.Exists(args, argument => string.Equals(argument, SoftwareRenderSwitch, StringComparison.OrdinalIgnoreCase)), args);
        return new ResidentProbeOptions(DiagnosticOutputPaths.Create(output), scenarios, quick, audit)
        {
            LibraryFirstPageCount = libraryCount,
            Variants = variants,
            SkipIndexing = Array.Exists(args, argument => string.Equals(argument, NoIndexingSwitch, StringComparison.OrdinalIgnoreCase)),
            SoftwareRender = Array.Exists(args, argument => string.Equals(argument, SoftwareRenderSwitch, StringComparison.OrdinalIgnoreCase)),
        };
    }

    /// <summary>Pure option validation, before creating the diagnostic output directory.</summary>
    internal static IReadOnlySet<string> ReadVariants(string[] args)
    {
        int variantIndex = Array.FindIndex(args, argument => string.Equals(argument, VariantSwitch, StringComparison.OrdinalIgnoreCase));
        var variants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (variantIndex >= 0 && variantIndex + 1 < args.Length)
        {
            foreach (string variant in args[variantIndex + 1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!KnownVariants.Contains(variant, StringComparer.OrdinalIgnoreCase))
                    throw new ArgumentException("Unknown resident probe variant: " + variant);
                variants.Add(variant);
            }
        }
        int chromeVariants = variants.Count(variant => variant.StartsWith("selector-chrome-", StringComparison.OrdinalIgnoreCase));
        if (variants.Contains("selector-wpf") && (variants.Contains("selector-native-dib") || chromeVariants != 0))
            throw new ArgumentException("Choose selector-wpf or a native selector variant, not both.");
        if (variants.Contains("selector-wpf") && variants.Contains("selector-show-owned"))
            throw new ArgumentException("Native selector experiments cannot be combined with selector-wpf.");
        if (chromeVariants > 1 || (chromeVariants != 0 && !variants.Contains("selector-native-dib")))
            throw new ArgumentException("Choose one chrome strategy together with selector-native-dib.");
        if (variants.Contains("selector-freeform") && variants.Contains("selector-freeform-once"))
            throw new ArgumentException("Choose every-capture or first-capture freeform measurement, not both.");
        if (variants.Contains("pin-native") && variants.Overlaps(
            ["pin-opaque", "pin-scale-linear", "sw-pin", "sw-pin-aux", "sw-pin-idle", "pin-light"]))
            throw new ArgumentException("pin-native uses its own CPU renderer; choose it without a WPF pin renderer variant.");
        if (variants.Contains("pin-light") && variants.Overlaps(["pin-opaque", "pin-scale-linear", "sw-pin", "sw-pin-idle"]))
            throw new ArgumentException("pin-light opens picture pins through the product's native host; choose it without a WPF pin renderer variant.");
        if (variants.Contains("pin-switch") && variants.Overlaps(
            ["pin-native", "pin-light", "pin-opaque", "pin-scale-linear", "sw-pin", "sw-pin-idle", "pin-150"]))
            throw new ArgumentException("pin-switch is its own check of the lightweight pin's switch; choose it alone.");
        if (variants.Contains("pin-zoom") && variants.Overlaps(
            ["pin-native", "pin-native-full", "pin-light", "pin-switch", "pin-opaque", "pin-scale-linear", "sw-pin", "sw-pin-idle", "pin-150"]))
            throw new ArgumentException("pin-zoom is its own zoom and move measurement of one lightweight pin; choose it alone (with pin-hold-whole or pin-move-live).");
        if ((variants.Contains("pin-hold-whole") || variants.Contains("pin-move-live")) && !variants.Contains("pin-zoom"))
            throw new ArgumentException("pin-hold-whole and pin-move-live change what pin-zoom measures; choose them together with pin-zoom.");
        if (variants.Contains("pin-reopen") && !variants.Contains("pin-light"))
            throw new ArgumentException("pin-reopen closes and reopens pin-light's pins; choose it together with pin-light.");
        if (variants.Contains("pin-native-full") && !variants.Contains("pin-native"))
            throw new ArgumentException("pin-native-full selects pin-native's whole-surface live frames; choose it together with pin-native.");
        return variants;
    }
}

/// <summary>Synthetic desktop pixels with the native back-buffer ownership of a real screen grab.</summary>
internal static class ResidentProbeImages
{
    internal static FrozenFrame DesktopFrame(RectD screenBounds, int seed, bool cached = false)
    {
        int width = Math.Max(1, (int)screenBounds.Width), height = Math.Max(1, (int)screenBounds.Height);
        return new FrozenFrame(cached ? CachedPattern(width, height, seed) : Pattern(width, height, seed), screenBounds, null, 0);
    }

    /// <summary>
    /// The same pixels built the way the real grab builds its frame (ScreenCaptureEngine.FromTopDownBgrx):
    /// rows in native memory copied once by BitmapSource.Create into a frozen Bgr32 bitmap, with no
    /// WriteableBitmap and no dispatcher on the worker thread.
    /// </summary>
    internal static BitmapSource CachedPattern(int width, int height, int seed)
    {
        int stride = width * 4;
        byte[] row = new byte[stride];
        IntPtr bits = Marshal.AllocHGlobal(checked(stride * height));
        try
        {
            int band = -1;
            for (int y = 0; y < height; y++)
            {
                if (y / 8 != band)
                {
                    band = y / 8;
                    for (int x = 0; x < width; x++)
                    {
                        row[x * 4] = (byte)(70 + (x / 24 + y / 24 + seed) % 150);
                        row[x * 4 + 1] = (byte)(90 + (x / 48 + seed) % 120);
                        row[x * 4 + 2] = (byte)(120 + (y / 40) % 110);
                        row[x * 4 + 3] = 255;
                    }
                }
                Marshal.Copy(row, 0, IntPtr.Add(bits, y * stride), stride);
            }
            BitmapSource bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, bits, stride * height, stride);
            bitmap.Freeze();
            return bitmap;
        }
        finally { Marshal.FreeHGlobal(bits); }
    }

    internal static BitmapSource Pattern(int width, int height, int seed)
    {
        int stride = width * 4;
        byte[] row = new byte[stride];
        var image = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        image.Lock();
        try
        {
            int band = -1;
            for (int y = 0; y < height; y++)
            {
                if (y / 8 != band)
                {
                    band = y / 8;
                    for (int x = 0; x < width; x++)
                    {
                        row[x * 4] = (byte)(70 + (x / 24 + y / 24 + seed) % 150);
                        row[x * 4 + 1] = (byte)(90 + (x / 48 + seed) % 120);
                        row[x * 4 + 2] = (byte)(120 + (y / 40) % 110);
                        row[x * 4 + 3] = 255;
                    }
                }
                Marshal.Copy(row, 0, IntPtr.Add(image.BackBuffer, y * image.BackBufferStride), stride);
            }
            image.AddDirtyRect(new Int32Rect(0, 0, width, height));
        }
        finally { image.Unlock(); }
        image.Freeze();
        return image;
    }

    /// <summary>Dark text on white, the shape of a document or code capture, for OCR and text pins.</summary>
    internal static BitmapSource Text(int width, int height, string[] lines)
    {
        var visual = new DrawingVisual();
        using (DrawingContext context = visual.RenderOpen())
        {
            context.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            var typeface = new Typeface("Segoe UI");
            for (int index = 0; index < lines.Length; index++)
            {
                var text = new FormattedText(lines[index], CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    typeface, 28, Brushes.Black, 1.0);
                context.DrawText(text, new Point(24, 24 + index * 42));
            }
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }
}

/// <summary>
/// Process counters at fixed points of the probe script, the UI thread's input-priority round trip
/// while idle, and the named timings of the responsiveness paths.
/// </summary>
internal sealed partial class ResidentProbeRecorder : IDisposable
{
    private readonly ResidentProbeOptions _options;
    private readonly Dispatcher _dispatcher;
    private readonly Process _process = Process.GetCurrentProcess();
    private readonly ResidentProbeWorkingSet _workingSet = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _gate = new();
    private readonly List<double> _latency = [];
    private readonly System.Threading.Timer _latencyTimer;
    private readonly List<Row> _rows = [];
    private readonly List<Timing> _timings = [];
    private readonly List<string> _failures = [];
    private readonly List<string> _notes = [];
    private readonly SortedDictionary<string, object?> _machineState = new(StringComparer.Ordinal);
    private readonly List<(string Step, string Kind, WeakReference Reference)> _tracked = [];
    private readonly List<ResidentProbeMemoryMap.Snapshot> _audits = [];
    private readonly List<Breakdown> _breakdowns = [];
    private readonly List<ReceiptBreakdown> _receiptBreakdowns = [];
    private TimeSpan _lastCpu;
    private double _lastWallMs;
    private int _pending;

    internal ResidentProbeRecorder(ResidentProbeOptions options, Dispatcher dispatcher)
    {
        _options = options;
        _dispatcher = dispatcher;
        _process.Refresh();
        _lastCpu = _process.TotalProcessorTime;
        _lastWallMs = _clock.Elapsed.TotalMilliseconds;
        // One input-priority round trip every 100 ms, never more than one outstanding: the delay a
        // key press would meet on the UI thread at that moment.
        _latencyTimer = new System.Threading.Timer(_ => PostLatencyProbe(), null, 100, 100);
    }

    internal sealed record Row(string Step, int AtSeconds, double ElapsedSeconds, double WorkingSetMb, double PrivateMb,
        double ManagedMb, double GcHeapMb, double GcCommittedMb, int GdiHandles, int UserHandles, int Handles, int Threads,
        double CpuPercent, double UiP95Ms, double UiMaxMs, int UiSamples, int Gen0, int Gen1, int Gen2, string? Detail)
    {
        public double? PrivateWorkingSetMb { get; init; }
        public string? PrivateWorkingSetError { get; init; }
    }

    internal sealed record Timing(string Name, double Milliseconds);

    internal sealed record Mark(string Name, double Milliseconds, int Thread);

    internal sealed record ReceiptBreakdown(string Name, int Index, double CardMs,
        int Gen0, int Gen1, int Gen2, IReadOnlyList<Mark> Marks);

    internal void AddReceiptBreakdown(ReceiptBreakdown breakdown)
    {
        lock (_gate) _receiptBreakdowns.Add(breakdown);
    }

    /// <summary>One shortcut → selector run: its <see cref="SelectorTimeline"/> marks from the handler call.</summary>
    internal sealed record Breakdown(string Name, int Index, double SelectorMs, double SinceLastDismissalMs,
        IReadOnlyList<Mark> Marks)
    {
        public double? RenderThreadCompleteMs { get; init; }
        public string? RenderThreadCompleteError { get; init; }
        public string Backend { get; init; } = "wpf";
        public double? ShortcutHandledMs { get; init; }
        public double? SourceFrameReadyMs { get; init; }
        public double? DisplayDibReadyMs { get; init; }
        public double? FirstFullFrameSubmittedMs { get; init; }
        public double? CompositorSyncMs { get; init; }
        public double? ChromeReadyMs { get; init; }
        public double? InputReadyMs { get; init; }
        public string? PresentationError { get; init; }
    }

    internal void AddBreakdown(Breakdown breakdown)
    {
        lock (_gate) _breakdowns.Add(breakdown);
    }

    private void PostLatencyProbe()
    {
        if (Interlocked.Exchange(ref _pending, 1) != 0) return;
        long posted = Stopwatch.GetTimestamp();
        try
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                double ms = Stopwatch.GetElapsedTime(posted).TotalMilliseconds;
                lock (_gate) _latency.Add(ms);
                Volatile.Write(ref _pending, 0);
            }));
        }
        catch (InvalidOperationException)
        {
            Volatile.Write(ref _pending, 0);
        }
    }

    internal void Time(string name, double milliseconds)
    {
        lock (_gate) _timings.Add(new Timing(name, milliseconds));
    }

    /// <summary>Remembers <paramref name="target"/> weakly for the forced-collection audit.</summary>
    internal void Track(string step, string kind, object? target)
    {
        if (target is null) return;
        lock (_gate) _tracked.Add((step, kind, new WeakReference(target)));
    }

    /// <summary>
    /// Diagnostic only (<see cref="ResidentProbeOptions.Audit"/>): a forced, compacting full collection,
    /// then the counters and every tracked window or image still reachable.
    /// </summary>
    internal async Task AuditAsync(string step, bool force = false)
    {
        if (!_options.Audit && !force) return;
        for (int pass = 0; pass < 2; pass++)
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            await Task.Delay(500);
        }
        string[] alive;
        lock (_gate) alive = _tracked.Where(item => item.Reference.IsAlive).Select(item => item.Step + ":" + item.Kind).ToArray();
        Sample(step + " after forced GC", -1, (alive.Length == 0 ? "nothing tracked alive" : "alive: " + string.Join(", ", alive))
            + " | " + CommittedRegions());
        ResidentProbeMemoryMap.Snapshot map = ResidentProbeMemoryMap.Take(step);
        lock (_gate) _audits.Add(map);
        // What the managed heap gives back when asked to decommit everything it can (.NET 7+).
        long collectStarted = Stopwatch.GetTimestamp();
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        double collectMs = Stopwatch.GetElapsedTime(collectStarted).TotalMilliseconds;
        GCMemoryInfo aggressive = GC.GetGCMemoryInfo(GCKind.FullBlocking);
        double pauseMs = aggressive.PauseDurations.Length > 0 ? aggressive.PauseDurations[0].TotalMilliseconds : -1;
        GC.WaitForPendingFinalizers();
        await Task.Delay(500);
        Sample(step + " after aggressive GC", -2,
            string.Create(CultureInfo.InvariantCulture, $"GC.Collect(Aggressive) {collectMs:0.0} ms, pause {pauseMs:0.0} ms"));
        await Task.Delay(200);
    }

    /// <summary>
    /// Committed memory by kind (private, mapped, image) and the largest private allocations, from
    /// VirtualQuery: which native blocks a closed window left behind.
    /// </summary>
    internal static string CommittedRegions()
    {
        var allocations = new Dictionary<long, (long Committed, uint Type)>();
        long address = 0;
        int size = Marshal.SizeOf<MemoryBasicInformation>();
        while (VirtualQuery(new IntPtr(address), out MemoryBasicInformation info, (UIntPtr)size) != UIntPtr.Zero)
        {
            long regionSize = (long)info.RegionSize;
            if (info.State == 0x1000) // MEM_COMMIT
            {
                long key = info.AllocationBase.ToInt64();
                allocations.TryGetValue(key, out var current);
                allocations[key] = (current.Committed + regionSize, info.Type);
            }
            address = info.BaseAddress.ToInt64() + regionSize;
            if (address <= 0 || regionSize <= 0) break;
        }
        static string Mb(long bytes) => (bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture);
        long privateBytes = allocations.Values.Where(a => a.Type == 0x20000).Sum(a => a.Committed);
        long mapped = allocations.Values.Where(a => a.Type == 0x40000).Sum(a => a.Committed);
        long image = allocations.Values.Where(a => a.Type == 0x1000000).Sum(a => a.Committed);
        var large = allocations.Where(a => a.Value.Type == 0x20000).Select(a => a.Value.Committed).OrderDescending().ToArray();
        string buckets = string.Join(" ", new (long Min, string Name)[] { (16L << 20, ">=16MB"), (4L << 20, "4-16MB"), (1L << 20, "1-4MB"), (0, "<1MB") }
            .Select((bucket, index) =>
            {
                long upper = index == 0 ? long.MaxValue : new[] { long.MaxValue, 16L << 20, 4L << 20, 1L << 20 }[index];
                long[] inBucket = large.Where(value => value >= bucket.Min && value < upper).ToArray();
                return $"{bucket.Name}:{inBucket.Length}/{Mb(inBucket.Sum())}";
            }));
        return $"committed private {Mb(privateBytes)} mapped {Mb(mapped)} image {Mb(image)}; private allocations {buckets}; largest "
            + string.Join(",", large.Take(12).Select(Mb));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public UIntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll")]
    private static extern UIntPtr VirtualQuery(IntPtr address, out MemoryBasicInformation buffer, UIntPtr length);

    internal void Note(string note)
    {
        lock (_gate) _notes.Add(note);
    }

    /// <summary>
    /// A state of this PC that a step's times depend on and that the probe does not set, such as how
    /// much the Recycle Bin already holds before the library delete. The report writes it with the
    /// run's environment, so that runs are compared where it matches.
    /// </summary>
    internal void MachineState(string name, object? value)
    {
        lock (_gate) _machineState[name] = value;
    }

    internal void Fail(Exception error)
    {
        lock (_gate) _failures.Add(error.ToString());
    }

    /// <summary>Counters now. CPU and UI latency cover the interval since the previous sample.</summary>
    internal Row Sample(string step, int atSeconds, string? detail = null)
    {
        _process.Refresh();
        double wall = _clock.Elapsed.TotalMilliseconds;
        TimeSpan cpu = _process.TotalProcessorTime;
        double cpuPercent = wall > _lastWallMs
            ? (cpu - _lastCpu).TotalMilliseconds / (wall - _lastWallMs) / Environment.ProcessorCount * 100 : 0;
        _lastCpu = cpu;
        _lastWallMs = wall;
        double[] latency;
        lock (_gate)
        {
            latency = _latency.Order().ToArray();
            _latency.Clear();
        }
        GCMemoryInfo gc = GC.GetGCMemoryInfo();
        (long? privateWorkingSet, string? workingSetError) = _options.Has("no-private-working-set")
            ? (null, "Disabled by diagnostic variant")
            : _workingSet.Read(_process.Handle, _process.WorkingSet64);
        var row = new Row(step, atSeconds, wall / 1000, Mb(_process.WorkingSet64), Mb(_process.PrivateMemorySize64),
            Mb(GC.GetTotalMemory(false)), Mb(gc.HeapSizeBytes), Mb(gc.TotalCommittedBytes),
            (int)GetGuiResources(_process.Handle, 0), (int)GetGuiResources(_process.Handle, 1), _process.HandleCount,
            _process.Threads.Count, Math.Round(cpuPercent, 3),
            latency.Length == 0 ? 0 : Math.Round(latency[(int)Math.Floor((latency.Length - 1) * 0.95)], 2),
            latency.Length == 0 ? 0 : Math.Round(latency[^1], 2), latency.Length,
            GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), detail)
        {
            PrivateWorkingSetMb = privateWorkingSet is { } residentBytes ? Mb(residentBytes) : null,
            PrivateWorkingSetError = workingSetError,
        };
        lock (_gate) _rows.Add(row);
        return row;
    }

    /// <summary>Samples at each of <paramref name="seconds"/> after now, idling naturally between them.</summary>
    internal async Task SettleAsync(string step, int[] seconds, Func<string?>? detail = null)
    {
        var started = Stopwatch.StartNew();
        foreach (int at in seconds)
        {
            TimeSpan wait = TimeSpan.FromSeconds(at) - started.Elapsed;
            if (wait > TimeSpan.Zero) await Task.Delay(wait);
            Sample(step, at, detail?.Invoke());
            // Audit: the map as the step left it too, before the natural release of the next seconds.
            if (_options.Audit && at == 0 && step != "start")
            {
                ResidentProbeMemoryMap.Snapshot map = ResidentProbeMemoryMap.Take(step + " @0");
                lock (_gate) _audits.Add(map);
            }
        }
    }

    internal void Write()
    {
        _latencyTimer.Dispose();
        string build = typeof(ResidentProbeRecorder).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
        RectD desktop = MonitorEnumerator.GetVirtualDesktopBounds();
        object report;
        lock (_gate)
        {
            report = new
            {
                Utc = DateTimeOffset.UtcNow,
                Build = build,
                Os = Environment.OSVersion.ToString(),
                Runtime = RuntimeInformation.FrameworkDescription,
                LogicalProcessors = Environment.ProcessorCount,
                RenderingTier = RenderCapability.Tier >> 16,
                VirtualDesktop = $"{desktop.Width}x{desktop.Height}",
                Monitors = MonitorEnumerator.GetAll().Select(monitor =>
                    $"{monitor.Bounds.Width}x{monitor.Bounds.Height}@{monitor.Dpi}{(monitor.IsPrimary ? " primary" : "")}").ToArray(),
                MachineState = _machineState,
                _options.Quick,
                _options.Audit,
                Variants = _options.Variants.Order().ToArray(),
                _options.SoftwareRender,
                Scenarios = _options.Scenarios,
                Rows = _rows,
                Timings = _timings,
                Notes = _notes,
                Failures = _failures,
                Breakdowns = _breakdowns,
                ReceiptBreakdowns = _receiptBreakdowns,
                PinMemorySamples = _pinMemorySamples,
                PinMeasurements = _pinMeasurements,
                PinObservations = _pinObservations,
                MetricDefinitions = new
                {
                    PrivateWorkingSetMb = "QueryWorkingSet nonshared resident pages; null and PrivateWorkingSetError when unavailable",
                    SelectorMs = "Backend=wpf: first CompositionTarget.Rendering tick with selector frame attached; Backend=native-dib: full background BitBlt followed by GdiFlush; compare like endpoints separately",
                    RenderThreadCompleteMs = "Shortcut handler to diagnostic MediaContext.CompleteRender return after first Rendering; render-thread upper bound, not physical display latency",
                    ShortcutHandledMs = "Handler-entry timeline mark, relative to probe invocation",
                    SourceFrameReadyMs = "Frozen source ready on the acquisition worker, relative to probe invocation",
                    DisplayDibReadyMs = "Native display DIB copied and dimmed, relative to probe invocation; null for WPF",
                    FirstFullFrameSubmittedMs = "Native full-background WM_PAINT/BitBlt and GdiFlush completed; not physical display latency",
                    CompositorSyncMs = "Diagnostic DwmFlush after native background submission, before chrome construction/show; null on failure or WPF",
                    ChromeReadyMs = "Native: all small windows reported ContentRendered; WPF: selector ContentRendered",
                    InputReadyMs = "Native: first input dispatcher turn after background submission and activation attempt, before deferred chrome construction; WPF: ContentRendered handler completed",
                    ReceiptBreakdowns = "Opt-in receipt marks from selection to first card Rendering; Gen0/1/2 are collection-count deltas over that interval",
                },
                Audits = _audits,
            };
        }
        File.WriteAllText(DiagnosticOutputPaths.Child(_options.Output, "resident-probe.json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        var text = new StringBuilder();
        text.AppendLine(_failures.Count == 0 ? "RESULT: PASS (measurement only; read resident-probe.json)" : "RESULT: FAIL");
        foreach (string failure in _failures) text.AppendLine(failure);
        File.WriteAllText(DiagnosticOutputPaths.Child(_options.Output, "resident-probe-report.txt"), text.ToString());
    }

    internal bool Failed
    {
        get { lock (_gate) return _failures.Count > 0; }
    }

    public void Dispose()
    {
        _latencyTimer.Dispose();
        _process.Dispose();
    }

    private static double Mb(long bytes) => Math.Round(bytes / 1048576.0, 1);

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr process, uint flags);
}
