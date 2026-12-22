using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;
using MyCapture.App.Capture;
using MyCapture.App.Diagnostics;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Recording;

namespace MyCapture.App;

/// <summary>
/// Opt-in resident probe scenario <c>selector-drag</c>: opens the real native selector on the synthetic
/// desktop frame and drags a selection through its own window procedure (WM_MOUSEMOVE sent to the
/// selector HWND), timing each pointer sample. The system cursor is never read or moved: the selector's
/// pointer reader is substituted, and nothing is injected into the input queue.
/// </summary>
public partial class App
{
    internal const string SelectorDragScenario = "selector-drag";
    private const int SelectorDragRounds = 4;

    private static class SelectorDragNative
    {
        [DllImport("user32.dll")] internal static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] internal static extern bool UpdateWindow(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
    }

    private readonly record struct SelectorDragStep(string Phase, double X, double Y);

    private static List<SelectorDragStep> SelectorDragPath(RectD desktop)
    {
        // Screen coordinates: grow on the first monitor, wiggle at the corner, cross to the right edge
        // of the virtual desktop (a second monitor when there is one), then shrink back.
        var steps = new List<SelectorDragStep>(360);
        double x = desktop.Left + 300, y = desktop.Top + 200;
        double right = desktop.Right - 40, bottom = desktop.Bottom - 40;
        for (int i = 0; i < 150; i++) { x = Math.Min(right, x + 14); y = Math.Min(bottom, y + 6); steps.Add(new("grow", x, y)); }
        for (int i = 0; i < 60; i++) steps.Add(new("wiggle", x + (i % 4 < 2 ? 2 : -1), y + (i % 3 == 0 ? 1 : -1)));
        double step = Math.Max(4, (right - x) / 60);
        for (int i = 0; i < 60; i++) { x = Math.Min(right, x + step); steps.Add(new("wide", x, y)); }
        for (int i = 0; i < 60; i++) { x = Math.Max(desktop.Left + 400, x - 50); y = Math.Max(desktop.Top + 260, y - 12); steps.Add(new("shrink", x, y)); }
        return steps;
    }

    private async Task ProbeSelectorDragAsync(ResidentProbeRecorder recorder, ResidentProbeOptions probe)
    {
        var csv = new StringBuilder("round,phase,index,handler_ms,paint_ms,ui_ms,render_ms,total_ms,alloc_bytes\n");
        var composedCsv = new StringBuilder("round,frame_ms,x,input_to_dwm_ms,behind_px\n");
        for (int round = 1; round <= SelectorDragRounds; round++)
        {
            _ = await ProbeShortcutToSelectorAsync(recorder, SelectorDragScenario);
            NativeCaptureOverlay native = _overlay?.NativeOverlayForProbe
                ?? throw new InvalidOperationException("The drag probe needs the native selector.");
            await ProbeWaitAsync(() => native.IsReady && native.IsChromeReady, 10_000, "drag probe selector ready");
            await Task.Delay(300);
            RectD desktop = native.ScreenBounds;
            List<SelectorDragStep> path = SelectorDragPath(desktop);
            PointD pointer = new(desktop.Left + 300, desktop.Top + 200);
            Func<PointD> read = native.ReadCursor;
            Func<PointD, bool> place = native.PlaceCursor;
            native.ReadCursor = () => pointer;
            native.PlaceCursor = _ => false;
            var totals = new List<double>(path.Count);
            var handlers = new List<double>(path.Count);
            long allocated = 0;
            int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
            try
            {
                // Pointer down through the same entry point as WM_LBUTTONDOWN, without SetCapture.
                native.BeginSelection(new PointD(pointer.X - desktop.Left, pointer.Y - desktop.Top));
                _ = SelectorDragNative.UpdateWindow(native.Handle);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                for (int index = 0; index < path.Count; index++)
                {
                    SelectorDragStep sample = path[index];
                    pointer = new PointD(sample.X, sample.Y);
                    long bytes = GC.GetAllocatedBytesForCurrentThread();
                    long began = Stopwatch.GetTimestamp();
                    _ = SelectorDragNative.SendMessage(native.Handle, 0x0200, new IntPtr(1), PackClient(pointer, desktop));
                    long handled = Stopwatch.GetTimestamp();
                    _ = SelectorDragNative.UpdateWindow(native.Handle);
                    long painted = Stopwatch.GetTimestamp();
                    long stepBytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
                    allocated += stepBytes;
                    // Layout and render submission of the WPF chrome (size readout, magnifier) queued by the move.
                    await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                    long ui = Stopwatch.GetTimestamp();
                    if (ProbeCompleteRender is { } completeRender && ProbeMediaContextFrom?.Invoke(null, [Dispatcher]) is { } context)
                        completeRender.Invoke(context, null);
                    long rendered = Stopwatch.GetTimestamp();
                    double Ms(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;
                    double total = Ms(began, rendered);
                    totals.Add(total);
                    handlers.Add(Ms(began, handled));
                    csv.Append(CultureInfo.InvariantCulture, $"{round},{sample.Phase},{index},{Ms(began, handled):0.000},{Ms(handled, painted):0.000},{Ms(painted, ui):0.000},{Ms(ui, rendered):0.000},{total:0.000},{stepBytes}\n");
                }
                await ProbeSelectorDragCompositionAsync(recorder, native, round, composedCsv);
            }
            finally
            {
                native.ReadCursor = read;
                native.PlaceCursor = place;
            }
            string label = $"{SelectorDragScenario} r{round}";
            recorder.Time($"{label}: move total p50", Percentile(totals, 0.5));
            recorder.Time($"{label}: move total p95", Percentile(totals, 0.95));
            recorder.Time($"{label}: move total max", totals.Max());
            recorder.Time($"{label}: move handler p50", Percentile(handlers, 0.5));
            recorder.Time($"{label}: move handler p95", Percentile(handlers, 0.95));
            recorder.Note($"{label}: {path.Count} moves, {allocated / 1024.0:0.0} KB allocated on the UI thread by handler+paint, "
                + $"GC {GC.CollectionCount(0) - gen0}/{GC.CollectionCount(1) - gen1}/{GC.CollectionCount(2) - gen2}");
            _overlay?.Cancel();
            await ProbeWaitAsync(() => _overlay?.IsActive != true, 10_000, "drag probe selector closed");
            await Task.Delay(500);
        }
        File.WriteAllText(DiagnosticOutputPaths.Child(probe.Output, "selector-drag-steps.csv"), csv.ToString());
        File.WriteAllText(DiagnosticOutputPaths.Child(probe.Output, "selector-drag-composed.csv"), composedCsv.ToString());
        recorder.Note("selector-drag: synthetic WM_MOUSEMOVE sent to the selector HWND with a substituted pointer reader; "
            + "total = handler + WM_PAINT + WPF chrome layout + render-thread completion, not DWM present or scan-out. "
            + "input → DWM = a pointer sample until DWM composed the first frame showing it: the part the app owns, "
            + "and the number to compare between builds. The distance in pixels adds the wait for the display.");
    }

    /// <summary>
    /// How old the corner on screen is. The pointer moves at 1000 Hz, like a fast mouse, while another
    /// thread reads one row of what DWM composed: its revealed edge tells which sample each frame shows.
    /// </summary>
    private static async Task ProbeSelectorDragCompositionAsync(ResidentProbeRecorder recorder, NativeCaptureOverlay native,
        int round, StringBuilder csv)
    {
        string label = $"{SelectorDragScenario} r{round}";
        RectD desktop = native.ScreenBounds;
        var anchor = new PointD(desktop.Left + 300, desktop.Top + 200);
        if (!WgcRegionCaptureSession.IsSupported() || native.ReadMonitors().FirstOrDefault(monitor => monitor.Bounds.Contains(anchor))?.Bounds
                is not { Width: >= 1200, Height: >= 800 } screen)
        {
            recorder.Note($"{label}: composed frames were not read (no capture support, or the first screen is too small).");
            return;
        }

        // The row crosses the selection below its readout and above the magnifier.
        int first = (int)anchor.X + 100, span = (int)screen.Right - 260 - first, y = (int)anchor.Y + 400;
        var row = new RectD(screen.Left, anchor.Y + 40, screen.Width, 1);
        byte[] dimmed = new byte[(int)screen.Width * 4], composed = new byte[dimmed.Length];
        int live = first;
        native.ReadCursor = () => new PointD(Volatile.Read(ref live), y);
        // The selector leaves itself out of screen captures. Here its own pixels are the measurement.
        _ = SelectorDragNative.SetWindowDisplayAffinity(native.Handle, 0);
        void Move(int x)
        {
            Volatile.Write(ref live, x);
            _ = SelectorDragNative.SendMessage(native.Handle, 0x0200, new IntPtr(1), PackClient(new PointD(x, y), desktop));
        }

        var samples = new List<SelectorDragLatency.Reading>(span);
        var frames = new List<SelectorDragLatency.Reading>(span);
        int? offset = await Task.Run(async () =>
        {
            using var session = WgcRegionCaptureSession.Create(row, includeCursor: false);
            int Edge()
            {
                session.CaptureInto(composed, composed.Length);
                return SelectorDragLatency.Edge(composed, dimmed);
            }

            // Everything right of the first corner is still dimmed: later rows are compared with this one.
            Move(first);
            await Task.Delay(200).ConfigureAwait(false);
            session.CaptureInto(dimmed, dimmed.Length);
            Move(first + 120);
            await Task.Delay(200).ConfigureAwait(false);
            int rest = Edge();
            if (rest < 0) return (int?)null;
            using var stop = new CancellationTokenSource();
            Task reader = Task.Factory.StartNew(() =>
            {
                for (int previous = rest; !stop.IsCancellationRequested;)
                {
                    int edge = Edge();
                    if (edge == previous) { Thread.SpinWait(100); continue; }
                    frames.Add(new(Stopwatch.GetTimestamp(), previous = edge));
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            // 2 px per millisecond to the right and back. A sample that waited for the window is not made up for.
            long began = Stopwatch.GetTimestamp();
            for (double sent = -1, now; (now = Stopwatch.GetElapsedTime(began).TotalMilliseconds) < span && !reader.IsCompleted;)
            {
                if (now - sent < 1) { Thread.SpinWait(20); continue; }
                sent = now;
                int x = first + (int)(now * 2 <= span ? now * 2 : (span - now) * 2);
                samples.Add(new(Stopwatch.GetTimestamp(), x));
                Move(x);
            }
            await Task.Delay(60).ConfigureAwait(false);
            await stop.CancelAsync().ConfigureAwait(false);
            await reader.ConfigureAwait(false);
            return first + 120 - rest;
        });
        List<SelectorDragLatency.Shown> shownSamples = offset is { } shift ? [.. SelectorDragLatency.Match(samples, frames, shift)] : [];
        if (shownSamples.Count == 0)
        {
            recorder.Note($"{label}: no composed frame showed the selection's edge.");
            return;
        }

        List<double> ages = [.. shownSamples.Select(match => match.AgeMs)];
        foreach (var match in shownSamples)
            csv.Append(CultureInfo.InvariantCulture, $"{round},{Stopwatch.GetElapsedTime(samples[0].At, match.At).TotalMilliseconds:0.000},{match.X},{match.AgeMs:0.000},{match.BehindPixels}\n");
        recorder.Time($"{label}: input → DWM p50", Percentile(ages, 0.5));
        recorder.Time($"{label}: input → DWM p95", Percentile(ages, 0.95));
        recorder.Note($"{label}: {ages.Count} composed frames of {samples.Count} samples; the pointer was "
            + $"{Percentile([.. shownSamples.Select(match => (double)match.BehindPixels)], 0.5):0} px ahead when a frame was read (reference only)");
    }

    private static IntPtr PackClient(PointD screen, RectD desktop)
    {
        int x = (int)(screen.X - desktop.Left) & 0xffff, y = (int)(screen.Y - desktop.Top) & 0xffff;
        return new IntPtr((y << 16) | x);
    }

    private static double Percentile(List<double> values, double fraction)
    {
        if (values.Count == 0) return double.NaN;
        var ordered = values.OrderBy(value => value).ToList();
        return ordered[Math.Max(0, (int)Math.Ceiling(fraction * ordered.Count) - 1)];
    }
}

/// <summary>Finds which pointer sample a composed frame of the drag probe shows, and how old it was by then.</summary>
internal static class SelectorDragLatency
{
    /// <summary>A pointer sample, or the revealed edge of a composed frame, with the time it was made or read.</summary>
    internal readonly record struct Reading(long At, int X);

    internal readonly record struct Shown(long At, int X, double AgeMs, int BehindPixels);

    /// <summary>The right end of the pixels of a composed BGRA row that differ from its dimmed state, or -1.</summary>
    internal static int Edge(ReadOnlySpan<byte> composed, ReadOnlySpan<byte> dimmed)
    {
        for (int i = Math.Min(composed.Length, dimmed.Length) - 4; i >= 0; i -= 4)
            for (int channel = i; channel < i + 3; channel++)
                if (Math.Abs(composed[channel] - dimmed[channel]) >= 8) return i / 4 + 1;
        return -1;
    }

    /// <param name="offset">From the revealed edge to the pointer, as measured at rest.</param>
    internal static IEnumerable<Shown> Match(IReadOnlyList<Reading> samples, IReadOnlyList<Reading> frames, int offset)
    {
        int newest = -1;
        foreach (Reading frame in frames)
        {
            while (newest + 1 < samples.Count && samples[newest + 1].At <= frame.At) newest++;
            int x = frame.X + offset;
            // The pointer comes back over the same places: the latest sample there is the one shown.
            for (int index = newest; index >= 0 && index > newest - 250; index--)
            {
                if (samples[index].X != x) continue;
                yield return new Shown(frame.At, x, Stopwatch.GetElapsedTime(samples[index].At, frame.At).TotalMilliseconds,
                    Math.Abs(samples[newest].X - x));
                break;
            }
        }
    }
}
