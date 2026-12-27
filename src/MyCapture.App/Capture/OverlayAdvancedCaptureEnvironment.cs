using System.Diagnostics;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;

namespace MyCapture.App.Capture;

/// <summary>Production binding for advanced capture platform and editor seams.</summary>
internal sealed class OverlayAdvancedCaptureEnvironment : IAdvancedCaptureEnvironment, ILiveScrollSurface
{
    private readonly CaptureOverlayCoordinator _coordinator;
    private readonly WindowTitleService _windowTitles;
    private readonly Func<bool> _includeCursor;
    // No capture waits for these reads, so a read that finds the previous capture's probe still
    // running waits for it within its own deadline instead of giving up at once.
    private readonly BrowserPageUrlService _pageUrls = new(waitForBusyProbe: true);
    private readonly WindowSourceService _windowSources = new(waitForBusyProbe: true);

    internal OverlayAdvancedCaptureEnvironment(
        CaptureOverlayCoordinator coordinator,
        WindowTitleService windowTitles,
        Func<bool> includeCursor)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _windowTitles = windowTitles ?? throw new ArgumentNullException(nameof(windowTitles));
        _includeCursor = includeCursor ?? throw new ArgumentNullException(nameof(includeCursor));
    }

    public FrozenFrame CaptureMonitorUnderCursor()
    {
        MonitorInfo monitor = MonitorEnumerator.GetFromCursor();
        return _coordinator.Engine.CaptureMonitor(monitor, _includeCursor());
    }

    public FrozenFrame CaptureScreenRegion(RectD screenBounds)
    {
        RectD requested = screenBounds.Normalized().ToPixelBounds();
        RectD effective = Intersect(requested, MonitorEnumerator.GetVirtualDesktopBounds().ToPixelBounds());
        if (effective.IsEmpty)
        {
            throw new InvalidOperationException("The requested capture rectangle is outside the virtual desktop.");
        }

        var stopwatch = Stopwatch.StartNew();
        BitmapSource bitmap = _coordinator.Engine.CaptureRegion(effective, _includeCursor());
        stopwatch.Stop();

        MonitorInfo? singleMonitor = MonitorEnumerator.GetAll().FirstOrDefault(
            monitor => Contains(monitor.Bounds.ToPixelBounds(), effective));
        return new FrozenFrame(bitmap, effective, singleMonitor, stopwatch.Elapsed.TotalMilliseconds);
    }

    // The pointer stays in place while the page moves, so a tall picture of the page never shows it.
    public BitmapSource CaptureRegion(RectD screenBounds) =>
        _coordinator.Engine.CaptureRegion(screenBounds, includeCursor: false);

    public int WheelLines => System.Windows.SystemParameters.WheelScrollLines;

    public double? ScaleAt(RectD screenBounds) => _coordinator.MonitorShowing(screenBounds)?.ScaleFactor;

    public Dispatcher ScrollDispatcher { get; } = System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
    public ScrollPixelReader ScrollPixels { get; } = new();

    public void CaptureScrollSample(RectD bounds, byte[] pixels, int stride) =>
        _coordinator.Engine.CaptureRegionInto(bounds, includeCursor: false, pixels, stride);

    public PointD CursorPosition => CursorLocator.GetPosition();

    public WindowUnderCursor? WindowAt(PointD screenPoint) => _windowTitles.ResolveAt(screenPoint);

    // Only asynchronous reads: the native UI Automation work runs on its own MTA thread under its own
    // deadline, and the capture that started it never waits for it.
    public async Task<BrowserDocumentSnapshot?> ReadSourceDocumentAsync(WindowUnderCursor? window)
    {
        if (window is null || window.Handle == IntPtr.Zero || window.ProcessId == 0) return null;
        IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot> documents = await _pageUrls.ReadAsync([
            new WindowCandidate(window.Handle, window.ScreenBounds, window.Title, ProcessId: window.ProcessId),
        ]).ConfigureAwait(false);
        return documents.GetValueOrDefault(window.Handle);
    }

    // Like the page read: the application and Explorer folder reads run on their own threads under
    // their own deadlines.
    public async Task<WindowSourceSnapshot?> ReadWindowSourceAsync(WindowUnderCursor? window)
    {
        if (window is null || window.Handle == IntPtr.Zero || window.ProcessId == 0) return null;
        IReadOnlyDictionary<IntPtr, WindowSourceSnapshot> sources = await _windowSources.ReadAsync([
            new WindowCandidate(window.Handle, window.ScreenBounds, window.Title, ProcessId: window.ProcessId),
        ]).ConfigureAwait(false);
        return sources.GetValueOrDefault(window.Handle);
    }

    public async Task<string> ReadEditorDocumentAsync(WindowUnderCursor window, CaptureSourceDetails source)
    {
        if (window.Handle == IntPtr.Zero || window.ProcessId == 0) return string.Empty;
        IReadOnlyDictionary<IntPtr, string> documents = await _windowSources.ReadEditorDocumentsAsync([
            new WindowCandidate(window.Handle, window.ScreenBounds, window.Title, ProcessId: window.ProcessId) { Source = source },
        ]).ConfigureAwait(false);
        return documents.GetValueOrDefault(window.Handle) ?? string.Empty;
    }

    public RectD? ResolveRepeatRegion(RegionHistoryEntry entry) =>
        ResolveRegion(entry, MonitorEnumerator.GetAll(), MonitorEnumerator.GetVirtualDesktopBounds());

    /// <summary>Where an earlier region lies on the given monitors now, or null when its monitor is gone.</summary>
    internal static RectD? ResolveRegion(RegionHistoryEntry entry, IReadOnlyList<MonitorInfo> monitors, RectD desktop)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (string.IsNullOrWhiteSpace(entry.MonitorDeviceName))
        {
            RectD legacy = Intersect(entry.ScreenRegion.ToPixelBounds(), desktop);
            return legacy.IsEmpty ? null : legacy;
        }

        MonitorInfo? current = monitors.FirstOrDefault(monitor =>
            string.Equals(
                monitor.DeviceName,
                entry.MonitorDeviceName,
                StringComparison.OrdinalIgnoreCase));
        return current is null
            ? null
            : entry.ResolveForMonitor(current.Bounds, current.Dpi);
    }

    public bool CanOpenEditor => _coordinator.CanAcceptSelection;

    public bool OpenEditor(AdvancedSelection selection) =>
        _coordinator.StartWithSelection(
            selection.Frame,
            selection.Region,
            selection.SourceTitle,
            selection.RecordForRepeat,
            selection.SourcePageUrl,
            selection.SourceDetails,
            selection.PendingSource,
            preserveEditor: true);

    private static bool Contains(RectD outer, RectD inner) =>
        inner.Left >= outer.Left
        && inner.Top >= outer.Top
        && inner.Right <= outer.Right
        && inner.Bottom <= outer.Bottom;

    private static RectD Intersect(RectD a, RectD b)
    {
        double left = Math.Max(a.Left, b.Left);
        double top = Math.Max(a.Top, b.Top);
        double right = Math.Min(a.Right, b.Right);
        double bottom = Math.Min(a.Bottom, b.Bottom);
        return right > left && bottom > top
            ? new RectD(left, top, right - left, bottom - top).ToPixelBounds()
            : RectD.Empty;
    }
}
