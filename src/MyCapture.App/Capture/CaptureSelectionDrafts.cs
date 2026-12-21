using MyCapture.Core.Primitives;

namespace MyCapture.App.Capture;

/// <summary>
/// Selections parked for the lifetime of one frozen desktop. Only the active tool owns its
/// selection, so cancelling or replacing it cannot resurrect a stale copy on the next switch.
/// </summary>
internal struct CaptureSelectionDrafts
{
    private RectD? _rectangle;
    private FreeformEditSession? _edit;
    private List<PointD>? _points;

    internal RectD? SwitchRectangle(CaptureSelectorMode from, CaptureSelectorMode to, RectD? selection, bool window)
    {
        // Capture and text share the same adjustable rectangle. A window click needs a clear
        // selection for hit testing. Never remember a scroll viewport or a mask's bounding box.
        if (from is CaptureSelectorMode.Capture or CaptureSelectorMode.Text &&
            selection is { Width: >= 2, Height: >= 2 })
            _rectangle = selection;
        if (window || to is not (CaptureSelectorMode.Capture or CaptureSelectorMode.Text)) return null;
        RectD? restored = _rectangle;
        _rectangle = null;
        return restored;
    }

    internal void PauseFreeform(ref FreeformEditSession? edit, ref List<PointD>? points)
    {
        _edit = edit;
        _points = points;
        edit = null;
        points = null;
    }

    internal bool ResumeFreeform(ref FreeformEditSession? edit, ref List<PointD>? points)
    {
        edit = _edit;
        points = _points;
        _edit = null;
        _points = null;
        return edit is not null || points is { Count: > 0 };
    }
}
