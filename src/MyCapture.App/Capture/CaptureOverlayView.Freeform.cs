using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using MyCapture.App.Themes;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;

namespace MyCapture.App.Capture;

internal sealed partial class CaptureOverlayView
{
    private bool _freeformMode;
    private string? _freeformUnavailableReason;
    private List<PointD>? _freeformPoints;
    private CaptureFreeformPreview? _freeformPreview;
    private int _previewEndpoint;
    private FreeformEditSession? _freeformEdit;
    private PointD? _rewindPointer;
    private RectD? _freeformStrokeBounds;

    internal string? FreeformUnavailableReason
    {
        get => _freeformUnavailableReason;
        set
        {
            _freeformUnavailableReason = value;
            if (!FreeformAvailable && _freeformMode) SelectMode(CaptureSelectorMode.Capture);
            ConfigureGuides();
        }
    }

    private string? EffectiveFreeformUnavailableReason => _freeformUnavailableReason
        ?? (RecordingSelection ? UiText.Get("CaptureFreeform_Recording") : null);
    internal bool FreeformAvailable => EffectiveFreeformUnavailableReason is null;
    internal bool FreeformDrawing => _freeformMode && _freeformPoints is { Count: > 0 };
    internal CaptureFreeformPreview? FreeformPreviewForTest => _freeformPreview;
    internal RectD? FreeformStrokeBounds => _freeformStrokeBounds;

    // Prefer the outside of a stroke at its left/top edge, provided the magnifier
    // fits on that side. Both selectors supply positions in their own coordinate space.
    internal static bool KeepMagnifierBeforeStroke(double pointer, double gap, double size, double minimum,
        double strokeStart, double strokeEnd) =>
        pointer - gap - size >= minimum && pointer - gap <= strokeStart && pointer + gap < strokeEnd;

    private void EnterFreeform()
    {
        ClearHover();
        _elements?.Stop();
        _drafts.ResumeFreeform(ref _freeformEdit, ref _freeformPoints);
        _freeformPoints ??= new List<PointD>(256);
        _selection = _freeformEdit?.Mask?.Bounds;
        _freeformStrokeBounds = StrokeBounds(_freeformPoints);
        UpdateRevealedRegion(null);
        if (_freeformPreview is null) EnsureFreeformPreview();
        else RestoreFreeformPreview();
    }

    private static RectD? StrokeBounds(List<PointD> points) => points.Count == 0 ? null :
        FreeformRewind.Bounds(CollectionsMarshal.AsSpan(points));

    private void BeginFreeform(PointD point)
    {
        _rewindPointer = null;
        _freeformEdit?.ResetFilter();
        if (FreeformDrawing && _interaction == InteractionMode.None)
        {
            if (_freeformEdit?.Polygon != true)
            {
                _dragAnchor = _freeformPoints![0];
                _interaction = InteractionMode.Create;
            }
            AppendFreeformPoint(point);
            QueueFeedback();
            return;
        }
        if (_freeformEdit is null) DiscardFreeform();
        PointD edge = ClampEdgePoint(point);
        _dragAnchor = edge;
        EnsureFreeformPreview();
        _freeformPoints!.Add(edge);
        _previewEndpoint = 0;
        _freeformStrokeBounds = new RectD(edge.X, edge.Y, 0, 0);
        if (_freeformEdit?.Polygon == true) _freeformPreview?.Append(edge, edge, edge);
        else _interaction = InteractionMode.Create;
        QueueFeedback();
    }

    private void AppendFreeformPoint(PointD point, bool filter = false)
    {
        if (_freeformPoints is not { Count: > 0 } points) return;
        PointD edge = ClampEdgePoint(point);
        if (_rewindPointer.HasValue)
        {
            if (!FreeformRewind.TryResume(ref _rewindPointer, points[^1], ref edge)) return;
            _drawnAnchor = null;
            QueueFeedback();
        }
        if (_freeformEdit is { Smooth: true, Polygon: false } edit)
        {
            edge = edit.Filter(points[^1], edge, Stopwatch.GetTimestamp(), out PointD corner, finish: !filter);
            if (points[^1] != corner) AppendFreeformVertex(points, corner);
        }
        if (points[^1] != edge) AppendFreeformVertex(points, edge);
    }

    private void AppendFreeformVertex(List<PointD> points, PointD edge)
    {
        points.Add(edge);
        RectD bounds = _freeformStrokeBounds ?? new RectD(edge.X, edge.Y, 0, 0);
        double left = Math.Min(bounds.Left, edge.X), top = Math.Min(bounds.Top, edge.Y);
        _freeformStrokeBounds = new RectD(left, top, Math.Max(bounds.Right, edge.X) - left,
            Math.Max(bounds.Bottom, edge.Y) - top);
        // Keep the original points for capture even if the next frame hasn't run yet.
        // Bound work per live batch and update immediately without a composition host.
        if (!IsLoaded || points.Count - 1 - _previewEndpoint >= 16) FlushFreeformPreview();
        else if (!_feedbackScheduler.IsPending) QueueFeedback();
    }

    private void RewindFreeform(List<PointD> points)
    {
        if (points.Count <= 1) return;
        _rewindPointer ??= _freeformEdit?.LastSample ?? points[^1];
        _freeformEdit?.ResetFilter();
        FreeformRewind trim = FreeformRewind.Measure(CollectionsMarshal.AsSpan(points));
        if (_freeformPreview is { } preview)
        {
            FlushFreeformPreview();
            preview.Rewind(CollectionsMarshal.AsSpan(points), trim);
        }
        trim.Apply(points);
        _previewEndpoint = points.Count - 1;
        _freeformStrokeBounds = StrokeBounds(points);
        _drawnAnchor = null;
        QueueFeedback();
    }

    private void FlushFreeformPreview()
    {
        if (_freeformPreview is null || _freeformPoints is not { } points || points.Count <= _previewEndpoint + 1) return;
        _freeformPreview.AppendRange(points[0], CollectionsMarshal.AsSpan(points)[_previewEndpoint..],
            showClosingEdge: points.Count >= 3);
        _previewEndpoint = points.Count - 1;
    }

    private void DrawFreeform(DrawingContext dc)
    {
        // Each fixed-size tile has its own retained image visual. This selection visual stays
        // empty: reopening it must never dirty the accumulated stroke's full bounding box.
        EnsureFreeformPreview();
        _freeformPreview?.UpdateScale(DipPerPixelX, DipPerPixelY);
    }

    private void EnsureFreeformPreview()
    {
        if (!_freeformMode || _freeformPreview is not null || _frame?.Bitmap is not { } bitmap
            || _selectionBorderPen is null || _innerGlowPen is null || DipPerPixelX <= 0 || DipPerPixelY <= 0) return;
        _freeformPreview = new CaptureFreeformPreview(bitmap, DipPerPixelX, DipPerPixelY,
            _selectionBorderPen, _innerGlowPen, _keylinePen);
        _visuals.Insert(_visuals.IndexOf(_selectionVisual), _freeformPreview.Visual);
        RestoreFreeformPreview();
    }

    private void RestoreFreeformPreview()
    {
        _previewEndpoint = 0;
        if (_freeformPreview is null) return;
        if (_freeformEdit is { } edit) _freeformPreview.SetDraft(edit.Mask, edit.Subtract);
        // Input can precede frozen-frame acquisition. Replay recorded points once on attachment.
        if (_freeformPoints is { Count: > 0 } points)
        {
            if (_freeformEdit?.Polygon == true) _freeformPreview.Append(points[0], points[0], points[0]);
            FlushFreeformPreview();
        }
    }

    private void ReleaseFreeformPreview()
    {
        if (_freeformPreview is { } preview)
        {
            _visuals.Remove(preview.Visual);
            preview.Dispose();
        }
        _freeformPreview = null;
        _freeformPoints = null;
        _freeformEdit = null;
        _freeformStrokeBounds = null;
        _drafts = default;
    }

    private void RebuildFreeformPreview()
    {
        if (_freeformPreview is not { } preview) return;
        _visuals.Remove(preview.Visual);
        preview.Dispose();
        _freeformPreview = null;
        // Palette/DPI changes are infrequent explicit rebuilds. Keep the physical points and
        // replay them against the newly resolved pens, without changing selection or input state.
        EnsureFreeformPreview();
    }

    internal void DiscardFreeform()
    {
        _rewindPointer = null;
        _freeformEdit?.ResetFilter();
        _interaction = InteractionMode.None;
        _freeformPoints?.Clear();
        _previewEndpoint = 0;
        _freeformStrokeBounds = null;
        if (_freeformEdit is null) _freeformPreview?.Clear();
        else RestoreFreeformPreview();
        _selection = _freeformEdit?.Mask?.Bounds;
        if (IsMouseCaptured) Mouse.Capture(null);
        _precisionPointer.Reset();
        QueueFeedback();
    }

    private bool HandleFreeformEditKey(Key key, ModifierKeys modifiers)
    {
        if (_ended || _freeformPoints is not { } points) return false;
        if (_interaction == InteractionMode.Create)
        {
            if (key == Key.Back && modifiers == ModifierKeys.None)
            {
                RewindFreeform(points);
                return true;
            }
            if (key != Key.E || modifiers != ModifierKeys.None) return false;
            _freeformEdit ??= new FreeformEditSession();
        }
        else
        {
            if (!FreeformEditSession.Handle(ref _freeformEdit, key, modifiers, points, FrameBounds)) return false;
            _selection = _freeformEdit?.Mask?.Bounds;
            _freeformStrokeBounds = StrokeBounds(points);
            if (_freeformEdit is null) _freeformPreview?.Clear();
            else RestoreFreeformPreview();
        }
        _staticDirty = true;
        _keyPanelUpdate?.Invoke();
        QueueFeedback();
        return true;
    }

    private void CompleteFreeform(bool pinRequested, bool release = false)
    {
        if (_ended || _copyingColor || _freeformPoints is not { } points) return;
        if (_interaction == InteractionMode.Create && !release && _freeformEdit?.LastSample is { } end)
            AppendFreeformPoint(end);
        _rewindPointer = null;
        FreeformMask? mask;
        if (_freeformEdit is { } edit)
        {
            bool subtract = edit.Subtract;
            bool valid = points.Count == 0 || edit.Add(points, FrameBounds);
            if (edit.Subtract != subtract) _staticDirty = true;
            if (!valid && edit.Polygon) return;
            if (release || !valid || edit.Mask is null)
            {
                DiscardFreeform();
                _keyPanelUpdate?.Invoke();
                return;
            }
            mask = edit.Mask;
        }
        else mask = FreeformMask.Create(points, FrameBounds);
        if (mask is null) { DiscardFreeform(); return; }
        EndSelection();
        EndPointerInteraction();
        SelectionConfirmed?.Invoke(this, new RegionSelectionEventArgs(mask.Bounds)
        {
            FreeformMask = mask,
            PinRequested = pinRequested,
        });
    }

}
