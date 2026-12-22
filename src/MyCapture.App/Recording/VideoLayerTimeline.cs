using MyCapture.App.Themes;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using MyCapture.Core.Recording;

namespace MyCapture.App.Recording;

/// <summary>
/// A multi-track, distinct-row timeline view of non-destructive video layers.
/// Provides readable rows per layer, compact empty states, body move, and edge trimming.
/// </summary>
internal sealed class VideoLayerTimeline : FrameworkElement
{
    internal const double LabelWidth = 82;
    private const double LayerTrackHeight = 28;
    private const double EmptyTrackHeight = 22;
    private const double BarHeight = 20;
    private const double Gap = 4;
    private const double PaddingTop = 4;
    private const double PaddingBottom = 4;
    private const double HandleZoneWidth = 10;
    private const double MinBarWidth = 24;

    private Brush _background = null!;
    private Brush _track = null!;
    private Brush _textLayer = null!;
    private Brush _frameLayer = null!;
    private Brush _foreground = null!;
    private Brush _textSecondary = null!;
    private Brush _muted = null!;
    private Pen _gridPen = null!;
    private Pen _playheadPen = null!;
    private Brush _surfaceBase = null!;
    private Pen _playheadHaloPen = null!;
    // Row headers carry the layer list's icons instead of the letters T and F, which read as a
    // word of their own next to the row name. The icon is drawn as SymbolIcon draws it.
    private const double RowHeaderLeft = 8;
    private const double RowIconGap = 4;
    // The name may run to 2 DIP short of the track, so a two-digit row name ("텍스트 12",
    // "Frame 12") still fits beside the icon untrimmed.
    internal const double RowNameLeft = RowHeaderLeft + SymbolIcon.InlineSize + RowIconGap;
    internal const double RowNameMaxWidth = LabelWidth - 2 - RowNameLeft;
    private Geometry? _textIcon;
    private Geometry? _frameIcon;
    private Pen _iconPen = null!;
    private readonly Typeface _typeface;

    private IReadOnlyList<TimedTextOverlay> _textLayers = [];
    private IReadOnlyList<FrameEditLayer> _frameLayers = [];
    private int _textLayerCount;
    private int _frameLayerCount;
    private double _durationMs = 1;
    private double _playheadMs;
    private Guid? _selectedId;

    private bool _dragging;
    private DragAction _dragAction = DragAction.None;
    private double _dragInitialStartMs;
    private double _dragInitialEndMs;
    private double _dragStartMouseX;
    private Guid _dragTargetId;
    private bool _dragTargetIsText;
    private TimelineViewport _viewport = new(1, 15);
    private double _keptStartMs;
    private double _keptEndMs = 1;
    private IReadOnlyList<VideoTimeRange> _removedRanges = [];
    private double _dragPlayheadMs;
    private double _dragSpanMs;
    private readonly List<VideoSnapCandidate> _dragSnapCandidates = [];
    private double? _hoverMs;
    private string _hoverText = string.Empty;
    private readonly TimelineVisuals.Marker _marker = new();
    private bool _hoverLocal;
    private double _markerLabelTop = 1;
    private VideoSnapCandidate? _snapGuide;

    internal event EventHandler<double?>? HoverChanged;
    internal event EventHandler<VideoSnapCandidate?>? SnapChanged;
    internal TimelineViewport Viewport => _viewport;
    internal string HoverText => _hoverText;

    internal void SetViewport(TimelineViewport viewport)
    {
        _viewport = viewport;
        InvalidateVisual();
    }

    internal void SetKeptRange(double startMs, double endMs)
    {
        _keptStartMs = startMs;
        _keptEndMs = endMs;
        InvalidateVisual();
    }

    internal void SetRemovedRanges(IReadOnlyList<VideoTimeRange> removedRanges)
    {
        _removedRanges = removedRanges;
        InvalidateVisual();
    }

    internal void SetHover(double? timeMs)
    {
        if (_hoverMs != timeMs)
            _hoverText = timeMs.HasValue ? VideoTimecode.Format(timeMs.Value) : string.Empty;
        _hoverMs = timeMs;
        InvalidateVisual();
    }

    internal void HoverForTest(double x) => UpdateHover(x);

    internal void SetVerticalOffset(double offset)
    {
        _markerLabelTop = offset + 1;
        InvalidateVisual();
    }

    private void UpdateHover(double x)
    {
        _hoverLocal = x >= LabelWidth && x <= ActualWidth;
        SetHover(_hoverLocal ? _viewport.PxToMs(x - LabelWidth, ActualWidth - LabelWidth) : null);
        HoverChanged?.Invoke(this, _hoverMs);
    }

    private void ClearFeedback()
    {
        _hoverLocal = false;
        SetHover(null);
        HoverChanged?.Invoke(this, null);
        _snapGuide = null;
        SnapChanged?.Invoke(this, null);
    }

    internal event EventHandler? LayerSelected;
    internal event EventHandler? LayerTimingChanged;
    internal event EventHandler? LayerTimingInteractionStarted;
    internal event EventHandler? LayerTimingInteractionCompleted;
    internal event EventHandler? TextTimingChanged;
    internal event EventHandler? TextLayerSelected;

    internal Guid? SelectedId => _selectedId;
    internal Guid? SelectedLayerId => _selectedId;
    internal Guid? SelectedTextId => _selectedId;
    internal bool IsDragging => _dragging;

    internal Rect SelectedBarBounds
    {
        get
        {
            for (int i = 0; i < _textLayers.Count; i++)
            {
                if (_textLayers[i].Id == _selectedId) { return GetTextBarRect(i, ActualWidth); }
            }
            for (int i = 0; i < _frameLayers.Count; i++)
            {
                if (_frameLayers[i].Id == _selectedId) { return GetFrameBarRect(i, ActualWidth); }
            }
            return Rect.Empty;
        }
    }

    internal void SelectLayer(Guid? id)
    {
        bool changed = _selectedId != id;
        _selectedId = id;
        if (changed && !SelectedBarBounds.IsEmpty) { BringIntoView(SelectedBarBounds); }
        InvalidateVisual();
    }

    internal void SelectText(Guid? id) => SelectLayer(id);

    internal VideoLayerTimeline()
    {
        RefreshPalette();

        FontFamily uiFont = Application.Current?.TryFindResource("Font.Ui") as FontFamily
            ?? new FontFamily("Segoe UI");
        _typeface = new Typeface(uiFont, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        TimelineVisuals.ObservePalette(this, () => { RefreshPalette(); InvalidateVisual(); });
        KeyboardFocusCue.AddVisibilityChangedHandler(this, (_, _) => { if (IsKeyboardFocused) InvalidateVisual(); });
        Height = ComputeDesiredHeight();
        MinWidth = 240;
        SnapsToDevicePixels = true;
        Focusable = true;
        Cursor = Cursors.Hand;
        ToolTip = UiText.Get("Text_D6FD14107836");
        AutomationProperties.SetName(this, UiText.Get("Text_9D6831D1954E"));
        AutomationProperties.SetHelpText(this, (string)ToolTip);
    }

    private void RefreshPalette()
    {
        _background = ResolveBrush("Timeline.Background", Color.FromRgb(0x0B, 0x0F, 0x17));
        _track = ResolveBrush("Timeline.Track", Color.FromRgb(0x15, 0x1E, 0x2B));
        _textLayer = ResolveBrush("Timeline.TextLayer", Color.FromRgb(0x3B, 0x82, 0xF6));
        _frameLayer = ResolveBrush("Timeline.FrameLayer", Color.FromRgb(0x3F, 0xD8, 0xC9));
        _foreground = ResolveBrush("Timeline.LayerText", Colors.White);
        _textSecondary = ResolveBrush("Text.Secondary", Color.FromRgb(0xC4, 0xCF, 0xDC));
        _muted = ResolveBrush("Text.Secondary", Color.FromRgb(0x8E, 0x9C, 0xAF));
        _gridPen = FrozenPen(ResolveBrush("Timeline.Grid", Color.FromRgb(0x2B, 0x3A, 0x50)), 1);
        _playheadPen = FrozenPen(ResolveBrush("Timeline.Playhead", Colors.White), 2);
        _surfaceBase = ResolveBrush("Surface.Base", Color.FromRgb(0x0B, 0x0F, 0x17));
        _playheadHaloPen = FrozenPen(_surfaceBase, _playheadPen.Thickness + (2 * TimelineVisuals.HaloWidth));
        _textIcon = TryFindResource("Icon.Text") as Geometry;
        _frameIcon = TryFindResource("Icon.Image") as Geometry;
        _iconPen = new Pen(_textSecondary, SymbolIcon.GridStrokeThickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            DashCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        if (_iconPen.CanFreeze) _iconPen.Freeze();
    }

    internal void Initialize(double durationMs)
    {
        _durationMs = Math.Max(1, durationMs);
        _viewport = new TimelineViewport(_durationMs, 15);
        _keptEndMs = _durationMs;
        _playheadMs = 0;
        InvalidateVisual();
    }

    internal void SetLayers(
        IReadOnlyList<TimedTextOverlay> textLayers,
        IReadOnlyList<FrameEditLayer> frameLayers)
    {
        IReadOnlyList<TimedTextOverlay> nextTextLayers = textLayers ?? [];
        IReadOnlyList<FrameEditLayer> nextFrameLayers = frameLayers ?? [];

        double nextHeight = ComputeDesiredHeight(nextTextLayers.Count, nextFrameLayers.Count);
        bool geometryChanged = _textLayerCount != nextTextLayers.Count
            || _frameLayerCount != nextFrameLayers.Count
            || Math.Abs(Height - nextHeight) > 0.001;

        _textLayers = [.. nextTextLayers];
        _frameLayers = [.. nextFrameLayers];
        _textLayerCount = nextTextLayers.Count;
        _frameLayerCount = nextFrameLayers.Count;

        if (geometryChanged)
        {
            Height = nextHeight;
            AutomationProperties.SetHelpText(
                this,
                UiText.Format("Text_060B5907DA2C", _textLayers.Count, _frameLayers.Count, (string)ToolTip));
            InvalidateMeasure();
        }

        bool hasSelected = false;
        if (_selectedId.HasValue)
        {
            for (int i = 0; i < _textLayers.Count; i++)
            {
                if (_textLayers[i].Id == _selectedId.Value)
                {
                    hasSelected = true;
                    break;
                }
            }

            if (!hasSelected)
            {
                for (int i = 0; i < _frameLayers.Count; i++)
                {
                    if (_frameLayers[i].Id == _selectedId.Value)
                    {
                        hasSelected = true;
                        break;
                    }
                }
            }
        }

        if (!hasSelected)
        {
            if (_textLayers.Count > 0)
            {
                _selectedId = _textLayers[0].Id;
            }
            else if (_frameLayers.Count > 0)
            {
                _selectedId = _frameLayers[0].Id;
            }
            else
            {
                _selectedId = null;
            }
        }

        InvalidateVisual();
    }

    internal void SetPlayhead(double sourceTimeMs)
    {
        double next = double.IsFinite(sourceTimeMs)
            ? Math.Clamp(sourceTimeMs, 0, _durationMs)
            : 0;
        if (Math.Abs(next - _playheadMs) < 0.1)
        {
            return;
        }

        _playheadMs = next;
        InvalidateVisual();
    }

    private void DrawRemovedRange(DrawingContext dc, double startMs, double endMs, double width, double height)
    {
        double start = Math.Max(startMs, _viewport.ViewStartMs);
        double end = Math.Min(endMs, _viewport.ViewEndMs);
        if (end <= start) return;
        double left = LabelWidth + _viewport.MsToPx(start, width);
        double right = LabelWidth + _viewport.MsToPx(end, width);
        var bounds = new Rect(left, 0, right - left, height);
        dc.PushClip(new RectangleGeometry(bounds));
        dc.PushOpacity(0.65);
        dc.DrawRectangle(_background, null, bounds);
        dc.Pop();
        for (double x = left - height; x < right; x += 9)
        {
            dc.DrawLine(_gridPen, new Point(x, height), new Point(x + height, 0));
        }
        dc.Pop();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double height = ComputeDesiredHeight();
        double width = double.IsInfinity(availableSize.Width)
            ? MinWidth
            : Math.Max(MinWidth, availableSize.Width);
        return new Size(width, height);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= LabelWidth + 2 || height <= 0)
        {
            return;
        }

        dc.DrawRoundedRectangle(_background, _gridPen, new Rect(0, 0, width, height), 6, 6);
        if (IsKeyboardFocused && KeyboardFocusCue.GetIsVisible(this))
        {
            dc.DrawRoundedRectangle(null, _playheadPen, new Rect(1, 1, width - 2, height - 2), 6, 6);
        }

        double timelineWidth = Math.Max(1, width - LabelWidth);
        double currentTop = PaddingTop;

        // Draw Text Rows. An empty lane shows only when there is no layer at all: next to a
        // frame layer, a "no text layers" row is noise that takes height from the preview.
        if (_textLayers.Count == 0)
        {
            if (_frameLayers.Count == 0)
            {
                DrawEmptyTrack(dc, currentTop, EmptyTrackHeight, UiText.Get("Text_541F62E38579"), _textIcon, timelineWidth);
                currentTop += EmptyTrackHeight + Gap;
            }
        }
        else
        {
            for (int index = 0; index < _textLayers.Count; index++)
            {
                TimedTextOverlay layer = _textLayers[index];
                string rowLabel = _textLayers.Count == 1 ? UiText.Get("Text_541F62E38579") : UiText.Format("Text_AD80E1DD716A", index + 1);
                DrawLayerRow(
                    dc,
                    currentTop,
                    LayerTrackHeight,
                    rowLabel,
                    _textIcon,
                    layer.StartMs,
                    layer.EndMs,
                    OneLine(layer.Text),
                    layer.Id,
                    _textLayer,
                    hatch: false,
                    timelineWidth);
                currentTop += LayerTrackHeight + Gap;
            }
        }

        // Draw Frame Rows
        if (_frameLayers.Count == 0)
        {
            if (_textLayers.Count == 0)
            {
                DrawEmptyTrack(dc, currentTop, EmptyTrackHeight, UiText.Get("Text_01EC445E93F5"), _frameIcon, timelineWidth);
                currentTop += EmptyTrackHeight + Gap;
            }
        }
        else
        {
            for (int index = 0; index < _frameLayers.Count; index++)
            {
                FrameEditLayer layer = _frameLayers[index];
                string rowLabel = _frameLayers.Count == 1 ? UiText.Get("Text_01EC445E93F5") : UiText.Format("Text_F085C7366DEB", index + 1);
                DrawLayerRow(
                    dc,
                    currentTop,
                    LayerTrackHeight,
                    rowLabel,
                    _frameIcon,
                    layer.StartMs,
                    layer.EndMs,
                    layer.Name,
                    layer.Id,
                    _frameLayer,
                    hatch: true,
                    timelineWidth);
                currentTop += LayerTrackHeight + Gap;
            }
        }

        // Layers keep their source times. Shade excluded time across every row, including
        // the bars, without moving or resizing a layer when the video is cut.
        DrawRemovedRange(dc, 0, _keptStartMs, timelineWidth, height);
        DrawRemovedRange(dc, _keptEndMs, _durationMs, timelineWidth, height);
        foreach (VideoTimeRange cut in _removedRanges)
        {
            DrawRemovedRange(dc, cut.StartMs, cut.EndMs, timelineWidth, height);
        }

        // Empty-state text stays readable over excluded time. Layer bars retain their
        // shading above; only the placeholders are drawn after it.
        if (_textLayers.Count == 0 && _frameLayers.Count == 0)
        {
            DrawText(dc, UiText.Get("Text_49931F796C95"), LabelWidth + 12,
                PaddingTop + ((EmptyTrackHeight - 14) / 2.0), _muted, TypeScale.Caption, timelineWidth - 24, _track);
            DrawText(dc, UiText.Get("Text_986A825EE823"), LabelWidth + 12,
                PaddingTop + EmptyTrackHeight + Gap + ((EmptyTrackHeight - 14) / 2.0), _muted, TypeScale.Caption, timelineWidth - 24, _track);
        }

        // Playhead and pointer lines cross the layer bars; a Surface.Base edge on each side
        // keeps them apart from a bar of a similar colour.
        if (_playheadMs >= _viewport.ViewStartMs && _playheadMs <= _viewport.ViewEndMs)
        {
            double playheadX = LabelWidth + _viewport.MsToPx(_playheadMs, timelineWidth);
            dc.DrawLine(_playheadHaloPen, new Point(playheadX, 0), new Point(playheadX, height));
            dc.DrawLine(_playheadPen, new Point(playheadX, 0), new Point(playheadX, height));
        }
        double? marker = _snapGuide?.TimeMs ?? _hoverMs;
        if (marker.HasValue && marker >= _viewport.ViewStartMs && marker <= _viewport.ViewEndMs)
        {
            string? label = _snapGuide is { } snap ? TimelineVisuals.SnapLabel(snap.Kind) : _hoverLocal ? HoverText : null;
            _marker.Draw(this, dc, LabelWidth + _viewport.MsToPx(marker.Value, timelineWidth), height,
                LabelWidth, width, _textSecondary, _background, _textSecondary, label, _markerLabelTop, halo: _surfaceBase);
        }
    }

    private void DrawEmptyTrack(
        DrawingContext dc,
        double top,
        double height,
        string label,
        Geometry? icon,
        double timelineWidth)
    {
        dc.DrawRectangle(_track, null, new Rect(LabelWidth, top, timelineWidth, height));
        dc.DrawLine(_gridPen, new Point(LabelWidth, top), new Point(LabelWidth, top + height));
        DrawRowHeader(dc, top, height, label, icon);
    }

    /// <summary>
    /// The row's icon, as the layer list draws it beside each layer, then its name in the
    /// <see cref="RowNameMaxWidth"/> left beside it.
    /// </summary>
    private void DrawRowHeader(DrawingContext dc, double top, double height, string label, Geometry? icon)
    {
        const double iconSize = SymbolIcon.InlineSize;
        if (icon is not null)
        {
            double scale = iconSize / SymbolIcon.GridSize;
            var place = new MatrixTransform(scale, 0, 0, scale, RowHeaderLeft, top + ((height - iconSize) / 2.0));
            place.Freeze();
            dc.PushTransform(place);
            dc.DrawGeometry(null, _iconPen, icon);
            dc.Pop();
        }

        DrawText(dc, label, RowNameLeft, top + ((height - 14) / 2.0), _textSecondary, TypeScale.Caption, RowNameMaxWidth);
    }

    private void DrawLayerRow(
        DrawingContext dc,
        double top,
        double height,
        string rowLabel,
        Geometry? icon,
        double startMs,
        double endMs,
        string itemLabel,
        Guid layerId,
        Brush layerBrush,
        bool hatch,
        double timelineWidth)
    {
        dc.DrawRectangle(_track, null, new Rect(LabelWidth, top, timelineWidth, height));
        dc.DrawLine(_gridPen, new Point(LabelWidth, top), new Point(LabelWidth, top + height));
        DrawRowHeader(dc, top, height, rowLabel, icon);

        var bar = GetBarRect(startMs, endMs, top + ((height - BarHeight) / 2.0), LabelWidth + timelineWidth);
        if (bar.IsEmpty) return;

        dc.DrawRoundedRectangle(layerBrush, null, bar, 3, 3);
        if (hatch && bar.Width >= 8)
        {
            for (double x = bar.Left - bar.Height; x < bar.Right; x += 10)
            {
                dc.DrawLine(
                    _gridPen,
                    new Point(Math.Max(bar.Left, x), bar.Bottom - Math.Max(0, bar.Left - x)),
                    new Point(Math.Min(bar.Right, x + bar.Height), bar.Top + Math.Max(0, x + bar.Height - bar.Right)));
            }
        }

        if (bar.Width >= 36)
        {
            DrawText(dc, itemLabel, bar.Left + 6, bar.Top + ((bar.Height - 14) / 2.0), _foreground, TypeScale.Caption, bar.Width - 12);
        }

        bool selected = layerId == _selectedId;
        Pen pen = selected ? _playheadPen : _gridPen;
        dc.DrawRoundedRectangle(null, pen, bar, 3, 3);

        double handleWidth = Math.Min(4, bar.Width / 3.0);
        if (handleWidth >= 2)
        {
            if (startMs >= _viewport.ViewStartMs)
                dc.DrawRectangle(_foreground, null, new Rect(bar.Left, bar.Top + 3, handleWidth, bar.Height - 6));
            if (endMs <= _viewport.ViewEndMs)
                dc.DrawRectangle(_foreground, null, new Rect(bar.Right - handleWidth, bar.Top + 3, handleWidth, bar.Height - 6));
        }
    }

    private static double ComputeDesiredHeight(int textCount, int frameCount)
    {
        double text = GetSectionHeight(textCount, frameCount);
        double frame = GetSectionHeight(frameCount, textCount);
        return PaddingTop + text + (text > 0 && frame > 0 ? Gap : 0) + frame + PaddingBottom;
    }

    /// <summary>
    /// One kind's rows. A kind without layers keeps its "no layers" row only while the other
    /// kind is empty too; otherwise it takes no height at all.
    /// </summary>
    private static double GetSectionHeight(int count, int otherCount) =>
        count == 0
            ? (otherCount == 0 ? EmptyTrackHeight : 0)
            : (count * LayerTrackHeight) + ((count - 1) * Gap);

    private double ComputeDesiredHeight() =>
        ComputeDesiredHeight(_textLayers.Count, _frameLayers.Count);

    /// <summary>Where the frame rows start: under the text rows and their gap, if there are any.</summary>
    private double FrameSectionTop()
    {
        double text = GetSectionHeight(_textLayers.Count, _frameLayers.Count);
        return PaddingTop + text + (text > 0 ? Gap : 0);
    }

    private Rect GetTextBarRect(int index, double actualWidth)
    {
        if (index < 0 || index >= _textLayers.Count)
        {
            return Rect.Empty;
        }

        TimedTextOverlay layer = _textLayers[index];
        double top = PaddingTop + (index * (LayerTrackHeight + Gap));
        double barTop = top + ((LayerTrackHeight - BarHeight) / 2.0);
        return GetBarRect(layer.StartMs, layer.EndMs, barTop, actualWidth);
    }

    private Rect GetFrameBarRect(int index, double actualWidth)
    {
        if (index < 0 || index >= _frameLayers.Count)
        {
            return Rect.Empty;
        }

        FrameEditLayer layer = _frameLayers[index];
        double frameSectionTop = FrameSectionTop();
        double top = frameSectionTop + (index * (LayerTrackHeight + Gap));
        double barTop = top + ((LayerTrackHeight - BarHeight) / 2.0);
        return GetBarRect(layer.StartMs, layer.EndMs, barTop, actualWidth);
    }

    private Rect GetBarRect(double startMs, double endMs, double top, double width)
    {
        if (endMs <= _viewport.ViewStartMs || startMs >= _viewport.ViewEndMs) return Rect.Empty;
        double trackWidth = Math.Max(1, width - LabelWidth);
        double left = LabelWidth + _viewport.MsToPx(startMs, trackWidth);
        double right = LabelWidth + _viewport.MsToPx(endMs, trackWidth);
        bool clipped = startMs < _viewport.ViewStartMs || endMs > _viewport.ViewEndMs;
        double barWidth = Math.Min(trackWidth, Math.Max(clipped ? 0 : MinBarWidth, right - left));
        // Even a single frame at the end of the video keeps both handles inside the viewport.
        left = Math.Clamp(left, LabelWidth, LabelWidth + trackWidth - barWidth);
        return new Rect(left, top, barWidth, BarHeight);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new TimelineAutomationPeer(this);

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        InvalidateVisual();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        InvalidateVisual();
    }

    private sealed class TimelineAutomationPeer(VideoLayerTimeline owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => "VideoLayerTimeline";
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;
        protected override bool IsControlElementCore() => true;
    }

    private bool HitTestBar(Point point, out bool isText, out int index, out Rect barRect)
    {
        double width = ActualWidth;
        for (int i = _frameLayers.Count - 1; i >= 0; i--)
        {
            Rect bar = GetFrameBarRect(i, width);
            if (bar.IsEmpty) continue;
            Rect hit = bar;
            hit.Inflate(4, 3);
            if (hit.Contains(point))
            {
                isText = false;
                index = i;
                barRect = bar;
                return true;
            }
        }

        for (int i = _textLayers.Count - 1; i >= 0; i--)
        {
            Rect bar = GetTextBarRect(i, width);
            if (bar.IsEmpty) continue;
            Rect hit = bar;
            hit.Inflate(4, 3);
            if (hit.Contains(point))
            {
                isText = true;
                index = i;
                barRect = bar;
                return true;
            }
        }

        isText = false;
        index = -1;
        barRect = Rect.Empty;
        return false;
    }

    private bool HitTestRow(Point point, out bool isText, out int index)
    {
        double width = ActualWidth;
        if (point.X < 0 || point.X > width)
        {
            isText = false;
            index = -1;
            return false;
        }

        if (_textLayers.Count > 0)
        {
            for (int i = 0; i < _textLayers.Count; i++)
            {
                double top = PaddingTop + (i * (LayerTrackHeight + Gap));
                if (point.Y >= top && point.Y <= top + LayerTrackHeight)
                {
                    isText = true;
                    index = i;
                    return true;
                }
            }
        }

        if (_frameLayers.Count > 0)
        {
            double frameSectionTop = FrameSectionTop();
            for (int i = 0; i < _frameLayers.Count; i++)
            {
                double top = frameSectionTop + (i * (LayerTrackHeight + Gap));
                if (point.Y >= top && point.Y <= top + LayerTrackHeight)
                {
                    isText = false;
                    index = i;
                    return true;
                }
            }
        }

        isText = false;
        index = -1;
        return false;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        ClearFeedback();
        Point point = e.GetPosition(this);

        if (HitTestBar(point, out bool isText, out int index, out Rect bar))
        {
            _ = Focus();
            Guid layerId = isText ? _textLayers[index].Id : _frameLayers[index].Id;
            double startMs = isText ? _textLayers[index].StartMs : _frameLayers[index].StartMs;
            double endMs = isText ? _textLayers[index].EndMs : _frameLayers[index].EndMs;

            _selectedId = layerId;
            NotifyLayerSelected();

            double handleZone = Math.Min(HandleZoneWidth, bar.Width / 3.0);
            if (startMs >= _viewport.ViewStartMs && point.X <= bar.Left + handleZone)
            {
                _dragAction = DragAction.TrimStart;
                Cursor = Cursors.SizeWE;
            }
            else if (endMs <= _viewport.ViewEndMs && point.X >= bar.Right - handleZone)
            {
                _dragAction = DragAction.TrimEnd;
                Cursor = Cursors.SizeWE;
            }
            else
            {
                _dragAction = DragAction.MoveBody;
                Cursor = Cursors.SizeAll;
            }

            _dragInitialStartMs = startMs;
            _dragPlayheadMs = _playheadMs;
            _dragSpanMs = _viewport.VisibleSpanMs;
            LayerTimingInteractionStarted?.Invoke(this, EventArgs.Empty);
            _dragInitialEndMs = endMs;
            _dragStartMouseX = point.X;
            _dragTargetId = layerId;
            _dragTargetIsText = isText;
            PrepareSnapCandidates();
            _dragging = CaptureMouse();
            if (!_dragging)
            {
                _dragAction = DragAction.None;
                Cursor = Cursors.Hand;
            }

            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (HitTestRow(point, out bool rowIsText, out int rowIndex))
        {
            _ = Focus();
            Guid layerId = rowIsText ? _textLayers[rowIndex].Id : _frameLayers[rowIndex].Id;
            _selectedId = layerId;
            NotifyLayerSelected();
            InvalidateVisual();
            e.Handled = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Point point = e.GetPosition(this);

        if (_dragging)
        {
            double timelineWidth = Math.Max(1, ActualWidth - LabelWidth);
            double deltaX = point.X - _dragStartMouseX;
            double deltaMs = (deltaX / timelineWidth) * _dragSpanMs;

            if (_dragTargetIsText)
            {
                TimedTextOverlay? target = null;
                for (int i = 0; i < _textLayers.Count; i++)
                {
                    if (_textLayers[i].Id == _dragTargetId)
                    {
                        target = _textLayers[i];
                        break;
                    }
                }

                if (target is not null)
                {
                    ApplyDrag(out double newStart, out double newEnd, deltaMs);
                    if (Math.Abs(target.StartMs - newStart) > 0.01 || Math.Abs(target.EndMs - newEnd) > 0.01)
                    {
                        target.StartMs = newStart;
                        target.EndMs = newEnd;
                        NotifyTimingChanged();
                        AutomationProperties.SetName(this, UiText.Format("Text_10D733234378", target.StartMs / 1000, target.EndMs / 1000));
                        InvalidateVisual();
                    }
                }
            }
            else
            {
                FrameEditLayer? target = null;
                for (int i = 0; i < _frameLayers.Count; i++)
                {
                    if (_frameLayers[i].Id == _dragTargetId)
                    {
                        target = _frameLayers[i];
                        break;
                    }
                }

                if (target is not null)
                {
                    ApplyDrag(out double newStart, out double newEnd, deltaMs);
                    if (Math.Abs(target.StartMs - newStart) > 0.01 || Math.Abs(target.EndMs - newEnd) > 0.01)
                    {
                        target.StartMs = newStart;
                        target.EndMs = newEnd;
                        NotifyTimingChanged();
                        AutomationProperties.SetName(this, UiText.Format("Text_A89C81DCC2C9", target.StartMs / 1000, target.EndMs / 1000));
                        InvalidateVisual();
                    }
                }
            }

            e.Handled = true;
            return;
        }

        UpdateHover(point.X);
        if (HitTestBar(point, out bool hoverIsText, out int hoverIndex, out Rect hoverBar))
        {
            double handleZone = Math.Min(HandleZoneWidth, hoverBar.Width / 3.0);
            double start = hoverIsText ? _textLayers[hoverIndex].StartMs : _frameLayers[hoverIndex].StartMs;
            double end = hoverIsText ? _textLayers[hoverIndex].EndMs : _frameLayers[hoverIndex].EndMs;
            if ((start >= _viewport.ViewStartMs && point.X <= hoverBar.Left + handleZone)
                || (end <= _viewport.ViewEndMs && point.X >= hoverBar.Right - handleZone))
            {
                Cursor = Cursors.SizeWE;
            }
            else
            {
                Cursor = Cursors.SizeAll;
            }
        }
        else
        {
            Cursor = Cursors.Hand;
        }
    }

    private void PrepareSnapCandidates()
    {
        _dragSnapCandidates.Clear();
        _dragSnapCandidates.Add(new(_dragPlayheadMs, VideoSnapKind.Playhead));
        _dragSnapCandidates.Add(new(_keptStartMs, VideoSnapKind.KeptStart));
        _dragSnapCandidates.Add(new(_keptEndMs, VideoSnapKind.KeptEnd));
        foreach (TimedTextOverlay layer in _textLayers)
        {
            if (layer.Id == _dragTargetId) continue;
            _dragSnapCandidates.Add(new(layer.StartMs, VideoSnapKind.LayerEdge));
            _dragSnapCandidates.Add(new(layer.EndMs, VideoSnapKind.LayerEdge));
        }
        foreach (FrameEditLayer layer in _frameLayers)
        {
            if (layer.Id == _dragTargetId) continue;
            _dragSnapCandidates.Add(new(layer.StartMs, VideoSnapKind.LayerEdge));
            _dragSnapCandidates.Add(new(layer.EndMs, VideoSnapKind.LayerEdge));
        }
    }

    private void ApplyDrag(out double newStart, out double newEnd, double deltaMs)
    {
        VideoLayerDrag action = _dragAction switch
        {
            DragAction.TrimStart => VideoLayerDrag.TrimStart,
            DragAction.TrimEnd => VideoLayerDrag.TrimEnd,
            _ => VideoLayerDrag.Move,
        };
        VideoLayerSnapResult result = VideoLayerSnapping.Apply(_dragInitialStartMs, _dragInitialEndMs,
            deltaMs, _durationMs, action, _viewport, ActualWidth - LabelWidth, _dragSnapCandidates,
            (Keyboard.Modifiers & ModifierKeys.Alt) != 0);
        newStart = result.StartMs;
        newEnd = result.EndMs;
        _snapGuide = result.Snap;
        SnapChanged?.Invoke(this, _snapGuide);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragging)
        {
            _dragging = false;
            ClearFeedback();
            _dragAction = DragAction.None;
            ReleaseMouseCapture();
            Cursor = Cursors.Hand;
            NotifyTimingGestureCompleted();
            e.Handled = true;
        }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (_dragging)
        {
            _dragging = false;
            ClearFeedback();
            _dragAction = DragAction.None;
            Cursor = Cursors.Hand;
            NotifyTimingGestureCompleted();
        }

        base.OnLostMouseCapture(e);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (!_dragging)
        {
            ClearFeedback();
            Cursor = Cursors.Hand;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (e.Key == Key.Escape && _dragging)
        {
            if (_dragTargetIsText)
            {
                for (int i = 0; i < _textLayers.Count; i++)
                {
                    if (_textLayers[i].Id == _dragTargetId)
                    {
                        _textLayers[i].StartMs = _dragInitialStartMs;
                        _textLayers[i].EndMs = _dragInitialEndMs;
                        break;
                    }
                }
            }
            else
            {
                for (int i = 0; i < _frameLayers.Count; i++)
                {
                    if (_frameLayers[i].Id == _dragTargetId)
                    {
                        _frameLayers[i].StartMs = _dragInitialStartMs;
                        _frameLayers[i].EndMs = _dragInitialEndMs;
                        break;
                    }
                }
            }

            _dragging = false;
            ClearFeedback();
            _dragAction = DragAction.None;
            ReleaseMouseCapture();
            Cursor = Cursors.Hand;
            NotifyTimingChanged();
            NotifyTimingGestureCompleted();
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        int totalCount = _textLayers.Count + _frameLayers.Count;
        if (e.Key is Key.Up or Key.Down && totalCount > 0)
        {
            int currentIndex = -1;
            for (int i = 0; i < _textLayers.Count; i++)
            {
                if (_textLayers[i].Id == _selectedId)
                {
                    currentIndex = i;
                    break;
                }
            }

            if (currentIndex < 0)
            {
                for (int i = 0; i < _frameLayers.Count; i++)
                {
                    if (_frameLayers[i].Id == _selectedId)
                    {
                        currentIndex = _textLayers.Count + i;
                        break;
                    }
                }
            }

            if (currentIndex < 0)
            {
                currentIndex = 0;
            }

            int nextIndex = (currentIndex + (e.Key == Key.Up ? totalCount - 1 : 1)) % totalCount;
            if (nextIndex < _textLayers.Count)
            {
                _selectedId = _textLayers[nextIndex].Id;
            }
            else
            {
                _selectedId = _frameLayers[nextIndex - _textLayers.Count].Id;
            }

            NotifyLayerSelected();
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (e.Key is Key.Left or Key.Right && _selectedId.HasValue)
        {
            LayerTimingInteractionStarted?.Invoke(this, EventArgs.Empty);
            bool isStartHandle = !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            double step = Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ? 10 : 100;
            double delta = e.Key == Key.Left ? -step : step;

            for (int i = 0; i < _textLayers.Count; i++)
            {
                if (_textLayers[i].Id == _selectedId.Value)
                {
                    TimedTextOverlay text = _textLayers[i];
                    double target = (isStartHandle ? text.StartMs : text.EndMs) + delta;
                    (text.StartMs, text.EndMs) = TextLayerTiming.Resize(
                        text.StartMs, text.EndMs, _durationMs, isStartHandle, target);
                    NotifyTimingChanged();
                    NotifyTimingGestureCompleted();
                    AutomationProperties.SetName(this, UiText.Format("Text_10D733234378", text.StartMs / 1000, text.EndMs / 1000));
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }
            }

            for (int i = 0; i < _frameLayers.Count; i++)
            {
                if (_frameLayers[i].Id == _selectedId.Value)
                {
                    FrameEditLayer frame = _frameLayers[i];
                    double target = (isStartHandle ? frame.StartMs : frame.EndMs) + delta;
                    (frame.StartMs, frame.EndMs) = TextLayerTiming.Resize(
                        frame.StartMs, frame.EndMs, _durationMs, isStartHandle, target);
                    NotifyTimingChanged();
                    NotifyTimingGestureCompleted();
                    AutomationProperties.SetName(this, UiText.Format("Text_A89C81DCC2C9", frame.StartMs / 1000, frame.EndMs / 1000));
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }
            }
        }
    }

    private void NotifyLayerSelected()
    {
        if (!SelectedBarBounds.IsEmpty) { BringIntoView(SelectedBarBounds); }
        LayerSelected?.Invoke(this, EventArgs.Empty);
        TextLayerSelected?.Invoke(this, EventArgs.Empty);
    }

    private void NotifyTimingChanged()
    {
        LayerTimingChanged?.Invoke(this, EventArgs.Empty);
        TextTimingChanged?.Invoke(this, EventArgs.Empty);
    }

    private void NotifyTimingGestureCompleted()
    {
        LayerTimingInteractionCompleted?.Invoke(this, EventArgs.Empty);
    }

    private void DrawText(
        DrawingContext dc,
        string text,
        double x,
        double y,
        Brush brush,
        double size,
        double maxWidth,
        Brush? background = null)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 0)
        {
            return;
        }

        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            _typeface,
            size,
            brush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip)
        {
            MaxTextWidth = Math.Max(1, maxWidth),
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
        };
        if (background is not null)
        {
            // Only empty placeholders request a backing, so cut hatching cannot cross
            // their glyphs. Keep its two-DIP padding inside the existing empty row.
            double verticalPadding = Math.Clamp(EmptyTrackHeight - ((EmptyTrackHeight - 14) / 2.0) - formatted.Height, 0, 2);
            dc.DrawRectangle(background, null, new Rect(x - 2, y - verticalPadding,
                Math.Min(maxWidth, formatted.Width) + 4, formatted.Height + (2 * verticalPadding)));
        }
        dc.DrawText(formatted, new Point(x, y));
    }

    private static string OneLine(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text.IndexOf('\r') < 0 && text.IndexOf('\n') < 0
            ? text
            : text.Replace('\r', ' ').Replace('\n', ' ');
    }

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private Brush ResolveBrush(string key, Color fallback) =>
        TryFindResource(key) as Brush ?? Frozen(fallback);

    private static Pen FrozenPen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness);
        if (pen.CanFreeze)
        {
            pen.Freeze();
        }

        return pen;
    }

    private enum DragAction
    {
        None,
        TrimStart,
        TrimEnd,
        MoveBody,
    }
}
