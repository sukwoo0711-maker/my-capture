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
    // The first pin attached to a shared editor is the only destination of its save.
    private readonly Dictionary<PinWindow, AnnotationEditorWindow> _editors = [];

    internal AnnotationEditorWindow? EditorFor(PinWindow pin) => _editors.GetValueOrDefault(pin);

    internal void BindEditor(AnnotationEditorWindow editor, PinWindow pin)
    {
        if (pin.IsClosed || _editors.ContainsValue(editor) || !_editors.TryAdd(pin, editor)) return;
        PinPicture picture = pin.PinnedContent.Picture;
        pin.CloseStarted += Detach;
        editor.Closed += Detach;
        editor.ImageSaved += OnSaved;

        void Detach(object? sender, EventArgs args)
        {
            pin.CloseStarted -= Detach;
            editor.Closed -= Detach;
            editor.ImageSaved -= OnSaved;
            _editors.Remove(pin);
        }

        void OnSaved(object? sender, AnnotationEditingResult result)
        {
            if (result.SavedImage is not { } image) return;
            try
            {
                if (ApplyEdit(pin, picture, image.Image, new PinCaptureLink(image.Id, image.Revision)))
                    picture = pin.PinnedContent.Picture;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // A presentation failure must not hold open an editor whose commit succeeded.
                _log.LogWarning(error, "Could not refresh a saved pin edit");
            }
        }
    }

    internal bool ApplyEdit(PinWindow pin, PinPicture expected, BitmapSource image, PinCaptureLink link)
    {
        // The picture remains stable across source metadata, zoom and translation changes. Closing,
        // reopening or committing a different edit gives us a different window or picture.
        if (pin.IsClosed || !_pins.Contains(pin) || pin.ContentKind != PinContentKind.Image
            || !ReferenceEquals(pin.PinnedContent.Picture, expected)) return false;
        CancelPinTranslation(pin);
        pin.ReplaceEditedPicture(image, link);
        return true;
    }
}

internal sealed partial class PinWindow
{
    internal event Action? EditRequested;

    private bool CanEditImage => !_isClosed && _contentKind == PinContentKind.Image
        && !IsTextSelectionMode && !IsRecognizingSelection;

    // Preserve the current zoom even for an image larger than the monitor. Keep the top left
    // in reach in that case and avoid moving a pin whose image dimensions did not change.
    internal static (double Left, double Top) FitEditedPicture(double left, double top, double width, double height, RectD work) =>
        (Math.Clamp(left, work.Left, Math.Max(work.Left, work.Right - width)),
         Math.Clamp(top, work.Top, Math.Max(work.Top, work.Bottom - height)));

    internal void ReplaceEditedPicture(BitmapSource image, PinCaptureLink link)
    {
        PinContent original = PinnedContent;
        var (width, height, zoom) = TranslationSourceView;
        bool resized = image.PixelWidth != original.PixelWidth || image.PixelHeight != original.PixelHeight;
        RectD? work = resized && Handle != IntPtr.Zero ? ReadWorkArea(Handle) : null;

        FinishZoomMotion();
        EndDrag();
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
        _content = PinContent.FromImage(image, original.SourcePageUrl, original.Provenance) with
        {
            CaptureLink = link,
            PendingProvenance = original.PendingProvenance,
        };
        // The original's DIP-to-pixel ratio follows its creation monitor, even after a move.
        _state.ReplaceImageSize(width * image.PixelWidth / original.PixelWidth,
            height * image.PixelHeight / original.PixelHeight);
        _state.SetZoom(zoom);
        Width = _state.WidthDip;
        Height = _state.HeightDip;
        if (TranslationState != PinTranslationState.Unavailable)
            SetTranslationState(PinTranslationState.Available);
        if (_native is { } host)
        {
            _imageElement.Source = null;
            try
            {
                host.Window.ReplacePicture(image, work);
                DropPictureCopy(host);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // The saved image is still available to the ordinary WPF fallback host.
                OnNativeFailed(error);
            }
        }
        else
        {
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            UpdateImageRasterLayout();
            ShowDisplayAt(new Size(Width, Height), dpi);
            if (work is { } area)
            {
                var bounds = PhysicalBounds;
                var (left, top) = FitEditedPicture(bounds.Left, bounds.Top, Width * dpi.DpiScaleX, Height * dpi.DpiScaleY, area);
                PhysicalWindowPositioner.Move(_handle, new RectD(left, top, Width, Height));
            }
        }
        ContentChanged?.Invoke();
    }
}
