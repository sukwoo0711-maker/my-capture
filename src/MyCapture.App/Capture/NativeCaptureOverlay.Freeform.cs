using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using MyCapture.App.Diagnostics;
using MyCapture.App.Themes;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;

namespace MyCapture.App.Capture;

internal sealed partial class NativeCaptureOverlay
{
    private string? _freeformUnavailableReason;
    private List<PointD>? _freeformPoints;
    private readonly List<System.Drawing.Point> _freeformOutline = [];
    private const int OutlineBatch = 32;
    private readonly List<NativeSelectorInterop.Rect> _outlineBoxes = [];
    private IntPtr _freeformClosingPen;
    private RectD _freeformBounds;
    private DispatcherTimer? _freeformFeedbackTimer;
    private bool _freeformFeedbackPending;
    private FreeformSweep? _pendingSweep;
    private long _lastStrokePaint;
    private FreeformEditSession? _freeformEdit;
    private PointD? _rewindPointer;
    private RectD? _draftBounds;
    internal string? FreeformEditGuide { get; private set; }

    internal string? FreeformUnavailableReason
    {
        get => _freeformUnavailableReason;
        set
        {
            if (_freeformUnavailableReason == value) return;
            _freeformUnavailableReason = value;
            if (!FreeformAvailable && Mode == CaptureSelectorMode.Freeform) SelectMode(CaptureSelectorMode.Capture);
            RefreshModeBar();
        }
    }

    internal bool FreeformAvailable => _freeformUnavailableReason is null && !RecordingSelection;
    internal bool FreeformStrokeActive => Mode == CaptureSelectorMode.Freeform && _freeformPoints is { Count: > 0 };
    internal bool UseFreeformPreview => !_closed && _dragging && FreeformStrokeActive &&
        ChromeStrategy == NativeSelectorChromeStrategy.Retained && _freeformEdit?.Polygon != true;
    internal IReadOnlyList<PointD> FreeformPoints => _freeformPoints is { } points ? points : Array.Empty<PointD>();

    private string? ResolvedFreeformUnavailableReason => _freeformUnavailableReason
        ?? (RecordingSelection ? UiText.Get("CaptureFreeform_Recording") : null);

    private void BeginFreeform(PointD point)
    {
        _rewindPointer = null;
        _freeformEdit?.ResetFilter();
        _freeformPoints ??= new List<PointD>(256);
        if (_freeformPoints.Count > 0 && !_dragging)
        {
            // A paused pen stroke resumes only on a fresh press, just like the next polygon vertex.
            _dragging = _freeformEdit?.Polygon != true;
            AppendFreeform(point);
            return;
        }
        _freeformPoints.Clear();
        _pendingSweep = null;
        _lastStrokePaint = 0;
        _freeformPoints.Add(point);
        _freeformOutline.Clear();
        _outlineBoxes.Clear();
        _outlineBoxes.EnsureCapacity(256 / OutlineBatch);
        _freeformOutline.EnsureCapacity(256);
        _freeformOutline.Add(OutlinePoint(point));
        if (_freeformClosingPen == IntPtr.Zero)
            _freeformClosingPen = NativeSelectorInterop.CreatePen(1, 1, _frameStroke); // PS_DASH
        _freeformBounds = new RectD(point.X, point.Y, 0, 0);
        _anchor = point;
        _selectedWindow = null;
        ClearHover();
        StopHoverFrames();
        _shownHover = null;
        _hoverGlide.Reset();
        _dragging = _freeformEdit?.Polygon != true;
        SetSelection(Int32Rect.Empty);
        if (_freeformEdit?.Mask is null) _dib?.BeginFreeform();
        if (!_dragging) InvalidateFreeformStroke(point, point);
        _freeformFeedbackTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render,
            OnFreeformFeedback, _dispatcher);
        _freeformFeedbackTimer.Start();
        _freeformFeedbackPending = true;
    }

    private void AppendFreeform(PointD point, bool filter = false, bool replay = false)
    {
        if (_freeformPoints is not { Count: > 0 } points) return;
        if (!replay && _rewindPointer.HasValue)
        {
            _freeformFeedbackPending = true;
            if (!FreeformRewind.TryResume(ref _rewindPointer, points[^1], ref point)) return;
        }
        if (!replay && _freeformEdit is { Smooth: true, Polygon: false } edit)
        {
            point = edit.Filter(points[^1], point, Stopwatch.GetTimestamp(), out PointD corner, finish: !filter);
            if (corner != points[^1]) AppendFreeform(corner, replay: true);
        }
        if (points[^1] == point) return;
        SelectorTimeline.Mark?.Invoke("freeform-pointer-move");
        PointD previous = points[^1];
        _dib?.AppendFreeformTriangle(points[0], previous, point);
        // Keep every vertex and every winding change. Only submission to the HWND is coalesced.
        _pendingSweep = (_pendingSweep ?? new FreeformSweep(points[0], points.Count == 1 ? point : previous)).Include(point);
        points.Add(point);
        _freeformOutline.Add(OutlinePoint(point));
        double left = Math.Min(_freeformBounds.Left, point.X), top = Math.Min(_freeformBounds.Top, point.Y);
        double right = Math.Max(_freeformBounds.Right, point.X), bottom = Math.Max(_freeformBounds.Bottom, point.Y);
        _freeformBounds = new RectD(left, top, right - left, bottom - top);
        RectD bounds = _freeformBounds.ToPixelBounds();
        _selection = new Int32Rect((int)bounds.X, (int)bounds.Y, (int)bounds.Width, (int)bounds.Height);
        _freeformFeedbackPending = true;
        if (!replay && (!_dragging || _lastStrokePaint == 0
            || Stopwatch.GetElapsedTime(_lastStrokePaint) >= TimeSpan.FromMilliseconds(6)))
            PresentFreeformStroke();
    }

    private static System.Drawing.Point OutlinePoint(PointD point) =>
        new((int)Math.Round(point.X), (int)Math.Round(point.Y));

    private void PresentFreeformStroke()
    {
        if (_pendingSweep is not { } sweep || Handle == IntPtr.Zero) return;
        _pendingSweep = null;
        int count = sweep.SliceCount;
        for (int i = 0; i < count; i++)
        {
            var (min, max) = sweep.Slice(i, count);
            InvalidateFreeformStroke(min, max);
        }
        // WM_PAINT can starve under a continuous stream of mouse messages.
        _lastStrokePaint = Stopwatch.GetTimestamp();
        if (IsVisible) _ = NativeSelectorInterop.UpdateWindow(Handle);
    }

    // Every changed triangle, including the old and new dashed edges, is inside the
    // fan from Origin to the bounding box of the tips visited since the last paint.
    // Slice the fan along its length to avoid copying a screen-sized rectangle.
    internal readonly record struct FreeformSweep(PointD Origin, PointD Min, PointD Max)
    {
        internal FreeformSweep(PointD origin, PointD tip) : this(origin, tip, tip) { }

        internal FreeformSweep Include(PointD tip) => new(Origin,
            new PointD(Math.Min(Min.X, tip.X), Math.Min(Min.Y, tip.Y)),
            new PointD(Math.Max(Max.X, tip.X), Math.Max(Max.Y, tip.Y)));

        internal int SliceCount => Math.Max(1, (int)Math.Ceiling(Math.Max(
            Math.Max(Origin.X - Min.X, Max.X - Origin.X),
            Math.Max(Origin.Y - Min.Y, Max.Y - Origin.Y)) / 64));

        internal (PointD Min, PointD Max) Slice(int index, int count)
        {
            double near = (double)index / count, far = (double)(index + 1) / count;
            double x0 = Min.X - Origin.X, y0 = Min.Y - Origin.Y;
            double x1 = Max.X - Origin.X, y1 = Max.Y - Origin.Y;
            return (Origin.Offset(x0 * (x0 < 0 ? far : near), y0 * (y0 < 0 ? far : near)),
                Origin.Offset(x1 * (x1 < 0 ? near : far), y1 * (y1 < 0 ? near : far)));
        }
    }

    private void InvalidateFreeformStroke(PointD previous, PointD next)
    {
        if (Handle == IntPtr.Zero) return;
        int left = (int)Math.Floor(Math.Min(previous.X, next.X)) - 2;
        int top = (int)Math.Floor(Math.Min(previous.Y, next.Y)) - 2;
        int right = (int)Math.Ceiling(Math.Max(previous.X, next.X)) + 3;
        int bottom = (int)Math.Ceiling(Math.Max(previous.Y, next.Y)) + 3;
        var rectangle = new NativeSelectorInterop.Rect(left, top, right - left, bottom - top);
        _ = NativeSelectorInterop.InvalidateRect(Handle, ref rectangle, false);
    }

    // Keep the timer armed after a missed magnifier frame, even if the pen stops.
    internal void RetryFreeformFeedback() => _freeformFeedbackPending = true;

    private void OnFreeformFeedback(object? sender, EventArgs args) => FlushFreeformFeedback();

    internal void FlushFreeformFeedback()
    {
        if (_closed || !_freeformFeedbackPending) return;
        _freeformFeedbackPending = false;
        // A pause can leave the last partial frame without another pointer message.
        PresentFreeformStroke();
        // Chrome.Update also updates the pointer sprites.
        if (_chrome is { } chrome) chrome.Update(EffectivePointer, _selection);
        else UpdateVisualFeedback();
    }

    private bool HandleFreeformEditKey(Key key, ModifierKeys modifiers)
    {
        if (_dragging)
        {
            if (key == Key.Back && modifiers == ModifierKeys.None)
            {
                RewindFreeform();
                return true;
            }
            if (key != Key.E || modifiers != ModifierKeys.None) return false;
            _freeformEdit ??= new FreeformEditSession();
            FreeformEditGuide = _freeformEdit.Hint;
            _freeformFeedbackPending = true;
            return true;
        }
        _freeformPoints ??= new List<PointD>(256);
        if (!FreeformEditSession.Handle(ref _freeformEdit, key, modifiers, _freeformPoints, FrameBounds)) return false;
        RefreshFreeformDraft();
        return true;
    }

    private void RewindFreeform()
    {
        if (_freeformPoints is not { Count: > 1 } points) return;
        _rewindPointer ??= _freeformEdit?.LastSample ?? points[^1];
        _freeformEdit?.ResetFilter();
        FreeformRewind trim = FreeformRewind.Measure(CollectionsMarshal.AsSpan(points));
        var sweep = _pendingSweep ?? new FreeformSweep(points[0], points[^1]);
        for (int i = points.Count - 1; i >= trim.Keep; i--)
        {
            _dib?.AppendFreeformTriangle(points[0], points[i - 1], points[i], erase: true);
            sweep = sweep.Include(points[i - 1]);
        }
        _freeformOutline.RemoveRange(trim.Keep, points.Count - trim.Keep);
        int retainedBoxes = (trim.Keep - 1) / OutlineBatch;
        if (_outlineBoxes.Count > retainedBoxes)
            _outlineBoxes.RemoveRange(retainedBoxes, _outlineBoxes.Count - retainedBoxes);
        PointD retained = points[trim.Keep - 1];
        if (retained != trim.End)
        {
            _dib?.AppendFreeformTriangle(points[0], retained, trim.End);
            _freeformOutline.Add(OutlinePoint(trim.End));
        }
        trim.Apply(points);
        _freeformBounds = FreeformRewind.Bounds(CollectionsMarshal.AsSpan(points));
        SetSelection(_freeformBounds);
        _pendingSweep = sweep.Include(trim.End);
        PresentFreeformStroke();
        UpdateVisualFeedback();
    }

    // This is the edit boundary, never the pointer-move path. Restore only the union of the old
    // draft, the new draft and the completed or cancelled outline, then replay pending vertices.
    private void RefreshFreeformDraft()
    {
        _dragging = false;
        _rewindPointer = null;
        _freeformEdit?.ResetFilter();
        _freeformFeedbackTimer?.Stop();
        _freeformFeedbackPending = false;
        _pendingSweep = null;
        RectD? dirty = _draftBounds;
        void Include(RectD rect)
        {
            if (dirty is not { } old) { dirty = rect; return; }
            double x = Math.Min(old.Left, rect.Left), y = Math.Min(old.Top, rect.Top);
            dirty = new RectD(x, y, Math.Max(old.Right, rect.Right) - x, Math.Max(old.Bottom, rect.Bottom) - y);
        }
        if (_freeformOutline.Count > 0) Include(_freeformBounds);
        _draftBounds = _freeformEdit?.Mask?.Bounds;
        if (_draftBounds is { } current) Include(current);
        if (dirty is { } changed)
        {
            RectD bounds = changed.Inflate(3).ToPixelBounds().ClampTo(FrameBounds);
            var region = new Int32Rect((int)bounds.X, (int)bounds.Y, (int)bounds.Width, (int)bounds.Height);
            _dib?.SetFreeformDraft(_freeformEdit?.Mask, _freeformEdit?.Subtract == true, _frameStroke, region);
            var rectangle = new NativeSelectorInterop.Rect(region.X, region.Y, region.Width, region.Height);
            if (Handle != IntPtr.Zero) _ = NativeSelectorInterop.InvalidateRect(Handle, ref rectangle, false);
        }
        _freeformOutline.Clear();
        _freeformBounds = RectD.Empty;
        _selection = Int32Rect.Empty;
        if (_draftBounds is { } selection) SetSelection(selection);
        if (_freeformPoints is { Count: > 0 } pending)
        {
            PointD[] vertices = pending.ToArray();
            pending.Clear();
            BeginFreeform(vertices[0]);
            _dragging = false;
            for (int i = 1; i < vertices.Length; i++) AppendFreeform(vertices[i], replay: true);
            PresentFreeformStroke();
        }
        FreeformEditGuide = _freeformEdit?.Hint;
        _chrome?.Update(EffectivePointer, _selection);
        UpdateDeferredGuides();
        UpdateVisualFeedback();
    }

    private void CompleteFreeform(bool pinRequested = false, bool release = false)
    {
        if (_freeformPoints is not { } points || (!FreeformStrokeActive && _freeformEdit?.Mask is null)) return;
        if (_dragging && !release && _freeformEdit?.LastSample is { } end) AppendFreeform(end);
        _rewindPointer = null;
        FreeformMask? mask;
        if (_freeformEdit is { } edit)
        {
            bool valid = points.Count == 0 || edit.Add(points, FrameBounds);
            if (!valid && edit.Polygon) return;
            points.Clear();
            if (release || !valid || edit.Mask is null) { RefreshFreeformDraft(); return; }
            mask = edit.Mask;
        }
        else mask = FreeformMask.Create(points, FrameBounds);
        if (mask is null)
        {
            DiscardFreeformStroke();
            return;
        }
        _dragging = false;
        _freeformFeedbackTimer?.Stop();
        _freeformFeedbackPending = false;
        _pendingSweep = null;
        CompleteSelection(mask.Bounds, pinRequested: pinRequested, freeform: mask);
    }

    internal bool DiscardFreeformStroke()
    {
        _rewindPointer = null;
        if (_freeformEdit is not null)
        {
            bool hadSelection = FreeformStrokeActive || _freeformEdit.Mask is not null;
            if (!FreeformStrokeActive) _freeformEdit = null;
            _freeformPoints?.Clear();
            RefreshFreeformDraft();
            if (Handle != IntPtr.Zero && NativeSelectorInterop.GetCapture() == Handle) _ = NativeSelectorInterop.ReleaseCapture();
            return hadSelection;
        }
        if (!FreeformStrokeActive) return false;
        _dragging = false;
        _freeformFeedbackTimer?.Stop();
        _freeformFeedbackPending = false;
        _pendingSweep = null;
        int left = Math.Max(0, (int)Math.Floor(_freeformBounds.Left) - 2);
        int top = Math.Max(0, (int)Math.Floor(_freeformBounds.Top) - 2);
        int right = Math.Min((int)_bounds.Width, (int)Math.Ceiling(_freeformBounds.Right) + 3);
        int bottom = Math.Min((int)_bounds.Height, (int)Math.Ceiling(_freeformBounds.Bottom) + 3);
        var dirty = new Int32Rect(left, top, right - left, bottom - top);
        _dib?.EndFreeform(dirty);
        _freeformPoints?.Clear();
        _freeformOutline.Clear();
        _freeformBounds = RectD.Empty;
        _selection = Int32Rect.Empty;
        var rectangle = new NativeSelectorInterop.Rect(dirty.X, dirty.Y, dirty.Width, dirty.Height);
        if (Handle != IntPtr.Zero) _ = NativeSelectorInterop.InvalidateRect(Handle, ref rectangle, false);
        if (Handle != IntPtr.Zero && NativeSelectorInterop.GetCapture() == Handle) _ = NativeSelectorInterop.ReleaseCapture();
        _chrome?.Update(EffectivePointer, _selection);
        UpdateVisualFeedback();
        return true;
    }

    private unsafe void PaintVisibleOutline(IntPtr dc, Span<System.Drawing.Point> points)
    {
        // Stroking a wide GDI polyline expands even its clipped-out segments.
        // Retain the joins at both ends of each visible run.
        // Complete batches never move until a rewind. Only the unfinished
        // tail needs a fresh bounding box on every paint.
        fixed (System.Drawing.Point* vertices = points)
        {
            int start = -1;
            for (int i = 0; i < points.Length - 1; i += OutlineBatch)
            {
                int batch = i / OutlineBatch;
                NativeSelectorInterop.Rect box;
                if (batch < _outlineBoxes.Count) box = _outlineBoxes[batch];
                else
                {
                    int end = Math.Min(i + OutlineBatch, points.Length - 1);
                    int left = points[i].X, right = left, top = points[i].Y, bottom = top;
                    for (int j = i + 1; j <= end; j++)
                    {
                        left = Math.Min(left, points[j].X);
                        top = Math.Min(top, points[j].Y);
                        right = Math.Max(right, points[j].X);
                        bottom = Math.Max(bottom, points[j].Y);
                    }
                    box = new NativeSelectorInterop.Rect(left - 3, top - 3, right - left + 7, bottom - top + 7);
                    if (end - i == OutlineBatch) _outlineBoxes.Add(box);
                }
                if (NativeSelectorInterop.RectVisible(dc, ref box))
                {
                    if (start < 0) start = Math.Max(0, i - 1);
                }
                else if (start >= 0)
                {
                    _ = NativeSelectorInterop.Polyline(dc, vertices + start, i + 2 - start);
                    start = -1;
                }
            }
            if (start >= 0) _ = NativeSelectorInterop.Polyline(dc, vertices + start, points.Length - start);
        }
    }

    private void PaintFreeform(IntPtr dc)
    {
        Span<System.Drawing.Point> points = CollectionsMarshal.AsSpan(_freeformOutline);
        if (points.Length == 1 && _freeformEdit?.Polygon == true)
        {
            IntPtr pen = NativeSelectorInterop.SelectObject(dc, _borderPen);
            _ = NativeSelectorInterop.MoveToEx(dc, points[0].X - 2, points[0].Y, IntPtr.Zero);
            _ = NativeSelectorInterop.LineTo(dc, points[0].X + 3, points[0].Y);
            _ = NativeSelectorInterop.SelectObject(dc, pen);
        }
        if (points.Length < 2) return;
        IntPtr oldPen = NativeSelectorInterop.SelectObject(dc, _borderPen);
        PaintVisibleOutline(dc, points);
        if (points.Length > 2 && _freeformClosingPen != IntPtr.Zero)
        {
            _ = NativeSelectorInterop.SelectObject(dc, _freeformClosingPen);
            // Keep alternating light/dark pixels visible over both bright and dark windows.
            int mode = NativeSelectorInterop.SetBkMode(dc, 2); // OPAQUE
            uint background = NativeSelectorInterop.SetBkColor(dc, _frameKeyline);
            _ = NativeSelectorInterop.MoveToEx(dc, points[0].X, points[0].Y, IntPtr.Zero);
            _ = NativeSelectorInterop.LineTo(dc, points[^1].X, points[^1].Y);
            _ = NativeSelectorInterop.SetBkColor(dc, background);
            _ = NativeSelectorInterop.SetBkMode(dc, mode);
        }
        _ = NativeSelectorInterop.SelectObject(dc, oldPen);
        SelectorTimeline.Mark?.Invoke("freeform-stroke-submitted");
    }
}
