using MyCapture.App.Themes;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;

namespace MyCapture.App.Editing;

/// <summary>
/// The drawing surface: the frozen frame, the dimmer outside the selection, the live
/// annotations, and the selection handles.
/// </summary>
/// <remarks>
/// <para>
/// Fits the frozen frame inside a canvas margin, capped at one device pixel per image
/// pixel. Image coordinates remain physical pixels at every display scale.
/// </para>
/// <para>
/// Annotation coordinates are in <em>selected-image</em> pixels. The surface adds the crop
/// origin to turn them into frozen-frame pixels, then scales to DIP. The controller and the
/// document never see the window's DPI.
/// </para>
/// </remarks>
internal sealed class AnnotationEditorSurface : FrameworkElement
{
    internal const double CanvasInset = 16;
    private const double HandlePixels = 8;
    private static readonly DependencyProperty CropScrimProperty = DependencyProperty.Register(
        "CropScrim", typeof(Brush), typeof(AnnotationEditorSurface), new FrameworkPropertyMetadata(Brushes.Black, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly DependencyProperty CropFrameProperty = DependencyProperty.Register(
        "CropFrame", typeof(Brush), typeof(AnnotationEditorSurface), new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly DependencyProperty CropFrameShadowProperty = DependencyProperty.Register(
        "CropFrameShadow", typeof(Brush), typeof(AnnotationEditorSurface), new FrameworkPropertyMetadata(Brushes.Black, FrameworkPropertyMetadataOptions.AffectsRender));

    // The brush preview's edge: two 1 DIP rings at 70% opacity, the dark one inside the light one.
    private static readonly Pen BrushEdgeDark = EdgePen(Color.FromArgb(0xB3, EditorCursorStyle.Ink.R, EditorCursorStyle.Ink.G, EditorCursorStyle.Ink.B));
    private static readonly Pen BrushEdgeLight = EdgePen(Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF));
    private static readonly Pen StepPreviewShadow = FrozenPen(Brushes.Black, 3);
    private static readonly Pen StepPreviewEdge = FrozenPen(Brushes.White, 1);

    private static Pen FrozenPen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness);
        pen.Freeze();
        return pen;
    }

    private FrozenFrame _frame;
    private RectD _cropRegion;
    private readonly AnnotationEditorController _controller;
    private readonly AnnotationRenderer _renderer;
    private readonly Brush _dimmerBrush;
    private readonly Brush _regionBrush;
    private readonly Brush _handleBrush;
    private readonly Pen _handleEdgePen;
    private readonly Pen _ringPen;
    private readonly Pen _ringEdgePen;
    private readonly Pen _frameDarkPen;
    private readonly Pen _frameLightPen;
    private readonly Pen _cropEdgePen;
    private (double Scale, Point Origin) _cachedFrameLayout;
    private Size _cachedRenderSize;
    private double _pixelsPerDip;
    private Point _deviceOffset;
    private Vector _panOffset;
    private double? _deviceZoom;
    private bool _fitWidth;
    private bool _frameLayoutValid;
    private PointD? _pointerPreviewPoint;
    private DispatcherTimer? _gestureTimer;
    private DispatcherTimer? _qualityTimer;
    private long _lastGesturePaint;
    private static readonly TimeSpan GestureFrame = TimeSpan.FromMilliseconds(6);

    internal AnnotationEditorSurface(
        FrozenFrame frame,
        RectD cropRegion,
        AnnotationEditorController controller,
        AnnotationRenderer renderer)
    {
        _frame = frame ?? throw new ArgumentNullException(nameof(frame));
        _fitWidth = frame.PixelHeight >= 3L * frame.PixelWidth;
        _cropRegion = cropRegion.Normalized();
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        Focusable = false;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        SetResourceReference(CropScrimProperty, "Crop.Scrim");
        SetResourceReference(CropFrameProperty, "Crop.Frame");
        SetResourceReference(CropFrameShadowProperty, "Crop.FrameShadow");

        _dimmerBrush = Resource("Overlay.Dimmer", new SolidColorBrush(Color.FromArgb(115, 0, 0, 0)));
        _regionBrush = Translucent("Text.Primary", Colors.White, 0.12);

        // Keep private follower brushes mutable so an open editor follows theme changes. The marks
        // lie on the capture, not on a panel, so they take the crop frame's white and black.
        // Drawn on every paint; one follower pen each instead of a new one per paint.
        _handleBrush = Resource("Crop.Frame", Brushes.White);
        Brush shadow = Resource("Crop.FrameShadow", Brushes.Black);
        _handleEdgePen = new Pen(shadow, 1);
        _ringPen = new Pen(_handleBrush, 2);
        _ringEdgePen = new Pen(shadow, 4);
        _frameDarkPen = new Pen(Translucent("Crop.FrameShadow", Colors.Black, 0.7), 1);
        _frameLightPen = new Pen(Translucent("Crop.Frame", Colors.White, 0.7), 1);
        _cropEdgePen = new Pen(Resource("Border.Control", Brushes.Gray), 1);
        FitLines();

        AddVisualChild(_draftLayer);
        AddVisualChild(_previewLayer);
        _controller.VisualInvalidated += (_, _) => RequestDocumentPaint();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>The visual frame and crop used by this surface.</summary>
    internal FrozenFrame Frame => _frame;

    internal string? SourceWindowTitle { get; set; }
    internal event EventHandler? FrameLayoutChanged;
    internal CropSelection? PendingCrop { get; set; }
    internal IReadOnlyList<RectD> PendingMosaicRegions { get; set; } = [];
    internal RectD? MosaicGestureRegion { get; set; }

    /// <summary>Updates the transient pointer footprint. It never enters the annotation document.</summary>
    internal void UpdatePointerPreview(PointD? imagePoint, bool visible = true)
    {
        // The eraser's reach is part of its cursor; the surface only marks the annotation it would
        // remove, and repaints only when that annotation changes.
        AnnotationItem? eraserTarget = PendingCrop is null && _controller.Tool == EditorTool.Eraser
            && visible && imagePoint is { } eraserPoint && !_controller.IsErasing
            ? _controller.EraserTargetAt(eraserPoint) : null;
        bool changed = false;
        if (!ReferenceEquals(eraserTarget, _eraserTarget))
        {
            _eraserTarget = eraserTarget;
            changed = true;
        }

        PointD? next = PendingCrop is null
            && _controller.Tool is EditorTool.Pen or EditorTool.Highlighter or EditorTool.StepNumber
            && visible && imagePoint is { } point
            && point.X >= 0 && point.Y >= 0 && point.X <= _cropRegion.Width && point.Y <= _cropRegion.Height
            ? imagePoint : null;
        if (_pointerPreviewPoint != next)
        {
            _pointerPreviewPoint = next;
            changed = true;
        }

        // Hover feedback lives in its own layer above the document: a pointer move redraws only
        // that layer, never the capture, the annotations or their blur layers.
        if (changed && !(_controller.IsDrawingStroke && next.HasValue &&
            (_gestureTimer?.IsEnabled == true || !IsArrangeValid)))
            RedrawPointerPreview();
    }

    private AnnotationItem? _eraserTarget;

    /// <summary>The brush footprint, step badge outline and eraser target frame, above the document.</summary>
    private readonly DrawingVisual _previewLayer = new();

    /// <summary>How many times the pointer preview layer alone was drawn, for tests.</summary>
    internal int PreviewPasses { get; private set; }

    /// <summary>
    /// The document while a gesture is under way: every annotation in a drawing of its own, and the
    /// selection marks above them. Each move then draws anew only what it changes, and the composition
    /// thread passes over the annotations that lie elsewhere. When they share one drawing it fills the
    /// outlines of all of them again for every frame.
    /// </summary>
    private readonly DrawingVisual _draftLayer = new();
    private readonly DrawingVisual _chromeLayer = new();
    private Layers? _layers;

    /// <summary>The drawing of each annotation, and what they were painted from.</summary>
    private sealed record Layers(AnnotationItem[] Items, DrawingVisual[] Drawings, (double Scale, Point Origin) Layout, double PixelsPerDip);

    internal int DocumentPasses { get; private set; }

    protected override int VisualChildrenCount => 2;

    protected override Visual GetVisualChild(int index) =>
        index switch
        {
            0 => _draftLayer,
            1 => _previewLayer,
            _ => throw new ArgumentOutOfRangeException(nameof(index)),
        };

    private void RedrawPointerPreview()
    {
        PreviewPasses++;
        using DrawingContext dc = _previewLayer.RenderOpen();
        if (ActualWidth > 0 && ActualHeight > 0) DrawPointerPreview(dc);
    }

    /// <summary>Document and draft paints, excluding pointer-only feedback.</summary>
    internal int RenderPasses { get; private set; }

    /// <summary>The annotation the eraser marks as the one a click would remove, for tests.</summary>
    internal AnnotationItem? EraserTarget => _eraserTarget;

    internal Rect? BrushOutlineDip
    {
        get
        {
            if (_pointerPreviewPoint is not { } point || PendingCrop is not null
                || _controller.Tool is not (EditorTool.Pen or EditorTool.Highlighter)) return null;
            return BrushPreviewBounds(ToSurfacePoint(point), _controller.BrushThickness, DipPerPixel);
        }
    }

    private static Pen EdgePen(Color color)
    {
        var pen = new Pen(new SolidColorBrush(color), 1);
        pen.Freeze();
        return pen;
    }

    internal static Rect BrushPreviewBounds(Point centre, double strokeWidth, double dipPerPixel)
    {
        double diameter = Math.Max(0, strokeWidth * dipPerPixel);
        return new Rect(centre.X - diameter / 2, centre.Y - diameter / 2, diameter, diameter);
    }

    /// <summary>
    /// Replaces the base bitmap and crop (a rotation swaps width and height) and repaints.
    /// Only the editor's document-rotation action may call this.
    /// </summary>
    internal void ReplaceFrame(FrozenFrame frame, RectD cropRegion)
    {
        _frame = frame ?? throw new ArgumentNullException(nameof(frame));
        RestoreScaling();
        _cropRegion = cropRegion.Normalized();
        _panOffset = default;
        _deviceZoom = null;
        // Restoring the saved rotation and crop can replace the original before first layout.
        _fitWidth = !IsLoaded && frame.PixelHeight >= 3L * frame.PixelWidth;
        _frameLayoutValid = false;
        InvalidateVisual();
    }

    internal RectD CropRegion => _cropRegion;

    /// <summary>Device-independent units per frozen-frame physical pixel.</summary>
    internal double DipPerPixel => FrameLayout.Scale;

    /// <summary>Top-left DIP of the fitted, letterboxed frame.</summary>
    internal Point FrameOrigin => FrameLayout.Origin;

    internal Vector PanOffset => _panOffset;

    // Physical screen pixels per image pixel. Null follows the fitted layout through
    // resizes and DPI transitions. Explicit zoom keeps 100% at one device pixel.
    internal double DeviceZoom => DipPerPixel * _pixelsPerDip;

    internal void ZoomAt(Point anchor, double? zoom)
    {
        if (zoom is not null && (!double.IsFinite(zoom.Value) || zoom <= 0)) return;
        (double scale, Point origin) = FrameLayout;
        if (zoom is not null)
        {
            double fit = CalculateFrameLayout(RenderSize, new Size(_frame.PixelWidth, _frame.PixelHeight),
                _pixelsPerDip, _deviceOffset).Scale * _pixelsPerDip;
            zoom = Math.Clamp(zoom.Value, Math.Min(0.05, fit), 16);
            if (_deviceZoom == zoom) return;
        }
        if (zoom.HasValue && (DeviceZoom < 1 || zoom < 1)) StartInteractiveScaling();
        else RestoreScaling();
        _deviceZoom = zoom;
        _fitWidth = false;
        _panOffset = default;
        _frameLayoutValid = false;
        if (zoom is not null && scale > 0)
        {
            // Preserve the source point under the cursor through the same transform
            // used by drawing, hit tests, crop handles and live captions.
            Point target = anchor - (anchor - origin) * (DipPerPixel / scale);
            _panOffset = target - FrameOrigin;
            _frameLayoutValid = false;
        }
        RequestDocumentPaint(dragging: zoom.HasValue && DeviceZoom < 1);
        FrameLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void PanTo(Vector offset, bool dragging = false)
    {
        if (_panOffset == offset) return;
        _panOffset = offset;
        _frameLayoutValid = false;
        RequestDocumentPaint(dragging);
    }

    private (double Scale, Point Origin) FrameLayout
    {
        get
        {
            Size renderSize = RenderSize;
            // Arrange can be followed by a coordinate read before SizeChanged is dispatched.
            // This cheap size check also covers that interval without consulting the tree.
            if (!_frameLayoutValid || _cachedRenderSize != renderSize)
            {
                if (_deviceZoom is double zoom)
                {
                    double x = Math.Round((renderSize.Width * _pixelsPerDip - _frame.PixelWidth * zoom) / 2 + _deviceOffset.X);
                    double y = Math.Round((renderSize.Height * _pixelsPerDip - _frame.PixelHeight * zoom) / 2 + _deviceOffset.Y);
                    _cachedFrameLayout = (zoom / _pixelsPerDip,
                        new Point((x - _deviceOffset.X) / _pixelsPerDip, (y - _deviceOffset.Y) / _pixelsPerDip));
                }
                else
                {
                    _cachedFrameLayout = CalculateFrameLayout(renderSize,
                        new Size(_frame.PixelWidth, _frame.PixelHeight), _pixelsPerDip, _deviceOffset, _fitWidth);
                }
                if (_panOffset != default)
                {
                    // Retain enough of the image to pick it back up. Snap the
                    // translation to device pixels just like the fitted origin.
                    (double scale, Point origin) = _cachedFrameLayout;
                    _panOffset = new Vector(
                        ClampPan(_panOffset.X, origin.X, _frame.PixelWidth * scale, renderSize.Width),
                        ClampPan(_panOffset.Y, origin.Y, _frame.PixelHeight * scale, renderSize.Height));
                    _cachedFrameLayout = (scale, origin + _panOffset);
                }
                _cachedRenderSize = renderSize;
                _frameLayoutValid = true;
            }
            return _cachedFrameLayout;
        }
    }

    private double ClampPan(double offset, double origin, double frame, double viewport)
    {
        double visible = Math.Min(48, Math.Min(frame, viewport));
        double lower = Math.Ceiling((visible - frame - origin) * _pixelsPerDip);
        double upper = Math.Floor((viewport - visible - origin) * _pixelsPerDip);
        return Math.Clamp(Math.Round(offset * _pixelsPerDip), Math.Min(0, lower), Math.Max(0, upper)) / _pixelsPerDip;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        LayoutUpdated += OnLayoutUpdated;
        RefreshDeviceOffset(invalidateVisual: true);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        LayoutUpdated -= OnLayoutUpdated;
        RestoreScaling();
        if (_gestureTimer?.IsEnabled == true) InvalidateVisual();
        ResetGesturePaint();
    }

    // WPF can run layout and OnRender for every raw mouse sample. Keep the first
    // move immediate, then combine only paints, never points or resize operations.
    // A one-shot timer paints the last point if the user pauses before releasing.
    internal void RequestDocumentPaint(bool dragging = false)
    {
        if (!IsVisible || !(dragging || _controller.HasPointerGesture))
        {
            ResetGesturePaint();
            InvalidateVisual();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        TimeSpan remaining = GestureFrame - Stopwatch.GetElapsedTime(_lastGesturePaint, now);
        if (_lastGesturePaint == 0 || remaining <= TimeSpan.Zero)
        {
            _gestureTimer?.Stop();
            _lastGesturePaint = now;
            PaintGesture();
            return;
        }
        if (_gestureTimer is null)
        {
            _gestureTimer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher);
            _gestureTimer.Tick += (_, _) =>
            {
                _gestureTimer.Stop();
                _lastGesturePaint = Stopwatch.GetTimestamp();
                PaintGesture();
            };
        }
        if (_gestureTimer.IsEnabled) return;
        _gestureTimer.Interval = remaining;
        _gestureTimer.Start();
    }

    private void PaintGesture()
    {
        if (_layers is { } layers && IsArrangeValid && PaintsLayers && FrameLayout == layers.Layout
            && _controller.Document.Items.SequenceEqual(layers.Items))
        {
            RenderPasses++;
            foreach (AnnotationItem item in _controller.GestureItems)
            {
                if (Array.IndexOf(layers.Items, item) is not (>= 0 and var at)) continue;
                foreach (int cover in _renderer.CoversChangedBy(item)) PaintAgain(layers, cover);
                PaintAgain(layers, at);
            }

            PaintChromeLayer();
            RedrawPointerPreview();
        }
        else InvalidateVisual();
    }

    /// <summary>
    /// Whether what a gesture changes is painted apart from the rest. A moving blur needs a complete
    /// cache pass so previously covered pixels remain protected.
    /// </summary>
    private bool PaintsLayers
    {
        get
        {
            bool marks = MosaicGestureRegion is not null || PendingCrop is not null;
            if (!(marks || _controller.HasPointerGesture) || _controller.EditingText is not null) return false;
            foreach (AnnotationItem item in _controller.GestureItems)
            {
                if (item is BlurAnnotation) return false;
            }

            return true;
        }
    }

    private void PaintAgain(Layers layers, int at)
    {
        using DrawingContext dc = layers.Drawings[at].RenderOpen();
        _renderer.RenderAgain(dc, layers.Items[at], at, layers.PixelsPerDip, _frame.Bitmap, _controller.IsMovingSelection);
    }

    private void PaintChromeLayer()
    {
        using DrawingContext dc = _chromeLayer.RenderOpen();
        DrawChrome(dc);
    }

    private void ResetGesturePaint()
    {
        _gestureTimer?.Stop();
        _lastGesturePaint = 0;
    }

    private void OnLayoutUpdated(object? sender, EventArgs e) => RefreshDeviceOffset(invalidateVisual: true);

    private void RefreshDeviceOffset(bool invalidateVisual)
    {
        Point deviceOffset = default;
        // Layout rounding normally places this surface on whole device pixels. Include
        // fractional layout offsets, but not the entrance animation's RenderTransform:
        // moving the whole editor must not change its available canvas or image scale.
        // Only layout/render notifications walk the tree; pointer-coordinate reads reuse it.
        if (PresentationSource.FromVisual(this) is { RootVisual: Visual root, CompositionTarget: { } target })
        {
            Vector layoutOffset = default;
            for (Visual? visual = this; visual is not null && !ReferenceEquals(visual, root);
                visual = VisualTreeHelper.GetParent(visual) as Visual)
                layoutOffset += VisualTreeHelper.GetOffset(visual);
            deviceOffset = target.TransformToDevice.Transform(new Point(layoutOffset.X, layoutOffset.Y));
        }
        if (_deviceOffset == deviceOffset) return;
        _deviceOffset = deviceOffset;
        _frameLayoutValid = false;
        if (invalidateVisual) InvalidateVisual();
        FrameLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Fits and centres the frame on the device grid; the offset is in device pixels.</summary>
    internal static (double Scale, Point Origin) CalculateFrameLayout(
        Size viewport, Size pixels, double pixelsPerDip, Point deviceOffset = default, bool fitWidth = false)
    {
        double dpi = double.IsFinite(pixelsPerDip) && pixelsPerDip > 0 ? pixelsPerDip : 1;
        if (viewport.Width <= 0 || viewport.Height <= 0 || pixels.Width <= 0 || pixels.Height <= 0)
            return (1 / dpi, new Point());

        // Round the available bounds inward so snapping never consumes the crop grab margin.
        // For a normal rounded layout these are exactly the 16-DIP inset boundaries.
        double left = (Math.Ceiling(CanvasInset * dpi + deviceOffset.X) - deviceOffset.X) / dpi;
        double top = (Math.Ceiling(CanvasInset * dpi + deviceOffset.Y) - deviceOffset.Y) / dpi;
        double right = (Math.Floor((viewport.Width - CanvasInset) * dpi + deviceOffset.X) - deviceOffset.X) / dpi;
        double bottom = (Math.Floor((viewport.Height - CanvasInset) * dpi + deviceOffset.Y) - deviceOffset.Y) / dpi;
        double widthScale = (right - left) / pixels.Width;
        // Long scrolling captures start at the top, including narrow phone captures.
        // Keep pictures that already fit at native size and respect the zoom ceiling.
        double scale = Math.Max(double.Epsilon, fitWidth && pixels.Height / dpi > bottom - top
            ? Math.Min(16 / dpi, widthScale)
            : Math.Min(1 / dpi, Math.Min(widthScale, (bottom - top) / pixels.Height)));
        double x = (Math.Round((viewport.Width - pixels.Width * scale) / 2 * dpi + deviceOffset.X) - deviceOffset.X) / dpi;
        double y = (Math.Round((viewport.Height - pixels.Height * scale) / 2 * dpi + deviceOffset.Y) - deviceOffset.Y) / dpi;
        double lastX = (Math.Floor((right - pixels.Width * scale) * dpi + deviceOffset.X + 1e-9) - deviceOffset.X) / dpi;
        double lastY = (Math.Floor((bottom - pixels.Height * scale) * dpi + deviceOffset.Y + 1e-9) - deviceOffset.Y) / dpi;
        if (right >= left) x = Math.Clamp(x, left, Math.Max(left, lastX));
        if (bottom >= top) y = Math.Clamp(y, top, Math.Max(top, lastY));
        return (scale, new Point(x, y));
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _pixelsPerDip = newDpi.PixelsPerDip;
        FitLines();
        _frameLayoutValid = false;
        RefreshDeviceOffset(invalidateVisual: false);
        InvalidateVisual();
        FrameLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (IsLoaded && _deviceZoom is null && sizeInfo.PreviousSize.Width > 0 && DeviceZoom < 1)
            StartInteractiveScaling();
        _frameLayoutValid = false;
        FrameLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private void StartInteractiveScaling()
    {
        // At 4K and above WPF's fast filter can retain a full-size texture
        // per closed editor. Combine zoom paints without switching filters there.
        if (!IsLoaded || (long)_frame.PixelWidth * _frame.PixelHeight >= 3840L * 2160) return;
        if (_qualityTimer is null)
        {
            _qualityTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(160),
            };
            _qualityTimer.Tick += (_, _) => RestoreScaling();
        }
        _qualityTimer.Stop();
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.LowQuality);
        _qualityTimer.Start();
    }

    private void RestoreScaling()
    {
        _qualityTimer?.Stop();
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
    }

    internal Rect FrameRectDip
    {
        get
        {
            Point origin = FrameOrigin;
            double scale = DipPerPixel;
            return new Rect(
                origin.X,
                origin.Y,
                _frame.PixelWidth * scale,
                _frame.PixelHeight * scale);
        }
    }

    /// <summary>Maps a point on the surface (DIP) to selected-image pixel coordinates.</summary>
    internal PointD ToImagePoint(Point dip)
    {
        (double scale, Point origin) = FrameLayout;
        scale = Math.Max(double.Epsilon, scale);
        double framePixelX = (dip.X - origin.X) / scale;
        double framePixelY = (dip.Y - origin.Y) / scale;
        return new PointD(
            RestorePixelBoundary(framePixelX - _cropRegion.Left, dip.X, origin.X, scale, _cropRegion.Left),
            RestorePixelBoundary(framePixelY - _cropRegion.Top, dip.Y, origin.Y, scale, _cropRegion.Top));
    }

    private static double RestorePixelBoundary(double image, double dip, double origin, double scale, double cropOffset)
    {
        double integer = Math.Round(image);
        if (!double.IsFinite(integer) || image == integer) return image;
        double framePixel = integer + cropOffset;
        double scaled = framePixel * scale;
        double projected = origin + scaled;
        if (!double.IsFinite(projected)) return image;

        // Qualify the integer in DIP space using the same forward map as ToSurfacePoint.
        // One ULP for each rounded input/intermediate covers the local affine round trip:
        // the DIP input, frame origin, scaled displacement, and pixel+crop addition
        // (the last error is converted to DIP). This is a representation-error budget,
        // not a fixed image-pixel snap radius. Positions outside this local roundoff
        // envelope retain their continuous coordinates.
        double budget = Ulp(dip) + Ulp(origin) + Ulp(scaled) + Ulp(framePixel) * scale;
        // If adjacent pixel boundaries cannot be distinguished at this magnitude/zoom,
        // keep the continuous coordinate instead of choosing an ambiguous integer.
        return double.IsFinite(budget) && budget < scale / 2 && Math.Abs(projected - dip) <= budget
            ? integer : image;

        static double Ulp(double value)
        {
            double magnitude = Math.Abs(value);
            return Math.BitIncrement(magnitude) - magnitude;
        }
    }

    /// <summary>Maps a selected-image pixel point to a point on the surface (DIP).</summary>
    internal Point ToSurfacePoint(PointD imagePoint)
    {
        double scale = DipPerPixel;
        Point origin = FrameOrigin;
        return new Point(
            origin.X + ((imagePoint.X + _cropRegion.Left) * scale),
            origin.Y + ((imagePoint.Y + _cropRegion.Top) * scale));
    }

    /// <summary>Maps a selected-image pixel rect to a rect on the surface (DIP).</summary>
    internal Rect ToSurfaceRect(RectD imageRect)
    {
        RectD n = imageRect.Normalized();
        Point topLeft = ToSurfacePoint(new PointD(n.Left, n.Top));
        double scale = DipPerPixel;
        return new Rect(topLeft.X, topLeft.Y, n.Width * scale, n.Height * scale);
    }

    /// <summary>Crop region in surface (DIP) coordinates.</summary>
    internal Rect CropRectDip
    {
        get
        {
            Point origin = FrameOrigin;
            double scale = DipPerPixel;
            return new Rect(
                origin.X + (_cropRegion.Left * scale),
                origin.Y + (_cropRegion.Top * scale),
                _cropRegion.Width * scale,
                _cropRegion.Height * scale);
        }
    }

    /// <summary>Sample the visible document, including privacy layers but not editor handles or pointer feedback.</summary>
    internal ColorRgba SampleCanvasPixel(int x, int y)
    {
        // The renderer notes what its last pass laid where, which the layers rely on.
        _layers = null;
        // Render just one source pixel at its native resolution. Compositing the same
        // layers as the live canvas also keeps a pending blur's opaque cover in place.
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.PushTransform(new TranslateTransform(-x, -y));
            dc.DrawImage(_frame.Bitmap, new Rect(0, 0, _frame.PixelWidth, _frame.PixelHeight));
            _renderer.Render(dc, _controller.Document, _pixelsPerDip, blurSource: _frame.Bitmap);
            SourceWindowTitleRenderer.Draw(dc, SourceWindowTitle, _cropRegion.Width, _cropRegion.Height);
            dc.Pop();
        }
        var target = new RenderTargetBitmap(1, 1, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        var pixel = new byte[4];
        new FormatConvertedBitmap(target, PixelFormats.Bgra32, null, 0).CopyPixels(pixel, 4, 0);
        return new ColorRgba(pixel[3], pixel[2], pixel[1], pixel[0]);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        RenderPasses++;
        DocumentPasses++;
        RefreshDeviceOffset(invalidateVisual: false);

        if (ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        // Frozen monitor background, fitted uniformly inside the available surface. Capture
        // overlays naturally fill this rectangle; resizable gallery editors may letterbox it.
        dc.DrawImage(_frame.Bitmap, FrameRectDip);

        // Dim everything outside the selected crop so the editable area is unmistakable.
        DrawDimmerOutside(dc, CropRectDip);

        // Annotations are drawn in image-pixel space, clipped to the crop, via one transform.
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double scale = DipPerPixel;
        Point origin = FrameOrigin;

        var clip = new RectangleGeometry(new Rect(0, 0, _cropRegion.Width, _cropRegion.Height));
        clip.Freeze();
        var place = new MatrixTransform(scale, 0, 0, scale,
            origin.X + (_cropRegion.Left * scale),
            origin.Y + (_cropRegion.Top * scale));
        place.Freeze();

        _draftLayer.Children.Clear();
        _layers = null;
        if (PaintsLayers)
        {
            var items = new DrawingVisual { Transform = place, Clip = clip };
            _draftLayer.Children.Add(items);
            _layers = new Layers([.. _controller.Document.Items], new DrawingVisual[_controller.Document.Items.Count], FrameLayout, pixelsPerDip);
            Render(dc, at => Open(items, _layers.Drawings[at] = new DrawingVisual()));
            using (DrawingContext title = Open(items, new DrawingVisual())) DrawTitle(title);
            using (DrawingContext edge = Open(_draftLayer, new DrawingVisual())) DrawCropEdge(edge);
            PaintChromeLayer();
            _draftLayer.Children.Add(_chromeLayer);
        }
        else
        {
            dc.PushTransform(place);
            dc.PushClip(clip);
            Render(dc, null);
            DrawTitle(dc);
            dc.Pop();
            dc.Pop();
            DrawCropEdge(dc);
            DrawChrome(dc);
        }

        RedrawPointerPreview();

        // The editor's frame always starts at the selection origin, so the frame bitmap is the
        // base capture in annotation pixel space that blur layers sample. A caption being typed
        // keeps its committed plate and outline under the live box, which draws its glyphs.
        void Render(DrawingContext to, Func<int, DrawingContext>? layerOf) =>
            _renderer.Render(to, _controller.Document, pixelsPerDip, _controller.EditingText, _frame.Bitmap,
                _controller.LiveTextForPaint(), _controller.LiveTextScroll, _controller.IsMovingSelection, zoom: DeviceZoom, layerOf: layerOf);

        void DrawTitle(DrawingContext to) =>
            SourceWindowTitleRenderer.Draw(to, SourceWindowTitle, _cropRegion.Width, _cropRegion.Height);

        static DrawingContext Open(DrawingVisual parent, DrawingVisual layer)
        {
            parent.Children.Add(layer);
            return layer.RenderOpen();
        }
    }

    private void DrawCropEdge(DrawingContext dc)
    {
        // Where the capture ends, for one as light or as dark as the canvas around it. The line lies
        // outside the capture and is no heavier than a control's, so it does not pass for a border
        // the capture itself has.
        double half = LineDip / 2;
        dc.DrawRectangle(null, _cropEdgePen, Rect.Inflate(ToDevicePixels(CropRectDip), half, half));
    }

    /// <summary>One DIP in whole device pixels, so that a line does not blur across two of them.</summary>
    private double LineDip => Math.Max(1, Math.Round(_pixelsPerDip, MidpointRounding.AwayFromZero)) / _pixelsPerDip;

    private void FitLines() =>
        _handleEdgePen.Thickness = _frameDarkPen.Thickness = _frameLightPen.Thickness = _cropEdgePen.Thickness = LineDip;

    /// <summary>The smallest rectangle on whole device pixels that holds <paramref name="area"/>.</summary>
    private Rect ToDevicePixels(Rect area)
    {
        double left = Math.Floor((area.Left * _pixelsPerDip) + _deviceOffset.X + 1e-6);
        double top = Math.Floor((area.Top * _pixelsPerDip) + _deviceOffset.Y + 1e-6);
        double right = Math.Ceiling((area.Right * _pixelsPerDip) + _deviceOffset.X - 1e-6);
        double bottom = Math.Ceiling((area.Bottom * _pixelsPerDip) + _deviceOffset.Y - 1e-6);
        return new Rect((left - _deviceOffset.X) / _pixelsPerDip, (top - _deviceOffset.Y) / _pixelsPerDip,
            Math.Max(0, right - left) / _pixelsPerDip, Math.Max(0, bottom - top) / _pixelsPerDip);
    }

    /// <summary>
    /// A dark line with a light one around it, as the brush preview has: one of the two shows on any
    /// capture, and the pair is lighter than the marks it surrounds.
    /// </summary>
    /// <param name="outside">
    /// Whether both lines lie outside <paramref name="area"/>, which is then seen whole. Otherwise
    /// they lie on either side of its edge, where the handles are centred.
    /// </param>
    private void DrawFrame(DrawingContext dc, Rect area, bool outside = false)
    {
        double line = LineDip, dark = outside ? line / 2 : -line / 2;
        Rect edge = ToDevicePixels(area);
        dc.DrawRectangle(null, _frameDarkPen, Rect.Inflate(edge, dark, dark));
        dc.DrawRectangle(null, _frameLightPen, Rect.Inflate(edge, dark + line, dark + line));
    }

    /// <summary>A white square with a dark edge, as the crop frame has.</summary>
    private void DrawHandle(DrawingContext dc, Point center)
    {
        double line = LineDip, size = Math.Round((HandlePixels + 1) * _pixelsPerDip) / _pixelsPerDip;
        double x = (Math.Round(((center.X - (size / 2)) * _pixelsPerDip) + _deviceOffset.X) - _deviceOffset.X) / _pixelsPerDip;
        double y = (Math.Round(((center.Y - (size / 2)) * _pixelsPerDip) + _deviceOffset.Y) - _deviceOffset.Y) / _pixelsPerDip;
        dc.DrawRectangle(_handleBrush, _handleEdgePen, new Rect(x + (line / 2), y + (line / 2), size - line, size - line));
    }

    private void DrawChrome(DrawingContext dc)
    {
        if (PendingCrop is { } pending) DrawPendingCrop(dc, pending);
        else DrawSelectionAdorner(dc);
        foreach (RectD region in PendingMosaicRegions) DrawRegion(dc, region);
        if (MosaicGestureRegion is { } gesture) DrawRegion(dc, gesture);
    }

    private void DrawPointerPreview(DrawingContext dc)
    {
        if (BrushOutlineDip is { } brush)
        {
            dc.PushClip(new RectangleGeometry(CropRectDip));
            var center = new Point(brush.X + brush.Width / 2, brush.Y + brush.Height / 2);
            double radius = brush.Width / 2;
            // The footprint follows the true size, even for a subpixel brush, and shows the colour
            // the stroke will have. While a stroke is drawn its own head is already there, so only
            // the edge stays (a highlighter's translucent head would otherwise be doubled).
            if (!_controller.IsDrawingStroke)
            {
                ColorRgba ink = _controller.BrushInk;
                if (_controller.Tool == EditorTool.Highlighter) ink = _renderer.HighlighterTip(ink, _pointerPreviewPoint!.Value, _frame.Bitmap);
                dc.DrawEllipse(ink.ToBrush(), null, center, radius, radius);
            }

            // Only the contrast edge has a fixed DIP width. A dark and a light ring sit just
            // outside the footprint, so the edge reads on light and dark captures alike and never
            // covers the colour inside it.
            dc.DrawEllipse(null, BrushEdgeDark, center, radius + 0.5, radius + 0.5);
            dc.DrawEllipse(null, BrushEdgeLight, center, radius + 1.5, radius + 1.5);
            dc.Pop();
        }
        else if (_pointerPreviewPoint is { } point && PendingCrop is null
            && _controller.Tool == EditorTool.StepNumber
            && _controller.ResolvePointerIntent(point).Action == PointerAction.AddStepNumber
            && _controller.StepNumberPreviewBounds(point) is { } badge)
        {
            Rect bounds = ToSurfaceRect(badge);
            // Where the badge will lie, in the shape it will have.
            double corner = _controller.NextStepLook == AnnotationLook.Classic ? 0 : bounds.Width / 2;
            dc.DrawRoundedRectangle(null, StepPreviewShadow, bounds, corner, corner);
            dc.DrawRoundedRectangle(null, StepPreviewEdge, bounds, corner, corner);
        }

        if (_eraserTarget is { } target && PendingCrop is null && _controller.Tool == EditorTool.Eraser
            && _controller.Document.Items.Contains(target))
        {
            // The frame the selection tool draws around a selected annotation, without handles.
            DrawItemFrame(dc, target);
        }
    }

    private void DrawItemFrame(DrawingContext dc, AnnotationItem item)
    {
        Rect frame = ToSurfaceRect(PointerIntentGeometry.SelectionFrame(item, DipPerPixel));
        if (item is not TextAnnotation { RotationDegrees: not 0 } text)
        {
            DrawFrame(dc, frame);
            return;
        }

        Point center = ToSurfacePoint(text.Rect.Center);
        dc.PushTransform(new RotateTransform(text.RotationDegrees, center.X, center.Y));
        DrawFrame(dc, frame);
        dc.Pop();
    }

    /// <summary>An area being dragged out, for a selection or a mosaic.</summary>
    private void DrawRegion(DrawingContext dc, RectD region)
    {
        Rect bounds = ToSurfaceRect(region);
        dc.DrawRectangle(_regionBrush, null, bounds);
        DrawFrame(dc, bounds, outside: true);
    }

    private void DrawPendingCrop(DrawingContext dc, CropSelection pending)
    {
        Rect bounds = ToSurfaceRect(pending.Region);
        DrawDimmerOutside(dc, bounds, (Brush)GetValue(CropScrimProperty));
        var frame = (Brush)GetValue(CropFrameProperty);
        var shadow = (Brush)GetValue(CropFrameShadowProperty);
        var outline = new Pen(frame, 1);
        dc.DrawRectangle(null, new Pen(shadow, 3), bounds);
        dc.DrawRectangle(null, outline, bounds);
        if (pending.IsDragging)
        {
            for (int index = 1; index <= 2; index++)
            {
                double x = bounds.Left + bounds.Width * index / 3;
                double y = bounds.Top + bounds.Height * index / 3;
                dc.DrawLine(outline, new Point(x, bounds.Top), new Point(x, bounds.Bottom));
                dc.DrawLine(outline, new Point(bounds.Left, y), new Point(bounds.Right, y));
            }
        }
        foreach (Point center in HandleCenters(bounds))
            dc.DrawRectangle(frame, new Pen(shadow, 1), new Rect(center.X - 4, center.Y - 4, 8, 8));
        RectD pixels = pending.Region.ToPixelBounds();
        var label = new FormattedText($"{pixels.Width} × {pixels.Height} px",
            UiText.Culture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), TypeScale.Caption, frame, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        double left = Math.Clamp(bounds.Left + (bounds.Width - label.Width) / 2, 4, Math.Max(4, ActualWidth - label.Width - 12));
        double top = bounds.Bottom + 10 + label.Height < ActualHeight ? bounds.Bottom + 10 : Math.Max(4, bounds.Bottom - label.Height - 14);
        dc.DrawRoundedRectangle(shadow, null, new Rect(left - 5, top - 3, label.Width + 10, label.Height + 6), 3, 3);
        dc.DrawText(label, new Point(left, top));
    }

    private void DrawDimmerOutside(DrawingContext dc, Rect crop, Brush? scrim = null)
    {
        Brush brush = scrim ?? _dimmerBrush;
        Rect bounds = new(0, 0, ActualWidth, ActualHeight);
        Rect visibleCrop = Rect.Intersect(bounds, crop);
        if (visibleCrop.IsEmpty)
        {
            dc.DrawRectangle(brush, null, bounds);
            return;
        }

        DrawIfPositive(dc, new Rect(0, 0, ActualWidth, visibleCrop.Top), brush);
        DrawIfPositive(dc, new Rect(
            0,
            visibleCrop.Bottom,
            ActualWidth,
            Math.Max(0, ActualHeight - visibleCrop.Bottom)), brush);
        DrawIfPositive(dc, new Rect(0, visibleCrop.Top, visibleCrop.Left, visibleCrop.Height), brush);
        DrawIfPositive(dc, new Rect(
            visibleCrop.Right,
            visibleCrop.Top,
            Math.Max(0, ActualWidth - visibleCrop.Right),
            visibleCrop.Height), brush);
    }

    private static void DrawIfPositive(DrawingContext dc, Rect rect, Brush brush)
    {
        if (rect.Width > 0 && rect.Height > 0)
        {
            dc.DrawRectangle(brush, null, rect);
        }
    }

    private void DrawSelectionAdorner(DrawingContext dc)
    {
        if (_controller.MarqueeBounds is { } marquee) DrawRegion(dc, marquee);
        AnnotationItem? selected = _controller.Selected;
        if (selected is null || _controller.EditingText is not null)
        {
            return;
        }

        if (_controller.SelectedItems.Count > 1)
        {
            DrawFrame(dc, ToSurfaceRect(_controller.SelectionPaintedBounds!.Value.Inflate(
                PointerIntentGeometry.FrameOffsetDip / Math.Max(0.0001, DipPerPixel))));
            return;
        }

        if (selected is not PolylineAnnotation { Points.Count: 2 } line)
        {
            // Handles show a selection by themselves. A line between them would run through the text
            // beside the annotation, as if that text were struck out.
            IReadOnlyList<SelectionHandle> handles = _controller.GetSelectionHandles(DipPerPixel);
            if (handles.Count == 0) DrawItemFrame(dc, selected);
            foreach (SelectionHandle handle in handles) DrawHandle(dc, ToSurfacePoint(handle.Position));
            return;
        }

        // The rings pass behind an arrow's heads, so a head keeps the pixels it has unselected
        // however small the image scale makes it.
        Geometry? behindHeads = OutsideArrowHeads(line);
        if (behindHeads is not null) dc.PushClip(behindHeads);
        foreach (SelectionHandle handle in _controller.GetSelectionHandles(DipPerPixel))
        {
            // Only strokes: the line remains visible through each ring.
            Point center = ToSurfacePoint(handle.Position);
            dc.DrawEllipse(null, _ringEdgePen, center, HandlePixels / 2, HandlePixels / 2);
            dc.DrawEllipse(null, _ringPen, center, HandlePixels / 2, HandlePixels / 2);
        }

        if (behindHeads is not null) dc.Pop();
    }

    /// <summary>
    /// The surface outside <paramref name="line"/>'s arrowheads and a margin of
    /// <see cref="ArrowHeadClearancePixels"/> device pixels around them, or <see langword="null"/>
    /// when it has none.
    /// </summary>
    private Geometry? OutsideArrowHeads(PolylineAnnotation line)
    {
        var heads = new GeometryGroup();
        foreach (Geometry head in AnnotationRenderer.ArrowHeads(line)) heads.Children.Add(head);
        if (heads.Children.Count == 0) return null;
        double scale = Math.Max(0.0001, DipPerPixel);
        // Widened in image pixels, the heads' own space, by as many image pixels as the margin's
        // device pixels take at this image scale; the union is then placed on the surface.
        double margin = ArrowHeadClearancePixels / Math.Max(0.0001, VisualTreeHelper.GetDpi(this).PixelsPerDip) / scale;
        Point origin = ToSurfacePoint(default);
        // Round joins keep the margin even around each corner, the tip included.
        var clear = new CombinedGeometry(GeometryCombineMode.Union, heads,
            heads.GetWidenedPathGeometry(new Pen(Brushes.Black, 2 * margin) { LineJoin = PenLineJoin.Round }))
        {
            Transform = new MatrixTransform(scale, 0, 0, scale, origin.X, origin.Y),
        };
        var everything = new RectangleGeometry(new Rect(0, 0, Math.Max(1, ActualWidth), Math.Max(1, ActualHeight)));
        var outside = new CombinedGeometry(GeometryCombineMode.Exclude, everything, clear);
        outside.Freeze();
        return outside;
    }

    /// <summary>
    /// How far the endpoint rings stop short of an arrowhead, in device pixels. A pixel that a head
    /// touches lies within the pixel's diagonal (about 1.41) of the head, so past this margin neither
    /// edge's anti-aliasing reaches it, and it keeps the colour it has unselected.
    /// </summary>
    private const double ArrowHeadClearancePixels = 1.5;

    private static IEnumerable<Point> HandleCenters(Rect rect)
    {
        double cx = (rect.Left + rect.Right) / 2;
        double cy = (rect.Top + rect.Bottom) / 2;
        yield return new Point(rect.Left, rect.Top);
        yield return new Point(cx, rect.Top);
        yield return new Point(rect.Right, rect.Top);
        yield return new Point(rect.Right, cy);
        yield return new Point(rect.Right, rect.Bottom);
        yield return new Point(cx, rect.Bottom);
        yield return new Point(rect.Left, rect.Bottom);
        yield return new Point(rect.Left, cy);
    }

    private static Brush Resource(string key, Brush fallback) => Themes.ThemeBrushes.Follow(key, fallback);

    /// <summary>A private brush that follows a token's colour at an opacity of its own.</summary>
    private static Brush Translucent(string key, Color fallback, double opacity)
    {
        Brush brush = Themes.ThemeBrushes.Follow(key, fallback);
        if (!brush.IsFrozen) brush.Opacity = opacity;
        return brush;
    }
}
