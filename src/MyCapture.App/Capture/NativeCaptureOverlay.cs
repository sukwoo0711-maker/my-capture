using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyCapture.App.Diagnostics;
using MyCapture.App.Themes;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;

namespace MyCapture.App.Capture;

/// <summary>Diagnostic-only selector. Only the small chrome uses WPF; the desktop is a GDI HWND.</summary>
internal sealed partial class NativeCaptureOverlay : IDisposable
{
    private static readonly ConcurrentDictionary<IntPtr, NativeCaptureOverlay> Owners = new();
    private static readonly NativeSelectorInterop.WindowProc Procedure = DispatchWindowMessage;
    private static readonly Lazy<ushort> WindowClass = new(RegisterWindowClass);
    private const string ClassName = "MyCapture.Diagnostic.NativeSelector";
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly RectD _bounds;
    private readonly SelectorFocus _selectorFocus = new();
    private readonly bool _abortOnFocusLoss, _showMagnifier;
    private readonly IReadOnlyDictionary<string, Brush> _palette;
    private NativeSelectorDib? _dib;
    private NativeSelectorChrome? _chrome;
    private NativeSelectorStartup? _startup;
    private Task? _dibPreparation;
    private bool _displayChanged;
    // The freeform outline's pen and the target frame's stroke and keyline (GDI COLORREFs).
    private IntPtr _borderPen;
    private readonly uint _frameStroke, _frameKeyline;
    private bool _closed, _completing, _showing, _submitted, _dragging, _chromeReady;
    private PointD _anchor;
    private Int32Rect _selection;
    private long _lastPaint;
    private Task<IReadOnlyList<WindowCandidate>>? _sourceDetails;

    internal NativeCaptureOverlay(RectD bounds, bool abortOnFocusLoss, bool showMagnifier, bool showSelectionGrid = true)
    {
        _bounds = bounds.ToPixelBounds();
        if (_bounds.IsEmpty) throw new ArgumentException("A non-empty desktop is required.", nameof(bounds));
        SelectorTimeline.Begin("native");
        _abortOnFocusLoss = abortOnFocusLoss;
        _showMagnifier = showMagnifier;
        ShowSelectionGrid = showSelectionGrid;
        _palette = CaptureGuidePalette.Resolve();
        try
        {
            _ = WindowClass.Value;
            Handle = NativeSelectorInterop.CreateWindowEx(0x88, ClassName, UiText.Get("Text_3816B940D53C"), 0x80000000,
                (int)_bounds.Left, (int)_bounds.Top, (int)_bounds.Width, (int)_bounds.Height,
                IntPtr.Zero, IntPtr.Zero, NativeSelectorInterop.GetModuleHandle(null), IntPtr.Zero);
            if (Handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            Owners[Handle] = this;
            // The selector takes keys, never text. With an input method attached, a letter pressed in Hangul
            // mode would start a composition instead of reaching the window.
            ShortcutInput.DetachInputMethod(Handle);
            _frameStroke = NativeSelectorFrame.ColorRef(_palette["CaptureGuide.SelectionBorder"], Colors.White);
            _frameKeyline = NativeSelectorFrame.ColorRef(_palette["CaptureGuide.CrosshairShadow"], Colors.Black);
            _borderPen = NativeSelectorInterop.CreatePen(0, 2, _frameStroke);
            if (_borderPen == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            int disabled = 1;
            _ = NativeSelectorInterop.DwmSetWindowAttribute(Handle, 3, ref disabled, sizeof(int));
            SelectorTimeline.Mark?.Invoke("native-window-ready");
        }
        catch { Close(); throw; }
    }

    internal IntPtr Handle { get; private set; }
    internal bool IsVisible { get; private set; }
    internal bool IsClosed => _closed;
    internal bool IsReady { get; private set; }
    internal bool IsChromeReady => _chromeReady;
    internal NativeSelectorChromeStrategy ChromeStrategy { get; set; } = NativeSelectorChromeStrategy.Retained;
    internal bool SkipChromeShowRestackForProbe { get; set; }
    internal NativeSelectorChrome? Chrome => _chrome;
    internal RectD ScreenBounds => _bounds;
    internal Int32Rect SelectionRectangle => _selection;
    internal PointD? SelectionAnchor => _dragging && _moveGrip is null && !_closed ? _anchor : null;
    internal CaptureGuideArea ChromeArea
    {
        get
        {
            CaptureGuideArea area = CaptureModeBarLayout.ChooseArea(ReadMonitors(), ReadCursor(), _bounds);
            return area with { WorkArea = new RectD(area.WorkArea.Left + _bounds.Left, area.WorkArea.Top + _bounds.Top,
                area.WorkArea.Width, area.WorkArea.Height) };
        }
    }
    internal bool CaptureExcluded { get; private set; }
    internal bool RequireCaptureExclusion { get; set; }
    internal FrozenFrame? Frame { get; private set; }
    internal NativeSelectorDib? DisplayDib => _dib;
    internal IntPtr SelectionPen => _borderPen;
    internal int DibAllocations { get; private set; }
    internal int LiveOwnedNativeHandles => (Handle != IntPtr.Zero ? 1 : 0) + (_borderPen != IntPtr.Zero ? 1 : 0)
        + (_freeformClosingPen != IntPtr.Zero ? 1 : 0)
        + (_dib?.Bitmap != IntPtr.Zero && _dib is not null ? 1 : 0) + (_dib?.Dc != IntPtr.Zero && _dib is not null ? 1 : 0)
        + (_visualFeedback?.LiveHandles ?? 0);
    internal IReadOnlyList<WindowCandidate> SourceWindows { get; set; } = [];
    /// <summary>The window list with its page and application details, while those are still being read.</summary>
    internal Task<IReadOnlyList<WindowCandidate>>? PendingSourceWindows => _sourceDetails;
    internal event EventHandler<CaptureSelectionCompletedEventArgs>? SelectionCompleted;
    internal event EventHandler? Closed;
    internal event EventHandler? InputReady;
    /// <summary>Recording needs geometry only; it must not allocate a cropped screenshot.</summary>
    internal Action<RectD>? GeometrySelectionCompleted { get; set; }
    internal event Action<Exception>? Failed;
    /// <summary>
    /// Told when the confirmed region could not be cut from the frame. The selector has left the screen by
    /// then, so only its owner can tell the user. Without an owner the error is thrown.
    /// </summary>
    internal Action<Exception>? SelectionFailed { get; set; }
    /// <summary>
    /// Told once per selector that chrome following the pointer missed its bounds. The selection goes on;
    /// the owner writes it to the log, the only trace such a miss leaves.
    /// </summary>
    internal Action<Exception>? ChromePlacementMissed { get; set; }
    private bool _chromePlacementMissReported;

    internal void ReportChromePlacementMiss(Exception error)
    {
        if (_chromePlacementMissReported) return;
        _chromePlacementMissReported = true;
        ChromePlacementMissed?.Invoke(error);
    }

    internal void Prepare(Func<IntPtr, bool>? applyExclusion = null)
    {
        _dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(_closed, this);
        CaptureExcluded = applyExclusion?.Invoke(Handle) ?? CaptureWindowExclusion.TryApply(Handle);
        if (RequireCaptureExclusion && !CaptureExcluded) throw new InvalidOperationException(UiText.Get("Text_D1F0DAEAA780"));
        _prepared = true;
    }

    internal void AttachFrame(FrozenFrame frame)
    {
        _dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(_closed, this);
        if (Frame is not null) throw new InvalidOperationException("A native selector owns exactly one frame per session.");
        if (frame.ScreenBounds.ToPixelBounds() != _bounds || frame.PixelWidth != (int)_bounds.Width || frame.PixelHeight != (int)_bounds.Height)
            throw new InvalidOperationException(UiText.Get("Capture.DisplayChanged"));
        if (!frame.Bitmap.IsFrozen) throw new ArgumentException("The source must be frozen.", nameof(frame));
        if (_palette["CaptureGuide.Dimmer"] is not SolidColorBrush dimmer)
            throw new InvalidOperationException("The diagnostic DIB renderer requires a solid dimmer brush.");
        bool parallel = ChromeStrategy == NativeSelectorChromeStrategy.Parallel;
        _dib = new NativeSelectorDib(frame.Bitmap, dimmer, deferPixels: parallel, frame.TakeSection());
        DibAllocations++;
        Frame = frame;
        if (parallel)
        {
            NativeSelectorDib dib = _dib;
            _dibPreparation = Task.Run(dib.InitializePixels);
            try { _chrome = CreateChrome(); }
            finally
            {
                // No paint, pixel mutation, or native resource release can race this worker.
                try { _dibPreparation.GetAwaiter().GetResult(); }
                finally { _dibPreparation = null; }
            }
        }
        SelectorTimeline.Mark?.Invoke("native-display-dib-ready");
    }

    internal void AwaitSourceDetails(Task<IReadOnlyList<WindowCandidate>> pending)
    {
        _sourceDetails = pending;
        if (pending.IsCompletedSuccessfully) SourceWindows = pending.Result;
    }

    internal void Show()
    {
        _dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(_closed, this);
        if (_dib is null) throw new InvalidOperationException("The display DIB is not ready.");
        if (IsVisible) return;
        if (!_prepared) Prepare();
        _showing = true;
        try
        {
            IsVisible = true;
            SelectorTimeline.Mark?.Invoke("native-show-start");
            _ = NativeSelectorInterop.ShowWindow(Handle, 5);
            SelectorTimeline.Mark?.Invoke("native-window-shown");
            _ = NativeSelectorInterop.UpdateWindow(Handle);
            if (!_submitted) throw new InvalidOperationException("The first native frame was not submitted.");
            // Diagnosis only: a compositor synchronization point, not a physical scan-out timestamp.
            if (SelectorTimeline.Mark is { } mark)
            {
                int result = NativeSelectorInterop.DwmFlush();
                mark(result >= 0 ? "native-dwm-flush-complete" : "native-dwm-flush-failed");
            }
            Activate();
            ClaimEscapeWithoutForeground();
        }
        catch { Close(); throw; }
        finally { _showing = false; }
        // This is the first input dispatcher turn after background submission/activation.
        // Chrome construction must not delay either that turn or the background's first paint.
        _startup = new NativeSelectorStartup(_dispatcher, () =>
        {
            if (_closed || !IsVisible) return;
            try
            {
                SelectorTimeline.Mark?.Invoke("native-pointer-prepare-start");
                PreparePointerFeedback();
                SelectorTimeline.Mark?.Invoke("native-pointer-prepare-complete");
                IsReady = true;
                SelectorTimeline.Mark?.Invoke("native-input-ready");
                RefreshHover();
                InputReady?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                try { Failed?.Invoke(error); }
                finally { Close(); }
            }
        }, ShowChrome);
    }

    internal void ChromeReady()
    {
        if (_closed) return;
        _chromeReady = true;
        SelectorTimeline.Mark?.Invoke("native-chrome-ready");
        if (_pendingChromeFocus is { } reverse) FocusChrome(reverse);
    }

    private void ShowChrome()
    {
        if (_closed || !IsVisible) return;
        _showing = true;
        try
        {
            SelectorTimeline.Mark?.Invoke("native-chrome-callback-enter");
            _ = ReadEffectivePointer();
            SelectorTimeline.Mark?.Invoke("native-feedback-prepare-start");
            PrepareVisualFeedback();
            SelectorTimeline.Mark?.Invoke("native-feedback-prepare-complete");
            var chrome = _chrome ?? CreateChrome();
            if (_closed || !IsVisible) { chrome.Dispose(); return; }
            _chrome = chrome;
            CaptureExcluded &= chrome.AllCaptureExcluded;
            // A drag can already be in progress while the optional chrome is being created.
            chrome.Update(ReadCursor(), _selection);
            chrome.Show();
            if (!_closed) SelectorTimeline.Mark?.Invoke("native-chrome-show-returned");
            if (!_closed) QueueDeferredGuides();
        }
        catch (Exception error)
        {
            try { if (!_closed) Failed?.Invoke(error); }
            finally { Close(); }
        }
        finally { _showing = false; }
    }

    private NativeSelectorChrome CreateChrome()
    {
        SelectorTimeline.Mark?.Invoke("native-chrome-create-start");
        NativeSelectorChrome chrome = ChromeStrategy == NativeSelectorChromeStrategy.Retained
            ? NativeSelectorChromeCache.Acquire(this, MagnifierAvailable, RequireCaptureExclusion)
            : new NativeSelectorChrome(this, MagnifierAvailable, RequireCaptureExclusion);
        SelectorTimeline.Mark?.Invoke("native-chrome-create-complete");
        return chrome;
    }

    // The colour mode needs the magnifier even when the setting leaves it off; it stays out of sight otherwise.
    private bool MagnifierAvailable => _showMagnifier || CopyColorText is not null;

    internal void SetChromeStamps(IReadOnlyList<NativeSelectorStamp> stamps)
    {
        if (_closed || _dib is null) return;
        foreach (Int32Rect dirty in _dib.SetStamps(stamps))
        {
            var rectangle = new NativeSelectorInterop.Rect(dirty.X, dirty.Y, dirty.Width, dirty.Height);
            _ = NativeSelectorInterop.InvalidateRect(Handle, ref rectangle, false);
        }
    }

    internal void FlushChromeStamps()
    {
        if (!_closed && IsVisible && ChromeStrategy == NativeSelectorChromeStrategy.Dib)
        {
            _ = NativeSelectorInterop.UpdateWindow(Handle);
            SelectorTimeline.Mark?.Invoke("native-static-chrome-submitted");
        }
    }

    internal void SetAnchorChromeStamp(NativeSelectorStamp? stamp)
    {
        if (_closed || _dib is null) return;
        foreach (Int32Rect dirty in _dib.SetAnchorStamp(stamp))
        {
            var rectangle = new NativeSelectorInterop.Rect(dirty.X, dirty.Y, dirty.Width, dirty.Height);
            _ = NativeSelectorInterop.InvalidateRect(Handle, ref rectangle, false);
        }
    }

    internal bool Activate()
    {
        if (!IsVisible || _closed) return false;
        bool activated = NativeSelectorInterop.SetForegroundWindow(Handle);
        _ = NativeSelectorInterop.SetFocus(Handle);
        return activated;
    }

    internal void BeginSelection(PointD bitmapPoint)
    {
        SelectorTimeline.Mark?.Invoke("selector-begin-selection");
        _dispatcher.VerifyAccess();
        if (_closed || Frame is null || _copyingColor) return;
        _scrollStart?.Stop();
        DismissStartGuide();
        if (Mode == CaptureSelectorMode.Color) { _ = CopyColorAtPointerAsync(bitmapPoint); return; }
        if (Mode == CaptureSelectorMode.Freeform) { BeginFreeform(Clamp(bitmapPoint)); return; }
        if (Mode == CaptureSelectorMode.Scroll)
        {
            _anchor = Clamp(bitmapPoint);
            _lastDragChrome = null;
            RefreshHoverAt(_anchor.Offset(_bounds.Left, _bounds.Top));
            _dragging = _hoverRegion.HasValue;
            _dragBeyondClick = false;
            if (!_dragging) ShowScrollHint();
            return;
        }
        if (PickUpPlaced(Clamp(bitmapPoint))) return;
        _placed = false;
        ResetRefitCycle();
        _lastDragChrome = null;
        _anchor = Clamp(bitmapPoint);
        // The current cursor may have reached a different window before the queued
        // press runs. Hit-test the same physical pixel we use for the drag anchor.
        RefreshHoverAt(_anchor.Offset(_bounds.Left, _bounds.Top));
        _selectedWindow = null;
        _elements?.Stop();
        _dragBeyondClick = false;
        _dragging = true;
        SetSelection(Int32Rect.Empty);
    }

    internal void MoveSelection(PointD bitmapPoint, bool refreshCorner = false)
    {
        _dispatcher.VerifyAccess();
        if (_closed || !_dragging) return;
        if (Mode == CaptureSelectorMode.Freeform) { AppendFreeform(Clamp(bitmapPoint), filter: true); return; }
        if (Mode == CaptureSelectorMode.Scroll)
        {
            PointD end = Clamp(bitmapPoint);
            if (_hoverRegion is { } client && (_dragBeyondClick || !IsWindowClick(end)))
            {
                _dragBeyondClick = true;
                SetSelection(ScrollCaptureTarget.DragRegion(client, _anchor, end));
            }
            return;
        }
        if (_moveGrip is { } grip && Selection is { } moved)
        {
            PointD point = Clamp(bitmapPoint);
            SetSelection(new RectD(point.X - grip.X, point.Y - grip.Y, moved.Width, moved.Height));
            return;
        }
        if (_hoverRegion.HasValue && !_dragBeyondClick)
        {
            if (IsWindowClick(Clamp(bitmapPoint))) return;
            _dragBeyondClick = true;
            ClearHover();
            // The message decided click versus drag. It may be the last one
            // before the pointer rests, so draw the current corner immediately.
            if (refreshCorner) bitmapPoint = Pointer();
        }
        else if (bitmapPoint != _anchor) _dragBeyondClick = true;
        ResetRefitCycle();
        SetSelection((CaptureOverlayView.ResolvePresetSelection(_anchor, PresetSize, FrameBounds)
            ?? SelectionRatios.FitDrag(_anchor, Clamp(bitmapPoint), FrameBounds, ActiveRatio, RecordingSelection)).ToPixelBounds());
    }

    internal void EndSelection(PointD bitmapPoint)
    {
        try
        {
        if (_closed || !_dragging) return;
        if (Mode == CaptureSelectorMode.Scroll)
        {
            _dragging = false;
            StopDragChromeTimer();
            _lastDragChrome = null;
            PointD end = Clamp(bitmapPoint);
            RequestScroll(_anchor, _dragBeyondClick || !IsWindowClick(end) ? end : null);
            return;
        }
        if (Mode == CaptureSelectorMode.Freeform)
        {
            AppendFreeform(Clamp(bitmapPoint));
            CompleteFreeform(release: true);
            return;
        }
        MoveSelection(bitmapPoint);
        if (_moveGrip is not null) { PutDownPlaced(); return; }
        _dragging = false;
        StopDragChromeTimer();
        _lastDragChrome = null;
        UpdateVisualFeedback();
        SetAnchorChromeStamp(null);
        // A completed drag hides the selector. Do not bring the parked WPF
        // windows back on screen for one synchronous layout before hiding them.
        bool preview = _chrome?.HasRectanglePreview == true;
        if (!preview) _chrome?.Update(ReadCursor(), _selection);
        if (_hoverRegion is { } hover && !_dragBeyondClick && IsWindowClick(Clamp(bitmapPoint)))
        {
            _selectedWindow = _hoverWindow;
            bool monitor = _hoverWholeMonitor;
            ClearHover();
            SetSelection(hover);
            CompleteSelection(hover, monitor);
            return;
        }
        if ((CaptureOverlayView.ResolvePresetSelection(_anchor, PresetSize, FrameBounds)
            ?? CaptureOverlayView.ResolveCompletedDrag(_anchor, Clamp(bitmapPoint), FrameBounds, ActiveRatio, RecordingSelection)) is { Width: >= 2, Height: >= 2 } region)
            CompleteSelection(region);
        else if (preview) _chrome?.Update(EffectivePointer, _selection);
        }
        finally { SelectorTimeline.Mark?.Invoke("selector-end-selection"); }
    }

    private PointD Clamp(PointD point) => new(Math.Clamp(point.X, 0, _bounds.Width), Math.Clamp(point.Y, 0, _bounds.Height));

    private void SetSelection(Int32Rect region)
    {
        _selection = region;
        UpdateReveal();
    }

    private void UpdateReveal()
    {
        if (_dib is null) return;
        if (Mode == CaptureSelectorMode.Freeform)
        {
            _freeformFeedbackPending = true;
            return;
        }
        UpdateShownHover();
        Int32Rect region = RevealedRegion;
        IReadOnlyList<Int32Rect> damage = _dib.SetReveal(region);
        for (int index = 0; index < damage.Count; index++)
        {
            Int32Rect dirty = damage[index];
            var rectangle = new NativeSelectorInterop.Rect(dirty.X, dirty.Y, dirty.Width, dirty.Height);
            _ = NativeSelectorInterop.InvalidateRect(Handle, ref rectangle, false);
        }
        UpdateSelectionChrome(region);
        UpdateVisualFeedback();
    }

    // Let the rectangle and eyedropper follow every sample. Only the magnifier and readout
    // share a frame budget. WM_TIMER delivers the final sample if input stops.
    internal const nuint DragChromeTimerId = 0x5a04;
    private static readonly TimeSpan DragChromeInterval = TimeSpan.FromSeconds(1d / 120);
    private TimeSpan? _lastDragChrome;
    private bool _dragChromePending;
    // Keep window-click detection and an idle press on the ordinary hover path.
    // A drag can go back through zero width/height without ending its preview.
    internal bool UseRectanglePreview => !_closed && _dragging && !RecordingSelection
        && ChromeStrategy == NativeSelectorChromeStrategy.Retained
        && Mode is (CaptureSelectorMode.Capture or CaptureSelectorMode.Text)
        && !_hoverRegion.HasValue && (_dragBeyondClick || Selection is not null);

    private void UpdateSelectionChrome(Int32Rect region)
    {
        if (_chrome is null) return;
        if (Mode == CaptureSelectorMode.Color ||
            (_dragging && Mode is (CaptureSelectorMode.Capture or CaptureSelectorMode.Text or CaptureSelectorMode.Scroll) &&
             (Selection is not null || _lastDragChrome.HasValue || UseRectanglePreview)))
        {
            // Show the first corner before creating the preview STA or moving
            // the hover tab. Subsequent moves use the ordinary WM_PAINT budget.
            if (!_lastDragChrome.HasValue && UseRectanglePreview && Selection is not null && IsVisible)
            {
                _ = NativeSelectorInterop.UpdateWindow(Handle);
                if (_closed || !_dragging || _chrome is null) return;
            }
            TimeSpan now = ReadClock();
            if (_lastDragChrome is { } last && now - last < DragChromeInterval)
            {
                if (!_dragChromePending)
                    _dragChromePending = NativeSelectorInterop.SetTimer(Handle, DragChromeTimerId, 10, IntPtr.Zero) != 0;
                if (_dragChromePending) return;
            }
            _lastDragChrome = now;
        }
        else _lastDragChrome = null;
        StopDragChromeTimer();
        _chrome.Update(EffectivePointer, region);
    }

    private void StopDragChromeTimer()
    {
        if (!_dragChromePending) return;
        _dragChromePending = false;
        if (Handle != IntPtr.Zero) _ = NativeSelectorInterop.KillTimer(Handle, DragChromeTimerId);
    }

    internal void ConfirmCurrent()
    {
        if (Mode == CaptureSelectorMode.Freeform) { CompleteFreeform(); return; }
        if (Mode == CaptureSelectorMode.Color) { _ = CopyColorAtPointerAsync(); return; }
        if (Mode == CaptureSelectorMode.Scroll)
        {
            if (_dragging) return;
            RefreshHover();
            RequestScroll(Clamp(EffectivePointer.Offset(-_bounds.Left, -_bounds.Top)));
            return;
        }
        ConfirmTarget(pinRequested: false);
    }

    internal void ConfirmSelectionAsPin()
    {
        if (TextCaptureMode || RecordingSelection || Mode == CaptureSelectorMode.Scroll) return;
        if (Mode == CaptureSelectorMode.Freeform) { CompleteFreeform(pinRequested: true); return; }
        ConfirmTarget(pinRequested: true);
    }

    internal void CompleteMonitor()
    {
        CaptureGuideArea area = CaptureModeBarLayout.ChooseArea(ReadMonitors(), ReadCursor(), _bounds);
        CompleteSelection(area.Bounds, wholeMonitor: true);
    }

    internal void CompleteSelection(RectD region, bool wholeMonitor = false, bool pinRequested = false, FreeformMask? freeform = null)
    {
        _dispatcher.VerifyAccess();
        if (_closed || _completing || _copyingColor || Frame is not { } frame) return;
        region = region.ClampTo(new RectD(0, 0, frame.PixelWidth, frame.PixelHeight)).ToPixelBounds();
        if (region.IsEmpty) return;
        _completing = true;
        SelectorTimeline.Mark?.Invoke("selector-exit-confirmed");
        try
        {
            if (GeometrySelectionCompleted is { } geometryCompleted)
            {
                Hide();
                geometryCompleted(new RectD(_bounds.Left + region.Left, _bounds.Top + region.Top, region.Width, region.Height));
                return;
            }
            var screen = new RectD(_bounds.Left + region.Left, _bounds.Top + region.Top, region.Width, region.Height);
            IReadOnlyList<WindowCandidate> windows = _sourceDetails is { IsCompletedSuccessfully: true } complete ? complete.Result : SourceWindows;
            CaptureSelectionSource source = CaptureOverlayWindow.ResolveSelectionSource(windows, screen, _selectedWindow, wholeMonitor);
            Task<CaptureSelectionSource>? pending = !TextCaptureMode && _sourceDetails is { IsCompleted: false } task
                ? ResolvePending(task, screen, _selectedWindow, wholeMonitor) : null;
            CaptureClickTarget? clicked = CaptureClickTarget.From(SourceWindows, screen, _selectedWindow, wholeMonitor);
            // The screen answers before the pixels are cut: a whole monitor is tens of megabytes to copy,
            // and the frozen frame reads the same without the selector over the desktop.
            Hide();
            BitmapSource crop;
            try { crop = freeform is null ? ScreenCaptureEngine.Crop(frame, region) : FreeformCapture.Crop(frame, freeform); }
            catch (Exception error) when (SelectionFailed is { } failed)
            {
                failed(error);
                return;
            }
            SelectionCompleted?.Invoke(this, new CaptureSelectionCompletedEventArgs(frame, region, crop, source.Title,
                recordForRepeat: freeform is null, sourcePageUrl: source.PageUrl) { SourceDetails = source.Details, PendingSource = pending, TextCapture = TextCaptureMode,
                    PinRequested = pinRequested, Freeform = freeform,
                    DelaySeconds = TextCaptureMode || pinRequested ? 0 : DelaySeconds,
                    Clicked = clicked });
        }
        finally { Close(); }
    }

    private static async Task<CaptureSelectionSource> ResolvePending(Task<IReadOnlyList<WindowCandidate>> pending, RectD screen, WindowCandidate? detected, bool monitor)
    {
        try { return CaptureOverlayWindow.ResolveSelectionSource(await pending.ConfigureAwait(false), screen, detected, monitor); }
        catch (Exception error) when (error is not OutOfMemoryException) { return CaptureSelectionSource.Empty; }
    }

    internal void CheckFocusLater()
    {
        if (!_abortOnFocusLoss || _closed || _showing || !IsVisible) return;
        _selectorFocus.CheckLater(_dispatcher, () => !_closed && !_showing && IsVisible,
            ReadForegroundWindow, Handle, _modeBar, Close);
    }

    private void Hide()
    {
        IsVisible = false;
        _chrome?.Hide();
        if (Handle != IntPtr.Zero) _ = NativeSelectorInterop.ShowWindow(Handle, 0);
    }

    public void Dispose() => Close();

    internal void Close()
    {
        _dispatcher.VerifyAccess();
        if (_closed) return;
        ReleaseEscapeClaim();
        _closed = true;
        _scrollStart?.Stop();
        _elements?.Dispose(); _elements = null; CreateElementSource = null;
        _elementScaleWindow = null;
        _pendingChromeFocus = null;
        _freeformFeedbackTimer?.Stop();
        if (_freeformFeedbackTimer is { } feedback) feedback.Tick -= OnFreeformFeedback;
        _freeformFeedbackTimer = null;
        _freeformPoints = null;
        _freeformEdit = null;
        _drafts = default;
        _freeformOutline.Clear();
        _draftBounds = null;
        FreeformEditGuide = null;
        ReleaseDeferredGuides();
        _precisionPointer?.Reset();
        _startup?.Dispose();
        _startup = null;
        _toastTimer?.Stop();
        _toastTimer = null;
        StopHoverFrames();
        StopDragChromeTimer();
        _dragging = false;
        IsReady = false;
        if (NativeSelectorInterop.GetCapture() == Handle && Handle != IntPtr.Zero) _ = NativeSelectorInterop.ReleaseCapture();
        try { Hide(); }
        finally
        {
            try
            {
                if (_chrome is { } chrome)
                {
                    if (ChromeStrategy == NativeSelectorChromeStrategy.Retained && !_displayChanged)
                        NativeSelectorChromeCache.Release(chrome);
                    else chrome.Dispose();
                }
            }
            finally
            {
                _chrome = null;
                if (Handle != IntPtr.Zero)
                {
                    IntPtr handle = Handle;
                    _ = NativeSelectorInterop.DestroyWindow(handle);
                    Owners.TryRemove(handle, out _);
                    Handle = IntPtr.Zero;
                }
                try { _dibPreparation?.GetAwaiter().GetResult(); }
                finally
                {
                    _dibPreparation = null;
                    _dib?.Dispose();
                    _dib = null;
                    _visualFeedback?.Dispose();
                    _visualFeedback = null;
                    if (_borderPen != IntPtr.Zero) _ = NativeSelectorInterop.DeleteObject(_borderPen);
                    if (_freeformClosingPen != IntPtr.Zero) _ = NativeSelectorInterop.DeleteObject(_freeformClosingPen);
                    _ = NativeSelectorInterop.GdiFlush();
                    _borderPen = _freeformClosingPen = IntPtr.Zero;
                    Frame = _otherFrame = null;
                    SourceWindows = [];
                    _sourceDetails = null;
                    _selectedWindow = null;
                    ClearHover();
                    DetachModeBar();
                    CopyColorText = null;
                    ColorCopied = null;
                    SelectorTimeline.Mark?.Invoke("native-resources-released");
                    Closed?.Invoke(this, EventArgs.Empty);
                    SelectorTimeline.Mark?.Invoke("selector-closed");
                }
            }
        }
    }

    private static ushort RegisterWindowClass()
    {
        var info = new NativeSelectorInterop.WindowClass
        {
            Size = (uint)Marshal.SizeOf<NativeSelectorInterop.WindowClass>(), Procedure = Procedure,
            Instance = NativeSelectorInterop.GetModuleHandle(null), ClassName = ClassName,
            Cursor = NativeSelectorInterop.LoadCursor(IntPtr.Zero, new IntPtr(32515)),
        };
        ushort atom = NativeSelectorInterop.RegisterClassEx(ref info);
        if (atom == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        return atom;
    }

    private static IntPtr DispatchWindowMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (!Owners.TryGetValue(hwnd, out NativeCaptureOverlay? owner)) return NativeSelectorInterop.DefWindowProc(hwnd, message, wParam, lParam);
        try
        {
            IntPtr result = owner.WindowMessage(hwnd, message, wParam, lParam);
            // A startup step still queued behind this input or paint runs on the next dispatcher turn
            // instead of WPF's background timer tick (NativeSelectorStartup.QueueDrained).
            owner._startup?.QueueDrained();
            return result;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Never unwind managed exceptions through user32. The coordinator receives the failure.
            _ = owner._dispatcher.BeginInvoke(new Action(() => { try { owner.Failed?.Invoke(error); } finally { owner.Close(); } }));
            return IntPtr.Zero;
        }
    }

    private IntPtr WindowMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        switch (message)
        {
            case 0x003D when unchecked((int)lParam.ToInt64()) == -25: // WM_GETOBJECT / UiaRootObjectId
                return HandleAutomationMessage(hwnd, wParam, lParam);
            case 0x0113 when (nuint)wParam == DragChromeTimerId:
                if (_dragChromePending && !_closed) UpdateSelectionChrome(RevealedRegion);
                return IntPtr.Zero;
            case 0x0113 when (nuint)wParam == HoverTimerId: // WM_TIMER: retained hover feedback.
                OnHoverFrame();
                return IntPtr.Zero;
            case 0x0014: return new IntPtr(1); // WM_ERASEBKGND: every invalid pixel is copied in WM_PAINT.
            case 0x000F:
                Paint(hwnd);
                return IntPtr.Zero;
            case 0x0020 when (lParam.ToInt64() & 0xffff) == 1
                && (Mode is CaptureSelectorMode.Scroll or CaptureSelectorMode.Color || (_placed && OverPlaced(ReadCursor()))):
                // Windows tracks the eyedropper even while the preview is still drawing.
                // The message already names this window, so no lookup runs on the move path.
                _ = NativeSelectorInterop.SetCursor(ModeCursor());
                return new IntPtr(1);
            case 0x020A: // WM_MOUSEWHEEL: signed high word, 120 units per level.
                if (HandleWheel(unchecked((short)((wParam.ToInt64() >> 16) & 0xffff)))) return IntPtr.Zero;
                break;
            case 0x0201: // WM_LBUTTONDOWN
                KeyboardFocusCue.NotifyPointerInput();
                BeginSelection(ButtonPoint(lParam));
                if (!_closed && Mode != CaptureSelectorMode.Color) _ = NativeSelectorInterop.SetCapture(hwnd);
                return IntPtr.Zero;
            case 0x0200: // WM_MOUSEMOVE
                HandlePointerMove(lParam);
                return IntPtr.Zero;
            case 0x0204: // WM_RBUTTONDOWN
                KeyboardFocusCue.NotifyPointerInput();
                if (!DiscardFreeformStroke()) Close();
                return IntPtr.Zero;
            case 0x0202:
                EndSelection(ButtonPoint(lParam));
                if (NativeSelectorInterop.GetCapture() == hwnd) _ = NativeSelectorInterop.ReleaseCapture();
                return IntPtr.Zero;
            case 0x0215: // WM_CAPTURECHANGED: an interrupted drag must not complete later.
                if (_dragging && DiscardFreeformStroke()) return IntPtr.Zero;
                if (_moveGrip is not null) { PutDownPlaced(); return IntPtr.Zero; }
                if (_dragging)
                {
                    _dragging = false;
                    ResetRefitCycle();
                    ClearHover();
                    SetSelection(Int32Rect.Empty);
                }
                return IntPtr.Zero;
            case 0x0100:
                if (wParam.ToInt32() is 0x10 or 0xA0 or 0xA1) { _ = Pointer(); _chrome?.Update(EffectivePointer, _selection); }
                var key = System.Windows.Input.KeyInterop.KeyFromVirtualKey(ShortcutInput.VirtualKey(wParam, lParam));
                if ((lParam.ToInt64() & 0x40000000) != 0 && ScrollStartDelay.StartsCapture(key)) return IntPtr.Zero;
                if (HandleKey(key, System.Windows.Input.Keyboard.Modifiers))
                    return IntPtr.Zero;
                break;
            case 0x0101:
                if (wParam.ToInt32() is 0x10 or 0xA0 or 0xA1) { _ = Pointer(); _chrome?.Update(EffectivePointer, _selection); }
                break;
            case 0x0312 when wParam.ToInt64() == EscapeHotkeyId: // WM_HOTKEY: Esc before the selector was activated.
                OnEscapeHotkey();
                return IntPtr.Zero;
            case 0x0006:
                if ((wParam.ToInt64() & 0xffff) == 0) CheckFocusLater();
                else ReleaseEscapeClaim();
                break;
            case 0x0010: // WM_CLOSE
                Close();
                return IntPtr.Zero;
            case 0x007E: // display layout changed; never return a crop against stale geometry.
            case 0x02E0:
                _displayChanged = true;
                NativeSelectorChromeCache.Trim();
                Close();
                return IntPtr.Zero;
            case 0x0082:
                Owners.TryRemove(hwnd, out _);
                Handle = IntPtr.Zero;
                if (!_closed) Close();
                break;
        }
        return NativeSelectorInterop.DefWindowProc(hwnd, message, wParam, lParam);
    }

    private static IntPtr _scrollCursor;

    /// <summary>The selector borrows the colour cursor from its per-monitor feedback profile.</summary>
    private IntPtr ModeCursor() => Mode switch
    {
        // The Windows vertical scroll (pan) cursor, else the vertical resize arrows.
        CaptureSelectorMode.Scroll => _scrollCursor != IntPtr.Zero ? _scrollCursor : _scrollCursor = LoadScrollCursor(),
        CaptureSelectorMode.Color when _visualFeedback is not null => _visualFeedback.ColorCursor(ReadCursor()),
        // The four-way move cursor over a placed region, else the crosshair.
        _ => NativeSelectorInterop.LoadCursor(IntPtr.Zero, new IntPtr(OverPlaced(ReadCursor()) ? 32646 : 32515)),
    };

    /// <summary>Applies <see cref="ModeCursor"/> at once after a mode change, when the pointer is over the selector.</summary>
    private void RefreshSystemCursor()
    {
        if (_closed || !IsVisible) return;
        if (NativeSelectorInterop.WindowFromPoint(ReadCursor()) == Handle) _ = NativeSelectorInterop.SetCursor(ModeCursor());
    }

    private static IntPtr LoadScrollCursor()
    {
        IntPtr cursor = NativeSelectorInterop.LoadCursor(IntPtr.Zero, new IntPtr(32652));
        return cursor != IntPtr.Zero ? cursor : NativeSelectorInterop.LoadCursor(IntPtr.Zero, new IntPtr(32645));
    }

    // A busy dispatcher may process a button message after the mouse has already moved.
    // Preserve the exact client pixel carried by that message. Shift precision uses the
    // live (warped) cursor, as do desktops outside the signed 16-bit mouse message range.
    internal PointD ButtonPoint(IntPtr coordinates)
    {
        if (PrecisionActive || (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ||
            _bounds.Width > short.MaxValue || _bounds.Height > short.MaxValue) return Pointer();

        long packed = coordinates.ToInt64();
        var pixel = new PointD(unchecked((short)packed), unchecked((short)(packed >> 16)));
        _effectivePointer = pixel.Offset(_bounds.Left, _bounds.Top);
        _pointerInitialized = true;
        return Clamp(pixel);
    }

    private void HandlePointerMove(IntPtr coordinates)
    {
        if (!_dragging)
        {
            _ = Pointer();
            if (Mode == CaptureSelectorMode.Color)
            {
                // Colour mode has no hover targets or reveal. Use the same physical
                // pixel for the lens and the software pointer if a cursor is unavailable.
                UpdateSelectionChrome(Int32Rect.Empty);
                UpdateVisualFeedback();
            }
            else RefreshHover();
            return;
        }

        // Only freeform and scroll gestures need a sequence of historical pixels.
        if (Mode is CaptureSelectorMode.Freeform or CaptureSelectorMode.Scroll)
        {
            MoveSelection(ButtonPoint(coordinates));
            return;
        }

        // Use event pixels until we can distinguish a window click from a drag.
        // Then draw the latest corner even if WM_MOUSEMOVE is late. A repeated
        // pointer position can still need a pending magnifier/readout refresh.
        if (_hoverRegion.HasValue && !_dragBeyondClick)
            MoveSelection(ButtonPoint(coordinates), refreshCorner: true);
        else
            MoveSelection(Pointer());

        // WM_PAINT has lower priority than input. Give pending invalidations a
        // chance to reach the screen even under a continuous stream of moves.
        if (IsVisible && !_closed && Selection is not null &&
            Stopwatch.GetElapsedTime(_lastPaint) >= TimeSpan.FromMilliseconds(8))
            _ = NativeSelectorInterop.UpdateWindow(Handle);
    }

    private PointD Pointer()
    {
        return ReadEffectivePointer();
    }

    private void Paint(IntPtr hwnd)
    {
        IntPtr dc = NativeSelectorInterop.BeginPaint(hwnd, out NativeSelectorInterop.Paint paint);
        try
        {
            if (_closed || _dib is null || dc == IntPtr.Zero) return;
            NativeSelectorInterop.Rect r = paint.Rectangle;
            if (!_submitted) SelectorTimeline.Mark?.Invoke("native-first-paint-start");
            PaintTo(dc, r);
            _lastPaint = Stopwatch.GetTimestamp();
            if (!_submitted && r.Left <= 0 && r.Top <= 0 && r.Right >= _dib.Width && r.Bottom >= _dib.Height)
            {
                _submitted = true;
                SelectorTimeline.Mark?.Invoke("native-first-full-frame-submitted");
            }
        }
        finally { _ = NativeSelectorInterop.EndPaint(hwnd, ref paint); }
    }

    internal void PaintTo(IntPtr dc) => PaintTo(dc, new NativeSelectorInterop.Rect(0, 0, (int)_bounds.Width, (int)_bounds.Height));

    internal void PaintTo(IntPtr dc, NativeSelectorInterop.Rect r)
    {
        if (_closed || _dib is null || dc == IntPtr.Zero) return;
        if (!NativeSelectorInterop.BitBlt(dc, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top,
            _dib.Dc, r.Left, r.Top, 0x00CC0020)) throw new Win32Exception(Marshal.GetLastWin32Error());
        Int32Rect revealed = RevealedRegion;
        if (Mode == CaptureSelectorMode.Freeform) PaintFreeform(dc);
        else if (revealed.Width > 0 && revealed.Height > 0)
            NativeSelectorFrame.Paint(dc, revealed, _dib.Width, _dib.Height, _frameStroke, _frameKeyline);
        _chrome?.PaintDragPreview(dc, r);
        _visualFeedback?.Paint(dc);
        if (!NativeSelectorInterop.GdiFlush()) throw new Win32Exception(Marshal.GetLastWin32Error());
    }
}
