using System.Windows.Input;
using MyCapture.App.Themes;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;

namespace MyCapture.App.Capture;

/// <summary>Regions a command puts on the screen instead of a drag, and the keys that work on them.</summary>
internal sealed partial class CaptureOverlayView
{
    private readonly RecentRegionSteps _recentRegions = new();
    // A placed region waits for Enter. A press inside it picks it up, at this offset from its corner.
    private bool _placed;
    private PointD _moveGrip;

    /// <summary>The regions captured earlier in this session, newest first; null leaves their keys unbound.</summary>
    internal Func<IReadOnlyList<RegionHistoryEntry>>? ReadRecentRegions { get; set; }
    internal bool RecentRegionsAvailable => ReadRecentRegions is not null && RatioAvailable && !RecordingSelection;

    private void Place(RectD region)
    {
        ResetRefitCycle();
        _selection = region.ClampTo(FrameBounds).ToPixelBounds();
        _selectedWindow = null;
        ClearHover();
        _placed = true;
        ShowMoveCursor();
        QueueFeedback();
    }

    /// <summary>
    /// An arrow moves what the user is aiming with. During a drag that is the pointer, so the region on the
    /// screen is the one the release captures. A finished region moves by itself. Without a region the arrows
    /// carry the pointer to the next target, and Shift starts a region there.
    /// </summary>
    private void PressArrow(Key key, ModifierKeys modifiers)
    {
        if (_freeformMode) return;
        if (_interaction != InteractionMode.None || _colorPickMode) NudgePointer(key, modifiers);
        else if (_selection is not null) NudgeSelection(key, modifiers);
        else if (modifiers.HasFlag(ModifierKeys.Shift) && !_scrollMode) StartRegionAtPointer(modifiers);
        else NudgePointer(key, modifiers);
    }

    /// <summary>The pointer moves one pixel per arrow (ten with Ctrl), like a selection, and carries a drag along.</summary>
    private void NudgePointer(Key key, ModifierKeys modifiers)
    {
        if (_ended) return;
        double step = Step(modifiers);
        _ = UpdatePointer();
        PointD pointer = _cursorPixel.Offset(_screenBounds.Left, _screenBounds.Top);
        double dx = key switch { Key.Left => -step, Key.Right => step, _ => 0 };
        double dy = key switch { Key.Up => -step, Key.Down => step, _ => 0 };
        var target = new PointD(Math.Clamp(pointer.X + dx, _screenBounds.Left, _screenBounds.Right - 1),
            Math.Clamp(pointer.Y + dy, _screenBounds.Top, _screenBounds.Bottom - 1));
        if (!PlaceCursor(target)) return;
        // Shift slows the mouse down; it must not scale this step or take it back.
        _precisionPointer.Reset();
        PointerMoved();
    }

    private void StartRegionAtPointer(ModifierKeys modifiers)
    {
        if (_ended || _copyingColor) return;
        PointD pointer = UpdatePointer();
        _elements?.Stop();
        Place(ResolvePresetSelection(pointer, PresetSize, FrameBounds)
            ?? SelectionEdits.StartAt(pointer, Step(modifiers), FrameBounds, ActiveRatio, EvenSelection));
    }

    /// <summary>Moves every side of the region, or of the highlighted window, by one pixel (ten with Ctrl).</summary>
    private void InflateSelection(bool grow, ModifierKeys modifiers)
    {
        if (_ended || _copyingColor || _interaction != InteractionMode.None) return;
        if (_selection is null) UpdatePointer();
        if ((_selection ?? _hoverRegion) is not { } region) return;
        // Trimming the edges of a highlighted window still captures that window.
        WindowCandidate? window = _selection is not null ? _selectedWindow : _hoverWholeMonitor ? null : _hoverWindow;
        bool placed = _selection is null || _placed;
        _elements?.Stop();
        Place(SelectionEdits.Inflate(region, grow ? Step(modifiers) : -Step(modifiers), FrameBounds, ActiveRatio, EvenSelection));
        _placed = placed;
        _selectedWindow = window;
    }

    /// <summary>Puts a region captured earlier in this session back on the screen, to adjust or confirm.</summary>
    private void SelectRecentRegion(bool older)
    {
        if (_ended || _copyingColor || _interaction != InteractionMode.None || ReadRecentRegions is not { } read) return;
        (RectD? region, string message) = _recentRegions.Step(older, restart: _selection is null, read,
            _monitors ??= ReadMonitors(), _screenBounds);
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
        if (!_placed || _selection is not { } region || !SelectionEdits.PicksUp(region, point, FrameBounds)) return false;
        Grip(point, region);
        _interaction = InteractionMode.Move;
        return true;
    }

    private void Grip(PointD point, RectD region) => _moveGrip = new PointD(point.X - region.Left, point.Y - region.Top);

    private void MovePlaced(PointD point)
    {
        if (_selection is not { } region) return;
        RectD moved = new RectD(point.X - _moveGrip.X, point.Y - _moveGrip.Y, region.Width, region.Height)
            .ClampTo(FrameBounds).ToPixelBounds();
        if (moved == region) return;
        ResetRefitCycle();
        _selectedWindow = null;
        _selection = moved;
        QueueFeedback();
    }

    /// <summary>The pointer can pick up the region under it, so it shows the move cursor there.</summary>
    private bool OverPlaced => _interaction == InteractionMode.Move || (_placed && _interaction == InteractionMode.None
        && !_scrollMode && !_colorPickMode && !_freeformMode && _selection is { } region
        && SelectionEdits.PicksUp(region, _cursorPixel, FrameBounds));

    private void ShowMoveCursor()
    {
        if (_scrollMode) return;
        Cursor wanted = OverPlaced ? Cursors.SizeAll : Cursors.Cross;
        if (!ReferenceEquals(Cursor, wanted)) Cursor = wanted;
    }
}
