using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Themes;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Core.Settings;

namespace MyCapture.App.Capture;

internal sealed partial class NativeSelectorChrome
{
    // A WPF composition fence on the mouse dispatcher can hold back even a native
    // WM_PAINT. Render the moving surfaces on an STA during drags and colour sampling.
    // The capture bitmap never leaves this thread. Only a 15 x 15 sample is sent.
    private sealed record PreviewInput(CaptureGuideArea Area, PointD Pointer, Int32Rect Selection,
        string Text, double Width, bool Rounded, bool LensRounded, byte[]? Sample,
        int X, int Y, int CropX, int CropY, int Columns, int Rows);
    private sealed record PreviewFrame(PreviewInput Input, BitmapSource? Chip, BitmapSource? Lens,
        double Inset, double ImageWidth, string? ColorReadout);
    private enum PreviewKind { None, Rectangle, Freeform, Color }
    private PreviewKind _previewKind;

    private PreviewKind RequestedPreview(NativeCaptureOverlay owner)
    {
        if (!_showingWindows || _sizeWindow is null || _previewUnavailable || owner.IsClosed)
            return PreviewKind.None;
        if (owner.UseRectanglePreview) return PreviewKind.Rectangle;
        if (owner.UseFreeformPreview) return PreviewKind.Freeform;
        return owner.Mode == CaptureSelectorMode.Color && owner.ChromeStrategy == NativeSelectorChromeStrategy.Retained
            && _magnifierWindow is not null && _magnifierSource is not null ? PreviewKind.Color : PreviewKind.None;
    }

    private readonly record struct PreviewKey(PointD Pointer, Int32Rect Selection,
        SelectionRatio Ratio, CaptureGuideArea Area, bool Magnifier, int GuideRevision);
    private FreeformPreviewWorker<PreviewInput, PreviewFrame>? _preview;
    private PreviewKey? _lastPreview;
    private bool _previewUnavailable, _parkedForStroke;
    private readonly PreviewPart _chipPreview = new(), _lensPreview = new();
    internal int FreeformFrames { get; private set; }
    internal int RectangleFrames { get; private set; }
    internal bool HasRectanglePreview => _previewKind == PreviewKind.Rectangle;
    internal bool FreeformPreviewVisible => _parkedForStroke && _previewKind == PreviewKind.Freeform;
    internal bool ColorPreviewVisible => _parkedForStroke && _previewKind == PreviewKind.Color;
    internal string? PresentedColorForTest { get; private set; }
    internal bool RectanglePreviewVisible => _parkedForStroke && HasRectanglePreview;
    internal Int32Rect PreviewChipBounds => _chipPreview.Bounds;
    internal Int32Rect PreviewLensBounds => _lensPreview.Bounds;
    internal Action? BeforePreviewRenderForTest { get; set; }
    internal bool PreviewUnavailableForTest => _previewUnavailable;
    internal Int32Rect PresentedSelectionForTest { get; private set; }
    internal PointD? PresentedPointerForTest { get; private set; }

    private static (double X, double Y) MagnifierOrigin(NativeCaptureOverlay owner, PointD pointer,
        Int32Rect selection, CaptureGuideArea area, double imageWidth, double imageHeight)
    {
        double imageX = pointer.X + 20, imageY = pointer.Y + 22, margin = 8 * area.Scale;
        double left = owner.ScreenBounds.Left + selection.X, top = owner.ScreenBounds.Top + selection.Y;
        bool outline = owner.Mode == CaptureSelectorMode.Freeform && selection.Width > 0 && selection.Height > 0;
        if (imageX + imageWidth > area.WorkArea.Right - margin || (outline &&
            CaptureOverlayView.KeepMagnifierBeforeStroke(pointer.X, 20, imageWidth, area.WorkArea.Left + margin,
                left, left + selection.Width))) imageX = pointer.X - 20 - imageWidth;
        if (imageY + imageHeight > area.WorkArea.Bottom - margin || (outline &&
            CaptureOverlayView.KeepMagnifierBeforeStroke(pointer.Y, 22, imageHeight, area.WorkArea.Top + margin,
                top, top + selection.Height))) imageY = pointer.Y - 22 - imageHeight;
        imageX = Math.Clamp(imageX, area.WorkArea.Left + margin, Math.Max(area.WorkArea.Left + margin, area.WorkArea.Right - imageWidth - margin));
        imageY = Math.Clamp(imageY, area.WorkArea.Top + margin, Math.Max(area.WorkArea.Top + margin, area.WorkArea.Bottom - imageHeight - margin));
        return (imageX, imageY);
    }

    private FreeformPreviewWorker<PreviewInput, PreviewFrame> CreatePreview(NativeCaptureOverlay owner)
    {
        var palette = CaptureGuidePalette.Resolve().ToDictionary(p => p.Key, p => p.Value);
        var reticle = _magnifierAdornment?.ReticleBrush ?? palette["CaptureGuide.MagnifierBorder"];
        if (!reticle.IsFrozen) reticle = (Brush)reticle.GetCurrentValueAsFrozen();
        palette["Surface.Floating"] = CaptureWindowExclusion.OpaqueBackground();
        foreach (string key in palette.Keys.ToArray())
            if (!palette[key].IsFrozen) palette[key] = (Brush)palette[key].GetCurrentValueAsFrozen();
        FontFamily ui = _size.FontFamily;
        FontFamily mono = Application.Current?.TryFindResource("Font.Mono") as FontFamily ?? new FontFamily("Consolas");
        CaptureGuideArea[] areas = _pointerAreas.ToArray();
        double scale = _scale;
        int width = (int)owner.ScreenBounds.Width, height = (int)owner.ScreenBounds.Height;
        var beforeRender = BeforePreviewRenderForTest;
        ColorFormat? format = _previewKind == PreviewKind.Color ? owner.ReadColorFormat() : null;
        FreeformPreviewRaster? raster = null;
        return new(_size.Dispatcher, Render, PresentDragPreview, PreviewFailed);

        PreviewFrame Render(PreviewInput input)
        {
            beforeRender?.Invoke();
            raster ??= new FreeformPreviewRaster(palette, ui, mono, reticle, width, height, areas, scale);
            double dpi = input.Area.Scale;
            var chip = input.Width > 0 ? raster.SizeChip(input.Text, input.Width, dpi, input.Rounded) : null;
            var lens = input.Sample is { } pixels ? raster.Magnifier(dpi, input.LensRounded, input.X, input.Y,
                input.CropX, input.CropY, input.Columns, input.Rows, pixels, format) : null;
            return new(input, chip, lens, raster.MagnifierInset, raster.MagnifierImageWidth, raster.ColorReadout);
        }
    }

    private bool SubmitDragPreview(PreviewKind kind, NativeCaptureOverlay owner, PointD pointer, Int32Rect selection,
        CaptureGuideArea area, bool rounded)
    {
        try
        {
            bool color = kind == PreviewKind.Color;
            PreviewKey? key = kind is PreviewKind.Rectangle or PreviewKind.Color
                ? new(pointer, selection, owner.ActiveRatio, area, owner.MagnifierShown, _guideRevision) : null;
            if (key.HasValue && key == _lastPreview) return true;
            if (_preview is null)
            {
                StopReadoutChipFrame();
                StopHoverTabFrame();
                _tabRequestedTarget = _tabRequestedShown = null;
                _previewKind = kind;
                _preview = CreatePreview(owner);
            }
            string text = color ? string.Empty : CaptureOverlayView.FormatReadout(selection.Width, selection.Height, owner.ActiveRatio)
                .Replace(" × ", " × ", StringComparison.Ordinal);
            double width = !color && selection.Width > 0 && selection.Height > 0
                ? Math.Ceiling((ReadoutTextWidth(text) + 2 * ReadoutPaddingX) * area.Scale - 0.0001) / area.Scale : 0;
            int x = 0, y = 0, cropX = 0, cropY = 0, columns = 0, rows = 0;
            bool lensRounded = false;
            byte[]? sample = null;
            if (owner.MagnifierShown && _magnifierWindow is { } lens && _magnifierSource is { } source)
            {
                lensRounded = _geometry[lens].Rounded;
                columns = Math.Min(15, source.PixelWidth);
                rows = Math.Min(15, source.PixelHeight);
                x = Math.Clamp((int)(pointer.X - owner.ScreenBounds.Left), 0, source.PixelWidth - 1);
                y = Math.Clamp((int)(pointer.Y - owner.ScreenBounds.Top), 0, source.PixelHeight - 1);
                cropX = Math.Clamp(x - columns / 2, 0, source.PixelWidth - columns);
                cropY = Math.Clamp(y - rows / 2, 0, source.PixelHeight - rows);
                sample = new byte[15 * 15 * 4];
                source.CopyPixels(new Int32Rect(cropX, cropY, columns, rows), sample, 15 * 4, 0);
            }
            _lastPreview = key;
            _preview.Submit(new(area, pointer, selection, text, width, rounded, lensRounded, sample,
                x, y, cropX, cropY, columns, rows));
            // A hover tab names the old window, not this rectangle. Retire it
            // as soon as the drag clears the click threshold, even on a cold STA.
            if (_readoutVisible && (color || (HasRectanglePreview && _sizePanel.ShowsHoverTab)))
            {
                _readoutVisible = false;
                ParkPreviewWindow(_sizeWindow!, owner.ScreenBounds);
            }
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            PreviewFailed(error);
            return false;
        }
    }

    private void PreviewFailed(Exception error)
    {
        System.Diagnostics.Trace.TraceWarning("Selector preview fallback: {0}", error.GetType().Name);
        _previewUnavailable = true;
        StopDragPreview();
        if (_owner is not { } owner) return;
        if (owner.UseFreeformPreview) owner.RetryFreeformFeedback();
        else if (owner.UseRectanglePreview || owner.Mode == CaptureSelectorMode.Color)
        {
            // A failed blend may be inside WM_PAINT, and a stationary pointer
            // will send no more messages. Restore WPF on the next dispatcher turn.
            _ = _size.Dispatcher.InvokeAsync(() =>
            {
                if (_previewUnavailable && ReferenceEquals(_owner, owner) && _showingWindows &&
                    (owner.UseRectanglePreview || owner.Mode == CaptureSelectorMode.Color))
                    Update(owner.EffectivePointer, owner.SelectionRectangle);
            }, System.Windows.Threading.DispatcherPriority.Input);
        }
    }

    private void PresentDragPreview(PreviewFrame frame)
    {
        if (_owner is not { } owner || _preview is not { } worker || !_showingWindows ||
            _previewKind != RequestedPreview(owner)) return;
        var f = frame.Input;
        var area = f.Area;
        RectD screen = owner.ScreenBounds;
        if (!_parkedForStroke)
        {
            _parkedForStroke = true;
            StopReadoutChipFrame();
            StopHoverTabFrame();
            if (_readoutVisible || !HasRectanglePreview) ParkPreviewWindow(_sizeWindow!, screen);
            if (!ReferenceEquals(_preview, worker)) return;
            if (_magnifierWindow is { } window) ParkPreviewWindow(window, screen);
            if (!ReferenceEquals(_preview, worker)) return;
            _magnifierParked = true;
        }
        var s = f.Selection;
        Rect chip = frame.Chip is null ? Rect.Empty : PlaceReadout(
            new Rect(screen.Left + s.X, screen.Top + s.Y, s.Width, s.Height),
            new Size(f.Width, ReadoutHeight), area, AnchorChipOnScreen(owner), TopChromeOnScreen());
        _chipPreview.Replace(owner, frame.Chip, chip.Left, chip.Top);
        double left = 0, top = 0;
        if (frame.Lens is { } lens)
        {
            (double x, double y) = MagnifierOrigin(owner, f.Pointer, s, area, frame.ImageWidth * area.Scale,
                lens.PixelHeight - 6 * area.Scale);
            left = Math.Round(x) - frame.Inset * area.Scale;
            top = Math.Round(y) - frame.Inset * area.Scale;
            left = Math.Clamp(left, area.WorkArea.Left, Math.Max(area.WorkArea.Left, area.WorkArea.Right - lens.PixelWidth));
            top = Math.Clamp(top, area.WorkArea.Top, Math.Max(area.WorkArea.Top, area.WorkArea.Bottom - lens.PixelHeight));
        }
        _lensPreview.Replace(owner, frame.Lens, left, top);
        PresentedSelectionForTest = f.Selection;
        PresentedPointerForTest = f.Pointer;
        PresentedColorForTest = frame.ColorReadout;
        if (HasRectanglePreview) RectangleFrames++;
        else if (_previewKind == PreviewKind.Freeform) FreeformFrames++;
        if (owner.ShowKeyPanel) owner.UpdateDeferredGuides();
    }

    private void ParkPreviewWindow(Window window, RectD screen)
    {
        ChromeGeometry g = _geometry[window];
        g.Bounds = new RectD(screen.Left - g.Size.Width * g.Scale - 64, screen.Top,
            g.Size.Width * g.Scale, g.Size.Height * g.Scale).ToPixelBounds();
        ApplyPhysicalBounds(window, g, Follow(window));
    }

    internal void PaintDragPreview(IntPtr dc, NativeSelectorInterop.Rect clip)
    {
        if (!_parkedForStroke) return;
        try
        {
            _chipPreview.Draw(dc, clip);
            _lensPreview.Draw(dc, clip);
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            // A failure to blend an optional guide must not discard the stroke.
            PreviewFailed(error);
        }
    }

    private void StopDragPreview()
    {
        _previewKind = PreviewKind.None;
        if (_preview is null) return;
        _preview.Dispose();
        _preview = null;
        _lastPreview = null;
        PresentedSelectionForTest = Int32Rect.Empty;
        PresentedPointerForTest = null;
        PresentedColorForTest = null;
        _chipPreview.Clear(_owner);
        _lensPreview.Clear(_owner);
        _parkedForStroke = false;
        _readoutWidth = _readoutHeight = -1;
    }

    private sealed class PreviewPart
    {
        private NativeSelectorSprite? _sprite;
        internal Int32Rect Bounds { get; private set; }

        internal void Replace(NativeCaptureOverlay owner, BitmapSource? source, double x, double y)
        {
            if (source is null) { Clear(owner); return; }
            var rect = new Int32Rect((int)Math.Floor(x - owner.ScreenBounds.Left),
                (int)Math.Floor(y - owner.ScreenBounds.Top), source.PixelWidth, source.PixelHeight);
            if (_sprite is null || _sprite.Width != rect.Width || _sprite.Height != rect.Height)
            {
                Clear(owner);
                _sprite = new NativeSelectorSprite(source);
            }
            else
            {
                if (rect != Bounds) Invalidate(owner);
                _sprite.Update(source);
            }
            Bounds = rect;
            Invalidate(owner);
        }

        internal void Draw(IntPtr dc, NativeSelectorInterop.Rect clip)
        {
            if (_sprite is null || clip.Left >= Bounds.X + Bounds.Width || clip.Top >= Bounds.Y + Bounds.Height
                || clip.Right <= Bounds.X || clip.Bottom <= Bounds.Y) return;
            _sprite.Draw(dc, Bounds.X, Bounds.Y);
        }

        internal void Clear(NativeCaptureOverlay? owner)
        {
            if (_sprite is null) return;
            if (owner is not null) Invalidate(owner);
            _sprite.Dispose();
            _sprite = null;
            Bounds = Int32Rect.Empty;
        }

        private void Invalidate(NativeCaptureOverlay owner)
        {
            if (owner.IsClosed || owner.Handle == IntPtr.Zero) return;
            var r = new NativeSelectorInterop.Rect(Bounds.X, Bounds.Y, Bounds.Width, Bounds.Height);
            _ = NativeSelectorInterop.InvalidateRect(owner.Handle, ref r, false);
        }
    }
}
