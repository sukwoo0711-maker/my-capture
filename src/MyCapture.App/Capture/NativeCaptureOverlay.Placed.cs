using System.Windows.Input;
using MyCapture.App.Themes;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;

namespace MyCapture.App.Capture;

/// <summary>Regions a command puts on the screen instead of a drag, and the keys that work on them.</summary>
internal sealed partial class NativeCaptureOverlay
{
    private readonly RecentRegionSteps _recentRegions = new();
    // A placed region waits for Enter. A press inside it picks it up, at this offset from its corner.
    private bool _placed, _overPlaced;
    private PointD? _moveGrip;

    /// <summary>The regions captured earlier in this session, newest first; null leaves their keys unbound.</summary>
    internal Func<IReadOnlyList<RegionHistoryEntry>>? ReadRecentRegions { get; set; }
    internal bool RecentRegionsAvailable => ReadRecentRegions is not null && RatioAvailable && !RecordingSelection;

    private void Place(RectD region)
    {
        ResetRefitCycle();
        _selectedWindow = null;
        ClearHover();
        _placed = true;
        SetSelection(region);
    }

    /// <summary>
    /// An arrow moves what the user is aiming with. During a drag that is the pointer, so the region on the
    /// screen is the one the release captures. A finished region moves by itself. Without a region the arrows
    /// carry the pointer to the next target, and Shift starts a region there.
    /// </summary>
    private void PressArrow(Key key, ModifierKeys modifiers)
    {
        if (Mode == CaptureSelectorMode.Freeform) return;
        if (_dragging || Mode == CaptureSelectorMode.Color) NudgePointer(key, modifiers);
        else if (Selection is not null) NudgeSelection(key, modifiers);
        else if (modifiers.HasFlag(ModifierKeys.Shift) && Mode != CaptureSelectorMode.Scroll) StartRegionAtPointer(modifiers);
        else NudgePointer(key, modifiers);
    }

    private void StartRegionAtPointer(ModifierKeys modifiers)
    {
        if (_copyingColor || Frame is null) return;
        PointD pointer = Pointer();
        _elements?.Stop();
        Place(CaptureOverlayView.ResolvePresetSelection(pointer, PresetSize, FrameBounds)
            ?? SelectionEdits.StartAt(pointer, Step(modifiers), FrameBounds, ActiveRatio, RecordingSelection));
    }

    /// <summary>Moves every side of the region, or of the highlighted window, by one pixel (ten with Ctrl).</summary>
    private void InflateSelection(bool grow, ModifierKeys modifiers)
    {
        if (_dragging || _copyingColor || Frame is null) return;
        if (Selection is null) RefreshHover();
        if ((Selection ?? _hoverRegion) is not { } region) return;
        // Trimming the edges of a highlighted window still captures that window.
        WindowCandidate? window = Selection is not null ? _selectedWindow : _hoverWholeMonitor ? null : _hoverWindow;
        bool placed = Selection is null || _placed;
        _elements?.Stop();
        Place(SelectionEdits.Inflate(region, grow ? Step(modifiers) : -Step(modifiers), FrameBounds, ActiveRatio, RecordingSelection));
        _placed = placed;
        _selectedWindow = window;
    }

    /// <summary>Puts a region captured earlier in this session back on the screen, to adjust or confirm.</summary>
    private void SelectRecentRegion(bool older)
    {
        if (_dragging || _copyingColor || Frame is null || ReadRecentRegions is not { } read) return;
        (RectD? region, string message) = _recentRegions.Step(older, restart: Selection is null, read, ReadMonitors(), _bounds);
        if (region is { } placed)
        {
            _elements?.Stop();
            Place(placed);
        }
        ShowToast(message, region is null ? FeedbackKind.Result : FeedbackKind.Echo, "MyCapture.Capture.RecentRegion");
    }

    private static double Step(ModifierKeys modifiers) => modifiers.HasFlag(ModifierKeys.Control) ? 10 : 1;

    /// <summary>A press inside a placed region moves it; anywhere else it starts a new one.</summary>
    private bool PickUpPlaced(PointD point)
    {
        if (!_placed || Selection is not { } region || !SelectionEdits.PicksUp(region, point, FrameBounds)) return false;
        Grip(point, region);
        _dragging = true;
        _lastDragChrome = null;
        return true;
    }

    private void Grip(PointD point, RectD region) => _moveGrip = new PointD(point.X - region.Left, point.Y - region.Top);

    /// <summary>The region stays where it was let go, still waiting for Enter.</summary>
    private void PutDownPlaced()
    {
        _moveGrip = null;
        _dragging = false;
        StopDragChromeTimer();
        _lastDragChrome = null;
        UpdateVisualFeedback();
        _chrome?.Update(EffectivePointer, _selection);
    }

    /// <summary>The pointer can pick up the region under it, so it shows the move cursor there.</summary>
    private bool OverPlaced(PointD screenPoint) => _moveGrip.HasValue || (_placed && !_dragging
        && Mode is CaptureSelectorMode.Capture or CaptureSelectorMode.Text && Selection is { } region
        && SelectionEdits.PicksUp(region, screenPoint.Offset(-_bounds.Left, -_bounds.Top), FrameBounds));

    /// <summary>Enter and the pin key take the region on the screen, else the highlighted window or monitor.</summary>
    private void ConfirmTarget(bool pinRequested)
    {
        if (Selection is null && !_dragging)
        {
            RefreshHover();
            if (_hoverRegion is { } hover)
            {
                _elements?.Stop(); _selectedWindow = _hoverWindow;
                CompleteSelection(hover, _hoverWholeMonitor, pinRequested); return;
            }
        }
        if (_selection.Width >= 2 && _selection.Height >= 2)
            CompleteSelection(new RectD(_selection.X, _selection.Y, _selection.Width, _selection.Height), pinRequested: pinRequested);
    }
}
