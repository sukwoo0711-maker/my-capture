using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;

namespace MyCapture.App.Editing;

/// <summary>
/// Bounded blur previews for the live editor surface, computed off the UI thread.
/// </summary>
/// <remarks>
/// <para>
/// Large captures use padded, grid-aligned patches so small movements need just a new clip.
/// A patch is computed once per base bitmap and strength; until it arrives the renderer shows
/// the previous strength for the same region or a same-strength overlap while moving.
/// The renderer covers all unfinished pixels.
/// </para>
/// <para>
/// Frames are kept only for strengths the latest paint used. A rotation, crop or undo that
/// replaces the base bitmap drops every frame of the old base.
/// </para>
/// </remarks>
internal sealed class AnnotationBlurCache
{
    // The kernel already uses Parallel.For. Queue successive previews instead of
    // running a full set of large scratch buffers per strength, even across editors.
    private static readonly SemaphoreSlim Worker = new(1, 1);
    internal const long MaxPreviewBytes = 128L * 1024 * 1024;
    private readonly Dispatcher _dispatcher;
    private readonly List<Entry> _entries = [];
    private readonly HashSet<Patch> _requested = [];
    private readonly record struct Patch(int Radius, RectD Bounds);
    private BitmapSource? _source;
    private int _pass;
    private int _sampleStep;
    private long _spareBytes;

    internal AnnotationBlurCache(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    /// <summary>Raised on the UI thread when a frame finished, so the surface can repaint.</summary>
    internal event EventHandler? FrameReady;

    /// <summary>Background work still running, for tests that need a settled cache.</summary>
    internal Task Pending => Task.WhenAll(_entries.Select(static entry => entry.Work));

    /// <summary>Starts a paint pass over <paramref name="source"/>.</summary>
    internal void BeginPass(BitmapSource source, AnnotationDocument? document = null)
    {
        _dispatcher.VerifyAccess();
        if (!ReferenceEquals(_source, source))
        {
            foreach (Entry entry in _entries)
            {
                entry.Cancel();
            }

            _entries.Clear();
            _source = source;
        }

        _pass++;
        foreach (Entry entry in _entries) entry.NextPass();
        _requested.Clear();
        if (document is not null)
        {
            foreach (AnnotationItem item in document.Items)
            {
                if (item is not BlurAnnotation blur) continue;
                RectD region = blur.PixelRegionWithin(source.PixelWidth, source.PixelHeight);
                if (!region.IsEmpty) _requested.Add(new Patch(blur.Radius, PatchBounds(source, region)));
            }
        }
        // Only exceptionally large combined previews need sampling. Apply the full
        // blur first and subsample the result, so no sharp pixels enter a preview.
        _sampleStep = 1;
        while (true)
        {
            _spareBytes = MaxPreviewBytes;
            foreach (Patch requested in _requested) _spareBytes -= Bytes(requested.Bounds, _sampleStep);
            if (_spareBytes >= 0) break;
            _sampleStep *= 2;
        }
    }

    private static long Bytes(RectD bounds, int step) =>
        (long)Math.Ceiling(bounds.Width / step) * (long)Math.Ceiling(bounds.Height / step) * 4;

    internal long ReservedBytes => _entries.Sum(entry => Bytes(entry.Patch.Bounds, entry.Step));

    private static RectD PatchBounds(BitmapSource source, RectD region)
    {
        int width = source.PixelWidth, height = source.PixelHeight;
        if ((long)width * height <= 1024 * 1024) return new RectD(0, 0, width, height);
        const int grid = 256, margin = 64;
        double left = Math.Max(0, Math.Floor((region.Left - margin) / grid) * grid);
        double top = Math.Max(0, Math.Floor((region.Top - margin) / grid) * grid);
        double right = Math.Min(width, Math.Ceiling((region.Right + margin) / grid) * grid);
        double bottom = Math.Min(height, Math.Ceiling((region.Bottom + margin) / grid) * grid);
        return new RectD(left, top, right - left, bottom - top);
    }

    /// <summary>
    /// The base blurred at <paramref name="radius"/>, the closest strength available while it
    /// is being computed, or <see langword="null"/> when nothing is ready yet.
    /// </summary>
    internal BitmapSource? Frame(int radius) => _source is null ? null :
        Frame(radius, new RectD(0, 0, _source.PixelWidth, _source.PixelHeight), out _);

    internal BitmapSource? Frame(int radius, RectD region, out RectD bounds)
    {
        _dispatcher.VerifyAccess();
        bounds = default;
        if (_source is null)
        {
            return null;
        }

        bounds = PatchBounds(_source, region);
        var patch = new Patch(radius, bounds);
        if (!_requested.Contains(patch))
        {
            long bytes = Bytes(bounds, _sampleStep);
            if (bytes > _spareBytes) return null;
            _requested.Add(patch);
            _spareBytes -= bytes;
        }
        Entry? exact = null, nearest = null, overlap = null;
        double largestOverlap = 0;
        foreach (Entry candidate in _entries)
        {
            if (candidate.Step != _sampleStep) continue;
            RectD previous = candidate.Patch.Bounds;
            if (previous != bounds)
            {
                if (candidate.Patch.Radius != radius || candidate.Frame is null) continue;
                double w = Math.Min(previous.Right, region.Right) - Math.Max(previous.Left, region.Left);
                double h = Math.Min(previous.Bottom, region.Bottom) - Math.Max(previous.Top, region.Top);
                if (w > 0 && h > 0 && w * h > largestOverlap)
                {
                    largestOverlap = w * h;
                    overlap = candidate;
                }
            }
            else if (candidate.Patch.Radius == radius) exact = candidate;
            else if (candidate.Frame is not null && candidate.LastRegions.Contains(region) && (nearest is null ||
                Math.Abs(candidate.Patch.Radius - radius) < Math.Abs(nearest.Patch.Radius - radius)))
                nearest = candidate;
        }
        if (exact is null)
        {
            exact = Start(_source, patch, _sampleStep);
            _entries.Add(exact);
        }

        exact.UsedInPass = _pass;
        exact.Regions.Add(region);
        if (exact.Frame is not null)
        {
            return exact.Frame;
        }

        Entry? fallback = overlap ?? nearest;
        if (fallback is null)
        {
            return null;
        }

        if (fallback.UsedInPass != _pass && !_requested.Contains(fallback.Patch))
        {
            long bytes = Bytes(fallback.Patch.Bounds, _sampleStep);
            if (bytes > _spareBytes) return null;
            _spareBytes -= bytes;
            _requested.Add(fallback.Patch);
        }
        fallback.UsedInPass = _pass;
        if (fallback == nearest) fallback.Regions.Add(region);
        bounds = fallback.Patch.Bounds;
        return fallback.Frame;
    }

    /// <summary>Drops frames and cancels work for strengths the finished pass did not use.</summary>
    internal void EndPass()
    {
        _dispatcher.VerifyAccess();
        _entries.RemoveAll(entry =>
        {
            if (entry.UsedInPass == _pass)
            {
                return false;
            }

            entry.Cancel();
            return true;
        });
    }

    /// <summary>
    /// Cancels running work and releases every frame, for example when the editor unloads.
    /// The next paint starts afresh.
    /// </summary>
    internal void Clear()
    {
        _dispatcher.VerifyAccess();
        foreach (Entry entry in _entries)
        {
            entry.Cancel();
        }

        _entries.Clear();
        _requested.Clear();
        _source = null;
    }

    private Entry Start(BitmapSource source, Patch patch, int step)
    {
        // A FrozenFrame bitmap is frozen by contract; freeze a copy otherwise so the worker
        // thread can read it.
        BitmapSource readable = source.IsFrozen ? source : (BitmapSource)source.GetAsFrozen();
        var entry = new Entry(patch, step);
        CancellationToken token = entry.Token;
        entry.Work = Task.Run(async () =>
            {
                await Worker.WaitAsync(token).ConfigureAwait(false);
                try { return AnnotationBlurPixels.BlurRegion(readable, patch.Bounds, patch.Radius, token, step); }
                finally { Worker.Release(); }
            }, token)
            .ContinueWith(
                task => _dispatcher.InvokeAsync(() => Complete(entry, task)),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        return entry;
    }

    private void Complete(Entry entry, Task<BitmapSource> task)
    {
        if (entry.IsCancelled || !_entries.Contains(entry))
        {
            return;
        }

        if (task.IsCompletedSuccessfully)
        {
            entry.Frame = task.Result;
            FrameReady?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (task.Exception is { } failure)
        {
            // Leave the opaque cover in place rather than reveal the pixels; drop the entry so
            // a later paint retries instead of repeating a stale failure forever.
            System.Diagnostics.Trace.TraceWarning("Blur preview failed: {0}", failure.GetBaseException());
            _entries.Remove(entry);
        }
    }

    private sealed class Entry(Patch patch, int step)
    {
        private readonly CancellationTokenSource _cancellation = new();

        internal Patch Patch { get; } = patch;
        internal int Step { get; } = step;

        internal BitmapSource? Frame { get; set; }

        internal int UsedInPass { get; set; }

        internal HashSet<RectD> Regions { get; private set; } = [];
        internal HashSet<RectD> LastRegions { get; private set; } = [];

        internal void NextPass()
        {
            (Regions, LastRegions) = (LastRegions, Regions);
            Regions.Clear();
        }

        internal Task Work { get; set; } = Task.CompletedTask;

        internal CancellationToken Token => _cancellation.Token;

        internal bool IsCancelled => _cancellation.IsCancellationRequested;

        internal void Cancel() => _cancellation.Cancel();
    }
}
