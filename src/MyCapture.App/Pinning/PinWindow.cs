using System.Windows;
using System.Diagnostics;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using MyCapture.App.Themes;
using MyCapture.App.Editing;
using MyCapture.App.Ocr;
using MyCapture.App.Sources;
using MyCapture.Core.Capture;
using MyCapture.Core.Pin;
using MyCapture.Core.Platform;
using MyCapture.Core.Primitives;
using MyCapture.Core.Settings;
using MyCapture.Ocr;
using MyCapture.Platform.Display;

namespace MyCapture.App.Pinning;

/// <summary>
/// A borderless, top-most, independent window that pins one frozen image to the screen,
/// the way Snipaste's pinned screenshots behave.
/// </summary>
/// <remarks>
/// <para>
/// The window is a thin shell over <see cref="PinViewState"/> and <see cref="PinGeometry"/>:
/// pointer and keyboard input are turned into calls on the pure state, and the results
/// (size, position, opacity, click-through) are mirrored onto the live window. All the
/// clampable arithmetic lives in the core layer and is unit-tested there; this class only
/// owns the WPF plumbing that cannot run without a message pump.
/// </para>
/// <para>
/// Local layout and zoom use WPF DIP; dragging uses one physical virtual-desktop plane
/// so a different monitor DPI cannot shorten the available movement range. The image is drawn with
/// <see cref="BitmapScalingMode.HighQuality"/> so scaled pins stay crisp.
/// </para>
/// </remarks>
internal sealed partial class PinWindow : Window, IPinAnchor
{
    internal const double GrabMarginDip = 24.0;
    internal const double OpacityStep = 0.1;
    private const double ArrowNudgeDip = 1.0;
    private const double ArrowNudgeShiftDip = 10.0;

    /// <summary>Outer corner radius matching the host's top-level window frame.</summary>
    internal static readonly double FrameCornerRadiusDip =
        WindowsFeatureSupport.WindowCornerRadiusDip(Environment.OSVersion.Version.Build);

    private const double FrameThicknessDip = 1.0;

    /// <summary>
    /// The image clip edge sits half a DIP inside the outline's outer edge, under the stroke at
    /// every display scale, so neither the desktop nor an anti-aliased image edge shows between
    /// the outline and the image.
    /// </summary>
    private const double FrameClipInsetDip = 0.5;

    private PinContent _content;
    private readonly PinContentKind _contentKind;
    private readonly string? _originalText;
    private readonly PinViewState _state;
    private readonly Func<PinSettings> _settings;
    private readonly IPinDragInput _dragInput;
    private readonly Image _imageElement;
    private readonly RectangleGeometry _imageClip;
    private readonly Grid _chrome;
    private readonly SolidColorBrush _chromeBrush;
    private bool _chromeHover;
    private bool _chromeActive;
    private readonly ScaleTransform _pinScale;
    private readonly Border _feedback;
    private readonly TextBlock _feedbackText;
    private readonly Button _feedbackDismiss;
    private readonly FeedbackCountdown _feedbackCountdown;
    private readonly FeedbackCountdown _progressReveal;
    private string? _pendingProgress;
    private static int _selectionHintShown;
    private FeedbackKind _feedbackKind;
    private (string Text, FeedbackKind Kind)? _heldFeedback;
    private int _feedbackGeneration;
    private bool _feedbackHiding;
    private readonly DispatcherTimer _zoomSettleTimer;
    private readonly DispatcherTimer _hoverHideTimer;
    private DispatcherTimer? _hoverShowTimer;
    private bool _hoverAfterZoom;
    private PinHoverBar? _hoverBar;
    private PinClickThroughHandle? _clickThroughHandle;
    private bool _clickThroughIntroductionPending;
    private double _labeledHoverBarWidth;

    private bool _liveZooming;
    private int _wheelRemainder;
    private PinPressControl _pressControl;
    private bool _dragging;
    // The pointer has left the press by the Windows drag distance (PinPointerRules.IsDrag).
    private bool _dragMoved;
    private PinResizeEdge _resizeEdge;
    private RectD _resizeStartBounds;
    private PinDragOrigin _dragOrigin;
    private DpiScale _resizeStartDpi;
    private (int X, int Y) _resizeStartCursor;
    private Point _dragAnchor;
    private RectD? _dragDesktop;
    private double _dragGrabMarginPx;
    private int _lastDragCursorX = int.MinValue;
    private int _lastDragCursorY = int.MinValue;
    private ModifierKeys _lastDragModifiers;
    private PinDragPacer? _dragPacer;
    /// <summary>The desktop a drag keeps the pin grabbable inside; tests drag on an off-screen stand-in.</summary>
    internal Func<RectD>? DragDesktopForTest { get; set; }
    private IReadOnlyList<PinSnap.Target> _snapTargets = [];
    private bool _snapping;
    private IReadOnlyList<PinDisplayArea> _snapDisplays = [];
    private PinSnap.Drag _snap;
    internal Func<IReadOnlyList<PinSnap.Target>> ReadSnapTargets { get; set; } = static () => [];
    internal Func<IReadOnlyList<PinDisplayArea>> ReadSnapDisplays { get; set; } = static () =>
        MonitorEnumerator.GetAll().Select(m => new PinDisplayArea(m.DeviceName, m.Bounds, m.WorkArea, m.ScaleFactor)).ToArray();
    private IntPtr _handle;
    // Closed as far as anyone can tell: set when a close starts, even while its exit still plays.
    private bool _isClosed;
    private bool _closeStarted;
    private bool _windowClosed;
    // The exit has ended and its close waits for the dispatcher.
    private bool _exitClosePending;
    private bool _saveInProgress;
    private MenuItem? _restoreClosedItem;
    private MenuItem? _showOnlyItem;
    private MenuItem? _clickThroughItem;
    private MenuItem? _selectTextItem;
    private PinTextSelectionView? _textSelection;
    // What the text copy under way took, for its confirmation (RequestTextCopy).
    private string? _copiedNotice;
    private RectD? _restorePhysicalBounds;
    private Stopwatch? _landingClock;
    private PinLandingDecoration? _landingDecoration;
    private DispatcherTimer? _landingResetTimer;
    private RectD _landingBounds;
    private double _landingAccentAmount;
    private bool _findCueRunning;
    private bool _landingRenderingAttached;

    internal PinWindow(
        PinContent content,
        PinViewState state,
        double initialLeft,
        double initialTop,
        Func<PinSettings>? settings = null,
        IPinDragInput? dragInput = null,
        Func<BitmapSource, CancellationToken, Task<OcrResult>>? recognizeSelection = null,
        PinRefreshTarget? refreshTarget = null,
        double? monitorScale = null,
        bool deferMenu = false)
    {
        ArgumentNullException.ThrowIfNull(content);
        _content = content;
        _mermaidMonitorScale = monitorScale ?? (content.HasOverlay ? content.Image.DpiX : content.Picture.DpiX) / 96;
        _contentKind = content.Kind;
        _originalText = content.OriginalText;
        RefreshTarget = refreshTarget;
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _settings = settings ?? (static () => new PinSettings());
        _dragInput = dragInput ?? NativePinDragInput.Instance;
        RecognizeSelection = recognizeSelection;

        Title = UiText.Get("Text_03151E566E1D");
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ShowInTaskbar = false;
        Topmost = true;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        Focusable = true;
        FluidMotion.SetWindowEntrance(this, false);

        Left = initialLeft;
        Top = initialTop;
        Width = _state.WidthDip;
        Height = _state.HeightDip;
        Opacity = _state.Opacity;

        _imageElement = new Image
        {
            Source = _content.Display,
            Stretch = Stretch.Fill,
            IsHitTestVisible = false,
        };
        RenderOptions.SetBitmapScalingMode(_imageElement, BitmapScalingMode.HighQuality);
        UpdateImageRasterLayout();

        // The bottom message wraps inside narrow pins (a zoom readout stays on one line: ShowZoomReadout). It takes
        // the pointer only to pause its countdown and to offer a close button for a failure; dragging through it
        // still moves the pin.
        _feedbackText = MyCapture.App.Themes.ControlLabelTypography.Apply(new TextBlock
        {
            FontSize = TypeScale.Caption,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        });
        _feedbackText.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");
        var dismissGlyph = new SymbolIcon
        {
            Size = 16,
            Data = Application.Current?.TryFindResource("Icon.Close") as Geometry ?? Geometry.Parse("M5,5 L15,15 M15,5 L5,15"),
        };
        dismissGlyph.SetResourceReference(SymbolIcon.StrokeProperty, "Text.Primary");
        _feedbackDismiss = new Button
        {
            Content = dismissGlyph,
            Width = 22,
            Height = 22,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            Margin = new Thickness(8, -2, -4, -2),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            ToolTip = UiText.Get("Feedback.Dismiss"),
        };
        _feedbackDismiss.SetResourceReference(StyleProperty, "Button.Ghost");
        AutomationProperties.SetName(_feedbackDismiss, UiText.Get("Feedback.Dismiss"));
        _feedbackDismiss.Click += (_, _) => DismissFeedback();
        DockPanel.SetDock(_feedbackDismiss, Dock.Right);
        // A translation's message carries its progress bar under the text.
        DockPanel.SetDock(_translationStrip, Dock.Bottom);
        _feedback = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = FeedbackMargin,
            // The hover bar's one-DIP Border.Subtle outline keeps the message apart from a light
            // picture; the padding gives that DIP back, so the size and text position stay put
            // up to the border's device-pixel rounding (at 150% it takes two pixels, as the bar's does).
            Padding = FeedbackPadding,
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeBrushes.Follow("Border.Subtle", Color.FromRgb(0x2B, 0x3A, 0x50)),
            CornerRadius = FoundationMetrics.FloatingCornerRadius,
            Background = ThemeBrushes.Follow("Surface.Floating", Color.FromArgb(0xE8, 0x15, 0x1E, 0x2B)),
            Child = new DockPanel { Children = { _feedbackDismiss, _translationStrip, _feedbackText } },
            Visibility = Visibility.Collapsed,
        };
        // The message is the pin's own interface text, so it takes the UI font and text settings
        // of the hover bar above it. The pin window itself keeps the system font for its content.
        _feedback.SetResourceReference(Border.CornerRadiusProperty, "Radius.Floating");
        _feedback.SetResourceReference(Control.FontFamilyProperty, "Font.Ui");
        ThemeFonts.ApplyText(_feedback);

        // Image-first chrome: one continuous one-DIP outline matching the host's window corners
        // rests in a quiet accent tone and turns opaque on hover or while the pin is active
        // (PinFrameColor). The image fills the whole pin and is clipped to the rounded
        // rectangle the outline follows, and the outline is drawn
        // over the image's outermost edge. A Border's CornerRadius does not clip its child and
        // a child draws over its parent's stroke, so an image inset inside a Border covered the
        // corner arcs and left resampled edge rows beside the straight outline segments.
        _chromeBrush = new SolidColorBrush(PinFrameColor.Resolve(null, null, contrast: false, emphasized: false));
        // The token references follow every theme, accent and contrast change while the pin is open.
        SetResourceReference(FrameAccentProperty, PinFrameColor.AccentKey);
        SetResourceReference(FrameNeutralProperty, PinFrameColor.NeutralKey);
        _pinScale = new ScaleTransform(1, 1);
        _imageClip = new RectangleGeometry(
            ImageClipBounds(new Size(_state.WidthDip, _state.HeightDip)),
            Math.Max(0, FrameCornerRadiusDip - FrameClipInsetDip),
            Math.Max(0, FrameCornerRadiusDip - FrameClipInsetDip));
        _imageElement.Clip = _imageClip;
        _imageElement.SizeChanged += (_, args) =>
        {
            UpdateImageClip(args.NewSize);
            ShowDisplayAt(args.NewSize, VisualTreeHelper.GetDpi(this));
        };
        var outline = new Border
        {
            BorderThickness = new Thickness(FrameThicknessDip),
            BorderBrush = _chromeBrush,
            CornerRadius = new CornerRadius(FrameCornerRadiusDip),
            IsHitTestVisible = false,
        };
        _chrome = new Grid
        {
            ClipToBounds = true,
            Children = { _imageElement, outline, _feedback },
            RenderTransform = _pinScale,
            RenderTransformOrigin = new Point(0.5, 0.5),
        };

        Content = _chrome;

        // The hover bar shows copy, text copy, save and close; the tooltip only names the gestures.
        ToolTip = UiText.Get("Onboard_PinTip");
        AutomationProperties.SetName(this, UiText.Get("Text_85E926C7F694"));
        AutomationProperties.SetHelpText(
            this,
            _originalText is null
                ? UiText.Format("Text_E22E2C953A8B", ClickThroughRecoveryHint())
                : UiText.Get("Text_55694B0252DB"));

        if (!deferMenu) BuildContextMenu();

        // Hides the bottom message after its kind's display time (FeedbackTiming); pointing at
        // it or focusing its close button pauses the countdown.
        _feedbackCountdown = new FeedbackCountdown(
            Dispatcher,
            () => _feedback.IsMouseOver || _feedback.IsKeyboardFocusWithin,
            OnFeedbackExpired);
        _progressReveal = new FeedbackCountdown(Dispatcher, static () => false, RevealProgress);
        IsVisibleChanged += (_, args) =>
        {
            if (args.NewValue is false) { CancelPendingProgress(); StopPeek(); }
            UpdateClickThroughHandle();
            AnchorShownChanged?.Invoke(args.NewValue is true);
        };

        _zoomSettleTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(160),
        };
        _zoomSettleTimer.Tick += OnZoomSettleTick;

        // The hover bar leaves shortly after the pointer leaves both the pin and the bar, so the
        // pointer can travel from the image onto the bar.
        _hoverHideTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
        {
            Interval = HoverBarHideDelay,
        };
        _hoverHideTimer.Tick += OnHoverHideTick;

        SourceInitialized += OnSourceInitialized;
        Loaded += OnPinLoaded;
        MouseEnter += (_, _) =>
        {
            WatchCollapsedPin();
            SetChromeHover(true);
            ScheduleHoverBarShow();
        };
        MouseLeave += (_, _) =>
        {
            StopPeek();
            if (!_dragging) Cursor = null;
            SetChromeHover(false);
            ScheduleHoverBarHide();
        };
        // The active pin takes the keys (Esc closes it), so its outline stays emphasized.
        Activated += (_, _) =>
        {
            SetChromeActive(true);
            if (!_isClosed) ViewStateChanged?.Invoke();
        };
        Deactivated += (_, _) => SetChromeActive(false);
        LocationChanged += (_, _) => { PlaceHoverBar(); _clickThroughHandle?.Place(); AnchorBoundsChanged?.Invoke(); };
        SizeChanged += (_, _) =>
        {
            UpdateImageRasterLayout();
            PlaceHoverBar();
            _clickThroughHandle?.Place();
            AnchorBoundsChanged?.Invoke();
        };
        PendingProvenanceUpdateForTest = content.PendingProvenance is { } pending
            ? ApplyPendingProvenanceAsync(new WeakReference<PinWindow>(this), pending)
            : Task.CompletedTask;
        RefreshCollapseMenu();
        if (_state.IsCollapsed) ShowThumbnail(VisualTreeHelper.GetDpi(this));
        Closed += (_, _) => { _thumbnail = null; _thumbnailContent = null; AnchorClosed?.Invoke(); };
        MyCapture.App.Diagnostics.ResidentProbeWindowHook.PinConstructed?.Invoke(this);
    }

    internal Task PendingProvenanceUpdateForTest { get; }

    private static async Task ApplyPendingProvenanceAsync(WeakReference<PinWindow> target, Task<CaptureProvenance> pending)
    {
        CaptureProvenance source;
        try
        {
            source = await pending.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException and not AccessViolationException)
        {
            return;
        }
        if (!source.HasSource || !target.TryGetTarget(out PinWindow? pin)
            || pin.Dispatcher.HasShutdownStarted || pin.Dispatcher.HasShutdownFinished) return;

        try
        {
            await pin.Dispatcher.InvokeAsync(() =>
            {
                if (pin._isClosed) return;
                if (!ReferenceEquals(pin._content.PendingProvenance, pending))
                {
                    // The pin was captured again while its source was being read: the source belongs to the
                    // picture it showed then, which Undo can still bring back.
                    if (pin.PreviousCapture is { } previous && ReferenceEquals(previous.PendingProvenance, pending))
                        pin.PreviousCapture = previous.WithProvenance(source);
                    return;
                }
                bool changed = pin.Provenance != source;
                pin._content = pin._content.WithProvenance(source);
                if (!changed) return;
                if (pin._hoverBar is { } bar)
                {
                    bar.SetProvenance(source);
                    pin.RefreshSourceMenu(bar);
                    pin._labeledHoverBarWidth = bar.MeasureLabeledWidth();
                    pin.PlaceHoverBar();
                }
                pin.ContentChanged?.Invoke();
            });
        }
        catch (OperationCanceledException)
        {
            // The pin's dispatcher shut down before the source lookup could be applied.
        }
    }

    /// <summary>
    /// How long the hover bar stays after the pointer leaves the pin and the bar. The bar sits
    /// <see cref="PinHoverBar.EdgeGap"/> outside the pin, so the pointer crosses that gap well within it.
    /// </summary>
    internal static readonly TimeSpan HoverBarHideDelay = TimeSpan.FromMilliseconds(300);
    internal static readonly TimeSpan HoverBarShowDelay = TimeSpan.FromMilliseconds(120);

    /// <summary>The work area the hover bar is kept on; tests keep it off the desktop.</summary>
    internal Func<IntPtr, RectD> ReadWorkArea { get; set; } = handle => MonitorEnumerator.GetFromWindow(handle).WorkArea;

    /// <summary>The hover bar, once the pointer has been over the pin.</summary>
    internal PinHoverBar? HoverBarForTest => _hoverBar;

    internal PinHoverBar CreateHoverBarForTest() => _hoverBar ??= CreateHoverBar(attachOwner: false);

    internal bool IsHoverBarShown => _hoverBar?.IsVisible == true;
    internal bool IsHoverBarShowPendingForTest => _hoverShowTimer?.IsEnabled == true || _hoverAfterZoom;

    /// <summary>Test hook: the hide timer's tick, without waiting for it.</summary>
    internal void ForceHoverBarHideForTest() => OnHoverHideTick(this, EventArgs.Empty);

    /// <summary>Test hook: the hover bar leaves when <see cref="HoverBarHideDelay"/> runs out.</summary>
    internal bool IsHoverBarHidePendingForTest => _hoverHideTimer.IsEnabled;

    /// <summary>Test hook: the delay the hide timer counts.</summary>
    internal TimeSpan HoverBarHideIntervalForTest => _hoverHideTimer.Interval;

    /// <summary>
    /// Shows copy, text copy, save and close just above the pin's top-right corner (see <see cref="PinHoverBar.Place"/>).
    /// Not while the pin is hidden, passes clicks through, is being dragged or is closing.
    /// </summary>
    internal void ShowHoverBar()
    {
        CancelHoverBarShow();
        if (!CanShowHoverBar) return;
        _hoverHideTimer.Stop();
        // A native pin borrows the one bar its thread's native pins share (PinWindow.NativeSurfaces).
        PinHoverBar bar = _native is not null ? AdoptNativeHoverBar() : _hoverBar ??= CreateHoverBar();
        bar.SetCopyAction(CopyActionName);
        if (!bar.IsVisible)
        {
            // Start next to the pin so the first frame never lands on another monitor.
            if (_native is { } native)
            {
                RectD bounds = native.Window.Bounds;
                double scale = native.Window.DpiScale;
                bar.Left = (bounds.Left / scale) + Math.Max(0, _state.WidthDip - 180);
                bar.Top = (bounds.Top / scale) + PinHoverBar.EdgeGap;
            }
            else
            {
                bar.Left = Left + Math.Max(0, Width - 180);
                bar.Top = Top + PinHoverBar.EdgeGap;
            }
            bar.Show();
            bar.Reveal();
        }

        PlaceHoverBar();
    }

    internal void HideHoverBar()
    {
        CancelHoverBarShow();
        _hoverHideTimer.Stop();
        if (_hoverBar is { IsVisible: true } bar) bar.Hide();
    }

    private bool CanShowHoverBar => !_readingBehindPin && !_isClosed && !_state.IsCollapsed && !_state.IsHidden &&
        !_state.IsClickThrough && !_dragging && !IsTextSelectionMode && IsShown &&
        _native?.Window.IsDragging != true && _native?.Window.IsExiting != true;

    // Pointer entry alone pays the dwell. Crossing back from the bar and explicit
    // keyboard commands stay immediate. No timer runs while dragging or zooming.
    private void ScheduleHoverBarShow()
    {
        _hoverHideTimer.Stop();
        if (!CanShowHoverBar || IsHoverBarShown || ContextMenu?.IsOpen == true) return;
        if (IsZoomMoving)
        {
            _hoverAfterZoom = true;
            return;
        }
        if (_hoverShowTimer is null)
        {
            _hoverShowTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
                { Interval = HoverBarShowDelay };
            _hoverShowTimer.Tick += OnHoverShowTick;
        }
        _hoverShowTimer.Start();
    }

    private void OnHoverShowTick(object? sender, EventArgs args)
    {
        _hoverShowTimer?.Stop();
        if (IsZoomMoving) _hoverAfterZoom = true;
        else if (ContextMenu?.IsOpen != true) ShowHoverBar();
    }

    private void ResumeHoverAfterZoom()
    {
        if (!_hoverAfterZoom || IsZoomMoving) return;
        _hoverAfterZoom = false;
        ScheduleHoverBarShow();
    }

    private void CancelHoverBarShow()
    {
        _hoverShowTimer?.Stop();
        _hoverAfterZoom = false;
    }

    private PinHoverBar CreateHoverBar(bool attachOwner = true)
    {
        var bar = new PinHoverBar(Provenance);
        if (attachOwner) bar.Owner = this;
        WireHoverBar(bar, () => this);
        RefreshTranslationButton(bar);
        RefreshSourceMenu(bar);
        // Measured before the bar is ever shown; measuring the hidden window itself gave zero,
        // so even the narrowest pin kept the names.
        _labeledHoverBarWidth = bar.MeasureLabeledWidth();
        return bar;
    }

    // Every command of the bar acts on the pin it serves now: its own pin, or the native pin that borrows it.
    private static void WireHoverBar(PinHoverBar bar, Func<PinWindow?> target)
    {
        bar.ReadOpacity = () => target()?._state.Opacity ?? 1;
        bar.CopyRequested += () => target()?.CopyImageToClipboard();
        bar.CopyNameProvider = () => target()?.CopyActionName;
        bar.TextCopyRequested += () => target()?.CopyPinText();
        bar.TranslationRequested += () => target()?.InvokeTranslationAction();
        bar.SaveRequested += () => target()?.RequestSave(PinSaveMode.QuickSave);
        bar.SourceRequested += () => { if (target() is { } pin) pin.LastSourceOperationForTest = pin.OpenSourceAsync(); };
        bar.OpacityMenuOpened += () => target()?.NotifyPractice(PracticeEventKind.OpacityMenuOpened);
        bar.OpacityMenuClosed += () => target()?.NotifyPractice(PracticeEventKind.OpacityMenuClosed);
        bar.OpacityRequested += opacity =>
        {
            if (target() is not { } pin) return;
            double value = pin.AdjustOpacity(opacity - pin._state.Opacity);
            pin.ShowFeedback(UiText.Format("Text_C740003A2150", value * 100));
        };
        bar.CloseRequested += () => target()?.CloseWithExit();
        bar.MouseEnter += (_, _) => target()?._hoverHideTimer.Stop();
        bar.MouseLeave += (_, _) => target()?.ScheduleHoverBarHide();
        bar.SizeChanged += (_, _) => target()?.PlaceHoverBar();
    }

    private void RefreshSourceMenu(PinHoverBar bar)
    {
        if (bar.SourceButton.ContextMenu is { } previous) previous.IsOpen = false;
        bar.SourceButton.ContextMenu = null;
        if (!Provenance.HasSource) return;
        ContextMenu menu = SourceChip.CreateMenu(Provenance,
            status => ShowFeedback(status, SourceStatusKind(status)),
            menu: MyCapture.App.Capture.CaptureWindowExclusion.CreateContextMenu());
        menu.Opened += (_, _) => MyCapture.App.Capture.CaptureWindowExclusion.ExcludeMenuPopup(menu);
        bar.SourceButton.ContextMenu = menu;
    }

    /// <summary>
    /// A copied address or path is a success over the pin's content, as short as the pin's other
    /// confirmations; a source that could not be opened or found keeps a result's time to read.
    /// </summary>
    internal static FeedbackKind SourceStatusKind(string status) =>
        status == UiText.Get("Library.SourcePage.Copied") || status == UiText.Get("Library.Source.PathCopied")
            ? FeedbackKind.Confirmation
            : FeedbackKind.Result;

    private void ScheduleHoverBarHide()
    {
        CancelHoverBarShow();
        if (_hoverBar is not { IsVisible: true }) return;
        _hoverHideTimer.Stop();
        _hoverHideTimer.Start();
    }

    private void OnHoverHideTick(object? sender, EventArgs e)
    {
        _hoverHideTimer.Stop();
        if (IsPointerOverPin || _hoverBar?.IsMouseOver == true || _hoverBar?.IsMenuOpen == true) return;
        HideHoverBar();
    }

    private void PlaceHoverBar()
    {
        IntPtr anchor = AnchorHandle;
        if (_hoverBar is not { IsVisible: true } bar || anchor == IntPtr.Zero || _isClosed) return;
        IntPtr barHandle = new WindowInteropHelper(bar).Handle;
        if (barHandle == IntPtr.Zero) return;
        // A narrow pin keeps the icons and drops the names, which stay in the tooltips.
        if (_labeledHoverBarWidth <= 0 && !bar.Compact)
        {
            // Resources were not there before the first show; the shown, labelled bar is the measure.
            bar.UpdateLayout();
            _labeledHoverBarWidth = bar.ActualWidth;
        }
        // Every name or none: Compact hides them all together.
        if (!IsZoomMoving)
            bar.Compact = bar.NeedsCompact(_native is null ? Width : _state.WidthDip, _labeledHoverBarWidth);
        bar.UpdateLayout();
        double scale = AnchorScale;
        // The shared bar of native pins lays itself out at its own monitor's scale, which differs from the
        // pin's while one of them has just crossed; its pixels follow its own scale, the gap the pin's.
        double barScale = _native is null ? scale : VisualTreeHelper.GetDpi(bar).DpiScaleX;
        RectD target = PinHoverBar.Place(AnchorBounds,
            bar.ActualWidth * barScale, bar.ActualHeight * barScale, ReadWorkArea(anchor), scale);
        try
        {
            PhysicalWindowPositioner.Move(barHandle, target);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // The bar is a convenience; the pin keeps working where Windows leaves it.
        }
    }

    /// <summary>Raised when the user asks (via this pin) to close every pin.</summary>
    internal event EventHandler? CloseAllRequested;

    internal event EventHandler? HideRequested;
    internal event EventHandler? ShowOnlyRequested;
    internal event Action? HiddenStateChanged;

    /// <summary>Raised when the user copies this pin's image, with the page it came from.</summary>
    internal event EventHandler<PinImageCopyRequest>? CopyRequested;

    /// <summary>Raised when a rendered text/table pin requests its retained source text.</summary>
    internal event EventHandler<string>? OriginalTextCopyRequested;

    /// <summary>Raised when the user asks to run OCR on this pin's image.</summary>
    internal event EventHandler<BitmapSource>? OcrRequested;

    /// <summary>Raised when the user asks to save the frozen source image.</summary>
    internal event EventHandler<PinSaveRequestedEventArgs>? SaveRequested;

    /// <summary>Raised when the user asks (via this pin) to reopen the last closed pin.</summary>
    internal event EventHandler? RestoreClosedRequested;

    /// <summary>Raised after movement or zoom settles, or opacity or stacking order changes.</summary>
    internal event Action? ViewStateChanged;

    /// <summary>Stable identity of this live pin, independent of its captured image.</summary>
    internal Guid PracticeId { get; } = Guid.NewGuid();
    internal Guid LogicalPracticeId { get; set; } = Guid.NewGuid();
    internal void NotifyPractice(PracticeEventKind kind, double value = 0, bool restorable = false) =>
        PracticeSignals.Publish(new(kind, Guid.Empty, LogicalPinId: LogicalPracticeId, WindowPinId: PracticeId, Value: value, Restorable: restorable));

    /// <summary>An effective zoom change caused by a user gesture or zoom command.</summary>
    internal event Action<Guid>? UserZoomChanged;
    internal bool IsPracticeResizeInProgress => _native is { } host ? host.Window.IsResizing
        : _dragging && _resizeEdge != PinResizeEdge.None;

    /// <summary>Raised when a source lookup enriches the retained content and its saved session.</summary>
    internal event Action? ContentChanged;

    /// <summary>
    /// Reports whether a closed pin can be reopened; drives the context-menu item state.
    /// Set by the manager that owns the closed-pin history.
    /// </summary>
    internal Func<bool>? CanRestoreClosedPin { get; set; }
    internal Func<bool>? CanShowOnlyPin { get; set; }

    /// <summary>
    /// The immutable content this pin shows. Closed pins are decoded losslessly on reopen;
    /// their source pixels and retained text have the same values as before closing.
    /// </summary>
    internal PinContent PinnedContent => TranslationSourceContent;
    internal Action<uint>? OnClipboardCopy => DisplayContent.OnClipboardCopy;

    internal ClipboardImageService.PngCache ClipboardCache { get; } = new();

    /// <summary>
    /// Where this pin was on the virtual desktop when it began closing, or
    /// <see langword="null"/> when it closed before it had a native window.
    /// </summary>
    internal PinClosedPlacement? ClosedPlacement { get; private set; }

    /// <summary>Reads the live placement without closing the window or recording history.</summary>
    internal PinClosedPlacement? GetCurrentPlacement() => PreferredPlacement ?? CaptureClosedPlacement();

    // An automatic fallback after undocking is temporary until a deliberate move or zoom.
    internal PinClosedPlacement? PreferredPlacement { get; set; }

    /// <summary>The pin's live presentation state.</summary>
    internal PinViewState State => _state;

    /// <summary>Whether this pin represents an image, plain text, or a table.</summary>
    internal PinContentKind ContentKind => _contentKind;

    /// <summary>The exact retained source string, exposed internally for verification.</summary>
    internal string? OriginalText => _originalText;

    internal bool IsTextSelectionMode => _textSelection is not null;

    internal PinTextSelectionView? TextSelectionForTest => _textSelection;

    internal IPinSelectionFocus SelectionFocus { get; set; } = NativePinSelectionFocus.Instance;

    /// <summary>The source page this pin came from, if the clipboard carried one.</summary>
    internal string SourcePageUrl => TranslationSourceContent.SourcePageUrl;

    internal CaptureProvenance Provenance => _content.Provenance;

    internal Func<CaptureProvenance, Task<string>> OpenSource { get; set; } =
        CaptureSourceActions.Default.OpenAsync;

    internal Task? LastSourceOperationForTest { get; private set; }

    internal async Task OpenSourceAsync()
    {
        if (!Provenance.HasSource || _isClosed) return;
        string status = await OpenSource(Provenance);
        if (!string.IsNullOrEmpty(status)) ShowFeedback(status, FeedbackKind.Result);
    }

    /// <summary>The native handle, valid after the window is shown: the native host's window while it presents the pin.</summary>
    internal IntPtr Handle => _native is { } host ? host.Window.Handle : _handle;

    /// <summary>Whether this pin has been closed and should be pruned by the manager.</summary>
    internal bool IsClosed => _isClosed;

    internal bool IsInteractionActive => !_isClosed
        && (_dragging || IsMouseCaptureWithin || IsTextSelectionMode || ContextMenu?.IsOpen == true
            || _native?.Window.IsDragging == true);

    /// <summary>Test hook: whether the bottom feedback overlay is currently visible.</summary>
    internal bool IsFeedbackVisible => _feedback.Visibility == Visibility.Visible;

    /// <summary>Test hook: whether the auto-hide feedback timer is currently running.</summary>
    internal bool IsFeedbackTimerRunning => _feedbackCountdown.IsRunning;

    /// <summary>Test hook: the bottom message, its kind and whether it offers a close button.</summary>
    internal (string Text, FeedbackKind Kind, bool Dismissible) FeedbackForTest =>
        (KoreanWordWrap.Strip(_feedbackText.Text), _feedbackKind, _feedbackDismiss.Visibility == Visibility.Visible);

    /// <summary>Test hook: the bottom message's surface.</summary>
    internal FrameworkElement FeedbackSurfaceForTest => _feedback;

    /// <summary>Test hook: spends display time as the countdown's clock would.</summary>
    internal void AdvanceFeedbackForTest(TimeSpan elapsed) => _feedbackCountdown.Advance(elapsed);

    internal void AdvanceProgressForTest(TimeSpan elapsed) => _progressReveal.Advance(elapsed);
    internal bool IsProgressPendingForTest => _pendingProgress is not null;
    internal TimeSpan? FeedbackRemainingForTest => _feedbackCountdown.Remaining;
    internal Action<UIElement, string, FeedbackKind, string> AnnounceFeedback { get; set; } = FeedbackTiming.Announce;
    internal static int SelectionHintShownForTest
    {
        get => Volatile.Read(ref _selectionHintShown);
        set => Interlocked.Exchange(ref _selectionHintShown, value);
    }

    /// <summary>
    /// Test hook: fires the feedback auto-hide logic immediately, without waiting for the
    /// real timer interval, so tests can prove the overlay hides without brittle sleeps.
    /// </summary>
    internal void ForceFeedbackTimeoutForTest()
    {
        _heldFeedback = null;
        _feedbackCountdown.Stop();
        HideFeedback(immediate: true);
    }

    /// <summary>Test hook: requests either quick save or Save As without keyboard input.</summary>
    internal void SimulateSaveRequestForTest(PinSaveMode mode) => RequestSave(mode);

    /// <summary>Completes the pin-local save progress state after the manager finishes I/O.</summary>
    internal void ReportSaveResult(PinSaveResult result)
    {
        _saveInProgress = false;
        switch (result.Status)
        {
            case PinSaveStatus.Saved:
                string fileName = string.IsNullOrWhiteSpace(result.Path)
                    ? "PNG"
                    : System.IO.Path.GetFileName(result.Path);
                // A success drawn over the pinned content covers its last line, so it stays as long as any
                // confirmation over content, file name included.
                ShowFeedback(UiText.Format("Text_E3F51EDC0F16", fileName), FeedbackKind.Confirmation);
                break;
            case PinSaveStatus.Cancelled:
                ShowFeedback(UiText.Get("Text_F122632462DF"), FeedbackKind.Confirmation);
                break;
            default:
                ShowFeedback(UiText.Get("Text_AE94EC51B2C2"), FeedbackKind.ActionRequired);
                break;
        }
    }

    /// <summary>Completes pin-local clipboard feedback after the asynchronous copy.</summary>
    /// <param name="copied">Whether the clipboard took it.</param>
    /// <param name="withText">Whether the copy carried text beside the picture; null reads the text the pin shows now.</param>
    internal void ReportCopyResult(bool copied, bool? withText = null)
    {
        bool textToo = withText ?? VisibleText is not null;
        ShowFeedback(
            copied ? UiText.Get(textToo ? "Pin_CopyTextImageDone" : "Text_9693E1EB3EDB")
                : UiText.Get(textToo ? "Pin_CopyTextImageFailed" : "Text_0642E2D15469"),
            copied ? FeedbackKind.Confirmation : FeedbackKind.ActionRequired);
    }

    /// <summary>Completes feedback for copying a rendered pin's retained source text.</summary>
    /// <remarks>
    /// For an image pin the text comes from OCR, and a failure there usually means no text was
    /// found, which retrying cannot fix; it is a warning rather than a message that stays.
    /// </remarks>
    internal void ReportOriginalTextCopyResult(bool copied)
    {
        string? notice = _copiedNotice;
        _copiedNotice = null;
        ShowFeedback(
            copied ? notice ?? UiText.Get("Text_5C9B3C62EC41") : UiText.Get("Text_BCC2F939B733"),
            copied ? FeedbackKind.Confirmation : _originalText is null ? FeedbackKind.Warning : FeedbackKind.ActionRequired);
    }

    /// <summary>
    /// Test hook: simulates a Ctrl+double-click. Image pins request OCR; rendered text/table
    /// pins copy their retained source string.
    /// </summary>
    internal void SimulateCtrlDoubleClickForTest() => CopyPinText();

    /// <summary>Applies click-through by toggling extended window styles via the facade.</summary>
    internal void ApplyClickThrough(bool enabled)
    {
        bool changed = _state.IsClickThrough != enabled;
        // A native pin changes its own style in place; its recovery handle anchors to the native window.
        ApplyNativeClickThrough(enabled);
        _state.SetClickThrough(enabled);
        if (_handle != IntPtr.Zero)
        {
            WindowStyleFacade.SetClickThrough(_handle, enabled);
        }

        if (enabled)
        {
            StopPeek();
            EndDrag();
            Cursor = null;
            HideHoverBar();
            HideNativeToolTip();
            if (changed) _clickThroughIntroductionPending = true;
        }
        else
        {
            _clickThroughIntroductionPending = false;
        }

        // Turning it on carries the key that turns it off again, which needs time to read.
        ShowFeedback(
            enabled ? UiText.Format("Onboard_PinClickThroughOn", ClickThroughRecoveryHint()) : UiText.Get("Onboard_PinClickThroughOff"),
            enabled ? FeedbackKind.Result : FeedbackKind.Confirmation);
        // The pin is click-transparent, so the way back is a separate excluded target.
        UpdateClickThroughHandle();
        // The open-pin session keeps click-through, so a change is a saved presentation change.
        if (changed && !_isClosed) ViewStateChanged?.Invoke();
    }

    internal event Action? ClickThroughHintShown;
    internal PinClickThroughHandle? ClickThroughHandleForTest => _clickThroughHandle;

    private void UpdateClickThroughHandle()
    {
        if (_isClosed || _state.IsHidden || !_state.IsClickThrough || !IsShown || AnchorHandle == IntPtr.Zero)
        {
            _clickThroughHandle?.Hide();
            return;
        }
        if (_clickThroughHandle is null)
        {
            _clickThroughHandle = new PinClickThroughHandle(this, ClickThroughGesture);
            _clickThroughHandle.DisableRequested += () => ApplyClickThrough(false);
        }
        if (!_clickThroughHandle.IsVisible && !_clickThroughHandle.TryReveal())
        {
            // Never show capture controls without exclusion, or leave a newly enabled pin unreachable.
            ApplyClickThrough(false);
            return;
        }
        _clickThroughHandle.Place();
        if (_clickThroughIntroductionPending)
        {
            _clickThroughIntroductionPending = false;
            PinSettings settings = _settings();
            if (settings.ClickThroughHintShownCount < 3 && _clickThroughHandle.ShowIntroduction())
            {
                settings.ClickThroughHintShownCount++;
                ClickThroughHintShown?.Invoke();
            }
        }
    }

    /// <summary>Toggles click-through and returns the new state.</summary>
    internal bool ToggleClickThrough()
    {
        ApplyClickThrough(!_state.IsClickThrough);
        return _state.IsClickThrough;
    }

    /// <summary>The pin's window bounds in physical pixels (the whole surface of a native pin); empty if not yet shown.</summary>
    internal (int Left, int Top, int Right, int Bottom) PhysicalBounds =>
        _native is { } host ? NativeBounds(host)
        : _handle != IntPtr.Zero ? WindowStyleFacade.GetWindowBounds(_handle) : (0, 0, 0, 0);

    /// <summary>Hides the pin while retaining its position and zoom.</summary>
    internal void HidePin()
    {
        if (_isClosed || _state.IsHidden) return;
        StopPeek();
        FinishHostSwitch();
        if (_native is { } host)
        {
            _state.IsHidden = true;
            UpdateClickThroughHandle();
            CancelPendingProgress();
            StopLandingEffect();
            HideHoverBar();
            HideNativeToolTip();
            host.Window.Hide();
            SyncFeedbackSurface();
            HiddenStateChanged?.Invoke();
            return;
        }
        _state.IsHidden = true;
        UpdateClickThroughHandle();
        CancelPendingProgress();
        StopLandingEffect();
        LeaveTextSelection(restoreFocus: false);
        HideHoverBar();
        if (!FluidMotion.AnimationsEnabled || !IsVisible)
        {
            Hide();
            HiddenStateChanged?.Invoke();
            return;
        }

        var fade = new DoubleAnimation(_chrome.Opacity, 0, FluidMotion.FastDuration)
        {
            EasingFunction = FluidMotion.StandardEasing,
            FillBehavior = FillBehavior.Stop,
        };
        fade.Completed += (_, _) =>
        {
            if (_state.IsHidden && !_isClosed)
            {
                Hide();
            }
        };
        _chrome.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        HiddenStateChanged?.Invoke();
    }

    /// <summary>Reveals a hidden pin at its retained position and zoom.</summary>
    internal void ShowPin()
    {
        if (_isClosed) return;
        FinishHostSwitch();
        bool wasHidden = _state.IsHidden;
        _state.IsHidden = false;
        if (_native is { } host)
        {
            host.Window.Reveal();
            UpdateClickThroughHandle();
            SyncFeedbackSurface();
            if (wasHidden) HiddenStateChanged?.Invoke();
            return;
        }
        _chrome.BeginAnimation(UIElement.OpacityProperty, null);
        Show();
        // Show() need not change IsVisible when it interrupts the hide animation.
        UpdateClickThroughHandle();
        Topmost = true;
        AnimatePinReveal();
        if (wasHidden) HiddenStateChanged?.Invoke();
    }

    /// <summary>
    /// Requests that the native window land on <paramref name="physicalBounds"/>' top-left
    /// once it exists. Used by restore, whose position is resolved in physical pixels so a
    /// pin returns to the exact spot on a mixed-DPI desktop.
    /// </summary>
    internal void PlaceAtPhysicalOnShow(RectD physicalBounds) => _restorePhysicalBounds = physicalBounds;

    /// <summary>
    /// Moves the shown window onto the requested restore position. The first attempt runs
    /// from <see cref="OnSourceInitialized"/> before the window is visible; calling it again
    /// after <c>Show</c> only verifies (the positioner skips an unchanged position) and
    /// corrects a shift caused by a DPI change on the way. The pin stays usable where WPF put
    /// it if Windows refuses the move.
    /// </summary>
    /// <returns><see langword="false"/> only when a requested move failed.</returns>
    internal bool ApplyRestorePlacement()
    {
        if (_restorePhysicalBounds is not { } bounds || _handle == IntPtr.Zero || _isClosed)
        {
            return true;
        }

        try
        {
            PhysicalWindowPositioner.Move(_handle, bounds);
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Clears a completed restore placement request.</summary>
    internal void CompleteRestorePlacement() => _restorePhysicalBounds = null;

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        // A zoom that carried the pin onto another monitor ends at its zoom once Windows has placed it.
        if (_zoomMotion is { IsActive: true })
            Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(FinishZoomMotion));
        RerenderAt(newDpi.DpiScaleX, _liveZooming ? newDpi.DpiScaleX : ZoomRasterScale(newDpi.DpiScaleX, _state.Zoom));
        // A picture keeps its DIP size, so only its device size changes.
        ShowDisplayAt(_imageElement.RenderSize, newDpi);
        base.OnDpiChanged(oldDpi, newDpi);
        _clickThroughHandle?.Place();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => _clickThroughHandle?.Place()));
        if (_resizeEdge != PinResizeEdge.None)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (_dragging && _resizeEdge != PinResizeEdge.None) ResizeToCursor();
            }));
    }

    /// <summary>Changes only the raster; the pin's DIP geometry and interaction state stay intact.</summary>
    internal void RerenderForDisplayScale(double scale, bool notify = true) => RerenderAt(scale, scale, notify);

    /// <summary>
    /// Records the monitor scale (Mermaid multiplies it by the zoom itself) and re-rasterises the
    /// text at <paramref name="rasterScale"/>, which already includes a settled zoom.
    /// </summary>
    private void RerenderAt(double monitorScale, double rasterScale, bool notify = true)
    {
        if (_isClosed) return;
        _mermaidMonitorScale = monitorScale;
        if (_state.IsCollapsed || !_content.CanRerender) return;
        PinContent rendered = _showingTranslation ? RenderedToFit(_content, rasterScale) : _content.RenderedAt(rasterScale);
        PinContent? renderedSource = _markdownSourceContent is null ? null : RenderedToFit(_markdownSourceContent, rasterScale);
        if (ReferenceEquals(rendered, _content) && ReferenceEquals(renderedSource, _markdownSourceContent)) return;
        ClipboardCache.Clear();
        _content = rendered;
        _markdownSourceContent = renderedSource;
        _imageElement.Source = DisplayContent.Display;
        UpdateImageRasterLayout();
        if (notify) ViewStateChanged?.Invoke();
    }

    internal void SimulateDpiChangeForTest(double scale) => RerenderForDisplayScale(scale);

    /// <summary>Shows the displayed content as it should look at the image element's device size.</summary>
    private void ShowDisplayAt(Size element, DpiScale dpi)
    {
        // A native-hosted pin's image element stays empty: its picture may be the native source alone.
        if (_isClosed || _native is not null) return;
        if (_state.IsCollapsed) { ShowThumbnail(dpi); return; }
        _thumbnail = null;
        _thumbnailContent = null;
        ImageSource display = DisplayContent.DisplayAt(new Size(element.Width * dpi.DpiScaleX, element.Height * dpi.DpiScaleY));
        if (!ReferenceEquals(_imageElement.Source, display)) _imageElement.Source = display;
    }

    internal ImageSource? ImageSourceForTest => _imageElement.Source;

    /// <summary>The shown content as a bitmap: a picture translation's flattened copy.</summary>
    internal BitmapSource DisplayedImageForTest => _content.Image;

    private void UpdateImageRasterLayout()
    {
        if (_state.IsCollapsed || !_content.CanRerender)
        {
            // A picture that returns after its translated document was shown fills its frame again.
            if (_imageElement.Stretch != Stretch.Fill)
            {
                _imageElement.Stretch = Stretch.Fill;
                _imageElement.HorizontalAlignment = HorizontalAlignment.Stretch;
                _imageElement.VerticalAlignment = VerticalAlignment.Stretch;
                _imageElement.LayoutTransform = Transform.Identity;
                if (_imageClip is not null) UpdateImageClip(_imageElement.RenderSize);
            }
            return;
        }
        // The outward-rounded raster may contain a partial DIP of padding. Let the
        // viewport clip it instead of stretching every glyph to fit that rounding.
        _imageElement.Stretch = Stretch.None;
        _imageElement.HorizontalAlignment = HorizontalAlignment.Left;
        _imageElement.VerticalAlignment = VerticalAlignment.Top;
        _imageElement.LayoutTransform = new ScaleTransform(ShownZoom * TranslationFitScale, ShownZoom * TranslationFitScale);
        if (_imageClip is not null) UpdateImageClip(_imageElement.RenderSize);
    }

    private void UpdateImageClip(Size imageSize)
    {
        bool textLayout = !_state.IsCollapsed && _content.CanRerender;
        double zoom = textLayout ? ShownZoom * TranslationFitScale : 1;
        Rect bounds = ImageClipBounds(textLayout ? new Size(ShownWidthDip, ShownHeightDip) : imageSize);
        _imageClip.Rect = new Rect(bounds.X / zoom, bounds.Y / zoom, bounds.Width / zoom, bounds.Height / zoom);
        _imageClip.RadiusX = _imageClip.RadiusY = Math.Max(0, FrameCornerRadiusDip - FrameClipInsetDip) / zoom;
    }

    /// <summary>How long a pin takes to leave after the user closes it: its landing played backwards.</summary>
    internal static readonly TimeSpan ExitDuration = TimeSpan.FromMilliseconds(120);

    /// <summary>
    /// Keeps a leaving pin out of screen captures, so a capture that starts during its exit never
    /// shows a pin the user already closed. Where Windows refuses, the pin closes at once instead.
    /// Tests substitute a recorder.
    /// </summary>
    internal static Func<IntPtr, bool> ExcludeLeavingPinFromCapture { get; set; } =
        MyCapture.App.Capture.CaptureWindowExclusion.TryApply;

    /// <summary>
    /// Raised once when the pin begins to close, before any exit plays and while its placement is
    /// known; <see cref="Window.Closed"/> follows when the window itself is gone.
    /// </summary>
    internal event EventHandler? CloseStarted;

    /// <summary>
    /// Closes the pin the way a user close does (its close button, Esc or Delete, a double-click
    /// when that setting is on, or its menu): the close happens now, so the placement, the
    /// "reopen closed pin" history, the open-pin session and every list are already right, and
    /// only the pixels linger. The pin shrinks to 0.97 and fades over <see cref="ExitDuration"/>
    /// without taking input, and its hover bar fades with it over the fast token. Without
    /// Windows animations, or when the leaving pin cannot be kept out of a capture, it closes at once.
    /// </summary>
    internal void CloseWithExit()
    {
        if (_isClosed) return;
        FinishHostSwitch();
        // The bar fades with a native pin; StartClosing would drop it at once.
        if (_native is not null) ReleaseNativeSurfaces(leaving: true);
        StartClosing();
        if (_native is { } host)
        {
            if (!host.Window.IsClosed) host.Window.CloseWithExit(ExcludeLeavingPinFromCapture);
            // Closed at once (no animation, not visible, or exclusion refused): the window follows now.
            if (host.Window.IsClosed && !_windowClosed) Close();
            return;
        }
        if (!FluidMotion.AnimationsEnabled || !IsVisible || _handle == IntPtr.Zero
            || !ExcludeLeavingPinFromCapture(_handle))
        {
            CloseReleasingBuffers();
            return;
        }

        FluidMotion.BeginExit(this, ExitMotion.Shrink, CloseLeftWindow, ExitDuration);
        if (!FluidMotion.IsExiting(this)) return;

        // The frame owns its scale transform (the exit keeps a transform a screen owns), so the
        // pin shrinks itself alongside the shared fade.
        var shrink = new DoubleAnimation(1, 0.97, ExitDuration) { EasingFunction = FluidMotion.StandardEasing };
        _pinScale.BeginAnimation(ScaleTransform.ScaleXProperty, shrink);
        _pinScale.BeginAnimation(ScaleTransform.ScaleYProperty, shrink);
        _hoverBar?.Leave();
    }

    /// <summary>
    /// Ends a playing exit now (close all, app exit): the window closes at once, after the frame that
    /// releases the closed pins' buffers when <paramref name="releaseBuffers"/> asks for it.
    /// </summary>
    internal void CompleteExit(bool releaseBuffers = true)
    {
        if (_native is not null)
        {
            // A native exit has no WPF frame to present; the window goes with the pin's own close.
            if (!_windowClosed) Close();
            return;
        }
        FluidMotion.CompleteExit(this);
        if (_exitClosePending) CloseNow(releaseBuffers);
    }

    /// <summary>Whether the pin has closed but its exit is still on the screen.</summary>
    internal bool IsLeaving => _native is { } host ? host.Window.IsExiting : FluidMotion.IsExiting(this);

    // The exit's deferred close; the window may already have been closed directly meanwhile. The exit
    // ends inside WPF's render pass, where the resize that releases the buffers would render re-entrantly,
    // so the close follows on the dispatcher with the pin already transparent.
    private void CloseLeftWindow()
    {
        if (_windowClosed || _exitClosePending) return;
        _chrome.Opacity = 0;
        _exitClosePending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (_exitClosePending) CloseNow(releaseBuffers: true);
        });
    }

    private void CloseNow(bool releaseBuffers)
    {
        _exitClosePending = false;
        if (_windowClosed) return;
        if (releaseBuffers) PresentReleaseFrame();
        Close();
    }

    /// <summary>Whether this pin can still present the frame that releases closed pins' buffers.</summary>
    internal bool CanPresentReleaseFrame => !_windowClosed && _handle != IntPtr.Zero && IsVisible;

    /// <summary>Starts the close (lists, history, placement) while the window stays for a later close.</summary>
    internal void BeginClose() => StartClosing();

    /// <summary>Closes the window after the frame that releases the closed pins' buffers.</summary>
    internal void CloseReleasingBuffers()
    {
        StartClosing();
        CloseNow(releaseBuffers: true);
    }

    /// <summary>
    /// WPF destroys a closed layered window's swap chain, which holds a buffer the size of the pin, only when a
    /// visible window presents a later frame, and once the last pin has closed none may; released bitmap
    /// textures wait one frame more. Resizing a layered window makes WPF render and present a frame before the
    /// resize returns, so the closing pin shows two transparent frames, of one and two pixels, and every buffer
    /// released before them goes with them.
    /// </summary>
    private void PresentReleaseFrame()
    {
        if (!CanPresentReleaseFrame || Dispatcher.HasShutdownStarted) return;
        // A reveal or hide fade would otherwise hold the opacity above zero for these frames.
        _chrome.BeginAnimation(OpacityProperty, null);
        _chrome.Opacity = 0;
        _imageElement.Source = null;
        // A resize to the size the window already has presents nothing, so the second frame takes another size.
        if (WindowStyleFacade.ResizeSquare(_handle, 1)) WindowStyleFacade.ResizeSquare(_handle, 2);
    }

    // Everything a close changes happens here, once, at its start: an exit only delays pixels.
    private void StartClosing()
    {
        if (_closeStarted) return;
        StopPeek();
        if (IsTextSelectionMode || IsRecognizingSelection) LeaveTextSelection(restoreFocus: false);
        // Recognized text is remembered per bitmap instance; a picture without one has nothing to forget.
        if (TranslationSourceContent.ImageIfPresent is { } recognized) PinTextCopyService.Forget(recognized);
        // The closed placement is the zoom the pin has, not a step of its motion towards it.
        FinishZoomMotion();
        _closeStarted = true;
        InvalidateDelayedTextCopy();
        RefreshTarget = null;
        PreviousCapture = null;
        // Snapshot while the native window still exists and nothing has moved it.
        ClosedPlacement = GetCurrentPlacement();
        _isClosed = true;
        // A pin that closes while it moves to its WPF window drops the native one now; it never switches back.
        if (_native is not null) ReleaseNativeSurfaces(leaving: false);
        DropRetiringNative();
        _native?.Detach();
        _clickThroughHandle?.Close();
        _clickThroughHandle = null;
        StopLandingEffect();
        EndDrag();
        _feedbackCountdown.Stop();
        ReleaseTranslationProgress();
        _zoomSettleTimer.Stop();
        CancelHoverBarShow();
        _hoverHideTimer.Stop();
        if (ContextMenu is { IsOpen: true } menu) menu.IsOpen = false;
        CloseStarted?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel)
        {
            // A direct close (close all, app exit) starts and ends in this one call.
            StartClosing();
        }
    }

    private PinClosedPlacement? CaptureClosedPlacement()
    {
        if (_native is { } host) return NativePlacement(host);
        if (_handle == IntPtr.Zero)
        {
            return null;
        }

        (int left, int top, int right, int bottom) = WindowStyleFacade.GetWindowBounds(_handle);
        if (right <= left || bottom <= top)
        {
            return null;
        }

        MonitorInfo monitor = MonitorEnumerator.GetFromWindow(_handle);
        return new PinClosedPlacement(
            new RectD(left, top, right - left, bottom - top),
            monitor.DeviceName,
            monitor.Bounds);
    }

    private void OnPinLoaded(object sender, RoutedEventArgs e)
    {
        _ = sender;
        _ = e;
        // A pin moving from its native window shows at once under it: no second reveal.
        if (_skipRevealOnce) _skipRevealOnce = false;
        else AnimatePinReveal();
        UpdateClickThroughHandle();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _handle = new WindowInteropHelper(this).Handle;

        // WPF's ShowInTaskbar=false does not remove the window from Alt+Tab; without the
        // tool-window bit every pin on the desk shows up as an identical switcher entry.
        WindowStyleFacade.ExcludeFromAltTab(_handle);
        HwndSource.FromHwnd(_handle)?.AddHook(OnWindowMessage);

        // Re-apply any click-through state that was set before the handle existed.
        if (_state.IsClickThrough)
        {
            WindowStyleFacade.SetClickThrough(_handle, enabled: true);
        }

        // A restored pin moves to its physical position before it first becomes visible. A
        // failure is retried and reported by the manager once the window is shown.
        _ = ApplyRestorePlacement();
        // A pin moving from its native window takes the native bounds once, then moves freely.
        if (_switchPlacementPending)
        {
            _switchPlacementPending = false;
            CompleteRestorePlacement();
        }
    }

    private IntPtr OnWindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Selecting text needs the keys; only the cells of a table are copied without them.
        if (message != PinPointerRules.MouseActivate || _textSelection is { TableGrid: null }
            || !PinPointerRules.KeepsActiveWindow(lParam, _pressControl.Expects(
                _dragInput.Modifiers.HasFlag(ModifierKeys.Control), _dragInput.CursorPosition))) return IntPtr.Zero;
        handled = true;
        return PinPointerRules.NoActivate;
    }

    /// <summary>The accent token brush the outline follows (<see cref="PinFrameColor.AccentKey"/>).</summary>
    private static readonly DependencyProperty FrameAccentProperty = DependencyProperty.Register(
        "FrameAccent", typeof(Brush), typeof(PinWindow), new PropertyMetadata(null, OnFrameTokenChanged));

    /// <summary>The neutral token brush a contrast theme rests on (<see cref="PinFrameColor.NeutralKey"/>).</summary>
    private static readonly DependencyProperty FrameNeutralProperty = DependencyProperty.Register(
        "FrameNeutral", typeof(Brush), typeof(PinWindow), new PropertyMetadata(null, OnFrameTokenChanged));

    // A theme, accent or contrast change swaps the token brushes; the outline changes at once.
    private static void OnFrameTokenChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var pin = (PinWindow)sender;
        pin.UpdateChromeColor(animate: false);
        if (pin._native is { Window.IsClosed: false } host)
            host.Window.SetFrameBrushes(pin.FrameAccentBrush, pin.FrameNeutralBrush, ThemeService.Current);
    }

    internal Brush? FrameAccentBrush => (Brush?)GetValue(FrameAccentProperty);
    internal Brush? FrameNeutralBrush => (Brush?)GetValue(FrameNeutralProperty);

    /// <summary>Test hook: the outline colour the pin shows once any transition ends.</summary>
    internal Color FrameColorForTest => _chromeBrush.Color;

    /// <summary>Test hook: what the Activated and Deactivated events do, without taking the foreground.</summary>
    internal void SetChromeActiveForTest(bool active) => SetChromeActive(active);

    private void SetChromeHover(bool hovering)
    {
        _chromeHover = hovering;
        UpdateChromeColor(animate: true);
    }

    private void SetChromeActive(bool active)
    {
        _chromeActive = active;
        UpdateChromeColor(animate: true);
    }

    /// <summary>
    /// The emphasized outline colour of the current theme. The landing flash on the frame and
    /// the landing ornament's ring and glow share it, so they follow the chosen accent.
    /// </summary>
    internal Color LandingAccentColor => PinFrameColor.Resolve(
        (Brush?)GetValue(FrameAccentProperty), (Brush?)GetValue(FrameNeutralProperty),
        ThemeService.IsSystemHighContrast || ThemeService.Current == Core.Themes.AppTheme.HighContrast,
        emphasized: true);

    private void UpdateChromeColor(bool animate)
    {
        // The dedicated brand outline is quiet at rest and stronger on hover or activation.
        bool contrast = ThemeService.IsSystemHighContrast || ThemeService.Current == Core.Themes.AppTheme.HighContrast;
        Color target = PinFrameColor.Resolve(
            (Brush?)GetValue(FrameAccentProperty),
            (Brush?)GetValue(FrameNeutralProperty),
            contrast,
            // An activated pin already has a full accent. Give an explicit find cue its
            // quiet baseline so both pulses remain visible, then restore focus emphasis.
            emphasized: !(_findCueRunning && _landingRenderingAttached) && (_chromeHover || _chromeActive));
        // A translation that has just come in brightens the outline once, in the landing flash's accent.
        double accentAmount = Math.Max(_landingAccentAmount, _translationGlowAmount);
        if (accentAmount > 0)
        {
            target = BlendFrameColor(target, LandingAccentColor, accentAmount);
            animate = false;
        }
        // Read the presentation value before replacing an in-flight animation; otherwise a
        // fast enter/leave reversal visibly jumps back to the previous base colour.
        Color current = _chromeBrush.Color;
        _chromeBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
        _chromeBrush.Color = target;
        if (!animate || !FluidMotion.AnimationsEnabled || current == target)
        {
            return;
        }

        var animation = new ColorAnimation(current, target, FluidMotion.FastDuration)
        {
            EasingFunction = FluidMotion.StandardEasing,
            FillBehavior = FillBehavior.Stop,
        };
        _chromeBrush.BeginAnimation(
            SolidColorBrush.ColorProperty,
            animation,
            HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>The rounded image clip for an image laid out at <paramref name="size"/>.</summary>
    internal static Rect ImageClipBounds(Size size) => new(
        FrameClipInsetDip,
        FrameClipInsetDip,
        Math.Max(0, size.Width - (2 * FrameClipInsetDip)),
        Math.Max(0, size.Height - (2 * FrameClipInsetDip)));

    // ----- Mouse: interior drag to move, edge drag/wheel to zoom, Ctrl+wheel opacity, middle click to reset both -----

    // On the size the screen shows: a running zoom motion places steps without setting Width and Height.
    internal PinResizeEdge ResizeEdgeAt(Point point) =>
        _isClosed || _state.IsCollapsed || _state.IsClickThrough || IsTextSelectionMode || _dragInput.Modifiers.HasFlag(ModifierKeys.Control)
            ? PinResizeEdge.None
            : _zoomMotion is { IsActive: true } ? PinResize.HitTest(point.X, point.Y, ShownWidthDip, ShownHeightDip)
            : PinResize.HitTest(point.X, point.Y, Width, Height);

    internal static Cursor? ResizeCursor(PinResizeEdge edge) => edge switch
    {
        PinResizeEdge.Left or PinResizeEdge.Right => Cursors.SizeWE,
        PinResizeEdge.Top or PinResizeEdge.Bottom => Cursors.SizeNS,
        PinResizeEdge.TopLeft or PinResizeEdge.BottomRight => Cursors.SizeNWSE,
        PinResizeEdge.TopRight or PinResizeEdge.BottomLeft => Cursors.SizeNESW,
        _ => null,
    };

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.Handled || HandleCollapseDoubleClick(e)) return;
        if (_isClosed || _state.IsClickThrough || IsTextSelectionMode) return;

        if (PressModifiers(e).HasFlag(ModifierKeys.Control))
        {
            // Ctrl gestures never drag. A double-click copies recognized text for an image or exact source text
            // for a rendered text/table pin. Focusing a window that is not active would take the keys from the
            // window the text is copied for (OnWindowMessage).
            if (IsActive) Focus();
            // A third quick press must not replace the cell the double-click before it copied (CopyCell).
            if (e.ClickCount == 2) CopyPinText();
            e.Handled = true;
            return;
        }

        if (e.ClickCount >= 2)
        {
            // Plain double-click closes the pin only when the setting says so, matching Snipaste.
            if (_settings().CloseOnDoubleClick)
            {
                CloseWithExit();
                e.Handled = true;
                return;
            }
        }

        EndDrag();
        // Hit test on the visible step. Finish the remaining zoom around the point just grabbed.
        Point pressed = _dragInput.LocalAnchor(e, this);
        PinResizeEdge pressedEdge = ResizeEdgeAt(pressed);
        if (IsZoomMoving)
        {
            var shown = PhysicalBounds;
            DpiScale scale = VisualTreeHelper.GetDpi(this);
            _motionLeft = shown.Left / scale.DpiScaleX;
            _motionTop = shown.Top / scale.DpiScaleY;
            _motionZoom = _shownZoom;
            _motionAnchorX = _motionLeft + pressed.X;
            _motionAnchorY = _motionTop + pressed.Y;
        }
        FinishZoomMotion();
        try
        {
            // Capture can fail (for example while another native control owns input).
            // Never leave a gesture active without ownership of subsequent input.
            if (_dragInput.TryCapture(this))
            {
                Point anchor = _dragInput.LocalAnchor(e, this);
                DpiScale dpi = VisualTreeHelper.GetDpi(this);
                _dragOrigin = new PinDragOrigin(GroupBounds, _state.Zoom, dpi.DpiScaleX);
                _resizeEdge = pressedEdge;
                if (_resizeEdge != PinResizeEdge.None)
                {
                    _resizeStartBounds = new RectD(_dragOrigin.Bounds.Left, _dragOrigin.Bounds.Top,
                        Width * dpi.DpiScaleX, Height * dpi.DpiScaleY);
                    _resizeStartDpi = dpi;
                    _resizeStartCursor = _dragInput.CursorPosition;
                    Cursor = ResizeCursor(_resizeEdge);
                }
                _dragAnchor = new Point(anchor.X * dpi.DpiScaleX, anchor.Y * dpi.DpiScaleY);
                _dragDesktop = DragDesktopForTest?.Invoke() ?? MonitorEnumerator.GetVirtualDesktopBounds();
                _dragGrabMarginPx = GrabMarginDip * dpi.DpiScaleX;
                _snapping = _resizeEdge == PinResizeEdge.None && _settings().SnapWhileDragging;
                if (_snapping)
                {
                    _snapTargets = ReadSnapTargets();
                    _snapDisplays = ReadSnapDisplays();
                }
                _dragging = true;
                Focus();
            }
        }
        catch
        {
            EndDrag();
            throw;
        }
        e.Handled = true;
    }

    // The modifiers of a press; a double-click that began with Ctrl keeps it (PinPressControl).
    private ModifierKeys PressModifiers(MouseButtonEventArgs e)
    {
        ModifierKeys held = _dragInput.Modifiers;
        return _pressControl.Read(e.ClickCount, held.HasFlag(ModifierKeys.Control), _dragInput.CursorPosition)
            ? held | ModifierKeys.Control : held;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_dragging)
        {
            Cursor = ResizeCursor(ResizeEdgeAt(e.GetPosition(this)));
            return;
        }

        if (!_dragInput.HasCapture(this) || !_dragInput.LeftButtonPressed(e))
        {
            EndDrag();
            return;
        }

        (int cursorX, int cursorY) = _dragInput.CursorPosition;
        ModifierKeys modifiers = _dragInput.Modifiers;
        if (cursorX == _lastDragCursorX && cursorY == _lastDragCursorY && _lastDragModifiers == modifiers)
        {
            return;
        }
        if (!_dragMoved)
        {
            // Until then the press is a click: the pin stays where it is and keeps its bar.
            if (!PinPointerRules.IsDrag(cursorX - _dragAnchor.X - _dragOrigin.Bounds.Left,
                cursorY - _dragAnchor.Y - _dragOrigin.Bounds.Top, _dragOrigin.Dpi)) return;
            _dragMoved = true;
            HideHoverBar();
        }

        _lastDragCursorX = cursorX;
        _lastDragCursorY = cursorY;
        _lastDragModifiers = modifiers;
        if (_resizeEdge != PinResizeEdge.None)
        {
            ResizeToCursor();
            return;
        }
        (_dragPacer ??= new PinDragPacer(PlaceDrag)).Move(new Point(cursorX, cursorY),
            _snapping && (modifiers & ModifierKeys.Shift) != 0, _snapping);
    }

    private void PlaceDrag(Point cursor)
    {
        if (_dragging && !_isClosed && _dragInput.HasCapture(this))
            MovePhysical(cursor.X - _dragAnchor.X, cursor.Y - _dragAnchor.Y);
    }

    private void ResizeToCursor()
    {
        double oldZoom = _state.Zoom;
        (int x, int y) = _dragInput.CursorPosition;
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        PinGeometry.Placement placement = PinResize.Calculate(_resizeStartBounds, _dragOrigin.Zoom,
            _resizeEdge, x - _resizeStartCursor.X, y - _resizeStartCursor.Y,
            dpi.DpiScaleX / _resizeStartDpi.DpiScaleX, dpi.DpiScaleY / _resizeStartDpi.DpiScaleY,
            _state.ImageWidthDip * dpi.DpiScaleX, _state.ImageHeightDip * dpi.DpiScaleY,
            dpi.DpiScaleX, dpi.DpiScaleY, _state.UserMinimumZoom);
        ApplyZoom(placement.Zoom, placement.Left, placement.Top, physicalPosition: true);
        if (Math.Abs(_state.Zoom - oldZoom) >= 1e-9) UserZoomChanged?.Invoke(PracticeId);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragging)
        {
            _dragPacer?.Flush();
            EndDrag();
            e.Handled = true;
        }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        EndDrag();
        base.OnLostMouseCapture(e);
    }

    private void EndDrag(bool cancelled = false)
    {
        _dragPacer?.Reset();
        bool wasDragging = _dragging;
        bool resized = !cancelled && !_isClosed && IsPracticeResizeInProgress && Math.Abs(_state.Zoom - _dragOrigin.Zoom) >= 1e-9;
        _dragging = _dragMoved = false;
        _resizeEdge = PinResizeEdge.None;
        Cursor = null;
        _dragDesktop = null;
        _snapping = false;
        _snapTargets = [];
        _snapDisplays = [];
        _snap = default;
        _lastDragCursorX = int.MinValue;
        _lastDragCursorY = int.MinValue;
        if (_dragInput.HasCapture(this)) _dragInput.Release(this);
        if (wasDragging)
        {
            if (cancelled && !_isClosed) RestoreDragOrigin(_dragOrigin);
            else if (PreferredPlacement is not null && (resized || GroupBounds != _dragOrigin.Bounds))
                PreferredPlacement = null;
            FinishGroupDrag(cancelled);
        }
        if (wasDragging && !_isClosed && (IsMouseOver || _chromeHover)) ScheduleHoverBarShow();
        if (wasDragging && !_isClosed) ViewStateChanged?.Invoke();
        if (resized) NotifyPractice(PracticeEventKind.PinResized);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (e.Handled) return;
        HandleMouseWheel(e, Keyboard.Modifiers);
    }

    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        base.OnPreviewMouseWheel(e);
        if (IsTextSelectionMode) HandleMouseWheel(e, Keyboard.Modifiers);
    }

    internal void HandleMouseWheel(MouseWheelEventArgs e, ModifierKeys modifiers)
    {
        if (_state.IsCollapsed && !modifiers.HasFlag(ModifierKeys.Control)) { e.Handled = true; return; }
        if (!modifiers.HasFlag(ModifierKeys.Control) && _textSelection is { } selection)
        {
            selection.TryScroll(e.Delta);
            e.Handled = true;
            return;
        }

        Point pointer = e.GetPosition(this);
        if (WheelAt(e.Delta, modifiers, pointer.X + Left, pointer.Y + Top)) e.Handled = true;
    }

    // A wheel turn over the pin at a DIP screen point: opacity with Ctrl, else zoom anchored there.
    private bool WheelAt(int delta, ModifierKeys modifiers, double pointerXDip, double pointerYDip)
    {
        // A precise wheel or touchpad sends parts of a notch; they add up to notches, as on the native host.
        _wheelRemainder += delta;
        int notches = _wheelRemainder / 120;
        _wheelRemainder %= 120;
        if (notches == 0)
        {
            return true;
        }

        if (modifiers.HasFlag(ModifierKeys.Control))
        {
            double opacity = AdjustOpacity(OpacityStep * notches);
            ShowFeedback(UiText.Format("Text_C740003A2150", opacity * 100));
        }
        else
        {
            ZoomAt(notches, pointerXDip, pointerYDip);
        }

        return true;
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseDown(e);
        if (e.ChangedButton != MouseButton.Middle || e.Handled) return;
        e.Handled = true;
        Point pointer = _dragInput.LocalAnchor(e, this);
        ResetViewAt(new Point(pointer.X + Left, pointer.Y + Top));
    }

    /// <summary>
    /// A middle press: the zoom returns to 100% around the pointer, so it undoes a wheel zoom in place, and the opacity
    /// to the one a new pin starts with. A folded pin has no zoom to reset, as with the wheel.
    /// </summary>
    /// <param name="pointer">On the screen: in DIP on the WPF window, in physical pixels on the native one.</param>
    private void ResetViewAt(Point pointer)
    {
        if (_isClosed || _dragging || _native?.Window.IsDragging == true || _state.IsClickThrough) return;
        double opacity = _state.Opacity, initial = PinGeometry.ClampOpacity(_settings().InitialOpacity);
        if (Math.Abs(opacity - initial) >= 1e-9) opacity = FadeOpacityTo(initial);
        if (_state.IsCollapsed) return;
        double oldZoom = _state.Zoom;
        bool zoomed = Math.Abs(oldZoom - 1) >= 1e-9;
        if (_native is { } host)
        {
            if (zoomed) host.Window.ResetZoom(pointer);
            ShowNativeZoomReadout(_state.Zoom, opacity);
            return;
        }
        if (zoomed)
        {
            _state.ResetZoom();
            ZoomToState(oldZoom, pointer.X, pointer.Y);
        }
        ShowZoomReadout(_state.Zoom, opacity);
        if (zoomed) UserZoomChanged?.Invoke(PracticeId);
    }

    /// <summary>A zoom transition is still moving the pin on the screen (never true before the zoom motion).</summary>
    internal bool ResidentProbeZoomMotionActive => IsZoomMoving;

    // ----- Keyboard -----

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (!e.Handled) HandleKeyDown(e, Keyboard.Modifiers);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        // A closed pin that is still leaving takes no keys: its close has already happened.
        if (_isClosed)
        {
            e.Handled = true;
            return;
        }

        RefreshDragShift(e.Key);
        // Text controls consume Copy and navigation before the bubbling window handler, and WPF passes a
        // letter typed in Hangul mode on to the input method after this stage.
        if (IsTextSelectionMode || e.Key == Key.ImeProcessed) HandleKeyDown(e, Keyboard.Modifiers);
    }

    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        base.OnPreviewKeyUp(e);
        RefreshDragShift(e.Key);
    }

    private void RefreshDragShift(Key key)
    {
        if (!_snapping || key is not (Key.LeftShift or Key.RightShift)) return;
        _lastDragModifiers = _dragInput.Modifiers;
        _dragPacer?.RefreshBypass(_lastDragModifiers.HasFlag(ModifierKeys.Shift));
    }

    internal void HandleKeyDown(KeyEventArgs e, ModifierKeys modifiers)
    {
        // Holding Escape must not turn a cancellation into a second press that closes the pin.
        if (e.Key is Key.Escape or Key.F5 && e.IsRepeat) { e.Handled = true; return; }
        if (HandleKey(ShortcutInput.Resolve(e.Key, e.ImeProcessedKey, textInputFocused: false), modifiers)) e.Handled = true;
    }

    /// <summary>The pin's keys, for either host; true when the key was a pin command.</summary>
    internal bool HandleKey(Key key, ModifierKeys modifiers)
    {
        bool shift = modifiers.HasFlag(ModifierKeys.Shift);
        bool ctrl = modifiers.HasFlag(ModifierKeys.Control);
        double nudge = shift ? ArrowNudgeShiftDip : ArrowNudgeDip;

        switch (key)
        {
            case Key.O when modifiers == ModifierKeys.None:
                ShowHoverBar();
                if (_hoverBar is { IsVisible: true } opacityBar) opacityBar.OpenOpacityMenu(keyboard: true);
                return true;

            case Key.Escape when IsPeeking:
                StopPeek();
                return true;

            case Key.F2:
                ToggleTextSelection();
                return true;

            case Key.F5 when modifiers == ModifierKeys.None && RefreshTarget is not null:
                RequestRecapture(undo: false, fromMenu: false);
                return true;

            case Key.Z when modifiers == ModifierKeys.Control && PreviousCapture is not null:
                RequestRecapture(undo: true, fromMenu: false);
                return true;

            case Key.E when modifiers == ModifierKeys.Control && CanEditImage:
                EditRequested?.Invoke();
                return true;

            case Key.Escape when _dragging:
                // F2 recognition runs in the background while the pin can still
                // move. A cancelled drag must not enter selection when OCR finishes.
                if (IsRecognizingSelection) LeaveTextSelection();
                EndDrag(cancelled: true);
                return true;

            case Key.Escape when _native?.Window.IsDragging == true:
                _native.Window.CancelGesture();
                return true;

            case Key.Escape when IsTextSelectionMode || IsRecognizingSelection:
                LeaveTextSelection();
                return true;

            case Key.Escape:
            case Key.Delete:
                // Esc first dismisses a failure message that stays; the next Esc closes the pin.
                if (key == Key.Escape && DismissFeedback())
                {
                    return true;
                }

                CloseWithExit();
                return true;

            case Key.Add:
            case Key.OemPlus:
                ZoomCentered(1);
                return true;

            case Key.Subtract:
            case Key.OemMinus:
                ZoomCentered(-1);
                return true;

            case Key.D0:
            case Key.NumPad0:
                ResetZoomCentered();
                return true;

            case Key.Left or Key.Right or Key.Up or Key.Down when IsTextSelectionMode:
                if (_textSelection!.ImageSelection is { } imageSelection)
                {
                    imageSelection.Move(key, shift);
                    return true;
                }
                else if (_textSelection.TableGrid is not null)
                {
                    _textSelection.MoveCell(key, shift);
                    return true;
                }
                break;

            case Key.Left:
                MoveBy(-nudge, 0);
                return true;
            case Key.Right:
                MoveBy(nudge, 0);
                return true;
            case Key.Up:
                MoveBy(0, -nudge);
                return true;
            case Key.Down:
                MoveBy(0, nudge);
                return true;

            case Key.C when ctrl:
                CopyImageToClipboard();
                return true;

            case Key.A when ctrl && IsTextSelectionMode:
                _textSelection!.SelectAll();
                return true;

            case Key.S when ctrl && shift:
                RequestSave(PinSaveMode.SaveAs);
                return true;

            case Key.S when ctrl:
                RequestSave(PinSaveMode.QuickSave);
                return true;
        }
        return false;
    }

    private void ToggleTextSelection()
    {
        if (_isClosed || _state.IsCollapsed) return;
        // Text selection is drawn by the WPF host only; a hint alone needs no switch.
        if (_native is not null && (DisplayContent.OriginalText is not null || RecognizeSelection is not null))
        {
            SwitchToWpf(PinSwitchReason.Command, ToggleTextSelection);
            return;
        }
        if (IsTextSelectionMode || IsRecognizingSelection)
        {
            LeaveTextSelection();
            return;
        }
        if (DisplayContent.OriginalText is null)
        {
            if (RecognizeSelection is not null)
            {
                SelectionWork = EnterImageSelectionAsync();
                return;
            }
            ShowFeedback(UiText.Get("Pin_SelectTextImageHint"), FeedbackKind.Result);
            return;
        }

        EnterTextSelection(new PinTextSelectionView(DisplayContent));
    }

    private void EnterTextSelection(PinTextSelectionView selection)
    {
        EndDrag();
        HideHoverBar();
        var clip = new RectangleGeometry(ImageClipBounds(new Size(Width, Height)),
            Math.Max(0, FrameCornerRadiusDip - FrameClipInsetDip),
            Math.Max(0, FrameCornerRadiusDip - FrameClipInsetDip));
        selection.Clip = clip;
        selection.SizeChanged += (_, args) => clip.Rect = ImageClipBounds(args.NewSize);
        selection.ContextMenu = ContextMenu;
        selection.PressModifiers = PressModifiers;
        selection.CellCopyRequested += CopyCell;
        selection.SetZoom(_state.Zoom * TranslationFitScale);
        _textSelection = selection;
        _chrome.Children.Insert(1, selection);
        if (_selectTextItem is not null) _selectTextItem.IsChecked = true;
        SelectionFocus.Enter(this, selection);
        int hint = selection.TableGrid is null ? 1 : 2;
        bool firstEntry = (Interlocked.Or(ref _selectionHintShown, hint) & hint) == 0;
        ShowFeedback(UiText.Get(hint == 1 ? "Pin_SelectTextStarted" : "Pin_SelectTextTableStarted"),
            firstEntry ? FeedbackKind.Result : FeedbackKind.Confirmation);
    }

    // Ctrl+double-click on a cell in text selection: that cell only, and back to the pin's picture. Outside text
    // selection the same gesture keeps copying the pin's whole original text.
    private void CopyCell()
    {
        if (_textSelection is not { SelectedOriginalText: { } cell } selection) return;
        string? notice = selection.CopiedNotice;
        LeaveTextSelection(announce: false);
        RequestTextCopy(cell, notice);
    }

    private void LeaveTextSelection(bool restoreFocus = true, bool announce = true)
    {
        CancelSelectionRecognition();
        CancelPendingProgress();
        if (_textSelection is null) return;
        _chrome.Children.Remove(_textSelection);
        _textSelection = null;
        if (_selectTextItem is not null) _selectTextItem.IsChecked = false;
        if (restoreFocus && IsVisible && !_state.IsHidden && SelectionFocus.IsActive(this))
        {
            SelectionFocus.Restore(this);
        }
        if (announce) ShowFeedback(UiText.Get("Pin_SelectTextEnded"), FeedbackKind.Confirmation);
        if (IsMouseOver) ScheduleHoverBarShow();
    }

    // ----- State mirroring -----

    private void MoveBy(double dx, double dy)
    {
        _dragPacer?.Reset();
        FinishZoomMotion();
        PreferredPlacement = null;
        if (GroupId is not null)
        {
            _native?.Window.FinishZoomMotion();
            RectD origin = GroupBounds;
            if (TryMoveGroup(origin.Left + dx * GroupScale, origin.Top + dy * GroupScale))
            {
                if (!_isClosed) ViewStateChanged?.Invoke();
                return;
            }
        }
        if (_native is { } host)
        {
            RectD bounds = host.Window.Bounds;
            double scale = host.Window.DpiScale;
            host.Window.MoveKeepingGrabbable(bounds.Left + (dx * scale), bounds.Top + (dy * scale));
        }
        else if (_handle == IntPtr.Zero)
        {
            Left += dx;
            Top += dy;
        }
        else
        {
            (int left, int top, _, _) = WindowStyleFacade.GetWindowBounds(_handle);
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            MovePhysical(left + (dx * dpi.DpiScaleX), top + (dy * dpi.DpiScaleY), allowSnap: false);
        }
        if (!_isClosed) ViewStateChanged?.Invoke();
    }

    private void MovePhysical(double left, double top, bool allowSnap = true)
    {
        (int currentLeft, int currentTop, int right, int bottom) = WindowStyleFacade.GetWindowBounds(_handle);
        double width = right - currentLeft;
        double height = bottom - currentTop;
        if (width <= 0 || height <= 0) return;
        RectD desktop = _dragDesktop ?? MonitorEnumerator.GetVirtualDesktopBounds();
        double grabMarginPx = _dragging
            ? _dragGrabMarginPx
            : GrabMarginDip * VisualTreeHelper.GetDpi(this).DpiScaleX;
        (left, top) = PinGeometry.KeepGrabbable(left, top, width, height,
            desktop.Left, desktop.Top, desktop.Width, desktop.Height,
            grabMarginPx);
        var target = new RectD(left, top, width, height);
        if (_dragging)
        {
            if (allowSnap && _snapping)
                target = _snap.Move(target, _snapDisplays, _snapTargets, _dragPacer?.BypassSnap == true, MotionNow);
            if (!TryMoveGroup(target.Left, target.Top))
                PhysicalWindowPositioner.MoveFrom(_handle, target, currentLeft, currentTop);
        }
        else
        {
            // This placement also sizes the window. A key move at a fractional scale asks for a fractional
            // origin (1 DIP is 1.25 px at 125%), and rounding that rectangle outward would add a pixel to the
            // width or height on every press. The origin goes to the nearest pixel, as the lightweight host's
            // does, so a step left and a step right are the same length; the size stays.
            PhysicalWindowPositioner.PlaceTopmost(_handle,
                new RectD(Math.Round(target.Left), Math.Round(target.Top), width, height));
        }
    }

    internal void MovePhysicalForTest(double left, double top)
    {
        if (_native is { } host) host.Window.MoveKeepingGrabbable(left, top);
        else MovePhysical(left, top);
    }

    private void ZoomAt(int notches, double pointerXDip, double pointerYDip)
    {
        if (_state.IsCollapsed) return;
        double oldZoom = _state.Zoom;
        double newZoom = _state.ApplyZoomStep(notches, ShownZoom);
        if (Math.Abs(newZoom - oldZoom) < 1e-9)
        {
            ShowZoomReadout(newZoom);
            return;
        }

        // The state, readout and session have the new zoom now; the window moves to it (PinWindow.ZoomMotion).
        PreferredPlacement = null;
        ZoomToState(oldZoom, pointerXDip, pointerYDip);
        UserZoomChanged?.Invoke(PracticeId);
    }

    /// <summary>The zoom readout: the zoom and the size the pin takes on the screen, in pixels.</summary>
    internal string ZoomReadout(double zoom) =>
        ZoomReadout(zoom, _state.ImageWidthDip, _state.ImageHeightDip, AnchorScale);

    internal static string ZoomReadout(double zoom, double imageWidthDip, double imageHeightDip, double scale)
    {
        double pixels = scale > 0 && double.IsFinite(scale) ? scale : 1;
        long width = (long)Math.Round(Math.Max(1.0, imageWidthDip * zoom) * pixels, MidpointRounding.AwayFromZero);
        long height = (long)Math.Round(Math.Max(1.0, imageHeightDip * zoom) * pixels, MidpointRounding.AwayFromZero);
        return $"{ZoomPercent(zoom)} · {width} × {height} px";
    }

    /// <summary>The readout's first part, alone when the pin has no room for the rest (<see cref="FitZoomReadout"/>).</summary>
    internal static string ZoomPercent(double zoom) => $"{zoom * 100:0}%";

    // The bottom message's usual spacing around its one-DIP outline.
    private static readonly Thickness FeedbackPadding = new(9, 4, 9, 4);
    private static readonly Thickness FeedbackMargin = new(8, 0, 8, 8);

    /// <summary>A zoom readout on one line: the full text or only the zoom, and the spacing that leaves.</summary>
    internal readonly record struct FeedbackFit(bool Full, Thickness Padding, Thickness Margin);

    /// <summary>
    /// Fits a zoom readout on one line inside a pin of <paramref name="roomWidth"/> × <paramref name="roomHeight"/>
    /// DIP: the full text with the usual spacing when that fits, otherwise only the zoom. On each axis the message
    /// keeps as much of its usual padding, then margin, as the room leaves.
    /// </summary>
    internal static FeedbackFit FitZoomReadout(double roomWidth, double roomHeight, double fullWidth,
        double compactWidth, double lineHeight)
    {
        // The two outline DIPs and two more for device-pixel rounding (an outline DIP takes two pixels at 150%).
        const double outline = 4;
        double usualSide = FeedbackPadding.Left + FeedbackMargin.Left;
        bool full = fullWidth + outline + (2 * usualSide) <= roomWidth;
        double side = full ? usualSide : Math.Clamp(Math.Floor((roomWidth - compactWidth - outline) / 2), 0, usualSide);
        double padX = Math.Min(FeedbackPadding.Left, side);
        double marginX = Math.Min(FeedbackMargin.Left, side - padX);
        double spareY = Math.Max(0, Math.Floor(roomHeight - lineHeight - outline));
        double padY = Math.Min(FeedbackPadding.Top, Math.Floor(spareY / 2));
        double marginY = Math.Min(FeedbackMargin.Bottom, spareY - (2 * padY));
        return new(full, new Thickness(padX, padY, padX, padY), new Thickness(marginX, 0, marginX, marginY));
    }

    // A zoom readout stays on one line and inside the pin, down to the smallest pin a user zoom leaves. A reset
    // names the opacity too, while there is room for it.
    private void ShowZoomReadout(double zoom, double? opacity = null)
    {
        string percent = ZoomPercent(zoom), text = ZoomReadout(zoom);
        string reset = opacity is { } value ? " · " + UiText.Format("Text_C740003A2150", value * 100) : string.Empty;
        (double fullWidth, double lineHeight) = MeasureFeedbackText(text + reset);
        FeedbackFit fit = FitZoomReadout(_state.WidthDip, _state.HeightDip, fullWidth, 0, lineHeight);
        if (!fit.Full && reset.Length > 0)
        {
            text = percent;
            fullWidth = MeasureFeedbackText(text + reset).Width;
            fit = FitZoomReadout(_state.WidthDip, _state.HeightDip, fullWidth, 0, lineHeight);
        }
        if (fit.Full) text += reset;
        else
        {
            text = percent;
            fit = FitZoomReadout(_state.WidthDip, _state.HeightDip, fullWidth, MeasureFeedbackText(text).Width, lineHeight);
        }
        ShowFeedback(text, FeedbackKind.Echo, fit);
    }

    /// <summary>The width and line height <paramref name="text"/> takes in the bottom message, in DIP.</summary>
    internal (double Width, double Height) MeasureFeedbackText(string text)
    {
        var typeface = new Typeface(_feedbackText.FontFamily, _feedbackText.FontStyle, _feedbackText.FontWeight,
            _feedbackText.FontStretch);
        var formatted = new FormattedText(text, System.Globalization.CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight, typeface, _feedbackText.FontSize, Brushes.Black, null,
            TextOptions.GetTextFormattingMode(_feedbackText), VisualTreeHelper.GetDpi(_feedbackText).PixelsPerDip);
        return (formatted.WidthIncludingTrailingWhitespace, formatted.Height);
    }

    private void ApplyZoom(double zoom, double left, double top, bool physicalPosition = false)
    {
        StopZoomMotion();
        double newZoom = _state.SetZoom(zoom);
        Width = _state.WidthDip;
        Height = _state.HeightDip;
        if (physicalPosition)
            // Move changes only the physical origin; WPF owns the DIP size above.
            PhysicalWindowPositioner.Move(_handle, new RectD(left, top, Width, Height));
        else
            ApplyPositionKeepingGrabbable(left, top);
        BeginLiveZoom();
        ShowZoomReadout(newZoom);
    }

    private void ZoomCentered(int notches)
    {
        // The native window anchors at its centre and asks for the same readout (OnNativeZoomShown).
        if (_native is { } host) { if (!_state.IsCollapsed) host.Window.StepZoom(notches); return; }
        ZoomAt(notches, Left + (Width / 2.0), Top + (Height / 2.0));
    }

    private void ResetZoomCentered()
    {
        if (_state.IsCollapsed) return;
        if (_native is { } host) { host.Window.ResetZoom(); return; }
        double centerX = Left + (Width / 2.0);
        double centerY = Top + (Height / 2.0);
        double oldZoom = _state.Zoom;
        double newZoom = _state.ResetZoom();
        if (Math.Abs(newZoom - oldZoom) >= 1e-9) PreferredPlacement = null;

        ZoomToState(oldZoom, centerX, centerY);
        ShowZoomReadout(newZoom);
        if (Math.Abs(newZoom - oldZoom) >= 1e-9) UserZoomChanged?.Invoke(PracticeId);
    }

    private void BeginLiveZoom(bool settle = true)
    {
        _textSelection?.SetZoom(_state.Zoom * TranslationFitScale);
        _liveZooming = true;
        RenderOptions.SetBitmapScalingMode(_imageElement, BitmapScalingMode.LowQuality);
        _imageElement.CacheMode ??= new BitmapCache { RenderAtScale = 1, EnableClearType = false, SnapsToDevicePixels = true };
        _pinScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _pinScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _pinScale.ScaleX = 1;
        _pinScale.ScaleY = 1;
        _zoomSettleTimer.Stop();
        // A moving zoom starts the timer when its motion ends, so the crisp picture is drawn once.
        if (settle) _zoomSettleTimer.Start();
    }

    private void OnZoomSettleTick(object? sender, EventArgs e)
    {
        _zoomSettleTimer.Stop();
        CommitCrispZoom();
    }

    /// <summary>Test hook: commit the live-zoom cache the way the settle timer would.</summary>
    internal void ForceZoomSettleForTest() => CommitCrispZoom();

    internal bool IsLiveZoomingForTest => _native is { } host ? host.Window.IsLiveZooming : _liveZooming;

    internal static double ZoomRasterScale(double displayScale, double zoom) =>
        Math.Min(8, displayScale * Math.Max(1, zoom));

    private void CommitCrispZoom()
    {
        bool wasZooming = _liveZooming;
        _liveZooming = false;
        if (wasZooming && !_isClosed && _content.CanRerender)
            RerenderAt(_mermaidMonitorScale, ZoomRasterScale(_mermaidMonitorScale, _state.Zoom), notify: false);
        _imageElement.CacheMode = null;
        RenderOptions.SetBitmapScalingMode(_imageElement, BitmapScalingMode.HighQuality);
        _imageElement.InvalidateVisual();
        _chrome.InvalidateVisual();
        if (wasZooming && !_isClosed) ViewStateChanged?.Invoke();
    }

    private void ApplyPositionKeepingGrabbable(double left, double top)
    {
        (double dLeft, double dTop, double dWidth, double dHeight) = VirtualDesktopDip();
        (left, top) = PinGeometry.KeepGrabbable(
            left, top, Width, Height, dLeft, dTop, dWidth, dHeight, GrabMarginDip);
        Left = left;
        Top = top;
    }

    private (double Left, double Top, double Width, double Height) VirtualDesktopDip()
    {
        // Project the physical desktop into this window's current local DIP plane.
        // A primary-monitor DIP rectangle clips movement on mixed-DPI desktops.
        RectD desktop = DragDesktopForTest?.Invoke() ?? MonitorEnumerator.GetVirtualDesktopBounds();
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        (int physicalLeft, int physicalTop, _, _) = WindowStyleFacade.GetWindowBounds(_handle);
        return (
            Left + ((desktop.Left - physicalLeft) / dpi.DpiScaleX),
            Top + ((desktop.Top - physicalTop) / dpi.DpiScaleY),
            desktop.Width / dpi.DpiScaleX,
            desktop.Height / dpi.DpiScaleY);
    }

    private void CopyImageToClipboard()
    {
        InvalidateDelayedTextCopy();
        if (_textSelection?.SelectedOriginalText is { } selection)
        {
            RequestTextCopy(selection, _textSelection.CopiedNotice);
            return;
        }
        if (_textSelection?.ImageSelection is { } imageSelection)
        {
            RequestTextCopy(imageSelection.Selection.AllText);
            return;
        }
        string? text = VisibleText;
        ShowFeedback(UiText.Get(text is null ? "Text_4C160257F02C" : "Pin_CopyTextImageBusy"), FeedbackKind.Progress);
        // Ctrl+C copies what the pin shows: the translation while it is shown, with its picture.
        CopyRequested?.Invoke(this, new PinImageCopyRequest(DisplayContent.Image, SourcePageUrl, text, DisplayContent.RichDocument));
    }

    /// <summary>Copies only the picture the pin shows, never its text.</summary>
    private void CopyImageOnlyToClipboard()
    {
        InvalidateDelayedTextCopy();
        ShowFeedback(UiText.Get("Text_4C160257F02C"), FeedbackKind.Progress);
        CopyRequested?.Invoke(this, new PinImageCopyRequest(DisplayContent.Image, SourcePageUrl, null));
    }

    /// <summary>
    /// What Ctrl+C, the copy button and the menu's first copy item place on the clipboard now,
    /// named for the tooltip, the automation name and the menu item.
    /// </summary>
    internal string CopyActionName =>
        _textSelection?.SelectedOriginalText is not null || _textSelection?.ImageSelection is not null
            ? UiText.Get("Pin_CopySelectedText")
            : UiText.Get(VisibleText is null ? "Pin_CopyImageName" : "Pin_CopyTextImageName");

    private void RequestOcr()
    {
        ShowFeedback(UiText.Get("Text_15A871A266BE"), FeedbackKind.Progress);
        // The picture that was copied, even while its translation is shown.
        OcrRequested?.Invoke(this, TranslationSourceContent.Image);
    }

    /// <summary>
    /// The menu's "Copy text", Ctrl+double-click and the hover bar's text copy: a text, Markdown,
    /// code or table pin copies its kept original text; a picture pin copies the text read from it.
    /// </summary>
    internal void CopyPinText()
    {
        if (_isClosed || IsTextSelectionMode) return;
        if (_originalText is not null)
        {
            RequestOriginalTextCopy();
            return;
        }

        RequestOcr();
    }

    private void ExtractTextAndTables()
    {
        if (_isClosed) return;
        if (!TextRecognitionRoute.CanShow || TextRecognitionRoute.Show is not { } show)
        {
            ShowFeedback(UiText.Get("TextCapture_Unavailable"), FeedbackKind.Warning);
            return;
        }
        show(TranslationSourceContent.Image, UiText.Get("Tray_PinKindImage"));
    }

    private MenuItem TableFormatMenu()
    {
        var formats = new MenuItem { Header = UiText.Get("Pin_ExportTable") };
        formats.Items.Add(MenuItemFor(UiText.Get("Pin_MarkdownTable"), async (_, _) => await CopyTableAsync(PinTableFormat.Markdown)));
        formats.Items.Add(MenuItemFor(UiText.Get("Pin_CsvTable"), async (_, _) => await CopyTableAsync(PinTableFormat.Csv)));
        formats.Items.Add(MenuItemFor(UiText.Get("Pin_JsonTable"), async (_, _) => await CopyTableAsync(PinTableFormat.Json)));
        return formats;
    }

    // Only generation is read from the clipboard STA. A round trip through F5 and
    // Undo can restore exactly the same PinPicture but must never revive old work.
    private long _textCopyGeneration;
    internal void InvalidateDelayedTextCopy() => Interlocked.Increment(ref _textCopyGeneration);

    internal sealed class DelayedTextCopy(PinWindow owner)
    {
        private readonly long _generation = Interlocked.Increment(ref owner._textCopyGeneration);
        private readonly PinPicture _picture = owner.PinnedContent.Picture;
        private readonly uint _version = ClipboardWriter.GetVersion();

        private bool CurrentGeneration() => _generation == Volatile.Read(ref owner._textCopyGeneration);
        internal bool Current => CurrentGeneration() && !owner.IsClosed && ReferenceEquals(owner.PinnedContent.Picture, _picture);

        internal Task<bool> CommitAsync(string text) => Current && _version == ClipboardWriter.GetVersion()
            ? ClipboardImageService.CopyTextAtVersionAsync(text, _version, CurrentGeneration)
            : Task.FromResult(false);
    }

    internal async Task CopyTableAsync(PinTableFormat format)
    {
        if (_isClosed || _contentKind != PinContentKind.Table || _originalText is null) return;
        var request = new DelayedTextCopy(this);
        var (source, includesHeader) = _textSelection?.TableExportSource() ?? (_originalText, true);
        ShowFeedback(UiText.Get("Text_BDB7C68F7452"), FeedbackKind.Progress);
        try
        {
            string? text = await Task.Run(() => PinTableSelection.Export(source, format, includesHeader));
            if (!request.Current) return;
            if (text is null)
            {
                ShowFeedback(UiText.Get("Pin_ExportLarge"), FeedbackKind.Warning);
                return;
            }
            bool copied = await request.CommitAsync(text);
            if (request.Current) ReportOriginalTextCopyResult(copied);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (request.Current) ReportOriginalTextCopyResult(false);
        }
    }

    private void RequestOriginalTextCopy()
    {
        if (_originalText is null)
        {
            return;
        }

        RequestTextCopy(_originalText);
    }

    /// <param name="notice">What the copy took, for its confirmation; null for the text as a whole.</param>
    private void RequestTextCopy(string text, string? notice = null)
    {
        InvalidateDelayedTextCopy();
        // Start the copy on this command, without queueing it behind the first WPF frame.
        if (_native is not null) SwitchToWpf(PinSwitchReason.Command);
        _copiedNotice = notice;
        ShowFeedback(UiText.Get("Text_BDB7C68F7452"), FeedbackKind.Progress);
        OriginalTextCopyRequested?.Invoke(this, text);
    }

    private void RequestSave(PinSaveMode mode)
    {
        if (_saveInProgress)
        {
            ShowFeedback(UiText.Get("Text_88DAAEEDFE4C"), FeedbackKind.Progress);
            return;
        }

        EventHandler<PinSaveRequestedEventArgs>? handler = SaveRequested;
        if (handler is null)
        {
            ShowFeedback(UiText.Get("Text_9A07C688760E"), FeedbackKind.Warning);
            return;
        }

        _saveInProgress = true;
        ShowFeedback(
            mode == PinSaveMode.SaveAs ? UiText.Get("Text_B53B72EF2371") : UiText.Get("Text_88DAAEEDFE4C"),
            FeedbackKind.Progress);
        BitmapSource image = TranslationSourceContent.Kind == PinContentKind.Image
            ? TranslationSourceContent.Image : DisplayContent.Image;
        handler.Invoke(this, new PinSaveRequestedEventArgs(mode, image, SourcePageUrl));
    }

    private double AdjustOpacity(double delta) => FadeOpacityTo(_state.Opacity + delta);

    private double FadeOpacityTo(double opacity)
    {
        // The native window fades itself and reports the change (OnNativeUserOpacityChanged).
        if (_native is { } host) return host.Window.FadeOpacityTo(opacity);
        double oldOpacity = Opacity;
        double target = _state.SetOpacity(opacity);
        BeginAnimation(Window.OpacityProperty, null);
        Opacity = target;
        if (FluidMotion.AnimationsEnabled)
        {
            var fade = new DoubleAnimation(oldOpacity, target, FluidMotion.NormalDuration)
            {
                EasingFunction = FluidMotion.SoftLandingEasing,
                FillBehavior = FillBehavior.Stop,
            };
            BeginAnimation(Window.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        }

        if (!_isClosed) { ViewStateChanged?.Invoke(); NotifyPractice(PracticeEventKind.OpacityChanged, target); }
        return target;
    }

    private void AnimatePinReveal()
    {
        if (_isClosed)
        {
            return;
        }

        _chrome.BeginAnimation(UIElement.OpacityProperty, null);
        _pinScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _pinScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _chrome.Opacity = 1;
        _pinScale.ScaleX = 1;
        _pinScale.ScaleY = 1;

        if (!FluidMotion.AnimationsEnabled)
        {
            return;
        }

        DoubleAnimation fade = CreateRevealAnimation();
        _chrome.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
    }

    internal static DoubleAnimation CreateRevealAnimation() => new(0, 1, FluidMotion.FastDuration)
    {
        FillBehavior = FillBehavior.Stop,
    };

    internal PinLandingDecoration? LandingDecoration => _landingDecoration;
    internal bool LandingStarted { get; private set; }

    internal bool FindCueRunning => _findCueRunning;
    internal double LandingAccentAmount => _landingAccentAmount;
    internal bool LandingRenderingAttached => _landingRenderingAttached;

    /// <summary>Locates a chosen pin with two outline pulses, without an opening ornament.</summary>
    internal void PlayFindCue()
    {
        if (_isClosed || _state.IsHidden) return;
        FinishHostSwitch();
        if (_native is { } host)
        {
            host.Window.PlayFindCue();
            return;
        }
        if (!IsVisible) return;
        StopLandingEffect();
        _findCueRunning = true;
        _landingClock = Stopwatch.StartNew();
        (int left, int top, int right, int bottom) = PhysicalBounds;
        _landingBounds = new RectD(left, top, right - left, bottom - top);
        LocationChanged += OnLandingBoundsChanged;
        SizeChanged += OnLandingSizeChanged;
        IsVisibleChanged += OnLandingVisibilityChanged;
        if (!FluidMotion.AnimationsEnabled)
        {
            _landingAccentAmount = 1;
            UpdateChromeColor(animate: false);
            _landingResetTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(1000),
            };
            _landingResetTimer.Tick += OnLandingReset;
            _landingResetTimer.Start();
            return;
        }

        _landingRenderingAttached = true;
        CompositionTarget.Rendering += OnLandingRendering;
        UpdateChromeColor(animate: false);
    }

    /// <summary>Called in the same dispatcher turn immediately after a new/reopened pin's Show.</summary>
    internal void StartLandingEffect()
    {
        if (_native is { } host)
        {
            if (_isClosed || _state.IsHidden || !host.Window.IsVisible) return;
            StopLandingEffect();
            LandingStarted = true;
            // The ornament comes at the native window's first motion tick (OnNativeMotionReady), out of
            // the opening turn that already showed the pin's first frame.
            _nativeOrnamentPending = FluidMotion.AnimationsEnabled;
            host.Window.StartLanding();
            return;
        }
        if (_isClosed || !IsVisible || _state.IsHidden) return;
        StopLandingEffect();
        // A restored HWND may have changed DPI during Show. Settle that physical move
        // before the ornament takes its bounds; the manager still verifies/reports it.
        bool placementSettled = ApplyRestorePlacement();
        LandingStarted = true;
        _landingClock = Stopwatch.StartNew();
        (int left, int top, int right, int bottom) = PhysicalBounds;
        _landingBounds = new RectD(left, top, right - left, bottom - top);
        LocationChanged += OnLandingBoundsChanged;
        SizeChanged += OnLandingSizeChanged;
        IsVisibleChanged += OnLandingVisibilityChanged;

        if (!FluidMotion.AnimationsEnabled)
        {
            // Reduced motion is an immediate colour change followed by an immediate reset;
            // neither the content nor the outline has an animation clock in this path.
            _landingAccentAmount = 1;
            UpdateChromeColor(animate: false);
            _landingResetTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(PinLandingDecoration.OutlineEndMs),
            };
            _landingResetTimer.Tick += OnLandingReset;
            _landingResetTimer.Start();
            return;
        }

        _landingRenderingAttached = true;
        CompositionTarget.Rendering += OnLandingRendering;
        if (placementSettled) TryShowLandingDecoration(_landingClock);
        else _ = PinLandingDecoration.Throttle.TryAcquire(PinLandingDecoration.ReadOpeningTime());
    }

    private void TryShowLandingDecoration(Stopwatch clock)
    {
        bool withinBurst = PinLandingDecoration.Throttle.TryAcquire(PinLandingDecoration.ReadOpeningTime());
        try
        {
            bool remote = PinLandingDecoration.ReadRemoteSession();
            if (withinBurst && PinLandingDecoration.IsEligible(
                animations: true, remote, layered: !remote && PinLandingDecoration.ReadLayeredSupport()))
            {
                _landingDecoration = PinLandingDecoration.TryShow(this, clock);
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // A failed optional capability probe must not interrupt activation or the
            // manager's open-pin notification. The already-open pin keeps its outline flash.
        }
    }

    private void OnLandingRendering(object? sender, EventArgs e)
    {
        if (_landingClock is not { } clock) return;
        double elapsed = clock.Elapsed.TotalMilliseconds;
        double duration = _findCueRunning ? PinLandingDecoration.FindCueCycleMs * 2 : PinLandingDecoration.OutlineEndMs;
        if (elapsed >= duration)
        {
            StopLandingEffect();
            return;
        }
        double amount = _findCueRunning
            ? PinLandingDecoration.FindCueAccent(elapsed % PinLandingDecoration.FindCueCycleMs)
            : PinLandingDecoration.Render(elapsed).BorderAccentAmount;
        if (amount == _landingAccentAmount) return;
        _landingAccentAmount = amount;
        UpdateChromeColor(animate: false);
    }

    private void OnLandingReset(object? sender, EventArgs e) => StopLandingEffect();

    private void OnLandingBoundsChanged(object? sender, EventArgs e)
    {
        (int left, int top, int right, int bottom) = PhysicalBounds;
        if (new RectD(left, top, right - left, bottom - top) != _landingBounds) StopLandingEffect();
    }

    private void OnLandingSizeChanged(object sender, SizeChangedEventArgs e) => OnLandingBoundsChanged(sender, e);

    private void OnLandingVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false) StopLandingEffect();
    }

    private void StopLandingEffect()
    {
        CompositionTarget.Rendering -= OnLandingRendering;
        _landingRenderingAttached = false;
        _findCueRunning = false;
        LocationChanged -= OnLandingBoundsChanged;
        SizeChanged -= OnLandingSizeChanged;
        IsVisibleChanged -= OnLandingVisibilityChanged;
        if (_landingResetTimer is { } timer)
        {
            timer.Stop();
            timer.Tick -= OnLandingReset;
            _landingResetTimer = null;
        }
        _landingClock = null;
        _nativeOrnamentPending = false;
        _nativeOrnamentClock = null;
        if (_landingDecoration is { IsClosed: false } decoration) decoration.Close();
        _landingDecoration = null;
        _landingAccentAmount = 0;
        UpdateChromeColor(animate: false);
    }

    private static Color BlendFrameColor(Color rest, Color accent, double amount) => Color.FromArgb(
        (byte)Math.Round(rest.A + ((accent.A - rest.A) * amount)),
        (byte)Math.Round(rest.R + ((accent.R - rest.R) * amount)),
        (byte)Math.Round(rest.G + ((accent.G - rest.G) * amount)),
        (byte)Math.Round(rest.B + ((accent.B - rest.B) * amount)));

    // ----- Feedback toast -----

    /// <summary>
    /// Shows <paramref name="text"/> at the bottom of the pin for as long as
    /// <see cref="FeedbackTiming"/> gives <paramref name="kind"/> over the user's content.
    /// </summary>
    /// <remarks>
    /// Progress and failures to act on have no display time. A zoom or opacity readout passes
    /// over them and they come back when it expires; any other message is the newer outcome
    /// and replaces them.
    /// </remarks>
    private void ShowFeedback(string text, FeedbackKind kind = FeedbackKind.Echo, FeedbackFit? oneLine = null)
    {
        _pendingZoomReadout = false;
        // OCR/clipboard completions can arrive after Close detached the timer's stop handler.
        // Never restart that timer or animate a window whose lifetime has ended.
        if (_isClosed) return;
        if (_state.IsCollapsed)
        {
            // Copy/save may have flattened a translation while the thumbnail stayed visible.
            ReleaseCollapsedDisplayCaches();
            return;
        }
        if (kind == FeedbackKind.Progress)
        {
            // Work that finishes within the reveal delay reports only its result.
            CancelPendingProgress();
            if (_state.IsHidden) return;
            _pendingProgress = text;
            _progressReveal.Start(FeedbackTiming.ProgressRevealDelay);
            return;
        }
        if (kind == FeedbackKind.Echo)
        {
            // A readout passes over progress that has not appeared yet, as it does over shown progress.
            if (_pendingProgress is { } pending) _heldFeedback = (pending, FeedbackKind.Progress);
            CancelPendingProgress();
        }
        else
        {
            CancelPendingProgress();
            _heldFeedback = FeedbackTiming.DisplayTime(kind) is null ? (text, kind) : null;
        }

        PresentFeedback(text, kind, announce: true, oneLine);
    }

    private void CancelPendingProgress()
    {
        _pendingProgress = null;
        _progressReveal.Stop();
    }

    private void RevealProgress()
    {
        string? text = _pendingProgress;
        CancelPendingProgress();
        if (text is null || _isClosed || _state.IsHidden) return;
        _heldFeedback = (text, FeedbackKind.Progress);
        PresentFeedback(text, FeedbackKind.Progress, announce: true);
    }

    private void PresentFeedback(string text, FeedbackKind kind, bool announce, FeedbackFit? oneLine = null)
    {
        bool dismissible = FeedbackTiming.StaysUntilDismissed(kind);
        bool showing = _feedback.Visibility == Visibility.Visible && !_feedbackHiding;
        _feedbackGeneration++;
        _feedbackHiding = false;
        _feedbackKind = kind;
        KoreanWordWrap.Show(_feedbackText, text);
        // A zoom readout keeps one line with the spacing it was fitted to (ShowZoomReadout); other messages wrap.
        _feedbackText.TextWrapping = oneLine is null ? TextWrapping.Wrap : TextWrapping.NoWrap;
        _feedback.Padding = oneLine?.Padding ?? FeedbackPadding;
        _feedback.Margin = oneLine?.Margin ?? FeedbackMargin;
        _feedbackText.SetResourceReference(TextBlock.ForegroundProperty, dismissible ? "State.Danger" : "Text.Primary");
        _feedbackDismiss.Visibility = dismissible ? Visibility.Visible : Visibility.Collapsed;
        _feedback.Visibility = Visibility.Visible;
        _feedback.BeginAnimation(UIElement.OpacityProperty, null);
        _feedback.Opacity = 1;
        // A message replacing a visible one changes in place; only a new appearance fades in.
        if (!showing && FluidMotion.AnimationsEnabled)
        {
            var fade = new DoubleAnimation(0, 1, FluidMotion.FastDuration)
            {
                EasingFunction = FluidMotion.SoftLandingEasing,
                FillBehavior = FillBehavior.Stop,
            };
            _feedback.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        }

        _feedbackShowsTranslation = kind == FeedbackKind.Progress && text == _translationProgressLine;
        SyncTranslationStrip();
        if (oneLine is null) FitFeedbackMargin();
        // Every message restarts the countdown, so the latest text gets its full display time.
        _feedbackCountdown.Start(FeedbackTiming.DisplayTime(kind, overContent: true));
        SyncFeedbackSurface();
        if (announce && IsShown) AnnounceFeedback(_feedbackText, text, kind, "MyCapture.Pin.Feedback");
    }

    // Three lines of a failure are a little higher than a text pin of one line leaves above the usual margin.
    private void FitFeedbackMargin()
    {
        _feedback.Measure(new Size(_state.WidthDip, double.PositiveInfinity));
        double missing = _feedback.DesiredSize.Height - _state.HeightDip;
        if (missing > 0) _feedback.Margin = FeedbackMargin with { Bottom = Math.Max(0, FeedbackMargin.Bottom - missing) };
    }

    private void OnFeedbackExpired()
    {
        if (_isClosed) return;
        if (_heldFeedback is { } held)
        {
            PresentFeedback(held.Text, held.Kind, announce: false);
            return;
        }

        HideFeedback(immediate: false);
    }

    /// <summary>Closes a failure message that stays until dismissed; false when none is showing.</summary>
    private bool DismissFeedback()
    {
        if (!IsFeedbackVisible || !FeedbackTiming.StaysUntilDismissed(_feedbackKind)) return false;
        _heldFeedback = null;
        _feedbackCountdown.Stop();
        HideFeedback(immediate: false);
        return true;
    }

    private void HideFeedback(bool immediate)
    {
        int generation = ++_feedbackGeneration;
        _feedbackKind = FeedbackKind.Echo;
        _feedbackDismiss.Visibility = Visibility.Collapsed;
        // A fading message keeps its height; its bar stops at once.
        _feedbackShowsTranslation = false;
        _translationStrip.Hide(keepSpace: true);
        _feedback.BeginAnimation(UIElement.OpacityProperty, null);
        if (immediate || !FluidMotion.AnimationsEnabled || _isClosed)
        {
            _feedbackHiding = false;
            _feedback.Visibility = Visibility.Collapsed;
            _feedback.Opacity = 1;
            SyncFeedbackSurface();
            return;
        }

        _feedbackHiding = true;
        var fade = new DoubleAnimation(_feedback.Opacity, 0, FluidMotion.FastDuration)
        {
            EasingFunction = FluidMotion.StandardEasing,
            FillBehavior = FillBehavior.Stop,
        };
        fade.Completed += (_, _) =>
        {
            // A message shown during the fade owns the overlay now.
            if (generation != _feedbackGeneration) return;
            _feedbackHiding = false;
            _feedback.Visibility = Visibility.Collapsed;
            _feedback.Opacity = 1;
            SyncFeedbackSurface();
        };
        _feedback.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
    }

    // ----- Context menu -----

    internal int ContextMenuBuildCountForTest { get; private set; }

    /// <remarks>
    /// The icon column follows the library card menu's rule: a row carries an icon only when the pin's
    /// hover bar has a button for the same command, and it is that button's icon (copy, text copy, save,
    /// translation, close). Every other row has none, so the copy commands no longer share one icon.
    /// </remarks>
    internal void BuildContextMenu()
    {
        ContextMenuBuildCountForTest++;
        var menu = new ContextMenu();
        _selectTextItem = null;

        AddTranslationMenuItem(menu);
        AddMarkdownViewMenuItem(menu);

        MenuItem? edit = null;
        MenuItem? refresh = null, undoRefresh = null;
        if (_contentKind == PinContentKind.Image)
        {
            edit = MenuItemFor(UiText.Get("QuickAccess.Edit"),
                (_, _) => { if (CanEditImage) EditRequested?.Invoke(); },
                inputGestureText: ShortcutCatalog.Hints(ShortcutScope.Pin, "Edit"));
            menu.Items.Add(edit);
            if (RefreshTarget is not null)
            {
                refresh = MenuItemFor(UiText.Get("Pin_Refresh"),
                    (_, _) => RequestRecapture(undo: false, fromMenu: true), inputGestureText: ShortcutCatalog.Hints(ShortcutScope.Pin, "Recapture"));
                undoRefresh = MenuItemFor(UiText.Get("Pin_UndoRefresh"),
                    (_, _) => RequestRecapture(undo: true, fromMenu: true), inputGestureText: ShortcutCatalog.Hints(ShortcutScope.Pin, "UndoRecapture"));
                undoRefresh.Visibility = Visibility.Collapsed;
                menu.Items.Add(refresh);
                menu.Items.Add(undoRefresh);
            }
        }

        menu.Items.Add(MenuItemFor(
            UiText.Get("Text_A81F975C401F"),
            (_, _) => RequestSave(PinSaveMode.SaveAs),
            UiText.Get("Text_78C743CC6F59"),
            inputGestureText: "Ctrl+Shift+S"));
        menu.Items.Add(MenuItemFor(
            UiText.Get("Text_DFC084A111D0"),
            (_, _) => RequestSave(PinSaveMode.QuickSave),
            UiText.Get("Text_8300472A5BE3"),
            "Icon.Save",
            "Ctrl+S"));
        MenuItem copyItem = MenuItemFor(
            CopyActionName,
            (_, _) => CopyImageToClipboard(),
            iconResourceKey: "Icon.Copy",
            inputGestureText: "Ctrl+C");
        menu.Items.Add(copyItem);
        if (_originalText is not null)
        {
            menu.Items.Add(WithToolTip(MenuItemFor(
                UiText.Get("Text_976A6C92B870"),
                (_, _) => RequestOriginalTextCopy(),
                UiText.Get("Text_BB7798D87E07"),
                "Icon.Ocr",
                UiText.Get("Text_C7011B8D345C"))));
            // While the translation is shown, its own copy item (at the top) is the one this follows.
            if (!TranslationCopyItemShown) menu.Items.Add(CopyImageOnlyMenuItem());
            if (_contentKind == PinContentKind.Table) menu.Items.Add(TableFormatMenu());
        }
        else
        {
            menu.Items.Add(WithToolTip(MenuItemFor(
                UiText.Get("Pin_CopyAllText"),
                (_, _) => RequestOcr(),
                UiText.Get("Pin_CopyAllTextHelp"),
                "Icon.Ocr",
                UiText.Get("Text_C7011B8D345C"))));
            if (_contentKind == PinContentKind.Image)
                menu.Items.Add(MenuItemFor(UiText.Get("Pin_Extract"), (_, _) => ExtractTextAndTables()));
        }
        int selectTextIndex = menu.Items.Count;
        RefreshTextSelectionMenuItem(menu, selectTextIndex);
        // Every key sits in the right-hand column; the names carry no key text.
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItemFor("100%", (_, _) => ResetZoomCentered(), inputGestureText: "0"));
        menu.Items.Add(MenuItemFor(UiText.Get("Onboard_PinZoomIn"), (_, _) => ZoomCentered(1), inputGestureText: "+"));
        menu.Items.Add(MenuItemFor(UiText.Get("Onboard_PinZoomOut"), (_, _) => ZoomCentered(-1), inputGestureText: "-"));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItemFor(UiText.Get("Onboard_PinMoreTransparent"), (_, _) =>
        {
            double opacity = AdjustOpacity(-OpacityStep);
            ShowFeedback(UiText.Format("Text_C740003A2150", opacity * 100));
        }, inputGestureText: UiText.Get("Onboard_PinWheelDown")));
        menu.Items.Add(MenuItemFor(UiText.Get("Onboard_PinMoreOpaque"), (_, _) =>
        {
            double opacity = AdjustOpacity(OpacityStep);
            ShowFeedback(UiText.Format("Text_C740003A2150", opacity * 100));
        }, inputGestureText: UiText.Get("Onboard_PinWheelUp")));
        menu.Items.Add(new Separator());
        _clickThroughItem = MenuItemFor(
            UiText.Get("Onboard_PinAllowClickThrough"),
            (_, _) => ToggleClickThrough(),
            UiText.Format("Onboard_PinAllowClickThroughHelp", ClickThroughRecoveryHint()),
            inputGestureText: ClickThroughGesture());
        menu.Items.Add(_clickThroughItem);
        menu.Items.Add(new Separator());
        _collapseItem = MenuItemFor(UiText.Get(_state.IsCollapsed ? "Pin_Expand" : "Pin_Collapse"),
            (_, _) => ToggleCollapsed(), inputGestureText: UiText.Get("Pin_CollapseGesture"));
        menu.Items.Add(_collapseItem);
        menu.Items.Add(MenuItemFor(UiText.Get("Pin_Hide"),
            (_, _) => HideRequested?.Invoke(this, EventArgs.Empty), UiText.Get("Pin_HideHelp")));
        _showOnlyItem = MenuItemFor(UiText.Get("Pin_ShowOnly"),
            (_, _) => ShowOnlyRequested?.Invoke(this, EventArgs.Empty), UiText.Get("Pin_ShowOnlyHelp"));
        _showOnlyItem.IsEnabled = false;
        menu.Items.Add(_showOnlyItem);
        var groupMenu = new MenuItem { Header = UiText.Get("Pin.Group.Create"), Visibility = Visibility.Collapsed };
        menu.Items.Add(groupMenu);
        menu.Items.Add(new Separator());
        _restoreClosedItem = MenuItemFor(
            UiText.Get("Onboard_TrayReopenPin"),
            (_, _) => RestoreClosedRequested?.Invoke(this, EventArgs.Empty),
            UiText.Get("PinRestore_CommandHelp"),
            inputGestureText: RestoreClosedGesture());
        _restoreClosedItem.IsEnabled = false;
        menu.Items.Add(_restoreClosedItem);
        menu.Items.Add(MenuItemFor(UiText.Get("Dialog.Close"), (_, _) => CloseWithExit(), iconResourceKey: "Icon.Close", inputGestureText: "Esc"));
        menu.Items.Add(MenuItemFor(UiText.Get("Text_E657405F6B2D"), (_, _) => CloseAllRequested?.Invoke(this, EventArgs.Empty)));
        _refreshContextMenu = () =>
        {
            // A selection made since the menu was built changes what the first copy item copies.
            if (edit is not null) edit.IsEnabled = CanEditImage;
            if (refresh is not null && undoRefresh is not null)
            {
                refresh.Visibility = RefreshTarget is null ? Visibility.Collapsed : Visibility.Visible;
                undoRefresh.Visibility = PreviousCapture is null ? Visibility.Collapsed : Visibility.Visible;
                refresh.IsEnabled = undoRefresh.IsEnabled = ReadyForRecapture;
            }
            copyItem.Header = CopyActionName;
            AutomationProperties.SetName(copyItem, CopyActionName);
            RefreshTextSelectionMenuItem(menu, selectTextIndex);
            RefreshCollapseMenu();
            RefreshRestoreClosedMenuItem();
            RefreshShowOnlyMenuItem();
            RefreshGroupMenu(groupMenu);
        };
        menu.Opened += (_, _) => _refreshContextMenu?.Invoke();

        ContextMenu = menu;
        RefreshCollapseMenu();
        if (_textSelection is not null) _textSelection.ContextMenu = menu;
    }

    private MenuItem CopyImageOnlyMenuItem() => MenuItemFor(
        UiText.Get("Pin_CopyImageOnly"),
        (_, _) => CopyImageOnlyToClipboard(),
        UiText.Get("Pin_CopyImageOnlyHelp"));

    private void RefreshTextSelectionMenuItem(ContextMenu menu, int index)
    {
        if (DisplayContent.OriginalText is not null || RecognizeSelection is not null)
        {
            if (_selectTextItem is null)
            {
                _selectTextItem = WithToolTip(MenuItemFor(UiText.Get("Pin_SelectText"),
                    (_, _) => ToggleTextSelection(),
                    UiText.Get("Pin_SelectTextHelp"),
                    inputGestureText: ShortcutCatalog.Get(ShortcutScope.Pin, "SelectText").Hint));
                _selectTextItem.IsCheckable = true;
                menu.Items.Insert(index, _selectTextItem);
            }
            _selectTextItem.IsChecked = IsTextSelectionMode;
        }
        else if (_selectTextItem is not null)
        {
            menu.Items.Remove(_selectTextItem);
            _selectTextItem = null;
        }
    }

    /// <summary>
    /// Enables the restore command only while the history has a closed pin, and refreshes its
    /// gesture so a hotkey changed in settings is shown on pins that were already open.
    /// </summary>
    internal void RefreshRestoreClosedMenuItem()
    {
        if (_restoreClosedItem is null)
        {
            return;
        }

        _restoreClosedItem.IsEnabled = CanRestoreClosedPin?.Invoke() == true;
        _restoreClosedItem.InputGestureText = RestoreClosedGesture();
        if (_clickThroughItem is not null) _clickThroughItem.InputGestureText = ClickThroughGesture();
    }

    internal void RefreshShowOnlyMenuItem()
    {
        if (_showOnlyItem is not null) _showOnlyItem.IsEnabled = CanShowOnlyPin?.Invoke() == true;
    }

    private static string ClickThroughGesture()
    {
        Hotkey key = ShortcutHelpWindow.ReadHotkeys().ToggleClickThrough;
        return key.IsAssigned ? key.ToString() : string.Empty;
    }

    /// <summary>Test hook: the context-menu restore command.</summary>
    internal MenuItem? RestoreClosedMenuItemForTest => _restoreClosedItem;

    private static string RestoreClosedGesture()
    {
        Hotkey key = ShortcutHelpWindow.ReadHotkeys().RestoreClosedPin;
        return key.IsAssigned ? key.ToString() : string.Empty;
    }

    /// <summary>
    /// How to turn click-through off again with the current shortcuts: the toggle key, the hide-all
    /// key twice, or else the tray menu's command for every pin. The pin's feedback says it; the
    /// tutorial clip generator shows the same words in its caption.
    /// </summary>
    internal static string ClickThroughRecoveryHint()
    {
        HotkeySettings keys = ShortcutHelpWindow.ReadHotkeys();
        return keys.ToggleClickThrough.IsAssigned ? keys.ToggleClickThrough.ToString()
            : keys.HideAllPins.IsAssigned ? UiText.Format("Hotkey.Twice", keys.HideAllPins)
            : UiText.Get("Hotkey.TrayRestore");
    }

    // Copying all of the text and selecting some of it sit together, so these two show their help on hover too.
    private static MenuItem WithToolTip(MenuItem item)
    {
        item.ToolTip = AutomationProperties.GetHelpText(item);
        return item;
    }

    private static MenuItem MenuItemFor(
        string header,
        RoutedEventHandler onClick,
        string? helpText = null,
        string? iconResourceKey = null,
        string? inputGestureText = null,
        Geometry? icon = null)
    {
        var item = new MenuItem { Header = header, InputGestureText = inputGestureText };
        AutomationProperties.SetName(item, header);
        if (!string.IsNullOrEmpty(inputGestureText)) AutomationProperties.SetAcceleratorKey(item, inputGestureText);
        if (helpText is not null)
        {
            AutomationProperties.SetHelpText(item, helpText);
        }

        if ((icon ?? (iconResourceKey is null ? null : Application.Current?.TryFindResource(iconResourceKey) as Geometry)) is { } geometry)
        {
            var glyph = SymbolIcon.Create(geometry, SymbolIcon.InlineSize);
            glyph.SetBinding(SymbolIcon.ForegroundProperty, new Binding(nameof(Control.Foreground))
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(MenuItem), 1),
                FallbackValue = Application.Current?.TryFindResource("Text.Secondary") as Brush ?? Brushes.LightGray,
            });
            item.Icon = glyph;
        }

        item.Click += onClick;
        return item;
    }

    protected override void OnClosed(EventArgs e)
    {
        _windowClosed = true;
        StartClosing();
        DisposeNativeHost();
        // A direct close during an exit (close all, app exit) ends it; its deferred close is moot.
        FluidMotion.CompleteExit(this);
        ClipboardCache.Dispose();
        CancelPendingProgress();
        StopLandingEffect();
        EndDrag();
        _feedbackCountdown.Stop();
        ReleaseTranslationProgress();
        StopZoomMotion();
        _zoomSettleTimer.Stop();
        _zoomSettleTimer.Tick -= OnZoomSettleTick;
        _hoverHideTimer.Stop();
        _hoverHideTimer.Tick -= OnHoverHideTick;
        CancelHoverBarShow();
        if (_hoverShowTimer is not null) _hoverShowTimer.Tick -= OnHoverShowTick;
        CloseNativeSurfaces();
        _hoverBar?.Close();
        _hoverBar = null;
        SourceInitialized -= OnSourceInitialized;
        Loaded -= OnPinLoaded;
        base.OnClosed(e);
    }
}
