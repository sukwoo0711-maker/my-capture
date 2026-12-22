using System.Diagnostics;
using System.Text;
using MyCapture.Core.Capture;
using MyCapture.Platform.Interop;

namespace MyCapture.Platform.Capture;

/// <summary>
/// The sheet and cells an Excel window shows: read next to a capture's document, and shown again when the
/// source is opened. It only talks to windows that are already open, on its own background thread, and gives
/// up quietly, because the document itself is what a source promises.
/// </summary>
public static class ExcelDocumentPlace
{
    internal const string SheetWindowClass = "EXCEL7";
    private const string MainWindowClass = "XLMAIN";

    // Starting Excel and loading a large workbook takes seconds; later than this the user has moved on.
    private static readonly TimeSpan OpeningTime = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(300);
    private static readonly BoundedNativeProbe Probe = new(new SemaphoreSlim(1, 1), TimeSpan.FromSeconds(1),
        ApartmentState.STA, "MyCapture document place");
    private static int s_latest;

    internal enum Outcome { NotYet, Shown, Gone }

    /// <summary>
    /// Waits for the workbook the caller just opened and scrolls it to <paramref name="place"/>. A newer
    /// request replaces one that is still waiting. The selection and the workbook stay unchanged.
    /// </summary>
    public static Task ShowAsync(string path, string place) =>
        CaptureDocumentPlace.TryRead(place, out string sheet, out string cells)
            ? ShowAsync(cancellation => Show(path, sheet, cells, cancellation), OpeningTime, RetryDelay)
            : Task.CompletedTask;

    internal static async Task<Outcome> ShowAsync(Func<CancellationToken, Outcome> show, TimeSpan openingTime, TimeSpan retryDelay)
    {
        int request = Interlocked.Increment(ref s_latest);
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            Outcome outcome = await Probe.RunAsync(show, Outcome.NotYet).ConfigureAwait(false);
            if (outcome != Outcome.NotYet || Stopwatch.GetElapsedTime(started) >= openingTime) return outcome;
            await Task.Delay(retryDelay).ConfigureAwait(false);
            if (request != Volatile.Read(ref s_latest)) return Outcome.NotYet;
        }
    }

    /// <summary>The workbook an Excel window shows.</summary>
    internal static object Workbook(OfficeObjects office, object window) =>
        office.Get(office.Get(window, "ActiveSheet"), "Parent");

    /// <summary>The place in its stored form; empty for a chart sheet or when Excel does not answer.</summary>
    internal static string Read(OfficeObjects office, object window)
    {
        try
        {
            string? sheet = office.Get(office.Get(window, "ActiveSheet"), "Name") as string;
            return CaptureDocumentPlace.Create(sheet, office.Get(office.Get(window, "VisibleRange"), "Address", false, false) as string);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException) { return string.Empty; }
    }

    /// <summary>
    /// Brings the sheet to the front and the cells to the top left corner, when the window holds the workbook at
    /// <paramref name="path"/>. A sheet that is gone leaves the workbook as it opened.
    /// </summary>
    internal static Outcome Show(OfficeObjects office, object window, string title, string path, string sheet, string cells)
    {
        bool found = false;
        try
        {
            object workbook = Workbook(office, window);
            found = OfficeDocumentPath.Of(office, workbook, title).Equals(path, StringComparison.OrdinalIgnoreCase);
            if (!found) return Outcome.NotYet;
            object target = office.Get(office.Get(workbook, "Worksheets"), "Item", sheet);
            object corner = office.Get(target, "Range", cells);
            object row = office.Get(corner, "Row"), column = office.Get(corner, "Column");
            office.Call(target, "Activate");
            office.Set(window, "ScrollRow", row);
            office.Set(window, "ScrollColumn", column);
            return Outcome.Shown;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        { return found && !OfficeObjects.IsBusy(ex) ? Outcome.Gone : Outcome.NotYet; }
    }

    private static Outcome Show(string path, string sheet, string cells, CancellationToken cancellation)
    {
        var windows = new List<IntPtr>();
        NativeMethods.EnumWindowsProc visitor = (window, _) =>
        {
            if (OfficeObjects.HasClass(window, MainWindowClass) && NativeMethods.IsWindowVisible(window)
                && !BoundedNativeProbe.IsHungAppWindow(window)) windows.Add(window);
            return !cancellation.IsCancellationRequested;
        };
        _ = NativeMethods.EnumWindows(visitor, IntPtr.Zero);
        foreach (IntPtr window in windows)
        {
            using var office = new OfficeObjects(cancellation);
            if (office.OfContentWindow(window, SheetWindowClass) is not { } native) continue;
            var title = new StringBuilder(4096);
            _ = NativeMethods.GetWindowText(window, title, title.Capacity);
            Outcome outcome = Show(office, native, title.ToString(), path, sheet, cells);
            if (outcome != Outcome.NotYet) return outcome;
        }
        return Outcome.NotYet;
    }
}
