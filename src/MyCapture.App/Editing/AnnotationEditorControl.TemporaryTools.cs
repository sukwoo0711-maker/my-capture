using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using MyCapture.Core.Annotations;

namespace MyCapture.App.Editing;

internal sealed partial class AnnotationEditorControl
{
    // Switch on key-down. Only key-up needs to distinguish a tap from a hold,
    // so neither a normal shortcut nor the first pointer sample waits on a timer.
    private const uint ToolHoldMilliseconds = 300;
    private sealed class HeldTool(Key key, int timestamp, EditorTool previous, EditorTool tool, CropSelection? crop)
    {
        internal Key Key { get; } = key;
        internal int Timestamp { get; } = timestamp;
        internal EditorTool Previous { get; } = previous;
        internal EditorTool Tool { get; } = tool;
        internal CropSelection? Crop { get; } = crop;
        internal bool Used { get; set; }
        internal bool Released { get; set; }
    }

    private HeldTool? _startingHeldTool;
    private HeldTool? _heldTool;
    private CropSelection? DraftCrop => _crop ?? _heldTool?.Crop;
    private bool _spaceHeld;
    private Point? _panStart;
    private Vector _panBefore;

    private bool PointerBusy => _controller.ActivePointerIntent is not null || _mosaicDragging
        || _edgeCropStart is not null || _crop?.IsDragging == true || _panStart.HasValue;

    private bool HandleToolKeyDown(KeyEventArgs e, Key key, ModifierKeys modifiers, bool textInput)
    {
        if (textInput || _commitInProgress || _completed || Keyboard.FocusedElement is ComboBox or ComboBoxItem)
            return false;
        if (key == Key.Space && modifiers == ModifierKeys.None && Keyboard.FocusedElement is not ButtonBase)
        {
            if (e.IsRepeat || _spaceHeld || PointerBusy) return true;
            CancelColorPicking();
            _spaceHeld = true;
            RefreshPointerFeedback();
            return true;
        }

        if (e.IsRepeat && _heldTool is { } active && key == active.Key)
        {
            // The modifier can be released before the letter in Shift+E.
            active.Used = true;
            return true;
        }
        string? command = ShortcutCatalog.Match(ShortcutScope.Annotation, key, modifiers);
        if (command is not (nameof(EditorTool.Select) or nameof(EditorTool.Eraser))) return false;
        if (e.IsRepeat || PointerBusy) return true;
        RestoreHeldTool();
        EditorTool tool = command == nameof(EditorTool.Select) ? EditorTool.Select : EditorTool.Eraser;
        _startingHeldTool = new HeldTool(key, e.Timestamp, _controller.Tool, tool, _crop);
        try { return HandleShortcut(key, modifiers); }
        finally { _startingHeldTool = null; }
    }

    internal bool HandleToolKeyUp(KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : ShortcutInput.Resolve(e.Key, e.ImeProcessedKey, false);
        if (key == Key.Space && _spaceHeld)
        {
            _spaceHeld = false;
            if (_panStart is null) RefreshPointerFeedback();
            return true;
        }
        if (_heldTool is not { } held || held.Key != key) return false;
        if (!held.Used && unchecked((uint)(e.Timestamp - held.Timestamp)) < ToolHoldMilliseconds)
        {
            _heldTool = null;
            if (held.Crop is not null)
            {
                RefreshCrop();
                SetStatus(UiText.Get("Crop.Cancelled"));
            }
        }
        else if (PointerBusy) held.Released = true;
        else RestoreHeldTool();
        return true;
    }

    private void RestoreHeldTool()
    {
        if (_heldTool is not { } held) return;
        _heldTool = null;
        if (_activeTextBox is not null || _controller.Tool != held.Tool || held.Previous == held.Tool) return;
        using var update = BatchInspectorUpdate();
        _controller.Tool = held.Previous;
        if (held.Crop is not null)
        {
            _crop = held.Crop;
            RefreshCrop();
        }
        SyncToolButtons();
        RefreshPointerFeedback();
        UpdateInspector();
    }

    private void BeginPan(Point dip)
    {
        _panStart = dip;
        _panBefore = _surface.PanOffset;
        if (!CapturePointer() && !_simulatingPointer) CancelTemporaryInput();
    }

    private void EndPan(bool cancel)
    {
        if (_panStart is null) return;
        _panStart = null;
        if (cancel) _surface.PanTo(_panBefore);
        _surface.RequestDocumentPaint();
        ReleasePointer();
        if (_heldTool?.Released == true) RestoreHeldTool();
        RefreshPointerFeedback();
    }

    private bool CancelTemporaryInput()
    {
        if (CancelColorPicking()) return true;
        if (!_spaceHeld && _panStart is null && _heldTool is null) return false;
        _spaceHeld = false;
        EndPan(cancel: true);
        if (_heldTool is not null)
        {
            CancelFrozenPointerGesture();
            RestoreHeldTool();
        }
        RefreshPointerFeedback();
        return true;
    }
}
