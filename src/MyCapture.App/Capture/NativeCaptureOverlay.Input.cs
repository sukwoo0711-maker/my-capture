using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyCapture.App.Themes;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Core.Settings;
using MyCapture.Platform.Display;
using MyCapture.Platform.Capture;

namespace MyCapture.App.Capture;

internal sealed partial class NativeCaptureOverlay
{
    private bool _prepared, _copyingColor;
    private RectD? _refitBase, _refitResult;
    private CaptureModeBar? _modeBar;
    private DispatcherTimer? _toastTimer;
    private System.Drawing.Size? _presetSize;
    private bool _textCaptureMode;
    private CaptureSelectorMode _mode;
    private CaptureSelectionDrafts _drafts;
    private bool _detectWindows, _windowSelected, _dragBeyondClick, _hoverWholeMonitor;
    private int _armedDelaySeconds;
    private IntPtr _scrollBoundsHandle;
    private RectD? _scrollBounds;
    private WindowCandidate? _hoverWindow, _selectedWindow;
    private RectD? _hoverRegion;

    internal Func<PointD> ReadCursor { get; set; } = CursorLocator.GetPosition;
    // A display or DPI change closes this selector. All consumers, including desktop hover
    // and the per-window chrome bind, share one topology for its entire lifetime.
    internal Func<IReadOnlyList<MonitorInfo>> ReadMonitors
    {
        get;
        set => field = ReadOnce(value);
    } = ReadOnce(MonitorEnumerator.GetAll);

    private static Func<IReadOnlyList<MonitorInfo>> ReadOnce(Func<IReadOnlyList<MonitorInfo>> source)
    {
        IReadOnlyList<MonitorInfo>? monitors = null;
        return () => monitors ??= source();
    }
    private Func<string, Task<bool>>? _copyColorText;
    private bool _textCaptureAvailable, _recordingSelection;
    internal Func<string, Task<bool>>? CopyColorText
    {
        get => _copyColorText;
        set { _copyColorText = value; RefreshModeBar(); }
    }
    internal Func<ColorFormat> ReadColorFormat { get; set; } = () => ColorFormat.Hex;
    internal Action<ColorCopyFeedback>? ColorCopied { get; set; }
    internal bool TextCaptureAvailable
    {
        get => _textCaptureAvailable;
        set { _textCaptureAvailable = value; RefreshModeBar(); }
    }
    internal bool TextCaptureMode
    {
        get => _textCaptureMode;
        set
        {
            if (!_closed && _textCaptureMode != value)
                ChangeMode(value ? CaptureSelectorMode.Text : CaptureSelectorMode.Capture);
        }
    }
    internal bool RecordingSelection
    {
        get => _recordingSelection;
        set { _recordingSelection = value; if (value && Mode == CaptureSelectorMode.Freeform) SelectMode(CaptureSelectorMode.Capture); RefreshModeBar(); }
    }
    internal bool OffersOtherActions { get; set; }

    /// <summary>The delay chosen in the bar (0 for none), kept across mode changes.</summary>
    internal int ArmedDelaySeconds
    {
        get => _armedDelaySeconds;
        set { _armedDelaySeconds = Math.Max(0, value); RefreshModeBar(); if (!_closed) _chrome?.Update(EffectivePointer, _selection); }
    }

    /// <summary>The delay a confirmed selection waits for: the armed one, in the modes it applies to.</summary>
    internal int DelaySeconds => OffersOtherActions && !RecordingSelection && CaptureModeBar.DelayApplies(Mode) ? _armedDelaySeconds : 0;

    /// <summary>The scroll mode needs the owner's scrolling command.</summary>
    internal bool ScrollAvailable => OffersOtherActions && !RecordingSelection;

    /// <summary>Client bounds of a window in virtual-desktop pixels, or null. Tests replace it.</summary>
    internal Func<IntPtr, RectD?> ReadScrollBounds { get; set; } =
        handle => WindowTitleService.TryReadClientBounds(handle, out RectD bounds) ? bounds : null;

    /// <summary>
    /// The magnifier follows the pointer for the setting and always in the colour mode. Nothing is aimed
    /// at a pixel in the scroll mode or while a click would take the window, so it waits there until a
    /// drag leaves the click or a region is adjusted.
    /// </summary>
    internal bool MagnifierShown => Mode == CaptureSelectorMode.Color
        || (_showMagnifier && Mode != CaptureSelectorMode.Scroll && !AwaitsWindowClick);

    /// <summary>Window selection before a drag: a press still counts as a click on the highlighted window.</summary>
    private bool AwaitsWindowClick => UsesWindowDetection && Selection is null && (!_dragging || _hoverRegion.HasValue);
    internal Func<bool> CanRepeatLastRegion { get; set; } = () => true;
    internal Func<bool>? CanSwitchToRecording { get; set; }
    internal event EventHandler<CaptureSelectorRequest>? ActionRequested;
    internal bool DetectWindows
    {
        get => _detectWindows;
        set { _detectWindows = value; _windowSelected = value; RefreshModeBar(); }
    }
    internal RectD? HoverRegion => _hoverRegion;
    internal bool UsesWindowDetection => DetectWindows && _windowSelected && !RecordingSelection && Mode != CaptureSelectorMode.Freeform;

    /// <summary>
    /// The guide names the window click as well as the drag: window selection in the capture mode. It
    /// stays through a drag, so the chip is not rebuilt under the first drag sample.
    /// </summary>
    internal bool GuidesWindowClick => Mode == CaptureSelectorMode.Capture && UsesWindowDetection
        && (Selection is null || (_dragging && _moveGrip is null));
    internal System.Drawing.Size? PresetSize
    {
        get => _presetSize;
        set { _presetSize = value; RefreshModeBar(); }
    }
    internal CaptureSelectorMode Mode => _mode;
    internal SelectionRatio Ratio { get; private set; }
    internal RectD? Selection => _selection.Width > 0 && _selection.Height > 0
        ? new RectD(_selection.X, _selection.Y, _selection.Width, _selection.Height) : null;
    private RectD FrameBounds => new(0, 0, _bounds.Width, _bounds.Height);
    private bool RatioAvailable => Mode is not (CaptureSelectorMode.Color or CaptureSelectorMode.Freeform or CaptureSelectorMode.Scroll) && PresetSize is null;
    internal SelectionRatio ActiveRatio => RatioAvailable ? Ratio : SelectionRatio.Free;
    internal string Readout => CaptureOverlayView.FormatReadout(_selection.Width, _selection.Height, ActiveRatio);
    internal string? ToastMessage { get; private set; }
    internal TimeSpan? ToastInterval => _toastTimer?.IsEnabled == true ? _toastTimer.Interval : null;

    // The reusable chrome binds its bar only while a session owns it.
    internal CaptureModeBar ModeBar
    {
        get
        {
            if (_modeBar is null) AttachModeBar(NativeSelectorChromeCache.TakePreparedBar() ?? new CaptureModeBar());
            return _modeBar!;
        }
    }

    internal void AttachModeBar(CaptureModeBar bar)
    {
        if (ReferenceEquals(_modeBar, bar)) return;
        DetachModeBar();
        _modeBar = bar;
        bar.ApplyPalette(_palette);
        bar.CancelRequested += Close;
        bar.HelpRequested += ToggleStartGuide;
        bar.FullScreenRequested += CompleteMonitor;
        bar.ModeRequested += OnBarMode;
        bar.WindowRequested += OnBarWindow;
        bar.ActionRequested += RequestAction;
        bar.RatioRequested += OnBarRatio;
        bar.FixedSizeRequested += OnBarFixedSize;
        bar.DelayRequested += OnBarDelay;
        RefreshModeBar();
    }

    internal void DetachModeBar()
    {
        if (_modeBar is not { } bar) return;
        bar.CancelRequested -= Close;
        bar.HelpRequested -= ToggleStartGuide;
        bar.FullScreenRequested -= CompleteMonitor;
        bar.ModeRequested -= OnBarMode;
        bar.WindowRequested -= OnBarWindow;
        bar.ActionRequested -= RequestAction;
        bar.RatioRequested -= OnBarRatio;
        bar.FixedSizeRequested -= OnBarFixedSize;
        bar.DelayRequested -= OnBarDelay;
        _modeBar = null;
    }

    private void OnBarMode(CaptureSelectorMode mode)
    {
        DismissStartGuide();
        if (mode == CaptureSelectorMode.Capture) _windowSelected = false;
        SelectMode(mode);
        ReturnFocusAfterPointer();
    }

    private void OnBarWindow()
    {
        if (_closed || !DetectWindows || RecordingSelection) return;
        DismissStartGuide();
        _windowSelected = true;
        ChangeMode(CaptureSelectorMode.Capture, window: true);
        ReturnFocusAfterPointer();
    }

    private void OnBarRatio(SelectionRatio ratio) { DismissStartGuide(); SelectRatio(ratio); ReturnFocusAfterPointer(); }

    private void OnBarDelay(int seconds) { DismissStartGuide(); SelectDelay(seconds); ReturnFocusAfterPointer(); }

    /// <summary>Arms a delay (0 disarms it) for the next confirmed selection and says so.</summary>
    internal void SelectDelay(int seconds)
    {
        if (_closed || !OffersOtherActions || RecordingSelection) return;
        ArmedDelaySeconds = seconds;
        ShowToast(CaptureModeBar.DelayName(ArmedDelaySeconds), FeedbackKind.Echo, DelayActivity);
    }

    private const string DelayActivity = "MyCapture.Capture.Delay";

    private void OnBarFixedSize(FixedSelectionSize size)
    {
        DismissStartGuide();
        if (PlaceFixedSize(size))
            _ = _dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => { if (!_closed) Activate(); }));
    }

    private void RefreshModeBar()
    {
        _modeBar?.Configure(detectWindows: DetectWindows, textAvailable: TextCaptureAvailable, colorAvailable: CopyColorText is not null,
            otherActions: OffersOtherActions, canRepeatLastRegion: CanRepeatLastRegion(), recording: RecordingSelection,
            ratioAvailable: PresetSize is null, freeformUnavailableReason: ResolvedFreeformUnavailableReason);
        _modeBar?.ShowMode(Mode, _windowSelected);
        _modeBar?.ShowRatio(Ratio);
        _modeBar?.ShowDelay(_armedDelaySeconds);
        UpdateDeferredGuides();
    }

    internal void SelectMode(CaptureSelectorMode mode)
    {
        if (_closed || (mode == CaptureSelectorMode.Text && !TextCaptureAvailable)
            || (mode == CaptureSelectorMode.Color && CopyColorText is null)
            || (mode == CaptureSelectorMode.Scroll && !ScrollAvailable)
            || (mode == CaptureSelectorMode.Freeform && !FreeformAvailable)) return;
        if (mode == CaptureSelectorMode.Scroll && ScrollPlaced()) return;
        if (mode != Mode || mode == CaptureSelectorMode.Capture) ChangeMode(mode);
    }

    /// <summary>A region that is already on the screen says what to scroll: the capture starts there at once.</summary>
    private bool ScrollPlaced()
    {
        if (_dragging || Mode is not (CaptureSelectorMode.Capture or CaptureSelectorMode.Text) || Selection is not { } region
            || ScrolledAt(region.Center.Offset(_bounds.Left, _bounds.Top)) is not { } scrolled
            || ScrollCaptureTarget.RequestPlaced(scrolled.Window, scrolled.View, _bounds, region) is not { } request) return false;
        StartScroll(request);
        return true;
    }

    private void ChangeMode(CaptureSelectorMode mode, bool window = false)
    {
        _scrollStart?.Stop();
        RectD? rectangle = _drafts.SwitchRectangle(Mode, mode, Selection, window);
        // End the old gesture before releasing the mouse. WM_CAPTURECHANGED and the pending
        // button-up must neither discard the parked stroke nor finish another tool's selection.
        _dragging = false;
        _moveGrip = null;
        StopDragChromeTimer();
        SetAnchorChromeStamp(null);
        if (Handle != IntPtr.Zero && NativeSelectorInterop.GetCapture() == Handle)
            _ = NativeSelectorInterop.ReleaseCapture();
        if (Mode == CaptureSelectorMode.Freeform)
        {
            _drafts.PauseFreeform(ref _freeformEdit, ref _freeformPoints);
            RefreshFreeformDraft();
        }
        _selectedWindow = null;
        ClearHover();
        StopHoverFrames();
        _shownHover = null;
        _hoverGlide.Reset();
        // RefreshHover below will commit the scroll viewport. Clearing the old reveal first
        // would also park and resize its WPF tab, then resize it again on the next WM_TIMER.
        if (mode == CaptureSelectorMode.Scroll) _selection = Int32Rect.Empty;
        else if (rectangle is { } restored) SetSelection(restored);
        else SetSelection(Int32Rect.Empty);
        StopDragChromeTimer();
        _lastDragChrome = null;
        _mode = mode;
        _textCaptureMode = mode == CaptureSelectorMode.Text;
        if (mode == CaptureSelectorMode.Freeform)
        {
            if (_drafts.ResumeFreeform(ref _freeformEdit, ref _freeformPoints)) RefreshFreeformDraft();
            // No freeform timer runs until the first stroke. Retire the previous lens now.
            else _chrome?.Update(EffectivePointer, _selection);
        }
        RefreshModeBar();
        RefreshHover();
        // The pointer changes with the mode: crosshair, eyedropper or the scroll cursor.
        UpdateVisualFeedback();
        RefreshSystemCursor();
    }

    internal void SelectRatio(SelectionRatio ratio)
    {
        if (_closed || !RatioAvailable) return;
        Ratio = ratio;
        _selectedWindow = null;
        if (Selection is { } current)
        {
            if (_dragging && _moveGrip is null)
                SetSelection(SelectionRatios.FitDrag(_anchor, Clamp(Pointer()), FrameBounds, ratio, RecordingSelection));
            else
            {
                RectD source = _refitBase is { } origin && _refitResult == current ? origin : current;
                RectD refit = ratio == SelectionRatio.Free ? source : SelectionRatios.Refit(source, FrameBounds, ratio, RecordingSelection);
                _refitBase = source;
                _refitResult = refit;
                SetSelection(refit);
                if (_moveGrip is not null) Grip(Pointer(), refit);
            }
        }
        RefreshModeBar();
        ShowToast(UiText.Format("CaptureRatio_Changed", CaptureModeBar.RatioName(ratio)), FeedbackKind.Echo, RatioActivity);
    }

    private void ResetRefitCycle() { _refitBase = null; _refitResult = null; }

    internal bool PlaceFixedSize(FixedSelectionSize size)
    {
        if (_closed || _copyingColor || !RatioAvailable) return false;
        CaptureGuideArea monitor = CaptureModeBarLayout.ChooseArea(ReadMonitors(), ReadCursor(), _bounds);
        if (SelectionRatios.PlaceFixed(size, monitor.Bounds, FrameBounds, RecordingSelection) is not { } placed) return false;
        Place(placed);
        ShowToast(UiText.Get("CaptureRatio_FixedHint"), FeedbackKind.Result, RatioActivity);
        return true;
    }

    private void SetSelection(RectD rectangle)
    {
        RectD pixels = rectangle.ClampTo(FrameBounds).ToPixelBounds();
        SetSelection(new Int32Rect((int)pixels.X, (int)pixels.Y, (int)pixels.Width, (int)pixels.Height));
    }

    internal bool HandleKey(Key key, ModifierKeys modifiers)
    {
        if (_closed) return false;
        KeyboardFocusCue.NotifyKeyboardInput();
        if (key == Key.F1 && modifiers == ModifierKeys.None && !RecordingSelection)
        {
            ToggleKeyPanel();
            return true;
        }
        if (key is not (Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt
            or Key.RightAlt or Key.System or Key.LWin or Key.RWin)) DismissStartGuide();
        if (Mode == CaptureSelectorMode.Freeform && HandleFreeformEditKey(key, modifiers)) return true;
        switch (key)
        {
            case Key.Tab when modifiers is ModifierKeys.None or ModifierKeys.Shift:
                FocusChrome(modifiers == ModifierKeys.Shift); return true;
            case Key.Escape:
                if (!DiscardFreeformStroke()) { Diagnostics.SelectorTimeline.Mark?.Invoke("selector-exit-escape"); Close(); }
                return true;
            case Key.Enter: ConfirmCurrent(); return true;
            case Key.F when modifiers is ModifierKeys.None or ModifierKeys.Shift:
                SelectMode(Mode == CaptureSelectorMode.Freeform ? CaptureSelectorMode.Capture : CaptureSelectorMode.Freeform); return true;
            case Key.PageDown when modifiers == ModifierKeys.None: return StepElement(1);
            case Key.PageUp when modifiers == ModifierKeys.None: return StepElement(-1);
            case Key.A when Mode is not (CaptureSelectorMode.Freeform or CaptureSelectorMode.Scroll) && modifiers.HasFlag(ModifierKeys.Control):
                ResetRefitCycle(); _selectedWindow = null; ClearHover(); _placed = false; SetSelection(FrameBounds); return true;
            case Key.R when RatioAvailable && modifiers is ModifierKeys.None or ModifierKeys.Shift:
                SelectRatio(SelectionRatios.Next(Ratio)); return true;
            case Key.T when TextCaptureAvailable && modifiers is ModifierKeys.None or ModifierKeys.Shift:
                TextCaptureMode = !TextCaptureMode; return true;
            case Key.C when CopyColorText is not null && modifiers is ModifierKeys.None or ModifierKeys.Shift:
                SelectMode(Mode == CaptureSelectorMode.Color ? CaptureSelectorMode.Capture : CaptureSelectorMode.Color); return true;
            case Key.S when ScrollAvailable && modifiers is ModifierKeys.None or ModifierKeys.Shift:
                SelectMode(Mode == CaptureSelectorMode.Scroll ? CaptureSelectorMode.Capture : CaptureSelectorMode.Scroll); return true;
            case Key.D when ScrollAvailable && CaptureModeBar.DelayApplies(Mode) && modifiers is ModifierKeys.None or ModifierKeys.Shift:
                SelectDelay(NextDelay(_armedDelaySeconds)); return true;
            case Key.M when PointerChoiceAvailable && modifiers is ModifierKeys.None or ModifierKeys.Shift:
                TogglePointerInCapture(); return true;
            case Key.OemComma or Key.OemPeriod when RecentRegionsAvailable && modifiers is ModifierKeys.None or ModifierKeys.Shift:
                SelectRecentRegion(older: key == Key.OemComma); return true;
            case Key.OemOpenBrackets or Key.OemCloseBrackets when !modifiers.HasFlag(ModifierKeys.Alt)
                && Mode is CaptureSelectorMode.Capture or CaptureSelectorMode.Text:
                InflateSelection(grow: key == Key.OemCloseBrackets, modifiers); return true;
            case Key.Left or Key.Right or Key.Up or Key.Down:
                PressArrow(key, modifiers); return true;
            default: return false;
        }
    }

    /// <summary>The next delay choice after <paramref name="seconds"/>, wrapping to none.</summary>
    internal static int NextDelay(int seconds)
    {
        IReadOnlyList<int> choices = CaptureModeBar.DelayChoices;
        for (int index = 0; index < choices.Count; index++)
            if (choices[index] > seconds) return choices[index];
        return choices[0];
    }

    /// <summary>The pointer moves one pixel per arrow (ten with Ctrl), like a selection, and carries a drag along.</summary>
    internal void NudgePointer(Key key, ModifierKeys modifiers)
    {
        if (_closed) return;
        double step = Step(modifiers);
        _ = Pointer();
        PointD pointer = EffectivePointer;
        double dx = key switch { Key.Left => -step, Key.Right => step, _ => 0 };
        double dy = key switch { Key.Up => -step, Key.Down => step, _ => 0 };
        var target = new PointD(Math.Clamp(pointer.X + dx, _bounds.Left, _bounds.Right - 1),
            Math.Clamp(pointer.Y + dy, _bounds.Top, _bounds.Bottom - 1));
        if (!PlaceCursor(target)) return;
        // Shift slows the mouse down; it must not scale this step or take it back.
        _precisionPointer?.Reset();
        PointD moved = Pointer();
        if (_dragging) { MoveSelection(moved); return; }
        RefreshHover();
        _chrome?.Update(EffectivePointer, _selection);
    }

    internal void NudgeSelection(Key key, ModifierKeys modifiers)
    {
        if (_closed || Mode == CaptureSelectorMode.Freeform || Selection is not { } selection) return;
        double step = Step(modifiers);
        bool resize = modifiers.HasFlag(ModifierKeys.Shift);
        ResetRefitCycle();
        _selectedWindow = null;
        if (resize && Ratio != SelectionRatio.Free)
            SetSelection(SelectionRatios.Resize(selection, key is Key.Left or Key.Right,
                key is Key.Right or Key.Down ? 1 : -1, step, FrameBounds, Ratio, RecordingSelection));
        else if (resize)
        {
            double right = selection.Right, bottom = selection.Bottom;
            switch (key)
            {
                case Key.Left: right = Math.Max(selection.Left + 1, right - step); break;
                case Key.Right: right = Math.Min(FrameBounds.Right, right + step); break;
                case Key.Up: bottom = Math.Max(selection.Top + 1, bottom - step); break;
                case Key.Down: bottom = Math.Min(FrameBounds.Bottom, bottom + step); break;
            }
            SetSelection(new RectD(selection.Left, selection.Top, right - selection.Left, bottom - selection.Top));
        }
        else
        {
            double dx = key switch { Key.Left => -step, Key.Right => step, _ => 0 };
            double dy = key switch { Key.Up => -step, Key.Down => step, _ => 0 };
            SetSelection(new RectD(selection.Left + dx, selection.Top + dy, selection.Width, selection.Height));
        }
    }

    // The same screen with the pointer the other way round, once the key has asked for it.
    private FrozenFrame? _otherFrame;

    /// <summary>A recording, a scrolling capture and a colour have no pointer to choose.</summary>
    internal bool PointerChoiceAvailable => !RecordingSelection
        && Mode is CaptureSelectorMode.Capture or CaptureSelectorMode.Text or CaptureSelectorMode.Freeform;

    /// <summary>Puts the mouse pointer into this capture or takes it out. The setting keeps its value.</summary>
    internal void TogglePointerInCapture()
    {
        if (_closed || _completing || _copyingColor || _dib is not { } dib || Frame is not { } frame) return;
        if (frame.Cursor is not { } cursor)
        {
            ShowToast(UiText.Get("CapturePointer_None"), FeedbackKind.Result, PointerActivity);
            return;
        }
        FrozenFrame shown = _otherFrame ?? frame.WithCursorToggled();
        _otherFrame = frame;
        Frame = shown;
        Int32Rect dirty = dib.ReplaceSource(shown.Bitmap, cursor.Bounds);
        var rectangle = new NativeSelectorInterop.Rect(dirty.X, dirty.Y, dirty.Width, dirty.Height);
        if (Handle != IntPtr.Zero) _ = NativeSelectorInterop.InvalidateRect(Handle, ref rectangle, false);
        _chrome?.MagnifyFrame(shown);
        ShowToast(UiText.Get(shown.ShowsCursor ? "CapturePointer_Shown" : "CapturePointer_Hidden"), FeedbackKind.Echo, PointerActivity);
    }

    private const string PointerActivity = "MyCapture.Capture.Pointer";

    internal async Task<string?> CopyColorAtPointerAsync(PointD? clickedPixel = null)
    {
        if (_closed || _completing || _copyingColor || CopyColorText is not { } copy || Frame is not { } frame) return null;
        // A mouse press carries the exact pixel at button-down. Enter samples the live pointer.
        PointD pointer = clickedPixel ?? Pointer();
        var rect = new Int32Rect(Math.Clamp((int)Math.Floor(pointer.X), 0, frame.PixelWidth - 1),
            Math.Clamp((int)Math.Floor(pointer.Y), 0, frame.PixelHeight - 1), 1, 1);
        byte[] sample = new byte[4];
        BitmapSource source = frame.Bitmap;
        if (source.Format == PixelFormats.Bgr32 || source.Format == PixelFormats.Bgra32 || source.Format == PixelFormats.Pbgra32)
            source.CopyPixels(rect, sample, 4, 0);
        else
            new FormatConvertedBitmap(new CroppedBitmap(source, rect), PixelFormats.Bgra32, null, 0).CopyPixels(sample, 4, 0);
        byte blue = sample[0], green = sample[1], red = sample[2];
        string value = ColorSampleFormatter.Format(red, green, blue, ReadColorFormat());
        _copyingColor = true;
        bool copied;
        try { copied = await copy(value).ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException) { copied = false; }
        void Complete()
        {
            _copyingColor = false;
            if (_closed || _completing) return;
            if (!copied) { ShowToast(UiText.Get("ColorPick_CopyFailed"), FeedbackKind.Warning, "MyCapture.Capture.ColorCopy"); return; }
            Action<ColorCopyFeedback>? notify = ColorCopied;
            Close();
            notify?.Invoke(new ColorCopyFeedback(value, red, green, blue));
        }
        if (_dispatcher.CheckAccess()) Complete();
        else await _dispatcher.InvokeAsync(Complete);
        return copied ? value : null;
    }

    private const string RatioActivity = "MyCapture.Capture.Ratio";

    private void ShowToast(string message, FeedbackKind kind, string activity)
    {
        if (_closed) return;
        ToastMessage = message;
        _toastTimer ??= new DispatcherTimer(DispatcherPriority.Normal, _dispatcher);
        _toastTimer.Stop();
        _toastTimer.Tick -= ClearToast;
        _toastTimer.Tick += ClearToast;
        _toastTimer.Interval = FeedbackTiming.DisplayTime(kind, overContent: true)!.Value;
        _toastTimer.Start();
        _chrome?.Update(ReadCursor(), _selection);
        FeedbackTiming.Announce(AutomationProvider, message, kind, activity);
    }

    private void ClearToast(object? sender, EventArgs args)
    {
        _toastTimer?.Stop();
        ToastMessage = null;
        _chrome?.Update(ReadCursor(), _selection);
    }

    private Int32Rect RevealedRegion => Selection is not null ? _selection : (_shownHover ?? _hoverRegion) is { } hover
        ? new Int32Rect((int)hover.Left, (int)hover.Top, (int)hover.Width, (int)hover.Height) : Int32Rect.Empty;

    internal void RefreshHover()
    {
        if (!_closed && !_dragging) RefreshHoverAt(ReadCursor());
    }

    private void RefreshHoverAt(PointD pointer)
    {
        if (_closed || _dragging) return;
        _hoverWindow = null;
        _hoverRegion = null;
        _hoverWholeMonitor = false;
        if (Mode == CaptureSelectorMode.Scroll)
        {
            if (ScrolledAt(pointer) is { } scrolled) (_hoverWindow, _hoverRegion) = scrolled;
        }
        else if (DetectWindows && _windowSelected && !RecordingSelection && Mode is not (CaptureSelectorMode.Color or CaptureSelectorMode.Freeform) && Selection is null)
        {
            _hoverWindow = WindowDetectHitTest.FindTopmost(SourceWindows, pointer, Handle);
            if (_hoverWindow is { } window)
                _hoverRegion = WindowDetectHitTest.ResolveRegion(window, SourceWindows, pointer, _bounds, ReadMonitors, out _hoverWholeMonitor);
        }
        TrackElements(pointer);
        UpdateReveal();
    }

    /// <summary>
    /// The window at a point of the screen, and the viewport in it that scrolls: its client area, read once per
    /// window, never the desktop.
    /// </summary>
    private (WindowCandidate Window, RectD View)? ScrolledAt(PointD pointer)
    {
        if (WindowDetectHitTest.FindTopmost(SourceWindows, pointer, Handle) is not { } window
            || WindowCandidateService.IsDesktopShell(window, SourceWindows)) return null;
        if (_scrollBoundsHandle != window.Handle)
        {
            _scrollBoundsHandle = window.Handle;
            _scrollBounds = ReadScrollBounds(window.Handle) is { IsEmpty: false } client ? client : window.ScreenBounds;
        }
        return _scrollBounds is { } bounds && WindowDetectHitTest.ToBitmapRegion(bounds, _bounds) is { } view ? (window, view) : null;
    }

    private void ClearHover() { _elements?.Reset(); _hoverWindow = null; _hoverRegion = null; _hoverWholeMonitor = false; }

    private bool IsWindowClick(PointD point)
    {
        CaptureGuideArea area = CaptureModeBarLayout.ChooseArea(ReadMonitors(), _anchor.Offset(_bounds.Left, _bounds.Top), _bounds);
        return WindowDetectHitTest.IsClick(_anchor, point, SystemParameters.MinimumHorizontalDragDistance * area.Scale,
            SystemParameters.MinimumVerticalDragDistance * area.Scale);
    }

    /// <summary>Scrolls the window under <paramref name="bitmapPoint"/>: the selector closes and the app runs the loop.</summary>
    private void RequestScroll(PointD bitmapPoint, PointD? dragEnd = null, bool wheel = false)
    {
        if (ScrollCaptureTarget.Request(_hoverWindow, _hoverRegion, _bounds, bitmapPoint, dragEnd) is { } request)
            StartScroll(request, wheel);
        else
        {
            _scrollStart?.Stop();
            SetSelection(Int32Rect.Empty);
            ShowScrollHint();
        }
    }

    private ScrollStartDelay? _scrollStart;
    internal ScrollStartDelay ScrollStart => _scrollStart ??= new(_dispatcher, () =>
        ShowToast(UiText.Get("ScrollCapture_StartExpired"), FeedbackKind.Warning, "MyCapture.Capture.Scroll"));

    private void StartScroll(CaptureSelectorRequest request, bool wheel = false)
    {
        RectD? selected = Selection;
        ScrollStart.Begin(wheel, ReadCursor, point => ScrolledAt(point)?.Window.Handle == request.ScrollTarget?.Handle, () =>
        {
            if (_closed || _dragging || Selection != selected) return;
            RequestAction(request);
        });
    }

    /// <summary>In the scroll mode the wheel says as clearly as a click which window is to scroll.</summary>
    internal bool HandleWheel(int delta)
    {
        if (Mode != CaptureSelectorMode.Scroll) return HandleElementWheel(delta);
        if (_closed || _dragging || delta == 0) return false;
        DismissStartGuide();
        RefreshHover();
        RequestScroll(Clamp(EffectivePointer.Offset(-_bounds.Left, -_bounds.Top)), wheel: true);
        return true;
    }

    private void ShowScrollHint() => ShowToast(ScrollCaptureTarget.SelectionHint(_hoverRegion),
        FeedbackKind.Warning, "MyCapture.Capture.Scroll");

    private void RequestAction(CaptureSelectorRequest request)
    {
        if (_closed || _copyingColor || !OffersOtherActions || (RecordingSelection && request.Action != CaptureSelectorAction.Capture)) return;
        if (!request.CanLeave(CanSwitchToRecording)) return;
        try { ActionRequested?.Invoke(this, request); }
        finally { Close(); }
    }
}
