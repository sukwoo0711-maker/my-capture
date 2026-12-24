using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using MyCapture.App.Diagnostics;
using MyCapture.App.Themes;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Core.Queue;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;

namespace MyCapture.App.Capture;

/// <summary>
/// Borderless, selection-only frozen-frame overlay. It never hosts editing UI.
/// </summary>
internal sealed class CaptureOverlayWindow : Window
{
    private FrozenFrame? _frame;
    private readonly RectD _screenBounds;
    private readonly CaptureOverlayView _view;
    private readonly SelectorFocus _selectorFocus = new();
    private readonly bool _abortOnFocusLoss;
    private bool _completed;
    private Task<IReadOnlyList<WindowCandidate>>? _pendingSourceWindows;
    private bool _placingPhysicalBounds;
    private RectD? _pendingSelection;
    private RegionSelectionEventArgs? _pendingSelectionDetails;

    internal CaptureOverlayWindow(
        FrozenFrame frame,
        bool abortOnFocusLoss,
        bool showMagnifier = true,
        bool showSelectionGrid = true)
        : this(frame.ScreenBounds, abortOnFocusLoss, showMagnifier, frame, showSelectionGrid)
    {
    }

    internal CaptureOverlayWindow(
        RectD screenBounds,
        bool abortOnFocusLoss,
        bool showMagnifier,
        FrozenFrame? frame = null,
        bool showSelectionGrid = true)
    {
        _screenBounds = screenBounds.ToPixelBounds();
        if (_screenBounds.IsEmpty)
        {
            throw new ArgumentException("A non-empty virtual-desktop rectangle is required.", nameof(screenBounds));
        }

        _frame = frame;
        SelectorTimeline.Begin("wpf");
        _abortOnFocusLoss = abortOnFocusLoss;
        _view = frame is null
            ? new CaptureOverlayView(_screenBounds, frame: null, showMagnifier, showSelectionGrid)
            : new CaptureOverlayView(frame, showMagnifier, showSelectionGrid);

        // Frozen pixels and selection geometry must appear immediately and exactly; a reveal
        // transform here would expose the live desktop for a frame and make edge selection feel
        // imprecise. All normal application windows still use the shared entrance motion.
        FluidMotion.SetWindowEntrance(this, false);
        ConfigureWindowChrome(_screenBounds);
        Content = _view;

        _view.SelectionConfirmed += OnSelectionConfirmed;
        _view.CancelRequested += OnCancelRequested;
        _view.ActionRequested += OnActionRequested;
        SourceInitialized += OnSourceInitialized;
        ContentRendered += OnContentRendered;
        DpiChanged += OnDpiChanged;
        Deactivated += OnDeactivated;
        Activated += OnActivated;
        IsForeground = () => GetForegroundWindow() == new WindowInteropHelper(this).Handle;
        TakeForeground = () => _ = Activate();
    }

    private void ConfigureWindowChrome(RectD screenBounds)
    {
        Title = UiText.Get("Text_3816B940D53C");
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ShowInTaskbar = false;
        Topmost = true;
        AllowsTransparency = false;
        Background = System.Windows.Media.Brushes.Black;
        // Anchor HWND creation on the virtual desktop's top-left display. SourceInitialized then
        // applies the exact physical-pixel rectangle with SetWindowPos; this initial placement
        // prevents WPF from choosing the primary monitor's DPI for a negative-origin desktop.
        MonitorInfo anchor = MonitorEnumerator.GetFromPoint(
            new PointD(screenBounds.Left, screenBounds.Top));
        double scale = anchor.ScaleFactor > 0 ? anchor.ScaleFactor : 1.0;
        Left = screenBounds.Left / scale;
        Top = screenBounds.Top / scale;
        Width = Math.Max(1, screenBounds.Width / scale);
        Height = Math.Max(1, screenBounds.Height / scale);
    }

    /// <summary>The picture on the screen; the view can swap it for the same moment with or without the pointer.</summary>
    internal FrozenFrame? CurrentFrame => _view.Frame ?? _frame;

    internal void AttachFrame(FrozenFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (_completed) return;
        if (frame.ScreenBounds.ToPixelBounds() != _screenBounds.ToPixelBounds())
            throw Themes.UserFacingError.Mark(new InvalidOperationException(UiText.Get("Capture.DisplayChanged")));
        _frame = frame;
        _view.AttachFrame(frame);
        if (IsVisible)
        {
            PlacePhysicalBounds();
        }

        CompletePendingSelection();
    }

    /// <summary>
    /// The window list's geometry, z-order and titles are final, but the page and application details
    /// are still being read. A selection never waits for them: it completes at once with its title and
    /// carries the details as <see cref="CaptureSelectionCompletedEventArgs.PendingSource"/>, resolved for
    /// the same window from <paramref name="confirmed"/> exactly as an immediate selection would be.
    /// When the read finishes while the selector is still open, its list is replaced, so later
    /// selections carry the details directly.
    /// </summary>
    internal void AwaitSourceDetails(Task<IReadOnlyList<WindowCandidate>> confirmed)
    {
        ArgumentNullException.ThrowIfNull(confirmed);
        if (_completed) return;
        if (confirmed.IsCompletedSuccessfully)
        {
            ConfirmSourceDetails(confirmed.Result);
            return;
        }

        _pendingSourceWindows = confirmed;
        _ = confirmed.ContinueWith(task => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!ReferenceEquals(_pendingSourceWindows, task)) return;
            if (task.IsCompletedSuccessfully) ConfirmSourceDetails(task.Result);
            else _pendingSourceWindows = null;
        })), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>Replaces the window list with its confirmed details.</summary>
    internal void ConfirmSourceDetails(IReadOnlyList<WindowCandidate> windows)
    {
        ArgumentNullException.ThrowIfNull(windows);
        if (_completed) return;
        SourceWindows = windows;
        _pendingSourceWindows = null;
    }

    internal bool SourceDetailsPendingForTest => _pendingSourceWindows is not null;

    /// <summary>The window list with its page and application details, while those are still being read.</summary>
    internal Task<IReadOnlyList<WindowCandidate>>? PendingSourceWindows => _pendingSourceWindows;

    private void CompletePendingSelection()
    {
        if (_frame is null || _pendingSelection is not RectD pending) return;
        RegionSelectionEventArgs? details = _pendingSelectionDetails;
        _pendingSelection = null;
        _pendingSelectionDetails = null;
        CompleteSelection(pending, details?.DetectedWindow, details?.TextCapture == true,
            details?.WholeMonitor == true, details?.PinRequested == true, details?.FreeformMask);
    }

    /// <summary>Raised after a valid drag is cropped and the overlay has been hidden.</summary>
    internal event EventHandler<CaptureSelectionCompletedEventArgs>? SelectionCompleted;

    /// <summary>
    /// Told when the confirmed region could not be cut from the frame. The overlay has left the screen by
    /// then, so only its owner can tell the user. Without an owner the error is thrown.
    /// </summary>
    internal Action<Exception>? SelectionFailed { get; set; }

    internal void ConfirmSelectionAsPin() => _view.ConfirmSelectionAsPin();

    /// <summary>Switches the selector's mode as the bar would.</summary>
    internal void SelectMode(CaptureSelectorMode mode) => _view.SelectMode(mode);

    internal CaptureSelectorMode Mode => _view.Mode;

    /// <summary>The delay armed in the bar (0 for none).</summary>
    internal int ArmedDelaySeconds
    {
        get => _view.ArmedDelaySeconds;
        set => _view.ArmedDelaySeconds = value;
    }

    internal string? FreeformUnavailableReason
    {
        get => _view.FreeformUnavailableReason;
        set => _view.FreeformUnavailableReason = value;
    }

    internal event EventHandler? SelectionCancelled;

    /// <summary>
    /// Optional fixed-size preset for this selection. When set, the overlay lets the user
    /// drag only the top-left position: the drag start seeds a rectangle of exactly the
    /// preset size (clamped to the frame), so repeated recordings keep identical dimensions.
    /// </summary>
    internal System.Drawing.Size? PresetSize
    {
        get => _view.PresetSize;
        set => _view.PresetSize = value;
    }

    /// <summary>Recording needs geometry only; it must not allocate a cropped screenshot.</summary>
    internal Action<RectD>? GeometrySelectionCompleted { get; set; }

    internal IReadOnlyList<WindowCandidate> SourceWindows
    {
        get => _view.WindowCandidates;
        set => _view.WindowCandidates = value ?? [];
    }

    /// <summary>Highlights and click-selects the top-level window under the pointer.</summary>
    internal bool DetectWindows
    {
        get => _view.DetectWindows;
        set => _view.DetectWindows = value;
    }

    /// <summary>Copies the frozen pixel colour on C; null disables the key.</summary>
    internal Func<string, Task<bool>>? CopyColorText
    {
        get => _view.CopyColorText;
        set => _view.CopyColorText = value;
    }

    internal Action<ColorCopyFeedback>? ColorCopied
    {
        get => _view.ColorCopied;
        set => _view.ColorCopied = value;
    }

    internal Func<MyCapture.Core.Settings.ColorFormat> ReadColorFormat
    {
        get => _view.ReadColorFormat;
        set => _view.ReadColorFormat = value ?? (() => MyCapture.Core.Settings.ColorFormat.Hex);
    }

    /// <summary>Lets T switch this selection between image and text capture.</summary>
    internal bool TextCaptureAvailable
    {
        get => _view.TextCaptureAvailable;
        set => _view.TextCaptureAvailable = value;
    }

    internal bool TextCaptureMode
    {
        get => _view.TextCaptureMode;
        set => _view.TextCaptureMode = value;
    }

    /// <summary>Shows the key badges in the mode bar; the status and target tab always show.</summary>
    internal bool ShowShortcutHints
    {
        get => _view.ShowShortcutHints;
        set => _view.ShowShortcutHints = value;
    }

    /// <summary>The screenshot selector's mode bar at the top of the pointer's monitor.</summary>
    internal bool ShowModeBar
    {
        get => _view.ShowModeBar;
        set => _view.ShowModeBar = value;
    }

    /// <summary>The short start guide in the middle of the bar's monitor.</summary>
    internal bool ShowStartGuide
    {
        get => _view.ShowStartGuide;
        set => _view.ShowStartGuide = value;
    }

    internal bool ShowKeyPanel
    {
        get => _view.ShowKeyPanel;
        set => _view.ShowKeyPanel = value;
    }

    internal Func<bool, bool>? ClaimKeyPanel
    {
        set
        {
            _view.StartGuideClaimedForKeyPanel = _view.ShowStartGuide;
            _view.ClaimKeyPanel = value;
        }
    }

    internal Func<MyCapture.Core.Settings.Hotkey>? ReadPasteToScreenHotkey
    {
        set => _view.ReadPasteToScreenHotkey = value;
    }

    internal MyCapture.Core.Settings.Hotkey PasteToScreenHotkey
    {
        get => _view.PasteToScreenHotkey;
        set => _view.PasteToScreenHotkey = value;
    }

    internal bool PinSelectionAvailable
    {
        get => _view.PinSelectionAvailable;
        set => _view.PinSelectionAvailable = value;
    }

    /// <summary>The bar's capture/record switch and ⋯ menu; the owner runs <see cref="ActionRequested"/>.</summary>
    internal bool OffersOtherActions
    {
        get => _view.OffersOtherActions;
        set => _view.OffersOtherActions = value;
    }

    internal Func<bool> CanRepeatLastRegion
    {
        get => _view.CanRepeatLastRegion;
        set => _view.CanRepeatLastRegion = value ?? (() => true);
    }

    /// <summary>The regions captured earlier in this session, newest first; null leaves the , and . keys unbound.</summary>
    internal Func<IReadOnlyList<MyCapture.Core.Capture.RegionHistoryEntry>>? ReadRecentRegions
    {
        get => _view.ReadRecentRegions;
        set => _view.ReadRecentRegions = value;
    }

    /// <summary>
    /// Raised when the record switch or a ⋯ command was chosen. The selector then closes without a
    /// capture, like a cancel, and the owner starts the command once it is gone.
    /// </summary>
    internal Func<bool>? CanSwitchToRecording { set => _view.CanSwitchToRecording = value; }
    internal event EventHandler<CaptureSelectorRequest>? ActionRequested;

    /// <summary>The recording region selector's wording and colour.</summary>
    internal bool RecordingSelection
    {
        get => _view.RecordingSelection;
        set
        {
            _view.RecordingSelection = value;
            Title = UiText.Get(value ? "Onboard_RecordSelectTitle" : "Text_3816B940D53C");
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        // EnsureHandle may create this HWND solely to apply recording exclusion.
        // PlaceTopmost uses SWP_SHOWWINDOW, so never call it while still hidden.
        // ContentRendered reasserts physical placement after the authorized Show.
        _view.OwnWindowHandle = new WindowInteropHelper(this).Handle;
        SelectorTimeline.Mark?.Invoke("source-initialized");
        ResidentProbeWindowHook.SourceInitialized?.Invoke(this);
        // The resident probe's breakdown: the window messages Show sends synchronously, in order.
        if (SelectorTimeline.Mark is not null && HwndSource.FromHwnd(_view.OwnWindowHandle) is { } source)
            source.AddHook(MarkMessages);
        if (IsVisible) PlacePhysicalBounds();
    }

    private void PlacePhysicalBounds()
    {
        if (_placingPhysicalBounds)
        {
            return;
        }

        _placingPhysicalBounds = true;
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        try
        {
            if (hwnd != IntPtr.Zero)
            {
                PhysicalWindowPositioner.PlaceTopmost(hwnd, _frame?.ScreenBounds ?? _screenBounds);
            }
        }
        finally
        {
            _placingPhysicalBounds = false;
        }
    }

    private void OnContentRendered(object? sender, EventArgs e)
    {
        // WPF can perform one final DPI/layout adjustment after SourceInitialized. Reassert the
        // virtual-desktop physical rectangle before accepting input so mixed-DPI edges stay exact.
        SelectorTimeline.Mark?.Invoke("content-rendered");
        PlacePhysicalBounds();
        _view.Focus();
        _ = Activate();
        _view.InitializePointer();
        SelectorTimeline.Mark?.Invoke("content-rendered-handled");
        // ContentRendered is after the first presented frame. Even the discovery chip is built later.
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
            new Action(_view.NotifyFirstFramePresented));
    }

    /// <summary>
    /// On the first capture after launch Windows activates the new window inside its own thread but
    /// leaves the other program in the foreground until the coordinator activates it after
    /// <see cref="Window.Show"/> returns, 30 to 60 ms later, and keys pressed meanwhile went to that
    /// program. Asking for the foreground here, as the window becomes visible, closes that gap.
    /// </summary>
    private void OnActivated(object? sender, EventArgs e)
    {
        SelectorTimeline.Mark?.Invoke("activated-event");
        if (!_completed && IsVisible && !_takingForeground && !IsForeground())
        {
            _takingForeground = true;
            try { TakeForeground(); }
            finally { _takingForeground = false; }
        }
        _view.InitializePointer();
    }

    private bool _takingForeground;

    private int _markedMessages;

    private IntPtr MarkMessages(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (SelectorTimeline.Mark is { } mark && _markedMessages < 48 && message is 0x0003 or 0x0005 or 0x0006 or 0x0007
                or 0x000F or 0x0014 or 0x0018 or 0x001C or 0x0046 or 0x0047 or 0x0085 or 0x0086 or 0x0281 or 0x0282 or 0x02E0)
        {
            _markedMessages++;
            mark("msg-0x" + message.ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
        }
        return IntPtr.Zero;
    }

    /// <summary>Whether this window is the system foreground window; replaced in tests.</summary>
    internal Func<bool> IsForeground { get; set; }

    /// <summary>Brings this window to the foreground; replaced in tests.</summary>
    internal Action TakeForeground { get; set; }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    /// <summary>
    /// The selector takes keyboard focus in <see cref="OnContentRendered"/>, after its first frame:
    /// moving focus earlier costs a text-services round trip that delayed that frame. Until then keys
    /// reach this window, which the system activates about 50 ms sooner, and an Esc or a mode key
    /// pressed as the selector appeared was lost. Keys aimed at the window itself now go to the
    /// selector exactly as they would with focus; keys from the selector or its bar reach it directly.
    /// </summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && !_completed && ReferenceEquals(e.OriginalSource, this)) _view.HandleKeyDown(e);
    }

    /// <inheritdoc cref="OnKeyDown"/>
    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (!e.Handled && !_completed && ReferenceEquals(e.OriginalSource, this)) _view.HandleKeyUp(e);
    }

    private void OnDpiChanged(object? sender, DpiChangedEventArgs e)
    {
        if (!_placingPhysicalBounds)
        {
            _ = Dispatcher.BeginInvoke(new Action(PlacePhysicalBounds));
        }
    }

    private void OnSelectionConfirmed(object? sender, RegionSelectionEventArgs e)
    {
        if (_completed)
        {
            return;
        }

        if (_frame is null && GeometrySelectionCompleted is null)
        {
            _pendingSelection = e.BitmapRegion;
            _pendingSelectionDetails = e;
            return;
        }

        CompleteSelection(e.BitmapRegion, e.DetectedWindow, e.TextCapture, e.WholeMonitor, e.PinRequested, e.FreeformMask);
    }

    internal void CompleteSelection(RectD bitmapRegion) => CompleteSelection(bitmapRegion, null, false);

    internal void CompleteSelection(RectD bitmapRegion, WindowCandidate? detectedWindow, bool textCapture,
        bool wholeMonitor = false, bool pinRequested = false, FreeformMask? freeformMask = null)
    {
        if (_completed)
        {
            return;
        }

        _completed = true;
        SelectorTimeline.Mark?.Invoke("selector-exit-confirmed");
        _view.EndSelection();
        _view.EndPointerInteraction();
        if (GeometrySelectionCompleted is { } geometryCompleted)
        {
            RectD screenRegion = new(_screenBounds.Left + bitmapRegion.Left,
                _screenBounds.Top + bitmapRegion.Top, bitmapRegion.Width, bitmapRegion.Height);
            Hide();
            try { geometryCompleted(screenRegion); }
            finally { Close(); }
            return;
        }
        FrozenFrame frame = CurrentFrame ?? throw new InvalidOperationException("A frozen capture frame is required.");
        var selectedScreenRegion = new RectD(_screenBounds.Left + bitmapRegion.Left, _screenBounds.Top + bitmapRegion.Top,
            bitmapRegion.Width, bitmapRegion.Height);
        // The window is chosen from the hotkey-time geometry, z-order and titles, which the confirmed
        // list keeps unchanged; only its page and application details can still be on the way.
        CaptureSelectionSource source = ResolveSelectionSource(SourceWindows, selectedScreenRegion, detectedWindow,
            wholeMonitor);
        Task<CaptureSelectionSource>? pendingSource = !textCapture && _pendingSourceWindows is { IsCompleted: false } pending
            ? ResolveWhenConfirmedAsync(pending, selectedScreenRegion, detectedWindow, wholeMonitor)
            : null;
        if (!textCapture && _pendingSourceWindows is { IsCompletedSuccessfully: true } confirmed)
        {
            // Read finished, but its dispatcher turn to replace the list has not run yet.
            source = ResolveSelectionSource(confirmed.Result, selectedScreenRegion, detectedWindow, wholeMonitor);
        }

        // Remove the dimmed overlay before the normal editor window is created, and before the pixels are
        // cut: a whole monitor is tens of megabytes to copy, and the screen answers first. The original
        // frozen frame and cropped physical pixels are retained; the desktop is never recaptured.
        Hide();
        try
        {
            System.Windows.Media.Imaging.BitmapSource crop;
            try
            {
                crop = freeformMask is null
                    ? ScreenCaptureEngine.Crop(frame, bitmapRegion) : FreeformCapture.Crop(frame, freeformMask);
            }
            catch (Exception error) when (SelectionFailed is { } failed)
            {
                failed(error);
                return;
            }

            SelectionCompleted?.Invoke(
                this,
                new CaptureSelectionCompletedEventArgs(frame, bitmapRegion, crop, source.Title,
                    sourcePageUrl: source.PageUrl, recordForRepeat: freeformMask is null)
                {
                    TextCapture = textCapture,
                    PinRequested = pinRequested,
                    SourceDetails = source.Details,
                    PendingSource = pendingSource,
                    Freeform = freeformMask,
                    DelaySeconds = textCapture || pinRequested ? 0 : _view.DelaySeconds,
                    Clicked = CaptureClickTarget.From(SourceWindows, selectedScreenRegion, detectedWindow, wholeMonitor),
                });
        }
        finally
        {
            Close();
        }
    }

    /// <summary>
    /// The title, page and application of the window a selection captures. Application and folder
    /// always come from the same window as the title.
    /// </summary>
    internal static CaptureSelectionSource ResolveSelectionSource(IReadOnlyList<WindowCandidate> windows,
        RectD selectedScreenRegion, WindowCandidate? detectedWindow, bool wholeMonitor)
    {
        ArgumentNullException.ThrowIfNull(windows);
        // The full-screen button, like a desktop click, captures a monitor rather than a window.
        if (wholeMonitor) return CaptureSelectionSource.Empty;
        WindowCandidate? sourceWindow = WindowCandidateService.ResolveSourceWindow(windows, selectedScreenRegion);
        string sourceTitle = sourceWindow?.Title ?? string.Empty;
        string sourcePageUrl = WindowCandidateService.ResolveSourcePageUrl(windows, selectedScreenRegion);
        CaptureSourceDetails sourceDetails = sourceWindow?.Source ?? CaptureSourceDetails.Empty;
        // No window covers the centre, so this one was named by how much of it the region takes in. When
        // windows had moved around the pixels, another may have come to the centre: keep no details then.
        if (windows is ConfirmedWindows { LayoutHeld: false }
            && sourceWindow?.ScreenBounds.Contains(selectedScreenRegion.Center) == false)
            sourceDetails = CaptureSourceDetails.Empty;
        if (detectedWindow is not null)
        {
            // A clicked window is the source even when another window overlaps its centre.
            // Prefer the latest candidate snapshot, which may carry a page URL read after the freeze.
            WindowCandidate window = windows.FirstOrDefault(candidate => candidate.Handle == detectedWindow.Handle)
                ?? detectedWindow;
            // A desktop click captures one whole monitor. Neither the shell's caption nor a
            // window that happens to cover the monitor centre is that capture's source.
            if (WindowCandidateService.IsDesktopShell(window, windows)) return CaptureSelectionSource.Empty;
            if (!string.IsNullOrWhiteSpace(window.Title))
            {
                sourceTitle = window.Title;
                sourcePageUrl = MyCapture.Core.Capture.SourcePageUrl.Normalize(window.SourcePageUrl);
                sourceDetails = window.Source ?? CaptureSourceDetails.Empty;
            }
        }

        return new CaptureSelectionSource(sourceTitle, sourcePageUrl, sourceDetails);
    }

    internal static async Task<CaptureSelectionSource> ResolveWhenConfirmedAsync(
        Task<IReadOnlyList<WindowCandidate>> confirmed, RectD selectedScreenRegion, WindowCandidate? detectedWindow,
        bool wholeMonitor)
    {
        IReadOnlyList<WindowCandidate> windows;
        try { windows = await confirmed.ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return CaptureSelectionSource.Empty; }
        return ResolveSelectionSource(windows, selectedScreenRegion, detectedWindow, wholeMonitor);
    }

    private void OnCancelRequested(object? sender, EventArgs e)
    {
        SelectorTimeline.Mark?.Invoke("selector-exit-cancel");
        Cancel();
    }

    private void OnActionRequested(object? sender, CaptureSelectorRequest request)
    {
        if (_completed) return;
        _completed = true;
        _view.EndSelection();
        Hide();
        try { ActionRequested?.Invoke(this, request); }
        finally { Close(); }
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        _view.EndPointerInteraction();
        if (_abortOnFocusLoss && IsVisible && !_completed)
        {
            _selectorFocus.CheckLater(Dispatcher, () => !_completed && IsVisible, GetForegroundWindow,
                new WindowInteropHelper(this).Handle, _view.ActiveModeBar, Cancel);
        }
    }

    private void Cancel()
    {
        if (_completed)
        {
            return;
        }

        _completed = true;
        _view.EndSelection();
        SelectionCancelled?.Invoke(this, EventArgs.Empty);
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _completed = true;
        _view.ReleaseResources();
        _frame = null;
        _pendingSelection = null;
        _pendingSelectionDetails = null;
        _pendingSourceWindows = null;
        Content = null;
        GeometrySelectionCompleted = null;
        SourceWindows = [];
        _view.SelectionConfirmed -= OnSelectionConfirmed;
        _view.CancelRequested -= OnCancelRequested;
        _view.ActionRequested -= OnActionRequested;
        SourceInitialized -= OnSourceInitialized;
        ContentRendered -= OnContentRendered;
        Deactivated -= OnDeactivated;
        Activated -= OnActivated;
        DpiChanged -= OnDpiChanged;
        base.OnClosed(e);
    }
}

internal sealed class CaptureSelectionCompletedEventArgs : EventArgs
{
    internal PracticeCaptureTarget? PracticeTarget { get; set; }
    internal CaptureSelectionCompletedEventArgs(
        FrozenFrame frame,
        RectD bitmapRegion,
        System.Windows.Media.Imaging.BitmapSource selectedBitmap,
        string sourceTitle = "",
        bool recordForRepeat = true,
        string sourcePageUrl = "")
    {
        Frame = frame;
        BitmapRegion = bitmapRegion;
        SelectedBitmap = selectedBitmap;
        SourceTitle = HangulText.Compose(sourceTitle ?? string.Empty);
        RecordForRepeat = recordForRepeat;
        SourcePageUrl = MyCapture.Core.Capture.SourcePageUrl.Normalize(sourcePageUrl);
    }

    internal FrozenFrame Frame { get; private set; }

    /// <summary>
    /// Notes the display the region is on. A picture of the whole desktop spans every display, so it cannot
    /// tell the scale of the region itself.
    /// </summary>
    internal void TakenOn(MonitorInfo? display)
    {
        if (display is not null && Frame.SourceScale is null) Frame = Frame with { SourceScale = display.ScaleFactor };
    }

    internal RectD BitmapRegion { get; }

    /// <summary>True only for an explicitly completed manual-region drag.</summary>
    internal bool RecordForRepeat { get; }

    internal System.Windows.Media.Imaging.BitmapSource SelectedBitmap { get; }

    internal string SourceTitle { get; }

    internal string SourcePageUrl { get; }

    /// <summary>Application and folder of the window the title came from; empty when unknown.</summary>
    internal CaptureSourceDetails SourceDetails
    {
        get => _sourceDetails;
        init => _sourceDetails = value is null
            ? CaptureSourceDetails.Empty
            : CaptureSourceDetails.Create(value.AppName, value.AppPath, value.DocumentPath, value.AppUserModelId,
                value.DocumentOrigin, value.DocumentPlace);
    }

    private readonly CaptureSourceDetails _sourceDetails = CaptureSourceDetails.Empty;

    /// <summary>
    /// Page and application of the selected window while they were still being read when the
    /// selection completed; null when <see cref="SourcePageUrl"/> and <see cref="SourceDetails"/> are
    /// already final. It resolves within the readers' deadlines and never faults. The selection is
    /// saved without waiting for it, and the details are added to the saved capture when it resolves.
    /// </summary>
    internal Task<CaptureSelectionSource>? PendingSource { get; init; }

    /// <summary>
    /// Called once the capture is in the library, while its copy may still run: the session that took it
    /// goes on from there (its editor opens, the next capture starts) and the copy reports afterwards.
    /// </summary>
    internal Action? Saved { get; set; }

    /// <summary>
    /// The selection was made in text capture mode: recognise and copy its text instead of
    /// persisting the image and opening the editor.
    /// </summary>
    internal bool TextCapture { get; init; }
    internal bool PinRequested { get; init; }

    /// <summary>The freeform outline the selection was cut with; null for a rectangle.</summary>
    internal MyCapture.Core.Capture.FreeformMask? Freeform { get; init; }

    /// <summary>
    /// Seconds armed in the selector: the region is captured again from the screen when they have
    /// passed, and that capture is what is kept. Zero captures the frozen frame at once.
    /// </summary>
    internal int DelaySeconds { get; init; }

    /// <summary>The window or monitor a click chose; null for a region that was drawn or placed.</summary>
    internal CaptureClickTarget? Clicked { get; init; }

    /// <summary>
    /// The same selection over <paramref name="frame"/>, a later picture of the same desktop, and the
    /// <paramref name="source"/> that picture shows.
    /// </summary>
    internal CaptureSelectionCompletedEventArgs Retaken(FrozenFrame frame, System.Windows.Media.Imaging.BitmapSource selectedBitmap,
        CaptureRegionSource source)
    {
        // Read before the current source: details that arrive from here on are added to the saved capture.
        Task<CaptureSelectionSource>? pending = source.Pending;
        CaptureSelectionSource now = source.Current;
        return new(frame, BitmapRegion, selectedBitmap, now.Title, RecordForRepeat, now.PageUrl)
        {
            SourceDetails = now.Details, PendingSource = pending, TextCapture = TextCapture,
            PinRequested = PinRequested, Freeform = Freeform, PracticeTarget = PracticeTarget,
        };
    }
}

/// <summary>What a click in the selector captured: one window, or a whole monitor (<c>Window</c> is null).</summary>
/// <param name="Middle">
/// The window the middle of the region named at the click: usually the clicked one, else one lying over it.
/// </param>
internal sealed record CaptureClickTarget(WindowCandidate? Window, IntPtr Middle)
{
    /// <param name="region">In virtual-desktop pixels.</param>
    internal static CaptureClickTarget? From(IReadOnlyList<WindowCandidate> windows, RectD region, WindowCandidate? window,
        bool wholeMonitor)
    {
        // A click on the desktop captures its monitor, like the full-screen button.
        if (wholeMonitor || window is not null && WindowCandidateService.IsDesktopShell(window, windows))
            return new CaptureClickTarget(null, IntPtr.Zero);
        return window is null ? null : new CaptureClickTarget(window,
            WindowCandidateService.ResolveSourceWindow(windows, region)?.Handle ?? IntPtr.Zero);
    }

    internal bool WholeMonitor => Window is null;

    /// <summary>
    /// The clicked window while a later picture of the region still shows it: it has not moved, and over its
    /// middle lies only a window of its own application or the one that already was there.
    /// </summary>
    internal WindowCandidate? StillShown(IReadOnlyList<WindowCandidate> windows, RectD region)
    {
        if (Window is null || windows.FirstOrDefault(candidate => candidate.Handle == Window.Handle) is not { } now
            || now.ProcessId != Window.ProcessId || now.ScreenBounds != Window.ScreenBounds) return null;
        return WindowCandidateService.ResolveSourceWindow(windows, region) is not { } middle || middle.Handle == now.Handle
            || middle.Handle == Middle || middle.ProcessId == now.ProcessId ? now : null;
    }
}

/// <summary>The window a selection captured: its title, page and application, each possibly empty.</summary>
internal sealed record CaptureSelectionSource(string Title, string PageUrl, CaptureSourceDetails Details)
{
    internal static CaptureSelectionSource Empty { get; } = new(string.Empty, string.Empty, CaptureSourceDetails.Empty);

    /// <summary>True when there is neither a page nor an application/folder to record.</summary>
    internal bool HasNoDetails => PageUrl.Length == 0 && Details.IsEmpty;

    internal static CaptureSelectionSource FromRecord(CaptureRecord record) =>
        new(record.SourceWindowTitle, record.SourcePageUrl, record.SourceDetails);

    /// <summary>
    /// The source of one picture made of several. It keeps a page and application only when every image
    /// has the same ones, and a title only when they also share it; otherwise it names nothing.
    /// </summary>
    internal static CaptureSelectionSource Shared(IEnumerable<CaptureSelectionSource> sources)
    {
        CaptureSelectionSource? shared = null;
        foreach (CaptureSelectionSource source in sources)
        {
            if (shared is null) shared = source;
            // How the document was found is a diagnosis, not part of where the image came from.
            else if (source.PageUrl != shared.PageUrl
                || (source.Details with { DocumentOrigin = shared.Details.DocumentOrigin }) != shared.Details) return Empty;
            else if (source.Title != shared.Title) shared = shared with { Title = string.Empty };
        }
        return shared ?? Empty;
    }
}

/// <summary>
/// The source of one region of a picture: what the window list says now, and the same source with its
/// page and application details while those are still being read. <paramref name="Late"/> never faults.
/// </summary>
internal sealed record CaptureRegionSource(CaptureSelectionSource Now, Task<CaptureSelectionSource>? Late)
{
    /// <summary>The scale of the display the region is on; null when unknown.</summary>
    internal double? DpiScale { get; init; }

    internal static CaptureRegionSource Empty { get; } = new(CaptureSelectionSource.Empty, null);

    /// <param name="region">In virtual-desktop pixels.</param>
    /// <param name="window">The window that is the source whatever covers the middle of the region.</param>
    internal static CaptureRegionSource Resolve(IReadOnlyList<WindowCandidate> windows,
        Task<IReadOnlyList<WindowCandidate>>? pending, RectD region, WindowCandidate? window = null, bool wholeMonitor = false)
    {
        if (pending is { IsCompletedSuccessfully: true } confirmed) windows = confirmed.Result;
        return new CaptureRegionSource(CaptureOverlayWindow.ResolveSelectionSource(windows, region, window, wholeMonitor),
            pending is { IsCompleted: false }
                ? CaptureOverlayWindow.ResolveWhenConfirmedAsync(pending, region, window, wholeMonitor) : null);
    }

    /// <summary>What is known at this moment: the late details as soon as they are read.</summary>
    internal CaptureSelectionSource Current => Late is { IsCompletedSuccessfully: true, Result: { HasNoDetails: false } read } ? read : Now;

    /// <summary>The details still to come; null once <see cref="Current"/> is final.</summary>
    internal Task<CaptureSelectionSource>? Pending => Late is { IsCompleted: false } ? Late : null;

    /// <summary>The source one picture made of all these regions keeps, once their details have been read.</summary>
    internal static async Task<CaptureSelectionSource> SharedAsync(IReadOnlyCollection<CaptureRegionSource> regions)
    {
        await Task.WhenAll(regions.Select(region => region.Late ?? Task.CompletedTask)).ConfigureAwait(false);
        return CaptureSelectionSource.Shared(regions.Select(region => region.Current));
    }
}
