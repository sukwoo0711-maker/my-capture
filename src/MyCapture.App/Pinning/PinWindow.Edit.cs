using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using MyCapture.App.Editing;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Display;

namespace MyCapture.App.Pinning;

internal sealed partial class PinManager
{
    // A live destination owns the editor's saves. Once it closes, keep observing
    // the editor for recovery unless another pin explicitly resumes that edit.
    private readonly ConditionalWeakTable<AnnotationEditorWindow, PinEditDestination> _editors = new();
    internal event Action<BitmapSource, PinCaptureLink>? SavedEditUnapplied;

    private sealed class PinEditDestination
    {
        internal PinWindow? Pin;
        internal PinPicture? Picture;
        internal PinCaptureLink? LastSave;
        internal (PointD CropOrigin, int RotationTurns, int BaseWidth, int BaseHeight) Geometry;
    }

    internal AnnotationEditorWindow? EditorFor(PinWindow pin)
    {
        foreach (var (editor, destination) in _editors)
            if (ReferenceEquals(destination.Pin, pin)) return editor;
        return null;
    }

    internal void BindEditor(AnnotationEditorWindow editor, PinWindow pin)
    {
        if (pin.IsClosed || EditorFor(pin) is not null) return;
        if (_editors.TryGetValue(editor, out var destination) && destination.Pin is not null) return;
        // An existing gallery editor can already contain a pending crop. Anchor
        // from the pixels that produced this pin, even if the editor moved on.
        PinContent content = pin.PinnedContent;
        var from = content.CaptureLink?.Draft is { } draft && draft.Matches(editor.Editor)
            ? draft.Geometry : editor.Editor.SavedPinSourceGeometry;
        if (from.RotationTurns is < 0 or > 3 ||
            !double.IsFinite(from.CropOrigin.X) || !double.IsFinite(from.CropOrigin.Y) ||
            from.CropOrigin.X < 0 || from.CropOrigin.Y < 0 ||
            from.CropOrigin.X + content.PixelWidth > (from.RotationTurns % 2 == 0 ? from.BaseWidth : from.BaseHeight) ||
            from.CropOrigin.Y + content.PixelHeight > (from.RotationTurns % 2 == 0 ? from.BaseHeight : from.BaseWidth))
            from = (default, 0, from.BaseWidth, from.BaseHeight);
        if (destination is null)
        {
            destination = new PinEditDestination();
            _editors.Add(editor, destination);
            editor.Closed += OnPinEditorClosed;
            editor.ImageSaved += OnPinImageSaved;
        }
        destination.Pin = pin;
        destination.Picture = content.Picture;
        destination.Geometry = from;
        pin.CloseStarted += OnEditPinClosed;
    }

    private void OnEditPinClosed(object? sender, EventArgs args)
    {
        if (sender is not PinWindow pin) return;
        pin.CloseStarted -= OnEditPinClosed;
        if (EditorFor(pin) is not { } editor || !_editors.TryGetValue(editor, out var destination)) return;
        destination.Pin = null;
        destination.Picture = null;
    }

    private void OnPinEditorClosed(object? sender, EventArgs args)
    {
        if (sender is not AnnotationEditorWindow editor) return;
        editor.Closed -= OnPinEditorClosed;
        editor.ImageSaved -= OnPinImageSaved;
        if (_editors.TryGetValue(editor, out var destination) && destination.Pin is { } pin)
            pin.CloseStarted -= OnEditPinClosed;
        _editors.Remove(editor);
    }

    private void OnPinImageSaved(object? sender, AnnotationEditingResult result)
    {
        if (sender is not AnnotationEditorWindow editor || result.SavedImage is not { } image ||
            !_editors.TryGetValue(editor, out var destination)) return;
        var link = new PinCaptureLink(image.Id, image.Revision);
        if (destination.LastSave == link) return;
        destination.LastSave = link;
        try
        {
            var before = destination.Geometry;
            var change = new PinEditTransform(before.CropOrigin, before.RotationTurns,
                result.CropOrigin, result.RotationTurns, before.BaseWidth, before.BaseHeight);
            if (destination.Pin is { } pin && destination.Picture is { } picture &&
                ApplyEdit(pin, picture, image.Image, link, change))
            {
                destination.Picture = pin.PinnedContent.Picture;
                destination.Geometry = (result.CropOrigin, result.RotationTurns, before.BaseWidth, before.BaseHeight);
                return;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _log.LogWarning(error, "Could not refresh a saved pin edit");
        }
        // Recovery is optional. A broken presenter cannot undo a durable library save.
        try { SavedEditUnapplied?.Invoke(image.Image, link); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _log.LogWarning(error, "Could not offer the saved pin image");
        }
    }

    internal bool ApplyEdit(PinWindow pin, PinPicture expected, BitmapSource image, PinCaptureLink link,
        PinEditTransform? transform = null)
    {
        // The picture remains stable across source metadata, zoom and translation changes. Closing,
        // reopening or committing a different edit gives us a different window or picture.
        if (pin.IsClosed || !_pins.Contains(pin) || pin.ContentKind != PinContentKind.Image
            || !ReferenceEquals(pin.PinnedContent.Picture, expected)) return false;
        CancelPinTranslation(pin);
        pin.ReplaceEditedPicture(image, link, transform);
        return true;
    }
}

// Origins describe the canvas within the original bitmap at each orientation.
// Map a point on the old canvas to that same source point on the saved canvas.
internal readonly record struct PinEditTransform(PointD From, int FromTurns, PointD To, int ToTurns,
    int BaseWidth, int BaseHeight)
{
    internal PointD Map(PointD point)
    {
        PointD source = point.Offset(From.X, From.Y);
        int turns = (ToTurns - FromTurns + 4) % 4;
        for (int i = 0; i < turns; i++)
        {
            int height = (FromTurns + i) % 2 == 0 ? BaseHeight : BaseWidth;
            source = new PointD(height - source.Y, source.X);
        }
        return source.Offset(-To.X, -To.Y);
    }
}

internal sealed partial class PinWindow
{
    internal event Action? EditRequested;
    internal Action? BeforeNativeEditRefreshForTest { get; set; }

    private bool CanEditImage => !_isClosed && _contentKind == PinContentKind.Image
        && !_readingBehindPin && !IsTextSelectionMode && !IsRecognizingSelection;

    // A small picture fits inside the work area. An oversized one may slide across it
    // while keeping the work area covered and the picture reachable.
    internal static (double Left, double Top) FitEditedPicture(double left, double top, double width, double height, RectD work) =>
        (Math.Clamp(left, Math.Min(work.Left, work.Right - width), Math.Max(work.Left, work.Right - width)),
         Math.Clamp(top, Math.Min(work.Top, work.Bottom - height), Math.Max(work.Top, work.Bottom - height)));

    internal static PointD EditedPictureOrigin(RectD before, Size oldPixels, Size newPixels, Size newSize,
        RectD? workArea, PinEditTransform? transform)
    {
        PointD anchor = before.Center;
        if (workArea is { } area)
        {
            double left = Math.Max(before.Left, area.Left), right = Math.Min(before.Right, area.Right);
            double top = Math.Max(before.Top, area.Top), bottom = Math.Min(before.Bottom, area.Bottom);
            if (right > left && bottom > top) anchor = new PointD((left + right) / 2, (top + bottom) / 2);
        }
        double x = (anchor.X - before.Left) / Math.Max(1, before.Width);
        double y = (anchor.Y - before.Top) / Math.Max(1, before.Height);
        // For a crop the former centre can be outside the new canvas. Keeping the
        // signed offset still leaves every surviving source pixel in its old place.
        if (transform is { } change)
        {
            PointD mapped = change.Map(new PointD(x * oldPixels.Width, y * oldPixels.Height));
            x = mapped.X / newPixels.Width;
            y = mapped.Y / newPixels.Height;
        }
        double originX = Math.Round(anchor.X - x * newSize.Width);
        double originY = Math.Round(anchor.Y - y * newSize.Height);
        if (workArea is { } work)
            (originX, originY) = FitEditedPicture(originX, originY, newSize.Width, newSize.Height, work);
        return new PointD(originX, originY);
    }

    internal void ReplaceEditedPicture(BitmapSource image, PinCaptureLink link, PinEditTransform? transform = null)
    {
        PinContent source = PinnedContent;
        PreviousCapture = null;
        RefreshTarget = null;
        ReplacePicture(PinContent.FromImage(image, source.SourcePageUrl, source.Provenance) with
        {
            CaptureLink = link,
            PendingProvenance = source.PendingProvenance,
        }, transform);
    }

    private void ReplacePicture(PinContent replacement, PinEditTransform? transform)
    {
        BitmapSource image = replacement.Image;
        InvalidateDelayedTextCopy();
        PinContent original = PinnedContent;
        var (width, height, zoom) = TranslationSourceView;
        bool resized = image.PixelWidth != original.PixelWidth || image.PixelHeight != original.PixelHeight;
        FinishZoomMotion();
        EndDrag();
        RectD before = GroupBounds;
        RectD? work = resized && Handle != IntPtr.Zero ? ReadWorkArea(Handle) : null;
        var oldPixels = new Size(original.PixelWidth, original.PixelHeight);
        if (IsTextSelectionMode || IsRecognizingSelection) LeaveTextSelection(restoreFocus: false);
        if (original.ImageIfPresent is { } recognized) PinTextCopyService.Forget(recognized);
        ClipboardCache.Clear();
        EndTranslationReveal();
        _translationOriginal = _translationResult = null;
        _translationDocument = null;
        _translationNeedsReview = _showingTranslationDocument = _showingTranslation = false;
        _translationDisabledHelp = null;
        _naturalSizeBeforeTranslation = null;
        _pictureViewBeforeDocument = null;
        _chrome.Background = null;
        _content = replacement;
        // The original's DIP-to-pixel ratio follows its creation monitor, even after a move.
        _state.ReplaceImageSize(resized ? width * image.PixelWidth / oldPixels.Width : width,
            resized ? height * image.PixelHeight / oldPixels.Height : height);
        _state.SetZoom(zoom);
        Width = _state.WidthDip;
        Height = _state.HeightDip;
        PointD? origin = null;
        if (resized)
        {
            var dpi = _native is { } native ? new DpiScale(native.Window.DpiScale, native.Window.DpiScale)
                : VisualTreeHelper.GetDpi(this);
            MidpointRounding rounding = _native is null ? MidpointRounding.AwayFromZero : MidpointRounding.ToEven;
            var newSize = new Size(Math.Max(1, Math.Round(Width * dpi.DpiScaleX, rounding)),
                Math.Max(1, Math.Round(Height * dpi.DpiScaleY, rounding)));
            origin = EditedPictureOrigin(before, oldPixels, new Size(image.PixelWidth, image.PixelHeight),
                newSize, work, _state.IsCollapsed ? null : transform);
        }
        if (TranslationState != PinTranslationState.Unavailable)
            SetTranslationState(PinTranslationState.Available);
        if (_native is { } host)
        {
            _imageElement.Source = null;
            try
            {
                BeforeNativeEditRefreshForTest?.Invoke();
                host.Window.ReplacePicture(image, origin);
                DropPictureCopy(host);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // This is an editor save on the dispatcher, outside the native
                // window procedure. A successful handoff already shows the edit.
                NativeHostFailed?.Invoke(error);
                if (_isClosed || host.Window.IsClosed || !SwitchToWpf(PinSwitchReason.Failure)
                    || _isClosed || _native is not null) throw;
            }
        }
        else
        {
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            UpdateImageRasterLayout();
            ShowDisplayAt(new Size(Width, Height), dpi);
            if (origin is { } position)
            {
                if (_handle == IntPtr.Zero) (Left, Top) = (position.X, position.Y);
                else PhysicalWindowPositioner.Move(_handle, new RectD(position.X, position.Y, Width, Height));
            }
        }
        ContentChanged?.Invoke();
    }
}
