using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyCapture.App.Gallery;
using MyCapture.App.Themes;
using MyCapture.Core.Primitives;
using MyCapture.Core.Settings;
using MyCapture.Platform.Display;
using MyCapture.Platform.Shell;

namespace MyCapture.App.Capture;

/// <summary>A keyboard-accessible capture receipt. Optional actions never delay durable capture.</summary>
internal sealed partial class QuickAccessWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly ProgressBar _remaining = new() { Minimum = 0, Maximum = 100, Value = 100, Height = 2, BorderThickness = new Thickness(0) };
    private readonly ToggleButton _keep;
    // One status line; its full message remains available to automation and the tooltip.
    private readonly TextBlock _status = new()
    {
        TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight, LineHeight = StatusLineHeight,
    };
    // Inline with the status text, on the shared 20x20 grid at its inline size. The glyph's own
    // inset on the grid is part of the gap, so the margin is smaller than a filled box needs.
    private readonly SymbolIcon _statusGlyph = new()
    {
        Size = SymbolIcon.InlineSize, Margin = new Thickness(0, 1, 3, 0), VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly DockPanel _statusRow = new() { Margin = new Thickness(2, 0, 8, 0), Visibility = Visibility.Collapsed };
    private readonly DispatcherTimer _progressReveal = new() { Interval = FeedbackTiming.ProgressRevealDelay };
    private readonly HashSet<string> _running = [];
    private readonly Dictionary<string, Button> _actionButtons = [];
    private readonly List<(string Action, string Message)> _failures = [];
    private FeedbackKind _statusKind = FeedbackKind.Echo;
    private bool IsHeldForFailure => _failures.Count > 0;
    private bool _progressShown;
    private TimeSpan _elapsed;
    private long _lastTick;
    private bool IsBusy => _running.Count > 0;
    private Point _dragStart;
    private Vector _dragDistance;
    private bool _dragArmed;
    private bool _keyboardInteracting;
    private readonly List<Control> _keyboardTargets = [];
    private bool _keyboardAccess;
    private readonly Image _preview;
    private readonly Border _previewSurface;
    private readonly Border _surface;
    private readonly Dictionary<Control, SuccessMark> _successMarks = [];
    private bool _closed;
    private bool _landing;
    private bool _landingFadeStarted;
    private DpiScale _previewDpi = new(1, 1);
    private readonly TextBlock _firstUseTip = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 6, 2, 6) };
    private readonly TextBlock _dimensions = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly MonitorInfo? _targetMonitor;
    private readonly ReceiptKeyboardRouter? _keyboardRouter;
    private MonitorInfo? _placementMonitor;
    // While the card moves itself: the positioner already settles a DPI change that move causes.
    private bool _placing;
    private NativeHotkeyRegistrar? _activationKey;
    private bool _activationRegistered;
    private readonly string? _firstCaptureTip;
    private string? _firstUseLine;
    private const int ActivationKeyId = 0x7102;
    private readonly Dictionary<string, Action> _actions = [];
    private readonly Button _moreButton;
    private readonly Button _closeButton;
    // The full reason under the status line when the capture itself could not be saved.
    private readonly TextBlock _detail = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 2, 6), Visibility = Visibility.Collapsed };
    // Null until the capture is saved (a card shown first) and for good when the save failed.
    private QuickAccessCardActions? _captureActions;
    // The card closed with its capture bound and let go of the actions; it is not pending again.
    private bool _actionsReleased;
    private bool _captureFailed;
    // The automatic copy is still running: the status says 복사 중… until it reports.
    private bool _copyPending;
    private bool? _initialCopied;
    // The automatic copy left something copied after the capture on the clipboard (ReportKeptCopy).
    private bool _keptNewerCopy;
    internal IReadOnlyDictionary<string, Action> ShortcutActions => _actions;
    internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(6);

    /// <summary>The failure the card shows when its capture could not be saved; nothing on the card retries it.</summary>
    internal const string CaptureFailureAction = "Capture";

    /// <summary>How long a pressed action's icon shows a check after it succeeds.</summary>
    internal static readonly TimeSpan SuccessCheckTime = TimeSpan.FromSeconds(1.2);

    /// <summary>A card receiving a flying capture fades in without the shared entrance's settle.</summary>
    internal static readonly Duration LandingFadeDuration = FluidMotion.FastDuration;

    private static readonly Duration CheckDrawDuration = FluidMotion.NormalDuration;
    private static readonly TimeSpan SuccessTintHold = FluidMotion.FastDuration.TimeSpan;
    private static readonly Duration SuccessTintFade = FluidMotion.NormalDuration;
    private const double StatusLineHeight = 16;

    /// <summary>
    /// The clear band a layered card keeps around its surface for the surface's Shadow.Card: the band
    /// of a notification card. At the former 8 DIP the shadow was still cut off at the window edge.
    /// </summary>
    internal const double ShadowBand = ThemedShellPresenter.ShadowMargin;

    // The surface across its width besides the content: the panel's two 8-DIP margins and the
    // two 1-DIP border sides.
    private const double SurfaceChrome = 18;

    private double WindowChrome => SurfaceChrome + (AllowsTransparency ? 2 * ShadowBand : 0);

    internal static DispatcherOperation Schedule(Dispatcher dispatcher, Action show) =>
        dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, show);
    internal bool IsKept { get => _keep.IsChecked == true; set => _keep.IsChecked = value; }
    internal bool CanActivateByHotkey => IsOpen;
    internal bool IsPointerOver => IsVisible && WindowStyleFacade.IsPointerOverWindow(new WindowInteropHelper(this).Handle);
    internal string TimeoutStateForTest => $"enabled={_timer.IsEnabled}; elapsed={_elapsed.TotalSeconds:0.000}; keep={IsKept}; keyboard={_keyboardInteracting}/{IsKeyboardFocusWithin}; busy={IsBusy}; held={IsHeldForFailure}; pending={IsAwaitingCapture}";

    /// <summary>
    /// The card shows its capture before it is saved (<see cref="ForPendingCapture"/>): until
    /// <see cref="BindCapture"/> or <see cref="ShowCaptureFailure"/>, the actions that need the
    /// saved capture are unavailable.
    /// </summary>
    internal bool IsPending => _captureActions is null && !_captureFailed && !_actionsReleased;

    /// <summary>The capture shown could not be saved; the card says why and keeps its actions unavailable.</summary>
    internal bool HasCaptureFailed => _captureFailed;

    /// <summary>On screen and not leaving, so a result it shows is seen.</summary>
    internal bool IsOpen => !_closed && IsVisible && !FluidMotion.IsExiting(this);

    internal bool IsCaptureExcluded => CaptureWindowExclusion.WasApplied(this);

    /// <summary>
    /// Raised whenever the card takes its corner, on showing and again when it resizes or the work
    /// area moves, so a notification already in that corner can move aside.
    /// </summary>
    internal event Action? Placed;

    /// <summary>The monitor a window is on, read again when the work area or the display changes. Tests replace it.</summary>
    internal Func<IntPtr, MonitorInfo> MonitorOfWindow { get; init; } = MonitorEnumerator.GetFromWindow;

    /// <summary>A library, edit or pin choice makes the saved-location reminder unnecessary.</summary>
    internal bool ChoseLibraryEditOrPin { get; private set; }

    /// <summary>The capture is being deleted, or is: closing the card says nothing about where it was saved.</summary>
    internal bool DeletesCapture { get; private set; }

    /// <summary>A newer capture or card dismissed this one, rather than the user's close or its timeout.</summary>
    internal bool WasReplaced { get; private set; }

    // The card does not close itself while its capture or the automatic copy has yet to report.
    private bool IsAwaitingCapture => IsPending || _copyPending;

    /// <summary>Test hook: the status line, its kind, and whether the progress indicator runs.</summary>
    internal (string Text, FeedbackKind Kind, bool Visible, bool Progress) StatusForTest =>
        (AutomationProperties.GetName(_status), _statusKind, _statusRow.Visibility == Visibility.Visible, _progressShown);

    /// <summary>Test hook: display time the card has left before it closes itself.</summary>
    internal TimeSpan RemainingForTest => Lifetime - _elapsed;

    /// <summary>Test hook: the progress reveal delay passing while an action still runs.</summary>
    internal void ElapseProgressDelayForTest() => RevealProgress();

    /// <param name="copyText">
    /// Recognises the capture's text and copies it. Without one, the action reports that text
    /// recognition is unavailable.
    /// </param>
    internal QuickAccessWindow(BitmapSource bitmap, Func<Task<bool>> copy, Action edit,
        Func<Task> pin, Func<Task<bool>> save, Action library, Func<Task<string>> export, bool excludeFromCapture = true,
        MonitorInfo? targetMonitor = null, Func<Task<TextCaptureOutcome>>? copyText = null,
        bool copiedToClipboard = true, string? firstCaptureTip = null, ReceiptKeyboardRouter? keyboardRouter = null)
        : this(bitmap, new QuickAccessCardActions(copy, edit, pin, save, library, export, copyText), excludeFromCapture,
            targetMonitor, copiedToClipboard, firstCaptureTip, keyboardRouter)
    {
    }

    /// <summary>A card for a capture already in the library, with every action from the start.</summary>
    internal static QuickAccessWindow ForSavedCapture(BitmapSource bitmap, QuickAccessCardActions actions, bool copiedToClipboard,
        MonitorInfo? targetMonitor = null, string? firstCaptureTip = null, ReceiptKeyboardRouter? keyboardRouter = null) =>
        new(bitmap, actions, excludeFromCapture: true, targetMonitor, copiedToClipboard, firstCaptureTip, keyboardRouter);

    /// <summary>
    /// A card for a capture that is still being saved and copied, shown as soon as the selector has
    /// closed. It shows the captured image at once; edit, pin, save, library, copy, copy text and
    /// dragging the preview stay unavailable (disabled) until the saved capture is bound
    /// (<see cref="BindCapture"/>), or for good when the save fails (<see cref="ShowCaptureFailure"/>).
    /// </summary>
    /// <param name="copiedToClipboard">
    /// The automatic copy's result when it has already finished, or null while it runs: the status then
    /// says 복사 중… until <see cref="ReportInitialCopy"/>, and only the result is announced.
    /// </param>
    internal static QuickAccessWindow ForPendingCapture(BitmapSource bitmap, bool? copiedToClipboard,
        MonitorInfo? targetMonitor = null, string? firstCaptureTip = null,
        ReceiptKeyboardRouter? keyboardRouter = null, bool excludeFromCapture = true) =>
        new(bitmap, captureActions: null, excludeFromCapture, targetMonitor, copiedToClipboard, firstCaptureTip, keyboardRouter);

    private QuickAccessWindow(BitmapSource bitmap, QuickAccessCardActions? captureActions, bool excludeFromCapture,
        MonitorInfo? targetMonitor, bool? copiedToClipboard, string? firstCaptureTip,
        ReceiptKeyboardRouter? keyboardRouter)
    {
        _captureActions = captureActions;
        _initialCopied = copiedToClipboard;
        Title = UiText.Get("QuickAccess.Title");
        // Fits a 1366 x 768 work area at 150% scaling.
        Width = QuickAccessActionPanel.MinimumDefaultTextWidth + SurfaceChrome + (2 * ShadowBand);
        _targetMonitor = targetMonitor;
        _keyboardRouter = keyboardRouter;
        _previewDpi = targetMonitor is null ? VisualTreeHelper.GetDpi(this)
            : new DpiScale(targetMonitor.ScaleFactor, targetMonitor.ScaleFactor);
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = !excludeFromCapture || CaptureWindowExclusion.SupportsLayeredWindows;
        Background = AllowsTransparency ? Brushes.Transparent : CaptureWindowExclusion.OpaqueBackground();
        if (!AllowsTransparency)
        {
            ModernWindowChrome.SetEnabled(this, false);
            Width -= 2 * ShadowBand; // Remove only the two shadow bands; keep the content width.
        }
        SetResourceReference(ForegroundProperty, "Text.Primary");
        StandardWindowTheme.ApplyFloatingText(this, snapLayout: false);
        var panel = new StackPanel { Margin = new Thickness(8) };
        var close = _closeButton = Button("Dialog.Close", RequestClose);
        close.Content = Glyph("Icon.Close");
        CommandButtonPresentation.Apply(close, compact: true);
        close.Width = close.Height = close.MinWidth = close.MinHeight = 36;
        // Keep the full 34-DIP face visible with the contrast theme's 1-DIP border.
        close.Padding = new Thickness(2, 0, 2, 0); close.Margin = new Thickness(0);
        close.HorizontalAlignment = HorizontalAlignment.Right; close.VerticalAlignment = VerticalAlignment.Top;
        close.SetResourceReference(StyleProperty, "Button.Ghost");
        close.ToolTip = UiText.Get("Dialog.Close") + "  Esc";
        AutomationProperties.SetAcceleratorKey(close, "Esc");
        // This button's focus border uses neutral text ink in every theme.
        close.Resources["Border.Focus"] = ThemeBrushes.Follow("Text.Primary", SystemColors.ControlTextBrush);
        ShortToolTip(close);
        var preview = _preview = new Image
        {
            // ReflowPreview sets an exact pixel-aspect box. Fill ignores arbitrary, possibly
            // unequal bitmap DPI metadata without changing the source or cropping any pixels.
            Source = bitmap, Stretch = Stretch.Fill, ToolTip = UiText.Get("QuickAccess.Drag"),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        _previewSurface = new Border { Child = preview, ClipToBounds = true };
        _previewSurface.SetResourceReference(Border.BackgroundProperty, "Surface.Base");
        UpdatePreview(bitmap);
        // The existing preview control area owns the close control. A small header lane keeps
        // it out of the captured pixels, including wide strips and tiny captures.
        var previewArea = new Grid();
        previewArea.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        previewArea.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var previewHeader = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(close, Dock.Right);
        previewHeader.Children.Add(close);
        _dimensions.SetResourceReference(TextBlock.FontSizeProperty, "FontSize.Caption");
        _dimensions.SetResourceReference(TextBlock.ForegroundProperty, "Text.Muted");
        _dimensions.Margin = new Thickness(2, 0, 8, 0);
        AutomationProperties.SetAutomationId(_dimensions, "QuickAccess.Dimensions");
        previewHeader.Children.Add(_dimensions);
        previewArea.Children.Add(previewHeader);
        Grid.SetRow(_previewSurface, 1);
        previewArea.Children.Add(_previewSurface);
        panel.Children.Add(previewArea);
        AutomationProperties.SetAutomationId(preview, "QuickAccess.Preview");
        AutomationProperties.SetName(preview, UiText.Get("QuickAccess.Drag"));
        var receipt = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        receipt.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        receipt.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _status.SetResourceReference(TextBlock.FontSizeProperty, "FontSize.Caption");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        DockPanel.SetDock(_statusGlyph, Dock.Left);
        _statusRow.Children.Add(_statusGlyph); _statusRow.Children.Add(_status);
        receipt.Children.Add(_statusRow);
        _keep = new ToggleButton
        {
            Content = Glyph("Icon.Pause"), Focusable = false, ToolTip = UiText.Get("QuickAccess.KeepName"),
        };
        // The selected ink follows the control layer; contrast themes retain their inverted ink.
        var keepIcon = (SymbolIcon)_keep.Content;
        RoutedEventHandler keepInk = (_, _) => keepIcon.SetResourceReference(SymbolIcon.StrokeProperty,
            _keep.IsChecked == true ? "Toggle.CheckedForeground" : "Text.Primary");
        _keep.Checked += keepInk;
        _keep.Unchecked += keepInk;
        CommandButtonPresentation.Apply(_keep, compact: true);
        _keep.Width = _keep.Height = _keep.MinWidth = _keep.MinHeight = 36;
        _keep.Padding = new Thickness(2, 0, 2, 0); _keep.Margin = new Thickness(0);
        _keyboardTargets.Add(_keep);
        AutomationProperties.SetName(_keep, UiText.Get("QuickAccess.KeepName"));
        AutomationProperties.SetHelpText(_keep, UiText.Get("Onboard_QuickKeep"));
        ShortToolTip(_keep);
        Grid.SetColumn(_keep, 1); receipt.Children.Add(_keep);
        _detail.SetResourceReference(TextBlock.FontSizeProperty, "FontSize.Caption");
        _detail.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");
        AutomationProperties.SetAutomationId(_detail, "QuickAccess.Detail");
        preview.MouseLeftButtonDown += (_, e) => BeginPreviewGesture(e.GetPosition(preview));
        preview.MouseLeftButtonUp += (_, e) => EndPreviewGesture(e.GetPosition(preview));
        preview.MouseMove += async (_, e) =>
        {
            Point p = e.GetPosition(preview);
            // There is no file to drag until the capture is saved.
            if (ReadyCapture is null || _running.Contains("Drag") || e.LeftButton != MouseButtonState.Pressed
                || !TryBeginPreviewDrag(p)) return;
            await DragPreviewAsync();
        };
        // Each action reads the bound capture when it runs; while there is none, its key does nothing.
        _actions["Copy"] = async () =>
        {
            if (ReadyCapture is { } bound) await RunAsync("Copy", bound.Copy, "QuickAccess.Copying", "QuickAccess.Copied");
        };
        _actions["Edit"] = () =>
        {
            if (ReadyCapture is not { } bound) return;
            ChoseLibraryEditOrPin = true;
            try { bound.Edit(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // The card stays with the reason, so the user can retry instead of losing it.
                ShowActionResult("Edit", UserFacingError.GetMessage(error) ?? FailureText("Edit"), FeedbackKind.ActionRequired);
                return;
            }
            RequestClose();
        };
        _actions["Pin"] = async () =>
        {
            if (ReadyCapture is { } bound)
            {
                ChoseLibraryEditOrPin = true;
                await RunAsync("Pin", async () => { await bound.Pin(); return true; }, "QuickAccess.Pinning", "QuickAccess.Pinned");
            }
        };
        _actions["Save"] = async () =>
        {
            if (ReadyCapture is { } bound) await RunAsync("Save", bound.Save, "QuickAccess.Saving", "QuickAccess.Saved");
        };
        _actions["CopyText"] = async () =>
        {
            if (ReadyCapture is not { } bound) return;
            await RunCoreAsync("CopyText", async () => DescribeTextOutcome(bound.CopyText is null
                ? new TextCaptureOutcome(TextCaptureStatus.Unavailable, null, 0) : await bound.CopyText()), "QuickAccess.CopyingText");
        };
        _actions["Close"] = RequestClose;
        _actions["Activate"] = () => ActivateForKeyboard();
        _actions["Library"] = () =>
        {
            if (ReadyCapture is not { } bound) return;
            ChoseLibraryEditOrPin = true;
            bound.Library();
            RequestClose();
        };
        _actions["Delete"] = async () =>
        {
            if (CanRun("Delete")) await RunCoreAsync("Delete", DeleteCaptureAsync, "QuickAccess.Deleting");
        };
        var actions = new QuickAccessActionPanel();
        int tabIndex = 0;
        foreach (string action in ActionOrder)
        {
            Button button = Button("QuickAccess." + action, _actions[action]);
            // Pinning beside the work is the card's main use, so the pin carries the emphasis.
            button.SetResourceReference(StyleProperty, action == "Pin" ? "Button.Primary" : "Button.Ghost");
            string key = ShortcutCatalog.Get(ShortcutScope.QuickAccess, action).Hint;
            button.ToolTip = AutomationProperties.GetName(button) + "  " + key;
            AutomationProperties.SetAcceleratorKey(button, key);
            ShortToolTip(button);
            _actionButtons[action] = button;
            actions.AddAction(button, Glyph(action == "CopyText" ? "Icon.Ocr" : "Icon." + action),
                UiText.Get(action == "CopyText" ? "QuickAccess.TextLabel" : "QuickAccess." + action));
            KeyboardNavigation.SetTabIndex(button, tabIndex++);
            if (action == "Pin")
            {
                button.SetResourceReference(FontWeightProperty, "FontWeight.Emphasis");
                button.Margin = new Thickness(0, 0, 8, 0);
            }
        }
        var more = _moreButton = Button("Common_More", () => OpenCardMenu(PlacementMode.Bottom));
        AutomationProperties.SetAutomationId(more, "QuickAccess.More");
        AutomationProperties.SetAcceleratorKey(more, ShortcutCatalog.Get(ShortcutScope.QuickAccess, "Menu").Hint);
        more.Content = Glyph("Icon.More");
        CommandButtonPresentation.Apply(more, compact: true);
        // Reserve the caption's measured width as well as the contrast border. A fixed 36-DIP
        // width can cut the final glyph of "Menu" when the high-contrast font is active.
        more.Height = more.MinWidth = more.MinHeight = 36;
        more.Margin = new Thickness(4, 0, 0, 0);
        more.Padding = new Thickness(2, 0, 2, 0);
        more.VerticalAlignment = VerticalAlignment.Top;
        more.SetResourceReference(StyleProperty, "Button.Ghost");
        more.ToolTip = UiText.Get("Common_More") + "  Menu / Shift+F10";
        ShortToolTip(more);
        var commandRow = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        commandRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        commandRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        commandRow.Children.Add(actions);
        Grid.SetColumn(more, 1);
        commandRow.Children.Add(more);
        panel.Children.Add(commandRow);
        panel.Children.Add(receipt);
        panel.Children.Add(_detail);
        KeyboardNavigation.SetTabIndex(more, 3);
        KeyboardNavigation.SetTabIndex(_keep, 4);
        KeyboardNavigation.SetTabIndex(close, 5);
        KeyboardNavigation.SetTabNavigation(panel, KeyboardNavigationMode.Cycle);
        _firstUseTip.SetResourceReference(TextBlock.FontSizeProperty, "FontSize.Caption");
        _firstUseTip.SetResourceReference(TextBlock.ForegroundProperty, "Text.Secondary");
        _firstCaptureTip = firstCaptureTip;
        _firstUseTip.Visibility = firstCaptureTip is null ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetHelpText(_firstUseTip, UiText.Get("Onboard_QuickCardTip"));
        panel.Children.Add(_firstUseTip);
        if (captureActions is null) SetCaptureActionsEnabled(false);
        if (copiedToClipboard is null)
        {
            // Interim: the screen reader hears only the copy's result (ReportInitialCopy).
            _copyPending = true;
            ShowStatus(UiText.Get("QuickAccess.Copying"), FeedbackKind.Progress, announce: false);
        }
        else if (captureActions is null && copiedToClipboard == false)
        {
            // Retried with C once the capture is saved.
            ShowActionResult("Copy", FailureText("Copy"), FeedbackKind.ActionRequired, captureResult: true);
        }
        else if (captureActions is null)
        {
            ShowStatus(UiText.Get("QuickAccess.Saving"), FeedbackKind.Progress);
        }
        else
        {
            ShowStatus(UiText.Get(copiedToClipboard == true ? "QuickAccess.Copied" : "QuickAccess.InitialSaved"), FeedbackKind.Confirmation);
        }
        _keyboardTargets.Remove(close);
        _keyboardTargets.Add(close);
        // The countdown is neutral; colour is kept for the result it reports.
        ControlLanguage.SetPreserveProgressPalette(_remaining, true);
        _remaining.SetResourceReference(BackgroundProperty, "Surface.Hover");
        _remaining.SetResourceReference(ForegroundProperty, "Border.Strong");
        _progressReveal.Tick += (_, _) => RevealProgress();
        _remaining.Margin = new Thickness(0, 6, 0, 0);
        panel.Children.Add(BuildRatingInvitation());
        panel.Children.Add(_remaining);
        // The corners of a notification card: the host's window corners (none on Windows 10).
        var surface = _surface = new Border { Child = panel, Margin = new Thickness(AllowsTransparency ? ShadowBand : 0),
            CornerRadius = AllowsTransparency ? ThemedShellPresenter.CardCorner : new CornerRadius(0),
            BorderThickness = new Thickness(1) };
        surface.SetResourceReference(Border.BackgroundProperty, "Surface.Floating");
        surface.SetResourceReference(Border.BorderBrushProperty, "Border.Subtle");
        if (AllowsTransparency) surface.SetResourceReference(EffectProperty, "Shadow.Card");
        Content = surface;
        InitializeCardMenu(excludeFromCapture);
        SetCaptureActionsEnabled(captureActions is not null);
        ConstrainToWorkArea(_targetMonitor);
        // The implicit Window style, which carries the shared entrance, does not reach a subclass.
        // A card receiving a flying capture replaces it with its own fade (PrepareLanding).
        FluidMotion.SetWindowEntrance(this, true);
        ShowActivationHint(registered: true);
        if (_keyboardRouter is not null)
        {
            _keyboardRouter.RegistrationChanged += RefreshSharedActivationHint;
            RefreshSharedActivationHint();
        }
        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            WindowStyleFacade.SetNoActivate(hwnd, true);
            // Native close fades can outlive the HWND and appear in the next screenshot.
            CaptureWindowExclusion.DisableTransitions(this);
            HwndSource.FromHwnd(hwnd)?.AddHook(NoActivateHook);
            if (excludeFromCapture) CaptureWindowExclusion.TryApply(this);
            MyCapture.App.Diagnostics.ResidentProbeWindowHook.SourceInitialized?.Invoke(this);
        };
        Loaded += (_, _) =>
        {
            PlaceFromEvent(_targetMonitor ?? MonitorEnumerator.GetFromCursor());
            _lastTick = Stopwatch.GetTimestamp();
            if (!IsKept) _timer.Start();
            UpdateActivationHotkey();
        };
        _timer.Tick += (_, _) =>
        {
            long now = Stopwatch.GetTimestamp();
            TimeSpan elapsed = Stopwatch.GetElapsedTime(_lastTick, now);
            _lastTick = now;
            Advance(elapsed, IsPointerOver || IsMouseCaptured || (_keyboardInteracting && IsKeyboardFocusWithin) || IsBusy);
        };
        SizeChanged += (_, _) => { if (IsLoaded && IsVisible && _placementMonitor is { } monitor) PlaceFromEvent(monitor); };
        Closed += (_, _) =>
        {
            _closed = true;
            // Whoever still holds a closed card (the app's last flight, an action's continuation)
            // must not keep its capture's record actions or its preview source alive through it.
            _preview.Source = null;
            _actionsReleased = _captureActions is not null;
            _captureActions = null;
            _timer.Stop(); _progressReveal.Stop();
            foreach (SuccessMark mark in _successMarks.Values) mark.Timer.Stop();
            if (_keyboardRouter is not null)
            {
                _keyboardRouter.RegistrationChanged -= RefreshSharedActivationHint;
                _keyboardRouter.Remove(this);
            }
            else UpdateActivationHotkey();
            _activationKey = null;
        };
        IsVisibleChanged += (_, _) => UpdateActivationHotkey();
        // The toggle's own checked fill shows the state; its word stays the same.
        _keep.Checked += (_, _) => { _timer.Stop(); UpdateActivationHotkey(); };
        _keep.Unchecked += (_, _) =>
        {
            if (IsVisible) { _lastTick = Stopwatch.GetTimestamp(); _timer.Start(); }
            UpdateActivationHotkey();
        };
        Point? cardDrag = null;
        Point cardOrigin = default;
        bool cardMoved = false;
        PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (!IsKeyboardEntryBackground(e.OriginalSource as DependencyObject)) return;
            cardDrag = PointToScreen(e.GetPosition(this));
            cardOrigin = new Point(Left, Top);
            cardMoved = false;
            CaptureMouse();
            e.Handled = true;
        };
        PreviewMouseMove += (_, e) =>
        {
            if (cardDrag is not Point start || e.LeftButton != MouseButtonState.Pressed) return;
            Point screen = PointToScreen(e.GetPosition(this));
            var dpi = VisualTreeHelper.GetDpi(this);
            Vector delta = screen - start;
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance * dpi.DpiScaleX
                && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance * dpi.DpiScaleY) return;
            Left = cardOrigin.X + delta.X / dpi.DpiScaleX;
            Top = cardOrigin.Y + delta.Y / dpi.DpiScaleY;
            cardMoved = true;
            e.Handled = true;
        };
        PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (cardDrag is null) return;
            cardDrag = null; ReleaseMouseCapture(); e.Handled = true;
            if (!cardMoved && !_keyboardAccess) ActivateForKeyboard();
        };
        LostMouseCapture += (_, _) => cardDrag = null;
        PreviewKeyDown += (_, e) =>
        {
            // A leaving card no longer acts on keys; they belong to the window under it.
            if (!_keyboardAccess || !IsKeyboardFocusWithin || FluidMotion.IsExiting(this)) return;
            _keyboardInteracting = true;
            e.Handled = HandleKeyDown(e, Keyboard.Modifiers);
        };
        Deactivated += (_, _) =>
        {
            _keyboardAccess = false;
            _keyboardInteracting = false;
            foreach (Control target in _keyboardTargets) target.Focusable = false;
            if (IsVisible) WindowStyleFacade.SetNoActivate(new WindowInteropHelper(this).Handle, true);
        };
    }

    private static void ShortToolTip(DependencyObject control)
    {
        ToolTipService.SetInitialShowDelay(control, 100);
        ToolTipService.SetBetweenShowDelay(control, 0);
        ToolTipService.SetShowOnDisabled(control, true);
    }

    private void UpdateActivationHotkey()
    {
        if (_keyboardRouter is not null)
        {
            _keyboardRouter.SetTarget(this, new WindowInteropHelper(this).Handle, CanActivateByHotkey,
                priority: 10, ActivateForKeyboard);
            RefreshSharedActivationHint();
            return;
        }
        if (!CanActivateByHotkey)
        {
            if (_activationRegistered) _activationKey?.Unregister(ActivationKeyId);
            _activationRegistered = false;
            return;
        }
        if (_activationRegistered) return;
        _activationKey ??= new NativeHotkeyRegistrar(new WindowInteropHelper(this).Handle);
        ShortcutDefinition activation = ShortcutCatalog.Get(ShortcutScope.QuickAccess, "Activate");
        _activationRegistered = _activationKey.TryRegister(ActivationKeyId,
            new Hotkey((HotkeyModifiers)activation.Modifiers, (uint)KeyInterop.VirtualKeyFromKey(activation.Key)), out _, out _);
        ShowActivationHint(_activationRegistered);
    }

    private void RefreshSharedActivationHint() => ShowActivationHint(_keyboardRouter?.IsRegisteredFor(this) == true);

    /// <summary>The tooltip and the first-use line name the card's key only while it is registered for this card.</summary>
    private void ShowActivationHint(bool registered)
    {
        ToolTip = UiText.Get(registered ? "Onboard_QuickCardTip" : "Onboard_QuickCardTipNoHotkey");
        if (_firstCaptureTip is null) return;
        string line = FirstUseLine(_firstCaptureTip, registered);
        if (line == _firstUseLine) return;
        _firstUseLine = line;
        KoreanWordWrap.Show(_firstUseTip, line);
        AutomationProperties.SetName(_firstUseTip, KoreanWordWrap.Strip(_firstUseTip.Text));
    }

    /// <summary>
    /// The first-use line: the capture tip, then how the card is worked from the keyboard. The key is
    /// the catalogue's activation key; without it the card is clicked first.
    /// </summary>
    internal static string FirstUseLine(string tip, bool activationKey)
    {
        string keys = activationKey
            ? UiText.Format("Onboard_QuickCardKeysTip", ShortcutCatalog.Get(ShortcutScope.QuickAccess, "Activate").Hint)
            : UiText.Get("Onboard_QuickCardTipNoHotkey");
        // When the line wraps, it breaks before the keyboard hint rather than inside it.
        return tip + " · " + keys.Replace(' ', ' ');
    }

    internal bool HandleShortcut(Key key, ModifierKeys modifiers) => ShortcutCatalog.Execute(ShortcutScope.QuickAccess, key, modifiers, _actions);

    internal static Key ResolveShortcutKey(KeyEventArgs e) =>
        ShortcutInput.Resolve(e.Key == Key.System ? e.SystemKey : e.Key, e.ImeProcessedKey, textInputFocused: false);

    internal bool HandleKeyDown(KeyEventArgs e, ModifierKeys modifiers)
    {
        Key key = ResolveShortcutKey(e);
        // Enter operates the focused control normally. At the primary command it pins, including
        // IME-resolved Enter, without adding a second WPF default-button invocation.
        if (key == Key.Enter && modifiers == ModifierKeys.None && _actionButtons["Pin"].IsKeyboardFocused)
        {
            if (_actionButtons["Pin"].IsEnabled) _actions["Pin"]();
            return true;
        }
        return HandleShortcut(key, modifiers);
    }

    internal void BeginPreviewGesture(Point position)
    {
        _dragStart = PreviewScreenPixel(position);
        DpiScale dpi = VisualTreeHelper.GetDpi(_preview);
        _dragDistance = new(SystemParameters.MinimumHorizontalDragDistance * dpi.DpiScaleX,
            SystemParameters.MinimumVerticalDragDistance * dpi.DpiScaleY);
        _dragArmed = true;
    }

    private Point PreviewScreenPixel(Point position)
    {
        // Mouse positions originate in device pixels. Undo the preview's full transform
        // before comparing them, so fractional DPI and layout offsets cannot lose a pixel.
        Point screen = _preview.PointToScreen(position);
        return new(Math.Round(screen.X), Math.Round(screen.Y));
    }

    private bool ExceedsPreviewDragThreshold(Point position)
    {
        Vector delta = PreviewScreenPixel(position) - _dragStart;
        return Math.Abs(delta.X) >= _dragDistance.X || Math.Abs(delta.Y) >= _dragDistance.Y;
    }

    internal bool TryBeginPreviewDrag(Point position)
    {
        if (!_dragArmed || !ExceedsPreviewDragThreshold(position)) return false;
        _dragArmed = false;
        return true;
    }

    // A click on the thumbnail keeps the external app in the foreground (4.0.2 contract,
    // HotfixUxSelfTest): the user pastes there next. Alt+Q or the card body enters keyboard mode.
    internal void EndPreviewGesture(Point position) => _dragArmed = false;

    /// <summary>
    /// Drags the capture's file out of the preview. A button released before the file was ready drops
    /// nothing: the card then says the file is ready and to drag again.
    /// </summary>
    internal Task DragPreviewAsync()
    {
        if (ReadyCapture is not { } bound) return Task.CompletedTask;
        return RunCoreAsync("Drag", async () => await bound.DragFileAsync(path =>
        {
            // The file is ready; the drag itself is the user's own gesture, not work to wait on.
            if (_running.Count == 1) EndProgressDisplay();
            return StartFileDrag(path);
        }) ? (UiText.Get("QuickAccess.Ready"), FeedbackKind.Confirmation)
            : (UiText.Get("QuickAccess.DragAgain"), FeedbackKind.Result), "QuickAccess.Preparing");
    }

    /// <summary>Drags a file from the preview, or answers false when the button is already up. Tests replace it.</summary>
    internal Func<string, bool> StartFileDrag { get => field ??= DragFromPreview; set; }

    private bool DragFromPreview(string path)
    {
        if (!IsVisible || Mouse.LeftButton != MouseButtonState.Pressed) return false;
        DragDrop.DoDragDrop(_preview, GalleryDragExportService.CreateFileDropData(path), DragDropEffects.Copy);
        return true;
    }

    /// <summary>A command glyph on the shared 20x20 grid: close and the five actions.</summary>
    private SymbolIcon Glyph(string key)
    {
        Geometry geometry = TryFindResource(key) as Geometry ?? Geometry.Parse("M4,4 H16 V16 H4 Z");
        SymbolIcon icon = SymbolIcon.Create(geometry, CommandButtonPresentation.IconSize);
        icon.VerticalAlignment = VerticalAlignment.Center;
        icon.SetResourceReference(SymbolIcon.StrokeProperty, "Text.Primary");
        return icon;
    }

    private IntPtr NoActivateHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_keyboardRouter?.MatchesMessage(hwnd, message, wParam) == true)
        {
            handled = true;
            _ = Dispatcher.BeginInvoke(new Action(() => _keyboardRouter.Activate()));
            return IntPtr.Zero;
        }
        if (message == 0x0312 && wParam.ToInt32() == ActivationKeyId && CanActivateByHotkey)
        {
            handled = true;
            _ = Dispatcher.BeginInvoke(new Action(() => { if (CanActivateByHotkey) ActivateForKeyboard(); }));
            return IntPtr.Zero;
        }
        if (message == 0x0021 && !_keyboardAccess) // WM_MOUSEACTIVATE
        {
            handled = true;
            return new IntPtr(3); // MA_NOACTIVATE: action clicks and drag keep the destination active.
        }
        // WM_SETTINGCHANGE for SPI_SETWORKAREA, or WM_DISPLAYCHANGE: the corner may have moved.
        if ((message == 0x001A && wParam == new IntPtr(0x002F)) || message == 0x007E)
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ReturnToCorner));
        return IntPtr.Zero;
    }

    /// <summary>
    /// The card waits in its corner again after the work area or the display around it changed: a
    /// taskbar shown, hidden or moved, a display added or removed, or a new scale. A card being
    /// dragged stays under the pointer.
    /// </summary>
    private void ReturnToCorner()
    {
        if (_closed || !IsLoaded || !IsVisible || IsMouseCaptured || FluidMotion.IsExiting(this)) return;
        PlaceFromEvent(MonitorOfWindow(new WindowInteropHelper(this).Handle));
    }

    internal bool ActivateForKeyboard()
    {
        if (!IsVisible || FluidMotion.IsExiting(this)) return false;
        KeyboardFocusCue.NotifyKeyboardInput(this);
        EnableKeyboardAccess();
        // Windows can report a refused foreground request after this thread has already
        // activated the card. Finish keyboard entry for that active window as well.
        if (!Activate() && !IsActive) return false;
        return _actionButtons["Pin"].IsEnabled ? _actionButtons["Pin"].Focus()
            : MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    private bool IsKeyboardEntryBackground(DependencyObject? source)
    {
        for (DependencyObject? current = source; current is not null && current != this;
            current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current))
        {
            if (current is ButtonBase || ReferenceEquals(current, _preview)) return false;
        }
        return source is not null;
    }

    private void EnableKeyboardAccess()
    {
        _keyboardAccess = true;
        _keyboardInteracting = true;
        WindowStyleFacade.SetNoActivate(new WindowInteropHelper(this).Handle, false);
        foreach (Control target in _keyboardTargets) target.Focusable = true;
    }

    internal void UpdatePreview(BitmapSource image)
    {
        _preview.Source = image;
        ReflowPreview();
        _dimensions.Text = $"{image.PixelWidth} × {image.PixelHeight}";
    }

    private void ReflowPreview()
    {
        if (_preview?.Source is not BitmapSource image || _previewSurface is null) return;
        // WPF image dimensions are DIPs and can carry arbitrary bitmap DPI metadata.
        // Limit the displayed physical pixels to twice the original pixel dimensions.
        double available = Math.Max(0, Width - WindowChrome);
        double maximumHeight = image.PixelHeight > image.PixelWidth ? 240 : 180;
        // Fit the image itself rather than a fixed landscape box. This is also the exact landing
        // rectangle for CaptureFlight; no letterbox region can be mistaken for captured material.
        double pixelScale = Math.Min(Math.Min(available / image.PixelWidth, maximumHeight / image.PixelHeight),
            Math.Min(2.0 / _previewDpi.DpiScaleX, 2.0 / _previewDpi.DpiScaleY));
        _preview.Width = image.PixelWidth * pixelScale;
        _preview.Height = image.PixelHeight * pixelScale;
        _previewSurface.Height = _preview.Height;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        _previewDpi = newDpi;
        // Resizing after a monitor move must use that monitor rather than snap back
        // through the SizeChanged placement handler to the previous monitor.
        if (IsLoaded && IsVisible)
            _placementMonitor = MonitorOfWindow(new WindowInteropHelper(this).Handle);
        ConstrainToWorkArea(_placementMonitor ?? _targetMonitor);
        base.OnDpiChanged(oldDpi, newDpi);
        // Windows scales the card from its top-left corner; once resized it goes back to its own.
        // Placing it again after a move of its own would only raise it over a capture flying in.
        if (IsLoaded && IsVisible && !_placing) _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ReturnToCorner));
    }

    internal void DismissForCapture(Action foregroundDismissed)
    {
        if (!IsVisible) return;
        // The next capture must not photograph the card, so it goes at once, even mid-exit.
        CloseNow();
        foregroundDismissed();
    }

    /// <summary>
    /// Closes the card as the user asked (Esc, close, Edit, Library, or the countdown ending): its
    /// countdown and activation key stop at once, and only its pixels fade down over 83 ms
    /// (<see cref="FluidMotion.BeginExit"/>); it closes at once when motion is off.
    /// </summary>
    internal void RequestClose()
    {
        if (_closed || FluidMotion.IsExiting(this)) return;
        _timer.Stop();
        _progressReveal.Stop();
        if (_landing)
        {
            // The card leaves with its preview, and the flight ends (CaptureFlight watches for the
            // exit). A card that has not started to fade in stays clear while it leaves.
            _landing = false;
            _preview.Opacity = 1;
        }
        FluidMotion.BeginExit(this, ExitMotion.FadeDown, () => { if (!_closed) Close(); });
        UpdateActivationHotkey();
    }

    /// <summary>Closes at once, finishing an exit in progress: a newer card or a capture replaces this one.</summary>
    internal void CloseNow()
    {
        if (_closed) return;
        WasReplaced = true;
        if (FluidMotion.IsExiting(this)) FluidMotion.CompleteExit(this);
        else Close();
    }

    /// <summary>
    /// Prepares the card, before it is shown, to receive a capture flying into its preview
    /// (<see cref="CaptureFlight"/>): no shared entrance; the card stays clear until the flight
    /// starts (<see cref="BeginLandingFade"/>) and the preview until the image lands
    /// (<see cref="RevealPreview"/>). The card takes input and counts down meanwhile.
    /// </summary>
    internal void PrepareLanding()
    {
        if (IsVisible) return;
        _landing = true;
        _landingFadeStarted = false;
        FluidMotion.SetWindowEntrance(this, false);
        _surface.Opacity = 0;
        _preview.Opacity = 0;
    }

    /// <summary>The landing card fades in, opacity only, over the 83 ms token; at once when motion is off.</summary>
    internal void BeginLandingFade()
    {
        if (!_landing || _landingFadeStarted) return;
        _landingFadeStarted = true;
        _surface.BeginAnimation(OpacityProperty, null);
        _surface.Opacity = 1;
        if (!FluidMotion.AnimationsEnabled || !IsVisible) return;
        var fade = new DoubleAnimation(0, 1, LandingFadeDuration)
        {
            EasingFunction = FluidMotion.SoftLandingEasing,
            FillBehavior = FillBehavior.Stop,
        };
        _surface.BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>The flying image has landed: the card's own preview takes its place.</summary>
    internal void RevealPreview() => _preview.Opacity = 1;

    /// <summary>
    /// Ends a landing: the preview shows at once. A card whose flight never started enters with
    /// the shared entrance instead, like any other floating window.
    /// </summary>
    internal void CompleteLanding()
    {
        if (!_landing) return;
        _landing = false;
        _preview.Opacity = 1;
        if (_landingFadeStarted) return;
        _landingFadeStarted = true;
        _surface.BeginAnimation(OpacityProperty, null);
        _surface.Opacity = 1;
        FluidMotion.SetWindowEntrance(this, true);
    }

    /// <summary>Whether the card is receiving a flying capture.</summary>
    internal bool IsLanding => _landing;

    /// <summary>
    /// Where the preview image is drawn, in virtual-desktop physical pixels; null while the card
    /// is not on screen.
    /// </summary>
    internal Rect? PreviewScreenBounds
    {
        get
        {
            if (!IsVisible || _preview.ActualWidth <= 0 || _preview.ActualHeight <= 0
                || PresentationSource.FromVisual(_preview) is null) return null;
            try
            {
                // The pixel-aspect Image draws its source over exactly its render size.
                Point topLeft = _preview.PointToScreen(new Point(0, 0));
                Point bottomRight = _preview.PointToScreen(new Point(_preview.ActualWidth, _preview.ActualHeight));
                return new Rect(topLeft, bottomRight);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
    }

    /// <summary>The first placement from the card's own events that missed its bounds; null when none did.</summary>
    internal Exception? PlacementMiss { get; private set; }

    /// <summary>Told once per card about <see cref="PlacementMiss"/>; the owner writes it to the log.</summary>
    internal Action<Exception>? PlacementMissed { get; set; }

    /// <summary>
    /// Places the card from its Loaded and SizeChanged events, and from a work-area, display or scale
    /// change that sends it back to its corner. <see cref="PlaceOnMonitor"/> reads the
    /// bounds back and throws when they are not the ones it asked for, which happens when the window's
    /// scale is not the monitor's: a display whose scale changed while the card was up, or a monitor
    /// description that no longer matches a display. Thrown from an event, that would reach the
    /// application's error window over a card that is on screen and usable. The card stays where
    /// Windows put it, and the first miss is kept and reported.
    /// </summary>
    private void PlaceFromEvent(MonitorInfo monitor)
    {
        try { PlaceOnMonitor(monitor); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            if (PlacementMiss is not null) return;
            PlacementMiss = error;
            PlacementMissed?.Invoke(error);
        }
    }

    /// <summary>
    /// The visible card, without its shadow band, in virtual-desktop physical pixels while it is
    /// open; null otherwise. A notification shown meanwhile stacks above it in the shared corner.
    /// </summary>
    internal RectD? OpenSurfaceBounds
    {
        get
        {
            if (!IsOpen || _surface.ActualWidth <= 0 || _surface.ActualHeight <= 0
                || PresentationSource.FromVisual(_surface) is null || VisualTreeHelper.GetParent(_surface) is not Visual parent) return null;
            try
            {
                // From the surface's layout box: the entrance settles it with a render transform, and
                // a notification placed meanwhile goes where the card comes to rest.
                Point origin = (Point)VisualTreeHelper.GetOffset(_surface);
                Point topLeft = parent.PointToScreen(origin);
                Point bottomRight = parent.PointToScreen(new Point(origin.X + _surface.ActualWidth, origin.Y + _surface.ActualHeight));
                return new RectD(topLeft.X, topLeft.Y, bottomRight.X - topLeft.X, bottomRight.Y - topLeft.Y);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
    }

    internal void PlaceOnMonitor(MonitorInfo monitor)
    {
        _placementMonitor = monitor;
        _previewDpi = new DpiScale(monitor.ScaleFactor, monitor.ScaleFactor);
        ConstrainToWorkArea(monitor);
        Rect position = Position(monitor.WorkArea, monitor.ScaleFactor, ActualWidth, ActualHeight,
            AllowsTransparency ? ShadowBand : 0);
        _placing = true;
        try
        {
            PhysicalWindowPositioner.PlaceTopmostWithoutActivation(new WindowInteropHelper(this).Handle,
                new RectD(position.Left * monitor.ScaleFactor, position.Top * monitor.ScaleFactor,
                    position.Width * monitor.ScaleFactor, position.Height * monitor.ScaleFactor));
        }
        finally
        {
            _placing = false;
        }

        Placed?.Invoke();
    }

    /// <summary>The action row owns the minimum width; a smaller work area takes precedence.</summary>
    internal void ConstrainToWorkArea(MonitorInfo? monitor)
    {
        double minimum = QuickAccessActionPanel.MinimumDefaultTextWidth + WindowChrome;
        double workWidth = monitor is null ? double.PositiveInfinity : monitor.WorkArea.Width / monitor.ScaleFactor;
        MinWidth = Math.Min(minimum, workWidth);
        MaxWidth = workWidth;
        MaxHeight = monitor is null ? double.PositiveInfinity : monitor.WorkArea.Height / monitor.ScaleFactor;
        Width = MinWidth;
        ReflowPreview();
    }

    /// <summary>
    /// Where the card waits on a monitor: in the bottom-right corner of the work area, above the
    /// taskbar's notification area, its visible card where the shell's notifications put theirs
    /// (<see cref="ThemedShellPresenter.NotificationBounds"/>), wherever the capture was taken.
    /// <paramref name="shadowBand"/> is the clear band around the visible card: <see cref="ShadowBand"/>
    /// on a layered card, the notification's own, and 0 on an opaque one. The window stays inside the
    /// work area, so a card as large as the work area keeps its top-left edges inside it.
    /// </summary>
    internal static Rect Position(RectD work, double scale, double width, double height, double shadowBand = ShadowBand)
    {
        double left = work.Left / scale, top = work.Top / scale, right = work.Right / scale, bottom = work.Bottom / scale;
        width = Math.Min(width, right - left);
        height = Math.Min(height, bottom - top);
        Rect corner = ThemedShellPresenter.NotificationBounds(work, scale, width, height, shadowBand);
        return new Rect(Math.Max(left, corner.X), Math.Max(top, corner.Y), width, height);
    }

    internal void Advance(TimeSpan time, bool interacting)
    {
        // A failure keeps the card until the user closes it or a retry succeeds.
        if (IsKept || interacting || IsHeldForFailure || _ratingRequestRunning || _cardMenu?.IsOpen == true) return;
        // The countdown runs from the moment the card shows, but a card still waiting for its saved
        // capture or for the copy's result stays at the end of it until they arrive (BindCapture,
        // ReportInitialCopy), which leave at least the hold after a result.
        _elapsed = IsAwaitingCapture ? Min(_elapsed + time, Lifetime) : _elapsed + time;
        // Glide to the new value over the interval just counted, so the bar shrinks continuously
        // and stops where it is when the countdown pauses.
        UpdateRemaining(time, null);
        if (_elapsed >= Lifetime && !IsAwaitingCapture) RequestClose();
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    /// <summary>
    /// The capture shown first has been saved: its actions become available, with at least
    /// <see cref="FeedbackTiming.HoldAfterResult"/> left to use them.
    /// </summary>
    internal void BindCapture(QuickAccessCardActions actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        if (!IsPending || _closed) return;
        _captureActions = actions;
        SetCaptureActionsEnabled(true);
        if (!_copyPending && !IsHeldForFailure)
            ShowStatus(UiText.Get(_keptNewerCopy ? "QuickAccess.CopyKept"
                    : _initialCopied == true ? "QuickAccess.Copied" : "QuickAccess.InitialSaved"),
                _keptNewerCopy ? FeedbackKind.Result : FeedbackKind.Confirmation, announce: false);
        KeepAtLeastTheHoldAfterResult();
    }

    /// <summary>
    /// The automatic copy that was still running when the card showed has finished: 복사 중… becomes
    /// 복사됨, or the copy failure to retry with C. Only this result is announced. A failure the card
    /// already holds keeps its line; the result is then announced only.
    /// </summary>
    internal void ReportInitialCopy(bool copied)
    {
        if (!_copyPending || _closed) return;
        _copyPending = false;
        _initialCopied = copied;
        // A success also refills the countdown to at least the hold after a result (ShowStatus).
        if (copied) ShowActionResult("Copy", UiText.Get("QuickAccess.Copied"), FeedbackKind.Confirmation);
        else ShowActionResult("Copy", FailureText("Copy"), FeedbackKind.ActionRequired, captureResult: true);
        if (copied) ShowSavingWhilePending();
    }

    /// <summary>The copy failed before a card for a saved capture showed: its first line says so, with the retry.</summary>
    internal void ReportFailedCopy()
    {
        if (!_closed) ShowActionResult("Copy", FailureText("Copy"), FeedbackKind.ActionRequired, captureResult: true);
    }

    /// <summary>
    /// The automatic copy found something copied after the capture and left it on the clipboard. Nothing
    /// failed: the line says what was kept, the card closes as usual, and C still copies this capture.
    /// </summary>
    internal void ReportKeptCopy()
    {
        if (_closed) return;
        _copyPending = false;
        _initialCopied = false;
        _keptNewerCopy = true;
        ShowActionResult("Copy", UiText.Get("QuickAccess.CopyKept"), FeedbackKind.Result);
        ShowSavingWhilePending();
    }

    private void ShowSavingWhilePending()
    {
        if (IsPending && !IsHeldForFailure)
            ShowStatus(UiText.Get("QuickAccess.Saving"), FeedbackKind.Progress, announce: false);
    }

    /// <summary>
    /// The capture shown first could not be saved: the card stays (a failure) with
    /// <paramref name="title"/> on its status line and the reason under it, and its actions stay
    /// unavailable. Both are announced.
    /// </summary>
    internal void ShowCaptureFailure(string title, string detail)
    {
        if (!IsPending || _closed) return;
        _captureFailed = true;
        // The tip names an action the card no longer offers.
        _firstUseTip.Visibility = Visibility.Collapsed;
        KoreanWordWrap.Show(_detail, detail);
        _detail.ToolTip = detail;
        AutomationProperties.SetName(_detail, detail);
        _detail.Visibility = string.IsNullOrWhiteSpace(detail) ? Visibility.Collapsed : Visibility.Visible;
        ShowActionResult(CaptureFailureAction, title, FeedbackKind.ActionRequired,
            spoken: string.IsNullOrWhiteSpace(detail) ? title : title + " " + detail, captureResult: true);
    }

    private void KeepAtLeastTheHoldAfterResult()
    {
        TimeSpan hold = Lifetime - FeedbackTiming.HoldAfterResult;
        if (_elapsed <= hold) return;
        _elapsed = hold;
        // A refilled bar rises over the shared 167 ms token instead of jumping.
        UpdateRemaining(FluidMotion.NormalDuration.TimeSpan, FluidMotion.StandardEasing);
    }

    // The bound capture, unless it is being deleted: no other action may start on it then.
    private QuickAccessCardActions? ReadyCapture => _running.Contains("Delete") ? null : _captureActions;

    /// <summary>An action waits for its own work only; deleting waits for everything the card still does.</summary>
    private bool CanRun(string action) => ReadyCapture is { } bound && !_running.Contains(action)
        && (action != "Delete" || (bound.Delete is not null && !IsBusy));

    private void SetCaptureActionsEnabled(bool enabled)
    {
        foreach (Button button in _actionButtons.Values) button.IsEnabled = enabled;
        UpdateMenuActions();
    }

    private void UpdateMenuActions()
    {
        if (_cardMenu is null) return;
        foreach (MenuItem item in _cardMenu.Items.OfType<MenuItem>()) item.IsEnabled = CanRun((string)item.Tag);
    }

    private async Task<(string Message, FeedbackKind Kind)> DeleteCaptureAsync()
    {
        SetCaptureActionsEnabled(false);
        CaptureDeletionResult result = CaptureDeletionResult.InUse;
        DeletesCapture = true;
        try { result = await _captureActions!.Delete!(); }
        finally { DeletesCapture = result == CaptureDeletionResult.Deleted; }
        switch (result)
        {
            case CaptureDeletionResult.InUse:
                return (WithRetry(UiText.Format("QuickAccess.DeleteInUse", ShortcutCatalog.Get(ShortcutScope.QuickAccess, "Delete").Hint)),
                    FeedbackKind.ActionRequired);
            case CaptureDeletionResult.RecycleBinUnavailable:
                return (LibraryPermanentDeletion.KeptStatus(1), FeedbackKind.ActionRequired);
        }

        // The card goes with its capture; the notification that offers Undo answers from here.
        _actionsReleased = true;
        _captureActions = null;
        RequestClose();
        return (string.Empty, FeedbackKind.Echo);
    }

    /// <summary>
    /// Shows the remaining time on the bar. With motion it glides there over <paramref name="glide"/>
    /// (linear when <paramref name="easing"/> is null); otherwise, while the card is hidden or the
    /// bar is indeterminate, it steps. The bar's base value is always the exact remaining time.
    /// </summary>
    private void UpdateRemaining(TimeSpan glide = default, IEasingFunction? easing = null)
    {
        double value = Math.Max(0, 100 * (1 - _elapsed.TotalSeconds / Lifetime.TotalSeconds));
        double from = _remaining.Value;
        _remaining.BeginAnimation(RangeBase.ValueProperty, null);
        _remaining.Value = value;
        if (glide <= TimeSpan.Zero || from == value || !FluidMotion.AnimationsEnabled || !IsVisible
            || _remaining.IsIndeterminate) return;
        var slide = new DoubleAnimation(from, value, new Duration(glide))
        {
            EasingFunction = easing,
            FillBehavior = FillBehavior.Stop,
        };
        _remaining.BeginAnimation(RangeBase.ValueProperty, slide, HandoffBehavior.SnapshotAndReplace);
    }

    private Button Button(string key, Action action)
    {
        // Every caller supplies the final content and applies the compact presentation.
        var button = new Button { Focusable = false };
        _keyboardTargets.Add(button);
        AutomationProperties.SetAutomationId(button, key);
        AutomationProperties.SetName(button, UiText.Get(key));
        button.Click += (_, _) => action();
        return button;
    }

    /// <summary>
    /// Runs one card action. Its button is disabled and the status says what is happening at
    /// once; work that outlasts <see cref="FeedbackTiming.ProgressRevealDelay"/> also runs the
    /// progress indicator. Other actions stay usable: each renders its own copy of the image.
    /// </summary>
    internal Task RunAsync(string action, Func<Task<bool>> work, string progress, string success) =>
        RunCoreAsync(action, async () => await work()
            ? (UiText.Get(success), FeedbackKind.Confirmation)
            : (FailureText(action), FeedbackKind.ActionRequired), progress);

    /// <summary>The card's actions, left to right.</summary>
    internal static IReadOnlyList<string> ActionOrder { get; } = ["Pin", "Edit", "Copy"];

    internal static IReadOnlyList<string> MenuActionOrder { get; } = ["Pin", "Edit", "Copy", "Save", "CopyText", "Library"];

    /// <summary>Test hook: the action buttons, left to right.</summary>
    internal IReadOnlyList<Button> ActionButtonsForTest => ActionOrder.Select(action => _actionButtons[action]).ToArray();

    /// <summary>Test hook: the toggle that keeps the card open.</summary>
    internal ToggleButton KeepToggleForTest => _keep;

    internal MenuItem LibraryMenuItemForTest => CardMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Tag, "Library"));
    internal IReadOnlyList<Control> CaptureActionControlsForTest => [.. ActionButtonsForTest, .. CardMenu.Items.OfType<MenuItem>()];
    internal Button MoreButtonForTest => _moreButton;
    internal Button CloseButtonForTest => _closeButton;

    /// <summary>Test hook: the reason under the status line when the capture could not be saved.</summary>
    internal (string Text, bool Visible) DetailForTest => (KoreanWordWrap.Strip(_detail.Text), _detail.Visibility == Visibility.Visible);

    /// <summary>
    /// What failed and how to try again: the action's own key, or another drag for the preview.
    /// </summary>
    internal static string FailureText(string action)
    {
        string text = action == "Drag"
            ? UiText.Get("QuickAccess.DragFailed")
            : UiText.Format($"QuickAccess.{action}Failed", ShortcutCatalog.Get(ShortcutScope.QuickAccess, action).Hint);
        return WithRetry(text);
    }

    // When the line wraps, it breaks before the retry hint rather than inside it.
    private static string WithRetry(string text)
    {
        int hint = text.LastIndexOf(" · ", StringComparison.Ordinal);
        return hint < 0 ? text : text[..(hint + 3)] + text[(hint + 3)..].Replace(' ', ' ');
    }

    /// <summary>
    /// The card's line for a text copy: copied, nothing to copy (retrying would not change that),
    /// or a failure to retry with the key.
    /// </summary>
    internal static (string Message, FeedbackKind Kind) DescribeTextOutcome(TextCaptureOutcome outcome) => outcome.Status switch
    {
        TextCaptureStatus.Copied => (UiText.Get("QuickAccess.TextCopied"), FeedbackKind.Confirmation),
        TextCaptureStatus.NoText => (UiText.Get("TextCapture_NoText"), FeedbackKind.Warning),
        TextCaptureStatus.Unavailable => (string.IsNullOrWhiteSpace(outcome.Result?.Message)
            ? UiText.Get("TextCapture_Unavailable") : outcome.Result.Message, FeedbackKind.Warning),
        _ => (FailureText("CopyText"), FeedbackKind.ActionRequired),
    };

    private async Task RunCoreAsync(string action, Func<Task<(string Message, FeedbackKind Kind)>> work, string progress)
    {
        if (!_running.Add(action)) return;
        Button? button = _actionButtons.GetValueOrDefault(action);
        MenuItem? menuItem = _cardMenu?.Items.OfType<MenuItem>().FirstOrDefault(item => Equals(item.Tag, action));
        Control? control = (Control?)button ?? menuItem;
        bool refocus = control?.IsKeyboardFocused == true;
        if (button is not null) button.IsEnabled = false;
        // The previous result no longer stands while the action runs again.
        if (control is not null) HideSuccessCheck(control);
        UpdateMenuActions();
        if (!IsHeldForFailure) ShowStatus(UiText.Get(progress), FeedbackKind.Progress);
        if (_running.Count == 1) _progressReveal.Start();
        string message;
        FeedbackKind kind;
        try
        {
            (message, kind) = await work();
        }
        catch (Exception error)
        {
            (message, kind) = (UserFacingError.GetMessage(error) ?? FailureText(action), FeedbackKind.ActionRequired);
        }
        finally
        {
            _running.Remove(action);
            if (action == "Delete") SetCaptureActionsEnabled(_captureActions is not null);
            else if (button is not null) button.IsEnabled = true;
            UpdateMenuActions();
            if (_running.Count == 0) EndProgressDisplay();
        }

        if (refocus && IsActive) control!.Focus();
        ShowActionResult(action, message, kind, control);
    }

    /// <param name="captureResult">The result of the capture's own save or copy, not of an action on the card.</param>
    private void ShowActionResult(string action, string message, FeedbackKind kind, Control? button = null, string? spoken = null,
        bool captureResult = false)
    {
        bool failed = FeedbackTiming.StaysUntilDismissed(kind);
        // An error never shows next to the rating invitation: any failure the card holds, the capture's
        // own or an action's, takes the invitation off this card. Only the capture's own failure gives
        // its showing back (QuickAccessWindow.StoreRating.cs).
        if (failed) HideRatingInvitationForFailure(captureFailed: captureResult);
        bool resolved = false;
        if (failed || kind == FeedbackKind.Confirmation)
            resolved = _failures.RemoveAll(failure => failure.Action == action) > 0;
        if (failed) _failures.Add((action, message));

        // Only a successful retry of the failed action can release its failure. Other
        // results are announced without replacing the retry instruction on the card.
        if (IsHeldForFailure && !failed)
        {
            if (resolved) ShowStatus(_failures[^1].Message, FeedbackKind.ActionRequired);
            Announce(spoken ?? message, kind);
            return;
        }
        ShowStatus(message, kind, spoken: spoken);
        if (kind == FeedbackKind.Confirmation && !_closed) ConfirmSuccess(button);
    }

    /// <summary>
    /// Marks a success the card may already have been showing (feel bench 2-B): the status check
    /// redraws over 167 ms, the status text briefly takes the success colour, and the pressed
    /// action's icon becomes a check for <see cref="SuccessCheckTime"/>. The check on the action is
    /// state and shows without motion too; the redraw and the colour are motion only.
    /// </summary>
    private void ConfirmSuccess(Control? button)
    {
        bool animate = FluidMotion.AnimationsEnabled && IsVisible;
        if (animate && _statusGlyph.Data is { } check)
        {
            StrokeDrawMotion.Play(_statusGlyph, check, CheckDrawDuration);
            TintStatusText();
        }
        if (button is not null) ShowSuccessCheck(button);
    }

    private void TintStatusText()
    {
        if (TryFindResource("Text.Success") is not SolidColorBrush success
            || TryFindResource("Text.Primary") is not SolidColorBrush rest) return;
        var tint = new SolidColorBrush(success.Color);
        var fade = new ColorAnimation(success.Color, rest.Color, SuccessTintFade)
        {
            BeginTime = SuccessTintHold,
            EasingFunction = FluidMotion.SoftLandingEasing,
        };
        fade.Completed += (_, _) =>
        {
            // A newer status has already replaced the tint with its own colour.
            if (ReferenceEquals(_status.Foreground, tint)) _status.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");
        };
        _status.Foreground = tint;
        tint.BeginAnimation(SolidColorBrush.ColorProperty, fade);
    }

    /// <summary>The pressed action's icon becomes a check, or keeps it for another full period.</summary>
    private void ShowSuccessCheck(Control button)
    {
        if (ActionIcon(button) is not { } icon) return;
        if (!_successMarks.TryGetValue(button, out SuccessMark? mark))
        {
            mark = new SuccessMark(new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = SuccessCheckTime });
            mark.Timer.Tick += (_, _) => HideSuccessCheck(button);
            _successMarks[button] = mark;
        }
        mark.Timer.Stop();
        mark.Timer.Start();
        if (mark.Original is not null) return;
        mark.Original = icon.Data;
        Crossfade(icon, mark.Original);
        icon.Data = TryFindResource("Icon.Check") as Geometry ?? CheckGlyph;
        icon.SetResourceReference(SymbolIcon.StrokeProperty, "State.Success");
    }

    /// <summary>The action's own icon returns.</summary>
    private void HideSuccessCheck(Control button)
    {
        if (!_successMarks.TryGetValue(button, out SuccessMark? mark)) return;
        mark.Timer.Stop();
        if (mark.Original is not { } original) return;
        mark.Original = null;
        if (ActionIcon(button) is not { } icon) return;
        if (!_closed) Crossfade(icon, icon.Data);
        icon.Data = original;
        icon.SetBinding(SymbolIcon.StrokeProperty,
            new System.Windows.Data.Binding(nameof(Control.Foreground)) { Source = button });
    }

    /// <summary>
    /// Crossfades an action icon over 83 ms from <paramref name="leaving"/>, drawn by a short-lived
    /// copy on top, to whatever the icon shows next. Nothing moves when motion is off or the card
    /// is not on screen; the copy shares the icon's transforms, so Alt feedback keeps both aligned.
    /// </summary>
    private void Crossfade(SymbolIcon icon, Geometry? leaving)
    {
        if (!FluidMotion.AnimationsEnabled || !IsVisible || leaving is null || icon.Parent is not Grid face) return;
        var ghost = new SymbolIcon
        {
            Data = leaving, Size = icon.Size, StrokeThickness = icon.StrokeThickness, Margin = icon.Margin,
            HorizontalAlignment = icon.HorizontalAlignment, VerticalAlignment = icon.VerticalAlignment,
            RenderTransform = icon.RenderTransform, RenderTransformOrigin = icon.RenderTransformOrigin,
            IsHitTestVisible = false, Focusable = false,
        };
        ghost.Stroke = icon.Stroke;
        Grid.SetRow(ghost, Grid.GetRow(icon));
        Grid.SetColumn(ghost, Grid.GetColumn(icon));
        face.Children.Add(ghost);
        var fadeOut = new DoubleAnimation(1, 0, FluidMotion.FastDuration) { EasingFunction = FluidMotion.StandardEasing };
        fadeOut.Completed += (_, _) => face.Children.Remove(ghost);
        ghost.BeginAnimation(OpacityProperty, fadeOut);
        icon.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, FluidMotion.FastDuration)
        {
            EasingFunction = FluidMotion.StandardEasing,
            FillBehavior = FillBehavior.Stop,
        });
    }

    /// <summary>The symbol on an icon action's face, inside the shortcut caption layout once loaded.</summary>
    private static SymbolIcon? ActionIcon(Control control) => (control switch
    {
        Button button => button.Content,
        MenuItem item => item.Icon,
        _ => null,
    }) switch
    {
        SymbolIcon icon => icon,
        Grid { Name: "CommandButtonFace", Children.Count: > 0 } face => face.Children[0] switch
        {
            SymbolIcon icon => icon,
            StackPanel when control is Button button => QuickAccessActionPanel.IconOf(button),
            _ => null,
        },
        Grid face => face.Children.OfType<SymbolIcon>().FirstOrDefault(),
        _ => null,
    };

    // Symbols.xaml Icon.Check, for a card whose theme resources are not loaded.
    private static readonly Geometry CheckGlyph = Frozen(Geometry.Parse("M3.75,10.25 L8.15,14.65 L16.25,5.35"));

    /// <summary>An action whose icon shows a check, with the icon it replaced.</summary>
    private sealed class SuccessMark(DispatcherTimer timer)
    {
        internal DispatcherTimer Timer { get; } = timer;

        internal Geometry? Original { get; set; }
    }

    /// <summary>Test hook: whether the action's icon shows the success check.</summary>
    internal bool ShowsSuccessCheckForTest(string action)
    {
        Control? control = (Control?)_actionButtons.GetValueOrDefault(action)
            ?? _cardMenu?.Items.OfType<MenuItem>().FirstOrDefault(item => Equals(item.Tag, action));
        return control is not null && _successMarks.TryGetValue(control, out SuccessMark? mark) && mark.Original is not null;
    }

    /// <summary>Test hook: the success check period ends now for every action.</summary>
    internal void ElapseSuccessCheckForTest()
    {
        foreach (Control button in _successMarks.Keys.ToArray()) HideSuccessCheck(button);
    }

    /// <summary>Test hook: the status glyph, its outline drawing in after a success.</summary>
    internal SymbolIcon StatusGlyphForTest => _statusGlyph;

    /// <summary>Test hook: the status text's brush, briefly the success colour after a success.</summary>
    internal Brush StatusForegroundForTest => _status.Foreground;

    /// <summary>Test hook: the countdown bar.</summary>
    internal ProgressBar RemainingBarForTest => _remaining;

    /// <summary>Test hook: the card's surface, which the entrance, landing and exit fade.</summary>
    internal Border SurfaceForTest => _surface;

    /// <summary>Test hook: the preview image, hidden while a capture flies into it.</summary>
    internal Image PreviewForTest => _preview;

    /// <summary>
    /// Shows the status line. A success keeps the card for at least
    /// <see cref="FeedbackTiming.HoldAfterResult"/>; a failure keeps it until it is closed.
    /// </summary>
    /// <param name="announce">False for an interim line the screen reader should not read.</param>
    /// <param name="spoken">What the screen reader reads instead of <paramref name="text"/>.</param>
    private void ShowStatus(string text, FeedbackKind kind, bool announce = true, string? spoken = null)
    {
        _statusKind = kind;
        StrokeDrawMotion.Stop(_statusGlyph);
        KoreanWordWrap.SetText(_status, text);
        _status.ToolTip = text;
        bool failed = FeedbackTiming.StaysUntilDismissed(kind);
        _status.SetResourceReference(TextBlock.ForegroundProperty, failed ? "State.Danger" : kind == FeedbackKind.Progress ? "Text.Secondary" : "Text.Primary");
        _statusGlyph.Data = kind switch
        {
            FeedbackKind.Confirmation => TryFindResource("Icon.Check") as Geometry,
            FeedbackKind.ActionRequired => FailureGlyph,
            _ => null,
        };
        _statusGlyph.SetResourceReference(SymbolIcon.StrokeProperty, failed ? "State.Danger" : "State.Success");
        _statusGlyph.Visibility = _statusGlyph.Data is null ? Visibility.Collapsed : Visibility.Visible;
        _statusRow.Visibility = Visibility.Visible;
        if (kind != FeedbackKind.Progress)
        {
            // While held, the countdown bar would promise a close that is not coming.
            _remaining.Visibility = IsHeldForFailure && !IsBusy ? Visibility.Hidden : Visibility.Visible;
            if (!failed)
            {
                TimeSpan hold = Lifetime - FeedbackTiming.HoldAfterResult;
                if (_elapsed > hold) _elapsed = hold;
                // A refilled bar rises over the shared 167 ms token instead of jumping.
                UpdateRemaining(FluidMotion.NormalDuration.TimeSpan, FluidMotion.StandardEasing);
            }
        }

        if (announce) Announce(spoken ?? text, kind);
    }

    /// <summary>Asks screen readers to read a status once; a newer one replaces an unread older one.</summary>
    private void Announce(string message, FeedbackKind kind)
    {
        LastAnnouncementForTest = message;
        FeedbackTiming.Announce(_status, message, kind, "MyCapture.QuickAccess.Status");
    }

    /// <summary>Test hook: the last status the card asked screen readers to read.</summary>
    internal string? LastAnnouncementForTest { get; private set; }

    // A circled exclamation mark in the 20-unit icon grid; frozen, because cards live on any UI thread.
    private static readonly Geometry FailureGlyph = Frozen(Geometry.Parse("M10,2.5 A7.5,7.5 0 1 1 9.99,2.5 Z M10,6.2 V10.8 M10,13.6 V13.7"));

    private static Geometry Frozen(Geometry geometry)
    {
        geometry.Freeze();
        return geometry;
    }

    private void RevealProgress()
    {
        _progressReveal.Stop();
        if (!IsBusy) return;
        // Reduced motion keeps a steady neutral bar; the status text already says what is running.
        _progressShown = true;
        _remaining.Visibility = Visibility.Visible;
        _remaining.BeginAnimation(RangeBase.ValueProperty, null);
        _remaining.SetResourceReference(ForegroundProperty, "Border.Strong");
        _remaining.IsIndeterminate = FluidMotion.AnimationsEnabled;
        if (!FluidMotion.AnimationsEnabled) _remaining.Value = 100;
    }

    private void EndProgressDisplay()
    {
        _progressReveal.Stop();
        _progressShown = false;
        _remaining.IsIndeterminate = false;
        _remaining.SetResourceReference(ForegroundProperty, "Border.Strong");
        UpdateRemaining();
        _remaining.Visibility = IsHeldForFailure ? Visibility.Hidden : Visibility.Visible;
        if (_statusKind == FeedbackKind.Progress) _statusRow.Visibility = Visibility.Collapsed;
    }
}
