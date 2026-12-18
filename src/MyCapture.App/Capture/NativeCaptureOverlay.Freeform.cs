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
    private IntPtr _freeformClosingPen;
    private RectD _freeformBounds;
    private DispatcherTimer? _freeformFeedbackTimer;
    private bool _freeformFeedbackPending;
    private FreeformEditSession? _freeformEdit;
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
    internal IReadOnlyList<PointD> FreeformPoints => _freeformPoints is { } points ? points : Array.Empty<PointD>();

    private string? ResolvedFreeformUnavailableReason => _freeformUnavailableReason
        ?? (RecordingSelection ? UiText.Get("CaptureFreeform_Recording") : null);

    private void BeginFreeform(PointD point)
    {
        _freeformPoints ??= new List<PointD>(256);
        if (_freeformEdit?.Polygon == true && _freeformPoints.Count > 0)
        {
            AppendFreeform(point);
            return;
        }
        _freeformPoints.Clear();
        _freeformPoints.Add(point);
        _freeformOutline.Clear();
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

    private void AppendFreeform(PointD point, bool filter = false)
    {
        if (_freeformPoints is not { Count: > 0 } points) return;
        if (filter && _freeformEdit is { } edit) point = edit.Filter(points[^1], point);
        if (points[^1] == point) return;
        SelectorTimeline.Mark?.Invoke("freeform-pointer-move");
        PointD previous = points[^1];
        _dib?.AppendFreeformTriangle(points[0], previous, point, Handle);
        // Erase the last provisional edge even where winding stayed nonzero (crossing strokes).
        if (points.Count > 2) InvalidateClosingEdge(points[0], previous);
        if (points.Count >= 2) InvalidateClosingEdge(points[0], point);
        points.Add(point);
        _freeformOutline.Add(OutlinePoint(point));
        double left = Math.Min(_freeformBounds.Left, point.X), top = Math.Min(_freeformBounds.Top, point.Y);
        double right = Math.Max(_freeformBounds.Right, point.X), bottom = Math.Max(_freeformBounds.Bottom, point.Y);
        _freeformBounds = new RectD(left, top, right - left, bottom - top);
        RectD bounds = _freeformBounds.ToPixelBounds();
        _selection = new Int32Rect((int)bounds.X, (int)bounds.Y, (int)bounds.Width, (int)bounds.Height);
        InvalidateFreeformStroke(previous, point);
        _freeformFeedbackPending = true;
    }

    private static System.Drawing.Point OutlinePoint(PointD point) =>
        new((int)Math.Round(point.X), (int)Math.Round(point.Y));

    private void InvalidateClosingEdge(PointD start, PointD end)
    {
        // Never dirty a desktop-sized rectangle just to move a diagonal guide.
        double dx = end.X - start.X, dy = end.Y - start.Y;
        int pieces = Math.Max(1, (int)Math.Ceiling(Math.Max(Math.Abs(dx), Math.Abs(dy)) / 64));
        PointD previous = start;
        for (int i = 1; i <= pieces; i++)
        {
            PointD next = start.Offset(dx * i / pieces, dy * i / pieces);
            InvalidateFreeformStroke(previous, next);
            previous = next;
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

    private void OnFreeformFeedback(object? sender, EventArgs args)
    {
        if (_closed || !_freeformFeedbackPending) return;
        _freeformFeedbackPending = false;
        // Stroke pixels are already invalidated synchronously. Reuse the existing bounded
        // magnifier/readout feedback on a render tick instead of rebuilding it on every move.
        _chrome?.Update(EffectivePointer, _selection);
        UpdateVisualFeedback();
    }

    private bool HandleFreeformEditKey(Key key, ModifierKeys modifiers)
    {
        if (_dragging)
        {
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

    // This is the edit boundary, never the pointer-move path. Restore only the union of the old
    // draft, the new draft and the completed or cancelled outline, then replay pending vertices.
    private void RefreshFreeformDraft()
    {
        _dragging = false;
        _freeformFeedbackTimer?.Stop();
        _freeformFeedbackPending = false;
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
            for (int i = 1; i < vertices.Length; i++) AppendFreeform(vertices[i]);
        }
        FreeformEditGuide = _freeformEdit?.Hint;
        _chrome?.Update(EffectivePointer, _selection);
        UpdateDeferredGuides();
        UpdateVisualFeedback();
    }

    private void CompleteFreeform(bool pinRequested = false, bool release = false)
    {
        if (_freeformPoints is not { } points || (!FreeformStrokeActive && _freeformEdit?.Mask is null)) return;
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
        CompleteSelection(mask.Bounds, pinRequested: pinRequested, freeform: mask);
    }

    internal bool DiscardFreeformStroke(bool leaving = false)
    {
        if (_freeformEdit is not null)
        {
            bool hadSelection = FreeformStrokeActive || _freeformEdit.Mask is not null;
            if (leaving || !FreeformStrokeActive) _freeformEdit = null;
            _freeformPoints?.Clear();
            RefreshFreeformDraft();
            if (Handle != IntPtr.Zero && NativeSelectorInterop.GetCapture() == Handle) _ = NativeSelectorInterop.ReleaseCapture();
            return hadSelection;
        }
        if (!FreeformStrokeActive) return false;
        _dragging = false;
        _freeformFeedbackTimer?.Stop();
        _freeformFeedbackPending = false;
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

    private unsafe void PaintFreeform(IntPtr dc)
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
        // One GDI call even for a long outline. The temporary edge is painted on the
        // display only. Neither the stored stroke nor the source bitmap acquires dashes.
        fixed (System.Drawing.Point* vertices = points)
            _ = NativeSelectorInterop.Polyline(dc, vertices, points.Length);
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
