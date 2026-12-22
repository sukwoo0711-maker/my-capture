using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.App.Themes;
using MyCapture.App.Threading;
using MyCapture.Core.Recording;
using MyCapture.Platform.Display;
using MyCapture.Platform.Recording;

namespace MyCapture.App.Recording;

/// <summary>
/// One-step export: choose a format and size, press 내보내기, pick the destination, and the
/// dialog encodes once straight into that folder. Never commits edits to the library.
/// </summary>
internal sealed class VideoExportDialog : Window
{
    /// <summary>Settles keyboard arrowing through the option lists before a new sample starts.</summary>
    internal static readonly TimeSpan SampleDebounce = TimeSpan.FromMilliseconds(300);

    /// <summary>Target bitrate reductions behind 원본 화질 · 작게 · 더 작게.</summary>
    internal static readonly int[] SizePresets = [0, 40, 70];

    /// <summary>The MP4 frame's stage. Its height is fixed, so the frame arriving never resizes the window.</summary>
    internal const double SourcePreviewHeight = 150;

    /// <summary>Kept free between the window and the work area's edge.</summary>
    internal const double WorkAreaMargin = 24;

    /// <summary>Folder of the last export in this session; the next save dialog opens there.</summary>
    private static string? s_lastFolder;

    /// <summary>Under this name Windows keeps the folder of the last export for the next time the app runs.</summary>
    internal static readonly Guid SaveDialogState = new("5b0a1f6e-3c0d-4b7e-9a63-0f2d6c1e7a48");

    private readonly RecordingResult _recording;
    private readonly VideoEditDocument _document;
    private readonly ILoggerFactory _logs;
    // Reuses decoded/encoded GIF frames while only preset or speed changes in this dialog.
    private readonly GifExportSession _gifSession;
    private readonly SegmentedChoice _format;
    private readonly SegmentedChoice _sizePreset;
    private readonly Slider _target = new() { Minimum = 0, Maximum = 90, TickFrequency = 1, IsSnapToTickEnabled = true };
    private readonly TextBlock _targetLabel = new();
    private readonly ComboBox _quality = OptionList(compactSelection: true);
    private readonly ComboBox _frameRate = OptionList();
    private readonly TextBlock _frameRateCap = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
    private readonly ComboBox _speed = OptionList();
    private readonly ComboBox _shareTarget = OptionList(compactSelection: true);
    private readonly TextBlock _estimate = new() { TextWrapping = TextWrapping.Wrap };
    // Hidden twins in the summary's cell: its pending line and the widest measured line the
    // current settings can bring (see ReserveGuidance), so the summary keeps its height as a
    // sample arrives or its estimate segments refine it.
    private readonly TextBlock[] _estimateReserves = [Reserve(), Reserve()];
    private readonly Image _preview = new() { Stretch = Stretch.Uniform, Visibility = Visibility.Collapsed };
    // The MP4 frame's card, shaped like the GIF sample's (GifPreviewPanel).
    private readonly Border _previewCard = new() { Margin = new Thickness(0, 12, 0, 4), Padding = new Thickness(12) };
    private readonly TextBlock _previewMessage = new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16) };
    private readonly GifPreviewPanel _samplePanel;
    private readonly StackPanel _samplePositionRow = new() { Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _samplePositionLabel = new() { Margin = new Thickness(0, 8, 0, 4) };
    private readonly Slider _samplePosition = new() { Minimum = 0, Maximum = 100, Value = GifPreviewSampling.CentrePosition * 100, SmallChange = 5, LargeChange = 10, TickFrequency = 5, IsSnapToTickEnabled = true };
    private readonly Grid _adviceRow = new() { Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
    private readonly TextBlock _advice = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    // Hidden twins of every headline the current settings can lead to, in the advice's cell.
    private readonly TextBlock[] _adviceReserves = [.. Enumerable.Range(0, 3 + GifSharePolicy.Presets.Count).Select(_ => Reserve())];
    // The two actions share their cell; the hidden one keeps the column as wide as the wider, so
    // the advice wraps at one width whichever action it offers.
    private readonly Button _applyAdvice;
    private readonly Button _switchToMp4;
    private readonly StackPanel _gifPreview = new();
    private readonly StackPanel _mp4 = new() { Margin = new Thickness(0, 16, 0, 0) };
    private readonly StackPanel _gif = new() { Margin = new Thickness(0, 16, 0, 0) };
    private readonly StackPanel _settings = new();
    private readonly MediaExportProgressRow _progressRow = new();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _openFolder;
    private readonly Button _copy;
    private readonly Button _export;
    private readonly Button _close;
    private readonly DispatcherTimer _sampleTimer;
    private readonly Dictionary<GifExportQuality, GifPresetMeasurement> _measurements = [];
    private CancellationTokenSource? _cancellation;
    private CancellationTokenSource? _sampleCancellation;
    private CancellationTokenSource? _previewCancellation;
    private Task _sampleTask = Task.CompletedTask;
    private Task _previewTask = Task.CompletedTask;
    private Task _originalTask = Task.CompletedTask;
    private Task? _closeDrainTask;
    private GifPreviewSample? _sample;
    private GifRecommendation? _recommendation;
    // A sample that covered the whole kept range already is the exact GIF: exporting copies it.
    private VideoExportCalculation? _result;
    // What the present settings made, and where the user saved it. A file made only to be copied is not saved.
    private string? _madePath, _savedPath;
    // An unedited recording is exported as the file it is, so its size is known; zero until it is read.
    private long _sourceBytes;
    private bool _working;
    private bool _closeRequested;
    private bool _closed;
    private int _settingsRevision;
    private int _sampleRequest;
    private double _sampleMotion;

    private int AudioBitrate => _recording.ExpectedAudio == true ? AudioEncoderOptions.BitrateBitsPerSecond : 0;

    internal VideoExportDialog(RecordingResult recording, VideoEditDocument document, ILoggerFactory logs, bool gif)
    {
        _recording = recording;
        // The editor stays locked while this is open; take a detached document all the same, so
        // that every worker's input stays stable.
        _document = document.NormalizeFor(recording.Width, recording.Height,
            document.SourceDurationMs is > 0 and < double.PositiveInfinity ? document.SourceDurationMs : recording.DurationMs);
        _logs = logs;
        _gifSession = new GifExportSession(recording, _document, logs.CreateLogger("GifExport"));
        StandardWindowTheme.Apply(this);
        Title = UiText.Get("MediaExport_Title");
        Width = 640;
        MinWidth = 460;
        MinHeight = 400;
        // The window takes its form's height, up to the work area less a margin; a taller form
        // scrolls. A fixed 610 or 860 left an empty band above the status line. Rows that arrive
        // later (the MP4 frame, the GIF sample, its advice and measured summary) hold their place
        // from the start, so the window does not grow under the pointer once it is open; changing
        // a setting, switching the format or exporting refits it.
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - WorkAreaMargin);
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "Surface.Base");
        SetResourceReference(ForegroundProperty, "Text.Primary");

        var root = new Grid { Margin = new Thickness(20, 12, 20, 16) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var scroll = new ScrollViewer { Content = _settings, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        root.Children.Add(scroll);

        AddText(_settings, UiText.Get("MediaExport_Format"));
        _format = new SegmentedChoice([("MP4", null), ("GIF", null)]);
        AutomationProperties.SetName(_format.Element, UiText.Get("MediaExport_Format"));
        _format.SelectedIndex = gif ? 1 : 0;
        _settings.Children.Add(_format.Element);

        AddText(_mp4, UiText.Get("MediaExport_SizeHeading"));
        _sizePreset = new SegmentedChoice(
        [
            (UiText.Get("MediaExport_SizeOriginal"), UiText.Get("MediaExport_SizeOriginalHelp")),
            (UiText.Get("MediaExport_SizeSmaller"), UiText.Format("MediaExport_SizePresetHelp", SizePresets[1])),
            (UiText.Get("MediaExport_SizeSmallest"), UiText.Format("MediaExport_SizePresetHelp", SizePresets[2])),
        ]);
        AutomationProperties.SetName(_sizePreset.Element, UiText.Get("MediaExport_SizeHeading"));
        _sizePreset.SelectedIndex = 0;
        _mp4.Children.Add(_sizePreset.Element);
        _targetLabel.Margin = new Thickness(0, 8, 0, 4);
        var advancedBody = new StackPanel { Margin = new Thickness(0, 2, 0, 4) };
        advancedBody.Children.Add(_targetLabel);
        advancedBody.Children.Add(_target);
        AutomationProperties.SetName(_target, UiText.Get("MediaExport_TargetLabel"));
        var advancedHeader = new TextBlock { Text = UiText.Get("MediaExport_Advanced") };
        advancedHeader.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");
        var advanced = new Expander { Header = advancedHeader, Content = advancedBody, IsExpanded = false, Margin = new Thickness(0, 10, 0, 0) };
        advanced.SetResourceReference(ForegroundProperty, "Text.Primary");
        advanced.SetResourceReference(StyleProperty, "Expander.OptionalStyle");
        AutomationProperties.SetName(advanced, UiText.Get("MediaExport_Advanced"));
        _mp4.Children.Add(advanced);

        foreach (GifExportQuality quality in GifExportQuality.LargerSizes(recording.Width, recording.Height).Concat(GifSharePolicy.Presets))
            _quality.Items.Add(new OptionItem(QualityText(quality), quality) { SelectionText = QualitySelectionText(quality) });
        QualityIndex = 0;
        _quality.ToolTip = UiText.Get("MediaExport_GifLimits");
        foreach (double speed in GifSharePolicy.Speeds)
            _speed.Items.Add(new OptionItem(SpeedText(speed), speed));
        _speed.SelectedIndex = 1;
        foreach (GifShareTarget shareTarget in GifSharePolicy.Targets)
            _shareTarget.Items.Add(new OptionItem(UiText.Get(shareTarget.LabelKey), shareTarget)
            {
                SelectionText = shareTarget.Bytes is long bytes
                    ? UiText.Format("GifExport_TargetSize", bytes / 1_000_000d)
                    : UiText.Get(shareTarget.LabelKey),
            });
        _shareTarget.SelectedIndex = GifSharePolicy.DefaultTargetIndex;
        _frameRate.Items.Add(new OptionItem(UiText.Format("GifExport_FrameRatePreset", GifSharePolicy.Presets[0].FramesPerSecond), 0));
        foreach (int fps in GifExportQuality.FrameRates)
            _frameRate.Items.Add(new OptionItem(UiText.Format("GifExport_FrameRateValue", fps), fps));
        _frameRate.SelectedIndex = 0;
        var options = new Grid();
        options.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        options.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        options.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        options.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        AddOption(options, 0, 0, "MediaExport_GifPreset", _quality);
        AddOption(options, 0, 1, "GifExport_FrameRate", _frameRate);
        AddOption(options, 1, 0, "MediaExport_Speed", _speed);
        AddOption(options, 1, 1, "GifPreview_Target", _shareTarget);
        _gif.Children.Add(options);
        _frameRateCap.SetResourceReference(TextBlock.ForegroundProperty, "Text.Secondary");
        _gif.Children.Add(_frameRateCap);
        // Longer ranges show a 3 s window; the user can move it to the moment that matters.
        _samplePositionRow.Children.Add(_samplePositionLabel);
        _samplePositionRow.Children.Add(_samplePosition);
        AutomationProperties.SetName(_samplePosition, UiText.Get("GifPreview_SamplePosition"));
        _samplePositionRow.Visibility = SpanMs > GifPreviewSampling.MaximumSourceMs ? Visibility.Visible : Visibility.Collapsed;
        _samplePanel = new GifPreviewPanel(RenderOriginalAsync, _document.SourceDurationMs, _logs.CreateLogger("VideoExport"));
        _gifPreview.Children.Add(_samplePanel);
        _gifPreview.Children.Add(_samplePositionRow);
        _adviceRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _adviceRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _advice.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");
        AutomationProperties.SetLiveSetting(_advice, AutomationLiveSetting.Polite);
        _adviceRow.Children.Add(_advice);
        foreach (TextBlock reserve in _adviceReserves)
        {
            reserve.VerticalAlignment = VerticalAlignment.Center;
            _adviceRow.Children.Add(reserve);
        }
        _applyAdvice = AdviceAction("GifPreview_ApplyAdvice");
        _switchToMp4 = AdviceAction("GifPreview_SwitchToMp4");

        // Read the result before its controls. Each preview keeps its existing reserved height;
        // changing the format swaps the preview and its details without rebuilding either tree.
        AutomationProperties.SetName(_preview, UiText.Get("MediaExport_SourcePreview"));
        _settings.Children.Add(BuildSourcePreviewCard());
        _settings.Children.Add(_gifPreview);

        _estimate.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");
        AutomationProperties.SetLiveSetting(_estimate, AutomationLiveSetting.Polite);
        var estimateCell = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        estimateCell.Children.Add(_estimate);
        foreach (TextBlock reserve in _estimateReserves) estimateCell.Children.Add(reserve);
        _settings.Children.Add(estimateCell);
        _settings.Children.Add(_adviceRow);
        _settings.Children.Add(_mp4);
        _settings.Children.Add(_gif);

        Grid.SetRow(_progressRow, 1);
        root.Children.Add(_progressRow);

        var statusRow = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        statusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        statusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        statusRow.Children.Add(_status);
        _openFolder = MediaExportVisuals.Button(this, UiText.Get("MediaExport_OpenFolder"));
        _openFolder.Margin = new Thickness(12, 0, 0, 0);
        _openFolder.Visibility = Visibility.Collapsed;
        Grid.SetColumn(_openFolder, 1);
        statusRow.Children.Add(_openFolder);
        Grid.SetRow(statusRow, 2);
        root.Children.Add(statusRow);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        _copy = MediaExportVisuals.Button(this, UiText.Get("QuickAccess.Copy")).AsDialogAction();
        _copy.ToolTip = UiText.Get("MediaExport_CopyHelp");
        _export = MediaExportVisuals.Button(this, UiText.Get("MediaExport_Export"), "MediaExport_ArrowExport", true).AsDialogAction();
        _close = MediaExportVisuals.Button(this, UiText.Get("MediaExport_Close")).AsDialogAction();
        AutomationProperties.SetAcceleratorKey(_close, "Esc");
        _close.ToolTip = UiText.Get("MediaExport_Close") + "  Esc";
        AutomationProperties.SetAcceleratorKey(_progressRow.CancelButton, "Esc");
        _progressRow.CancelButton.ToolTip = AutomationProperties.GetName(_progressRow.CancelButton) + "  Esc";
        footer.Children.Add(_copy); footer.Children.Add(_export); footer.Children.Add(_close);
        Grid.SetRow(footer, 3); root.Children.Add(footer);
        Content = root;

        _sampleTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = SampleDebounce };
        _sampleTimer.Tick += (_, _) => { _sampleTimer.Stop(); StartSample(); };
        _format.SelectionChanged += Changed;
        // A preset moves the slider; a slider value outside the presets clears the choice.
        _sizePreset.SelectionChanged += () => { if (_sizePreset.SelectedIndex >= 0) _target.Value = SizePresets[_sizePreset.SelectedIndex]; };
        _target.ValueChanged += (_, _) => { _sizePreset.SelectedIndex = Array.IndexOf(SizePresets, (int)_target.Value); Changed(); };
        _quality.SelectionChanged += (_, _) => Changed();
        _frameRate.SelectionChanged += (_, _) => Changed();
        // Speed can change the cadence at the 50 fps playback ceiling. A measurement from
        // another speed is no longer an exact size or frame-count measurement.
        _speed.SelectionChanged += (_, _) => { _measurements.Clear(); Changed(); };
        _shareTarget.SelectionChanged += (_, _) => UpdateGuidance();
        _samplePosition.ValueChanged += (_, _) =>
        {
            UpdateSamplePositionLabel();
            if (IsLoaded && IsGif) RequestSample(immediately: false);
        };
        UpdateSamplePositionLabel();
        _applyAdvice.Click += (_, _) => ApplyRecommendation();
        _switchToMp4.Click += (_, _) => ApplyRecommendation();
        _export.Click += async (_, _) => await ExportAsync();
        _copy.Click += async (_, _) => await CopyAsync();
        _progressRow.CancelButton.Click += (_, _) => CancelExport();
        _openFolder.Click += (_, _) => OpenFolder();
        _close.Click += (_, _) => Close();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (_working) CancelExport(); else Close();
            e.Handled = true;
        };
        // Native media readers must finish before Closed lets the owner release its source.
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            _closed = true;
            _sampleTimer.Stop();
            _cancellation?.Cancel();
            _sampleCancellation?.Cancel();
            _previewCancellation?.Cancel();
            _samplePanel.Stop();
            Discard(_sample); _sample = null;
            Discard(_result); _result = null;
            _gifSession.Dispose();
        };
        // GIF renders its animated sample the moment the dialog is shown; MP4 shows a frame of
        // the kept range. Loaded (not the ctor) so headless construction in tests never renders.
        Loaded += (_, _) =>
        {
            if (IsGif) { if (_sample is null) RequestSample(immediately: true); }
            else RequestSourcePreview();
            _ = ReadSourceSizeAsync();
        };
        SourceInitialized += (_, _) => FitMaximumToMonitor();
        SizeChanged += (_, e) => { if (e.HeightChanged) KeepInsideWorkArea(); };
        Changed();

        Button AdviceAction(string key)
        {
            Button action = MediaExportVisuals.Button(this, UiText.Get(key));
            action.Margin = new Thickness(12, 0, 0, 0);
            action.HorizontalAlignment = HorizontalAlignment.Right;
            action.Visibility = Visibility.Hidden;
            Grid.SetColumn(action, 1);
            _adviceRow.Children.Add(action);
            return action;
        }
    }

    private static TextBlock Reserve() => new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Hidden };

    /// <summary>Stands in for the monitor lookups, so a test can move the dialog between work areas.</summary>
    internal Func<MonitorInfo>? MonitorForTest { get; set; }

    // The monitor whose work area the height cap was last fitted to.
    private MonitorInfo? _fittedMonitor;

    protected override void OnLocationChanged(EventArgs e)
    {
        base.OnLocationChanged(e);
        RefitToOwnMonitor(always: false);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        RefitToOwnMonitor(always: true);
    }

    /// <summary>
    /// Caps the height at the work area of the monitor the dialog opens on: its owner's, which can
    /// be smaller than the primary one that <see cref="SystemParameters.WorkArea"/> describes.
    /// </summary>
    private void FitMaximumToMonitor()
    {
        IntPtr handle = Owner is { } owner ? new WindowInteropHelper(owner).Handle : IntPtr.Zero;
        if (handle == IntPtr.Zero) handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        FitMaximumTo(MonitorForTest?.Invoke() ?? MonitorEnumerator.GetFromWindow(handle));
    }

    private void FitMaximumTo(MonitorInfo monitor)
    {
        double scale = monitor.ScaleFactor > 0 ? monitor.ScaleFactor : 1;
        MaxHeight = Math.Max(MinHeight, monitor.WorkArea.Height / scale - WorkAreaMargin);
        _fittedMonitor = monitor;
    }

    /// <summary>
    /// Moved onto another monitor, or given a new DPI, the dialog refits its height cap to its own
    /// monitor's work area, so a cap taken from a taller monitor cannot leave it past this one's
    /// bottom, and then keeps inside that work area as it does when it grows.
    /// </summary>
    private void RefitToOwnMonitor(bool always)
    {
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        MonitorInfo monitor = MonitorForTest?.Invoke() ?? MonitorEnumerator.GetFromWindow(handle);
        if (!always && monitor == _fittedMonitor) return;
        FitMaximumTo(monitor);
        // The window shrinks to a lower cap at the next layout pass; place it for that height now.
        // A higher cap lets it grow later, and SizeChanged then keeps it inside.
        KeepInsideWorkArea(monitor, Math.Min(ActualHeight, MaxHeight));
    }

    /// <summary>
    /// A window that grows (to GIF, or by the progress row) keeps its top edge, as WPF sizes it,
    /// unless its bottom would pass the work area's; then it moves up as far as it must.
    /// </summary>
    private void KeepInsideWorkArea()
    {
        if (WindowState != WindowState.Normal) return;
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        KeepInsideWorkArea(MonitorForTest?.Invoke() ?? MonitorEnumerator.GetFromWindow(handle), ActualHeight);
    }

    private void KeepInsideWorkArea(MonitorInfo monitor, double height)
    {
        if (WindowState != WindowState.Normal) return;
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleY;
        double top = TopWithinWorkArea(Top, height, monitor.WorkArea.Top / scale, monitor.WorkArea.Bottom / scale);
        if (Math.Abs(top - Top) > 0.5) Top = top;
    }

    /// <summary>
    /// The top edge that keeps a window of <paramref name="height"/> above the work area's bottom
    /// and below its top. A window placed outside the work area keeps its place.
    /// </summary>
    internal static double TopWithinWorkArea(double top, double height, double workTop, double workBottom)
    {
        if (!double.IsFinite(top) || top < workTop - 0.5 || top >= workBottom) return top;
        if (top + height <= workBottom + 0.5) return top;
        return Math.Max(workTop, workBottom - height);
    }

    /// <summary>
    /// The MP4 frame in the GIF sample's card: Card.Sunken, the same heading, and a stage of fixed
    /// height that says the frame is being made until it arrives.
    /// </summary>
    private Border BuildSourcePreviewCard()
    {
        _previewCard.SetResourceReference(StyleProperty, "Card.Sunken");
        AutomationProperties.SetName(_previewCard, UiText.Get("GifPreview_Heading"));
        var heading = new TextBlock { Text = UiText.Get("GifPreview_Heading"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");
        _previewMessage.SetResourceReference(TextBlock.ForegroundProperty, "Text.Secondary");
        AutomationProperties.SetLiveSetting(_previewMessage, AutomationLiveSetting.Polite);
        KoreanWordWrap.Show(_previewMessage, UiText.Get("GifPreview_Preparing"));
        var stage = new Grid { Height = SourcePreviewHeight, ClipToBounds = true };
        stage.Children.Add(_preview);
        stage.Children.Add(_previewMessage);
        var body = new StackPanel();
        body.Children.Add(heading);
        body.Children.Add(stage);
        _previewCard.Child = body;
        return _previewCard;
    }

    /// <summary>Replaces the Save As dialog in tests; returns the destination path or null to cancel.</summary>
    internal Func<string?>? DestinationChooserForTest { get; set; }

    internal Func<GifExportQuality, CancellationToken, Task<GifPreviewSample>>? SampleRendererForTest { get; set; }

    internal Func<CancellationToken, Task<BitmapSource>>? SourcePreviewRendererForTest { get; set; }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        _closeRequested = true;
        _sampleTimer.Stop();
        _cancellation?.Cancel();
        _sampleCancellation?.Cancel();
        _previewCancellation?.Cancel();
        _samplePanel.Stop();
        _settings.IsEnabled = false;
        _export.IsEnabled = false;
        _copy.IsEnabled = false;

        // ExportAsync owns partial-file cleanup and requests Close again when it finishes.
        if (_working)
        {
            e.Cancel = true;
            return;
        }

        if (_sampleTask.IsCompleted && _previewTask.IsCompleted && _originalTask.IsCompleted) return;
        e.Cancel = true;
        _closeDrainTask ??= CloseAfterPreviewsAsync();
    }

    private async Task CloseAfterPreviewsAsync()
    {
        // Even a worker that finishes during Closing must not recursively close this window.
        await Task.Yield();
        try
        {
            await Task.WhenAll(_sampleTask, _previewTask, _originalTask);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            _logs.CreateLogger("VideoExport").LogWarning(error, "Export previews failed while closing");
        }
        finally
        {
            if (!_closed) Close();
        }
    }

    private static void AddText(Panel panel, string text) => panel.Children.Add(KoreanWordWrap.Show(new TextBlock
    { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 6) }, text));

    private static void AddOption(Grid grid, int row, int column, string labelKey, ComboBox combo)
    {
        var cell = new StackPanel { Margin = new Thickness(column == 0 ? 0 : 6, 0, column == 1 ? 0 : 6, 0) };
        var label = KoreanWordWrap.Show(new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 6) }, UiText.Get(labelKey));
        cell.Children.Add(label);
        cell.Children.Add(combo);
        AutomationProperties.SetName(combo, KoreanWordWrap.Strip(label.Text));
        Grid.SetRow(cell, row);
        Grid.SetColumn(cell, column);
        grid.Children.Add(cell);
    }

    /// <summary>A combo box whose item captions can change (the 권장 mark) while selected.</summary>
    private static ComboBox OptionList(bool compactSelection = false)
    {
        var text = new FrameworkElementFactory(typeof(TextBlock));
        if (compactSelection)
        {
            var style = new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(TextBlock.TextProperty, new Binding(nameof(OptionItem.Text))));
            // A popup item carries the descriptive preset name. The closed selection keeps
            // the existing compact size/recommendation caption, with no competing frame rate.
            var closed = new DataTrigger
            {
                Binding = new Binding { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(ComboBoxItem), 1) },
                Value = null,
            };
            closed.Setters.Add(new Setter(TextBlock.TextProperty, new Binding(nameof(OptionItem.SelectionText))));
            style.Triggers.Add(closed);
            text.SetValue(TextBlock.StyleProperty, style);
        }
        else text.SetBinding(TextBlock.TextProperty, new Binding(nameof(OptionItem.Text)));
        text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        return new ComboBox { MinHeight = 36, ItemTemplate = new DataTemplate { VisualTree = text } };
    }

    private static string QualityText(GifExportQuality quality) => quality.LongEdge > AnimatedGifExporter.PresetLongEdge ? quality.Label : UiText.Get(
        quality == GifExportQuality.Standard ? "Text_A492D3026996"
        : quality == GifSharePolicy.SharpLowRate ? "GifPreview_PresetSharpLowRate"
        : quality == GifExportQuality.Compact ? "Text_21281475C002"
        : "Text_19FE9B81012C");

    private static string QualitySelectionText(GifExportQuality quality) => $"{quality.LongEdge}px";

    /// <summary>
    /// Explains the trade the recommended preset actually makes. The motion class only orders
    /// the candidates; once the size target forces a smaller or slower preset, the sentence has
    /// to describe that preset rather than the preference it started from.
    /// </summary>
    private string RecommendationReasonKey(GifExportQuality recommended)
    {
        bool fullSize = recommended.LongEdge >= Math.Max(SelectedQuality.LongEdge, AnimatedGifExporter.PresetLongEdge);
        bool fullRate = recommended.FramesPerSecond >= AnimatedGifExporter.FramesPerSecond;
        return (fullSize, fullRate) switch
        {
            (true, true) => GifSharePolicy.Classify(_sampleMotion) switch
            {
                GifMotionClass.Static => "GifPreview_MotionStatic",
                GifMotionClass.Moderate => "GifPreview_MotionModerate",
                _ => "GifPreview_MotionHigh",
            },
            (true, false) => "GifPreview_ReasonKeptSharpness",
            (false, true) => "GifPreview_ReasonKeptSmoothness",
            _ => "GifPreview_ReasonBothReduced",
        };
    }

    private static string SpeedText(double speed) => string.Create(CultureInfo.InvariantCulture, $"{speed:0.0}×");

    private GifExportQuality SelectedQuality
    {
        get
        {
            var preset = (GifExportQuality)((OptionItem)_quality.SelectedItem).Value;
            return SelectedFrameRate > 0 ? preset with { FramesPerSecond = SelectedFrameRate } : preset;
        }
    }

    /// <summary>Zero follows the legacy preset; an explicit choice lasts for this dialog.</summary>
    internal int SelectedFrameRate
    {
        get => (int)((OptionItem)_frameRate.SelectedItem).Value;
        set => _frameRate.SelectedItem = _frameRate.Items.OfType<OptionItem>().Single(item => (int)item.Value == value);
    }

    internal double EffectiveFrameRate => GifExportQuality.EffectiveFrameRate(SelectedQuality.FramesPerSecond, _recording.Fps, SelectedSpeed);

    private double SelectedSpeed => (double)((OptionItem)_speed.SelectedItem).Value;

    private GifShareTarget SelectedShareTarget => (GifShareTarget)((OptionItem)_shareTarget.SelectedItem).Value;

    private double SpanMs => _document.OutputDurationMs;

    /// <summary>The normalized source trim; its output duration excludes removed ranges.</summary>
    private (double InMs, double OutMs) KeptRange => (_document.TrimInMs, _document.TrimOutMs);

    private void Changed()
    {
        _settingsRevision++;
        var preset = (GifExportQuality)((OptionItem)_quality.SelectedItem).Value;
        ((OptionItem)_frameRate.Items[0]).Text = UiText.Format("GifExport_FrameRatePreset", preset.FramesPerSecond);
        bool gif = IsGif;
        _mp4.Visibility = gif ? Visibility.Collapsed : Visibility.Visible;
        _gif.Visibility = gif ? Visibility.Visible : Visibility.Collapsed;
        _gifPreview.Visibility = gif ? Visibility.Visible : Visibility.Collapsed;
        _targetLabel.Text = UiText.Format("MediaExport_Target", (int)_target.Value);
        if (!_working)
        {
            ShowStatus(UiText.Get("MediaExport_Hint"));
            _openFolder.Visibility = Visibility.Collapsed;
            _madePath = _savedPath = null;
        }

        // The staged whole-range GIF matches one quality/speed only.
        Discard(_result); _result = null;
        UpdateSamplePositionLabel();
        DiscardSample();
        _previewCard.Visibility = gif ? Visibility.Collapsed : Visibility.Visible;
        if (IsLoaded && !_working && !_closeRequested)
        {
            if (gif) RequestSample(immediately: false);
            else RequestSourcePreview();
        }

        UpdateGuidance();
    }

    internal int TargetReductionPercent
    {
        get => (int)_target.Value;
        set => _target.Value = value;
    }

    /// <summary>Index into <see cref="SizePresets"/>, or -1 when the slider holds a custom value.</summary>
    internal int SizePresetIndex
    {
        get => _sizePreset.SelectedIndex;
        set => _sizePreset.SelectedIndex = value;
    }

    /// <summary>내보내기 is available: nothing is exporting and the dialog is open.</summary>
    internal bool CanExport => _export.IsEnabled;

    /// <summary>A whole-range GIF sample is staged, so exporting copies instead of encoding.</summary>
    internal bool HasMeasuredResult => _result is not null;

    internal bool IsExporting => _working;

    internal bool IsProgressVisible => _progressRow.Visibility == Visibility.Visible;

    internal string StatusText => KoreanWordWrap.Strip(_status.Text);

    /// <summary>
    /// Shows <paramref name="text"/> on the status line. A failure reads in State.Danger, as the
    /// editor's and the library's failure lines do; it used to look like the neutral hint. Every
    /// other line keeps the dialog's text color.
    /// </summary>
    private void ShowStatus(string text, bool failed = false)
    {
        KoreanWordWrap.Show(_status, text);
        if (failed) _status.SetResourceReference(TextBlock.ForegroundProperty, "State.Danger");
        else _status.ClearValue(TextBlock.ForegroundProperty);
    }

    internal string? SavedPath => _savedPath;

    /// <summary>Completes when the latest requested preview sample has been published or abandoned.</summary>
    internal Task SampleCompletion => _sampleTask;

    internal Task SourcePreviewCompletion => _previewTask;

    internal GifPreviewPanel SamplePanel => _samplePanel;

    internal string EstimateText => KoreanWordWrap.Strip(_estimate.Text);

    internal int DisplayedFrameCount { get; private set; }

    internal string AdviceText => _adviceRow.Visibility == Visibility.Visible ? KoreanWordWrap.Strip(_advice.Text) : string.Empty;

    internal GifRecommendation? Recommendation => _recommendation;

    /// <summary>Index into <see cref="GifSharePolicy.Presets"/>; negative for a size above them.</summary>
    internal int QualityIndex
    {
        get => _quality.SelectedIndex - (_quality.Items.Count - GifSharePolicy.Presets.Count);
        set => _quality.SelectedIndex = value + (_quality.Items.Count - GifSharePolicy.Presets.Count);
    }

    internal int ShareTargetIndex
    {
        get => _shareTarget.SelectedIndex;
        set => _shareTarget.SelectedIndex = value;
    }

    internal bool IsGif => _format.SelectedIndex == 1;

    private void DiscardSample()
    {
        _sampleTimer.Stop();
        _sampleCancellation?.Cancel();
        _samplePanel.ShowPreparing();
        Discard(_sample);
        _sample = null;
    }

    /// <summary>Deletes a render nobody needs any more; the dialog must not wait for its files.</summary>
    private static void Discard(IDisposable? render)
    {
        if (render is not null) _ = Task.Run(render.Dispose);
    }

    private void RequestSample(bool immediately)
    {
        if (_closed || _closeRequested) return;
        DiscardSample();
        if (immediately) StartSample();
        else _sampleTimer.Start();
    }

    private void UpdateSamplePositionLabel()
    {
        GifSampleWindow window = PlannedSample();
        _samplePositionLabel.Text = UiText.Format("GifPreview_SamplePositionValue", window.StartMs / 1000);
        _samplePositionRow.Visibility = window.CoversWholeRange ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>The sample the current settings render, as <see cref="RenderSampleAsync"/> plans it.</summary>
    private GifSampleWindow PlannedSample()
    {
        (int width, int height) = AnimatedGifExporter.FitWithin(_recording.Width, _recording.Height, SelectedQuality.LongEdge);
        return GifPreviewSampling.Plan(_document, SelectedSpeed, _samplePosition.Value / 100, EffectiveFrameRate, width, height);
    }

    internal void StartSample()
    {
        if (_closed || _closeRequested || !IsGif || _working) return;
        var cancellation = new CancellationTokenSource();
        _sampleCancellation = cancellation;
        Task previous = _sampleTask;
        _sampleTask = RenderSampleAsync(previous, cancellation, _settingsRevision, ++_sampleRequest,
            SelectedQuality, SelectedSpeed, _samplePosition.Value / 100);
    }

    private bool IsCurrentSample(int revision, int request, CancellationTokenSource cancellation) =>
        !_closed && !_closeRequested && revision == _settingsRevision && request == _sampleRequest && !cancellation.IsCancellationRequested;

    private async Task RenderSampleAsync(Task previous, CancellationTokenSource cancellation, int revision, int request,
        GifExportQuality quality, double speed, double position)
    {
        GifPreviewSample? sample = null;
        try
        {
            // One render worker at a time: the cancelled one exits at its next frame.
            await previous;
            cancellation.Token.ThrowIfCancellationRequested();
            double firstSourceTime = _document.CreateTimeline().ToSourceTime(0);
            double rate = GifExportQuality.EffectiveFrameRate(quality.FramesPerSecond, _recording.Fps, speed);
            (int width, int height) = AnimatedGifExporter.FitWithin(_recording.Width, _recording.Height, quality.LongEdge);
            GifSampleWindow window = GifPreviewSampling.Plan(_document, speed, position, rate, width, height);
            VideoEditDocument sampleDocument = GifPreviewSampling.CreateSampleDocument(_document, window);
            CancellationToken token = cancellation.Token;
            sample = await (SampleRendererForTest is { } render
                ? render(quality, token)
                : StaThreadTask.RunAsync(
                    () => GifPreviewSample.Render(_recording, sampleDocument, window, quality, speed, token),
                    "MyCapture GIF preview sample"));
            if (!IsCurrentSample(revision, request, cancellation)) return;
            _sample = sample;
            sample = null;
            _sampleMotion = _sample.MotionFraction;
            GifPresetMeasurement measurement = _sample.MeasurementFrom(firstSourceTime);
            Remember(measurement);
            // A sample of the whole kept range is the exact export: 내보내기 copies it.
            VideoExportCalculation? whole = _working || _result is not null ? null : _sample.TakeWholeRangeResult();
            if (whole is not null) _result = whole;

            _samplePanel.ShowSample(_sample, autoplay: FluidMotion.AnimationsEnabled);
            UpdateGuidance();

            // Estimate-only start and end segments refine the size once the preview is visible.
            double centre = quality.LongEdge > AnimatedGifExporter.PresetLongEdge ? GifPreviewSampling.MinimumSourceMs : 0;
            foreach (GifSampleWindow segment in GifPreviewSampling.PlanRefinement(_document, window, centre))
            {
                VideoEditDocument segmentDocument = GifPreviewSampling.CreateSampleDocument(_document, segment);
                GifSegmentSize segmentSize = await StaThreadTask.RunAsync(
                    () => GifPreviewSample.MeasureSegment(_recording, segmentDocument, quality, speed, token),
                    "MyCapture GIF estimate segment");
                if (!IsCurrentSample(revision, request, cancellation)
                    || !_measurements.TryGetValue(quality, out GifPresetMeasurement? known)
                    || !ReferenceEquals(known, measurement))
                {
                    return; // Superseded, or replaced by an exact full calculation.
                }

                measurement = measurement.Including(segmentSize, segment.DurationMs, Math.Abs(segment.StartMs - firstSourceTime) < 0.5);
                _measurements[quality] = measurement;
                UpdateGuidance();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            _logs.CreateLogger("VideoExport").LogWarning(error, "GIF preview sample failed");
            if (IsCurrentSample(revision, request, cancellation) && _sample is null)
                _samplePanel.ShowFailure(ThemedDialog.RecoveryMessage(error));
        }
        finally
        {
            Discard(sample);
            if (ReferenceEquals(_sampleCancellation, cancellation)) _sampleCancellation = null;
            cancellation.Dispose();
        }
    }

    /// <summary>Keeps a whole-range measurement of a preset over a later partial sample.</summary>
    private void Remember(GifPresetMeasurement measurement)
    {
        bool keepExact = _measurements.TryGetValue(measurement.Quality, out GifPresetMeasurement? known)
            && known.IsWholeRange(SpanMs) && !measurement.IsWholeRange(SpanMs);
        if (!keepExact) _measurements[measurement.Quality] = measurement;
    }

    private Task<BitmapSource> RenderOriginalAsync(GifPreviewSample sample, int frameIndex, CancellationToken cancellationToken)
    {
        if (_closed || _closeRequested || _working || cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<BitmapSource>(new CancellationToken(canceled: true));
        double sourceTime = sample.SourceTimeOf(frameIndex);
        string path = _recording.OutputPath;
        int width = _recording.Width, height = _recording.Height;
        List<TimedTextOverlay> overlays = _document.TextOverlays.Select(overlay => overlay.Clone()).ToList();
        List<FrameEditLayer> layers = _document.FrameEditLayers.Select(layer => layer.Clone()).ToList();
        Task<BitmapSource> render = StaThreadTask.RunAsync(
            () => VideoFrameRenderPipeline.RenderSingleFrame(path, sourceTime, width, height, overlays, layers, cancellationToken),
            "MyCapture GIF preview original");
        // Superseded comparison frames may still be unwinding their native decoder.
        _originalTask = _originalTask.IsCompleted ? render : Task.WhenAll(_originalTask, render);
        return render;
    }

    /// <summary>The MP4 preview: the middle frame of the kept range with its text and image layers.</summary>
    internal void RequestSourcePreview()
    {
        if (_closed || _closeRequested || IsGif || _working || _preview.Source is not null || !_previewTask.IsCompleted) return;
        var cancellation = new CancellationTokenSource();
        _previewCancellation = cancellation;
        _previewTask = RenderSourcePreviewAsync(cancellation);
    }

    private async Task RenderSourcePreviewAsync(CancellationTokenSource cancellation)
    {
        try
        {
            VideoCutTimeline timeline = _document.CreateTimeline();
            double sourceTime = timeline.ToSourceTime(timeline.OutputDurationMs / 2);
            string path = _recording.OutputPath;
            int width = _recording.Width, height = _recording.Height;
            List<TimedTextOverlay> overlays = _document.TextOverlays.Select(overlay => overlay.Clone()).ToList();
            List<FrameEditLayer> layers = _document.FrameEditLayers.Select(layer => layer.Clone()).ToList();
            CancellationToken token = cancellation.Token;
            BitmapSource frame = await (SourcePreviewRendererForTest is { } render
                ? render(token)
                : StaThreadTask.RunAsync(() =>
                {
                    token.ThrowIfCancellationRequested();
                    BitmapSource rendered = VideoFrameRenderPipeline.RenderSingleFrame(path, sourceTime, width, height, overlays, layers, token);
                    if (rendered.CanFreeze) rendered.Freeze();
                    token.ThrowIfCancellationRequested();
                    return rendered;
                }, "MyCapture export preview"));
            if (_closed || _closeRequested || cancellation.IsCancellationRequested) return;
            _preview.Source = frame;
            _preview.Visibility = Visibility.Visible;
            _previewMessage.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            // The preview is a courtesy; the export itself reports its own failures. The card
            // says so, as the GIF sample's does, instead of staying empty.
            _logs.CreateLogger("VideoExport").LogWarning(error, "Export preview frame failed");
            if (!_closed && !_closeRequested && !cancellation.IsCancellationRequested && _preview.Source is null)
                KoreanWordWrap.Show(_previewMessage, UiText.Format("GifPreview_Failed", ThemedDialog.RecoveryMessage(error)));
        }
        finally
        {
            if (ReferenceEquals(_previewCancellation, cancellation)) _previewCancellation = null;
            cancellation.Dispose();
        }
    }

    private async Task ReadSourceSizeAsync()
    {
        if (_sourceBytes > 0 || !SourceVideoCopy.Applies(_document, reductionPercent: 0)) return;
        string path = _recording.OutputPath;
        long bytes = await Task.Run(() =>
        {
            try { return new FileInfo(path).Length; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return 0L; }
        });
        if (_closed || bytes <= 0) return;
        _sourceBytes = bytes;
        if (!IsGif) UpdateGuidance();
    }

    /// <summary>Refreshes the summary line, the one-line recommendation and the 권장 mark.</summary>
    private void UpdateGuidance()
    {
        string targetDescription = ((OptionItem)_shareTarget.SelectedItem).Text;
        _shareTarget.ToolTip = targetDescription;
        AutomationProperties.SetHelpText(_shareTarget, targetDescription);
        _recommendation = null;
        double span = SpanMs;
        if (!IsGif)
        {
            DisplayedFrameCount = 0;
            long bytes = EstimateMp4Bytes(_recording.Width, _recording.Height, _recording.Fps, span, TargetReductionPercent, AudioBitrate);
            bool copied = _sourceBytes > 0 && SourceVideoCopy.Applies(_document, TargetReductionPercent);
            // A still screen takes far less than the standard bitrate, and a lower one never takes more.
            if (_sourceBytes > 0) bytes = copied ? _sourceBytes : Math.Min(bytes, _sourceBytes);
            KoreanWordWrap.Show(_estimate, UiText.Format(copied ? "MediaExport_CopySummary" : "MediaExport_Mp4Summary",
                FormatSize(bytes), FormatClock(span), _recording.Width, _recording.Height));
            foreach (TextBlock reserve in _estimateReserves) KoreanWordWrap.Show(reserve, string.Empty);
            _adviceRow.Visibility = Visibility.Collapsed;
            MarkRecommended(null);
            return;
        }

        GifExportQuality quality = SelectedQuality;
        double speed = SelectedSpeed;
        List<(double StartMs, double EndMs)> layers = GifPreviewSampling.LayerIntervals(_document);
        double playbackSeconds = span / speed / 1000;
        int scheduled = GifPreviewSampling.EstimateFrameCount(span, EffectiveFrameRate, layers, speed);
        int frames = GifPreviewSampling.FrameCountFor(span, quality, _measurements, layers, scheduled);
        DisplayedFrameCount = frames;
        if (_measurements.TryGetValue(quality, out GifPresetMeasurement? measured))
        {
            GifSizeEstimate own = GifSizeEstimator.FromMeasurement(measured, span);
            KoreanWordWrap.Show(_estimate, own.IsExact
                ? UiText.Format("GifPreview_Exact", FormatSize(own.ExpectedBytes), frames, playbackSeconds)
                : UiText.Format("GifExport_SizeEstimate", FormatSize(own.ExpectedBytes), frames, playbackSeconds, FormatRange(own)));
            _estimate.ToolTip = own.IsExact ? null : FormatRange(own);
        }
        else
        {
            KoreanWordWrap.Show(_estimate, UiText.Format("MediaExport_GifSummaryPending", frames, playbackSeconds));
            _estimate.ToolTip = null;
        }
        double effective = EffectiveFrameRate;
        string frameRate = UiText.Format("GifExport_FrameRateSummary", effective * speed);
        KoreanWordWrap.Show(_estimate, KoreanWordWrap.Strip(_estimate.Text) + frameRate);
        ReserveGuidance(quality, speed, layers, scheduled, playbackSeconds, frameRate);
        double sourceRate = _recording.Fps > 0 ? _recording.Fps : 10;
        KoreanWordWrap.Show(_frameRateCap, effective >= quality.FramesPerSecond ? string.Empty
            : sourceRate <= 50 / speed
                ? UiText.Format("GifExport_FrameRateCapped", sourceRate, effective)
                : UiText.Format("GifExport_FrameRateCappedSpeed", effective));
        _frameRateCap.Visibility = KoreanWordWrap.Strip(_frameRateCap.Text).Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        // The advice row keeps its place while the sample is measured, so the line arriving does
        // not push the footer down under the pointer; its twins alone hold the height meanwhile.
        if (_measurements.Count == 0)
        {
            KoreanWordWrap.Show(_advice, string.Empty);
            _adviceRow.Visibility = Visibility.Hidden;
            MarkRecommended(null);
            return;
        }

        GifShareTarget shareTarget = SelectedShareTarget;
        GifRecommendation recommendation = GifSharePolicy.Recommend(
            span, _recording.Width, _recording.Height, _measurements, quality, speed, shareTarget, _sampleMotion, layers);
        _recommendation = recommendation;
        string limit = shareTarget.Bytes is long bytesLimit ? FormatSize(bytesLimit) : string.Empty;
        string size = FormatRange(recommendation.Estimate);
        // One short line in the form; the full reasoning stays available as its tooltip.
        string headline;
        var detail = new List<string>();
        switch (recommendation.Kind)
        {
            case GifRecommendationKind.UseMp4:
                int smallestFrames = GifPreviewSampling.FrameCountFor(span, recommendation.Quality, _measurements, layers);
                double maximumSeconds = recommendation.MaximumGifSourceMs / 1000;
                bool tooManyFrames = recommendation.Reason is GifLimitReason.DestinationFrames or GifLimitReason.SafetyFrames;
                headline = tooManyFrames ? UiText.Get("MediaExport_AdviceMp4FramesShort") : UiText.Format("MediaExport_AdviceMp4Short", limit);
                detail.Add(recommendation.Reason switch
                {
                    GifLimitReason.DestinationFrames => UiText.Format("GifPreview_AdviceMp4Frames", shareTarget.MaximumFrames ?? 0, smallestFrames, maximumSeconds),
                    GifLimitReason.SafetyFrames => UiText.Format("GifPreview_AdviceMp4Safety", smallestFrames, maximumSeconds),
                    _ => UiText.Format("GifPreview_AdviceMp4", size, limit, maximumSeconds),
                });
                break;
            case GifRecommendationKind.CurrentFits:
                headline = shareTarget.Bytes is null
                    ? UiText.Get("MediaExport_AdviceCurrentNoLimitShort")
                    : UiText.Format("MediaExport_AdviceCurrentShort", limit);
                detail.Add(shareTarget.Bytes is null
                    ? UiText.Format("GifPreview_AdviceCurrentNoLimit", size)
                    : UiText.Format("GifPreview_AdviceCurrent", size, limit));
                break;
            default:
                headline = UiText.Format("MediaExport_AdviceSwitchShort", QualityText(recommendation.Quality), size);
                detail.Add(shareTarget.Bytes is null
                    ? UiText.Format("GifPreview_AdviceSwitchNoLimit", QualityText(recommendation.Quality), size)
                    : UiText.Format("GifPreview_AdviceSwitch", QualityText(recommendation.Quality), limit, size));
                detail.Add(UiText.Get(RecommendationReasonKey(recommendation.Quality)));
                GifSizeEstimate current = GifSharePolicy.EstimateFor(quality, span, _recording.Width, _recording.Height, _measurements);
                if (shareTarget.Bytes is long target && current.HighBytes > target)
                    detail.Add(UiText.Format("GifPreview_AdviceCurrentOver", FormatRange(current), limit));
                (int width, int height) = AnimatedGifExporter.FitWithin(_recording.Width, _recording.Height, quality.LongEdge);
                if (shareTarget.MaximumCanvas is { } canvas && !shareTarget.Takes(width, height))
                    detail.Add(UiText.Format("GifPreview_AdviceCurrentCanvas", canvas.Width, canvas.Height));
                break;
        }

        // Speed is only ever suggested: it shortens playback, not the file.
        if (recommendation.Speed is double faster)
        {
            headline += " · " + UiText.Format("MediaExport_AdviceSpeedShort", faster);
            detail.Add(UiText.Format("GifPreview_AdviceSpeed", playbackSeconds, faster, span / faster / 1000));
        }

        KoreanWordWrap.Show(_advice, headline);
        _advice.ToolTip = string.Join(Environment.NewLine, detail);
        AutomationProperties.SetHelpText(_advice, (string)_advice.ToolTip);
        _adviceRow.Visibility = Visibility.Visible;
        // Hidden, not collapsed: the row keeps the buttons' height and width whichever advice it shows.
        _applyAdvice.Visibility = recommendation.Kind == GifRecommendationKind.SwitchPreset ? Visibility.Visible : Visibility.Hidden;
        _switchToMp4.Visibility = recommendation.Kind == GifRecommendationKind.UseMp4 ? Visibility.Visible : Visibility.Hidden;
        MarkRecommended(recommendation.Kind == GifRecommendationKind.UseMp4 ? null : recommendation.Quality);
    }

    /// <summary>
    /// Holds the summary's and the advice's places for whatever a sample can bring under the
    /// current settings, so neither wraps anew when the sample or its estimate segments arrive.
    /// The summary takes the height of its pending line and of its measured one, exact when the
    /// sample is the whole range, which the settings decide; the advice takes that of its tallest
    /// headline. Sizes are written in 4s, the widest digit of Pretendard, with the digits of the
    /// most bytes the frames can take; the frame count with those of the scheduled count, which
    /// merged frames only lower.
    /// </summary>
    private void ReserveGuidance(GifExportQuality quality, double speed, List<(double StartMs, double EndMs)> layers,
        int scheduled, double playbackSeconds, string frameRate)
    {
        double span = SpanMs;
        (int width, int height) = AnimatedGifExporter.FitWithin(_recording.Width, _recording.Height, quality.LongEdge);
        string size = WidestSize(MostGifBytes(scheduled, width, height));
        long frames = WidestCount(scheduled);
        KoreanWordWrap.Show(_estimateReserves[0], UiText.Format("MediaExport_GifSummaryPending", scheduled, playbackSeconds) + frameRate);
        KoreanWordWrap.Show(_estimateReserves[1], (PlannedSample().CoversWholeRange
            ? UiText.Format("GifPreview_Exact", size, frames, playbackSeconds)
            : UiText.Format("GifExport_SizeEstimate", size, frames, playbackSeconds, UiText.Format("GifPreview_SizeRange", size, size))) + frameRate);

        // Another preset's range is scaled from a measured one, so its bound takes the largest
        // size and the fastest rate among the presets and what has been measured. A switch is
        // only advised to a preset whose upper estimate fits the destination's limit (see
        // GifSharePolicy.Recommend), so with a limit the range is at most that.
        GifShareTarget target = SelectedShareTarget;
        double rate = _measurements.Keys.Append(quality).Append(GifExportQuality.Standard)
            .Max(preset => GifExportQuality.EffectiveFrameRate(preset.FramesPerSecond, _recording.Fps, speed));
        (int largestWidth, int largestHeight) = AnimatedGifExporter.FitWithin(_recording.Width, _recording.Height, AnimatedGifExporter.PresetLongEdge);
        double most = MostGifBytes(GifPreviewSampling.EstimateFrameCount(span, rate, layers, speed), largestWidth, largestHeight);
        string largest = WidestSize(target.Bytes is long cap ? Math.Min(cap, most) : most);
        string range = UiText.Format("GifPreview_SizeRange", largest, largest);
        string limit = target.Bytes is long bytes ? FormatSize(bytes) : string.Empty;
        string faster = GifSharePolicy.SuggestSpeed(span, speed) is double suggested
            ? " · " + UiText.Format("MediaExport_AdviceSpeedShort", suggested)
            : string.Empty;
        // The headlines UpdateGuidance writes, in the same order as its cases. A switch never
        // names the current preset: that one is advised as it is.
        string[] headlines =
        [
            UiText.Get("MediaExport_AdviceMp4FramesShort"),
            target.Bytes is null ? string.Empty : UiText.Format("MediaExport_AdviceMp4Short", limit),
            (target.Bytes is null ? UiText.Get("MediaExport_AdviceCurrentNoLimitShort") : UiText.Format("MediaExport_AdviceCurrentShort", limit)) + faster,
            .. GifSharePolicy.Presets.Select(preset => preset == quality ? string.Empty
                : UiText.Format("MediaExport_AdviceSwitchShort", QualityText(preset), range) + faster),
        ];
        for (int index = 0; index < _adviceReserves.Length; index++) KoreanWordWrap.Show(_adviceReserves[index], headlines[index]);
    }

    private void MarkRecommended(GifExportQuality? quality)
    {
        string suffix = " · " + UiText.Get("GifPreview_Recommended");
        foreach (OptionItem item in _quality.Items)
        {
            var preset = (GifExportQuality)item.Value;
            string marker = Equals(item.Value, quality) ? suffix : string.Empty;
            item.Text = QualityText(preset) + marker;
            item.SelectionText = QualitySelectionText(preset) + marker;
        }
    }

    private void ApplyRecommendation()
    {
        GifRecommendation? recommendation = _recommendation;
        if (recommendation is null || _working) return;
        if (recommendation.Kind == GifRecommendationKind.UseMp4)
            _format.SelectedIndex = 0;
        else
        {
            // A recommendation includes its own cadence. Applying it explicitly returns
            // to that preset's rate instead of retaining an unrelated custom override.
            SelectedFrameRate = 0;
            _quality.SelectedItem = _quality.Items.OfType<OptionItem>().First(item => Equals(item.Value, recommendation.Quality));
        }
    }

    /// <summary>One size when measured, otherwise the estimated range.</summary>
    internal static string FormatRange(GifSizeEstimate estimate) => estimate.IsExact || estimate.LowBytes == estimate.HighBytes
        ? FormatSize(estimate.ExpectedBytes)
        : UiText.Format("GifPreview_SizeRange", FormatSize(estimate.LowBytes), FormatSize(estimate.HighBytes));

    /// <summary>
    /// Decimal units, matching how share sites state their upload limits; MB with one decimal.
    /// A size is cut, never rounded up, so a file under a limit never reads as the limit itself.
    /// </summary>
    internal static string FormatSize(long bytes) => bytes >= 1_000_000
        ? UiText.Format("MediaExport_SizeMb", Math.Floor(bytes / 100_000d) / 10)
        : UiText.Format("MediaExport_SizeKb", Math.Max(1, Math.Floor(bytes / 1_000d)));

    /// <summary>
    /// The most bytes a GIF of <paramref name="frames"/> full images of this size can take. LZW
    /// codes are at most 12 bits, so an image takes at most about 1.5 bytes a pixel and its color
    /// table; four bytes a pixel stay above that with the estimate's margins and its scaling from
    /// another preset.
    /// </summary>
    internal static double MostGifBytes(int frames, int width, int height) => 4d * frames * width * height;

    /// <summary>
    /// The widest size <see cref="FormatSize"/> writes for at most <paramref name="bytes"/>: MB
    /// with as many digits as that, two at least, which is wider than any KB, every digit a 4.
    /// </summary>
    internal static string WidestSize(double bytes)
    {
        int digits = Math.Max(2, Math.Floor(Math.Max(0, bytes) / 1_000_000).ToString("0", CultureInfo.InvariantCulture).Length);
        return UiText.Format("MediaExport_SizeMb", double.Parse(new string('4', digits) + ".4", CultureInfo.InvariantCulture));
    }

    /// <summary>A count with as many digits as <paramref name="count"/>, every one a 4.</summary>
    internal static long WidestCount(int count) =>
        long.Parse(new string('4', Math.Max(1, count).ToString(CultureInfo.InvariantCulture).Length), CultureInfo.InvariantCulture);

    /// <summary>The kept range's length in the editor's time format, as the summary line shows it.</summary>
    internal static string FormatClock(double milliseconds) => VideoTimecode.Format(milliseconds);

    /// <summary>
    /// The MP4 size the summary line promises before anything is encoded: the standard bitrate
    /// for the source size over the kept range, less the chosen reduction.
    /// </summary>
    internal static long EstimateMp4Bytes(int width, int height, int fps, double spanMs, int reduction, int audioBitrate = 0)
    {
        int standard = VideoEncoderOptions.DeriveBitrate(width, height, fps);
        double seconds = Math.Max(0, spanMs) / 1000;
        if (audioBitrate > 0 && seconds > 0)
        {
            long baseline = Math.Max(1, (long)Math.Ceiling((standard + audioBitrate) / 8d * seconds / 0.97));
            int video = reduction <= 0 ? standard
                : VideoExportCalculation.ReducedBitrate(baseline, spanMs, reduction, standard, audioBitrate);
            // Include the same mux allowance used when choosing the bitrate. The minimum video
            // bitrate plus fixed AAC bitrate can exceed the requested target; show that floor.
            return (long)Math.Ceiling((video + audioBitrate) / 8d * seconds / 0.97);
        }
        return (long)Math.Round(standard / 8d * seconds * (100 - Math.Clamp(reduction, 0, 90)) / 100);
    }

    /// <summary>Source file stem plus the localized "_편집" suffix and the export extension.</summary>
    internal static string DefaultExportName(string sourcePath, string extension) =>
        Path.GetFileNameWithoutExtension(sourcePath) + UiText.Get("MediaExport_EditedSuffix") + extension;

    private int BitrateFor(int reduction)
    {
        int standard = VideoEncoderOptions.DeriveBitrate(_recording.Width, _recording.Height, _recording.Fps);
        if (reduction <= 0) return standard;
        // The target-reduction model against the estimated standard size: no baseline encode.
        long baseline = Math.Max(1, EstimateMp4Bytes(_recording.Width, _recording.Height, _recording.Fps, SpanMs, 0, AudioBitrate));
        return VideoExportCalculation.ReducedBitrate(baseline, SpanMs, reduction, standard, AudioBitrate);
    }

    private string? ChooseDestination(string extension)
    {
        if (DestinationChooserForTest is Func<string?> chooser) return chooser();
        var dialog = new SaveFileDialog
        {
            Title = UiText.Get("MediaExport_Export"), DefaultExt = extension,
            Filter = extension == ".gif" ? "GIF (*.gif)|*.gif" : "MP4 (*.mp4)|*.mp4",
            AddExtension = true, OverwritePrompt = true,
            FileName = DefaultExportName(_recording.OutputPath, extension),
            ClientGuid = SaveDialogState,
        };
        if (s_lastFolder is not null && Directory.Exists(s_lastFolder)) dialog.InitialDirectory = s_lastFolder;
        if (dialog.ShowDialog(this) != true) return null;
        s_lastFolder = Path.GetDirectoryName(dialog.FileName);
        return dialog.FileName;
    }

    /// <summary>
    /// Asks where to save, then encodes once into a temporary sibling of that file and gives it
    /// the chosen name; a recording without edits is copied. A cancelled or failed export leaves
    /// nothing behind.
    /// </summary>
    /// <param name="copy">Puts the file on the clipboard instead of asking where to save it (<see cref="CopyAsync"/>).</param>
    internal async Task ExportAsync(bool copy = false)
    {
        if (_working || _closed || _closeRequested) return;
        bool gif = IsGif;
        string extension = gif ? ".gif" : ".mp4";
        string? chosen = copy ? null : ChooseDestination(extension);
        string? destination = copy ? await ReserveCopyAsync(extension) : chosen;
        if (destination is null || _closed || _closeRequested || _working) return;
        int target = TargetReductionPercent;
        GifExportQuality quality = SelectedQuality;
        double speed = SelectedSpeed;
        int revision = _settingsRevision;
        VideoExportCalculation? staged = gif ? _result : null;
        long? shareLimit = gif ? SelectedShareTarget.Bytes : null;
        GifExportQuality? adjusted = null;
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        SetWorking(true);
        var stopwatch = Stopwatch.StartNew();
        var progress = new ExportProgressTracker(
            new Progress<ExportProgress>(p => ShowProgress(p, cancellation)), () => stopwatch.Elapsed);
        string? temporary = null;
        string? candidateFile = null;
        try
        {
            string full = Path.GetFullPath(destination);
            string source = _recording.OutputPath;
            if (string.Equals(full, Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase))
                throw UserFacingError.Mark(new IOException(UiText.Get("MediaExport_SourceProtected")));
            if (!string.Equals(Path.GetExtension(full), extension, StringComparison.OrdinalIgnoreCase))
                throw UserFacingError.Mark(new IOException(UiText.Format("MediaExport_Extension", extension)));
            string folder = Path.GetDirectoryName(full) ?? throw new IOException("Missing export directory.");
            temporary = Path.Combine(folder, ".export-" + Guid.NewGuid().ToString("N") + extension);
            candidateFile = Path.Combine(folder, ".export-" + Guid.NewGuid().ToString("N") + extension);
            // The encoder needs the decoder to itself; a pending sample or preview yields first.
            _sampleTimer.Stop();
            _sampleCancellation?.Cancel();
            _previewCancellation?.Cancel();
            _samplePanel.Stop();
            await _sampleTask;
            await _previewTask;
            // Comparison failures are already displayed by the preview panel.
            try { await _originalTask; }
            catch (OperationCanceledException) { }
            catch (Exception error) { _logs.CreateLogger("VideoExport").LogDebug(error, "Original preview ended before export"); }
            cancellation.Token.ThrowIfCancellationRequested();
            (double trimIn, double trimOut) = KeptRange;
            string temp = temporary;
            string candidateTemp = candidateFile;
            bool stagedOver = staged is not null && shareLimit is long most && staged.ResultBytes > GifShareFit.UpperLimit(most);
            double expectedEncodes = shareLimit is not long share || staged is not null ? 1
                : GifShareFit.ExpectedEncodes(_measurements.Count == 0 ? null
                    : GifSharePolicy.EstimateFor(quality, SpanMs, _recording.Width, _recording.Height, _measurements), share);
            bool copies = !gif && SourceVideoCopy.Applies(_document, target);
            int bitrate = gif ? 0 : BitrateFor(target);
            List<TimedTextOverlay> overlays = _document.TextOverlays;
            List<FrameEditLayer> layers = _document.FrameEditLayers;
            CancellationToken token = cancellation.Token;
            long savedBytes = await StaThreadTask.RunAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                progress.Begin(expectedEncodes, fitting: false);
                if (staged is not null)
                {
                    // One over the limit is not worth copying; its size is where the search starts.
                    if (!stagedOver)
                    {
                        File.Copy(staged.ResultPath, temp);
                        progress.Report(new VideoFrameRenderProgress(1, 1, trimOut));
                    }
                }
                else if (gif)
                {
                    _gifSession.Export(temp, quality, speed, progress, token);
                }
                else if (copies)
                {
                    int frames = (int)Math.Clamp(Math.Round(trimOut * _recording.Fps / 1000), 1, int.MaxValue);
                    SourceVideoCopy.Copy(source, temp, frames, trimOut, _logs.CreateLogger("VideoExport"), progress, token);
                }
                else
                {
                    TrimReencoder.Reencode(source, temp, trimIn, trimOut, _recording,
                        options => new MediaFoundationVideoEncoder(options, _logs.CreateLogger<MediaFoundationVideoEncoder>()),
                        _logs.CreateLogger("VideoExport"), overlays, layers, progress, token, bitrate,
                        removedRanges: _document.RemovedRanges);
                }

                token.ThrowIfCancellationRequested();
                var file = new FileInfo(temp);
                if (!stagedOver && (!file.Exists || file.Length <= 0)) throw new IOException("The video encoder produced no output.");
                if (shareLimit is long limit)
                {
                    // The recommendation only estimates; the file itself is held under the limit.
                    int encodes = 1;
                    long Encode(GifExportQuality candidate)
                    {
                        token.ThrowIfCancellationRequested();
                        progress.Begin(GifShareFit.ExpectedEncodes(encodes++), fitting: true);
                        _gifSession.Export(candidateTemp, candidate, speed, progress, token);
                        long bytes = new FileInfo(candidateTemp).Length;
                        // Keep what fits: the search goes on with larger ones only, so the last is the result.
                        if (bytes <= GifShareFit.UpperLimit(limit)) File.Move(candidateTemp, temp, overwrite: true);
                        else File.Delete(candidateTemp);
                        return bytes;
                    }

                    GifShareFitResult fit = GifShareFit.Fit(quality, staged?.ResultBytes ?? file.Length, limit, Encode,
                        Math.Max(_recording.Width, _recording.Height));
                    if (!fit.Fits)
                        throw UserFacingError.Mark(new IOException(UiText.Format("GifExport_ShareLimitUnmet", FormatSize(limit), FormatSize(fit.Bytes))));
                    if (!ReferenceEquals(fit.Quality, quality)) adjusted = fit.Quality;
                    file.Refresh();
                }

                // Hold the source against replacement through an alias while the result takes
                // its final name; the lexical check above cannot see junctions or hard links.
                using var sourceProtection = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
                File.Move(temp, full, overwrite: true);
                if (copy) HandedOutFile.MarkOwn(full);
                return file.Length;
            }, "MyCapture export");
            temporary = null;
            if (_closed) return;
            _madePath = full;
            _savedPath = chosen;
            string name = Path.GetFileName(full), size = FormatSize(savedBytes);
            string result = adjusted is not null
                ? UiText.Format(copy ? "MediaExport_CopiedAdjusted" : "GifExport_SavedAdjusted", name, size,
                    FormatSize(shareLimit ?? 0), AnimatedGifExporter.FitWithin(_recording.Width, _recording.Height, adjusted.LongEdge).Width, adjusted.FramesPerSecond)
                : copy ? UiText.Format("MediaExport_Copied", name, size)
                : gif ? UiText.Format("GifExport_SavedSize", name, size)
                : UiText.Format("MediaExport_Saved", name);
            if (!copy)
            {
                ShowStatus(result);
                _openFolder.Visibility = Visibility.Visible;
            }
            else if (!_closeRequested) await CopyFileAsync(full, result);
        }
        catch (OperationCanceledException)
        {
            if (!_closed) ShowStatus(UiText.Get("MediaExport_Cancelled"));
        }
        catch (Exception error)
        {
            _logs.CreateLogger("VideoExport").LogWarning(error, "Video export failed");
            if (!_closed) ShowStatus(error is RecordingAudioPreservationException
                ? UiText.Get("RecordingAudio_SaveFailed")
                : UiText.Format("MediaExport_Error", ThemedDialog.RecoveryMessage(error)), failed: true);
        }
        finally
        {
            if (temporary is { } partial) await Task.Run(() => TryDelete(partial));
            if (candidateFile is { } candidate) await Task.Run(() => TryDelete(candidate));
            _cancellation = null;
            SetWorking(false);
            if (_closeRequested) Close();
            else if (!_closed && IsLoaded && revision == _settingsRevision)
            {
                if (gif && _sample is null) RequestSample(immediately: true);
                else if (!gif) RequestSourcePreview();
            }
        }
    }

    internal void CancelExport() => _cancellation?.Cancel();

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) global::MyCapture.Core.Storage.OwnedFileRemoval.DeleteFile(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void ShowProgress(ExportProgress progress, CancellationTokenSource cancellation)
    {
        if (_closed || !_working || !ReferenceEquals(_cancellation, cancellation)) return;
        _progressRow.Report(progress.Fraction, progress.RemainingSeconds);
        // The frames of one of several encodes say nothing about the export, and start over with each.
        ShowStatus(progress.Fitting
            ? UiText.Get("GifExport_Fitting")
            : UiText.Format("MediaExport_Progress", UiText.Get("MediaExport_Exporting"), progress.CompletedFrames, progress.TotalFrames));
    }

    internal string RemainingText => _progressRow.RemainingText;

    /// <summary>
    /// Puts the file these settings make on the clipboard: the one already made with them, or a new one in the
    /// folder dragged-out files use, which keeps it for two days. Nobody has to choose a place for a file that is
    /// only to be pasted.
    /// </summary>
    internal async Task CopyAsync()
    {
        if (_working || _closed || _closeRequested || !_copy.IsEnabled) return;
        if (_madePath is { } made && File.Exists(made))
            await CopyFileAsync(made, UiText.Format("MediaExport_Copied", Path.GetFileName(made), FormatSize(new FileInfo(made).Length)));
        else
            await ExportAsync(copy: true);
    }

    private async Task CopyFileAsync(string file, string result)
    {
        _copy.IsEnabled = false;
        bool copied = await ClipboardImageService.CopyFilesAsync([file]);
        _copy.IsEnabled = !_working && !_closeRequested;
        if (!_closed && _madePath == file) ShowStatus(copied ? result : UiText.Get("Text_75425A6D9BE8"), failed: !copied);
    }

    /// <summary>The folder a copied export is made in; tests give one of their own.</summary>
    internal string? CopyFolderForTest { get; set; }

    private async Task<string?> ReserveCopyAsync(string extension)
    {
        try
        {
            return await Task.Run(() => GalleryExportFiles.Reserve(
                CopyFolderForTest ?? new GalleryDragExportService().StagingRoot, extension, DateTimeOffset.Now));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _logs.CreateLogger("VideoExport").LogWarning(error, "The folder for copied exports is unavailable");
            if (!_closed) ShowStatus(UiText.Format("MediaExport_Error", ThemedDialog.RecoveryMessage(error)), failed: true);
            return null;
        }
    }

    private void OpenFolder()
    {
        if (_savedPath is null) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + _savedPath + "\"") { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error)
        {
            ShowStatus(UiText.Format("MediaExport_Error", ThemedDialog.RecoveryMessage(error)), failed: true);
        }
    }

    private void SetWorking(bool working)
    {
        _working = working;
        _settings.IsEnabled = !working && !_closeRequested;
        _export.IsEnabled = !working && !_closeRequested;
        _copy.IsEnabled = _export.IsEnabled;
        // Esc cancels active work; it only closes the idle dialog.
        AutomationProperties.SetAcceleratorKey(_close, working ? string.Empty : "Esc");
        _close.ToolTip = UiText.Get("MediaExport_Close") + (working ? string.Empty : "  Esc");
        CommandButtonPresentation.RefreshHint(_close);
        if (!working) _progressRow.Stop();
        if (working)
        {
            _progressRow.Start(UiText.Get("MediaExport_Exporting"));
            ShowStatus(UiText.Get("MediaExport_Exporting"));
            _openFolder.Visibility = Visibility.Collapsed;
            _madePath = _savedPath = null;
        }
    }

    internal static BitmapSource CreateGifPreview(string path)
    {
        using var stream = File.OpenRead(path);
        // OnLoad caches every GIF frame. Decode only the first frame on demand and
        // copy its pixels into a standalone bitmap; a returned BitmapFrameDecode
        // would retain the decoder and all of its frame wrappers and native state.
        var decoder = new GifBitmapDecoder(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand);
        BitmapSource first = decoder.Frames[0];
        if (first.Format != PixelFormats.Bgra32)
            first = new FormatConvertedBitmap(first, PixelFormats.Bgra32, null, 0);
        int stride = checked(first.PixelWidth * 4);
        byte[] pixels = new byte[checked(stride * first.PixelHeight)];
        first.CopyPixels(pixels, stride, 0);
        BitmapSource result = BitmapSource.Create(first.PixelWidth, first.PixelHeight, 96, 96,
            PixelFormats.Bgra32, null, pixels, stride);
        result.Freeze();
        return result;
    }

    /// <summary>A row of toggle buttons of which exactly one (or none) is chosen.</summary>
    private sealed class SegmentedChoice
    {
        private readonly List<ToggleButton> _buttons = [];
        private int _selectedIndex = -1;

        internal SegmentedChoice(IReadOnlyList<(string Caption, string? Help)> choices)
        {
            var row = new UniformGrid { Rows = 1, Columns = choices.Count };
            foreach ((string caption, string? help) in choices)
            {
                int index = _buttons.Count;
                var button = new ToggleButton { Content = caption, MinHeight = 36, MinWidth = 112, Margin = new Thickness(2), ToolTip = help };
                CommandButtonPresentation.Apply(button, compact: true);
                button.MinWidth = 112;
                AutomationProperties.SetName(button, caption);
                if (help is not null) AutomationProperties.SetHelpText(button, help);
                // Click runs after the toggle flipped itself; re-assert the single choice.
                button.Click += (_, _) => SelectedIndex = index;
                _buttons.Add(button);
                row.Children.Add(button);
            }

            Element = new Border { Child = row, Padding = new Thickness(2), BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Left };
            Element.SetResourceReference(Border.BackgroundProperty, "Surface.Sunken");
            Element.SetResourceReference(Border.BorderBrushProperty, "Border.Control");
            Element.SetResourceReference(Border.CornerRadiusProperty, "Radius.Md");
        }

        internal Border Element { get; }

        internal event Action? SelectionChanged;

        internal int SelectedIndex
        {
            get => _selectedIndex;
            set
            {
                int next = value >= 0 && value < _buttons.Count ? value : -1;
                for (int i = 0; i < _buttons.Count; i++) _buttons[i].IsChecked = i == next;
                if (next == _selectedIndex) return;
                _selectedIndex = next;
                SelectionChanged?.Invoke();
            }
        }
    }

    /// <summary>Combo-box entry whose caption can gain or lose the 권장 mark in place.</summary>
    private sealed class OptionItem(string text, object value) : INotifyPropertyChanged
    {
        private string _text = text;
        private string _selectionText = text;

        public event PropertyChangedEventHandler? PropertyChanged;

        public object Value { get; } = value;

        public string Text
        {
            get => _text;
            set
            {
                if (_text == value) return;
                _text = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Text)));
            }
        }

        public override string ToString() => _text;

        public string SelectionText
        {
            get => _selectionText;
            set
            {
                if (_selectionText == value) return;
                _selectionText = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectionText)));
            }
        }
    }
}
