using System.Windows;
using System.Windows.Media;

namespace MyCapture.App.Capture;

internal sealed partial class NativeCaptureOverlay
{
    private NativePointerFeedback? _visualFeedback;
    private MyCapture.Core.Primitives.RectD? _feedbackModeBarBounds;
    internal bool ShowSelectionGrid { get; set; } = true;
    internal IReadOnlyDictionary<string, Brush> GuidePalette => _palette;
    internal Int32Rect? HorizontalGuideBoundsForTest => _visualFeedback?.Horizontal;
    internal Int32Rect? VerticalGuideBoundsForTest => _visualFeedback?.Vertical;
    internal IReadOnlyList<IntPtr> VisualFeedbackHandlesForTest => _visualFeedback?.Handles ?? [];

    internal void PrepareVisualFeedback()
    {
        if (_closed || Frame is null || _visualFeedback is not null) return;
        _visualFeedback = new NativePointerFeedback(this, _palette, ReadMonitors());
        // C can arrive on the first input turn, before the profiles exist.
        if (Mode == CaptureSelectorMode.Color) RefreshSystemCursor();
        UpdateVisualFeedback();
    }

    internal void SetModeBarFeedbackBounds(MyCapture.Core.Primitives.RectD? bounds)
    {
        _feedbackModeBarBounds = bounds;
        UpdateVisualFeedback();
    }

    internal void UpdateVisualFeedback()
    {
        if (_closed || _visualFeedback is null) return;
        var pointer = _pointerInitialized ? _effectivePointer.Offset(-_bounds.Left, -_bounds.Top) : (MyCapture.Core.Primitives.PointD?)null;
        bool overBar = _pointerInitialized && _feedbackModeBarBounds?.Contains(_effectivePointer) == true;
        bool overPlaced = _pointerInitialized && OverPlaced(_effectivePointer);
        if (overPlaced != _overPlaced)
        {
            // An arrow or a command can put the region under a pointer that is not moving.
            _overPlaced = overPlaced;
            RefreshSystemCursor();
        }
        NativePointerStyle style = Mode switch
        {
            CaptureSelectorMode.Color when IsVisible && _visualFeedback.ColorCursor(EffectivePointer) != IntPtr.Zero
                => NativePointerStyle.None,
            CaptureSelectorMode.Color => NativePointerStyle.Eyedropper,
            CaptureSelectorMode.Scroll => NativePointerStyle.None,
            _ when overPlaced => NativePointerStyle.None,
            _ => NativePointerStyle.Crosshair,
        };
        var marker = _rewindPointer.HasValue && _freeformPoints is { Count: > 0 } points ? points[^1] : SelectionAnchor;
        _visualFeedback.Update(pointer, marker,
            style == NativePointerStyle.Crosshair && ShowSelectionGrid && !_dragging && Selection is null, overBar, style);
    }
}
