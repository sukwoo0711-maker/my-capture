using System.Collections.ObjectModel;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;

namespace MyCapture.App.Capture;

/// <summary>
/// Brackets the pixel acquisition with two metadata reads, so selection never reads a later live
/// browser tab: the first read starts with the pixel grab, the second after both have finished, and
/// only what both reads agree on is kept.
/// </summary>
/// <remarks>
/// Each window is judged on its own. Its details are kept when the window itself and the windows in
/// front of it that overlap it were the same right before and right after the pixels as in the
/// selector's list. A title counting up, or a window opening, elsewhere on the desktop says nothing
/// about the window the user captures.
/// </remarks>
internal static class CapturePageContext
{
    /// <param name="readSources">
    /// Optional application/folder reader. It runs beside the page reader, before and after the pixels,
    /// and only values both reads agree on are kept (<see cref="WindowSourceService.StableDetails"/>).
    /// </param>
    internal static async Task<(FrozenFrame Frame, IReadOnlyList<WindowCandidate> Windows)> AcquireAsync(
        IReadOnlyList<WindowCandidate> candidates, Func<FrozenFrame> acquireFrame,
        Func<IReadOnlyList<WindowCandidate>, Task<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>>> read,
        Func<IReadOnlyList<WindowCandidate>>? refreshCandidates = null,
        Func<IReadOnlyList<WindowCandidate>, Task<IReadOnlyDictionary<IntPtr, WindowSourceSnapshot>>>? readSources = null)
    {
        (FrozenFrame frame, Task<IReadOnlyList<WindowCandidate>> windows) = await AcquireFrameAsync(
            candidates, acquireFrame, read, refreshCandidates, readSources).ConfigureAwait(false);
        return (frame, await windows.ConfigureAwait(false));
    }

    /// <summary>
    /// Returns as soon as the pixels exist; nothing on screen waits for page or application details.
    /// The first read of each window starts before the grab, from the identities
    /// (handle, process, title, bounds) the caller snapshotted at the hotkey, and runs beside it: a
    /// browser walk alone can take most of a second, ten times the grab. <c>Windows</c> completes once
    /// a second read, started after both the pixels and the first read, has confirmed which details
    /// still describe the snapshotted windows.
    /// </summary>
    /// <param name="pixelsNotBefore">Optional wait before the grab (a just-dismissed surface settling); the reads do not wait.</param>
    /// <param name="readEditorDocuments">
    /// Optional late read of a code editor's document (<see cref="WindowSourceService.ReadEditorDocumentsAsync"/>).
    /// It runs after both reads have confirmed the editor, so <c>Windows</c> can complete up to about a second
    /// later for an editor window; nothing on screen waits for it, and a capture saved first gets the path
    /// through the late source backfill.
    /// </param>
    internal static async Task<(FrozenFrame Frame, Task<IReadOnlyList<WindowCandidate>> Windows)> AcquireFrameAsync(
        IReadOnlyList<WindowCandidate> candidates, Func<FrozenFrame> acquireFrame,
        Func<IReadOnlyList<WindowCandidate>, Task<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>>> read,
        Func<IReadOnlyList<WindowCandidate>>? refreshCandidates = null,
        Func<IReadOnlyList<WindowCandidate>, Task<IReadOnlyDictionary<IntPtr, WindowSourceSnapshot>>>? readSources = null,
        Task? pixelsNotBefore = null,
        Func<IReadOnlyList<WindowCandidate>, Task<IReadOnlyDictionary<IntPtr, string>>>? readEditorDocuments = null)
    {
        WindowCandidate[] original = candidates.ToArray();
        WindowCandidate[] probeCandidates = GetUrlCandidates(original);
        // Both readers are asked synchronously here, before the grab is scheduled: each starts its own
        // native worker and returns at its first await, so the reads are already under way when the
        // pixels are taken.
        Task<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>> beforePages = ReadSafeAsync(read, probeCandidates);
        Task<IReadOnlyDictionary<IntPtr, WindowSourceSnapshot>> beforeSourcesRead = readSources is null
            ? Task.FromResult(NoSources)
            : ReadSafeAsync(readSources, probeCandidates);
        if (pixelsNotBefore is not null) await pixelsNotBefore.ConfigureAwait(false);
        (FrozenFrame frame, HashSet<IntPtr> held, bool layoutHeld) = await Task.Run(() =>
        {
            // Sample native geometry/z-order right beside the pixel call, independently of the
            // browser-document identity checks: the selector's list is from the hotkey.
            WindowCandidate[]? immediatelyBefore = ReadCandidatesSafe(refreshCandidates, original);
            FrozenFrame acquired = acquireFrame();
            WindowCandidate[]? immediatelyAfter = ReadCandidatesSafe(refreshCandidates, original);
            return (acquired, HeldWindows(original, immediatelyBefore, immediatelyAfter),
                SameLayout(original, immediatelyBefore) && SameLayout(original, immediatelyAfter));
        }).ConfigureAwait(false);
        return (frame, ConfirmAfterPixelsAsync(original, probeCandidates, held, layoutHeld, beforePages, beforeSourcesRead,
            read, readSources, readEditorDocuments));
    }

    private static async Task<IReadOnlyList<WindowCandidate>> ConfirmAfterPixelsAsync(
        WindowCandidate[] original, WindowCandidate[] probeCandidates, HashSet<IntPtr> held, bool layoutHeld,
        Task<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>> beforePages,
        Task<IReadOnlyDictionary<IntPtr, WindowSourceSnapshot>> beforeSourcesRead,
        Func<IReadOnlyList<WindowCandidate>, Task<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>>> read,
        Func<IReadOnlyList<WindowCandidate>, Task<IReadOnlyDictionary<IntPtr, WindowSourceSnapshot>>>? readSources,
        Func<IReadOnlyList<WindowCandidate>, Task<IReadOnlyDictionary<IntPtr, string>>>? readEditorDocuments = null)
    {
        // The confirming read must start after the first one: each reader runs one native probe at
        // a time, and a read that overlapped the first could not show that nothing changed after it.
        await Task.WhenAll(beforePages, beforeSourcesRead).ConfigureAwait(false);
        IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot> before = await beforePages.ConfigureAwait(false);
        IReadOnlyDictionary<IntPtr, WindowSourceSnapshot> beforeSources = await beforeSourcesRead.ConfigureAwait(false);
        // Only a document seen by the first read can pass StableUrl, and only for a window the
        // pixels show as the selector lists it. Keep original z-order here.
        WindowCandidate[] afterCandidates = probeCandidates
            .Where(candidate => held.Contains(candidate.Handle) && before.ContainsKey(candidate.Handle)).ToArray();
        WindowCandidate[] afterSourceCandidates = readSources is null ? [] : probeCandidates
            .Where(candidate => held.Contains(candidate.Handle) && beforeSources.ContainsKey(candidate.Handle)).ToArray();
        Task<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>> afterPages = afterCandidates.Length == 0
            ? Task.FromResult<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>>(new Dictionary<IntPtr, BrowserDocumentSnapshot>())
            : ReadSafeAsync(read, afterCandidates);
        Task<IReadOnlyDictionary<IntPtr, WindowSourceSnapshot>> afterSourcesRead = afterSourceCandidates.Length == 0
            ? Task.FromResult(NoSources)
            : ReadSafeAsync(readSources!, afterSourceCandidates);
        await Task.WhenAll(afterPages, afterSourcesRead).ConfigureAwait(false);
        IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot> after = await afterPages.ConfigureAwait(false);
        IReadOnlyDictionary<IntPtr, WindowSourceSnapshot> afterSources = await afterSourcesRead.ConfigureAwait(false);
        WindowCandidate[] confirmed = original.Select(candidate =>
        {
            bool stable = held.Contains(candidate.Handle);
            CaptureSourceDetails? source = readSources is null ? candidate.Source
                : stable ? StableSource(candidate, beforeSources, afterSources) : null;
            // A local file both page reads agree on (a PDF opened from disk) is the window's document.
            if (stable)
                source = CaptureSourceDetails.WithDocument(source, StableLocalFile(candidate, before, after),
                    CaptureDocumentOrigin.Browser);
            return candidate with
            {
                SourcePageUrl = stable ? StableUrl(candidate, before, after) : string.Empty,
                Source = source,
            };
        }).ToArray();
        // A window that did not hold has no source here, so the editor read never asks about it.
        if (readEditorDocuments is not null && held.Count > 0)
            confirmed = await AddEditorDocumentsAsync(confirmed, beforeSources, readEditorDocuments).ConfigureAwait(false);
        return new ConfirmedWindows(confirmed, layoutHeld);
    }

    /// <summary>
    /// Adds the document a code editor's selected tab names, read after both reads confirmed the editor.
    /// The reader is given each window's confirmed process; it keeps a path only for that same process.
    /// </summary>
    internal static async Task<WindowCandidate[]> AddEditorDocumentsAsync(WindowCandidate[] confirmed,
        IReadOnlyDictionary<IntPtr, WindowSourceSnapshot> sources,
        Func<IReadOnlyList<WindowCandidate>, Task<IReadOnlyDictionary<IntPtr, string>>> readEditorDocuments)
    {
        WindowCandidate[] editors = confirmed
            .Where(candidate => candidate.Source is { DocumentPath.Length: 0 } source
                && EditorDocumentMatch.IsEditor(source.AppPath) && sources.ContainsKey(candidate.Handle))
            .Select(candidate => candidate with { ProcessId = sources[candidate.Handle].ProcessId })
            .ToArray();
        if (editors.Length == 0) return confirmed;
        IReadOnlyDictionary<IntPtr, string> documents = await ReadSafeAsync(readEditorDocuments, editors).ConfigureAwait(false);
        if (documents.Count == 0) return confirmed;
        return confirmed.Select(candidate => documents.TryGetValue(candidate.Handle, out string? path)
            ? candidate with { Source = CaptureSourceDetails.WithDocument(candidate.Source, path, CaptureDocumentOrigin.Editor) }
            : candidate).ToArray();
    }

    /// <summary>The local file a browser window showed in both reads; same checks as <see cref="StableUrl"/>.</summary>
    internal static string StableLocalFile(WindowCandidate candidate,
        IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot> before,
        IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot> after) =>
        StableDocument(candidate, before, after)?.LocalFilePath ?? string.Empty;

    /// <summary>
    /// For a picture whose first read could not start before its pixels: keeps the page and document of a
    /// window only when the picture before it had confirmed the same ones. The application itself cannot
    /// change under one window.
    /// </summary>
    internal static IReadOnlyList<WindowCandidate> KeepShownBefore(IReadOnlyList<WindowCandidate> windows,
        IReadOnlyList<WindowCandidate> earlier)
    {
        WindowCandidate[] kept = windows.Select(window =>
        {
            WindowCandidate? before = earlier.FirstOrDefault(candidate => candidate.Handle == window.Handle
                && candidate.ProcessId == window.ProcessId);
            string document = window.Source?.DocumentPath ?? string.Empty;
            return window with
            {
                SourcePageUrl = before?.SourcePageUrl == window.SourcePageUrl ? window.SourcePageUrl : string.Empty,
                Source = document.Length == 0 || before?.Source?.DocumentPath == document ? window.Source
                    : window.Source! with { DocumentPath = string.Empty, DocumentOrigin = string.Empty },
            };
        }).ToArray();
        return new ConfirmedWindows(kept, windows is not ConfirmedWindows { LayoutHeld: false });
    }

    private static readonly IReadOnlyDictionary<IntPtr, WindowSourceSnapshot> NoSources =
        new Dictionary<IntPtr, WindowSourceSnapshot>();

    internal static CaptureSourceDetails? StableSource(WindowCandidate candidate,
        IReadOnlyDictionary<IntPtr, WindowSourceSnapshot> before,
        IReadOnlyDictionary<IntPtr, WindowSourceSnapshot> after)
    {
        CaptureSourceDetails details = WindowSourceService.StableDetails(before.GetValueOrDefault(candidate.Handle),
            after.GetValueOrDefault(candidate.Handle), candidate.ProcessId);
        return details.IsEmpty ? null : details;
    }

    private static WindowCandidate[] GetUrlCandidates(WindowCandidate[] candidates)
    {
        var exposed = new List<WindowCandidate>(candidates.Length);
        for (int index = 0; index < candidates.Length; index++)
        {
            var bounds = candidates[index].ScreenBounds;
            bool covered = false;
            for (int earlier = 0; earlier < index && !covered; earlier++)
            {
                var front = candidates[earlier].ScreenBounds;
                // URL attribution chooses the first window containing the selection
                // centre. A fully contained window can never win that lookup. Do not
                // merge occluders or round away even a fractional exposed edge.
                covered = !bounds.IsEmpty && !front.IsEmpty
                    && front.Left <= bounds.Left && front.Top <= bounds.Top
                    && front.Right >= bounds.Right && front.Bottom >= bounds.Bottom;
            }
            if (!covered) exposed.Add(candidates[index]);
        }
        return exposed.ToArray();
    }

    private static WindowCandidate[]? ReadCandidatesSafe(Func<IReadOnlyList<WindowCandidate>>? refresh,
        WindowCandidate[] fallback)
    {
        if (refresh is null) return fallback;
        try { return refresh().ToArray(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    /// <summary>The windows both samples around the pixels show unchanged and equally covered.</summary>
    private static HashSet<IntPtr> HeldWindows(WindowCandidate[] original, WindowCandidate[]? before,
        WindowCandidate[]? after)
    {
        var held = new HashSet<IntPtr>();
        if (before is null || after is null) return held;
        for (int index = 0; index < original.Length; index++)
            if (HeldIn(original, index, before) && HeldIn(original, index, after)) held.Add(original[index].Handle);
        return held;
    }

    /// <summary>
    /// The window at <paramref name="index"/> is still itself in <paramref name="current"/>, behind the
    /// same overlapping windows. A window that came in front of it, moved over it or left it could have
    /// put other pixels where the selector's list still names this one.
    /// </summary>
    private static bool HeldIn(WindowCandidate[] original, int index, WindowCandidate[] current)
    {
        WindowCandidate window = original[index];
        int front = 0;
        foreach (WindowCandidate candidate in current)
        {
            if (candidate.Handle == window.Handle)
                return SameWindow(window, candidate) && string.Equals(window.Title, candidate.Title, StringComparison.Ordinal)
                    && NextInFront(original, index, front) == index;
            if (!Touches(candidate.ScreenBounds, window.ScreenBounds)) continue;
            front = NextInFront(original, index, front);
            if (front == index || !SameWindow(original[front], candidate)) return false;
            front++;
        }
        return false; // Closed, hidden or minimized since the hotkey.
    }

    /// <summary>The next window from <paramref name="start"/> on that overlaps the one at <paramref name="index"/> from the front.</summary>
    private static int NextInFront(WindowCandidate[] windows, int index, int start)
    {
        while (start < index && !Touches(windows[start].ScreenBounds, windows[index].ScreenBounds)) start++;
        return start;
    }

    // A front window's title may change without moving a pixel of the window behind it. Whether it has one
    // still counts: an untitled window is passed over when a selection's window is named.
    private static bool SameWindow(WindowCandidate first, WindowCandidate last) =>
        first.Handle == last.Handle && first.ProcessId == last.ProcessId && first.ScreenBounds == last.ScreenBounds
        && string.IsNullOrWhiteSpace(first.Title) == string.IsNullOrWhiteSpace(last.Title);

    // Shared edges count: RectD.Contains puts a selection's centre on an edge in both windows.
    internal static bool Touches(RectD a, RectD b) =>
        a.Left <= b.Right && a.Right >= b.Left && a.Top <= b.Bottom && a.Bottom >= b.Top;

    private static bool SameLayout(WindowCandidate[] original, WindowCandidate[]? current)
    {
        if (current is null || original.Length != current.Length) return false;
        for (int index = 0; index < original.Length; index++)
            if (!SameWindow(original[index], current[index])) return false;
        return true;
    }

    private static async Task<IReadOnlyDictionary<IntPtr, T>> ReadSafeAsync<T>(
        Func<IReadOnlyList<WindowCandidate>, Task<IReadOnlyDictionary<IntPtr, T>>> read,
        IReadOnlyList<WindowCandidate> candidates)
    {
        // Also turns a synchronous throw from the reader into an empty result.
        try { return await read(candidates).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { return new Dictionary<IntPtr, T>(); }
    }

    internal static string StableUrl(WindowCandidate candidate,
        IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot> before,
        IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot> after) =>
        StableDocument(candidate, before, after)?.PageUrl ?? string.Empty;

    private static BrowserDocumentSnapshot? StableDocument(WindowCandidate candidate,
        IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot> before,
        IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot> after)
    {
        if (!before.TryGetValue(candidate.Handle, out BrowserDocumentSnapshot? first)
            || !after.TryGetValue(candidate.Handle, out BrowserDocumentSnapshot? last)
            || first != last || first.ProcessId == 0 || string.IsNullOrEmpty(first.DocumentId)
            || (candidate.ProcessId != 0 && first.ProcessId != candidate.ProcessId)
            || first.WindowTitle != candidate.Title) return null;
        return first;
    }
}

/// <summary>The selector's windows with the details confirmed for one picture.</summary>
/// <param name="layoutHeld">
/// False when any window moved, opened, closed or changed its place in the z-order around the pixels.
/// The details of each window are still its own; a selection whose centre no window covers cannot tell
/// whether another window had come there (<see cref="CaptureOverlayWindow.ResolveSelectionSource"/>).
/// </param>
internal sealed class ConfirmedWindows(IList<WindowCandidate> windows, bool layoutHeld)
    : ReadOnlyCollection<WindowCandidate>(windows)
{
    internal bool LayoutHeld { get; } = layoutHeld;
}
