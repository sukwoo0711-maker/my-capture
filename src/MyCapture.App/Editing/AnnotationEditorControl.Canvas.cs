using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using MyCapture.App.Pinning;
using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;

namespace MyCapture.App.Editing;

internal sealed partial class AnnotationEditorControl
{
    private Point CanvasCentre => new(_surface.ActualWidth / 2, _surface.ActualHeight / 2);
    private bool _pickingColor;

    private void OnCanvasMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0 || IsTextInputFocused() || PointerBusy || _completed || _commitInProgress) return;
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            Point anchor = e.GetPosition(_surface);
            ZoomCanvas(_surface.FrameRectDip.Contains(anchor) ? anchor : CanvasCentre, e.Delta / 120.0);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift)
            e.Handled = ScrollCanvas(e.Delta, Keyboard.Modifiers == ModifierKeys.Shift);
    }

    internal bool ScrollCanvas(int delta, bool horizontal)
    {
        Rect frame = _surface.FrameRectDip;
        double extent = horizontal ? frame.Width : frame.Height;
        double viewport = horizontal ? _surface.ActualWidth : _surface.ActualHeight;
        if (extent <= viewport || viewport <= 0) return false;
        double start = horizontal ? frame.Left : frame.Top;
        double inset = AnnotationEditorSurface.CanvasInset;
        double step = SystemParameters.WheelScrollLines < 0 ? viewport : 16 * SystemParameters.WheelScrollLines;
        double shift = Math.Clamp(start + delta * step / 120.0, viewport - extent - inset, inset) - start;
        _surface.PanTo(_surface.PanOffset + (horizontal ? new Vector(shift, 0) : new Vector(0, shift)));
        RefreshPointerFeedback();
        SetStatus(UiText.Get("Editor.CanvasNavigation"));
        return true;
    }

    internal void ZoomCanvas(Point anchor, double steps)
    {
        double current = _surface.DeviceZoom;
        double target = current * Math.Pow(1.25, Math.Clamp(steps, -16, 16));
        // A whole wheel step crossing one-to-one stops on the pixel grid.
        if ((current < 1 && target >= 1) || (current > 1 && target <= 1)) target = 1;
        SetCanvasZoom(anchor, target);
    }

    private void SetCanvasZoom(Point anchor, double? zoom)
    {
        if (_completed || _commitInProgress || PointerBusy || IsTextInputFocused()) return;
        _surface.ZoomAt(anchor, zoom);
        RefreshPointerFeedback();
        SetStatus(_surface.DeviceZoom.ToString("0.##%", UiText.Culture) + " · " + UiText.Get("Editor.CanvasNavigation"));
    }

    private void StartColorPicking()
    {
        if (_completed || _commitInProgress || PointerBusy || _activeTextBox is not null) return;
        CloseCustomColorFlyout(returnFocus: false);
        CancelTemporaryInput();
        Focus();
        _pickingColor = true;
        RefreshPointerFeedback();
        SetStatus(UiText.Get("Editor.EyedropperHint"));
    }

    private bool CancelColorPicking()
    {
        if (!_pickingColor) return false;
        _pickingColor = false;
        RefreshPointerFeedback();
        SetStatus(string.Empty);
        return true;
    }

    private void PickCanvasColor(PointD image)
    {
        if (image.X < 0 || image.Y < 0 || image.X >= _canvasWidth || image.Y >= _canvasHeight
            || HasUnsettledMosaicWork || !MosaicsReadyForExport) return;
        ColorRgba color = _surface.SampleCanvasPixel((int)image.X, (int)image.Y);
        CancelColorPicking();
        ApplyCustomColor(ColorCode(color));
    }

    internal Func<IDataObject?> ReadPasteData { get; set; } = Clipboard.GetDataObject;
    internal Func<byte[], BitmapSource?> DecodePastedPng { get; set; } = ClipboardImageReader.TryDecodePngBytes;
    private const int MaxPendingPastes = 8;
    private int _pendingPastes;
    private Task _pasteTail = Task.CompletedTask;

    internal Task PasteCanvasAsync()
    {
        if (_completed || _commitInProgress || PointerBusy || IsTextInputFocused()) return Task.CompletedTask;
        if (_crop is not null)
        {
            SetStatus(UiText.Get("Editor.PasteDuringCrop"));
            return Task.CompletedTask;
        }
        if (_pendingPastes >= MaxPendingPastes)
        {
            SetStatus(UiText.Get("Editor.PasteUnavailable"));
            return Task.CompletedTask;
        }
        CancelTemporaryInput();
        return WhilePendingImageAsync(PastePendingAsync);
    }

    private async Task PastePendingAsync()
    {
        CancellationToken closed = (_imageInsertCts ??= new CancellationTokenSource()).Token;
        // Reserve the order before OLE can re-enter the dispatcher. Hold a bounded
        // number of original data objects, never parallel decoded frames or PNG copies.
        Task previous = _pasteTail;
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pasteTail = settled.Task;
        _pendingPastes++;
        try
        {
            await PasteInOrderAsync(previous, closed);
        }
        finally
        {
            _pendingPastes--;
            settled.TrySetResult();
        }
    }

    private async Task PasteInOrderAsync(Task previous, CancellationToken closed)
    {
        BitmapSource? bitmap = null;
        string? text = null;
        try
        {
            // Capture this press's data now. Even plain text waits its turn behind
            // an earlier image, so canvas z-order and undo match the key presses.
            IDataObject? data;
            try { data = ReadPasteData(); }
            finally { await previous.WaitAsync(closed); }
            if (IsImageInsertClosed(closed)) return;
            if (data is not null)
            {
                byte[]? bytes = data.GetDataPresent("PNG", false)
                    ? ClipboardImageReader.TryMaterializePngPayload(data.GetData("PNG", false)) : null;
                if (bytes is not null)
                    bitmap = await Task.Run(() => DecodePastedPng(bytes), closed).WaitAsync(closed);
                if (IsImageInsertClosed(closed)) return;
                if (bitmap is null && data.GetDataPresent(DataFormats.Bitmap, true)
                    && data.GetData(DataFormats.Bitmap, true) is BitmapSource picture)
                    bitmap = picture.IsFrozen ? picture : (BitmapSource)picture.GetAsFrozen();
                if (bitmap is null)
                    text = data.GetData(DataFormats.UnicodeText, true) as string ?? data.GetData(DataFormats.Text, true) as string;
            }
        }
        catch (OperationCanceledException) when (closed.IsCancellationRequested) { return; }
        catch (Exception error) when (error is ExternalException or IOException or ArgumentException
            or NotSupportedException or InvalidOperationException or FormatException)
        {
            if (!IsImageInsertClosed(closed)) SetStatus(UiText.Get("Editor.PasteUnavailable"));
            return;
        }
        while (!IsImageInsertClosed(closed) && ImageInsertMustWait) await Task.Delay(50);
        if (IsImageInsertClosed(closed)) return;
        using var update = BatchInspectorUpdate();
        // Centre in the visible part of the document, even when zoomed or panned.
        Rect visible = Rect.Intersect(_surface.CropRectDip, new Rect(_surface.RenderSize));
        PointD centre = visible.IsEmpty ? new PointD(_canvasWidth / 2d, _canvasHeight / 2d)
            : _surface.ToImagePoint(new Point(visible.X + visible.Width / 2, visible.Y + visible.Height / 2));
        if (bitmap is not null)
        {
            AddRegisteredImage(_imageStore.RegisterInMemory(bitmap), centre, asStamp: false, keepInside: true);
            return;
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            SetStatus(UiText.Get("Editor.PasteUnavailable"));
            return;
        }
        double em = _controller.DefaultFontSize;
        TextAnnotation caption = _controller.BeginTextAnnotation(default, em, em * 1.4);
        caption.Bold = _defaultTextBold;
        caption.Background = _defaultTextBackground ? ColorRgba.Black : ColorRgba.Transparent;
        caption.HasOutline = _defaultTextOutline;
        caption.OutlineStyle = TextOutlineStyle.Consistent;
        TextLayout.Apply(caption, _controller.FitText(caption, text, em, true, caption.Rect));
        RectD size = caption.Rect;
        caption.Rect = new RectD(Math.Max(0, Math.Min(centre.X - size.Width / 2, _canvasWidth - size.Width)),
            Math.Max(0, Math.Min(centre.Y - size.Height / 2, _canvasHeight - size.Height)), size.Width, size.Height);
        _controller.CommitTextEdit(caption, text);
        SyncToolButtons();
        SetStatus(UiText.Format("EditorFlow_Added", UiText.Get("Text_258AD4B095A1")));
    }
}
