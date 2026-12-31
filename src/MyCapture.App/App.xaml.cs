using MyCapture.Core.Platform;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MyCapture.App.Capture;
using MyCapture.App.Diagnostics;
using MyCapture.App.Recording;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.App.GitHub;
using MyCapture.App.Ocr;
using MyCapture.App.Pinning;
using MyCapture.App.Settings;
using MyCapture.App.Themes;
using MyCapture.Core.Diagnostics;
using MyCapture.Core.Queue;
using MyCapture.Core.Capture;
using MyCapture.Core.Privacy;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Ocr;
using MyCapture.Ocr.Translation;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;
using MyCapture.Platform.Shell;

namespace MyCapture.App;

public partial class App : Application
{
    private readonly ResidentReadyNotification _readyNotification = new();
    /// <summary>Per-Windows-session ownership gate for the resident process.</summary>
    private const string SingleInstanceMutexName =
        @"Local\MyCapture.SingleInstance.{6F2A1C34-9B7E-4D51-8A0C-3E5D7B912F48}";

    /// <summary>
    /// Auto-reset signal used by later launches to ask the resident instance to
    /// activate its gallery rather than opening a second tray process.
    /// </summary>
    private const string ActivationEventName =
        @"Local\MyCapture.Activate.{6F2A1C34-9B7E-4D51-8A0C-3E5D7B912F48}";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activationSignal;
    private ResidentReadySignal? _residentReady;
    private ExitRequestSignal? _exitRequest;
    private LaunchStatusPresentation? _launchStatus;
    private UnhandledErrorDialogs? _errorDialogs;
    private LaunchTimingLog? _launchTiming;
    private RegisteredWaitHandle? _activationWait;
    private ServiceProvider? _services;
    private ILogger<App>? _log;
    private RollingFileLog? _fileLog;
    private TrayIconService? _tray;
    private GlobalHotkeyService? _hotkeys;
    private AppSettings? _settings;
    private CaptureOverlayCoordinator? _overlay;
    private MyCapture.App.Recording.RegionRecordingCoordinator? _recorder;
    private LastRegionStore? _lastRegions;
    private AdvancedCaptureService? _advancedCapture;
    private CancellationTokenSource? _scrollCancellation;
    private CaptureQueue? _queue;
    private DispatcherTimer? _historyMaintenance;
    private OcrIndexingService? _automaticIndexer;
    private readonly CancellationTokenSource _indexingCancellation = new();
    private bool _indexingRunning;
    private bool _indexingDeferred;
    private bool _indexingRequested;
    private CancellationTokenSource? _automaticIndexingPassCancellation;
    private CapturePersistenceService? _persistence;
    private CaptureCommitService? _commit;
    private MyCapture.App.Recording.VideoLibraryService? _videoLibrary;
    private MyCapture.App.Recording.VideoFrameCaptureService? _videoFrameCapture;
    private AppPaths? _capturePaths;
    private GalleryController? _galleryController;
    private GalleryReeditLoader? _reeditLoader;
    private GalleryWindow? _galleryWindow;
    private PinManager? _pins;
    private MyCapture.App.Accessibility.ScreenReaderState? _screenReader;
    private MermaidRenderer? _mermaidRenderer;
    private IOcrService? _ocrService;
    private readonly OcrModelPreparation _ocrModelPreparation = new();
    private OcrResultPresenter? _ocrPresenter;
    private IPrivacyRedactionService? _privacyRedactionService;
    private SettingsWindow? _settingsWindow;
    private IStartupRegistration? _startupService;
    private SettingsApplyService? _settingsApply;
    private PinPasteQueue? _pasteToScreen;
    private bool _pasteToScreenInFlight => _pasteToScreen?.IsRunning == true;
    private bool _gitHubUploadInFlight;
    private GitHubIssueImageUploadService? _gitHubUpload;

    // Own the identity, recovery target and lease together. An additional capture taken
    // over this editor writes its own delivery and never replaces this state.
    internal sealed class CaptureWrite(CaptureRecord pending)
    {
        internal CaptureRecord Pending { get; } = pending;
        internal CaptureRecord? Saved { get; set; }
        internal System.Windows.Media.Imaging.BitmapSource? RecoveryOriginal { get; set; }
        internal CaptureEditSession? Lease { get; set; }
    }

    internal CaptureWrite? EditorWrite { get; set; }
    private CaptureRecord? _pendingRecord => EditorWrite?.Pending;
    private CaptureRecord? _currentRecord => EditorWrite?.Saved;
    private CaptureEditSession? _currentEditSession => EditorWrite?.Lease;

    protected override async void OnStartup(StartupEventArgs e)
    {
        _launchTiming = new LaunchTimingLog();
        base.OnStartup(e);
        UiText.Configure(null);
        // Before any window: a tooltip's default show duration would otherwise stop every
        // DispatcherTimer while it is open, self-tests included.
        MyCapture.App.Threading.ToolTipTimerGuard.Install();
        // Before any window: keep text-box capture from outliving a left-button gesture.
        TextBoxCaptureGuard.Install();

        // Windows 10 22H2 is the supported x64 baseline. The installer refuses older hosts, but the
        // portable ZIP does not run the installer, so the process enforces the floor itself
        // before capture or diagnostics starts; optional Windows 11 APIs have their own guards.
        if (HostRequirementGate.BlockUnsupportedHost(
            Environment.OSVersion.Version,
            message => MyCapture.App.Themes.ThemedDialog.Show(message, "MyCapture", MessageBoxButton.OK, MessageBoxImage.Error),
            Shutdown))
        {
            return;
        }

#if DEBUG
        // Explicit preview mode never initializes the resident shell or the user's stores.
        if (TryStartPinPreview(e.Args)) return;
#endif

        // Validate this explicit diagnostic before any resident-probe or real-profile setup.
        // It owns its output root and never participates in the resident mutex/hotkey lifecycle.
        if (FindSwitch(e.Args, RecordingAudioSelfTestOptions.CommandLineSwitch) >= 0)
        {
            try
            {
                RecordingAudioSelfTestOptions request = RecordingAudioSelfTestOptions.Parse(e.Args);
                RecordingAudioSelfTest.ValidateOutputRoot(request.OutputDirectory);
                RunSelfTest(request.OutputDirectory, RecordingAudioSelfTest.ReportName,
                    directory => RecordingAudioSelfTest.Run(request with { OutputDirectory = directory }));
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine(ex.Message);
                Shutdown(2);
            }
            return;
        }

        // Diagnostics intentionally run before the ownership gate. Capture hardware
        // can be tested beside a normal resident instance; the shell test will report
        // hotkey conflicts if the normal instance already owns them.
        // The resident probe runs the whole resident app against an isolated data root beside any
        // normal instance; nothing it does may reach the user's clipboard.
        s_residentProbe = ResidentProbeOptions.TryParse(e.Args);
        IReadOnlySet<string> selectorVariants = s_residentProbe?.Variants ?? ResidentProbeOptions.ReadVariants(e.Args);
        if (s_residentProbe is not null)
            ClipboardWriter.InstallTestOverride((_, _) => { }, _ => { }, () => 0, (_, _) => true);
        if (s_residentProbe?.LibraryFirstPage == true) ValidateLibraryFirstPageInput(s_residentProbe, e.Args);
        if (s_residentProbe?.LongRun == true || s_residentProbe?.LibraryFirstPage == true)
        {
            s_longRunPrivacy = new ResidentLongRunPrivacy();
            ClipboardAvailability.InstallTestOverride(s_longRunPrivacy.ClipboardAvailable);
        }
        if (s_residentProbe?.SoftwareRender == true)
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

        if (s_residentProbe is null && TryRunSelfTest(e.Args))
        {
            return;
        }

        // A sign-in launch stays quiet after the one-time shortcut question. The Store build's startup task carries no command line,
        // so its activation kind stands in for the Run key's --background switch.
        bool startupTask = MyCapture.Core.Platform.AppPackage.IsStartupTaskActivation();
        bool quietLaunch = s_residentProbe is not null || FindSwitch(e.Args, StartupRegistrationService.BackgroundSwitch) >= 0 || startupTask;

        // Publish the signal before claiming ownership: a second launch can queue
        // activation even while the first process is loading a large library.
        string instanceSuffix = s_residentProbe?.InstanceSuffix ?? string.Empty;
        _activationSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ActivationEventName + instanceSuffix);
        _singleInstanceMutex = new Mutex(
            initiallyOwned: true,
            SingleInstanceMutexName + instanceSuffix,
            out bool isFirstInstance);

        if (!isFirstInstance)
        {
            _launchTiming.Activation(LaunchActivationKind.Secondary);
            // The secondary needs only the privacy-safe log; it must not construct shell services.
            AttachEarlyLaunchLog();
            if (!quietLaunch)
            {
                NativeMessageWindow.AllowResidentForegroundActivation();
                _activationSignal.Set();
            }
            if (ResidentReadySignal.NeedsSecondaryNotice(quietLaunch, ResidentReadySignal.IsReady(ResidentReadySignal.Name + instanceSuffix)))
            {
                _launchStatus = LaunchStatusPresentation.Secondary(
                    () => _launchTiming.FirstVisible(LaunchVisibleKind.SecondaryNotice));
                await _launchStatus.Completion;
            }
            Shutdown(0);
            return;
        }

        // The probe's readiness event carries its instance suffix so it never resets the user's own resident signal.
        _residentReady = new ResidentReadySignal(ResidentReadySignal.Name + instanceSuffix);
        _exitRequest = new ExitRequestSignal(ExitRequestSignal.Name + instanceSuffix);
        _launchTiming.Activation(startupTask ? LaunchActivationKind.StartupTask
            : quietLaunch ? LaunchActivationKind.Background : LaunchActivationKind.Regular);
        _launchStatus = LaunchStatusPresentation.Start(quietLaunch,
            () => _launchTiming.FirstVisible(LaunchVisibleKind.Starting));

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is Window window)
                {
                    MyCapture.App.Themes.WindowIdentity.Attach(window);
                    ObserveLaunchWindow(window);
                    ObserveIdleMemoryWindow(window);
                    ObserveEditorPrewarmWindow(window);
                    OfferDeferredUnexpectedExitNotice(window);
                    OfferDeferredInterruptedRecordings(window);
                }
            }));

        try
        {
            _services = BuildServiceProvider();
            _fileLog = _services.GetRequiredService<RollingFileLog>();
            ErrorReporting.FileLog = _fileLog;
            ErrorReporting.Exits = new UnexpectedExitLog(UnexpectedExitLog.FolderFor(_services.GetRequiredService<AppPaths>()));
            _launchTiming.Attach(_fileLog.Append);
            _log = _services.GetRequiredService<ILogger<App>>();
            CaptureWindowExclusion.Logger = _log;
            _log.LogInformation("MyCapture starting up");
            if (s_residentProbe is null) await RecoverLegacyImportBeforeLoadAsync();
            if (s_residentProbe?.LibraryFirstPage == true) _libraryFirstPageShellStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            InitializeShell(quietLaunch, FindSwitch(e.Args, SettingsCommandLineSwitch) >= 0, selectorVariants);
            if (s_residentProbe?.LibraryFirstPage == true) _libraryFirstPageShellFinished = System.Diagnostics.Stopwatch.GetTimestamp();
            StartActivationListener();
            _exitRequest.Listen(Dispatcher, () => RequestSafeShutdownAsync(forSetup: true));
            _residentReady.MarkReady();
            _launchStatus.Complete();
        }
        catch (Exception ex)
        {
            _launchStatus?.Complete();
            AttachEarlyLaunchLog();
            _log?.LogCritical(ex, "Could not initialize the resident shell");
            // Nobody answers setup while this message is up; without the event it closes the app as it closes older ones.
            _exitRequest?.Dispose();
            _exitRequest = null;
            MyCapture.App.Themes.ThemedDialog.StartupFailure(ex);
            Shutdown(2);
            return;
        }

        if (s_residentProbe is { } probe) _ = RunResidentProbeAsync(probe);
        else
        {
            _ = OfferLegacyImportAfterLaunchAsync(quietLaunch);
            _ = OfferInterruptedRecordingsAsync(quietLaunch, OfferUnexpectedExitAfterLaunchAsync(quietLaunch));
        }
    }

    /// <summary>The settings said first run when this process started; the welcome follows consent.</summary>
    private bool _launchedFirstRun;

    /// <summary>First-instance switch that opens the settings window on launch.</summary>
    internal const string SettingsCommandLineSwitch = "--settings";

    private void InitializeShell(bool quietLaunch, bool openSettings, IReadOnlySet<string> selectorVariants)
    {
        if (_services is null)
        {
            throw new InvalidOperationException("Application services are unavailable.");
        }

        var settingsStore = _services.GetRequiredService<SettingsStore>();
        settingsStore.MainDisplayScale = () => MonitorEnumerator.GetPrimary().ScaleFactor;
        _settings = settingsStore.Load();
        if (s_residentProbe is not null) ApplyResidentProbeSettings(_settings);
        UiText.Configure(_settings.General.Language);
        ThemeService.ApplyFromSettings(_settings.General);

        _tray = _services.GetRequiredService<TrayIconService>();
        _tray.InputOriginChanged = keyboard =>
        {
            if (keyboard) KeyboardFocusCue.NotifyKeyboardInput();
            else KeyboardFocusCue.NotifyPointerInput();
        };
        _hotkeys = _services.GetRequiredService<GlobalHotkeyService>();
        HotkeyRecorder.CanRegister = chord => _hotkeys.CanRegister(chord);
        _overlay = _services.GetRequiredService<CaptureOverlayCoordinator>();
        _overlay.SessionStarted += CancelIdleMemoryReclamation;
        // Begin the one-pixel GDI/WPF warm-up before library loading and OCR setup,
        // giving first capture a head start without blocking shell initialization.
        StartCapturePrewarm();

        // Advanced capture: a bounded last-region history feeds repeat-last-region, and the
        // service converges full-screen / window / repeat / scrolling onto the shared editor
        // pipeline through the overlay coordinator.
        _lastRegions = new LastRegionStore(() => _settings!.Capture.RegionHistoryLimit);
        var advancedEnvironment = new OverlayAdvancedCaptureEnvironment(
            _overlay,
            _services.GetRequiredService<WindowTitleService>(),
            () => _settings!.Capture.IncludeCursor);
        _advancedCapture = new AdvancedCaptureService(
            advancedEnvironment,
            _lastRegions,
            _services.GetRequiredService<IScrollInputSink>(),
            _services.GetRequiredService<ILogger<AdvancedCaptureService>>());

        InitializeQueue();

        CaptureCommitService pinCommit = _commit ?? throw new InvalidOperationException("Capture commit service is unavailable.");
        var pinSaveService = new PinImageSaveService(
            () => _settings!,
            () => _capturePaths ?? _services.GetRequiredService<AppPaths>(),
            _services.GetRequiredService<ILogger<PinImageSaveService>>(),
            pinCommit.RememberExportOptions, pinCommit.ExportLocation, pinCommit.RememberSavedExport);
        _pins = new PinManager(
            () => _settings!.Pin,
            pinSaveService,
            _services.GetRequiredService<ILogger<PinManager>>())
        {
            // A spreadsheet picture opens as large as its cells looked in the sheet window.
            BeginSpreadsheetViewRead = PinManager.ReadSpreadsheetView,
            CopySource = new PinCopySource(),
            ClipboardVersion = ClipboardWriter.GetVersion,
            GuardRecaptureAsync = () => GuardStillCaptureAsync(GlobalHotkeyCommand.CaptureRegion),
            CaptureOriginalArea = area => _services.GetRequiredService<ScreenCaptureEngine>().CaptureRegion(area, includeCursor: false),
        };
        // The message window is the hotkey service's own; the reader state only listens to it.
        _screenReader = new MyCapture.App.Accessibility.ScreenReaderState(_services.GetRequiredService<NativeMessageWindow>());
        _pins.AttachScreenReader(_screenReader);
        _pins.PinCreated += ShowFirstPinTip;
        _pins.PinCreated += OnPinCreatedForStoreRating;
        _pins.EditRequested += EditPin;
        _pins.SavedEditUnapplied += OfferSavedPin;
        // No Markdown warm-up at startup: it kept the document text stack and its fonts resident
        // (+20 MB idle, +80 MB after a capture in the 4.11.0 gate) for users who never pin Markdown.
        // The first Markdown pin pays its layout cost instead.
        _mermaidRenderer = new MermaidRenderer(
            Path.Combine(_services.GetRequiredService<AppPaths>().DataRoot, "mermaid-browser"), Dispatcher,
            _services.GetRequiredService<ILogger<MermaidRenderer>>());
        _pins.ConfigureMermaid(_mermaidRenderer);
        if (AppArchitecture.SupportsNeuralOcr)
        {
            _pins.ConfigureTranslation(_services.GetRequiredService<PinTranslationEngines>().For);
            // A picture pin reads its text with the app's recognizer when the user asks to translate it.
            _pins.ConfigureImageTranslation((image, windowsReading, token) => PinTranslationEngines.RecognizeResultAsync(
                _ocrService, image, _settings?.Ocr ?? new MyCapture.Core.Settings.OcrSettings(), token, windowsReading));
            // A model that leaves on its idle timer frees memory the next idle collection hands back.
            void ModelLeft() => Dispatcher.InvokeAsync(ScheduleIdleMemoryReclamation);
            _services.GetRequiredService<PinTranslationEngines>().ModelReleased += ModelLeft;
            _services.GetRequiredService<NeuralOcrEngine>().RowReaderReleased += ModelLeft;
            _services.GetRequiredService<NeuralOcrEngine>().EngineReleased += ModelLeft;
        }
        _pins.ClickThroughHintShown += SaveFirstUseTips;
        _pins.AllPinsClosed += NotifyAllPinsClosed;
        _pins.BackgroundWorkEnded += ScheduleIdleMemoryReclamation;
        // A native pin's mouse-up never reaches WPF input; its manager reports the end of a gesture.
        _pins.InteractionEnded += ScheduleIdleMemoryReclamation;
        _pins.OpenPinsChanged += () =>
        {
            if (_pins.IsInteractionActive) CancelIdleMemoryReclamation();
            else ScheduleIdleMemoryReclamation();
        };
        InitializePinSession();
        _gitHubUpload = new GitHubIssueImageUploadService(
            () => _settings!,
            _services.GetRequiredService<ILogger<GitHubIssueImageUploadService>>());

        _ocrService = _services.GetRequiredService<IOcrService>();
        // Accurate uses downloaded PP-OCR models, including settings migrated from Enhanced.
        // Switching to Accurate also prepares missing models before the next recognition.
        if (OcrQualityProfile.UseNeuralModel(_settings.Ocr.Quality)) StartOcrModelDownload();
        var power = new WindowsOcrDownloadEnvironment();
        _automaticIndexer = new OcrIndexingService(
            _galleryController!, _ocrService, record => _queue!.GetDirectory(record),
            () => _settings!.Ocr, _services.GetRequiredService<ILogger<OcrIndexingService>>(), Dispatcher)
        {
            ShouldDeferAutomaticPass = async () =>
                await Dispatcher.InvokeAsync(() => _overlay?.IsSelecting == true || _recorder?.HasRecordingSession == true,
                    DispatcherPriority.Background, _indexingCancellation.Token)
                || await Task.Run(() => power.IsBatterySaverOn == true, _indexingCancellation.Token),
        };
        _persistence!.ImagePersisted += (_, _) =>
            _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                _galleryWindow?.RefreshFromQueue();
                MaintainHistory();
                RunAutomaticIndexing();
            }));
        _historyMaintenance = new DispatcherTimer(DispatcherPriority.ApplicationIdle, Dispatcher)
        {
            Interval = TimeSpan.FromHours(1),
        };
        _historyMaintenance.Tick += (_, _) => MaintainHistory();
        _historyMaintenance.Start();
        MaintainHistory();
        RequestAutomaticIndexing();
        ResumeStoredTextDeletion();
        _ocrPresenter = new OcrResultPresenter(
            _ocrService,
            Dispatcher,
            SetOcrBusy,
            _services.GetRequiredService<ILogger<OcrResultPresenter>>(),
            AppArchitecture.SupportsNeuralOcr ? _services.GetRequiredService<TextTranslationService>() : null,
            accuracy: new OcrAccuracyOptions(() => _settings!.Ocr, () =>
            {
                _services.GetRequiredService<SettingsStore>().Save(_settings!);
                _ocrModelPreparation.CancelForQuality(_settings!.Ocr.Quality);
                _settingsWindow?.RefreshOcrQuality();
            }, new OcrAccuracyModel(_services.GetRequiredService<OcrModelStore>(), new WindowsOcrDownloadEnvironment())));
        _ocrPresenter.Window.ConfigureTableCopy(_settings.Ocr.TableCopyFormat, format =>
        {
            _settings!.Ocr.TableCopyFormat = format;
            _services.GetRequiredService<SettingsStore>().SaveInBackground(
                _settings.DeepClone(), "Could not persist the OCR table copy format");
        });
        // Text copied from the OCR window counts toward the Store rating invitation; a refused copy blocks it.
        _ocrPresenter.TextCopied += copied => _storeRating?.RecordCapture(copied);
        _ocrPresenter.PinRequested += (_, request) =>
        {
            request.Completion = OpenOcrPinAsync();
            async Task<bool> OpenOcrPinAsync()
            {
                if (_pins is null) return false;
                await _pins.PinOcrAsync(request.Text, request.Kind);
                return true;
            }
        };
        // The editor's text command recognises its current image in the shared result window.
        TextRecognitionRoute.IsAvailable = () => _ocrService?.IsAvailable == true;
        TextRecognitionRoute.Show = (image, context) => _ocrPresenter?.ShowRecognized(
            () => OcrRequestFactory.FromBitmap(image, _settings?.Ocr ?? new MyCapture.Core.Settings.OcrSettings()), context);
        _privacyRedactionService = new PrivacyRedactionService(
            _ocrService,
            new PrivacyDetector(),
            () => _settings!.Ocr);
        _overlay.PrivacyRedactionService = _privacyRedactionService;

        // Pin recognition is shared in memory only; no capture record or persisted OCR is made.
        _pins.OcrRequested += OnPinOcrRequested;
        _pins.RecognizeSelection = (image, token) => _ocrService is null
            ? Task.FromResult(MyCapture.Ocr.OcrResult.Unavailable())
            : PinTextCopyService.RecognizeAsync(image, _ocrService,
                _settings?.Ocr ?? new MyCapture.Core.Settings.OcrSettings(), token);

        _shellPresenter = new ThemedShellPresenter(
            () => _overlay?.IsActive == true || _recorder?.IsActive == true,
            () => _overlay?.IsActive == true || (_recorder?.IsActive == true && !_recorder.CanCaptureStill), _receiptKeyboard)
        {
            NotificationPlacementMissed = error => _log?.LogWarning(error, "A notification missed its bounds; it stays open"),
            // The capture card and notifications share the corner above the notification area.
            CornerOccupant = () => _quickAccess?.OpenSurfaceBounds,
        };
        _tray.NotificationPresenter = _shellPresenter.ShowNotification;
        // Rebuilt on every open: the reopen-pin entry appears exactly while a closed pin can return,
        // and Pin clipboard is enabled only while the clipboard announces an image or text.
        var trayCommands = new TrayMenuCommands(HandleCaptureRequested, HandleRecordRegion, HandleCaptureWindow,
            HandleCaptureFullScreen, HandleScrollingCapture, () => HandleDelayedCapture(), HandleRepeatLastRegion,
            HandleCaptureTextRequested, HandleRestoreClosedPin, HandleGalleryRequested, HandleSettingsRequested,
            ShortcutHelpWindow.ShowHelp, () => _ = RequestSafeShutdownAsync(),
            PinClipboard: HandlePasteToScreen, HideOrShowAllPins: () => _pins?.HideOrShowAll(),
            ClearClickThrough: () => _pins?.ClearClickThroughAll(), ContactSupport: SupportWindow.ShowSupport,
            ActivateOpenPin: pin => _pins?.ActivateOpenPin(pin), InstallUpdate: () => _ = InstallKnownUpdateAsync(),
            FirstUseGuide: ShowOnboardingAgain, LastCaptureCard: () => _ = ShowLastCaptureCardAsync(),
            PauseOrResumeHotkeys: PauseOrResumeHotkeys, SetCpuReportRunning: start => _ = SetCpuReportRunningAsync(start),
            OpenCpuReports: OpenCpuReports);
        _tray.MenuPresenter = () => _shellPresenter.ShowMenu(TrayMenuLayout.Build(trayCommands, _settings!.Hotkeys,
            new TrayMenuState(_pins?.CanRestoreClosed == true, _scrollCancellation is not null,
                ClipboardAvailability.HasPinnableContent(), _pins?.Count ?? 0, _pins?.AnyHidden == true,
                _pins?.ClickThroughCount ?? 0, _pins?.SnapshotOpenPinWindows(),
                UpdateAvailable: _updates?.HasAvailableUpdate == true, UpdateVersion: _updates?.AvailableVersion,
                UpdateBusy: _updates?.IsBusy == true, HasLastCapture: FindLastCapture() is not null,
                HotkeysPaused: _hotkeys?.IsPaused == true, CpuReportRunning: _cpuReportCancellation is not null,
                HasCpuReport: _cpuReportFolder is not null)));
        // A capture started from the tray menu races the menu's dismissal; the coordinator
        // uses this to decide whether the frozen frame must wait it out.
        _shellPresenter.CaptureSurfaceDismissed += excluded => _overlay?.NoteForegroundDismissal(excluded);
        AnnotationEditorPreferences.Read = () => _settings!.Annotation;
        AnnotationEditorPreferences.MainDisplayScale = settingsStore.MainDisplayScale;
        ShortcutPresentation.ReadEnabled = () => _settings!.General.AlwaysShowShortcutHints;
        ShortcutRevealMotion.Initialize();
        AnnotationEditorPreferences.ReadShowSourceWindowTitle = () => _settings!.Export.ShowSourceWindowTitle;
        AnnotationEditorPreferences.ReadPinHotkey = () => _settings!.Hotkeys.PasteToScreen;
        AnnotationEditorPreferences.Write = RememberEditorPreferences;
        AnnotationEditorPreferences.StampFolder = () => Path.Combine(_services!.GetRequiredService<AppPaths>().DataRoot, StampStore.FolderName);
        AnnotationEditorPreferences.LibraryImages = edited => _queue is { } queue ? LibraryImageSource.Create(queue, edited) : [];
        _tray.CaptureRequested += (_, _) => HandleCaptureRequested();
        _tray.CaptureWindowRequested += (_, _) => HandleCaptureWindow();
        _tray.CaptureFullScreenRequested += (_, _) => HandleCaptureFullScreen();
        _tray.RepeatLastRegionRequested += (_, _) => HandleRepeatLastRegion();
        _tray.DelayedCaptureRequested += (_, _) => HandleDelayedCapture();
        _tray.ScrollingCaptureRequested += (_, _) => HandleScrollingCapture();
        _tray.RecordRegionRequested += (_, _) => HandleRecordRegion();
        _tray.GalleryRequested += (_, _) => HandleGalleryRequested();
        _tray.PointerSettled += (_, _) => RequestLibraryPrewarm();
        _tray.SettingsRequested += (_, _) => HandleSettingsRequested();
        _tray.ExitRequested += async (_, _) => await RequestSafeShutdownAsync();
        InitializeTextCapture();
        ShortcutHelpWindow.ReadHotkeys = () => _settings!.Hotkeys;
        ShortcutHelpWindow.OpenSettings = HandleSettingsRequested;
        FeatureTutorialWindow.OpenShortcutSetting = HandleShortcutSettingsRequested;
        ShortcutHelpWindow.CanShowHelp = () => !_preparingAdvancedCapture && _overlay?.IsSelecting != true;
        EventManager.RegisterClassHandler(typeof(Window), System.Windows.Input.Keyboard.PreviewKeyDownEvent, new System.Windows.Input.KeyEventHandler(ShortcutHelpWindow.OnWindowKey));
        EventManager.RegisterClassHandler(typeof(Window), System.Windows.Input.Keyboard.PreviewKeyDownEvent,
            new System.Windows.Input.KeyEventHandler(OnQuickAccessKeyboardRequested));
        _launchedFirstRun = _settings.General.IsFirstRun;
        _hotkeys.Pressed += OnGlobalHotkeyPressed;
        _overlay.SelectionPersistRequested = e => DeliverCaptureAsync(e, OnCaptureSelectionCompletedAsync);
        _overlay.EditorScreenCaptureRequested = e => DeliverCaptureAsync(e, SaveEditorScreenCaptureAsync);
        _overlay.HasVisiblePreservedWindow = () => CaptureEditorRegistry.HasVisibleEditor
            || _galleryWindow is { IsVisible: true, WindowState: not WindowState.Minimized };
        _overlay.EditorSourcePath = () => _currentRecord is { } record ? _queue?.GetFilePath(record, CaptureFileNames.Original) : null;
        _overlay.OpenEditorAfterCapture = () => AfterCaptureBehavior.Resolve(_settings!.General.AfterCapture, _currentRecord is not null) == AfterCaptureAction.Editor;
        _overlay.OriginalNeedsRecovery = () => _currentRecord is null && _pendingRecord is not null;
        _overlay.DraftRecord = () => _currentRecord is { } record && _currentEditSession is { } session
            && session.RecordId == record.Id ? (record.Id, session.ExpectedContentRevision) : null;
        _overlay.EditingCompleted += OnAnnotationEditingCompleted;
        _overlay.SelectorShown += OnSelectorShown;
        _overlay.OverlayClosed += (_, _) =>
        {
            _currentEditSession?.Dispose();
            EditorWrite = null;
            RestoreTrayAfterCapture();
            CompleteWelcomeCaptureAnnouncement();
            _storeRating?.NotifyFlowEnded();
            RequestLibraryMaintenance();
            ScheduleIdleMemoryReclamation();
            RequestEditorPrewarm();
        };
        _overlay.CommitRequested = HandleCommitAsync;
        // The selector's record switch and ⋯ menu run the same commands as the tray and the hotkeys.
        _overlay.CanRepeatLastRegion = () => _lastRegions?.Count > 0;
        _overlay.ReadRecentRegions = () => _lastRegions?.SnapshotEntries() ?? [];
        _overlay.CanSwitchToRecording = CanSwitchToRecording;
        _overlay.SelectorActionRequested = request =>
        {
            switch (request.Action)
            {
                case CaptureSelectorAction.Record: SwitchToRecording(); break;
                case CaptureSelectorAction.ScrollingCapture when request.ScrollTarget is { } target: _ = RunScrollingCaptureAsync(target); break;
                case CaptureSelectorAction.ScrollingCapture: HandleScrollingCapture(); break;
                case CaptureSelectorAction.RepeatLastRegion: HandleRepeatLastRegion(); break;
                case CaptureSelectorAction.MultipleRegions:
                case CaptureSelectorAction.Continuous: _ = RunBatchAsync(request); break;
            }
        };
        _overlay.DelayCancelled += () =>
        {
            RestoreTrayAfterCapture();
            _tray?.ShowBalloon(UiText.Get("Text_07E499DBBB2A"), UiText.Get("Text_70534261ED6C"), TrayBalloonKind.Information, playSound: false);
            CompleteWelcomeCaptureAnnouncement();
        };
        _overlay.DelayExclusionFailed += () =>
        {
            // As the old countdown-first flow: the countdown would be in the recording, so nothing runs.
            RestoreTrayAfterCapture();
            _tray?.ShowBalloon(UiText.Get("Text_40F24016E78F"), UiText.Get("Text_773C24F0A693"), TrayBalloonKind.Error);
            CompleteWelcomeCaptureAnnouncement();
        };
        _overlay.RequiresCaptureExclusion = () => _recorder?.RequiresCaptureExclusion == true;
        _overlay.TransitionFailed += exception =>
        {
            _tray?.ShowBalloon(UiText.Get("Text_B4B8EE7BE3D6"), MyCapture.App.Themes.ThemedDialog.RecoveryMessage(exception), TrayBalloonKind.Error);
            CompleteWelcomeCaptureAnnouncement();
        };

        // Region video recording (Ctrl+Shift+X). Shares the capture engine and, on a
        // frame-image edit, the same persistence/commit path as still capture so recordings
        // inherit the gallery, layer-preserving re-edit and offline story unchanged.
        _recorder = new MyCapture.App.Recording.RegionRecordingCoordinator(
            _services.GetRequiredService<ScreenCaptureEngine>(),
            _capturePaths ?? _services.GetRequiredService<AppPaths>(),
            () => _settings!.Recording,
            _services.GetRequiredService<ILoggerFactory>(),
            _videoLibrary ?? throw new InvalidOperationException("Video library is unavailable."));
        _recorder.FrameImageCaptured += OnRecordedFrameImageCaptured;
        _recorder.SelectorClosed += () => _captureGuideWrites?.NotifySelectorClosed();
        _recorder.RecordingSaved = saved => _storeRating?.RecordCapture(saved);
        _recorder.FrameImageCommitHandlerFactory = CreateRecordedFrameCommitHandler;
        _recorder.FrameCaptureService = _videoFrameCapture;
        _recorder.ShowFrameInLibrary = id => EnsureGalleryWindow()?.OpenCapture(id, edit: false);
        _recorder.PersistWatermarkSettings = watermark =>
        {
            _settings!.Recording.Watermark = watermark.DeepClone();
            _settingsWindow?.RefreshRecordingWatermark();
            _services.GetRequiredService<SettingsStore>().SaveInBackground(
                _settings.DeepClone(), "Could not persist recording watermark preferences");
        };
        _recorder.PersistSystemAudio = enabled =>
        {
            _settings!.Recording.RecordSystemAudio = enabled;
            _settingsWindow?.RefreshRecordingAudio();
            _services.GetRequiredService<SettingsStore>().SaveInBackground(
                _settings.DeepClone(), "Could not persist the recording audio preference");
        };
        _recorder.PrivacyRedactionService = _privacyRedactionService;
        _recorder.ShowSelectionGrid = () => _settings!.Capture.ShowSelectionGrid;
        _recorder.ShowMagnifier = () => _settings!.Capture.ShowMagnifier;
        _recorder.CaptureSelectionRequested = HandleCaptureRequested;
        _recorder.SessionEnded += (_, _) =>
        {
            RestoreTrayAfterCapture();
            CompleteWelcomeCaptureAnnouncement();
            RequestEditorPrewarm();
        };
        // Answers the record command while the previous recording is still being saved.
        _recorder.FinishingBusyFeedback += () => ShowCommandNotice("MyCapture", UiText.Get("Recording.FinishingBusy"));
        ApplySelectorVariants(selectorVariants);
        if (s_residentProbe is null)
            GiveWayToOtherPrograms(_settings.Hotkeys,
                _services.GetRequiredService<SettingsStore>().LastLoadAssignedRestoreClosedPin, _hotkeys.CanRegister);

        // Add the icon first so registration failures have a non-modal place to be
        // reported. A tray utility must not interrupt logon with a message box merely
        // because another program claimed a chord first.
        _tray.Initialize();
        _tray.SetCaptureCount(_queue?.Count ?? 0);
        // The probe runs beside the user's own instance, which owns the global shortcuts.
        if (s_residentProbe is null)
        {
            _hotkeys.Initialize(_settings.Hotkeys);
            _launchTiming?.HotkeysReady(_hotkeys.Failures.Count);
        }

        // Launch-at-login: reconcile a stale/moved Run entry to this build's path on
        // startup, best-effort. Never mutates the Run key on this machine during tests
        // because the self-test path returns before InitializeShell runs. Windows owns the
        // Store build's startup task, so there the setting mirrors the task instead. A first
        // run registers nothing here: the welcome's start-at-sign-in choice decides on close.
        _startupService = _services.GetRequiredService<IStartupRegistration>();
        try
        {
            if (!_launchedFirstRun && s_residentProbe is null) _ = _startupService.ReconcileOnStartup(_settings.General.LaunchAtLogin);
            if (_startupService is PackagedStartupRegistration)
            {
                _settings.General.LaunchAtLogin = _startupService.IsEnabled();
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Launch-at-login reconciliation failed");
        }

        _settingsApply = new SettingsApplyService(
            _services.GetRequiredService<SettingsStore>(),
            () => _settings!,
            updated =>
            {
                Hotkey previousCapture = _settings!.Hotkeys.Capture;
                bool previousShortcutHints = _settings.General.AlwaysShowShortcutHints;
                _settings = updated;
                _recorder?.RefreshWatermarkSettings(updated.Recording.Watermark);
                _recorder?.RefreshSystemAudio(updated.Recording.RecordSystemAudio);
                if (previousShortcutHints != updated.General.AlwaysShowShortcutHints) ShortcutPresentation.Refresh();
                _pins?.TrimClosedHistory();
                _pins?.ApplySettings();
                AnnounceCaptureKeyChange(previousCapture, updated.Hotkeys.Capture);
                QueueWelcomeResidentAnnouncement();
            },
            _queue,
            _hotkeys,
            _startupService,
            _services.GetRequiredService<ILogger<SettingsApplyService>>());
        if (s_residentProbe is null) InitializeStoreRating();
        if (s_residentProbe is null) InitializeStartAtSignInQuestion();
        PrepareCapturePersistenceForExitAsync = PreparePendingCaptureForExitAsync;
        PrepareStoreUpdateProtection = PrepareAndHoldStoreUpdateAsync;
        if (s_residentProbe is null) InitializeUpdates();
        _initialLibraryRecoveryTask = RecoverLibraryStateAsync();
        _initialEditRecoveryTask = InitializeEditRecoveryAsync();
        _ = ResumeMaintenanceAfterInitialRecoveryAsync();
        SessionEnding += (_, e) =>
        {
            _ = PreserveDraftsForSessionEnding();
            // WPF shuts down right after this event unless it is cancelled.
            if (!e.Cancel) _shutdownRequested = true;
        };

        ShowLaunchPresentation(quietLaunch, openSettings);
        if (_unavailableCapturesFolder is not null) _ = Dispatcher.BeginInvoke(new Action(ShowUnavailableCapturesFolder));
    }

    private void OnGlobalHotkeyPressed(object? sender, GlobalHotkeyPressedEventArgs e)
    {
        KeyboardFocusCue.NotifyKeyboardInput();
        CancelIdleMemoryReclamation();
        if (_storeInstallationPending || _preparingExit)
        {
            // Capture commands say why they wait; the other commands stay quiet until the app is free.
            if (CaptureCommandTitle(e.Command) is { } mode)
                ReportCaptureBlock(CaptureGuard.Find(ReadCaptureGuardState(), e.Command), mode,
                    recording: e.Command == GlobalHotkeyCommand.RecordRegion);
            return;
        }
        if (HotkeyRecorder.Active is { } recorder && _hotkeys?.GetAssigned(e.Command) is { } recorded)
        {
            recorder.Accept(recorded);
            return;
        }
        _onboardingWindow?.NotifyHotkeyFired(e.Command);
        switch (e.Command)
        {
            case GlobalHotkeyCommand.ScrollingCapture:
                HandleScrollingCapture();
                break;
            case GlobalHotkeyCommand.DelayedCapture:
                HandleDelayedCapture();
                break;
            case GlobalHotkeyCommand.CaptureRegion:
                if (_series is { } series) series.RequestCapture();
                else HandleCaptureRequested();
                break;
            case GlobalHotkeyCommand.OpenLibrary:
                // RegisterHotKey can consume Ctrl+Shift+Z before WPF sees PreviewKeyDown.
                if (EditorHotkey.TryRedo(_hotkeys?.GetAssigned(e.Command),
                    Windows.OfType<Window>().FirstOrDefault(window => window.IsActive),
                    System.Windows.Input.Keyboard.FocusedElement)) break;
                _log?.LogInformation("Library hotkey requested");
                HandleGalleryRequested();
                break;
            case GlobalHotkeyCommand.PasteToScreen:
                _log?.LogInformation("Paste-to-screen hotkey requested");
                HandlePinCommand();
                break;
            case GlobalHotkeyCommand.HideAllPins:
                _log?.LogInformation("Hide-all-pins hotkey requested");
                _pins?.HideOrShowAll();
                break;
            case GlobalHotkeyCommand.ToggleClickThrough:
                _log?.LogInformation("Toggle-click-through hotkey requested");
                _pins?.ToggleClickThroughUnderCursor();
                break;
            case GlobalHotkeyCommand.RepeatLastRegion:
                _log?.LogInformation("Repeat-last-region hotkey requested");
                HandleRepeatLastRegion();
                break;
            case GlobalHotkeyCommand.CaptureWindow:
                _log?.LogInformation("Capture-window hotkey requested");
                HandleCaptureWindow();
                break;
            case GlobalHotkeyCommand.CaptureFullScreen:
                _log?.LogInformation("Capture-full-screen hotkey requested");
                HandleCaptureFullScreen();
                break;
            case GlobalHotkeyCommand.RecordRegion:
                _log?.LogInformation("Region recording hotkey requested");
                HandleRecordRegion();
                break;
            case GlobalHotkeyCommand.UploadGitHubImage:
                _log?.LogInformation("GitHub image URL hotkey requested");
                HandleGitHubImageUpload();
                break;
            case GlobalHotkeyCommand.RestoreClosedPin:
                _log?.LogInformation("Restore-closed-pin hotkey requested");
                HandleRestoreClosedPin();
                break;
            case GlobalHotkeyCommand.CaptureText:
                _log?.LogInformation("Text capture hotkey requested");
                HandleCaptureTextRequested();
                break;
            case GlobalHotkeyCommand.PauseRecording:
                _log?.LogInformation("Pause-recording hotkey requested");
                HandlePauseRecording();
                break;
        }
    }

    /// <summary>
    /// Pauses or resumes the running recording exactly like the control window's pause
    /// button. Without a recording the chord is inert: a log line, no notification.
    /// </summary>
    private void HandlePauseRecording()
    {
        if (_recorder is null)
        {
            _log?.LogInformation("Pause-recording hotkey ignored: recording is unavailable");
            return;
        }

        try
        {
            // The coordinator logs why a press was ignored.
            _ = _recorder.TogglePause();
        }
        catch (Exception ex)
        {
            // Fail soft: a pause failure must not end the tray process.
            _log?.LogError(ex, "Could not change the recording pause state from the hotkey");
        }
    }

    /// <summary>
    /// Reopens the most recently closed pin, or the pins one "Close all" closed. With nothing to
    /// reopen, a quiet notice explains why instead of the command silently doing nothing.
    /// </summary>
    private async void HandleRestoreClosedPin()
    {
        if (_pins is null)
        {
            return;
        }

        try
        {
            CancelIdleMemoryReclamation();
            // Null with something left: every pin was closed again while they were coming back.
            if (await _pins.RestoreLastClosedAsync() is null && !_pins.CanRestoreClosed)
            {
                _tray?.ShowBalloon(
                    UiText.Get("PinRestore_NothingTitle"),
                    _settings?.Pin.ClosedWindowRestoreLimit == 0
                        ? UiText.Get("PinRestore_DisabledMessage")
                        : UiText.Get("PinRestore_NothingMessage"),
                    TrayBalloonKind.Information,
                    playSound: false);
            }
        }
        catch (Exception ex)
        {
            // Fail soft like paste-to-screen: a window failure must not end the tray process.
            _log?.LogError(ex, "Restoring a closed pin failed");
            _tray?.ShowBalloon(
                UiText.Get("PinRestore_FailedTitle"),
                MyCapture.App.Themes.ThemedDialog.RecoveryMessage(ex),
                TrayBalloonKind.Error);
        }
    }

    private void HandleGitHubImageUpload() => _ = UploadGitHubImageAsync();

    private async Task UploadGitHubImageAsync()
    {
        if (_gitHubUpload is null) return;
        if (_gitHubUploadInFlight)
        {
            // A card that shows the upload already answers, and keeps its way to stop it.
            if (_shellPresenter?.HasProgress != true)
                ShowCommandResult("MyCapture", UiText.Get("GitHub.Busy"), TrayBalloonKind.Warning);
            return;
        }

        _gitHubUploadInFlight = true;
        using var cancellation = new CancellationTokenSource();
        using IDisposable? progress = _shellPresenter?.ShowProgressWhenSlow(UiText.Get("GitHub.Uploading"), cancellation.Cancel);
        try
        {
            GitHubIssueImageUploadResult result = await _gitHubUpload.UploadClipboardImageAsync(cancellation.Token,
                openingBrowser: reason =>
                {
                    ShowCommandResult("MyCapture", UiText.Get(reason switch
                    {
                        GitHubBrowserUpload.TokenFailed => "GitHub.TokenFailed",
                        GitHubBrowserUpload.TokenWithoutAccess => "GitHub.TokenNoAccess",
                        _ => "GitHub.Opening",
                    }), reason == GitHubBrowserUpload.Configured ? TrayBalloonKind.Information : TrayBalloonKind.Warning);
                    // The browser shows the rest of the upload.
                    progress?.Dispose();
                });
            // Stopping it needs no answer, unless the link had already reached the clipboard.
            if (cancellation.IsCancellationRequested && result.Status != GitHubIssueImageUploadStatus.CopiedUrl) return;
            string message = result.Status switch
            {
                GitHubIssueImageUploadStatus.CopiedUrl => UiText.Get("GitHub.Done"),
                GitHubIssueImageUploadStatus.Failed when result.Url is { } link => link,
                GitHubIssueImageUploadStatus.NeedImage => GitHubRetryText("GitHub.NeedImage", "GitHub.NeedImageKey"),
                GitHubIssueImageUploadStatus.InvalidUrl => UiText.Get("GitHub.InvalidUrl"),
                GitHubIssueImageUploadStatus.TooLarge => UiText.Get("GitHub.TooLarge"),
                GitHubIssueImageUploadStatus.Busy => UiText.Get("GitHub.Busy"),
                _ => GitHubRetryText("GitHub.Failed", "GitHub.FailedKey"),
            };
            ShowCommandResult("MyCapture", message, result.Status switch
            {
                GitHubIssueImageUploadStatus.CopiedUrl => TrayBalloonKind.Information,
                // An upload failure needs the user to act, so it stays until closed.
                GitHubIssueImageUploadStatus.Failed => TrayBalloonKind.Error,
                _ => TrayBalloonKind.Warning,
            });
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "GitHub image upload failed");
            ShowCommandResult("MyCapture", GitHubRetryText("GitHub.Failed", "GitHub.FailedKey"), TrayBalloonKind.Error);
        }
        finally
        {
            _gitHubUploadInFlight = false;
        }
    }

    /// <summary>What to do before trying the upload again, naming the shortcut it has now, if it has one.</summary>
    private string GitHubRetryText(string text, string textWithShortcut) =>
        _settings?.Hotkeys.UploadGitHubImage is { IsAssigned: true } shortcut ? UiText.Format(textWithShortcut, shortcut) : UiText.Get(text);

    /// <summary>
    /// Pins a clipboard image, text selection, or spreadsheet range to the screen, or shows a
    /// concise tray balloon when there is no supported content or the clipboard is momentarily
    /// busy. Never throws into the message pump: a pin failure must not take down the resident
    /// process.
    /// </summary>
    private async void HandlePasteToScreen()
    {
        if (_storeInstallationPending || _preparingExit || _pins is null) return;
        await (_pasteToScreen ??= new PinPasteQueue(PasteToScreenAsync)).PressAsync();
    }

    private async Task PasteToScreenAsync(bool pressedWhileOpening)
    {
        // Exit can begin while the pin before this one opens.
        if (_storeInstallationPending || _preparingExit || _pins is null) return;
        try
        {
            PasteResult result = await _pins.PasteFromClipboardAsync(pressedWhileOpening: pressedWhileOpening);
            switch (result)
            {
                case PasteResult.NoSupportedContent:
                    _tray?.ShowBalloon(
                        UiText.Get("Text_5B8BBBA7AA27"),
                        UiText.Get("Text_5260EE77B969"),
                        TrayBalloonKind.Information,
                        playSound: false);
                    break;
                case PasteResult.ClipboardBusy:
                    _tray?.ShowBalloon(
                        UiText.Get("Text_C5B654A9AE39"),
                        UiText.Get("Text_E68076415933"),
                        TrayBalloonKind.Warning,
                        playSound: false);
                    break;
            }
        }
        catch (Exception ex)
        {
            // Fail soft: a corrupt clipboard payload or a WPF decode failure must not crash
            // the tray. Report it and stay resident.
            _log?.LogError(ex, "Paste-to-screen failed");
            _storeRating?.RecordCapture(succeeded: false);
            _tray?.ShowBalloon(
                UiText.Get("Text_CE57D5CA2394"),
                MyCapture.App.Themes.ThemedDialog.RecoveryMessage(ex),
                TrayBalloonKind.Error,
                playSound: false);
        }
    }

    private ThemedShellPresenter? _shellPresenter;
    private System.Windows.Threading.DispatcherTimer? _preferenceSaveTimer;

    private void RememberEditorPreferences(AnnotationDefaults value)
    {
        if (_settings is null) return;
        _settings.Annotation = value;
        if (_preferenceSaveTimer is null)
        {
            _preferenceSaveTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _preferenceSaveTimer.Tick += (_, _) => FlushEditorPreferences();
        }
        _preferenceSaveTimer.Stop();
        _preferenceSaveTimer.Start();
    }

    private void FlushEditorPreferences()
    {
        _preferenceSaveTimer?.Stop();
        try
        {
            if (_settings is not null)
                _services?.GetRequiredService<SettingsStore>().SaveInBackground(
                    _settings.DeepClone(), "Could not save editor preferences");
        }
        catch (Exception ex) { _log?.LogWarning(ex, "Could not save editor preferences"); }
    }

    /// <summary>
    /// Queues every settings save still waiting at exit, so the wait for pending saves that follows covers
    /// it: the editor preferences' timer and the Store rating's idle writes.
    /// </summary>
    private void QueuePendingSettingsSavesForExit()
    {
        if (_preferenceSaveTimer?.IsEnabled == true) FlushEditorPreferences();
        _storeRating?.FlushDeferredWrites();
        _startAtSignInQuestion?.Flush();
    }

    /// <summary>Drains preference saves off the dispatcher after exit preparation.</summary>
    private async Task FlushPreferenceSavesForExitAsync()
    {
        QueuePendingSettingsSavesForExit();
        if (_services?.GetService<SettingsStore>() is { } store
            && !await Task.Run(() => store.WaitForPendingSaves(TimeSpan.FromSeconds(3))))
            _log?.LogWarning("Timed out waiting for preference saves on exit");
    }

    private void HandleCaptureRequested()
    {
        if (_series is { IsVisible: true } series) series.Activate();
        else StartSelector(CaptureSelectorMode.Capture, 0);
    }

    /// <summary>
    /// Opens the selector in <paramref name="mode"/> with <paramref name="delaySeconds"/> armed: region
    /// capture, delayed capture (the delay counts after the selection) and scrolling capture (a click
    /// picks the window) all start here.
    /// </summary>
    private async void StartSelector(CaptureSelectorMode mode, int delaySeconds)
    {
        SelectorTimeline.Mark?.Invoke("handler");
        DismissQuickAccessForCapture();
        SelectorTimeline.Mark?.Invoke("card-dismissed");
        _log?.LogInformation("Region capture requested");
        PracticeCaptureTarget? practiceTarget = PracticeCaptureTarget();
        if (_overlay is null || _settings is null)
        {
            CancelPracticeCapture(practiceTarget);
            return;
        }

        CaptureOverlayCoordinator.QueuedFrame? queued = null;
        try
        {
            if (mode == CaptureSelectorMode.Capture && delaySeconds == 0 && practiceTarget is null
                && _overlay.IsPersistingSelection && !_preparingExit && !_storeInstallationPending)
            {
                if (_overlay.QueueAfterPersistence() is not { } next) return;
                DismissPendingReceiptForQueuedRegion();
                // The same temporary Esc claim used for scrolling. It cancels only the
                // waiting command. The confirmed original continues to disk.
                using var escape = ScrollCaptureEscape.TryClaim(_services?.GetService<NativeMessageWindow>(), _overlay.CancelQueuedRegion);
                var state = ReadCaptureGuardState() with { EditorOpening = false };
                if (_settings.General.AfterCapture != AfterCaptureAction.Editor && !state.RecordingActive
                    && _quickAccess?.IsCaptureExcluded != false && _captureFlight is null
                    && CaptureGuard.Find(state, allowRetake: false) == CaptureBlock.None)
                {
                    _shellPresenter?.DismissForCapture();
                    queued = _overlay.PrefetchQueuedRegion(_settings.Capture.IncludeCursor);
                }
                if (!await next || _preparingExit || Dispatcher.HasShutdownStarted) return;
                SelectorTimeline.Mark?.Invoke("next-region-resumed");
            }
            bool allowed = await GuardStillCaptureAsync(GlobalHotkeyCommand.CaptureRegion);
            practiceTarget ??= PracticeCaptureTarget();
            if (!allowed)
            {
                if (!_overlay.OwnsPracticeCapture(practiceTarget)) CancelPracticeCapture(practiceTarget);
                CompleteWelcomeCaptureAnnouncement();
                return;
            }
            SelectorTimeline.Mark?.Invoke("guard-passed");
            // Start reserves the session immediately; full-desktop acquisition runs off the UI
            // thread and reports asynchronous failures through TransitionFailed on this dispatcher.
            _overlay.Start(
                _settings.Capture.IncludeCursor,
                _settings.Capture.AbortOnFocusLoss,
                _settings.Capture.ShowMagnifier,
                _settings.Capture.ShowSelectionGrid, preserveEditor: true, practiceTarget: practiceTarget,
                mode: mode, delaySeconds: delaySeconds, queued: queued);
        }
        catch (Exception ex)
        {
            _log?.LogError(ex, "Could not open the capture overlay");
            CancelPracticeCapture(practiceTarget);
            _tray?.SetState(TrayIconState.Error);
            // Answers the command even while an editor or a recording holds other notifications back.
            ShowCommandNotice(
                UiText.Get("Text_70EECBC7C211"),
                MyCapture.App.Themes.ThemedDialog.RecoveryMessage(ex),
                TrayBalloonKind.Error);
            CompleteWelcomeCaptureAnnouncement();
        }
        finally { queued?.Dispose(); }
    }

    /// <summary>
    /// Full-monitor capture: acquires the monitor under the cursor and opens the editor with
    /// no drag. Reports the typed outcome through the shared feedback path.
    /// </summary>
    private async void HandleCaptureFullScreen()
    {
        if (_advancedCapture is null || !await GuardStillCaptureAsync(GlobalHotkeyCommand.CaptureFullScreen))
        {
            return;
        }

        _tray?.SetState(TrayIconState.Capturing);
        await CompleteAdvancedCaptureAsync(_advancedCapture.CaptureFullScreenAsync, UiText.Get("Text_254C836B9ED2"));
    }

    /// <summary>
    /// Window capture: hit-tests the window under the cursor, crops it out of the monitor
    /// frame, and opens the editor. A missing window is reported, not thrown.
    /// </summary>
    private async void HandleCaptureWindow()
    {
        if (_advancedCapture is null || !await GuardStillCaptureAsync(GlobalHotkeyCommand.CaptureWindow))
        {
            return;
        }

        _tray?.SetState(TrayIconState.Capturing);
        await CompleteAdvancedCaptureAsync(_advancedCapture.CaptureWindowAsync, UiText.Get("Text_36458FABBDBB"));
    }

    /// <summary>
    /// Repeat-last-region: replays the most recent confirmed region with no overlay. Shows a
    /// balloon when there is no region to repeat yet.
    /// </summary>
    private async void HandleRepeatLastRegion()
    {
        if (_advancedCapture is null || !await GuardStillCaptureAsync(GlobalHotkeyCommand.RepeatLastRegion))
        {
            return;
        }

        _tray?.SetState(TrayIconState.Capturing);
        await CompleteAdvancedCaptureAsync(_advancedCapture.RepeatLastRegionAsync, UiText.Get("Text_92E815063265"));
    }

    /// <summary>
    /// Delayed capture: the selector opens with the setting's delay armed. The countdown runs after
    /// the region is chosen and the region is then taken again from the screen.
    /// </summary>
    private void HandleDelayedCapture()
    {
        if (_settings is null) return;
        // The delay is armed in the selector and counts after the region is chosen; zero is a plain region capture.
        StartSelector(CaptureSelectorMode.Capture, Math.Max(0, _settings.Capture.DelaySeconds));
    }

    /// <summary>
    /// Scrolling capture: opens the selector in scroll mode, or cancels the loop that is running.
    /// </summary>
    /// <remarks>
    /// The selector highlights the client area of the window under the pointer; its click names
    /// the window, and <see cref="RunScrollingCaptureAsync"/> drives the capture → scroll → stitch
    /// loop in Core on it.
    /// </remarks>
    private void HandleScrollingCapture()
    {
        if (_advancedCapture is null)
        {
            return;
        }

        // The same accessible tray command toggles to cancellation while the loop is active.
        // Because the loop awaits repaint delays, this handler remains reachable on the WPF
        // dispatcher instead of waiting behind a synchronous capture loop.
        if (_scrollCancellation is not null)
        {
            CancelScrollingCapture();
            return;
        }

        // The selector opens in scroll mode; its click names the window (RunScrollingCaptureAsync).
        StartSelector(CaptureSelectorMode.Scroll, 0);
    }

    /// <summary>
    /// Stops the running scroll loop after its current frame, for the tray command and Esc. Never opens
    /// the selector: an Esc that arrives after the loop ended does nothing.
    /// </summary>
    private void CancelScrollingCapture()
    {
        if (_scrollCancellation is not { } running)
        {
            return;
        }

        try
        {
            running.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        _tray?.ShowBalloon(
            UiText.Get("Text_6EB131FB1810"),
            UiText.Get("Text_F018AA1A2813"),
            TrayBalloonKind.Information,
            playSound: false);
    }

    /// <summary>Runs the scroll → capture → stitch loop on the window at <paramref name="target"/>, picked in the selector.</summary>
    private async Task RunScrollingCaptureAsync(ScrollCaptureTarget target)
    {
        if (_advancedCapture is null || _scrollCancellation is not null)
        {
            return;
        }

        _log?.LogInformation("Scroll target selected");
        WindowUnderCursor? window =
            _services?.GetRequiredService<WindowTitleService>().ResolveAt(target.InputPoint);

        if (!target.Matches(window))
        {
            _log?.LogInformation("Scroll target no longer matches");
            ReportOutcome(
                CaptureOutcome.NothingToCapture(UiText.Get("Text_A57954F341E2")),
                UiText.Get("Text_4B4D91FFC215"));
            return;
        }

        var cancellation = new CancellationTokenSource();
        _scrollCancellation = cancellation;

        ScrollCaptureEscape? escape = null;
        CaptureOutcome outcome;
        try
        {
            _tray?.SetScrollingCaptureActive(true);
            _tray?.SetState(TrayIconState.Busy);
            var messages = _services?.GetService<NativeMessageWindow>();
            escape = ScrollCaptureEscape.TryClaim(messages, CancelScrollingCapture);
            using var finish = new CancellationTokenSource();
            using var enter = ScrollCaptureEscape.TryClaimFinish(messages, finish.Cancel);
            string hint = UiText.Get(escape is null ? "Text_82B423E5AFB8" : "ScrollCapture_CancelHintEsc");
            _tray?.ShowBalloon(
                UiText.Get("Text_6182AA2DFF8D"),
                enter is null ? hint : UiText.Get("ScrollCapture_FinishHint") + " " + hint,
                TrayBalloonKind.Information,
                playSound: false);
            outcome = await _advancedCapture.CaptureScrollingAsync(
                target.Handle,
                target.Region,
                Core.Capture.ScrollStitchOptions.Default,
                cancellation: cancellation.Token,
                target: target, finish: finish.Token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log?.LogError(ex, "Unhandled scrolling capture failure");
            outcome = CaptureOutcome.Failed(MyCapture.App.Themes.ThemedDialog.RecoveryMessage(ex));
        }
        finally
        {
            escape?.Dispose();
            CancellationTokenSource? current = Interlocked.CompareExchange(ref _scrollCancellation, null, cancellation);
            if (ReferenceEquals(current, cancellation))
            {
                cancellation.Dispose();
            }

            _tray?.SetScrollingCaptureActive(false);
        }

        _log?.LogInformation("Scroll session returned {Outcome}", (int)outcome.Kind);
        ReportOutcome(outcome, UiText.Get("Text_4B4D91FFC215"));
    }

    /// <summary>Check non-editor blockers before discarding edits, then respect an editor close veto.</summary>
    internal static bool TryPrepareCapture(bool canRetake, Func<bool, bool> guard, Action closeEditor)
    {
        if (!guard(canRetake)) return false;
        if (!canRetake) return true;
        closeEditor();
        return guard(false);
    }

    /// <summary>
    /// Maps an advanced-capture <see cref="CaptureOutcome"/> to non-throwing tray feedback:
    /// completed leaves the overlay to restore the tray, nothing-to-capture shows an
    /// information balloon, and a failure flips to the error state.
    /// </summary>
    private void ReportOutcome(CaptureOutcome outcome, string mode)
    {
        switch (outcome.Kind)
        {
            case CaptureOutcomeKind.Completed:
                // The overlay's OverlayClosed handler restores the tray when the editor closes.
                if (!string.IsNullOrWhiteSpace(outcome.Message))
                {
                    _tray?.ShowBalloon(
                        mode,
                        outcome.Message,
                        TrayBalloonKind.Information,
                        playSound: false);
                }
                break;

            case CaptureOutcomeKind.Cancelled:
                RestoreTrayAfterCapture();
                if (!string.IsNullOrWhiteSpace(outcome.Message))
                {
                    _tray?.ShowBalloon(
                        mode,
                        outcome.Message,
                        TrayBalloonKind.Information,
                        playSound: false);
                }
                break;

            case CaptureOutcomeKind.NothingToCapture:
                RestoreTrayAfterCapture();
                _tray?.ShowBalloon(
                    mode,
                    string.IsNullOrEmpty(outcome.Message) ? UiText.Get("Text_AD101D75FFAE") : outcome.Message,
                    TrayBalloonKind.Information,
                    playSound: false);
                break;

            case CaptureOutcomeKind.Failed:
                _storeRating?.RecordCapture(succeeded: false);
                _tray?.SetState(TrayIconState.Error);
                _tray?.ShowBalloon(
                    UiText.Format("Text_60E0184FCBE5", mode),
                    outcome.Message,
                    TrayBalloonKind.Error);
                break;
        }
        CompleteWelcomeCaptureAnnouncement();
    }

    private Task _capturePersistenceTask = Task.CompletedTask;
    private Task _initialEditRecoveryTask = Task.CompletedTask;

    private async Task<bool> PreparePendingCaptureForExitAsync()
    {
        await _initialEditRecoveryTask;
        await _initialLibraryRecoveryTask;
        if (IsBusy(HeldBackBy.Exit)) return false;
        // Regions picked for one combined picture exist only in its window until they are saved.
        if (Windows.OfType<ImageCombineDialog>().FirstOrDefault(dialog => dialog.IsModeless) is { } combining)
        {
            WindowForeground.BringForward(combining);
            return false;
        }
        await _capturePersistenceTask;
        await _combinedSaves;
        // Late page/application details normally land within the readers' deadlines; never hold exit longer.
        await Task.WhenAny(FinishLateSourcesAsync(), Task.Delay(3000));
        if (_libraryRecovery is not null) await _libraryRecovery.WaitForPendingOperationsAsync();
        // Let the coordinator finish its awaited selection transition before enumerating editors.
        await Dispatcher.Yield(DispatcherPriority.Background);
        return true;
    }
    private readonly ReceiptKeyboardRouter _receiptKeyboard = new();
    private QuickAccessWindow? _quickAccess;
    private Guid? _latestReceipt;
    // Advances when a capture command clears what the last capture shows. A copy that reports after that
    // is still logged and counted, but shows nothing over the newer capture.
    private int _captureTurn;
    private bool _preparingAdvancedCapture;

    private void DismissQuickAccessForCapture()
    {
        CancelIdleMemoryReclamation();
        // Keep the pending card until its save finishes. A queued region checks again then.
        if (IsQuickAccessFirstAnsweringCapture()) return;
        _captureTurn++;
        _latestReceipt = null;
        CancelQuickAccessFirst();
        // A capture still flying into its card lands at once; the next capture never waits for it.
        _pendingLift = null;
        _captureFlight?.Finish();
        _captureFlight = null;
        if (_quickAccess is { } card)
            card.DismissForCapture(() => _overlay?.NoteForegroundDismissal(card.IsCaptureExcluded));
        // Load the shutter while the user selects, so the release plays it without delay.
        if (_settings?.General.PlayCaptureSound == true) CaptureShutterSound.Prepare();
    }

    private async Task CompleteAdvancedCaptureAsync(Func<Task<CaptureOutcome>> capture, string mode)
    {
        _preparingAdvancedCapture = true;
        try
        {
            if (_overlay is not null) await _overlay.WaitForPresentationDismissalAsync();
            if (Dispatcher.HasShutdownStarted) return;
            CaptureOutcome outcome = await capture();
            if (!Dispatcher.HasShutdownStarted) ReportOutcome(outcome, mode);
        }
        catch (Exception ex)
        {
            _log?.LogError(ex, "Advanced capture transition failed");
            ReportOutcome(CaptureOutcome.Failed(ThemedDialog.RecoveryMessage(ex)), mode);
        }
        finally { _preparingAdvancedCapture = false; QueueWelcomeResidentAnnouncement(); }
    }

    private void OnQuickAccessKeyboardRequested(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_preparingAdvancedCapture || _overlay?.IsSelecting == true || HotkeyRecorder.Active is not null) return;
        var key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;
        if (ShortcutCatalog.Match(ShortcutScope.QuickAccess, key, System.Windows.Input.Keyboard.Modifiers) == "Activate")
            e.Handled = _receiptKeyboard.Activate();
    }

    /// <summary>
    /// What to do about a capture the library did not take. The recovery editor opens with it whatever
    /// the user does after a capture (<see cref="AfterCaptureBehavior"/>); one taken over an open editor
    /// or the library leaves that work on screen and can only be taken again.
    /// </summary>
    internal static string LibrarySaveFailureMessage(bool opensRecoveryEditor, Exception error) =>
        UiText.Format(opensRecoveryEditor ? "Capture.LibrarySaveFailed" : "Capture.LibrarySaveFailedNoEditor",
            MyCapture.App.Themes.ThemedDialog.RecoveryMessage(error));

    private async Task OnCaptureSelectionCompletedAsync(CaptureSelectionCompletedEventArgs e)
    {
        // Every still capture (region release, window click, full screen, a delayed capture, a
        // finished scroll) arrives here as soon as its image exists, before anything is saved or
        // copied: the shutter answers the gesture itself, the capture lifts off the screen, and its
        // quick access card shows on the next turn and receives it (card first, ShowQuickAccessFirst).
        ReceiptTimeline.Mark?.Invoke("selection-handler");
        if (_settings?.General.PlayCaptureSound == true) CaptureShutterSound.Play();
        if (!e.PinRequested) LiftCaptureForQuickAccess(e);
        _log?.LogInformation(
            "Capture selection ready for editor: {Width}x{Height}",
            e.SelectedBitmap.PixelWidth,
            e.SelectedBitmap.PixelHeight);

        // Keep one identity through original persistence, retries, and edited saves. The
        // coordinator waits for the original (e.Saved) before opening the editor, so Esc cannot
        // discard an otherwise successfully captured image from the library.
        // Page and application details still being read never hold back the save: they are added
        // to this same capture once read (BackfillSourceAsync).
        // Save display identity before persistence and clipboard work can outlive the original layout.
        Core.Capture.RegionHistoryEntry? pinSource = null;
        try { pinSource = PinRefreshTarget.Remember(e); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _log?.LogWarning(error, "Could not identify the screen of the pinned area");
        }
        CaptureDelivery delivery = BeginCaptureDelivery(e);
        var write = new CaptureWrite(delivery.Pending);
        EditorWrite = write;
        Task<CaptureSelectionSource>? lateSource = delivery.LateSource;
        QuickAccessFirst? first = delivery.First;
        // A selector F3 pin answers now, while the save and the copy run: it waits for neither, stays open
        // when either fails, and shows on the next turn, once the selector has closed.
        Task pinned = e.PinRequested ? PinCapturedRegionAsync(e, delivery, pinSource) : Task.CompletedTask;
        try
        {
            if (_persistence is null || _commit is null)
                throw new InvalidOperationException("Capture persistence is unavailable.");

            // Persistence releases its own temporary eviction lease before returning.
            // Protect the editor's record across that boundary even when all older items
            // are pinned or this image alone exceeds the configured capacity.
            write.Lease = _commit.BeginEditSession(write.Pending);
            ReceiptTimeline.Mark?.Invoke("save-start");
            write.Saved = await _persistence.PersistPendingOriginalAsync(write.Pending, e.SelectedBitmap, png: delivery.Png,
                lateSource: lateSource);
            ReceiptTimeline.Mark?.Invoke("save-resumed");
        }
        catch (Exception ex)
        {
            write.Lease?.Dispose();
            write.Lease = null;
            write.RecoveryOriginal = e.SelectedBitmap;
            ReportCaptureSaveFailure(first, ex);
        }
        await pinned;

        // The session, and _currentRecord with it, may end before the copy reports; keep this capture's own.
        CaptureRecord? saved = write.Saved;
        if (saved is not null) _lastCapture = saved.Id;
        // A card shown first takes the saved capture now, while the copy may still run.
        bool receiptTaken = first is not null && saved is not null && BindQuickAccessFirst(first, saved);
        // Without a card shown first (another mode, a text capture), the receipt shows once saved and copied.
        CaptureRecord? receipt = !e.PinRequested && _services is not null && !receiptTaken ? saved : null;
        IDisposable? pendingReceipt = null;
        if (receipt is not null)
        {
            _latestReceipt = receipt.Id;
            // The session releases the capture's edit lease once it is saved. Hold the receipt until the
            // deferred presentation owns its own lease.
            pendingReceipt = _queue?.AcquireEvictionLease(receipt.Id);
        }

        if (lateSource is not null)
            _sourceBackfillTask = Task.WhenAll(_sourceBackfillTask ?? Task.CompletedTask,
                BackfillLateSourceAsync(write.Pending, published: saved is not null, lateSource));

        RecordManualCaptureRegion(e);
        try { _tray?.SetCaptureCount(_queue?.Count ?? 0); }
        catch (Exception ex) { _log?.LogWarning(ex, "Could not update tray count"); }

        // The editor or the next capture waits for the save only: another app can hold the clipboard for a
        // second or more. A capture the practice window asked for, and one that needs the recovery editor,
        // keep the session until everything has reported.
        if (saved is not null && e.PracticeTarget is null) e.Saved?.Invoke();

        // A failed save opens the recovery editor in every mode; a saved capture opens one only in the
        // editor mode, and not when it was taken as a pin.
        CaptureCopyResult copied = await CompleteCaptureCopyAsync(delivery, saved,
            opensCaptureEditor: saved is null || !e.PinRequested && AfterCaptureBehavior.Resolve(
                _settings?.General.AfterCapture ?? AfterCaptureAction.Editor, originalSaved: true) == AfterCaptureAction.Editor,
            cardFollows: receipt is not null && _settings?.General.AfterCapture == AfterCaptureAction.QuickAccess);
        // Region, window, full-screen and scrolling captures all complete here. Only a durable result whose
        // copy did not fail counts toward the Store rating invitation, and not one the practice window asked
        // for; a capture taken as a pin is counted by its new pin. A save or copy failure blocks the invitation.
        bool delivered = saved is not null && copied != CaptureCopyResult.Failed;
        RecordStoreRatingCapture(delivered,
            practice: e.PracticeTarget is not null, pinRequested: e.PinRequested);
        ResolveStoreRatingCapture(first, delivered);
        if (_services is null || saved is null) CancelCaptureFlight(e.SelectedBitmap);
        if (receipt is not null)
        {
            var selected = e.SelectedBitmap;
            var monitor = e.Frame.Monitor ?? MonitorEnumerator.GetFromCursor();
            bool practice = e.PracticeTarget is not null;
            _ = QuickAccessWindow.Schedule(Dispatcher, new Action(() =>
            {
                try
                {
                    if (_latestReceipt != receipt.Id || _preparingAdvancedCapture || _overlay?.IsSelecting == true) return;
                    if (_settings?.General.AfterCapture == AfterCaptureAction.QuickAccess)
                        ShowQuickAccess(receipt, selected, monitor, copied, practice: practice);
                    else
                    {
                        if (ReferenceEquals(_currentRecord, receipt)) _overlay?.CurrentEditor?.ShowCaptureReceipt(copied);
                        // A failed copy has its own notice, which also says the capture is in the library.
                        if (copied != CaptureCopyResult.Failed) ShowCaptureToast(receipt, copied);
                    }
                }
                finally
                {
                    pendingReceipt?.Dispose();
                    // No card took the lifted capture (another mode, or a newer capture): it fades away.
                    CancelCaptureFlight(selected);
                }
            }));
            ReceiptTimeline.Mark?.Invoke("card-scheduled");
        }
        PublishPracticeCapture(e, saved?.Id);
        CompleteWelcomeCaptureAnnouncement();
    }

    private CaptureFlight? _captureFlight;
    private System.Windows.Media.Imaging.BitmapSource? _pendingLift;

    /// <summary>
    /// When this capture will show the quick access card, lifts the captured region off the screen
    /// where it was taken; the card then receives it (CaptureFlight). A scrolling capture's image
    /// was never on screen as one piece, so it shows the card without a flight.
    /// </summary>
    /// <remarks>
    /// The lift runs on the dispatcher's next turn, at once after the selector has closed and the
    /// save and copy have started, so neither they nor the next capture wait for its window.
    /// </remarks>
    private void LiftCaptureForQuickAccess(CaptureSelectionCompletedEventArgs e)
    {
        _captureFlight?.Finish();
        _captureFlight = null;
        _pendingLift = null;
        // The same conditions as the card itself (_services, the after-capture mode). The card shown
        // first takes the image even when the save then fails; without a card, the image fades away.
        if (_services is null || e.TextCapture || _scrollCancellation is not null
            || _settings?.General.AfterCapture != AfterCaptureAction.QuickAccess)
        {
            QueueCaptureFlightSpare();
            return;
        }
        System.Windows.Media.Imaging.BitmapSource image = e.SelectedBitmap;
        var source = new Core.Primitives.RectD(e.Frame.ScreenBounds.Left + e.BitmapRegion.Left,
            e.Frame.ScreenBounds.Top + e.BitmapRegion.Top, e.BitmapRegion.Width, e.BitmapRegion.Height);
        _lastLiftSource = source;
        _pendingLift = image;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
        {
            // A newer capture, or this one failing, has already taken its place.
            if (!ReferenceEquals(_pendingLift, image)) return;
            _pendingLift = null;
            ReceiptTimeline.Mark?.Invoke("lift-start");
            try
            {
                _captureFlight = CaptureFlight.TryLift(image, source, spare: _flightSpare);
                if (_captureFlight is { } flight)
                {
                    flight.SurfaceDismissed += excluded => _overlay?.NoteForegroundDismissal(excluded);
                    // The next capture's lift window is made once this one is off the screen.
                    flight.Ended += QueueCaptureFlightSpare;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The flight is decoration; the capture goes on without it.
                _log?.LogWarning(ex, "Could not lift the capture toward its receipt card");
            }
            ReceiptTimeline.Mark?.Invoke(_captureFlight is null ? "lift-none" : "lift-shown");
            if (_captureFlight is null) QueueCaptureFlightSpare();
        }));
    }

    /// <summary>The lifted capture of <paramref name="image"/> fades away when no card takes it.</summary>
    private void CancelCaptureFlight(System.Windows.Media.Imaging.BitmapSource image)
    {
        if (ReferenceEquals(_pendingLift, image)) _pendingLift = null;
        if (_captureFlight is { } flight && ReferenceEquals(flight.Image, image)) flight.Cancel();
    }

    private Task _sourceBackfillTask = Task.CompletedTask;

    /// <summary>
    /// Adds the page and application details that were still being read when the capture was saved.
    /// The read ends within its own deadlines; deleted captures are never written again. The library gets
    /// them at once and the image files once the app is quiet (<see cref="ScheduleImageLinks"/>).
    /// </summary>
    private async Task BackfillLateSourceAsync(CaptureRecord record, bool published, Task<CaptureSelectionSource> lateSource)
    {
        try
        {
            CaptureSelectionSource source = await lateSource.ConfigureAwait(false);
            if (source.HasNoDetails) return;
            await Dispatcher.InvokeAsync(() => _persistence is { } persistence
                ? persistence.BackfillSourceAsync(record, source.PageUrl, source.Details,
                    UiText.Get("Capture.WebpageTag"), unpublished: !published, imagesLater: !_preparingExit)
                : Task.FromResult(false)).Task.Unwrap().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log?.LogWarning(ex, "Could not add late source details to the capture");
        }
        finally
        {
            if (!Dispatcher.HasShutdownStarted)
                _ = Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
                {
                    ScheduleIdleMemoryReclamation();
                    ScheduleImageLinks();
                }));
        }
    }

    /// <param name="copied">The automatic copy's result; null for a card shown again later, which has none to report.</param>
    /// <param name="practice">A capture the practice window asked for: its card never carries the rating invitation.</param>
    private void ShowQuickAccess(CaptureRecord record, System.Windows.Media.Imaging.BitmapSource image,
        MonitorInfo monitor, CaptureCopyResult? copied, bool preserveEditor = false, bool practice = false)
    {
        if (_latestReceipt != record.Id) return;
        if (_preparingAdvancedCapture || _overlay?.IsSelecting == true) return;
        if (_queue is null || _commit is null || _services is null || _settings is null
            || (!preserveEditor && _settings.General.AfterCapture != AfterCaptureAction.QuickAccess)) return;
        // The newer card replaces the older one at once, without its exit.
        _quickAccess?.CloseNow();
        CaptureFlight? flight = _captureFlight is { } lifted && ReferenceEquals(lifted.Image, image) ? lifted : null;
        var lease = new CardCaptureLease(_queue, record.Id);
        QuickAccessWindow? card = null;
        // Decided before the card is built, so an invitation is on the card from its first appearance.
        // The start-at-sign-in question comes before the rating invitation and takes its place.
        bool asksStartup = copied is not null && OfferStartAtSignInOnCard(practice);
        var invitation = copied is null || asksStartup ? null : OfferStoreRatingOnCard(practice);
        try
        {
            QuickAccessCardActions actions = CreateQuickAccessActions(record, () => card, lease);
            card = QuickAccessWindow.ForSavedCapture(image, actions, copied == CaptureCopyResult.Copied, monitor,
                _settings.General.FirstCaptureTipShown ? null : UiText.Get("Onboard_FirstCaptureTip"), _receiptKeyboard);
            if (copied == CaptureCopyResult.KeptNewer) card.ReportKeptCopy();
            else if (copied == CaptureCopyResult.Failed) card.ReportFailedCopy();
            if (invitation is not null) AttachStoreRatingInvitation(card, invitation);
            if (asksStartup) AttachStartAtSignInQuestion(card);
            card.PlacementMissed = error => _log?.LogWarning(error, "The capture card missed its bounds; the card stays open");
            ReceiptTimeline.Mark?.Invoke("card-constructed");
            // A notification already in the corner moves above the card instead of under it.
            card.Placed += () => _shellPresenter?.RefitNotification();
            card.Closed += (_, _) =>
            {
                _overlay?.NoteForegroundDismissal(card.IsCaptureExcluded);
                lease.Dispose();
                if (ReferenceEquals(_quickAccess, card)) _quickAccess = null;
                if (copied is not null) ShowSavedLocationAfterCard(card, record);
                _storeRating?.NotifyFlowEnded();
            };
            _quickAccess = card;
            // The lifted capture flies into this card; without one the card uses its usual entrance.
            flight?.Land(card);
            ReceiptTimeline.Mark?.Invoke("card-show");
            card.Show();
            if (invitation is not null) _storeRating?.NoteCardOfferShown(invitation);
            if (asksStartup) _startAtSignInQuestion!.NoteShown();
            ReceiptTimeline.Mark?.Invoke("card-shown");
            if (FirstUseTips.ShowCaptureOnce(_settings.General, () => { })) SaveFirstUseTips();
        }
        catch (Exception ex)
        {
            flight?.Finish();
            lease.Dispose();
            // An invitation on a card that never showed is not counted.
            if (invitation is not null && card is not { IsVisible: true }) WithdrawStoreRatingCardOffer(invitation, card);
            if (asksStartup && card is not { IsVisible: true }) _startAtSignInQuestion!.Withdraw();
            _log?.LogWarning(ex, "Could not show the optional capture receipt");
        }
    }

    /// <summary>
    /// The card's actions on a saved capture. Each renders the capture's current image (the open
    /// editor's, or its rendered file) under its own eviction lease and shows it in
    /// <paramref name="card"/>'s preview.
    /// </summary>
    /// <param name="lease">The card's own hold on the capture, which deleting it lets go of.</param>
    private QuickAccessCardActions CreateQuickAccessActions(CaptureRecord record, Func<QuickAccessWindow?> card, CardCaptureLease lease)
    {
        CaptureQueue queue = _queue ?? throw new InvalidOperationException("The capture library is unavailable.");
        CaptureCommitService commit = _commit ?? throw new InvalidOperationException("Capture persistence is unavailable.");
        ServiceProvider services = _services ?? throw new InvalidOperationException("The app services are unavailable.");
        var saver = new PinImageSaveService(() => _settings!, () => _capturePaths!,
            services.GetRequiredService<ILogger<PinImageSaveService>>(), commit.RememberExportOptions,
            commit.ExportLocation, commit.RememberSavedExport);
        async Task<System.Windows.Media.Imaging.BitmapSource> Render()
        {
            using IDisposable actionLease = queue.AcquireEvictionLease(record.Id);
            var rendered = ReferenceEquals(_currentRecord, record) && _overlay?.CurrentEditor is { } editor
                ? await editor.RenderCurrentImageAsync()
                : await Task.Run(() => MyCapture.Platform.Imaging.ImageCodec.TryLoad(queue.GetFilePath(record, CaptureFileNames.Rendered))
                    ?? throw new IOException("The current rendered capture is unavailable."));
            if (card() is { IsVisible: true } shown) shown.UpdatePreview(rendered);
            return rendered;
        }
        QuickAccessImageActions CreateActions(PinCaptureLink link) => new(Render,
            bitmap => ClipboardImageService.CopyImageWithProvenanceAsync(bitmap, record.SourcePageUrl,
                Core.Capture.CaptureProvenance.FromRecord(record), copied: link.OnClipboardCopy),
            bitmap => _pins?.PinImage(bitmap, Core.Capture.CaptureProvenance.FromRecord(record), link),
            async bitmap => (await saver.QuickSaveAsync(bitmap, record.SourcePageUrl)).Status == PinSaveStatus.Saved,
            record.SourcePageUrl, new GalleryDragExportService(queue),
            () => ReferenceEquals(_currentRecord, record) && _overlay?.CurrentEditor is not null ? null : record);
        var actions = CreateActions(PinCaptureLink.From(record));
        return new QuickAccessCardActions(() => CreateActions(CurrentPinLink(record)).CopyAsync(),
            () =>
            {
                if (ReferenceEquals(_currentRecord, record) && _overlay?.ActivateCurrent() == true) return;
                EnsureGalleryWindow()?.OpenCapture(record.Id, edit: true);
            },
            () => CreateActions(CurrentPinLink(record)).PinAsync(),
            actions.SaveAsync,
            () => EnsureGalleryWindow()?.OpenCapture(record.Id, edit: false),
            actions.ExportAsync,
            _textCapture is { } textCapture
                ? async () =>
                {
                    TextCaptureOutcome outcome;
                    try { outcome = await textCapture.RecognizeAndCopyAsync(await Render(), CancellationToken.None); }
                    catch
                    {
                        _storeRating?.RecordCapture(succeeded: false);
                        throw;
                    }
                    RecordStoreRatingTextCopy(outcome.Status);
                    return outcome;
                }
                : null,
            actions.DragAsync,
            () => DeleteCaptureFromCardAsync(record, lease, card()));
    }

    /// <summary>
    /// Performs an editor commit: flatten, persist, and any clipboard/export the action
    /// requires. Returns whether the editor should close.
    /// </summary>
    private async Task<bool> HandleCommitAsync(AnnotationEditingResult result)
    {
        if (_commit is null)
        {
            return false;
        }

        try
        {
            bool shouldClose = await _commit.CommitAsync(_currentRecord, result, _currentEditSession, async () =>
            {
                if (_currentRecord is not null) return (_currentRecord, _currentEditSession);
                if (_persistence is null || EditorWrite is not { } write)
                    throw new InvalidOperationException("Capture draft persistence is unavailable.");
                write.Lease = _commit.BeginEditSession(write.Pending);
                try
                {
                    write.Saved = await _persistence.PersistPendingOriginalAsync(write.Pending,
                        write.RecoveryOriginal ?? throw new InvalidOperationException("Original capture pixels are unavailable."));
                    write.RecoveryOriginal = null;
                    _lastCapture = write.Saved.Id;
                    return (write.Saved, write.Lease);
                }
                catch
                {
                    write.Lease.Dispose();
                    write.Lease = null;
                    throw;
                }
            }, namingRecord: _pendingRecord);
            if (shouldClose)
            {
                _tray?.SetCaptureCount(_queue?.Count ?? 0);
            }

            return shouldClose;
        }
        catch (Exception ex)
        {
            _log?.LogError(ex, "Could not finalise the annotated capture");
            _storeRating?.RecordCapture(succeeded: false);
            string title = UiText.Get("Text_C1A40373A077");
            string message = MyCapture.App.Themes.ThemedDialog.RecoveryMessage(ex);
            // Done may already have taken the editor off the screen. It comes back with the failure,
            // but possibly behind the app the user went on to, and a capture session drops ordinary
            // notices, so the failure answers the Done command at once.
            if (_overlay?.IsEditorFinishingOutOfSight == true) ShowCommandNotice(title, message, TrayBalloonKind.Error);
            else _tray?.ShowBalloon(title, message, TrayBalloonKind.Error);

            // A finalise failure keeps the editor open so the user can retry rather than
            // silently losing their annotations.
            return false;
        }
    }

    /// <summary>
    /// After any editor's quick save has written its file, names it in the shared notification card
    /// with a way to its folder, unless "Notify after quick save" is off.
    /// </summary>
    private void AnnounceQuickSave(string path)
    {
        if (_settings?.General.NotifyOnQuickSave != true) return;
        _shellPresenter?.ShowQuickSaved(path, OpenQuickSaveFolder);
    }

    private void OpenQuickSaveFolder(string folder)
    {
        try
        {
            ExplorerLauncher.OpenFolder(folder);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException
                                   or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _log?.LogWarning(ex, "Could not open the quick-save folder");
            ShowCommandNotice(UiText.Get("QuickAccess.Saved"), UiText.Get("Storage_OpenFolderFailed"), TrayBalloonKind.Warning);
        }
    }

    private void OnAnnotationEditingCompleted(
        object? sender,
        AnnotationEditingResult e)
    {
        _log?.LogInformation(
            "Annotation editing committed ({Action}): {Width}x{Height} bitmap with {ItemCount} item(s)",
            e.Action,
            e.SelectedBitmap.PixelWidth,
            e.SelectedBitmap.PixelHeight,
            e.Document.Items.Count);

        // The commit itself (flatten/persist/clipboard/export) completed before the editor
        // closed. Nothing remains except to release the in-flight record.
        _currentEditSession?.Dispose();
        EditorWrite = null;
    }

    /// <summary>
    /// Region video recording entry point. Toggles: a running recording is stopped, otherwise
    /// a new region is chosen. Never throws into the message pump.
    /// </summary>
    private async void HandleRecordRegion()
    {
        if (_recorder is null) return;
        string mode = UiText.Get("Text_4F5AF20FAA6E");
        if (_storeInstallationPending || _preparingExit)
        {
            ReportCaptureBlock(CaptureGuard.Find(ReadCaptureGuardState(), GlobalHotkeyCommand.RecordRegion), mode, recording: true);
            return;
        }

        if (!_recorder.HasRecordingSession)
        {
            await WaitForEditorFinishedAsync();
            if (!await WaitForCaptureSavedAsync()) return;
        }
        DismissQuickAccessForCapture();
        _shellPresenter?.DismissForCapture();
        // A running recording stops or reports its own state; a new one waits for a still capture in progress.
        if (!_recorder.HasRecordingSession && CaptureGuard.Find(ReadCaptureGuardState(), GlobalHotkeyCommand.RecordRegion) is var block and not CaptureBlock.None)
        {
            ReportCaptureBlock(block, mode, recording: true);
            return;
        }

        try
        {
            _tray?.SetState(TrayIconState.Capturing);
            _recorder.Toggle();
        }
        catch (Exception ex)
        {
            _log?.LogError(ex, "Could not start region recording");
            _tray?.SetState(TrayIconState.Error);
            ShowCommandNotice(
                UiText.Get("Text_48C3B6EBA637"),
                MyCapture.App.Themes.ThemedDialog.RecoveryMessage(ex),
                TrayBalloonKind.Error);
            CompleteWelcomeCaptureAnnouncement();
        }
    }

    /// <summary>
    /// Persists a still image the user extracted and annotated from a recorded frame, reusing
    /// the exact capture persistence/commit path so it lands in the gallery as a first-class
    /// capture with a preserved layer document.
    /// </summary>
    private MyCapture.App.Recording.FrameImageCommitSession CreateRecordedFrameCommitHandler()
    {
        CaptureRecord? record = null;
        CaptureEditSession? editSession = null;

        async Task<bool> CommitAsync(AnnotationEditingResult result)
        {
            if (_persistence is null || _commit is null)
            {
                return false;
            }

            // Copy only reaches the clipboard; the frame enters the library on Done or a save.
            if (record is null && result.Action != EditorCommitAction.CopyToClipboard)
            {
                try
                {
                    record = await _persistence.PersistOriginalAsync(
                        result.SelectedBitmap,
                        result.Frame.KnownScale,
                        sourceWindowTitle: result.SourceWindowTitle ?? string.Empty,
                        sourceMonitor: result.Frame.Monitor?.DeviceName ?? string.Empty);
                    editSession = _commit.BeginEditSession(record);
                }
                catch (Exception ex)
                {
                    _log?.LogError(ex, "Could not persist the original image from a recorded frame");
                    _tray?.ShowBalloon(
                        UiText.Get("Text_EB29C2038682"),
                        UiText.Get("Text_7C7E6C9D8CD7"),
                        TrayBalloonKind.Error);
                }
            }

            try
            {
                // A retry can rotate/crop the frame again. Commit its base with its layers and
                // render in the same transaction, even when the first action already persisted.
                bool shouldClose = await _commit.CommitAsync(record, result, editSession, replaceOriginal: true);
                if (shouldClose)
                {
                    _tray?.SetCaptureCount(_queue?.Count ?? 0);
                }

                return shouldClose;
            }
            catch (Exception ex)
            {
                _log?.LogError(ex, "Could not commit an image edited from a recorded frame");
                _tray?.ShowBalloon(
                    UiText.Get("Text_E87551A1A39F"),
                    MyCapture.App.Themes.ThemedDialog.RecoveryMessage(ex),
                    TrayBalloonKind.Error);
                return false;
            }
        }

        return new MyCapture.App.Recording.FrameImageCommitSession(
            CommitAsync,
            () =>
            {
                editSession?.Dispose();
                editSession = null;
            });
    }

    private void OnRecordedFrameImageCaptured(
        object? sender,
        MyCapture.App.Recording.AnnotationFrameCapturedEventArgs e)
    {
        _log?.LogInformation(
            "Recorded-frame image commit completed ({Action}, {Width}x{Height})",
            e.Result.Action,
            e.Result.SelectedBitmap.PixelWidth,
            e.Result.SelectedBitmap.PixelHeight);
        _tray?.SetCaptureCount(_queue?.Count ?? 0);
    }

    private void InitializeQueue()
    {
        if (_services is null || _settings is null)
        {
            return;
        }

        // Honour a relocated captures directory before anything reads or writes it.
        AppPaths paths = ResolveCapturePaths(_services.GetRequiredService<AppPaths>(), _settings.Queue);

        var queue = new CaptureQueue(
            paths,
            _settings.Queue,
            _services.GetRequiredService<ILogger<CaptureQueue>>());
        using IDisposable startupEviction = queue.SuspendEviction();

        _libraryRecovery = new RecoverableLibraryService(queue, paths, new WindowsRecycleBin(),
            _services.GetRequiredService<ILogger<RecoverableLibraryService>>());
        _libraryRecovery.ConnectAutomaticMaintenance(CanAutomaticallyRemoveCapture, result =>
        {
            if (result.RemovedCount <= 0) return;
            _galleryWindow?.RefreshFromQueue();
            if (_tray?.IsInitialized == true) _tray.SetCaptureCount(queue.Count);
        });
        if (s_residentProbe?.LibraryFirstPage == true) _libraryFirstPageQueueLoadStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        queue.Load();
        if (s_residentProbe?.LibraryFirstPage == true) _libraryFirstPageQueueLoadFinished = System.Diagnostics.Stopwatch.GetTimestamp();

        _queue = queue;
        _capturePaths = paths;
        _persistence = new CapturePersistenceService(
            queue,
            paths,
            () => _settings!.Queue,
            _services.GetRequiredService<ILogger<CapturePersistenceService>>());
        _commit = new CaptureCommitService(
            _persistence,
            () => _settings!,
            () => paths,
            _services.GetRequiredService<ILogger<CaptureCommitService>>());
        _commit.PinImage = (saved, provenance) =>
            (_pins ?? throw new InvalidOperationException("Pinning is unavailable.")).PinImage(
                saved.Image, provenance, new PinCaptureLink(saved.Id, saved.Revision));
        _commit.PinFailed = NotifyPinFailed;
        _commit.PersistExportSettings = () => _services.GetRequiredService<SettingsStore>().SaveInBackground(
            _settings!.DeepClone(), "Could not persist image export preferences");
        _commit.QuickSaved += path => _ = Dispatcher.BeginInvoke(new Action(() => AnnounceQuickSave(path)));
        SubscribeSavedLocationReceipt(_commit);
        _videoLibrary = new MyCapture.App.Recording.VideoLibraryService(
            queue,
            paths,
            _services.GetRequiredService<ILogger<MyCapture.App.Recording.VideoLibraryService>>());
        _videoFrameCapture = new MyCapture.App.Recording.VideoFrameCaptureService(queue, _persistence, _videoLibrary.IsWriting)
        {
            PinImage = (image, provenance, link) =>
                (_pins ?? throw new InvalidOperationException("Pinning is unavailable.")).PinImage(image, provenance, link),
        };
        _videoLibrary.VideoAdded += (_, _) =>
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                _tray?.SetCaptureCount(_queue?.Count ?? 0);
                _galleryWindow?.RefreshFromQueue();
            }));
        _videoLibrary.VideoUpdated += (_, record) =>
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                _galleryWindow?.RefreshFromQueue(record.Id)));

        _galleryController = new GalleryController(
            queue,
            _services.GetRequiredService<ILogger<GalleryController>>()) { Recovery = _libraryRecovery };
        _reeditLoader = new GalleryReeditLoader(
            queue,
            _services.GetRequiredService<ILogger<GalleryReeditLoader>>());
    }

    private void MaintainHistory()
    {
        try
        {
            _queue?.RequestAutomaticMaintenance();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.LogWarning(ex, "Could not finish managed history retention");
        }
    }

    private void RequestAutomaticIndexing()
    {
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(RunAutomaticIndexing));
    }

    private async void RunAutomaticIndexing()
    {
        _indexingRequested = true;
        if (s_residentProbe?.SkipIndexing == true) return;
        if (_indexingRunning || _automaticIndexer is null || _indexingCancellation.IsCancellationRequested || _legacyImportPreparing)
        {
            return;
        }
        // Text is not kept with captures: turning that on again asks for a new pass.
        if (!_automaticIndexer.StoresText) return;
        _indexingRunning = true;
        CancelIdleMemoryReclamation();
        try
        {
            while (_indexingRequested && !_indexingCancellation.IsCancellationRequested && !_legacyImportPreparing)
            {
                _indexingRequested = false;
                using var passCancellation = CancellationTokenSource.CreateLinkedTokenSource(_indexingCancellation.Token);
                _automaticIndexingPassCancellation = passCancellation;
                try
                {
                    var outcome = await _automaticIndexer.IndexMissingAsync(
                        cancellationToken: passCancellation.Token, automatic: true);
                    if (outcome == OcrIndexingOutcome.Deferred)
                    {
                        // Poll only while there is deferred work. Keep the indexer's gate
                        // free for manual requests, imports and library maintenance.
                        _indexingDeferred = true;
                        ScheduleIdleMemoryReclamation();
                        try
                        {
                            do { await Task.Delay(TimeSpan.FromSeconds(2), passCancellation.Token); }
                            while (await _automaticIndexer.ShouldDeferAutomaticPass!());
                        }
                        finally
                        {
                            _indexingDeferred = false;
                            CancelIdleMemoryReclamation();
                        }
                        passCancellation.Token.ThrowIfCancellationRequested();
                        _indexingRequested = true;
                    }
                }
                catch (OperationCanceledException) when (passCancellation.IsCancellationRequested) { return; }
                finally { _automaticIndexingPassCancellation = null; }
                _galleryWindow?.RefreshFromQueue();
            }
        }
        catch (Exception ex)
        {
            // Automatic indexing must never interrupt capture or open an OCR dialog.
            _log?.LogWarning(ex, "Automatic capture indexing did not complete");
        }
        finally
        {
            _indexingRunning = false;
            ScheduleIdleMemoryReclamation();
        }
    }

    /// <summary>The taskbar can take seconds to answer, so the icon changes only once the selector takes input.</summary>
    private void OnSelectorShown() => _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
    {
        if (_overlay?.IsActive == true) _tray?.SetState(TrayIconState.Capturing);
    }));

    /// <summary>
    /// Hands every shortcut to the other programs, or takes them back. Nothing is saved, so the next start
    /// has them on; the tray's menu and tooltip say that they are off.
    /// </summary>
    private void PauseOrResumeHotkeys()
    {
        if (_hotkeys is null || _tray is null) return;
        _hotkeys.SetPaused(!_hotkeys.IsPaused);
        _tray.SetHotkeysPaused(_hotkeys.IsPaused);
        if (_hotkeys.IsPaused) return;
        // Another program may have taken a shortcut in the meantime, or given one back.
        if (_hotkeys.Failures.Count > 0) ShowStartupHotkeyNotification();
        else RestoreTrayAfterCapture();
    }

    private void RestoreTrayAfterCapture()
    {
        if (_hotkeys?.Failures.Count > 0)
        {
            _tray?.SetState(TrayIconState.Error);
        }
        else if (_recorder?.IsActive == true)
        {
            _tray?.SetState(TrayIconState.Capturing);
        }
        else
        {
            _tray?.SetState(TrayIconState.Idle);
        }
    }

    /// <summary>Copies pin text directly without opening the OCR result window.</summary>
    private async void OnPinOcrRequested(object? sender, System.Windows.Media.Imaging.BitmapSource image)
    {
        if (sender is not PinWindow pin) return;
        bool? outcome = await CopyPinTextAsync(pin, image, _ocrService, _settings?.Ocr ?? new OcrSettings(), _log);
        // No text and superseded requests do not count as a user-visible copy attempt.
        if (outcome.HasValue) _storeRating?.RecordCapture(succeeded: outcome.Value);
    }

    internal static async Task<bool?> CopyPinTextAsync(PinWindow pin, System.Windows.Media.Imaging.BitmapSource image,
        IOcrService? ocr, OcrSettings settings, ILogger? log)
    {
        if (pin.IsClosed || !ReferenceEquals(pin.PinnedContent.Image, image)) return null;
        var request = new PinWindow.DelayedTextCopy(pin);
        bool copied = false;
        bool refused = false;
        try
        {
            if (ocr is not null)
            {
                copied = await PinTextCopyService.CopyAsync(image, ocr, async text =>
                {
                    bool done = await request.CommitAsync(text);
                    refused = !done;
                    return done;
                }, settings);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log?.LogWarning(ex, "Could not copy text from pinned image");
            refused = true;
        }
        if (!request.Current) return null;
        pin.ReportOriginalTextCopyResult(copied);
        return copied || refused ? copied : null;
    }

    /// <summary>Flips the tray to Busy during recognition and restores the prior state after.</summary>
    private void SetOcrBusy(bool busy)
    {
        _ocrMemoryBusy = busy;
        if (busy) CancelIdleMemoryReclamation();
        else ScheduleIdleMemoryReclamation();
        if (_tray is null)
        {
            return;
        }

        if (busy)
        {
            _tray.SetState(TrayIconState.Busy);
        }
        else
        {
            RestoreTrayAfterCapture();
        }
    }

    private void HandleGalleryRequested()
    {
        if (_storeInstallationPending || _preparingExit) return;
        CancelIdleMemoryReclamation();
        _log?.LogInformation("Gallery activation requested");

        GalleryWindow? window = EnsureGalleryWindow();
        if (_onboardingWindow?.CurrentStep == WelcomeStep.Library && _onboardingWindow.Session.CaptureId is { } id)
            window?.OpenCapture(id, edit: false);
        else window?.ShowGallery();
        if (window?.IsVisible == true) _onboardingWindow?.NotifyLibraryOpened();
    }

    /// <summary>
    /// Lazily builds the one reusable gallery window. Returns <see langword="null"/> when the
    /// queue is not yet ready (an activation arriving before initialisation completes).
    /// </summary>
    private GalleryWindow? EnsureGalleryWindow()
    {
        if (_galleryWindow is not null)
        {
            return _galleryWindow;
        }

        if (_services is null
            || _queue is null
            || _capturePaths is null
            || _galleryController is null
            || _reeditLoader is null
            || _commit is null
            || _videoLibrary is null
            || _ocrPresenter is null
            || _settings is null)
        {
            return null;
        }

        AppPaths paths = _capturePaths;
        CaptureQueue galleryQueue = _queue;
        GalleryViewModel viewModel;
        using (var timing = _libraryFirstPageTiming?.Begin("gallery-viewmodel-create-configure"))
        {
            viewModel = new GalleryViewModel(
                _galleryController,
                record => Path.Combine(galleryQueue.GetDirectory(record), CaptureFileNames.Thumbnail),
                () => _settings!.Queue.ThumbnailLongEdge,
                imageRetentionHours: () => _settings!.Queue.ImageRetentionHours);
            viewModel.ConfigureAsyncThumbnailPathRequests(
                record => GalleryThumbnailLoader.CreateQueuePathRequest(galleryQueue, record));
            timing?.Complete();
        }

        OcrIndexingService ocrIndexing = _automaticIndexer
            ?? throw new InvalidOperationException("Capture indexing is unavailable.");

        GalleryWindow window;
        using (var timing = _libraryFirstPageTiming?.Begin("gallery-window-constructor"))
        {
            window = new GalleryWindow(
                viewModel,
                _galleryController,
                _reeditLoader,
                _commit,
                _queue,
                _videoLibrary,
                paths,
                _services.GetRequiredService<ILoggerFactory>(),
                _ocrPresenter!,
                () => _settings!.Ocr,
                ocrIndexing,
                _privacyRedactionService
                    ?? throw new InvalidOperationException("Privacy redaction is unavailable."),
                _services.GetRequiredService<ILogger<GalleryWindow>>());
            timing?.Complete();
        }
        if (_libraryFirstPageTiming is { } observer)
        {
            if (window.OpenTimingObserverForTest is not null)
                throw new InvalidOperationException("Gallery timing observer already installed.");
            observer.SubscribedToGallery(window.MetadataWidthChecks);
            window.OpenTimingObserverForTest = observer.ObserveGallery;
        }

        // A re-edit commit finalises against the same record; keep the tray count in sync.
        window.FrameCaptureService = _videoFrameCapture;
        window.FrameImageCommitHandlerFactory = CreateRecordedFrameCommitHandler;
        ConfigureEngagementWindow(window);
        window.Activated += (_, _) => _onboardingWindow?.NotifyLibraryOpened();
        window.CaptureChanged += (_, _) => _tray?.SetCaptureCount(_queue?.Count ?? 0);
        window.ImagesCombined += QueueCombinedSave;
        window.FloatRequested += (_, source) => _pins?.PinImage(source.Image, source.Provenance, source.Link);
        // Header toolbar commands mirror the tray entries so capture/recording are reachable
        // without the global hotkeys or the tray icon.
        window.CaptureRegionRequested = () => HandleCaptureRequested();
        window.ReadHotkeys = () => _settings!.Hotkeys;
        window.RecordRegionRequested = HandleRecordRegion;
        window.ConfigureDetailsPanePersistence(_settings!.General.LibraryDetailsCollapsed, collapsed =>
        {
            bool previous = _settings!.General.LibraryDetailsCollapsed;
            if (previous == collapsed) return;
            _settings.General.LibraryDetailsCollapsed = collapsed;
            try { _services.GetRequiredService<SettingsStore>().Save(_settings); }
            catch (Exception error)
            {
                _settings.General.LibraryDetailsCollapsed = previous;
                _log?.LogWarning(error, "Library details pane state was not saved");
            }
        });

        _galleryWindow = window;
        return window;
    }

    private void HandleSettingsRequested()
    {
        if (_preparingExit) return;
        if (_storeInstallationPending)
        {
            // Reopen the existing progress surface without creating/reloading a settings draft.
            if (_settingsWindow is { } progress)
            {
                progress.Show();
                if (progress.WindowState == WindowState.Minimized) progress.WindowState = WindowState.Normal;
                _ = progress.Activate();
            }
            return;
        }
        _log?.LogInformation("Settings window requested");

        SettingsWindow? window = EnsureSettingsWindow();
        window?.ShowSettings();
    }

    /// <summary>
    /// Lazily builds the one reusable settings window. Returns <see langword="null"/> when
    /// the shell is not yet ready (settings/apply service unavailable).
    /// </summary>
    private SettingsWindow? EnsureSettingsWindow()
    {
        if (_settingsWindow is not null)
        {
            return _settingsWindow;
        }

        if (_services is null || _settings is null || _settingsApply is null)
        {
            return null;
        }

        var window = new SettingsWindow(
            () => _settings!,
            next => _settingsApply!.Apply(next),
            _services.GetRequiredService<ILogger<SettingsWindow>>(),
            () => _services.GetRequiredService<SettingsStore>(),
            applyDraft: (next, folderEdited, exportReplaced) => _settingsApply!.Apply(next, folderEdited, exportReplaced));
        window.WatermarkImageFolder = Path.Combine(
            (_capturePaths ?? _services.GetRequiredService<AppPaths>()).DataRoot, StampStore.FolderName);
        window.RecordingWatermarkLocked = () => _recorder?.IsWatermarkLocked == true;
        window.PreviewLibraryRemoval = limits => _queue?.PreviewAutomaticRemoval(limits, DateTimeOffset.Now) ?? default;
        window.CanAskQuestions = () => !_preparingExit && !_shutdownRequested;

        ConfigureEngagementWindow(window);
        ConfigureLegacyImportWindow(window);
        window.FirstUseGuideRequested += (_, _) => ShowOnboardingAgain();
        window.StoreReviewOpened = () => _storeRating?.NoteManualReviewOpened();
        window.FileLog = _fileLog;
        TextTranslationService translation = _services.GetRequiredService<TextTranslationService>();
        window.DeleteTranslationModel = translation.DeleteModelAsync;
        window.TranslationModelBytes = () => _services.GetRequiredService<TranslationModelStore>().InstalledBytes;

        ConfigureStoredText(window);
        window.ReadableLanguages = () => _ocrService?.SupportedLanguages;

        // Keep the tray state in sync after an apply (a hotkey collision flips it to Error).
        window.Applied += (_, _) => RestoreTrayAfterCapture();
        window.Applied += OnPinSessionSettingsApplied;
        window.Activated += (_, _) => FollowWindowsStartup();
        OcrQuality lastOcrQuality = _settings.Ocr.Quality;
        window.Applied += (_, _) =>
        {
            OcrQuality quality = _settings?.Ocr.Quality ?? OcrQuality.Fast;
            if (lastOcrQuality != quality)
            {
                lastOcrQuality = quality;
                // A quality without PP-OCR no longer needs the models being prepared.
                _ocrModelPreparation.CancelForQuality(quality);
                if (OcrQualityProfile.UseNeuralModel(quality))
                    StartOcrModelDownload(isBackground: false);
            }
        };

        _settingsWindow = window;
        return window;
    }

    private void StartOcrModelDownload(bool isBackground = true, bool deferForBatterySaver = false)
    {
        if (!AppArchitecture.SupportsNeuralOcr) return;
        if (_services is null || _shutdownRequested)
        {
            return;
        }

        OcrModelStore store = _services.GetRequiredService<OcrModelStore>();
        OcrQuality quality = OcrQualityNames.Normalize(_settings?.Ocr.Quality ?? OcrQuality.Fast);
        var download = new OcrModelDownloadCoordinator(store, new WindowsOcrDownloadEnvironment());
        _ = _ocrModelPreparation.StartAsync(async token =>
        {
            try
            {
                // Download only. Session creation stays on the first Accurate OCR so a
                // native ONNX fault during startup cannot take down the tray process.
                if (await download.EnsureAsync(quality, isBackground, token, deferForBatterySaver).ConfigureAwait(false)
                    && !Dispatcher.HasShutdownStarted && !token.IsCancellationRequested)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (_ocrPresenter?.Window is { IsVisible: true } window) window.RefreshAccuracy();
                    }, DispatcherPriority.Background, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _log?.LogWarning(ex, "Background OCR model download failed");
            }
        });
    }

    private void StartCapturePrewarm()
    {
        if (_services is null)
        {
            return;
        }

        ScreenCaptureEngine captureEngine = _services.GetRequiredService<ScreenCaptureEngine>();
        if (s_residentProbe?.Has("no-engine-prewarm") != true) _libraryFirstPageTiming?.Queued("engine-prewarm");
        if (s_residentProbe?.Has("no-engine-prewarm") != true) _ = Task.Run(() =>
        {
            try
            {
                using var timing = _libraryFirstPageTiming?.Begin("engine-prewarm");
                if (s_longRunPrivacy is { } privacy) privacy.PrewarmSyntheticPixel();
                else captureEngine.Prewarm();
                timing?.Complete();
            }
            catch (Exception ex)
            {
                // Warm-up is an optimization, never a startup requirement.
                _log?.LogDebug(ex, "Capture pipeline prewarm failed");
            }
        });

        // The selector's own first-use costs (mode bar templates, fonts, guide strips for this
        // desktop) are paid once while the app is idle after launch instead of on the first hotkey.
        _libraryFirstPageTiming?.Queued("overlay-prewarm-callback");
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            if (_overlay?.IsActive == true) return;
            try
            {
                if (s_residentProbe?.Has("no-overlay-prewarm") != true)
                {
                    using var timing = _libraryFirstPageTiming?.Begin("overlay-prewarm");
                    CaptureOverlayPrewarm.Run(MonitorEnumerator.GetVirtualDesktopBounds());
                    timing?.Complete();
                }
            }
            catch (Exception ex)
            {
                _log?.LogDebug(ex, "Capture selector prewarm failed");
            }

            // Reader/window-list first use runs on its own idle turn, after shell startup.
            _libraryFirstPageTiming?.Queued("reader-prewarm-callback");
            _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                if (_shutdownRequested || _overlay?.IsActive == true || _preparingAdvancedCapture
                    || s_residentProbe?.Has("no-reader-prewarm") == true) return;
                _ = PrewarmCaptureReadersAsync();
            }));

            // Preserve the probe's deeper selector variant.
            if (s_residentProbe is { } probe) RunProbePrewarmVariants(probe);

        }));
        StartEditorPrewarm();
    }

    private async Task PrewarmCaptureReadersAsync()
    {
        if (_services is null || _overlay is null) return;
        try
        {
            using var timing = _libraryFirstPageTiming?.Begin("reader-prewarm-async");
            await CaptureReaderPrewarm.RunAsync(
                () => s_longRunPrivacy is { } privacy
                    ? privacy.ReadWindows(MonitorEnumerator.GetVirtualDesktopBounds())
                    : _services.GetRequiredService<WindowCandidateService>()
                        .GetCandidates(MonitorEnumerator.GetVirtualDesktopBounds()),
                windows => _overlay.ReadPageUrls(windows),
                _overlay.ReadWindowSources is { } readApplications ? windows => readApplications(windows) : null);
            timing?.Complete();
        }
        catch (Exception ex)
        {
            _log?.LogDebug(ex, "Capture source reader prewarm failed");
        }
    }

    private void StartActivationListener()
    {
        _activationWait = ThreadPool.RegisterWaitForSingleObject(_activationSignal!, (_, _) =>
        {
            if (!Dispatcher.HasShutdownStarted)
            {
                _ = Dispatcher.BeginInvoke(
                    DispatcherPriority.Normal,
                    new Action(HandleGalleryRequested));
            }
        }, null, Timeout.Infinite, executeOnlyOnce: false);
    }

    private bool TryRunSelfTest(string[] args)
    {
        int exclusionIndex = FindSwitch(args, CaptureExclusionSelfTest.CommandLineSwitch);
        if (exclusionIndex >= 0)
        {
            string output = OutputDirectoryAfter(args, exclusionIndex, "mycapture-capture-exclusion");
            return RunSelfTest(output, CaptureExclusionSelfTest.ReportName, CaptureExclusionSelfTest.Run);
        }

        if (FindSwitch(args, VideoRangeDiagnosticPlan.CommandLineSwitch) >= 0
            || FindSwitch(args, VideoRangeDiagnosticPlan.ChildSwitch) >= 0)
        {
            VideoRangeArguments request;
            try { request = VideoRangeDiagnosticPlan.ParseArguments(args); }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
            {
                Shutdown(2);
                return true;
            }
            return RunSelfTest(request.OutputDirectory, VideoRangeDiagnosticPlan.ReportName,
                root => request.Cell is { } cell ? VideoRangeSelfTest.RunChild(root, cell) : VideoRangeSelfTest.Run(root));
        }

        int hotfixIndex = FindSwitch(args, HotfixUxSelfTest.CommandLineSwitch);
        if (hotfixIndex >= 0)
        {
            string output = OutputDirectoryAfter(args, hotfixIndex, "MyCapture-hotfix-ux-" + Guid.NewGuid().ToString("N"));
            return RunSelfTest(output, "hotfix-ux-report.txt", HotfixUxSelfTest.Run);
        }
        int capturePerformanceIndex = FindSwitch(args, CapturePerformanceSelfTest.CommandLineSwitch);
        if (capturePerformanceIndex >= 0)
        {
            string outputDirectory = OutputDirectoryAfter(args, capturePerformanceIndex, "mycapture-capture-performance");
            return RunSelfTest(outputDirectory, "capture-performance-report.txt", CapturePerformanceSelfTest.Run);
        }

        if (FindSwitch(args, Ux402SelfTest.CommandLineSwitch) >= 0)
        {
            Shutdown(Ux402SelfTest.Run());
            return true;
        }
        int storeLayersIndex = FindSwitch(args, StoreScreenshotSelfTest.LayersCommandLineSwitch);
        if (storeLayersIndex >= 0)
        {
            try
            {
                var request = StoreScreenshotSelfTest.ParseLayersArguments(args, storeLayersIndex);
                return RunSelfTest(request.Output, "store-layers-report.txt",
                    directory => StoreScreenshotSelfTest.RunLayers(directory, request.Language));
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine(ex.Message);
                Shutdown(2);
                return true;
            }
        }

        int storeShotsIndex = FindSwitch(args, StoreScreenshotSelfTest.CommandLineSwitch);
        if (storeShotsIndex >= 0)
        {
            string output = OutputDirectoryAfter(args, storeShotsIndex, "MyCapture-store-shots-" + Guid.NewGuid().ToString("N"));
            string? language = storeShotsIndex + 2 < args.Length ? args[storeShotsIndex + 2] : null;
            return RunSelfTest(output, "store-screenshots-report.txt", directory => StoreScreenshotSelfTest.Run(directory, language));
        }

        int uxIndex = FindSwitch(args, UxReviewSelfTest.CommandLineSwitch);
        if (uxIndex >= 0)
        {
            bool compareBaseline = FindSwitch(args, UxReviewSelfTest.CompareBaselineSwitch) >= 0;
            int exitCode;
            try
            {
                exitCode = UxReviewSelfTest.Run(compareBaseline);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceError("UX review failed: {0}", ex);
                exitCode = 2;
            }
            Shutdown(exitCode);
            return true;
        }

        int captureIndex = FindSwitch(args, CaptureSelfTest.CommandLineSwitch);
        if (captureIndex >= 0)
        {
            string outputDirectory = OutputDirectoryAfter(
                args,
                captureIndex,
                "mycapture-selftest");
            return RunSelfTest(
                outputDirectory,
                "selftest-report.txt",
                CaptureSelfTest.Run);
        }

        int hdrIndex = FindSwitch(args, HdrCaptureSelfTest.CommandLineSwitch);
        if (hdrIndex >= 0)
        {
            string outputDirectory = OutputDirectoryAfter(args, hdrIndex, "mycapture-hdr-capture");
            return RunSelfTest(outputDirectory, HdrCaptureSelfTest.ReportName, HdrCaptureSelfTest.Run);
        }

        int shellIndex = FindSwitch(args, ShellSelfTest.CommandLineSwitch);
        if (shellIndex >= 0)
        {
            string outputDirectory = OutputDirectoryAfter(
                args,
                shellIndex,
                "mycapture-shell-selftest");
            return RunSelfTest(
                outputDirectory,
                "shell-selftest-report.txt",
                ShellSelfTest.Run);
        }

        int ocrIndex = FindSwitch(args, OcrSelfTest.CommandLineSwitch);
        if (ocrIndex >= 0)
        {
            string outputDirectory = OutputDirectoryAfter(
                args,
                ocrIndex,
                "mycapture-ocr-selftest");
            return RunSelfTest(
                outputDirectory,
                "ocr-selftest-report.txt",
                OcrSelfTest.Run);
        }

        int pinStorageIndex = FindSwitch(args, PinStoragePerformanceSelfTest.CommandLineSwitch);
        if (pinStorageIndex >= 0)
        {
            string outputDirectory = OutputDirectoryAfter(args, pinStorageIndex, "mycapture-pin-storage-performance");
            return RunSelfTest(outputDirectory, "pin-storage-performance-report.txt", PinStoragePerformanceSelfTest.Run);
        }

        int recordingPerformanceIndex = FindSwitch(args, RecordingPerformanceSelfTest.CommandLineSwitch);
        if (recordingPerformanceIndex >= 0)
        {
            string outputDirectory = OutputDirectoryAfter(args, recordingPerformanceIndex, "mycapture-recording-performance");
            return RunSelfTest(outputDirectory, "recording-performance-report.txt", RecordingPerformanceSelfTest.Run);
        }

        int wgcBorderIndex = FindSwitch(args, WgcBorderSelfTest.CommandLineSwitch);
        if (wgcBorderIndex >= 0)
        {
            string outputDirectory = wgcBorderIndex + 1 < args.Length && !args[wgcBorderIndex + 1].StartsWith("--", StringComparison.Ordinal)
                ? args[wgcBorderIndex + 1] : string.Empty;
            return RunSelfTest(outputDirectory, WgcBorderSelfTest.ReportName, WgcBorderSelfTest.Run);
        }

        int recordingBackendsIndex = FindSwitch(args, RecordingBackendBenchmarkSelfTest.CommandLineSwitch);
        if (recordingBackendsIndex >= 0)
        {
            string outputDirectory = OutputDirectoryAfter(args, recordingBackendsIndex, "mycapture-recording-backends");
            return RunSelfTest(outputDirectory, "recording-backends-report.txt", RecordingBackendBenchmarkSelfTest.Run);
        }

        int recordingSoakIndex = FindSwitch(args, RecordingBackendBenchmarkSelfTest.SoakCommandLineSwitch);
        if (recordingSoakIndex >= 0)
        {
            string outputDirectory = OutputDirectoryAfter(args, recordingSoakIndex, "mycapture-recording-soak");
            return RunSelfTest(outputDirectory, "recording-soak-report.txt", RecordingBackendBenchmarkSelfTest.RunSoak);
        }

        int recordingIndex = FindSwitch(args, RecordingSelfTest.CommandLineSwitch);
        if (recordingIndex >= 0)
        {
            string outputDirectory = OutputDirectoryAfter(
                args,
                recordingIndex,
                "mycapture-recording-selftest");
            return RunSelfTest(
                outputDirectory,
                "recording-selftest-report.txt",
                RecordingSelfTest.Run);
        }

        int videoEditorIndex = FindSwitch(args, VideoEditorResponsivenessSelfTest.CommandLineSwitch);
        if (videoEditorIndex >= 0)
        {
            string outputDirectory = OutputDirectoryAfter(
                args,
                videoEditorIndex,
                "mycapture-video-editor-selftest");
            return RunSelfTest(
                outputDirectory,
                "video-editor-selftest-report.txt",
                VideoEditorResponsivenessSelfTest.Run);
        }

        int localizationIndex = FindSwitch(args, LocalizationSelfTest.CommandLineSwitch);
        if (localizationIndex >= 0)
        {
            return RunSelfTest(
                OutputDirectoryAfter(args, localizationIndex, "mycapture-localization-selftest"),
                "localization-selftest-report.txt",
                LocalizationSelfTest.Run);
        }
        int settingsIndex = FindSwitch(args, SettingsSelfTest.CommandLineSwitch);
        if (settingsIndex >= 0)
        {
            string outputDirectory = OutputDirectoryAfter(
                args,
                settingsIndex,
                "mycapture-settings-selftest");
            return RunSelfTest(
                outputDirectory,
                "settings-selftest-report.txt",
                SettingsSelfTest.Run);
        }

        int advancedIndex = FindSwitch(args, AdvancedCaptureSelfTest.CommandLineSwitch);
        if (advancedIndex >= 0)
        {
            string outputDirectory = OutputDirectoryAfter(
                args,
                advancedIndex,
                "mycapture-advanced-selftest");
            return RunSelfTest(
                outputDirectory,
                "advanced-selftest-report.txt",
                AdvancedCaptureSelfTest.Run);
        }

        return false;
    }

    private bool RunSelfTest(
        string outputDirectory,
        string reportFileName,
        Func<string, int> test)
    {
        Shutdown(ExecuteSelfTest(outputDirectory, reportFileName, test));
        return true;
    }

    internal static int ExecuteSelfTest(
        string outputDirectory,
        string reportFileName,
        Func<string, int> test)
    {
        string? validatedRoot = null;
        try
        {
            validatedRoot = DiagnosticOutputPaths.Create(outputDirectory);
            return test(validatedRoot);
        }
        catch (Exception ex)
        {
            if (validatedRoot is not null)
            {
                try
                {
                    File.WriteAllText(
                        DiagnosticOutputPaths.Child(validatedRoot, reportFileName),
                        $"RESULT: FAIL (unhandled exception)\n\n{ex}");
                }
                catch (Exception reportError) when (reportError is IOException or UnauthorizedAccessException
                    or ArgumentException or NotSupportedException or System.Security.SecurityException)
                {
                }
            }

            return 2;
        }
    }

    private static int FindSwitch(string[] args, string commandLineSwitch) =>
        Array.FindIndex(
            args,
            argument => string.Equals(
                argument,
                commandLineSwitch,
                StringComparison.OrdinalIgnoreCase));

    private static string OutputDirectoryAfter(
        string[] args,
        int switchIndex,
        string defaultDirectoryName) =>
        switchIndex + 1 < args.Length
            ? args[switchIndex + 1]
            : Path.Combine(Path.GetTempPath(), defaultDirectoryName);

    private static ServiceProvider BuildServiceProvider()
    {
        var services = new ServiceCollection();
        AppPaths paths = ResolveAppPaths();
        // Source application icons persist beside the downloaded models; nothing reads them before a
        // library card, chip or pin asks, and every read runs on the cache's own background thread.
        MyCapture.App.Sources.SourceIconCache.Configure(paths.SourceIconsRoot);

        // Information and above also go to logs\mycapture.log under the same rule as the recent-error
        // list: numbers and code identifiers only, never message text, paths, titles or clipboard.
        var fileLog = new RollingFileLog(paths.LogsRoot);
        fileLog.Append(SafeLogLine.Session(DateTimeOffset.UtcNow));

        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Debug);
            builder.AddDebug();
            builder.AddProvider(new MyCapture.App.Diagnostics.RecentErrorLogProvider(MyCapture.App.Diagnostics.RecentErrorLog.Shared));
            builder.AddProvider(new RollingFileLogProvider(fileLog));
        });

        services.AddSingleton(paths);
        services.AddSingleton(fileLog);
        services.AddSingleton<SettingsStore>();
        services.AddSingleton<ILegacyLibraryMigrationService, LegacyLibraryMigrationService>();
        services.AddSingleton<ScreenCaptureEngine>();
        services.AddSingleton<WindowCandidateService>();
        services.AddSingleton<WindowTitleService>();
        services.AddSingleton<IScrollInputSink, NativeScrollInputSink>();
        services.AddSingleton(serviceProvider =>
        {
            ResidentLongRunPrivacy? privacy = s_longRunPrivacy;
            var coordinator = new CaptureOverlayCoordinator(
                serviceProvider.GetRequiredService<ScreenCaptureEngine>(),
                serviceProvider.GetRequiredService<WindowCandidateService>(),
                serviceProvider.GetRequiredService<ILogger<CaptureOverlayCoordinator>>(),
                acquireFrame: s_residentProbe is null ? null : AcquireProbeFrame,
                readWindowCandidates: privacy is null ? null : privacy.ReadWindows);
            if (privacy is not null)
            {
                coordinator.ReadPageUrls = privacy.ReadPages;
                coordinator.ReadWindowSources = privacy.ReadSources;
                coordinator.ReadEditorDocuments = null;
            }
            return coordinator;
        });
        services.AddSingleton<NativeMessageWindow>();
        services.AddSingleton(new TrayIconAssets(
            Path.Combine(AppContext.BaseDirectory, "Assets", "tray-idle.ico"),
            Path.Combine(AppContext.BaseDirectory, "Assets", "tray-capturing.ico"),
            Path.Combine(AppContext.BaseDirectory, "Assets", "tray-busy.ico"),
            Path.Combine(AppContext.BaseDirectory, "Assets", "tray-error.ico")));
        services.AddSingleton<TrayIconService>();
        services.AddSingleton<GlobalHotkeyService>();
        services.AddSingleton(serviceProvider => new OcrModelStore(
            serviceProvider.GetRequiredService<AppPaths>(),
            serviceProvider.GetRequiredService<ILogger<OcrModelStore>>()));
        services.AddSingleton(serviceProvider => new NeuralOcrEngine(
            serviceProvider.GetRequiredService<OcrModelStore>(),
            serviceProvider.GetRequiredService<ILogger<NeuralOcrEngine>>(),
            wholeSessionInitializing: s_longRunPrivacy is null ? null : ObserveLongRunNeuralSession,
            wholeResultObserved: s_longRunPrivacy is null ? null : ObserveLongRunNeural));
        services.AddSingleton<WindowsOcrService>();
        // OCR and text pins share the local translator; model downloads require an explicit install action.
        services.AddSingleton(serviceProvider => new TranslationModelStore(
            serviceProvider.GetRequiredService<AppPaths>(),
            serviceProvider.GetRequiredService<ILogger<TranslationModelStore>>()));
        services.AddSingleton(serviceProvider => new TextTranslationService(
            serviceProvider.GetRequiredService<TranslationModelStore>(),
            serviceProvider.GetRequiredService<ILogger<TextTranslationService>>()));
        services.AddSingleton(serviceProvider =>
        {
            // The Korean-to-English model is offered once its files are published in the catalog.
            TextTranslationService? koreanToEnglish = null;
            if (TranslationModelCatalog.KoreanToEnglish.IsPublished)
            {
                var store = new TranslationModelStore(serviceProvider.GetRequiredService<AppPaths>(),
                    serviceProvider.GetRequiredService<ILogger<TranslationModelStore>>(), TranslationModelCatalog.KoreanToEnglish);
                koreanToEnglish = new TextTranslationService(store,
                    serviceProvider.GetRequiredService<ILogger<TextTranslationService>>(), TranslationModelCatalog.KoreanToEnglish.ModelFiles);
            }
            return new PinTranslationEngines(serviceProvider.GetRequiredService<TextTranslationService>(), koreanToEnglish);
        });
        services.AddSingleton<IOcrService>(serviceProvider => new CodeOcrService(new CaptureOcrService(
            serviceProvider.GetRequiredService<WindowsOcrService>(),
            serviceProvider.GetRequiredService<NeuralOcrEngine>(),
            serviceProvider.GetRequiredService<ILogger<CaptureOcrService>>())));

        // Launch-at-login through the per-user Run key, or through the manifest startup task
        // in the Microsoft Store build, whose Run key writes are virtualized and never run.
        // The adapters are the only Windows-specific pieces; the logic is tested with fakes.
        if (MyCapture.Core.Platform.AppPackage.IsPackaged)
        {
            services.AddSingleton<IStartupRegistration>(_ => new PackagedStartupRegistration(new WindowsStartupTask()));
        }
        else
        {
            services.AddSingleton<IRunKeyStore, RegistryRunKeyStore>();
            services.AddSingleton<IStartupRegistration>(serviceProvider => new StartupRegistrationService(
                serviceProvider.GetRequiredService<IRunKeyStore>(),
                ResolveExecutablePath()));
        }

        return services.BuildServiceProvider();
    }


    /// <summary>
    /// Resolves the normal per-user storage root, with an explicit process-level override
    /// for portable deployments and isolated integration diagnostics.
    /// </summary>
    private static AppPaths ResolveAppPaths()
    {
        const string dataRootVariable = "MYCAPTURE_DATA_ROOT";
        if (s_residentProbe is { } probe) return AppPaths.CreateForRoot(probe.DataRoot);
        string? overrideRoot = Environment.GetEnvironmentVariable(dataRootVariable);
        return string.IsNullOrWhiteSpace(overrideRoot)
            ? AppPaths.CreateDefault()
            : AppPaths.CreateForRoot(Path.GetFullPath(overrideRoot));
    }

    /// <summary>
    /// Resolves the executable path the Run key should point at. Prefers the real process
    /// module path so a moved install reconciles to where it now lives.
    /// </summary>
    private static string ResolveExecutablePath()
    {
        string? module = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(module))
        {
            return module;
        }

        // Fall back to the packaged host next to the app base directory.
        return Path.Combine(AppContext.BaseDirectory, "MyCapture.exe");
    }

    private void OnDispatcherUnhandledException(
        object sender,
        DispatcherUnhandledExceptionEventArgs e)
    {
        _log?.LogError(e.Exception, "Unhandled exception on the dispatcher thread");

        // A capture tool that dies mid-annotation loses the user's work. Failing soft
        // keeps the tray alive so the queue and any remaining windows survive.
        if (_tray?.State != TrayIconState.Error) _tray?.SetState(TrayIconState.Error);
        if (!HasLostRendering(e.Exception)) (_errorDialogs ??= new UnhandledErrorDialogs()).Report(e.Exception);

        e.Handled = true;
    }

    /// <summary>
    /// An exception no handler caught off the dispatcher thread. The runtime still ends the process;
    /// this only records it and writes the file log out before that happens.
    /// </summary>
    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        _log?.LogCritical(e.ExceptionObject as Exception,
            "Unhandled exception off the dispatcher thread (terminating: {IsTerminating})", e.IsTerminating);
        _fileLog?.Flush(TimeSpan.FromSeconds(2));
        if (e.IsTerminating) RecordUnexpectedExit(e.ExceptionObject as Exception);
    }

    /// <summary>A faulted task nobody awaited. Recorded only; the runtime's own handling is unchanged.</summary>
    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e) =>
        _log?.LogError(e.Exception, "Unobserved task exception");

    protected override void OnExit(ExitEventArgs e)
    {
        _cpuReportCancellation?.Cancel();
        MarkUnexpectedExitNoticeForFinalExit();
        _memoryReclamationStopped = true;
        CancelIdleMemoryReclamation();
        _launchStatus?.Complete();
        _residentReady?.Dispose();
        _residentReady = null;
#if DEBUG
        _pinPreview?.Dispose();
#endif
        _updateTimer?.Stop();
        _updates?.Dispose();
        // Stop a model download in progress; completed, verified model files stay.
        _ocrModelPreparation.Close();
        _quickAccess?.Close();
        _flightSpareRelease?.Stop();
        _flightSpare?.Release();
        // A rating showing or its restoration still waiting for the idle UI is saved too.
        QueuePendingSettingsSavesForExit();
        if (_services?.GetService<SettingsStore>() is { } store
            && !store.WaitForPendingSaves(TimeSpan.FromSeconds(3)))
            _log?.LogWarning("Timed out waiting for preference saves on exit");
        HotkeyRecorder.CanRegister = null;
        ShortcutHelpWindow.CanShowHelp = () => true;
        AnnotationEditorPreferences.Read = null;
        AnnotationEditorPreferences.MainDisplayScale = null;
        ShortcutPresentation.ReadEnabled = null;
        AnnotationEditorPreferences.ReadShowSourceWindowTitle = null;
        AnnotationEditorPreferences.ReadPinHotkey = null;
        AnnotationEditorPreferences.Write = null;
        AnnotationEditorPreferences.StampFolder = null;
        AnnotationEditorPreferences.LibraryImages = null;
        TextRecognitionRoute.Show = null;
        TextRecognitionRoute.IsAvailable = null;
        _shellPresenter?.Dispose();
        _receiptKeyboard.Dispose();
        // Invalidate pending frame acquisition before tearing down tray/persistence services.
        // Native capture cannot be interrupted, but its late result must never open a window.
        _overlay?.Dispose();
        _historyMaintenance?.Stop();
        _indexingCancellation.Cancel();
        _log?.LogInformation(
            "MyCapture shutting down with code {ExitCode}",
            e.ApplicationExitCode);

        // Close the gallery for real: OnClosing otherwise cancels the close and hides it.
        try
        {
            _galleryWindow?.CloseForExit();
        }
        catch (InvalidOperationException)
        {
            // Window already torn down; nothing to do.
        }

        // Close the settings window for real: like the gallery, a normal close only hides it.
        try
        {
            _settingsWindow?.CloseForExit();
        }
        catch (InvalidOperationException)
        {
            // Window already torn down; nothing to do.
        }

        FinishPinSessionOnExit();
        // Close every pinned window so no top-most orphan survives the process, and drop the
        // closed-pin restore history so no screen content outlives it.
        try
        {
            _pins?.CloseAllForExit();
            _mermaidRenderer?.Dispose();
        }
        catch (InvalidOperationException)
        {
            // A pin already torn down; nothing to do.
        }

        // Cancel any in-flight OCR and close the shared result window.
        try
        {
            _ocrPresenter?.Dispose();
        }
        catch (InvalidOperationException)
        {
            // Window already torn down; nothing to do.
        }

        // Persist the index once more so any in-memory-only state (a final byte-count update)
        // is on disk. Every mutating operation already saves, so this is belt-and-braces.
        try
        {
            _queue?.Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.LogWarning(ex, "Could not save the capture index on exit");
        }

        _activationWait?.Unregister(null);
        _activationSignal?.Dispose();

        // Cancel any in-flight scrolling capture. The handler disposes the token source.
        CancellationTokenSource? scrolling = Interlocked.Exchange(ref _scrollCancellation, null);
        try
        {
            scrolling?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The capture handler already finished and disposed the source.
        }

        _services?.Dispose();
        // Media Foundation stays started from its first use to here (#243). After the services that
        // record and export: one still finishing keeps its lease, and its release shuts MF down.
        MyCapture.Platform.Recording.MediaFoundationPlatform.Shutdown();
        // Last: services log while they dispose. Dispose writes every queued line first.
        _fileLog?.Dispose();
        _launchFallbackLog?.Dispose();
        // Until here setup finds the event and waits for this exit instead of ending the process.
        _exitRequest?.Dispose();

        if (_singleInstanceMutex is not null)
        {
            try
            {
                _singleInstanceMutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Not the owner; nothing to release.
            }

            _singleInstanceMutex.Dispose();
        }

        if (_startAgainAfterExit) StartAgain();
        base.OnExit(e);
    }
}
