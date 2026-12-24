using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using System.Globalization;
using Microsoft.Win32;
using MyCapture.App.Ocr;
using MyCapture.App.Themes;
using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;
using MyCapture.Core.Undo;
using MyCapture.Core.Settings;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;

namespace MyCapture.App.Editing;

/// <summary>
/// The selected-image annotation workspace hosted by a standalone editor window.
/// </summary>
/// <remarks>
/// <para>
/// The source monitor frame remains attached to commit metadata, but the visual surface is built
/// from the selected bitmap only. This keeps surrounding desktop pixels out of the editor while
/// preserving physical-pixel annotation coordinates and editable object layers.
/// </para>
/// <para>
/// Layout: a top command bar on the same surface as the title bar (Undo/Redo, Crop and
/// Quick Redact on the left; Save to file, Copy and close, Pin and More on the right), a left rail
/// of drawing tools grouped by intent, a central image-only viewport, a contextual
/// fixed-height property row above the viewport, and a bottom status line that
/// reports results. Crop is a mode: while it is active the command bar becomes
/// rotate / ratio / auto trim / Apply / Cancel. Rotation is also available beside Crop in
/// the everyday command bar. There is no horizontal toolbar scrolling; compact commands retain their icon and
/// shortcut. Every icon control carries a tooltip, automation name, and keyboard
/// route, and the status region is an automation live region so screen readers hear each
/// gesture result.
/// </para>
/// <para>
/// Esc only ever steps back inside the editor (finish the text being typed, clear the
/// selection, return to the select tool); it never closes the window. Closing with the
/// title bar, Alt+F4 or Cancel asks before dropping unsaved edits.
/// </para>
/// </remarks>
internal sealed partial class AnnotationEditorControl : Grid
{
    private EditorTool _preferredTool = EditorTool.Rectangle;
    private bool _preferencesReady;
    private const double ToolRailWidth = 94;
    // Strength sliders sit beside an exact value box, so a short track is enough to drag; at this
    // width every single-type English configuration keeps its delete button on the one row.
    private const double InspectorSliderWidth = 40;

    private readonly AnnotationSourceMetadata _frame;
    private readonly BitmapSource _selectedBitmap;
    private readonly AnnotationImageStore _imageStore = new();
    private readonly InsertedImagePng _insertedPng = new();
    private readonly AnnotationBlurCache _blurCache;
    private readonly AnnotationEditorController _controller;
    private readonly AnnotationEditorSurface _surface;
    private readonly string? _sourceWindowTitle;
    private readonly MyCapture.Core.Capture.CaptureProvenance _provenance;
    private bool? _prewarmShowsCaptureSource;
    private Action<MyCapture.Core.Capture.CaptureProvenance>? _setPrewarmCaptureSource;
    private readonly Task<MyCapture.Core.Capture.CaptureProvenance>? _pendingProvenance;
    private readonly bool _showSourceWindowTitle;
    private readonly IPrivacyRedactionService? _privacyRedactionService;
    private readonly Grid _viewport = new();
    private readonly Canvas _overlayCanvas = new();
    private readonly Dictionary<EditorTool, ToggleButton> _toolButtons = new();
    private bool _mosaicDragging;
    private PointD _mosaicStart;
    private int _mosaicBlockSize = 12;
    private CropSelection? _crop;
    private PointD? _edgeCropStart;
    private Button _autoTrimButton = null!;
    private bool _autoTrimInProgress;
    private CancellationTokenSource? _autoTrimCts;
    private long _documentRevision;
    private FrameworkElement _cropSection = null!;
    private TextBox _cropWidth = null!;
    private TextBox _cropHeight = null!;
    private readonly HashSet<TextBox> _dirtyCropInputs = [];
    private readonly Dictionary<TextBox, (Border Border, TextBlock Message)> _cropInputErrors = [];
    private ComboBox _cropRatio = null!;
    internal CropSelection? PendingCrop => _crop;
    internal IReadOnlyDictionary<string, Action> ShortcutActions => _shortcutActions;
    private readonly Dictionary<string, Action> _shortcutActions = [];
    private readonly Dictionary<string, Action> _cropActions = [];

    private int _canvasWidth;
    private int _canvasHeight;
    private MonitorInfo? _frameMonitor;
    private double _frameElapsedMilliseconds;
    // How many times their stored size new marks are on this picture (see AnnotationSizes), and each size as
    // last remembered.
    private readonly double _markScale;
    private (double Pixels, double Stored) _strokeSize, _highlighterSize, _fontSize;
    private RectD _originalCropRegion;
    private int _rotationTurns;

    private Button _undoButton = null!;
    private Button _redoButton = null!;
    private Button _rotateLeftButton = null!;
    private Button _rotateRightButton = null!;
    private Button _editRotateLeftButton = null!;
    private Button _editRotateRightButton = null!;
    private StackPanel _rotationCommands = null!;
    private Border _cropRotationHost = null!;
    private Button _deleteButton = null!;
    private Button _redactButton = null!;
    private Button _copyTextButton = null!;
    private bool _textRecognitionInProgress;
    private Slider _thicknessSlider = null!;
    private ComboBox _strokeStyleComboBox = null!;
    private Slider _fillOpacitySlider = null!;
    private TextBlock _fillOpacityLabel = null!;
    private FrameworkElement _shapeStyleSection = null!;
    private Slider _fontSizeSlider = null!;
    private FrameworkElement _fontSizeSection = null!;
    private FrameworkElement _textStyleSection = null!;
    private ToggleButton _textBold = null!;
    private ToggleButton _textBackground = null!;
    private ToggleButton _textOutline = null!;
    private ComboBox _textFontFamily = null!;
    private FrameworkElement _fontFamilySection = null!;
    private bool _defaultTextBold;
    private bool _defaultTextBackground;
    private bool _defaultTextOutline = true;
    private readonly List<string> _recentFontFamilies = [];
    private Slider _blurSlider = null!;
    private FrameworkElement _blurSection = null!;
    private bool _syncingInspector;
    private Border _inspectorPanel = null!;
    private WrapPanel _swatchPanel = null!;
    private TextBox _customColorInput = null!;
    private FrameworkElement _colorSection = null!;
    private FrameworkElement _thicknessSection = null!;
    private TextBlock _inspectorTitle = null!;
    private TextBlock _statusText = null!;
    private Button _retryCopyButton = null!;
    private bool _savedCopyPending;
    private ClipboardCapture? _lastSavedCapture;
    private TextBlock _dimensionsText = null!;
    private FrameworkElement _editCommands = null!;
    private FrameworkElement _cropCommands = null!;
    private readonly List<IReadOnlyList<EditorTool>> _toolGroups = [];
    private FrameworkElement _stepSection = null!;
    private Border _stepPreview = null!;
    private Path _stepPreviewNumber = null!;
    private Path _stepPreviewOutline = null!;
    private readonly HangulShortcutRelay _hangulRelay;
    private DispatcherTimer? _hangulNoticeTimer;
    private long? _hangulNoticeShownAt;
    private EditorPointerTarget _pointerTarget;
    private int _cursorBaseSize = EditorCursors.DefaultBaseSize;
    private EditorCursorStyle _cursorStyle = EditorCursorStyle.White;

    private TextBox? _activeTextBox;
    private TextAnnotation? _editingText;
    // Distance from the live box's outer edge to its first glyph (see PlaceTextBox).
    private Point _liveTextInset;
    private double _liveTextWidth;
    // The live box's left edge with the scroll bar on its right (see UpdateLiveTextViewport).
    private double _liveTextLeft;
    private bool _completed;
    private bool _commitInProgress;
    private bool _redactionInProgress;
    private CancellationTokenSource? _redactionCts;
    // Reserve the command during a pending insert as well as the actual search.
    internal bool RedactionBusy => _redactionInProgress || _redactionCts is not null;

    internal AnnotationEditorControl(FrozenFrame frame, RectD bitmapRegion, BitmapSource selectedBitmap)
        : this(
            frame,
            bitmapRegion,
            selectedBitmap,
            initialDocument: null,
            initialAssets: null,
            privacyRedactionService: null)
    {
    }

    /// <summary>
    /// Creates the editor over <paramref name="selectedBitmap"/>, optionally seeded with an
    /// existing annotation layer and its decoded image assets so a stored capture can be
    /// re-edited from its unflattened original and live layer.
    /// </summary>
    /// <param name="initialDocument">
    /// A restored layer to edit, or <see langword="null"/> to start from an empty document.
    /// </param>
    /// <param name="initialAssets">
    /// Decoded, frozen pixels keyed by the layer's canonical <c>asset-XX.png</c> names, so
    /// the renderer can draw inserted images without re-reading the sidecar files.
    /// </param>
    internal AnnotationEditorControl(
        FrozenFrame frame,
        RectD bitmapRegion,
        BitmapSource selectedBitmap,
        AnnotationDocument? initialDocument,
        IReadOnlyDictionary<string, BitmapSource>? initialAssets,
        IPrivacyRedactionService? privacyRedactionService = null,
        string? sourceWindowTitle = null,
        MyCapture.Core.Capture.CaptureProvenance? provenance = null,
        Task<MyCapture.Core.Capture.CaptureProvenance>? pendingProvenance = null,
        Action<AnnotationEditorControl>? initializeHost = null,
        bool prewarm = false)
    {
        _prewarm = prewarm;
        _frame = AnnotationSourceMetadata.FromFrame(frame);
        _selectedBitmap = selectedBitmap ?? throw new ArgumentNullException(nameof(selectedBitmap));
        _privacyRedactionService = privacyRedactionService;
        // A frame/clipboard editor has no captured window title. Preserve that explicit
        // absence in the result instead of falling back to a synthetic record label.
        _sourceWindowTitle = sourceWindowTitle ?? string.Empty;
        _provenance = provenance ?? MyCapture.Core.Capture.CaptureProvenance.None;
        _pendingProvenance = pendingProvenance;
        _showSourceWindowTitle = AnnotationEditorPreferences.ReadShowSourceWindowTitle?.Invoke() == true;
        _frameMonitor = frame.Monitor;
        _frameElapsedMilliseconds = frame.ElapsedMilliseconds;
        _originalCropRegion = bitmapRegion.Normalized();

        _canvasWidth = Math.Max(1, selectedBitmap.PixelWidth);
        _canvasHeight = Math.Max(1, selectedBitmap.PixelHeight);

        // Seed decoded assets before wiring the renderer so restored image annotations draw
        // on the first paint.
        if (initialAssets is not null)
        {
            _imageStore.Seed(initialAssets);
        }

        AnnotationDocument document = initialDocument ?? AnnotationDocument.CreateFor(_canvasWidth, _canvasHeight);
        foreach (TextAnnotation text in document.Items.OfType<TextAnnotation>())
        {
            // A repair, not an edit: older versions cut text that outgrew its box.
            RepairedCaption |= TextAnnotationLayout.GrowToText(text);
        }

        var undo = new UndoStack();
        _controller = new AnnotationEditorController(document, undo)
        {
            TextFitter = TextAnnotationLayout.Measure,
            StepFontFitter = MeasureStepNumberFont,
        };
        _controller.UserArrowAdded += () => { PracticeSignals.NotifyArrowAdded(); NotifyPractice(PracticeEventKind.ArrowCommitted); };
        _controller.BaseWidthAtZeroTurns = selectedBitmap.PixelWidth;
        _controller.BaseHeightAtZeroTurns = selectedBitmap.PixelHeight;
        AnnotationDefaults defaults = AnnotationEditorPreferences.Read?.Invoke() ?? new AnnotationDefaults();
        _markScale = AnnotationSizes.ScaleOf(frame.KnownScale ?? AnnotationEditorPreferences.MainDisplayScale?.Invoke() ?? 1);
        _controller.StrokeColor = defaults.StrokeColor;
        // The settings contract is the editor's range: a width saved in settings is the width drawn.
        _controller.StrokeThickness = double.IsFinite(defaults.StrokeThickness)
            ? Math.Clamp(AnnotationSizes.OnCapture(defaults.StrokeThickness, _markScale), SettingsRanges.StrokeThickness.Min, SettingsRanges.StrokeThickness.Max) : 3;
        // Before the line style, which may ask for a wider one that is then remembered.
        _strokeSize = (_controller.StrokeThickness, defaults.StrokeThickness);
        // The controller keeps the highlighter's own width within 12 to 64 and reads anything else as 12.
        _controller.HighlighterThickness = AnnotationSizes.OnCapture(defaults.HighlighterThickness, _markScale);
        _highlighterSize = (_controller.HighlighterThickness, defaults.HighlighterThickness);
        _controller.HighlighterColor = defaults.HighlighterColor;
        _controller.HighlighterAlpha = defaults.HighlighterAlpha;
        _controller.ApplyStrokeStyle(Enum.IsDefined(defaults.StrokeStyle) ? defaults.StrokeStyle : AnnotationStrokeStyle.Solid);
        _controller.ApplyArrowHeads(defaults.ArrowHeads);
        _controller.ApplyFillTransparency(double.IsFinite(defaults.FillTransparency) ? Math.Clamp(defaults.FillTransparency, 0, 100) : 100);
        _controller.DefaultFontSize = double.IsFinite(defaults.FontSize)
            ? Math.Clamp(AnnotationSizes.OnCapture(defaults.FontSize, _markScale), SettingsRanges.FontSize.Min, SettingsRanges.FontSize.Max) : new AnnotationDefaults().FontSize;
        _fontSize = (_controller.DefaultFontSize, defaults.FontSize);
        _controller.StepSize = _controller.TopStepNumber?.Rect.Width ?? AnnotationSizes.OnCapture(AnnotationSizes.StepNumber, _markScale);
        _controller.DefaultFontFamily = string.IsNullOrWhiteSpace(defaults.FontFamily) ? AnnotationDefaults.DefaultFontFamily : defaults.FontFamily;
        _defaultTextBold = defaults.TextBold;
        _defaultTextBackground = defaults.TextBackground;
        _defaultTextOutline = defaults.TextOutline;
        _recentFontFamilies.AddRange(defaults.RecentFontFamilies ?? []);
        _controller.ApplyBlurRadius(defaults.BlurRadius);
        _mosaicBlockSize = defaults.MosaicBlockSize;
        if (Enum.TryParse(defaults.LastTool, out EditorTool lastTool) && Enum.IsDefined(lastTool)) _preferredTool = lastTool is EditorTool.Crop or EditorTool.Eraser ? EditorTool.Select : lastTool;
        _imageStore.PruneToReachable(document, undo);
        _blurCache = new AnnotationBlurCache(Dispatcher);
        var renderer = new AnnotationRenderer(_imageStore, _blurCache);

        var visualRegion = new RectD(0, 0, _canvasWidth, _canvasHeight);
        var visualFrame = new FrozenFrame(
            selectedBitmap,
            visualRegion,
            frame.Monitor,
            frame.ElapsedMilliseconds);
        _surface = new AnnotationEditorSurface(visualFrame, visualRegion, _controller, renderer)
        {
            SourceWindowTitle = _showSourceWindowTitle ? _sourceWindowTitle : null,
        };
        _blurCache.FrameReady += (_, _) => _surface.InvalidateVisual();
        _surface.FrameLayoutChanged += (_, _) =>
        {
            if (_activeTextBox is { } box) LayoutLiveTextBox(box);
            // A new zoom changes how many screen pixels the brush covers.
            RefreshBrushCursor();
        };

        SetResourceReference(BackgroundProperty, "Surface.Base");
        Focusable = true;
        FocusVisualStyle = null;
        // Window hosts supply their inherited typography and resources before the layout
        // children are attached. Standalone controls keep the ordinary detached path.
        initializeHost?.Invoke(this);
        BuildShortcutActions();
        // Second route for Hangul-mode shortcuts: jamo an IME still composes outside a text input.
        _hangulRelay = new HangulShortcutRelay(this, () => !IsTextInputFocused(), HandleShortcut, ShowHangulShortcutNotice);
        // A real host must be usable synchronously. Only the unshown idle host can
        // yield between constructing the toolbar, the workspace and its input handlers.
        if (!prewarm)
            foreach (Action step in LayoutSteps()) step();
    }

    private void InitializeInput()
    {
        DisableImeOutsideTextInputs(this);
        // Tool cursors follow the user's Windows pointer size and colour.
        _cursorBaseSize = EditorCursors.ReadBaseSize();
        _cursorStyle = EditorCursorStyle.Read();

        _controller.SelectionChanged += (_, _) => OnSelectionChanged();
        _controller.Undo.Changed += (_, _) => OnHistoryChanged();

        _viewport.MouseLeftButtonDown += OnSurfaceMouseDown;
        _viewport.PreviewMouseWheel += OnCanvasMouseWheel;
        AutomationProperties.SetHelpText(_viewport, UiText.Get("Editor.ZoomHint"));
        _viewport.MouseMove += OnSurfaceMouseMove;
        _viewport.MouseLeftButtonUp += OnSurfaceMouseUp;
        _viewport.MouseRightButtonDown += OnSurfaceRightDown;
        _viewport.MouseLeave += (_, _) => HidePointerPreview();
        _controller.VisualInvalidated += (_, _) =>
        {
            // SurfacePointerMove updates the active cursor and footprint once,
            // using the current image point without another hit test.
            if (_advancingPointer) return;
            SyncLiveTextInk();
            RefreshPointerFeedback();
        };
        PreviewKeyDown += (_, _) =>
        {
            CompleteWorkspaceEntrance();
            RefreshPointerModifiers();
        };
        PreviewKeyUp += (_, e) =>
        {
            if (HandleToolKeyUp(e)) e.Handled = true;
            RefreshPointerModifiers();
        };
        IsKeyboardFocusWithinChanged += (_, e) =>
        {
            if (e.NewValue is false) CancelTemporaryInput();
        };
        PreviewMouseDown += (_, _) => CompleteWorkspaceEntrance();
        _viewport.LostMouseCapture += (_, e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, _viewport) || _viewport.IsMouseCaptured) return;
            bool interrupted = PointerBusy;
            _edgeCropStart = null;
            _mosaicDragging = false;
            UpdateMosaicGesture(default);
            _controller.CancelGesture();
            RestoreInspectorHeightAfterGesture();
            if (_crop is { IsDragging: true }) { _crop.End(); RefreshCrop(); }
            if (interrupted) CancelTemporaryInput();
            RefreshPointerFeedback();
        };

        IsVisibleChanged += (_, args) =>
        {
            if (args.NewValue is false) CommitActiveText();
        };
        SizeChanged += (_, _) => { UpdateResponsiveLayout(); RefreshPointerFeedback(); };

        Loaded += (_, _) =>
        {
            StartSourceFileSizeRead();
            ResetMosaicAfterLoad();
            UpdateResponsiveLayout();
            AttachPointerWindow();
            Focus();
        };
        Unloaded += (_, _) =>
        {
            CompleteWorkspaceEntrance();
            CancelTemporaryInput();
            DetachPointerWindow();
            HidePointerPreview();
            UnloadSourceFileSize();
            CancelPendingMosaics();
            _autoTrimCts?.Cancel();
            _redactionCts?.Cancel();
            _redactionCts?.Dispose();
            _redactionCts = null;
            _imageInsertCts?.Cancel();
            _imageInsertCts?.Dispose();
            _imageInsertCts = null;
            _insertedPng.Clear();
            _hangulNoticeTimer?.Stop();
            RememberStampPlacement();
            _blurCache.Clear();
        };

        // SelectTool's batched update also synchronizes the initial property controls.
        SelectTool(_preferredTool);
        _preferencesReady = true;
        RefreshHistoryButtons();
    }

    /// <summary>Raised when a commit that closes the editor succeeded (Done, Save, Save As).</summary>
    internal event EventHandler<AnnotationEditingResult>? EditingCompleted;

    /// <summary>
    /// Raised when the user asks to close from inside the editor (the Cancel command). The
    /// host window confirms unsaved edits exactly as it does for its title bar close button.
    /// </summary>
    internal event EventHandler? CloseRequested;

    /// <summary>
    /// Invoked when the user asks to commit. The handler flattens and performs what the
    /// action requires (see <see cref="EditorCommitAction"/>) and returns whether it
    /// succeeded. For a closing action success closes the editor and <see langword="false"/>
    /// (a cancelled or failed save) leaves it open; Copy never closes, and the result only
    /// decides which outcome the status line reports.
    /// </summary>
    internal Func<AnnotationEditingResult, Task<bool>>? CommitRequested { get; set; }

    /// <summary>
    /// Whether closing now would lose work: a different document state from the last save,
    /// a caption still being typed, or a crop frame not yet applied. History truncation does
    /// not change the saved state.
    /// </summary>
    internal bool HasUnsavedChanges
    {
        get
        {
            if (_completed) return false;
            if (_activeTextBox is { } box && _editingText is { } text)
            {
                if (!string.Equals(box.Text, text.Text, StringComparison.Ordinal)) return true;
            }
            return HasMosaicWork || _controller.Undo.HasUnsavedChanges || DraftCrop is { } crop && crop.Region != crop.Bounds;
        }
    }

    /// <summary>Saves through the normal Done commit, which closes the editor once it succeeds.</summary>
    internal void SaveAndClose() => Commit(EditorCommitAction.Done);
    internal void PinAndClose()
    {
        if (!AllowsPin) return;
        // WM_HOTKEY can arrive without a WPF synchronization context.
        SynchronizationContext? previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher));
            Commit(EditorCommitAction.Pin);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    /// <summary>
    /// Tells the user, as the editor opens after a capture, that the capture has already been
    /// saved to the library and, when it was, copied to the clipboard.
    /// </summary>
    /// <remarks>Called by the capture flow only after both results are known.</remarks>
    internal void ShowCaptureReceipt(CaptureCopyResult copied)
    {
        if (_completed || _commitInProgress) return;
        SetStatus(copied.ReceiptText());
    }

    /// <summary>
    /// Says in the status line why a capture command the user just gave did not start. It replaces
    /// even the typing hint: the command came from outside the editor and its answer is shown here.
    /// </summary>
    internal void ShowCaptureBlocked(string message)
    {
        if (_completed || _statusText is null) return;
        _statusText.Text = message;
        RaiseStatusAutomationEvent();
    }

    internal BitmapSource DisplayedBitmap => _surface.Frame.Bitmap;

    internal Size DisplaySurfaceSize => _surface.RenderSize;

    /// <summary>Whether the status bar opens with a capture-source chip (part of the window chrome).</summary>
    internal bool ShowsCaptureSource => _prewarmShowsCaptureSource ?? _provenance.HasSource;

    internal void SetPrewarmCaptureSource(MyCapture.Core.Capture.CaptureProvenance provenance)
    {
        if (!_prewarm || _setPrewarmCaptureSource is null)
            throw new InvalidOperationException("Only a prewarm editor can change its synthetic capture source.");
        _prewarmShowsCaptureSource = provenance.HasSource;
        _setPrewarmCaptureSource(provenance);
    }

    /// <summary>Copies the same canvas, transforms, assets and title used by editor commits.</summary>
    internal Task<BitmapSource> RenderCurrentImageAsync()
    {
        Dispatcher.VerifyAccess();
        if (HasUnsettledMosaicWork) return RenderCurrentImageAfterMosaicsAsync();
        return RenderSnapshotAsync(CreateCurrentImageSnapshot(), _showSourceWindowTitle ? _sourceWindowTitle : null);
    }

    private Task<BitmapSource> RenderSnapshotAsync(AnnotationDocument snapshot, string? title)
    {
        var assets = _imageStore.DecodedFor(snapshot.Items.OfType<ImageAnnotation>().Select(item => item.AssetFileName));
        BitmapSource bitmap = _surface.Frame.Bitmap;
        return Threading.StaThreadTask.RunAsync(() => CaptureCommitService.Flatten(bitmap, snapshot, assets, title),
            "MyCapture Quick Access renderer");
    }

    internal RectD DisplayedRegion => _surface.CropRegion;

    /// <summary>
    /// The element that owns both pointer event handlers and mouse capture. Keeping these
    /// responsibilities on one element prevents WPF from rerouting drag move/up events to an
    /// ancestor and leaving a zero-size draft in the document.
    /// </summary>
    internal UIElement PointerInputElement => _viewport;

    internal bool IsPointerCaptured => _viewport.IsMouseCaptured;

    internal bool IsCommitInProgress => _commitInProgress && !_completed;

    /// <summary>
    /// A commit, privacy search or picked picture still being read is running. A picture counts
    /// because the synchronous insert it replaced had always finished before the window could
    /// close or the app could flush its drafts.
    /// </summary>
    internal bool IsEditingOperationInProgress => IsCommitInProgress || RedactionBusy || _pendingImageInserts > 0;

    /// <summary>Reading picked pictures is the only operation in progress, so a close can wait for it.</summary>
    internal bool IsOnlyReadingPictures => _pendingImageInserts > 0 && !IsCommitInProgress && !RedactionBusy;

    internal bool CapturePointer()
    {
        if (_simulatingPointer) return false;
        bool captured = _viewport.CaptureMouse();
        if (!captured) CancelFrozenPointerGesture();
        return captured;
    }

    internal void ReleasePointer()
    {
        if (_viewport.IsMouseCaptured)
        {
            _viewport.ReleaseMouseCapture();
        }
        RestoreInspectorHeightAfterGesture();
    }

    private double? _inspectorHeightBeforeGesture;

    private void FreezeInspectorHeightForGesture()
    {
        if (_inspectorHeightBeforeGesture.HasValue) return;
        // Selection changes can show or wrap property groups during a press. Keep the
        // canvas transform unchanged until its final pointer coordinate has been read.
        _inspectorHeightBeforeGesture = _inspectorPanel.Height;
        _inspectorPanel.Height = _inspectorPanel.ActualHeight;
    }

    private void RestoreInspectorHeightAfterGesture()
    {
        if (_inspectorHeightBeforeGesture is not double height) return;
        _inspectorHeightBeforeGesture = null;
        _inspectorPanel.Height = _stableInspectorHeight > 0 ? _stableInspectorHeight : height;
    }

    private void CancelFrozenPointerGesture()
    {
        if (_mosaicDragging)
        {
            _mosaicDragging = false;
            UpdateMosaicGesture(default);
            ReleasePointer();
        }
        if (!_inspectorHeightBeforeGesture.HasValue) return;
        _controller.CancelGesture();
        ReleasePointer();
    }

    // ---- Keyboard ------------------------------------------------------------------

    internal bool HandleKeyDown(KeyEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        // Opening never delays a keyboard command or dims its newly revealed Alt captions.
        CompleteWorkspaceEntrance();
        // Hangul mode reports letters as ImeProcessed. Outside a text input they are still
        // shortcuts; inside one the IME keeps the key so a composition and its Esc stay intact.
        // Handling the key here, in the preview stage, also keeps it from the IME: WPF passes an
        // unhandled ImeProcessed key to the text services and then never raises KeyDown.
        bool textInput = IsTextInputFocused();
        Key key = ShortcutInput.Resolve(e.Key, e.ImeProcessedKey, textInput);
        if (key == Key.System && e.SystemKey == Key.Escape && _controller.ActivePointerIntent is not null)
            key = Key.Escape;
        // A held Escape may cancel an inner layer, but cannot step through to closing.
        if (key == Key.Escape && e.IsRepeat) return true;
        ModifierKeys modifiers = Keyboard.Modifiers;
        if (e.IsRepeat && !textInput && ShortcutCatalog.Match(ShortcutScope.Annotation, key, modifiers) == "Paste")
            return true;
        bool handled = HandleToolKeyDown(e, key, modifiers, textInput) || HandleShortcut(key, modifiers);
        _hangulRelay.NoteKeyDown(e.Key, key, handled);
        if (!handled && ShortcutInput.IsUnidentifiedImeKey(e.Key, e.ImeProcessedKey, textInput))
        {
            // The IME did not say which key it took. If it composes jamo instead, the relay runs
            // the shortcut; only when nothing arrives is the user told why the key did nothing.
            int activity = _hangulRelay.Activity;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (_hangulRelay.Activity == activity) ShowHangulShortcutNotice();
            });
        }

        return handled;
    }

    private bool IsTextInputFocused() => _activeTextBox is not null || Keyboard.FocusedElement is TextBoxBase;

    /// <summary>
    /// Tells the user, briefly, that a key typed in Hangul mode could not be read as a shortcut.
    /// </summary>
    /// <remarks>
    /// Shown only when the IME took a key without identifying it and composed nothing either;
    /// every letter it reports, directly or as jamo, already runs its shortcut. Repeats within
    /// a few seconds are dropped so key presses do not re-announce the same sentence.
    /// </remarks>
    private void ShowHangulShortcutNotice()
    {
        if (_completed || _statusText is null) return;
        long now = Environment.TickCount64;
        if (_hangulNoticeShownAt is long last && now - last < HangulNoticeRepeatMilliseconds) return;
        _hangulNoticeShownAt = now;
        SetStatus(UiText.Get("EditorUx_HangulShortcutNotice"));
        if (_hangulNoticeTimer is null)
        {
            _hangulNoticeTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = MyCapture.App.Themes.FeedbackTiming.Result,
            };
            _hangulNoticeTimer.Tick += (_, _) =>
            {
                _hangulNoticeTimer.Stop();
                if (string.Equals(_statusText.Text, UiText.Get("EditorUx_HangulShortcutNotice"), StringComparison.Ordinal))
                {
                    // The status line holds results; the notice gives way to an empty line.
                    SetStatus(string.Empty);
                }
            };
        }

        _hangulNoticeTimer.Stop();
        _hangulNoticeTimer.Start();
    }

    private const int HangulNoticeRepeatMilliseconds = 3000;

    /// <summary>The status line text, for tests.</summary>
    internal string StatusText => _statusText.Text;

    internal bool HandleShortcut(Key key, ModifierKeys modifiers)
    {
        if (_commitInProgress) return true;
        if (key == Key.Escape && CancelTemporaryInput()) return true;
        if (key == Key.Escape && _controller.ActivePointerIntent is not null
            && (modifiers & ~(ModifierKeys.Shift | ModifierKeys.Alt)) == 0)
        {
            StepBack();
            return true;
        }
        if (IsCustomColorFlyoutOpen && key == Key.Escape && modifiers == ModifierKeys.None)
        {
            _customColorInput.Text = ColorCode(CurrentPropertyColor());
            CloseCustomColorFlyout(returnFocus: true);
            return true;
        }
        if (_activeTextBox is not null)
        {
            string? command = ShortcutCatalog.Match(ShortcutScope.Annotation, key, modifiers);
            if (command == "Cancel")
            {
                FinishActiveText(cancel: !_controller.IsCreatingText || _activeTextBox.Text.Length == 0);
                return true;
            }
            if (command == "Copy" && _activeTextBox.SelectionLength == 0) command = "Done";
            if (command == "Done") { CommitActiveText(); Commit(EditorCommitAction.Done); return true; }
            if (command is "Save" or "SaveAs")
            {
                CommitActiveText();
                Commit(command == "Save" ? EditorCommitAction.QuickSave : EditorCommitAction.SaveAs);
                return true;
            }
            return false;
        }
        if (_crop is not null && Keyboard.FocusedElement is TextBox cropInput
            && (ReferenceEquals(cropInput, _cropWidth) || ReferenceEquals(cropInput, _cropHeight))
            && modifiers == ModifierKeys.None)
        {
            if (key == Key.Escape) { CancelPendingCrop(); Focus(); return true; }
            if (key == Key.Enter) { ChangeCropSize(cropInput); return true; }
        }
        if ((key == Key.Apps && modifiers == ModifierKeys.None || key == Key.F10 && modifiers == ModifierKeys.Shift)
            && IsKeyboardFocused && !PointerBusy && _crop is null && !_pickingColor && _controller.Selected is not null)
        {
            CreateObjectMenu(PlacementMode.Center).IsOpen = true;
            return true;
        }
        if (key == Key.Tab && modifiers is ModifierKeys.None or ModifierKeys.Shift
            && IsKeyboardFocused && !PointerBusy && _crop is null && !_pickingColor)
            return SelectAdjacentObject(modifiers == ModifierKeys.Shift);
        if (Keyboard.FocusedElement is ButtonBase && key is Key.Space or Key.Enter
            && modifiers == ModifierKeys.None) return false;
        if (Keyboard.FocusedElement is RangeBase && key is Key.Left or Key.Right or Key.Up or Key.Down)
            return false;
        if (Keyboard.FocusedElement is TextBoxBase or ComboBox or ComboBoxItem
            && (modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) == 0) return false;
        if (_crop is not null && ShortcutCatalog.Execute(ShortcutScope.Crop, key, modifiers, _cropActions)) return true;
        if (Keyboard.FocusedElement is TextBox box
            && !(_crop is not null && (ReferenceEquals(box, _cropWidth) || ReferenceEquals(box, _cropHeight))
                && ShortcutCatalog.Match(ShortcutScope.Annotation, key, modifiers) is "Done" or "Save" or "SaveAs")) return false;
        // [ and ] belong to the pen and the highlighter only; with any other tool they pass through.
        if (!BrushWidthKeysApply
            && ShortcutCatalog.Match(ShortcutScope.Annotation, key, modifiers) is "StrokeThinner" or "StrokeThicker") return false;
        return ShortcutCatalog.Execute(ShortcutScope.Annotation, key, modifiers, _shortcutActions);
    }

    private bool BrushWidthKeysApply => _controller.Tool is EditorTool.Pen or EditorTool.Highlighter;

    /// <summary>
    /// Makes the pen or highlighter one step thinner or thicker (the keys [ and ]), keeping the
    /// pointer, the brush preview and the width controls in step with it.
    /// </summary>
    private void StepBrushWidth(bool thicker)
    {
        if (!BrushWidthKeysApply) return;
        double minimum = _controller.Tool == EditorTool.Highlighter
            ? AnnotationEditorController.MinimumHighlighterThickness : SettingsRanges.StrokeThickness.Min;
        double next = AnnotationEditorController.NextBrushWidth(_controller.BrushThickness, thicker, minimum);
        if (Math.Abs(next - _controller.BrushThickness) > 1e-9)
        {
            _controller.ApplyStrokeThickness(next);
            RememberPreferences();
            UpdateInspector();
            RefreshBrushCursor();
        }

        SetStatus(UiText.Format("Text_DBAF1D995258", _controller.BrushThickness));
    }

    private void BuildShortcutActions()
    {
        foreach (EditorTool tool in Enum.GetValues<EditorTool>()) _shortcutActions[tool.ToString()] = () => SelectTool(tool);
        _shortcutActions[nameof(EditorTool.Arrow)] = () =>
        {
            SelectTool(EditorTool.Arrow);
            PracticeSignals.NotifyArrowShortcutFired();
        };
        _shortcutActions["Done"] = () => Commit(EditorCommitAction.Done);
        _shortcutActions["Stamp"] = PlaceStampFromUser;
        // Owner decision (2026-10-12 real-device feedback, restored 2026-10-25 after 4.6.0 split
        // it): copying is how people finish an edit, so Copy and Ctrl+C save, copy and close
        // like Done. Do not turn this into a copy-only command without asking the owner.
        _shortcutActions["Copy"] = () => Commit(EditorCommitAction.Done);
        _shortcutActions["Paste"] = () => _ = PasteCanvasAsync();
        _shortcutActions["ZoomIn"] = () => ZoomCanvas(CanvasCentre, 1);
        _shortcutActions["ZoomOut"] = () => ZoomCanvas(CanvasCentre, -1);
        _shortcutActions["ZoomFit"] = () => SetCanvasZoom(CanvasCentre, null);
        _shortcutActions["ZoomActual"] = () => SetCanvasZoom(CanvasCentre, 1);
        _shortcutActions["Save"] = () => Commit(EditorCommitAction.QuickSave);
        _shortcutActions["SaveAs"] = () => Commit(EditorCommitAction.SaveAs);
        _shortcutActions["Privacy"] = () => _ = ApplyPrivacyRedactionsAsync();
        // Esc dismisses one inner layer, then asks the host to close at the top layer.
        _shortcutActions["Cancel"] = StepBack;
        _shortcutActions["Undo"] = () => { using var update = BatchInspectorUpdate(); if (_controller.PerformUndo() || TryUndoUnretainedMosaic()) SetStatus(UiText.Get("Text_DAF93C3AA95D")); };
        _shortcutActions["Redo"] = () => { using var update = BatchInspectorUpdate(); if (_controller.PerformRedo()) SetStatus(UiText.Get("Text_8B22B7BBB0CD")); };
        _shortcutActions["Delete"] = DeleteSelected;
        _shortcutActions["SelectAll"] = () => { SelectTool(EditorTool.Select); _controller.SelectAll(); };
        _shortcutActions["Duplicate"] = _controller.DuplicateSelected;
        _shortcutActions["BringForward"] = () => _controller.ReorderSelected(forward: true);
        _shortcutActions["SendBackward"] = () => _controller.ReorderSelected(forward: false);
        _shortcutActions["StrokeThinner"] = () => StepBrushWidth(thicker: false);
        _shortcutActions["StrokeThicker"] = () => StepBrushWidth(thicker: true);
        _shortcutActions["EditText"] = () =>
        {
            CancelFrozenPointerGesture();
            if (_controller.BeginSelectedTextEdit() is { } text) OpenTextBox(text);
        };
        _shortcutActions["RotateLeft"] = () => RotateCapture(-1);
        _shortcutActions["RotateRight"] = () => RotateCapture(1);
        _cropActions["Apply"] = ApplyPendingCrop;
        _cropActions["Cancel"] = CancelPendingCrop;
        foreach (var (name, x, y) in new[] { ("Left", -1, 0), ("Right", 1, 0), ("Up", 0, -1), ("Down", 0, 1) })
        {
            _cropActions[name] = () => { _crop?.Nudge(x, y); RefreshCrop(); };
            _cropActions[name + "Fast"] = () => { _crop?.Nudge(x * 10, y * 10); RefreshCrop(); };
            _shortcutActions[name] = () => _controller.NudgeSelected(x, y);
            _shortcutActions[name + "Fast"] = () => _controller.NudgeSelected(x * 10, y * 10);
        }
    }

    internal IReadOnlyDictionary<string, Action> CropShortcutActions => _cropActions;
    internal void ApplyPendingCrop()
    {
        using var update = BatchInspectorUpdate();
        if (_crop is not { } crop) return;
        if (!CommitCropInputs()) return;
        if (crop.Region.Width < 2 || crop.Region.Height < 2) { SetStatus(UiText.Get("Crop.TooSmall")); return; }
        RectD region = crop.Region;
        _crop = null; _surface.PendingCrop = null;
        ReleasePointer();
        ApplyCrop(region);
        SelectTool(EditorTool.Select);
        SetStatus(UiText.Get("Crop.Applied"));
    }
    internal void CancelPendingCrop()
    {
        if (_crop is null) return;
        _crop = null; _surface.PendingCrop = null;
        ReleasePointer(); _surface.InvalidateVisual();
        SelectTool(EditorTool.Select);
        SetStatus(UiText.Get("Crop.Cancelled"));
    }
    private void RefreshCrop(bool notifyDraft = true)
    {
        RectD? region = DraftCrop?.Region;
        if (_lastNotifiedCropRegion != region)
        {
            _lastNotifiedCropRegion = region;
            if (notifyDraft) DraftChanged?.Invoke(this, EventArgs.Empty);
        }
        _surface.PendingCrop = _crop;
        _surface.RequestDocumentPaint(_crop?.IsDragging == true);
        UpdateCommandMode();
        if (_crop is null)
        {
            _dirtyCropInputs.Clear();
            foreach (var box in _cropInputErrors.Keys) SetCropInputError(box, false);
            return;
        }
        EnsureSection(ref _cropSection, BuildCropSection);
        _syncingInspector = true;
        RectD pixels = _crop.Region.ToPixelBounds();
        if (!_dirtyCropInputs.Contains(_cropWidth)) _cropWidth.Text = pixels.Width.ToString(CultureInfo.InvariantCulture);
        if (!_dirtyCropInputs.Contains(_cropHeight)) _cropHeight.Text = pixels.Height.ToString(CultureInfo.InvariantCulture);
        _syncingInspector = false;
    }

    // ---- Rotation ------------------------------------------------------------------

    /// <summary>
    /// Rotates the capture and its annotation layer by <paramref name="quarterTurns"/>
    /// clockwise quarter turns (negative for counter-clockwise) as one undoable step.
    /// </summary>
    /// <remarks>
    /// The document rotation goes through the controller's undo stack. The base bitmap is
    /// derived state, so it is recomputed from the current rotation counter whenever the
    /// undo stack changes ??undoing a rotation then restores the original bitmap without a
    /// second command type.
    /// </remarks>
    private void RotateCapture(int quarterTurns)
    {
        using var update = BatchInspectorUpdate();
        if (_completed || _commitInProgress || quarterTurns == 0)
        {
            return;
        }

        CommitActiveText();
        _controller.RotateDocument(quarterTurns);
        SetStatus(UiText.Get("Text_6B2C41A9E531"));
    }

    private void SwapBaseBitmap(BitmapSource bitmap, RectD region)
    {
        if (bitmap.CanFreeze)
        {
            bitmap.Freeze();
        }

        var frame = new FrozenFrame(bitmap, region, _frameMonitor, _frameElapsedMilliseconds);
        _surface.ReplaceFrame(frame, region);
        _canvasWidth = Math.Max(1, bitmap.PixelWidth);
        _canvasHeight = Math.Max(1, bitmap.PixelHeight);
        InvalidateIncompatibleMosaics();
        UpdateResponsiveLayout();
    }

    private static BitmapSource RotateQuarterClockwise(BitmapSource source)
    {
        var rotated = new TransformedBitmap(source, new RotateTransform(90));
        if (rotated.CanFreeze)
        {
            rotated.Freeze();
        }
        return rotated;
    }

    // ---- Pointer -------------------------------------------------------------------

    private void OnSurfaceMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (SurfacePointerDown(e.GetPosition(_surface), e.ClickCount,
            Keyboard.Modifiers.HasFlag(ModifierKeys.Shift), Keyboard.Modifiers.HasFlag(ModifierKeys.Control))) e.Handled = true;
    }

    /// <summary>
    /// Plays a canvas gesture from code, at <paramref name="viewportPoint"/> in
    /// <see cref="PointerInputElement"/> coordinates, through the same handling as the mouse.
    /// The tutorial clip generator uses it; the real mouse is never captured meanwhile.
    /// </summary>
    internal void SimulatePointerDown(Point viewportPoint, int clickCount = 1, bool shift = false, bool control = false) =>
        Simulate(() => SurfacePointerDown(_viewport.TranslatePoint(viewportPoint, _surface), clickCount, shift, control));

    /// <inheritdoc cref="SimulatePointerDown"/>
    internal void SimulatePointerMove(Point viewportPoint, bool leftPressed, bool shift = false, bool control = false, bool alt = false) =>
        Simulate(() => { SurfacePointerMove(_viewport.TranslatePoint(viewportPoint, _surface), leftPressed, shift, control, alt); return true; });

    /// <inheritdoc cref="SimulatePointerDown"/>
    internal void SimulatePointerUp(Point viewportPoint, bool shift = false, bool alt = false) =>
        Simulate(() => SurfacePointerUp(_viewport.TranslatePoint(viewportPoint, _surface), shift, alt));

    /// <summary>Where image pixel <paramref name="image"/> shows, in <see cref="PointerInputElement"/> coordinates.</summary>
    internal Point ViewportPointOf(PointD image) => _surface.TranslatePoint(_surface.ToSurfacePoint(image), _viewport);

    /// <summary>The rail button that selects <paramref name="tool"/>.</summary>
    internal ToggleButton ToolButton(EditorTool tool) => _toolButtons[tool == EditorTool.Blur ? EditorTool.Mosaic : tool];

    private void Simulate(Func<bool> gesture)
    {
        _simulatingPointer = true;
        try { gesture(); }
        finally { _simulatingPointer = false; }
    }

    private bool _simulatingPointer;
    private bool _advancingPointer;
    private Point? _lastPointerDip;
    private bool _lastPointerShift;
    private bool _lastPointerControl;
    private bool _pointerInside;
    private Window? _pointerWindow;
    private EditorCursorKind _canvasCursorKind;

    /// <summary>A left press on the canvas at <paramref name="dip"/> (surface coordinates); true when handled.</summary>
    private bool SurfacePointerDown(Point dip, int clickCount, bool shift, bool control = false)
    {
        using var update = BatchInspectorUpdate();
        if (_completed || _commitInProgress) return false;
        _autoTrimCts?.Cancel();
        CommitActiveText();
        Focus();
        PointD image = _surface.ToImagePoint(dip);
        RememberPointer(dip, shift, control);
        ConfigurePointerScale();
        if (_pickingColor)
        {
            PickCanvasColor(image);
            return true;
        }
        if (_spaceHeld)
        {
            BeginPan(dip);
            return true;
        }
        if (_heldTool is { } held) held.Used = true;

        if (!control && !(_controller.Tool == EditorTool.Select && shift)
            && !_controller.OnDrawingHandle(image)
            && _controller.BeginTextAtPointer(image, clickCount, shift) is { } text)
        {
            _heldTool = null;
            OpenTextBox(text);
            return true;
        }

        if (!(_controller.Tool == EditorTool.Select && (shift || control)) && !_controller.OnDrawingHandle(image) && TryBeginEdgeCrop(image))
        {
            RefreshPointerFeedback();
            CapturePointer();
            return true;
        }

        switch (_controller.Tool)
        {
            case EditorTool.Image:
                InsertImage(image);
                return true;
            case EditorTool.Mosaic:
                _mosaicDragging = true;
                _mosaicStart = image;
                UpdateMosaicGesture(image);
                CapturePointer();
                return true;
            case EditorTool.Crop:
                if (_crop is not null)
                {
                    if (clickCount == 2 && _crop.Contains(image)) { ApplyPendingCrop(); return true; }
                    double scale = Math.Max(double.Epsilon, _surface.DipPerPixel);
                    _crop.Begin(image, 7 / scale, SystemParameters.MinimumHorizontalDragDistance / scale,
                        SystemParameters.MinimumVerticalDragDistance / scale);
                    RefreshCrop();
                    RefreshPointerFeedback();
                    CapturePointer();
                }
                return true;
            default:
                FreezeInspectorHeightForGesture();
                if (_controller.Tool == EditorTool.StepNumber && !_controller.CanAddStepNumber
                    && _controller.ResolvePointerIntent(image, shift, control).Action is not (PointerAction.Move or PointerAction.Resize))
                {
                    SetStatus(UiText.Get(_controller.CanFitStepNumber ? "EditorStep_NumberRange" : "EditorStep_DoesNotFit"));
                    RestoreInspectorHeightAfterGesture();
                    return true;
                }
                _controller.PointerDown(image, shift, control);
                UpdateCursor(image);
                CapturePointer();
                return true;
        }
    }

    /// <summary>
    /// Pixels the captured content inside <paramref name="region"/> and adds the patch as
    /// a movable/resizable image annotation. Sampling the frozen capture keeps the patch
    /// in sync with rotation and crop, and making it an image (not a live effect) means
    /// the flattener, video layer pipeline and re-edit story need no new code path.
    /// </summary>
    internal void ApplyMosaic(RectD region, int blockSize) => QueueMosaic(region, blockSize);

    /// <summary>
    /// The base pixels a mosaic over <paramref name="x"/>, <paramref name="y"/>,
    /// <paramref name="width"/>, <paramref name="height"/> averages, as four-byte rows of
    /// <paramref name="stride"/> bytes whose first byte is base pixel
    /// (<paramref name="originX"/>, <paramref name="originY"/>).
    /// </summary>
    /// <remarks>
    /// The block averages read only pixels inside the region, so a base that contains it
    /// yields exactly the bytes a whole-image read would hold there, without reading the rest
    /// of the image on every mosaic. A region the base does not fully contain reads the whole
    /// image. Both go through <see cref="ReadBgraPixels"/>, so a Bgr24 base reopened from the
    /// library averages its own colours instead of three-byte pixels read as four.
    /// </remarks>
    private static byte[] ReadMosaicSource(BitmapSource bitmap, int x, int y, int width, int height,
        out int stride, out int originX, out int originY)
    {
        if (x >= 0 && y >= 0 && x + width <= bitmap.PixelWidth && y + height <= bitmap.PixelHeight)
        {
            stride = width * 4;
            originX = x;
            originY = y;
            return ReadBgraPixels(bitmap, x, y, width, height);
        }

        stride = bitmap.PixelWidth * 4;
        originX = 0;
        originY = 0;
        return ReadBgraPixels(bitmap, 0, 0, bitmap.PixelWidth, bitmap.PixelHeight);
    }

    internal CropGrip? EdgeCropGripAt(PointD image)
    {
        if (_crop is not null || _heldTool is not null || _controller.Tool is not (EditorTool.Select or EditorTool.Crop)) return null;
        double scale = ConfigurePointerScale();
        if (_controller.Tool == EditorTool.Select && _controller.ResolvePointerIntent(image, _lastPointerShift, _lastPointerControl).Target is not null) return null;
        return CropSelection.HitTestEdge(new RectD(0, 0, _canvasWidth, _canvasHeight), image, 7 / scale);
    }

    internal bool TryBeginEdgeCrop(PointD image)
    {
        if (_completed || _commitInProgress || _activeTextBox is not null || EdgeCropGripAt(image) is null)
            return false;
        _edgeCropStart = image;
        return true;
    }

    internal bool ContinueEdgeCrop(PointD image, bool shift)
    {
        if (_edgeCropStart is not PointD start) return false;
        double scale = Math.Max(double.Epsilon, _surface.DipPerPixel);
        if (Math.Abs(image.X - start.X) < SystemParameters.MinimumHorizontalDragDistance / scale
            && Math.Abs(image.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance / scale) return true;
        _edgeCropStart = null;
        SelectTool(EditorTool.Crop);
        _crop!.Begin(start, 7 / scale);
        _crop.Drag(image, shift);
        RefreshCrop();
        return true;
    }

    internal void CompleteEdgeCropGesture(PointD image, bool shift)
    {
        if (_edgeCropStart is not PointD start) return;
        ContinueEdgeCrop(image, shift);
        _edgeCropStart = null;
        // A click below the threshold still performs normal selection/deselection.
        if (_crop is null) _controller.PointerDown(start);
    }

    internal async Task PreviewAutomaticTrimAsync()
    {
        if (_autoTrimInProgress || _completed || _commitInProgress) return;
        CommitActiveText();
        var operation = new CancellationTokenSource();
        CancellationToken token = operation.Token;
        _autoTrimCts = operation;
        _autoTrimInProgress = true;
        _autoTrimButton.IsEnabled = false;
        BitmapSource original = DisplayedBitmap;
        long revision = _documentRevision;
        CropSelection? pending = _crop;
        RectD? pendingRegion = pending?.Region;
        SetStatus(UiText.Get("Capture410.AutoTrimWorking"));
        try
        {
            // Includes live annotations, title, and the current crop/rotation. Rendering
            // and pixel scanning are outside the capture acquisition/pointer path.
            BitmapSource rendered = await RenderCurrentImageAsync();
            RectD region = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                BitmapSource source = rendered.Format == PixelFormats.Bgra32 ? rendered
                    : new FormatConvertedBitmap(rendered, PixelFormats.Bgra32, null, 0);
                int stride = checked(source.PixelWidth * 4);
                byte[] pixels = new byte[checked(stride * source.PixelHeight)];
                source.CopyPixels(pixels, stride, 0);
                return AutomaticMarginTrim.Find(pixels, source.PixelWidth, source.PixelHeight, stride, token);
            }, token);
            if (token.IsCancellationRequested || _completed || _commitInProgress || revision != _documentRevision
                || !ReferenceEquals(original, DisplayedBitmap) || !ReferenceEquals(pending, _crop)
                || pendingRegion != _crop?.Region || _dirtyCropInputs.Count != 0 || _activeTextBox is not null) return;
            if (region == new RectD(0, 0, _canvasWidth, _canvasHeight))
            {
                SetStatus(UiText.Get("Capture410.AutoTrimNoMargin"));
                return;
            }
            SelectTool(EditorTool.Crop);
            _crop!.SetRegion(region);
            _cropRatio.SelectedIndex = 0;
            RefreshCrop();
            SetStatus(UiText.Get("Capture410.AutoTrimPreview"));
            if (ReferenceEquals(Keyboard.FocusedElement, _autoTrimButton)) Focus();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Automatic margin inspection failed: {0}", ex);
            if (!_completed && !token.IsCancellationRequested) SetStatus(UiText.Get("Capture410.AutoTrimFailed"));
        }
        finally
        {
            if (ReferenceEquals(_autoTrimCts, operation)) _autoTrimCts = null;
            operation.Dispose();
            _autoTrimInProgress = false;
            _autoTrimButton.IsEnabled = true;
        }
    }

    private void OnSurfaceMouseMove(object sender, MouseEventArgs e)
    {
        ModifierKeys modifiers = Keyboard.Modifiers;
        SurfacePointerMove(e.GetPosition(_surface), e.LeftButton == MouseButtonState.Pressed,
            modifiers.HasFlag(ModifierKeys.Shift), modifiers.HasFlag(ModifierKeys.Control), modifiers.HasFlag(ModifierKeys.Alt));
    }

    private void SurfacePointerMove(Point dip, bool leftPressed, bool shift, bool control, bool alt)
    {
        RememberPointer(dip, shift, control);
        if (_panStart is Point start)
        {
            if (leftPressed) _surface.PanTo(_panBefore + (dip - start), dragging: true);
            else EndPan(cancel: true);
            return;
        }
        if (_spaceHeld || _pickingColor) return;
        ConfigurePointerScale();
        if (_activeTextBox is not null)
        {
            // Keep the arrow outside the live caption until the next press.
            ApplyCursorKind(EditorCursorKind.Arrow);
            HidePointerPreview();
            return;
        }

        PointD image = _surface.ToImagePoint(dip);

        if (_mosaicDragging)
        {
            UpdateMosaicGesture(image);
            return;
        }

        if (_edgeCropStart is not null)
        {
            if (leftPressed) ContinueEdgeCrop(image, shift);
            else { _edgeCropStart = null; ReleasePointer(); }
            return;
        }
        if (_crop is not null)
        {
            if (leftPressed && _crop.IsDragging)
            {
                _crop.Drag(image, shift);
                RefreshCrop();
            }
            ApplyCursor(new EditorPointerTarget(CropGrip: _crop.IsDragging ? _crop.Grip
                : _crop.HitTest(image, 7 / Math.Max(double.Epsilon, _surface.DipPerPixel))));
            return;
        }
        if (leftPressed && _controller.HasPointerGesture)
        {
            _advancingPointer = true;
            try { _controller.PointerMove(image, shift, alt); }
            finally { _advancingPointer = false; }
            if (_controller.ActivePointerIntent is { Action: PointerAction.Resize } resize)
            {
                _pointerTarget = new EditorPointerTarget(resize.Handle);
                if (_canvasCursorKind != resize.Cursor) ApplyCursorKind(resize.Cursor);
            }
            UpdatePointerPreview(image);
        }
        else if (leftPressed)
        {
            _controller.PointerMove(image, shift, alt);
            UpdateCursor(image);
        }
        else if (!shift && !control && EdgeCropGripAt(image) is CropGrip edge)
        {
            ApplyCursor(new EditorPointerTarget(CropGrip: edge));
        }
        else
        {
            UpdateCursor(image);
        }
    }

    private void OnSurfaceMouseUp(object sender, MouseButtonEventArgs e)
    {
        ModifierKeys modifiers = Keyboard.Modifiers;
        if (SurfacePointerUp(e.GetPosition(_surface), modifiers.HasFlag(ModifierKeys.Shift), modifiers.HasFlag(ModifierKeys.Alt)))
            e.Handled = true;
    }

    /// <summary>A left release on the canvas at <paramref name="dip"/> (surface coordinates); true when handled.</summary>
    private bool SurfacePointerUp(Point dip, bool shift, bool alt)
    {
        using var update = BatchInspectorUpdate();
        RememberPointer(dip, shift, _lastPointerControl);
        if (_panStart is Point start)
        {
            _surface.PanTo(_panBefore + (dip - start));
            EndPan(cancel: false);
            return true;
        }
        if (_activeTextBox is not null)
        {
            return false;
        }

        if (_edgeCropStart is not null)
        {
            CompleteEdgeCropGesture(_surface.ToImagePoint(dip), shift);
        }

        if (_mosaicDragging)
        {
            _mosaicDragging = false;
            UpdateMosaicGesture(default);
            ReleasePointer();
            PointD mosaicEnd = _surface.ToImagePoint(dip);
            ApplyMosaic(
                new RectD(_mosaicStart.X, _mosaicStart.Y, mosaicEnd.X - _mosaicStart.X, mosaicEnd.Y - _mosaicStart.Y),
                _mosaicBlockSize);
            return true;
        }

        if (_crop is { IsDragging: true })
        {
            _crop.Drag(_surface.ToImagePoint(dip), shift);
            _crop.End(); ReleasePointer(); RefreshCrop(); RefreshPointerFeedback();
            return true;
        }

        AnnotationItem? draft = _controller.ActiveDraft;
        bool erasing = _controller.IsErasing;

        PointD image = _surface.ToImagePoint(dip);
        _controller.PointerUp(image, shift, alt);
        ReleasePointer();
        if (_heldTool?.Released == true) RestoreHeldTool();
        SyncToolButtons();
        RefreshPointerFeedback();

        // The eraser reports what deleting a selection reports; a click on bare capture says nothing.
        if (erasing && _controller.LastEraseCount > 0) SetStatus(UiText.Get("Text_5D27F0D47A0B"));

        // Creation inserts a draft on press. Only announce it if release kept it.
        if (draft is not null && ReferenceEquals(_controller.Document.Items.LastOrDefault(), draft))
            SetStatus(UiText.Format("EditorFlow_Added", draft.DisplayName));

        return false;
    }

    private void OnSurfaceRightDown(object sender, MouseButtonEventArgs e)
    {
        if (_activeTextBox is { } box && e.OriginalSource is DependencyObject origin
            && (origin == box || box.IsAncestorOf(origin))) return;

        e.Handled = true;
        if (_commitInProgress || CancelTemporaryInput()) return;
        bool cancelling = PointerBusy || _crop is not null;
        CommitActiveText();
        _controller.CancelGesture();
        ReleasePointer();
        AnnotationItem? hit = cancelling ? null : _controller.HitTest(_surface.ToImagePoint(e.GetPosition(_surface)));
        if (hit is null || !_controller.SelectedItems.Contains(hit))
            _controller.SetSelected(hit);
        SelectTool(EditorTool.Select);
        if (hit is not null) CreateObjectMenu(PlacementMode.MousePoint).IsOpen = true;
    }

    private ContextMenu CreateObjectMenu(PlacementMode placement)
    {
        var menu = new ContextMenu { PlacementTarget = _viewport, Placement = placement };
        void Add(string label, string command)
        {
            var item = new MenuItem
            {
                Header = UiText.Get(label),
                InputGestureText = ShortcutCatalog.Get(ShortcutScope.Annotation, command).Hint,
            };
            item.Click += (_, _) => _shortcutActions[command]();
            menu.Items.Add(item);
        }

        Add("Shortcuts.Duplicate", "Duplicate");
        Add("Shortcuts.BringForward", "BringForward");
        Add("Shortcuts.SendBackward", "SendBackward");
        var picker = new MenuItem { Header = UiText.Get("Editor.Eyedropper") };
        picker.Click += (_, _) => StartColorPicking();
        menu.Items.Add(picker);
        menu.Items.Add(new Separator());
        Add("Shortcuts.DeleteSelection", "Delete");
        return menu;
    }

    private void UpdateCursor(PointD image)
    {
        ConfigurePointerScale();
        PointerIntent intent = _controller.ResolvePointerIntent(image, _lastPointerShift, _lastPointerControl);
        _pointerTarget = new EditorPointerTarget(intent.Handle, intent.Action == PointerAction.Move);
        ApplyCursorKind(intent.Cursor);
        UpdatePointerPreview(image);
    }

    /// <summary>The cursor the canvas shows for the active tool and <paramref name="target"/>.</summary>
    /// <remarks>
    /// Set on the image viewport only, so the tool rail, command bar and inspector keep the
    /// normal pointer while a tool is active.
    /// </remarks>
    private void ApplyCursor(EditorPointerTarget target)
    {
        _pointerTarget = target;
        EditorCursorKind kind = EditorCursorPolicy.Resolve(_controller.Tool, target);
        ApplyCursorKind(kind);
    }

    private void ApplyCursorKind(EditorCursorKind kind)
    {
        // While a caption is typed, the box keeps its own I-beam and everything else on the
        // canvas is the plain arrow, whatever tool or caption the pointer was last over.
        if (_activeTextBox is not null) kind = EditorCursorKind.Arrow;
        _canvasCursorKind = kind;
        double dpiScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int pixelSize = EditorCursors.PixelSize(_cursorBaseSize, dpiScale);
        // The ink is read on every call, so a colour change shows on the pointer at once: every
        // change of colour raises VisualInvalidated, which comes back here through RefreshPointerFeedback.
        Cursor cursor = EditorCursors.Get(
            kind,
            pixelSize,
            kind == EditorCursorKind.StepNumber ? _controller.NextStepNumber : 0,
            _controller.ToolColor,
            SystemParameters.HighContrast || ThemeService.Current == MyCapture.Core.Themes.AppTheme.HighContrast,
            _cursorStyle,
            EditorCursors.IsBrush(kind) ? BrushCursorOffset(pixelSize, dpiScale) : 0,
            kind == EditorCursorKind.Eraser ? EraserCursorRadius(dpiScale) : double.NaN);
        if (!ReferenceEquals(_viewport.Cursor, cursor)) _viewport.Cursor = cursor;
    }

    /// <summary>The eraser's reach in screen pixels on a monitor at <paramref name="dpiScale"/>.</summary>
    internal static double EraserCursorRadius(double dpiScale) =>
        AnnotationEditorController.EraserRadiusDip * (double.IsFinite(dpiScale) && dpiScale > 0 ? dpiScale : 1);

    /// <summary>
    /// The pencil offset of the pen or highlighter pointer for the footprint as it is now, at a
    /// pointer size and monitor scale; the tutorial renderer draws the pointer with it too.
    /// </summary>
    internal int BrushCursorOffset(int pixelSize, double dpiScale) =>
        EditorCursors.BrushOffset(pixelSize, BrushFootprintRadiusPixels(dpiScale));

    /// <summary>
    /// The radius, in screen pixels, of the circle the pen or highlighter paints at the pointer:
    /// the effective width in image pixels, scaled by the canvas zoom and the monitor.
    /// </summary>
    private double BrushFootprintRadiusPixels(double dpiScale) =>
        _controller.BrushThickness * _surface.DipPerPixel * dpiScale / 2;

    /// <summary>
    /// Draws the pen or highlighter pointer again for the footprint as it is now, after the width,
    /// the zoom or the monitor scale changed under a pointer that did not move.
    /// </summary>
    private void RefreshBrushCursor()
    {
        if (EditorCursors.IsBrush(_canvasCursorKind)) ApplyCursorKind(_canvasCursorKind);
    }

    /// <summary>The cursor kind the canvas shows now, for tests.</summary>
    internal EditorCursorKind CanvasCursorKind => _canvasCursorKind;

    /// <summary>The cursor object the canvas shows now, for tests.</summary>
    internal Cursor? CanvasCursor => _viewport.Cursor;

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        RefreshPointerFeedback();
    }

    private double ConfigurePointerScale()
    {
        double scale = Math.Max(double.Epsilon, _surface.DipPerPixel);
        _controller.DipPerPixel = scale;
        return scale;
    }

    private void RememberPointer(Point dip, bool shift, bool control)
    {
        _lastPointerDip = dip;
        _lastPointerShift = shift;
        _lastPointerControl = control;
        _pointerInside = true;
    }

    private void RefreshPointerModifiers()
    {
        ModifierKeys modifiers = Keyboard.Modifiers;
        _lastPointerShift = modifiers.HasFlag(ModifierKeys.Shift);
        _lastPointerControl = modifiers.HasFlag(ModifierKeys.Control);
        _controller.UpdateGestureModifiers(_lastPointerShift, modifiers.HasFlag(ModifierKeys.Alt));
        RefreshPointerFeedback();
    }

    private void RefreshPointerFeedback()
    {
        if (_viewport is null || _surface is null) return;
        if (_pickingColor)
        {
            _viewport.Cursor = Cursors.Cross;
            _surface.UpdatePointerPreview(null);
            return;
        }
        if (_spaceHeld || _panStart.HasValue)
        {
            _viewport.Cursor = Cursors.Hand;
            _surface.UpdatePointerPreview(null);
            return;
        }
        ConfigurePointerScale();
        if (_lastPointerDip is not Point dip)
        {
            ApplyCursor(default);
            return;
        }
        PointD image = _surface.ToImagePoint(dip);
        if (_crop is not null)
            ApplyCursor(new EditorPointerTarget(CropGrip: _crop.IsDragging ? _crop.Grip : _crop.HitTest(image, 7 / _controller.DipPerPixel)));
        else if (_edgeCropStart is PointD start)
            ApplyCursor(new EditorPointerTarget(CropGrip: CropSelection.HitTestEdge(new RectD(0, 0, _canvasWidth, _canvasHeight), start, 7 / _controller.DipPerPixel)));
        else if (_controller.ActivePointerIntent is null && !_lastPointerShift && !_lastPointerControl && EdgeCropGripAt(image) is CropGrip edge)
            ApplyCursor(new EditorPointerTarget(CropGrip: edge));
        else
            UpdateCursor(image);
        UpdatePointerPreview(image);
    }

    private void UpdatePointerPreview(PointD image) => _surface.UpdatePointerPreview(image,
        _pointerInside && _activeTextBox is null && _crop is null && !_mosaicDragging
        && !IsCustomColorFlyoutOpen
        && (_simulatingPointer || _pointerWindow?.IsActive != false));

    private void HidePointerPreview()
    {
        _pointerInside = false;
        _surface.UpdatePointerPreview(null);
    }

    private void AttachPointerWindow()
    {
        DetachPointerWindow();
        _pointerWindow = Window.GetWindow(this);
        if (_pointerWindow is null) return;
        _pointerWindow.Deactivated += PointerWindowDeactivated;
        _pointerWindow.Activated += PointerWindowActivated;
    }

    private void DetachPointerWindow()
    {
        if (_pointerWindow is null) return;
        _pointerWindow.Deactivated -= PointerWindowDeactivated;
        _pointerWindow.Activated -= PointerWindowActivated;
        _pointerWindow = null;
    }

    private void PointerWindowActivated(object? sender, EventArgs e)
    {
        if (_activeTextBox is { IsVisible: true, IsKeyboardFocusWithin: false } box)
            box.Focus();
    }

    private void PointerWindowDeactivated(object? sender, EventArgs e)
    {
        CancelTemporaryInput();
        HidePointerPreview();
    }

    // ---- Text entry ----------------------------------------------------------------

    private void PlaceTextBox(PointD image)
    {
        double em = _controller.DefaultFontSize;
        OpenTextBox(_controller.BeginTextAnnotation(image, em, em * 1.4));
    }

    private void OpenTextBox(TextAnnotation annotation)
    {
        CancelFrozenPointerGesture();
        if (_controller.IsCreatingText)
        {
            annotation.Bold = _defaultTextBold;
            annotation.Background = _defaultTextBackground ? ColorRgba.Black : ColorRgba.Transparent;
            annotation.HasOutline = _defaultTextOutline;
            annotation.OutlineStyle = TextOutlineStyle.Consistent;
            TextLayout.Apply(annotation, _controller.FitText(annotation, annotation.Text,
                annotation.FontSize, annotation.AutoSize, annotation.Rect));
        }
        _editingText = annotation;

        // Selection can replace a one-row property bar with wrapped text properties.
        // Settle that layout before copying the image scale into the live font size.
        UpdateLayout();
        double dipPerPixel = Math.Max(double.Epsilon, _surface.DipPerPixel);
        SolidColorBrush ink = MarkInk.GlyphInk(annotation).ToBrush();
        var textBox = new TextBox
        {
            Text = annotation.Text,
            // Preserve fractional image-scaled widths so live wrapping matches FormattedText.
            UseLayoutRounding = false,
            MinWidth = 0,
            MinHeight = 0,
            FontFamily = FontCatalog.Resolve(annotation.FontFamily),
            Language = System.Windows.Markup.XmlLanguage.GetLanguage(CultureInfo.CurrentUICulture.IetfLanguageTag),
            FontSize = Math.Max(1, annotation.FontSize * dipPerPixel),
            FontWeight = TextAnnotationLayout.WeightOf(annotation),
            FontStyle = annotation.Italic ? FontStyles.Italic : FontStyles.Normal,
            Foreground = ink,
            // The box draws only the glyphs, caret, selection and IME composition. The surface
            // draws the caption's plate and outline under it with the committed caption's code
            // (AnnotationEditorController.LiveTextForPaint), so the picture shows through between
            // the glyphs and typing already looks like the result.
            Background = Brushes.Transparent,
            Template = CaptionTextBoxTemplate.Value,
            // White or black inside a ring of the caption's outline colour (CaretBrushes), so the
            // caret shows over any picture under the clear box.
            CaretBrush = CaretBrushes(annotation).Core,
            BorderThickness = new Thickness(2),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = LiveTextPadding(annotation, annotation.FontSize * dipPerPixel),
        };
        // The committed caption is drawn with ideal glyph metrics (FormattedText). The editor
        // window's display-mode text would space and wrap the live copy differently.
        TextOptions.SetTextFormattingMode(textBox, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(textBox, TextRenderingMode.Grayscale);
        // Pretendard would otherwise show "0x02D9" as "0×02D9" and "->" as an arrow while typing.
        if (LiteralShaping.Applies(annotation.FontFamily)) LiteralShaping.Apply(textBox);
        AutomationName(textBox, UiText.Get("Text_FAC754F72C25"));
        InputMethod.SetIsInputMethodEnabled(textBox, true);

        // Border, padding and the 2 DIP the text view keeps on each side; replaced by the
        // laid-out value below.
        _liveTextInset = new Point(
            textBox.BorderThickness.Left + textBox.Padding.Left + 2,
            textBox.BorderThickness.Top + textBox.Padding.Top);
        _overlayCanvas.Children.Add(textBox);
        _activeTextBox = textBox;
        // The caption owns the I-beam while the rest of the canvas uses the arrow.
        ApplyCursorKind(EditorCursorKind.Arrow);
        SizeChangedEventHandler resize = (_, _) => LayoutLiveTextBox(textBox);
        ScrollChangedEventHandler scroll = (_, e) =>
        {
            MarkCaretOutlineStale();
            if (e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0 || e.ViewportWidthChange != 0)
                UpdateLiveTextViewport(textBox);
            SyncLiveTextScroll(textBox);
        };
        // The layout pass places the outline, as it places the box's own caret; a caret move only
        // marks it (see MarkCaretOutlineStale).
        RoutedEventHandler caretMoved = (_, _) => MarkCaretOutlineStale();
        EventHandler laidOut = (_, _) => UpdateCaretOutline(textBox);
        ScrollViewer? contentHost = null;
        bool connected = false;
        void ConnectViewport()
        {
            if (connected) return;
            connected = true;
            _overlayCanvas.SizeChanged += resize;
            textBox.SelectionChanged += caretMoved;
            textBox.LayoutUpdated += laidOut;
            textBox.ApplyTemplate();
            contentHost = textBox.Template.FindName("PART_ContentHost", textBox) as ScrollViewer;
            if (contentHost is not null)
            {
                // Set before the host first applies a template, so the text view is never re-parented
                // once the user types or composes.
                contentHost.Template = CaptionScrollHostTemplate.Value;
                contentHost.ApplyTemplate();
                contentHost.ScrollChanged += scroll;
                if (ReferenceEquals(_activeTextBox, textBox)) AttachCaretOutline(contentHost);
            }
            UpdateLiveTextViewport(textBox);
        }
        textBox.Loaded += (_, _) => ConnectViewport();
        textBox.Unloaded += (_, _) =>
        {
            if (!connected) return;
            connected = false;
            _overlayCanvas.SizeChanged -= resize;
            textBox.SelectionChanged -= caretMoved;
            textBox.LayoutUpdated -= laidOut;
            if (contentHost is not null) contentHost.ScrollChanged -= scroll;
            contentHost = null;
            if (ReferenceEquals(_activeTextBox, textBox)) DetachCaretOutline();
        };
        LayoutLiveTextBox(textBox);
        ConnectViewport();
        MeasureLiveTextInset(textBox);
        SyncToolButtons();
        SetStatus(UiText.Get(_controller.IsCreatingText ? "EditorText_Entering" : "EditorText_Editing"));
        UpdateInspector();

        textBox.TextChanged += OnLiveTextBoxTextChanged;
        // A box placed by a simulated gesture lives in a window that never takes keyboard focus;
        // it commits on the next canvas press instead.
        bool simulated = _simulatingPointer;
        textBox.LostKeyboardFocus += (_, args) =>
        {
            if (simulated || !ReferenceEquals(_activeTextBox, textBox)) return;
            // A deactivation or an IME/menu popup has no new focus in this window.
            // Keep the actual TextBox, including its selection and composition state.
            if (args.NewFocus is DependencyObject next && next is not System.Windows.Controls.ContextMenu and not MenuItem
                && Window.GetWindow(next) == Window.GetWindow(this))
                CommitActiveText();
        };
        _ = textBox.Focus();
        textBox.CaretIndex = textBox.Text.Length;
    }

    /// <summary>
    /// Replaces the estimated inset with the laid-out one so the first glyph sits exactly
    /// where the committed caption draws it.
    /// </summary>
    private void MeasureLiveTextInset(TextBox box)
    {
        if (PresentationSource.FromVisual(box) is null)
        {
            return;
        }

        box.UpdateLayout();
        Rect first = box.GetRectFromCharacterIndex(0);
        if (first.IsEmpty || !double.IsFinite(first.X) || !double.IsFinite(first.Y))
        {
            return;
        }

        var host = box.Template?.FindName("PART_ContentHost", box) as ScrollViewer;
        var bar = host?.Template?.FindName("PART_VerticalScrollBar", host) as ScrollBar;
        // Reopened captions may already overflow when measured. The left scrollbar is
        // a separate slot, not text padding, and UpdateLiveTextViewport adds it once.
        double leftBar = bar is { Visibility: Visibility.Visible } && Grid.GetColumn(bar) == 0 ? bar.ActualWidth : 0;
        _liveTextInset = new Point(first.X - leftBar, first.Y);
        LayoutLiveTextBox(box);
    }

    private void OnLiveTextBoxTextChanged(object sender, TextChangedEventArgs e)
    {
        DraftChanged?.Invoke(this, EventArgs.Empty);
        if (sender is TextBox box)
        {
            LayoutLiveTextBox(box);
        }
    }

    /// <summary>
    /// Sizes and places the live box from the fit the commit will store: the first glyph at
    /// the caption's top-left, each paragraph on one line while it fits, and wrapping at
    /// exactly the committed width once the text reaches the image's right edge.
    /// </summary>
    private void LayoutLiveTextBox(TextBox box)
    {
        if (_editingText is not { } editing)
        {
            return;
        }

        double dipPerPixel = Math.Max(double.Epsilon, _surface.DipPerPixel);
        box.FontSize = Math.Max(1, editing.FontSize * dipPerPixel);
        Thickness padding = LiveTextPadding(editing, box.FontSize);
        if (padding != box.Padding)
        {
            _liveTextInset.Offset(padding.Left - box.Padding.Left, padding.Top - box.Padding.Top);
            box.Padding = padding;
        }

        // New text, a new font size or a new width can move the caret without moving its index.
        _caretOutlineStale = true;
        string content = box.Text ?? string.Empty;
        TextLayout fit = LiveTextLayout(editing, content);
        Rect target = _surface.ToSurfaceRect(fit.Rect);
        double chrome = 2 * _liveTextInset.X;
        // The box hugs the text at every image scale: at least one em of the live font inside
        // its chrome, so an empty caption still shows its frame and caret.
        double em = box.FontSize;
        box.MinWidth = chrome + em;
        box.MinHeight = em + _liveTextInset.Y + box.Padding.Bottom + box.BorderThickness.Bottom;
        // The committed rectangle includes the outline's margin below its last line.
        // TextBox's automatic height measures only the glyph lines, which can put its
        // bottom frame over that final row. Keep the frame outside the same rectangle;
        // UpdateLiveTextViewport still caps long captions at the visible canvas height.
        box.Height = target.Height + _liveTextInset.Y + box.Padding.Bottom + box.BorderThickness.Bottom;
        if (fit.AutoSize)
        {
            box.TextWrapping = TextWrapping.NoWrap;
            // Room for the caret after the last glyph, so the line never scrolls sideways.
            _liveTextWidth = target.Width + chrome + 2;
        }
        else
        {
            box.TextWrapping = TextWrapping.Wrap;
            _liveTextWidth = target.Width + chrome;
        }

        // UpdateLiveTextViewport places the box horizontally, once the bar's side is known.
        _liveTextLeft = target.Left - _liveTextInset.X;
        Canvas.SetTop(box, target.Top - _liveTextInset.Y);
        box.RenderTransform = new RotateTransform(editing.RotationDegrees,
            target.Width / 2 + _liveTextInset.X, target.Height / 2 + _liveTextInset.Y);
        UpdateLiveTextViewport(box);
        // The plate and outline under the box follow the same text and layout, including text
        // an IME is still composing (it is part of box.Text).
        if (_controller.UpdateLiveText(content, fit)) _surface.InvalidateVisual();
        SyncLiveTextScroll(box);
    }

    /// <summary>
    /// The room between the live box's frame and the text: a little air, and around a plate that
    /// reaches past the text as much as the plate takes.
    /// </summary>
    private static Thickness LiveTextPadding(TextAnnotation caption, double em)
    {
        if (!caption.HasCurrentLook || caption.Background.A == 0) return new Thickness(4, 2, 4, 2);
        double beside = TextAnnotation.PlateMarginX * em, above = (TextAnnotation.PlateMarginY * em) + 2;
        return new Thickness(beside, above, beside, above);
    }

    /// <summary>
    /// Keeps the live box's glyphs in the caption's colour, and its caret in the colours that go
    /// with it, when the caption changes while the box stays open; the surface takes the outline
    /// and plate from the caption on its next paint.
    /// </summary>
    private void SyncLiveTextInk()
    {
        if (_activeTextBox is not { } box || _editingText is not { } editing) return;
        SyncCaretInk();
        ColorRgba ink = MarkInk.GlyphInk(editing);
        if (box.Foreground is SolidColorBrush { Color: var current } && current == ink.ToColor()) return;
        box.Foreground = ink.ToBrush();
    }

    private TextLayout LiveTextLayout(TextAnnotation text, string content) =>
        string.Equals(text.Text, content, StringComparison.Ordinal)
            ? TextLayout.Of(text)
            : _controller.FitText(text, content, text.FontSize, text.AutoSize, text.Rect);

    private static readonly Lazy<ControlTemplate> CaptionTextBoxTemplate = new(() =>
    {
        var template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(
            """
            <ControlTemplate TargetType="TextBox"
                             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                <Grid>
                    <Border Background="{TemplateBinding Background}" BorderBrush="Black"
                            BorderThickness="{TemplateBinding BorderThickness}" />
                    <Border Margin="1" BorderBrush="White" BorderThickness="1" IsHitTestVisible="False" />
                    <Border BorderThickness="{TemplateBinding BorderThickness}">
                        <AdornerDecorator>
                            <ScrollViewer x:Name="PART_ContentHost" />
                        </AdornerDecorator>
                    </Border>
                </Grid>
            </ControlTemplate>
            """);
        template.Seal();
        return template;
    });

    internal enum CaptionScrollBarSide { Right, Left, Overlay }

    /// <summary>
    /// Where the live caption's vertical bar stays visible. The text viewport neither moves nor
    /// narrows (its width is the committed wrapping width), so the bar takes the side with room
    /// inside the visible canvas: right of the caption, else left of it, else over its right edge
    /// when the caption spans the whole width.
    /// </summary>
    internal static CaptionScrollBarSide ChooseCaptionScrollBarSide(double boxLeft, double boxWidth, double barWidth, double visibleWidth) =>
        barWidth <= 0 || !(visibleWidth > 0) || boxLeft + boxWidth + barWidth <= visibleWidth + 0.5 ? CaptionScrollBarSide.Right
        : boxLeft - barWidth >= -0.5 ? CaptionScrollBarSide.Left
        : CaptionScrollBarSide.Overlay;

    /// <summary>
    /// The live caption's scroll host: the text viewport between two bar slots, so the vertical bar
    /// can sit right of the caption, left of it, or over its right edge (see
    /// <see cref="ChooseCaptionScrollBarSide"/>) without changing the text view or its width. The
    /// bar keeps the application's ScrollBar style. Under the text view, a layer of the same bounds
    /// holds the caret's outline. Sealed once, so any editor thread may use it.
    /// </summary>
    private static readonly Lazy<ControlTemplate> CaptionScrollHostTemplate = new(() =>
    {
        var template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(
            """
            <ControlTemplate TargetType="ScrollViewer"
                             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                <Grid Background="{TemplateBinding Background}">
                    <Grid.ColumnDefinitions>
                        <ColumnDefinition Width="Auto" />
                        <ColumnDefinition Width="*" />
                        <ColumnDefinition Width="Auto" />
                    </Grid.ColumnDefinitions>
                    <Canvas x:Name="CaretOutlineLayer" Grid.Column="1" Margin="{TemplateBinding Padding}"
                            IsHitTestVisible="False" />
                    <ScrollContentPresenter x:Name="PART_ScrollContentPresenter" Grid.Column="1"
                                            Margin="{TemplateBinding Padding}"
                                            CanContentScroll="{TemplateBinding CanContentScroll}"
                                            Content="{TemplateBinding Content}"
                                            ContentTemplate="{TemplateBinding ContentTemplate}" />
                    <ScrollBar x:Name="PART_VerticalScrollBar" Grid.Column="2" Orientation="Vertical" Cursor="Arrow"
                               AutomationProperties.AutomationId="VerticalScrollBar"
                               Maximum="{TemplateBinding ScrollableHeight}"
                               ViewportSize="{TemplateBinding ViewportHeight}"
                               Value="{Binding VerticalOffset, Mode=OneWay, RelativeSource={RelativeSource TemplatedParent}}"
                               Visibility="{TemplateBinding ComputedVerticalScrollBarVisibility}" />
                </Grid>
            </ControlTemplate>
            """);
        template.Seal();
        return template;
    });

    private void UpdateLiveTextViewport(TextBox box)
    {
        if (!ReferenceEquals(_activeTextBox, box)) return;
        // Canvas measures its children with infinite height. Keep the editing viewport inside
        // the visible canvas so TextBoxView formats and draws visible lines, while FitText and
        // the committed annotation continue to measure and retain the complete document.
        double height = _overlayCanvas.ActualHeight;
        if (height > 0)
        {
            double minimum = box.FontSize * 1.4 + box.Padding.Top + box.Padding.Bottom
                + box.BorderThickness.Top + box.BorderThickness.Bottom;
            box.MaxHeight = Math.Max(minimum, height - Canvas.GetTop(box));
        }
        var host = box.Template?.FindName("PART_ContentHost", box) as ScrollViewer;
        var bar = host?.Template?.FindName("PART_VerticalScrollBar", host) as ScrollBar;
        double scrollWidth = 0;
        if (host?.ComputedVerticalScrollBarVisibility == Visibility.Visible && bar is not null)
        {
            scrollWidth = bar.ActualWidth > 0 ? bar.ActualWidth
                : double.IsFinite(bar.Width) ? bar.Width : SystemParameters.VerticalScrollBarWidth;
        }
        // The scrollbar occupies chrome, not the caption's wrapping width. Keep the same text
        // viewport width and place as FitText, so neither scrolling nor the bar's side can change
        // the saved line breaks or move a glyph; the bar takes a side the canvas does not clip.
        double visibleWidth = _overlayCanvas.ActualWidth;
        CaptionScrollBarSide side = ChooseCaptionScrollBarSide(_liveTextLeft, _liveTextWidth, scrollWidth, visibleWidth);
        if (bar is not null)
        {
            bool overlay = side == CaptionScrollBarSide.Overlay;
            Grid.SetColumn(bar, side switch { CaptionScrollBarSide.Left => 0, CaptionScrollBarSide.Overlay => 1, _ => 2 });
            bar.HorizontalAlignment = overlay ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
            // Over the right edge, pull the bar in from the box's clipped chrome to the canvas edge.
            double clipped = _liveTextLeft + _liveTextWidth - box.BorderThickness.Right - visibleWidth;
            bar.Margin = overlay && clipped > 0 ? new Thickness(0, 0, clipped, 0) : default;
        }
        box.Width = _liveTextWidth + (side == CaptionScrollBarSide.Overlay ? 0 : scrollWidth);
        Canvas.SetLeft(box, _liveTextLeft - (side == CaptionScrollBarSide.Left ? scrollWidth : 0));
    }

    /// <summary>
    /// Tells the surface how far the live box has scrolled a caption taller than the canvas, so the
    /// plate and outline under the box stay on the glyphs it shows and stay inside its text view.
    /// </summary>
    private void SyncLiveTextScroll(TextBox box)
    {
        if (!ReferenceEquals(_activeTextBox, box)) return;
        var host = box.Template?.FindName("PART_ContentHost", box) as ScrollViewer;
        var presenter = host?.Template?.FindName("PART_ScrollContentPresenter", host) as ScrollContentPresenter;
        LiveCaptionScroll? scroll = null;
        if (host is { ScrollableHeight: > 0 } && presenter is not null)
        {
            double dipPerPixel = Math.Max(double.Epsilon, _surface.DipPerPixel);
            // The first glyph's line starts at the caption's top when the box is not scrolled.
            double top = presenter.TranslatePoint(default, box).Y - _liveTextInset.Y;
            scroll = new LiveCaptionScroll(host.VerticalOffset / dipPerPixel, top / dipPerPixel, presenter.ActualHeight / dipPerPixel);
        }

        if (_controller.UpdateLiveTextScroll(scroll)) _surface.InvalidateVisual();
    }

    internal AnnotationDocument CreateCurrentImageSnapshot()
    {
        Dispatcher.VerifyAccess();
        EnsureMosaicsReadyForSnapshot();
        if (RedactionBusy)
            throw UserFacingError.Mark(new InvalidOperationException(UiText.Get("Text_D0FD12A01E4A")));
        AnnotationDocument snapshot = CaptureCommitService.CreatePersistenceSnapshot(_controller.Document);
        if (_activeTextBox is { } box && _editingText is { } editing
            && snapshot.Items.OfType<TextAnnotation>().FirstOrDefault(item => item.Id == editing.Id) is { } text)
        {
            if (string.IsNullOrEmpty(box.Text)) snapshot.Remove(text);
            else
            {
                // Exactly what committing now would store.
                text.Text = box.Text;
                TextLayout.Apply(text, LiveTextLayout(editing, box.Text));
            }
        }
        snapshot.NormalizeZIndices();
        return snapshot;
    }

    internal bool RepairedCaption { get; private set; }
    internal bool HasLiveText => _activeTextBox is not null;
    internal void CommitActiveText() => FinishActiveText(cancel: false);

    private void FinishActiveText(bool cancel)
    {
        if (_activeTextBox is null || _editingText is null)
        {
            return;
        }

        TextBox box = _activeTextBox;
        TextAnnotation annotation = _editingText;
        _activeTextBox = null;
        _editingText = null;
        // Esc, Ctrl+Enter and a canvas click finish inside the box; give the keyboard back
        // to the canvas so the next letter is a shortcut. A commit caused by focus moving
        // elsewhere (a slider, a swatch) leaves that new focus alone.
        bool hadKeyboardFocus = box.IsKeyboardFocusWithin;

        box.TextChanged -= OnLiveTextBoxTextChanged;
        DetachCaretOutline();
        _overlayCanvas.Children.Remove(box);

        bool hadText = !string.IsNullOrEmpty(box.Text);
        bool creating = _controller.IsCreatingText;
        if (cancel) _controller.CancelTextEdit(annotation);
        else _controller.CommitTextEdit(annotation, box.Text ?? string.Empty);
        SetStatus(cancel ? UiText.Get("EditorText_Cancelled")
            : !hadText ? UiText.Get("Text_8BDB6F46B7FF")
            : creating ? UiText.Format("EditorFlow_Added", UiText.Get("Text_258AD4B095A1"))
            : UiText.Get("EditorText_Updated"));
        DraftChanged?.Invoke(this, EventArgs.Empty);
        UpdateInspector();
        // The canvas showed the plain arrow while typing; show what is under the pointer now.
        RefreshPointerFeedback();
        if (hadKeyboardFocus)
        {
            Focus();
        }
    }

    /// <summary>
    /// Crops the capture and its annotation layer to <paramref name="region"/> as one
    /// undoable step. The base bitmap is re-derived on undo via
    /// <see cref="ApplyUncroppedBaseBitmap"/>.
    /// </summary>
    internal void ApplyCrop(RectD region)
    {
        RectD normalized = region.Normalized().ClampTo(new RectD(0, 0, _canvasWidth, _canvasHeight)).ToPixelBounds();
        if (normalized.Width < 2 || normalized.Height < 2)
        {
            SelectTool(EditorTool.Select);
            return;
        }

        CommitActiveText();
        // Cut from the base the user currently sees. After a rotation that base is the
        // rotated bitmap; the untouched selection would yield the wrong region (or read
        // past its bounds, because the clamp above uses the rotated canvas size).
        BitmapSource cropBase = _surface.Frame.Bitmap;
        int x = (int)Math.Floor(normalized.X);
        int y = (int)Math.Floor(normalized.Y);
        int width = (int)Math.Ceiling(normalized.Width);
        int height = (int)Math.Ceiling(normalized.Height);
        BitmapSource cropped = CopyCrop(cropBase, new Int32Rect(x, y, width, height));

        // The crop command's history refresh adopts these pixels instead of cutting the same
        // region a second time out of the re-rotated original (see SyncBaseBitmapWithDocument).
        // They were the base that refresh ended with anyway, because this method swapped them
        // in right after it. A crop the controller does not record (the whole canvas) raises
        // no refresh, so the pixels are swapped in here as before.
        bool adopted;
        _cropBaseForHistory = cropped;
        try
        {
            _controller.CropDocument(normalized);
        }
        finally
        {
            adopted = _cropBaseForHistory is null;
            _cropBaseForHistory = null;
        }

        if (!adopted) SwapBaseBitmap(cropped, new RectD(0, 0, width, height));
        SelectTool(EditorTool.Select);
        SetStatus(UiText.Get("Tools_CropApplied"));
    }

    /// <summary>
    /// The cropped base <see cref="ApplyCrop"/> already cut, waiting for the history refresh
    /// its crop command raises; <see langword="null"/> at any other time.
    /// </summary>
    private BitmapSource? _cropBaseForHistory;

    // ---- Image insertion -----------------------------------------------------------

    private async void InsertImage(PointD image) => await InsertImageCommandAsync(image);

    /// <summary>The image tool's click: the library picker when there is a library, else the file dialog.</summary>
    internal async Task InsertImageCommandAsync(PointD image)
    {
        // With a library, the picker comes first and offers the file dialog as one of its ways out.
        if (ReadLibraryImages() is { } library)
        {
            LibraryImagePick? pick = ShowLibraryImagePicker(library);
            if (pick is null)
            {
                SelectTool(EditorTool.Select);
                return;
            }

            if (!pick.Browse)
            {
                await InsertLibraryImagesAsync(pick.Entries, image);
                return;
            }
        }

        string? path = PickImageFilePath();
        if (path is null)
        {
            SelectTool(EditorTool.Select);
            return;
        }

        // An unexpected decoding failure still surfaces through the dispatcher's unhandled
        // exception handling, as it did when the file was decoded inside this handler.
        await InsertImageFileAsync(path, image);
    }

    /// <summary>
    /// Shows the file dialog for an image and returns the chosen path, or <see langword="null"/>
    /// when cancelled. Tests substitute the modal dialog.
    /// </summary>
    internal Func<string?>? PickImageFilePathOverride { get; set; }

    private string? PickImageFilePath()
    {
        if (PickImageFilePathOverride is { } pick) return pick();
        var dialog = new OpenFileDialog
        {
            Title = UiText.Get("Text_B2FD5E226F6B"),
            Filter = UiText.Get("Text_DC9F5ED04461"),
            CheckFileExists = true,
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    /// <summary>
    /// Decodes <paramref name="path"/> off the UI thread and adds it, centred on
    /// <paramref name="image"/>, as one undoable image annotation once its pixels are ready.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Decoding a large picture on the UI thread froze the editor. The pixels are decoded at
    /// their original resolution on a background STA and frozen; naming, fitting and adding
    /// them stay on the UI thread and are unchanged: at most a third of the canvas, centred on
    /// the click, one undo step, the image selected and announced.
    /// </para>
    /// <para>
    /// The editor stays usable meanwhile. The picture is dropped when the editor closed first
    /// (a commit completed or the window unloaded). It waits while a commit holds the document
    /// or the user is in the middle of a gesture, a caption or a crop frame, so it never lands
    /// inside one, and it is centred on the canvas when a rotation or crop in the meantime
    /// moved the clicked pixels. A file that is not a readable image is reported as before,
    /// unless the editor has closed.
    /// </para>
    /// <para>
    /// Until it is added or dropped the picture counts as an editing operation: a commit
    /// started meanwhile waits for it and saves it (see <see cref="Commit"/>), and the window's
    /// exit paths wait for it, exactly as they found the synchronous insert already done.
    /// </para>
    /// </remarks>
    internal Task InsertImageFileAsync(string path, PointD image) =>
        WhilePendingImageAsync(() => InsertPendingImageAsync(path, image));

    /// <summary>
    /// Runs <paramref name="work"/> as a picked picture not yet added or dropped, so a commit or
    /// close started meanwhile waits for it (see <see cref="ImageInsertsSettledAsync"/>).
    /// </summary>
    private async Task WhilePendingImageAsync(Func<Task> work)
    {
        CommitActiveText();
        _pendingImageInserts++;
        try
        {
            await work();
        }
        finally
        {
            if (--_pendingImageInserts == 0 && _imageInsertsSettled is { } settled)
            {
                _imageInsertsSettled = null;
                settled.TrySetResult();
            }
        }
    }

    private async Task InsertPendingImageAsync(string path, PointD image, bool asStamp = false)
    {
        CancellationToken closed = (_imageInsertCts ??= new CancellationTokenSource()).Token;
        var geometry = (_controller.RotationTurns, _controller.CropOrigin, _canvasWidth, _canvasHeight);
        // Both outcomes end on the select tool. Switching now means a click while the picture
        // is read selects, as it would after the insertion, instead of opening a second picker.
        if (_controller.Tool == EditorTool.Image) SelectTool(EditorTool.Select);
        AnnotationImageStore.DecodedFile? decoded;
        try
        {
            // Closing stops the wait at once, so a commit waiting for this picture is not held
            // by a decode whose result would be dropped anyway.
            decoded = await DecodeImageForInsert(path).WaitAsync(closed);
        }
        catch (OperationCanceledException) when (closed.IsCancellationRequested)
        {
            return;
        }

        while (!IsImageInsertClosed(closed) && ImageInsertMustWait)
        {
            await Task.Delay(50);
        }

        if (IsImageInsertClosed(closed))
        {
            return;
        }

        if (decoded is null)
        {
            if (asStamp)
            {
                // The stored stamp is damaged, not a file the user just picked.
                ForgetUnreadableStamp();
                return;
            }

            ReportUnreadableImage();
            // Back to the select tool, as before, but never by discarding a crop frame that a
            // commit waiting for this picture is about to apply.
            if (_crop is null) SelectTool(EditorTool.Select);
            return;
        }

        if (geometry != (_controller.RotationTurns, _controller.CropOrigin, _canvasWidth, _canvasHeight))
        {
            image = new PointD(_canvasWidth / 2.0, _canvasHeight / 2.0);
        }

        (BitmapSource Bitmap, string AssetFileName) loaded = _imageStore.Register(decoded);
        AddRegisteredImage(loaded, image, asStamp);
    }

    private void AddRegisteredImage((BitmapSource Bitmap, string AssetFileName) loaded, PointD image, bool asStamp,
        bool keepInside = false)
    {
        BitmapSource bitmap = loaded.Bitmap;
        int sourceWidth = bitmap.PixelWidth;
        int sourceHeight = bitmap.PixelHeight;
        if (asStamp)
        {
            AddStampAnnotation(loaded.AssetFileName, bitmap);
            return;
        }

        // Fit the image to at most a third of the current canvas, preserving aspect ratio,
        // centred on the click. The canvas tracks rotation and crop; the original capture
        // region does not.
        double maxWidth = _canvasWidth / 3;
        double maxHeight = _canvasHeight / 3;
        double aspect = sourceHeight > 0 ? (double)sourceWidth / sourceHeight : 1.0;

        double width = Math.Min(sourceWidth, maxWidth);
        double height = width / aspect;
        if (height > maxHeight)
        {
            height = maxHeight;
            width = height * aspect;
        }

        var rect = new RectD(image.X - (width / 2), image.Y - (height / 2), width, height);
        if (keepInside) rect = rect.ClampTo(new RectD(0, 0, _canvasWidth, _canvasHeight));
        _controller.AddImageAnnotation(loaded.AssetFileName, sourceWidth, sourceHeight, rect);
        _insertedPng.Schedule(loaded.AssetFileName, bitmap, Dispatcher);
        SyncToolButtons();
        SetStatus(UiText.Format("EditorFlow_Added", UiText.Get("Text_302BAE127938")));
    }

    /// <summary>Cancelled when the editor unloads, so pictures still decoding are dropped.</summary>
    private CancellationTokenSource? _imageInsertCts;

    /// <summary>Picked pictures not yet added or dropped.</summary>
    private int _pendingImageInserts;

    /// <summary>Completed when <see cref="_pendingImageInserts"/> returns to zero.</summary>
    private TaskCompletionSource? _imageInsertsSettled;

    /// <summary>A commit has prepared the document and waits for picked pictures before saving.</summary>
    private bool _commitAwaitingImages;

    /// <summary>
    /// Completes once every picked picture has been added or dropped; at once when none is
    /// pending. A caller that must not act on the document without them (a commit, a close)
    /// awaits it on the UI thread.
    /// </summary>
    internal Task ImageInsertsSettledAsync() => _pendingImageInserts == 0
        ? Task.CompletedTask
        : (_imageInsertsSettled ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    private bool IsImageInsertClosed(CancellationToken closed) => _completed || closed.IsCancellationRequested;

    /// <summary>
    /// Whether a decoded picture must wait before it is added: a commit holds the document,
    /// or a pointer gesture, caption or crop frame is in progress. A commit waiting for the
    /// picture has already finished the caption, gesture and crop, so the picture goes in.
    /// </summary>
    private bool ImageInsertMustWait => !_commitAwaitingImages && (_commitInProgress || _activeTextBox is not null
        || (_crop is not null && _redactionCts is not { IsCancellationRequested: false })
        || _mosaicDragging || _edgeCropStart is not null || _viewport.IsMouseCaptured);

    /// <summary>
    /// Decodes a picked file off the UI thread. Tests substitute it to decide when decoding
    /// finishes; the result must be frozen.
    /// </summary>
    internal Func<string, Task<AnnotationImageStore.DecodedFile?>> DecodeImageForInsert { get; set; } =
        static path => Threading.StaThreadTask.RunAsync(() => AnnotationImageStore.Decode(path), "MyCapture image insert decoder");

    /// <summary>Tells the user the picked file is not a readable image. Tests substitute the modal dialog.</summary>
    internal Action ReportUnreadableImage { get; set; } = static () => MyCapture.App.Themes.ThemedDialog.Show(
        UiText.Get("Text_5DD4908475B6"),
        "MyCapture",
        MessageBoxButton.OK,
        MessageBoxImage.Warning);

    // ---- Layout construction -------------------------------------------------------

    internal IEnumerable<Action> LayoutSteps()
    {
        yield return AddCommandBar;
        yield return AddWorkspace;
        yield return AddStatusBar;
        yield return InitializeInput;
    }

    private void AddCommandBar()
    {
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // command bar
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // body
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // status

        UIElement commandBar = _workspaceCommandBar = BuildCommandBar();
        Grid.SetRow(commandBar, 0);
        Children.Add(commandBar);
    }

    private void AddWorkspace()
    {
        UIElement body = BuildBody();
        Grid.SetRow(body, 1);
        Children.Add(body);
    }

    private void AddStatusBar()
    {
        UIElement statusBar = _workspaceStatusBar = BuildStatusBar();
        Grid.SetRow(statusBar, 2);
        Children.Add(statusBar);
        AttachColorFlyoutLayer();
    }

    private Border BuildCommandBar()
    {
        _editCommands = BuildEditCommands();
        _cropCommands = BuildCropCommands();
        var modes = new Grid();
        modes.Children.Add(_editCommands);
        modes.Children.Add(_cropCommands);
        UpdateCommandMode();

        // Same surface as the title bar and the editor body, with no rule underneath, so the
        // caption and the commands read as one header rather than two stacked bars.
        var bar = new Border
        {
            Name = "AnnotationCommandBar",
            Padding = new Thickness(8, 6, 8, 6),
            Child = modes,
            SnapsToDevicePixels = true,
        };
        bar.SetResourceReference(Border.BackgroundProperty, "Surface.Base");
        return bar;
    }

    /// <summary>
    /// The everyday commands: history and the image commands on the left; the ways to finish
    /// on the right, in WinUI dialog order (the action, then the way out).
    /// </summary>
    private CommandGroupsPanel BuildEditCommands()
    {
        var left = CommandRow();
        left.Name = "AnnotationEditCommands";
        _undoButton = IconTextButton(UiText.Get("Text_CE706412FA75"), UiText.Get("Text_C61A081610C9"), "Icon.Undo", FallbackUndo, () =>
        {
            using var update = BatchInspectorUpdate();
            if (_controller.PerformUndo() || TryUndoUnretainedMosaic())
            {
                SetStatus(UiText.Get("Text_DAF93C3AA95D"));
            }
        });
        _redoButton = IconTextButton(UiText.Get("Text_078C44D5A66E"), UiText.Get("Text_F457141C336A"), "Icon.Redo", FallbackRedo, () =>
        {
            using var update = BatchInspectorUpdate();
            if (_controller.PerformRedo())
            {
                SetStatus(UiText.Get("Text_8B22B7BBB0CD"));
            }
        });
        left.Children.Add(_undoButton);
        left.Children.Add(_redoButton);
        left.Children.Add(Separator());

        // Crop keeps its own controls; everyday rotation is also one click from the canvas.
        _rotationCommands = BuildRotationCommands();

        // The single way into crop; the ratio and automatic margin finder live in that mode.
        Button crop = IconTextButton(UiText.Get("Tools_Crop"), UiText.Get("Tools_Crop"), "Icon.Crop", FallbackCrop,
            () => { SelectTool(EditorTool.Crop); Focus(); });
        AutomationProperties.SetAutomationId(crop, "Capture410Crop");
        left.Children.Add(crop);
        _editRotateLeftButton = BuildEditRotationButton(-1);
        _editRotateRightButton = BuildEditRotationButton(1);
        left.Children.Add(_editRotateLeftButton);
        left.Children.Add(_editRotateRightButton);

        _redactButton = IconTextButton(
            UiText.Get("Text_E395E2567985"),
            UiText.Get("Text_A31A72A338DD"),
            "Phase2.PrivacyMask", () => PrivacyMaskGeometry,
            () => _ = ApplyPrivacyRedactionsAsync());
        ToolTipService.SetShowOnDisabled(_redactButton, true);
        RefreshRedactAvailability();
        left.Children.Add(_redactButton);

        // Text recognition of what the editor shows now, beside the other text-reading command.
        _copyTextButton = IconTextButton(
            UiText.Get("EditorFlow_CopyText"),
            UiText.Get("EditorFlow_CopyTextHint"),
            "Icon.Text", FallbackText,
            () => _ = RecognizeCurrentTextAsync());
        AutomationProperties.SetAutomationId(_copyTextButton, "EditorFlowCopyText");
        ToolTipService.SetShowOnDisabled(_copyTextButton, true);
        RefreshCopyTextAvailability();
        left.Children.Add(_copyTextButton);

        var right = CommandRow();
        right.Name = "AnnotationResultCommands";
        Button save = BuildSaveOverflowMenu();
        Button done = IconTextButton(
            UiText.Get("EditorFlow_CopyAndClose"), UiText.Get("EditorFlow_CopyHint"), "Icon.Copy", FallbackCopy,
            () => Commit(EditorCommitAction.Done));
        done.SetResourceReference(FrameworkElement.StyleProperty, "Button.Primary");
        CommandButtonPresentation.KeepLabel(done);
        CommandButtonPresentation.CollapseOrder(save, 8);
        AutomationProperties.SetAutomationId(done, "EditorFlowDone");
        right.Children.Add(save);
        right.Children.Add(done);
        _pinButton = IconTextButton(UiText.Get("QuickAccess.Pin"), UiText.Get("EditorFlow_PinHint"),
            "Icon.Pin", () => Geometry.Parse("M10,17.5 L10,12.25 M6.25,12.25 L13.75,12.25 L12.5,8.5 L13,3.75 L7,3.75 L7.5,8.5 Z"),
            PinAndClose);
        AutomationProperties.SetAutomationId(_pinButton, "EditorFlowPin");
        // An output like save to file beside it, so it takes the same bordered surface.
        _pinButton.SetResourceReference(StyleProperty, "Button.Secondary");
        CommandButton(_pinButton, borderless: false);
        CommandButtonPresentation.CollapseOrder(_pinButton, 7);
        RefreshPinShortcut();
        _pinButton.Loaded += (_, _) => RefreshPinShortcut();
        IsKeyboardFocusWithinChanged += (_, _) => RefreshPinShortcut();
        right.Children.Add(_pinButton);
        right.Children.Add(BuildResultMoreMenu());

        foreach (var (button, command, borderless) in new[] { (_undoButton, "Undo", true), (_redoButton, "Redo", true),
            (crop, "Crop", true), (_redactButton, "Privacy", true), (done, "Copy", false) })
        {
            CommandButton(button, borderless, ShortcutScope.Annotation, command);
        }

        CommandButton(save, borderless: false);
        done.ToolTip = $"{UiText.Get("EditorFlow_CopyHint")} ({ShortcutCatalog.Hints(ShortcutScope.Annotation, "Copy", "Done")})";
        CommandButton(_copyTextButton, borderless: true);
        CommandButtonPresentation.AlwaysIcon(_undoButton);
        CommandButtonPresentation.AlwaysIcon(_redoButton);
        // A narrow bar hides names one at a time: first where the icon alone is unmistakable,
        // last where it could be taken for a tool (the T on the tool rail) or needs its purpose named.
        CommandButtonPresentation.CollapseOrder(crop, 2);
        CommandButtonPresentation.CollapseOrder(_redactButton, 5);
        CommandButtonPresentation.CollapseOrder(_copyTextButton, 6);
        var panel = new CommandGroupsPanel { Children = { left, right } };
        AutomationProperties.SetName(panel, UiText.Get("EditorFlow_CommandBarName"));
        return panel;
    }

    /// <summary>
    /// Crop mode replaces the command bar, as in Photos: rotation, the frame ratio and the
    /// automatic margin finder on the left, then Apply and Cancel.
    /// </summary>
    private CommandGroupsPanel BuildCropCommands()
    {
        var left = CommandRow();
        _cropRotationHost = new Border { Child = _rotationCommands };
        left.Children.Add(_cropRotationHost);
        left.Children.Add(Separator());

        var ratioLabel = new TextBlock
        {
            Text = UiText.Get("Crop.Ratio"),
            FontSize = TypeScale.Caption,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 6, 0),
        };
        ratioLabel.SetResourceReference(TextBlock.ForegroundProperty, "Text.Secondary");
        left.Children.Add(ratioLabel);
        _cropRatio = new ComboBox { MinHeight = 32, MinWidth = 96, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
        foreach (string label in new[] { UiText.Get("Crop.Free"), UiText.Get("Crop.Original"), "1:1", "4:3", "16:9", "9:16" }) _cropRatio.Items.Add(label);
        AutomationName(_cropRatio, UiText.Get("Crop.Ratio"));
        _cropRatio.SelectedIndex = 0;
        _cropRatio.SelectionChanged += (_, _) =>
        {
            ApplyCropRatio();
            RefreshCrop();
        };
        ReturnFocusAfterMousePick(_cropRatio);
        left.Children.Add(_cropRatio);

        _autoTrimButton = IconTextButton(UiText.Get("Capture410.AutoTrim"), UiText.Get("Capture410.AutoTrimHint"),
            "Icon.Crop", FallbackCrop, () => _ = PreviewAutomaticTrimAsync());
        AutomationProperties.SetAutomationId(_autoTrimButton, "Capture410AutoTrim");
        left.Children.Add(_autoTrimButton);

        var right = CommandRow();
        Button apply = IconTextButton(UiText.Get("Crop.Apply"), UiText.Get("EditorFlow_CropApplyHint"), "Icon.Check", FallbackCheck, ApplyPendingCrop);
        apply.SetResourceReference(StyleProperty, "Button.Primary");
        CommandButtonPresentation.KeepLabel(apply);
        Button cancel = IconTextButton(UiText.Get("Text_BE876433993A"), UiText.Get("EditorFlow_CropCancelHint"), "Icon.Close", FallbackClose, () =>
        {
            CancelPendingCrop();
            Focus();
        });
        AutomationProperties.SetAutomationId(apply, "EditorFlowCropApply");
        AutomationProperties.SetAutomationId(cancel, "EditorFlowCropCancel");
        right.Children.Add(apply);
        right.Children.Add(cancel);

        CommandButton(_autoTrimButton, borderless: true);
        CommandButton(apply, borderless: false, ShortcutScope.Crop, "Apply");
        CommandButton(cancel, borderless: true, ShortcutScope.Crop, "Cancel");
        var panel = new CommandGroupsPanel { Children = { left, right } };
        AutomationProperties.SetName(panel, UiText.Get("EditorFlow_CropBarName"));
        return panel;
    }

    private StackPanel BuildRotationCommands()
    {
        // The image-plus-arrow symbols and names distinguish image rotation from undo/redo.
        _rotateLeftButton = IconTextButton(UiText.Get("EditorUx_RotateLeft"), UiText.Get("EditorUx_RotateLeftHint"), "Icon.RotateLeft", FallbackRotateLeft, () => RotateCapture(-1));
        _rotateRightButton = IconTextButton(UiText.Get("EditorUx_RotateRight"), UiText.Get("EditorUx_RotateRightHint"), "Icon.RotateRight", FallbackRotateRight, () => RotateCapture(1));
        AutomationName(_rotateLeftButton, UiText.Get("EditorUx_RotateLeftHint"));
        AutomationName(_rotateRightButton, UiText.Get("EditorUx_RotateRightHint"));
        CommandButton(_rotateLeftButton, borderless: true, ShortcutScope.Annotation, "RotateLeft");
        CommandButton(_rotateRightButton, borderless: true, ShortcutScope.Annotation, "RotateRight");
        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _rotateLeftButton, _rotateRightButton },
        };
    }

    private Button BuildEditRotationButton(int direction)
    {
        bool left = direction < 0;
        string command = left ? "RotateLeft" : "RotateRight";
        Button button = IconTextButton(UiText.Get(left ? "EditorUx_RotateLeft" : "EditorUx_RotateRight"),
            UiText.Get(left ? "EditorUx_RotateLeftHint" : "EditorUx_RotateRightHint"),
            left ? "Icon.RotateLeft" : "Icon.RotateRight", left ? FallbackRotateLeft : FallbackRotateRight,
            () => RotateCapture(direction));
        AutomationProperties.SetAutomationId(button, "Editor" + command);
        AutomationName(button, UiText.Get(left ? "EditorUx_RotateLeftHint" : "EditorUx_RotateRightHint"));
        CommandButton(button, borderless: true, ShortcutScope.Annotation, command);
        CommandButtonPresentation.AlwaysIcon(button);
        return button;
    }

    private static StackPanel CommandRow() => new()
    {
        Orientation = Orientation.Horizontal,
        VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>
    /// Gives a command bar button its shortcut (tooltip, accelerator key and the visible key
    /// line beneath it) and the bar's common padding, type size and height.
    /// </summary>
    /// <remarks>
    /// The disabled look comes from the shared button styles: each button level keeps its shape
    /// and only dims. <paramref name="borderless"/> marks an editing command (undo, crop, rotate,
    /// redact, copy text, cancel), drawn as a borderless tool button with its icon and name. Only
    /// the output commands (save to file, pin) keep the bordered secondary surface and Done (copy)
    /// the fill, so the bar reads as tools, outputs and one finishing action.
    /// </remarks>
    private void CommandButton(Button button, bool borderless, ShortcutScope? scope = null, string? command = null)
    {
        if (scope is { } shortcutScope && command is not null)
        {
            AttachEditorShortcut(button, shortcutScope, command);
        }

        if (borderless) button.SetResourceReference(StyleProperty, "Button.Ghost");
        button.Width = double.NaN;
        CommandButtonPresentation.Apply(button);
        CommandButtonPresentation.ReserveHint(button);
    }

    private void ApplyCropRatio() =>
        _crop?.SetRatio(_cropRatio.SelectedIndex switch { 1 => (double)_canvasWidth / _canvasHeight, 2 => 1, 3 => 4.0 / 3, 4 => 16.0 / 9, 5 => 9.0 / 16, _ => null });

    /// <summary>Shows the crop commands while a crop frame is open and the everyday commands otherwise.</summary>
    private void UpdateCommandMode()
    {
        if (_editCommands is null || _cropCommands is null) return;
        bool cropping = _crop is not null;
        bool hidingFocus = (cropping ? _editCommands : _cropCommands).IsKeyboardFocusWithin;
        if (hidingFocus) Focus();
        // Hidden mode still measures in the overlay grid, reserving the larger command height.
        _editCommands.Visibility = cropping ? Visibility.Hidden : Visibility.Visible;
        _cropCommands.Visibility = cropping ? Visibility.Visible : Visibility.Hidden;
    }

    /// <summary>Whether the crop commands are showing, for tests.</summary>
    internal bool IsCropCommandBarVisible => _cropCommands.Visibility == Visibility.Visible;

    /// <summary>The tool rail's groups, top to bottom, for tests.</summary>
    internal IReadOnlyList<IReadOnlyList<EditorTool>> ToolGroups => _toolGroups;

    private Button BuildSaveOverflowMenu()
    {
        var menu = new ContextMenu { MinWidth = 230 };

        var quickSave = new MenuItem
        {
            Header = UiText.Get("Text_DFC084A111D0"),
            InputGestureText = ShortcutCatalog.Get(ShortcutScope.Annotation, "Save").Hint,
            Icon = BuildIcon("Icon.Save", FallbackSave, 16),
        };
        quickSave.Click += (_, _) => Commit(EditorCommitAction.QuickSave);
        AutomationName(quickSave, UiText.Get("Text_DFC084A111D0"));

        var saveAs = new MenuItem
        {
            Header = UiText.Get("Text_A81F975C401F"),
            InputGestureText = ShortcutCatalog.Get(ShortcutScope.Annotation, "SaveAs").Hint,
            Icon = BuildIcon("Icon.SaveAs", FallbackSaveAs, 16),
        };
        saveAs.Click += (_, _) => Commit(EditorCommitAction.SaveAs);
        AutomationName(saveAs, UiText.Get("Text_A81F975C401F"));

        menu.Items.Add(quickSave);
        menu.Items.Add(saveAs);
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        content.Children.Add(BuildIcon("Icon.Save", FallbackSave, 16));
        content.Children.Add(new TextBlock
        {
            // "Save" alone read like Done, which also saves (to the library); this one writes a file.
            Text = UiText.Get("EditorFlow_SaveToFile"),
            FontSize = TypeScale.Caption,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 4, 0),
        });
        content.Children.Add(BuildIcon("Icon.ChevronDown", FallbackChevronDown, 12));

        var button = new Button
        {
            Content = content,
            ToolTip = UiText.Get("EditorFlow_SaveToFileHint"),
            MinWidth = 78,
            Margin = new Thickness(2, 0, 2, 0),
            ContextMenu = menu,
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, "Button.Secondary");
        AutomationName(button, UiText.Get("EditorFlow_SaveToFile"));
        AutomationProperties.SetAutomationId(button, "EditorFlowSaveToFile");
        PreserveEditorMouseFocus(button);
        button.Click += (_, _) =>
        {
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        };
        return button;
    }

    private UIElement BuildBody()
    {
        var grid = new Grid
        {
            Background = Brush("Surface.Base", Color.FromRgb(0x0B, 0x0F, 0x17)),
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ToolRailWidth) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        grid.SetResourceReference(Panel.BackgroundProperty, "Surface.Base");
        UIElement toolRail = _workspaceToolRail = BuildToolRail();
        Grid.SetColumn(toolRail, 0);
        Grid.SetRowSpan(toolRail, 2);
        grid.Children.Add(toolRail);

        _inspectorPanel = BuildInspector();
        Grid.SetColumn(_inspectorPanel, 1);
        grid.Children.Add(_inspectorPanel);

        UIElement viewportFrame = BuildViewport();
        Grid.SetColumn(viewportFrame, 1);
        Grid.SetRow(viewportFrame, 1);
        grid.Children.Add(viewportFrame);

        return grid;
    }

    private Border BuildToolRail()
    {
        // Grouped by intent, a rule between groups: select / shapes / freehand / words and
        // numbers / covering / pictures. Each group starts a new row of the two-column grid,
        // so a row never pairs tools from different groups. Crop is not here: it is an image
        // command in the top bar, next to the rotate commands it now contains.
        var groups = new StackPanel { Name = "AnnotationToolGroups", VerticalAlignment = VerticalAlignment.Top };
        ToolGroup(groups, (EditorTool.Select, UiText.Get("Text_8D1A750C9351"), UiText.Get("Text_8A3ADCEB89EF"), "Icon.Select", FallbackSelect));
        ToolGroup(groups,
            (EditorTool.Rectangle, UiText.Get("Text_DC0760235344"), UiText.Get("Text_B659038CC17D"), "Icon.Rectangle", FallbackRectangle),
            (EditorTool.Ellipse, UiText.Get("Tools.Ellipse"), UiText.Get("Tools.Ellipse"), "Icon.Ellipse", () => new EllipseGeometry(new Rect(3, 3, 14, 14))),
            (EditorTool.Arrow, UiText.Get("Text_2785CE58DF74"), UiText.Get("Text_D53ABD064C5E"), "Icon.Arrow", FallbackArrow));
        ToolGroup(groups,
            (EditorTool.Pen, UiText.Get("Text_37DB9D0B1C8E"), UiText.Get("Text_684786FB2840"), "Icon.Pen", FallbackPen),
            (EditorTool.Highlighter, UiText.Get("Tools.Highlighter"), UiText.Get("Tools.Highlighter"), "Icon.Highlighter", () => Geometry.Parse("M4,14 L13,3 L17,7 L8,18 Z M2,18 H12")),
            (EditorTool.Eraser, UiText.Get("Tools.Eraser"), UiText.Get("Tools.Eraser"), "Icon.Eraser", () => Geometry.Parse(EditorCursors.EraserFallback)));
        AutomationProperties.SetHelpText(_toolButtons[EditorTool.Eraser], UiText.Get("Tools.EraserHelp"));
        ToolGroup(groups,
            (EditorTool.Text, UiText.Get("Text_258AD4B095A1"), UiText.Get("Text_B3711BAFCD9C"), "Icon.Text", FallbackText),
            (EditorTool.StepNumber, UiText.Get("Tools.StepNumber"), UiText.Get("EditorUx_StepNumberToolTip"), "Icon.StepNumber", () => Geometry.Parse("M10,2.75 A7.25,7.25 0 1 1 10,17.25 A7.25,7.25 0 1 1 10,2.75 Z M8.25,7.75 L10.5,6.25 V13.75")));
        // Keep the purpose sentence in accessibility help; tooltips use the shared name/key form.
        AutomationProperties.SetHelpText(_toolButtons[EditorTool.StepNumber], UiText.Get("EditorUx_StepNumberInstruction"));
        ToolGroup(groups,
            (EditorTool.Mosaic, UiText.Get("EditorObscure_Name"), UiText.Get("EditorObscure_Name"), "Icon.Mosaic", FallbackMosaic));
        ToolGroup(groups, (EditorTool.Image, UiText.Get("Text_302BAE127938"), UiText.Get("Text_93D363BDFEA5"), "Icon.Image", FallbackImage));
        // The stamp command takes the free cell beside the image tool: it is a command, not a mode.
        ((Panel)groups.Children[^1]).Children.Add(BuildStampButton());

        var panel = new Border { Name = "AnnotationToolRail", Child = groups };
        panel.SetResourceReference(FrameworkElement.StyleProperty, "Rail.Panel");
        panel.SetResourceReference(Border.BackgroundProperty, "Surface.Base");
        panel.BorderThickness = new Thickness(0);
        panel.CornerRadius = new CornerRadius(0);
        // Tighter than the shared rail padding: six groups must still fit the 460 DIP minimum height.
        panel.Padding = new Thickness(6, 4, 6, 4);
        // A wrapped command row reduces the available rail height. Keep every tool's
        // hit area intact and reclaim only spacing between tools and intent groups.
        var regularHeight = panel.Padding.Top + panel.Padding.Bottom + groups.Children
            .OfType<FrameworkElement>()
            .Sum(child => child is UniformGrid grid
                ? Math.Ceiling(grid.Children.Count / (double)grid.Columns) * 40
                : 9);
        panel.SizeChanged += (_, _) =>
        {
            var compact = panel.ActualHeight < regularHeight;
            foreach (var button in _toolButtons.Values.Append(_stampButton))
            {
                button.Margin = new Thickness(0, compact ? 0 : 1, 0, compact ? 0 : 1);
            }

            foreach (var separator in groups.Children.OfType<Border>())
            {
                separator.Margin = new Thickness(8, compact ? 0 : 4, 8, compact ? 0 : 4);
            }
        };
        return panel;
    }

    private void ToolGroup(Panel groups, params (EditorTool Tool, string Label, string ToolTip, string Icon, Func<Geometry> Fallback)[] tools)
    {
        if (groups.Children.Count > 0)
        {
            groups.Children.Add(RailSeparator());
        }

        var grid = new UniformGrid { Columns = 2 };
        foreach (var (tool, label, toolTip, icon, fallback) in tools)
        {
            AddToolButton(grid, tool, label, toolTip, icon, fallback);
        }

        groups.Children.Add(grid);
        _toolGroups.Add([.. tools.Select(item => item.Tool)]);
    }

    private Border RailSeparator()
    {
        var rule = new Border
        {
            Height = 1,
            Margin = new Thickness(8, 4, 8, 4),
            SnapsToDevicePixels = true,
            Tag = "AnnotationToolGroupSeparator",
        };
        rule.SetResourceReference(Border.BackgroundProperty, "Border.Subtle");
        return rule;
    }

    private Border BuildViewport()
    {
        _viewport.SetResourceReference(Panel.BackgroundProperty, "Surface.Canvas");
        _viewport.Children.Add(_surface);
        _overlayCanvas.IsHitTestVisible = true;
        _overlayCanvas.Background = null;
        _viewport.Children.Add(_overlayCanvas);

        var frame = new Border
        {
            Name = "AnnotationCanvasWorkspace",
            ClipToBounds = true,
            Child = _viewport,
        };
        // The source already owns its precise pixel edge and inset. A second rounded frame
        // and inset only boxed the work area in; the canvas now reaches the quiet chrome.
        frame.SetResourceReference(Border.BackgroundProperty, "Surface.Canvas");
        return frame;
    }

    private Border BuildInspector()
    {
        TrackInspectorMeasureResources();
        var stack = new PropertyGroupsPanel { Name = "AnnotationPropertyBar", Orientation = Orientation.Horizontal };
        _propertyGroups = stack;
        KeyboardNavigation.SetTabNavigation(stack, KeyboardNavigationMode.Continue);
        _inspectorTitle = new TextBlock
        {
            Text = UiText.Get("Text_33406FC582BE"),
            Visibility = Visibility.Collapsed,
        };
        stack.Children.Add(_inspectorTitle);

        _colorSection = DeferredSection("AnnotationColorProperties");
        _thicknessSection = DeferredSection("AnnotationThicknessProperties");
        _shapeStyleSection = DeferredSection("AnnotationShapeProperties");
        _arrowHeadSection = DeferredSection("AnnotationArrowHeadProperties");
        _fillSection = DeferredSection("AnnotationFillProperties");
        _stepSection = DeferredSection("AnnotationStepProperties");
        _fontFamilySection = DeferredSection("AnnotationFontFamilyProperties");
        _fontSizeSection = DeferredSection("AnnotationFontSizeProperties");
        _textStyleSection = DeferredSection("AnnotationTextStyleProperties");
        _blurSection = DeferredSection("AnnotationBlurProperties");
        _mosaicSection = DeferredSection("AnnotationMosaicProperties");
        _cropSection = DeferredSection("AnnotationCropProperties");
        // Keep the numeric inputs' IME contract ready before building the crop chrome.
        _cropWidth = CropDimensionInput();
        _cropHeight = CropDimensionInput();
        // A caption can be inserted from the canvas before the Text tool opens.
        // Keep its size model stable while the stepper and other tools stay deferred.
        _fontSizeSlider = CreateFontSizeModel();

        _deleteButton = PropertyButton(BuildIcon("Icon.Delete", () => Geometry.Parse(
            "M3.75,5.75 L16.25,5.75 M7.5,5.75 L7.5,3.75 L12.5,3.75 L12.5,5.75 M5.25,5.75 L6,16.25 L14,16.25 L14.75,5.75 M8.25,8.25 L8.5,13.75 M11.75,8.25 L11.5,13.75"), 20),
            UiText.Get("Text_0DED92FCE6B0"));
        _deleteButton.ToolTip = UiText.Get("Text_7DFFA4D81765");
        AutomationProperties.SetAutomationId(_deleteButton, "AnnotationDeleteSelection");
        AutomationProperties.SetAcceleratorKey(_deleteButton, ShortcutCatalog.Get(ShortcutScope.Annotation, "Delete").Hint);
        PreserveEditorMouseFocus(_deleteButton);
        _deleteButton.Click += (_, _) => DeleteSelected();
        _deleteButton.HorizontalAlignment = HorizontalAlignment.Left;
        _deleteButton.HorizontalContentAlignment = HorizontalAlignment.Center;
        _deleteButton.Height = 32;
        _deleteButton.MinHeight = 32;
        _deleteButton.Margin = PropertyMargin;
        stack.Children.Add(_deleteButton);

        var border = new Border
        {
            Name = "AnnotationPropertyBarHost",
            Height = 48,
            Padding = new Thickness(8, 4, 0, 4),
            Child = new ScrollViewer
            {
                Name = "AnnotationPropertyBarScroll",
                Content = stack,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                CanContentScroll = false,
                Focusable = false,
            },
            SnapsToDevicePixels = true,
        };
        border.SetResourceReference(Border.BackgroundProperty, "Surface.Base");
        AutomationProperties.SetAutomationId(border, "AnnotationPropertyBarHost");
        return border;
    }

    /// <summary>
    /// Shows, while the step tool is active, the badge the next click adds: "Next number [3]".
    /// A value, not an explanation; the tool's tooltip says what the tool is for.
    /// </summary>
    private FrameworkElement BuildStepNumberSection()
    {
        var panel = PropertyGroup("AnnotationStepProperties");
        panel.Children.Add(PropertyLabel(UiText.Get("EditorUx_StepNumberNext")));
        // A badge of an earlier version has an outline under its number, of which only the outer
        // half shows; the preview layers two paths the same way. The number's clear stroke gives
        // both paths the same measured size, so centring keeps them aligned.
        _stepPreviewOutline = new Path
        {
            Stroke = StepPreviewOutlineBrush,
            StrokeLineJoin = PenLineJoin.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _stepPreviewNumber = new Path
        {
            Fill = Brushes.White,
            Stroke = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _stepPreview = new Border
        {
            Width = 32,
            Height = 32,
            BorderThickness = new Thickness(1),
            Child = new Grid { Children = { _stepPreviewOutline, _stepPreviewNumber } },
            SnapsToDevicePixels = true,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        _stepPreview.SetResourceReference(Border.BorderBrushProperty, "Border.Strong");
        panel.Children.Add(_stepPreview);
        return AppendStepNumberProperties(panel);
    }

    /// <summary>Paints the next badge in the colour and number the step tool will use.</summary>
    private void UpdateStepPreview()
    {
        if (_stepPreview is null) return;
        RefreshStepProperties();
        int number = _controller.NextStepNumber;
        string text = number.ToString(CultureInfo.CurrentCulture);
        ColorRgba color = _controller.StrokeColor;
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        string name = UiText.Format("EditorUx_StepNumberNextName", number);
        string family = _controller.DefaultFontFamily;
        int look = _controller.NextStepLook;
        // The inspector refreshes on every selection and history event while the step tool is
        // active; the badge is rebuilt only when something it draws or announces changes.
        var shown = (text, CultureInfo.CurrentCulture.Name, color, pixelsPerDip, name, family, look);
        if (_stepPreviewShown == shown) return;
        _stepPreviewShown = shown;
        _stepPreview.Background = new SolidColorBrush(Color.FromRgb(color.R, color.G, color.B));
        // The badge the next click adds, laid out as the canvas lays it out: its shape, font, weight
        // and outline, fitted to the preview's size by the measure the step tool uses.
        var badge = new TextAnnotation
        {
            Look = look, IsStepNumber = true, Text = text, Rect = new RectD(0, 0, _stepPreview.Width, _stepPreview.Height),
            FontFamily = family, Background = color, Foreground = ColorRgba.White, Bold = true, HasOutline = true,
        };
        badge.FontSize = MeasureStepNumberFont(badge);
        Geometry digits = TextAnnotationLayout.Format(badge, pixelsPerDip).BuildGeometry(new Point(0, 0));
        // Start the glyph outline at the path origin so the badge centres the ink, not the line box.
        Rect ink = digits.Bounds;
        if (!ink.IsEmpty) digits.Transform = new TranslateTransform(-ink.X, -ink.Y);
        _stepPreviewNumber.Data = digits;
        _stepPreviewOutline.Data = digits;
        _stepPreviewNumber.Fill = MarkInk.GlyphInk(badge).ToBrush();
        _stepPreview.CornerRadius = new CornerRadius(badge.HasCurrentLook ? _stepPreview.Width / 2 : 0);
        // The canvas's outline width for this badge (AnnotationRenderer.DrawText).
        double outline = badge.HasCurrentLook ? 0
            : badge.OutlineStyle == TextOutlineStyle.Consistent ? badge.FontSize / 18 : Math.Max(1, badge.FontSize / 12);
        _stepPreviewOutline.StrokeThickness = outline;
        _stepPreviewNumber.StrokeThickness = outline;
        AutomationName(_stepPreview, name);
    }

    /// <summary>What the step preview last drew and announced.</summary>
    private (string Text, string Culture, ColorRgba Color, double PixelsPerDip, string Name, string Family, int Look)? _stepPreviewShown;

    /// <summary>The number the step preview shows, for tests.</summary>
    internal string StepPreviewName => AutomationProperties.GetName(_stepPreview);

    /// <summary>Keeps the step preview and the numbered cursor on the next number and colour.</summary>
    private void RefreshStepFeedback()
    {
        UpdateStepPreview();
        RefreshPointerFeedback();
    }

    /// <summary>
    /// The crop frame's size in pixels. The ratio, Apply and Cancel are in the crop command
    /// bar, so the panel only holds the two values.
    /// </summary>
    private FrameworkElement BuildCropSection()
    {
        var panel = PropertyGroup("AnnotationCropProperties");
        var dimensions = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (box, key) in new[] { (_cropWidth, "Crop.Width"), (_cropHeight, "Crop.Height") })
        {
            var field = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 8, 0) };
            field.Children.Add(PropertyLabel(UiText.Get(key)));
            var border = NumberStepperField.CreateValueField(box, UiText.Get("Editor_UnitPx"));
            var error = KoreanWordWrap.Show(new TextBlock { FontSize = TypeScale.Caption, MaxWidth = 100,
                TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed }, UiText.Get("Crop.InvalidSizeLabel"));
            error.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");
            _cropInputErrors.Add(box, (border, error));
            field.Children.Add(border); field.Children.Add(error); dimensions.Children.Add(field);
            AutomationName(box, UiText.Get(key));
            InputMethod.SetIsInputMethodEnabled(box, false); // pixel counts only
            box.TextChanged += (_, _) =>
            {
                if (!_syncingInspector && _crop is not null) _dirtyCropInputs.Add(box);
            };
            box.LostKeyboardFocus += (_, _) => ChangeCropSize(box);
        }
        panel.Children.Add(dimensions);
        return panel;
    }

    private bool ChangeCropSize(TextBox box)
    {
        if (_crop is null || !_dirtyCropInputs.Contains(box)) return true;
        if (!int.TryParse(box.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) || value < 2)
        {
            SetCropInputError(box, true);
            SetStatus(UiText.Get("Crop.InvalidSize"));
            return false;
        }
        _dirtyCropInputs.Remove(box);
        SetCropInputError(box, false);
        if (ReferenceEquals(box, _cropWidth)) _crop.SetWidth(value); else _crop.SetHeight(value);
        RefreshCrop();
        // A corrected size clears the error report; there is no other result to show yet.
        if (_cropInputErrors.Values.All(error => error.Message.Visibility == Visibility.Collapsed)
            && string.Equals(StatusText, UiText.Get("Crop.InvalidSize"), StringComparison.Ordinal))
            SetStatus(string.Empty);
        return true;
    }

    private bool CommitCropInputs() => ChangeCropSize(_cropWidth) & ChangeCropSize(_cropHeight);

    private void SetCropInputError(TextBox box, bool invalid)
    {
        var (border, message) = _cropInputErrors[box];
        NumberStepperField.SetValueFieldError(border, invalid);
        message.Visibility = invalid ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetHelpText(box, invalid ? UiText.Get("Crop.InvalidSize") : string.Empty);
    }

    /// <summary>
    /// Turns the IME off for <paramref name="root"/> and every non-text control under it.
    /// </summary>
    /// <remarks>
    /// The canvas, tool buttons, sliders and lists never take text, so a Hangul-mode IME must
    /// not hold a hidden composition there: a typed T would become an invisible ㅅ that later
    /// lands in a text box. WPF reads the setting from the focused element only (it does not
    /// inherit), so each control gets it. Text inputs keep their own setting.
    /// </remarks>
    private static void DisableImeOutsideTextInputs(DependencyObject root)
    {
        InputMethod.SetIsInputMethodEnabled(root, false);
        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is DependencyObject element and not TextBoxBase)
            {
                DisableImeOutsideTextInputs(element);
            }
        }
    }

    private bool ApplyCustomColor(string text)
    {
        if (!ColorRgba.TryParse(text, out ColorRgba color))
        {
            SetStatus(UiText.Get("Tools.InvalidColor"));
            return false;
        }

        _controller.ApplyStrokeColor(color);
        RememberPreferences();
        RefreshStepFeedback();
        UpdateColorSwatches();
        // Short and lower-case forms read back in the one form the editor shows.
        if (_customColorInput is not null) _customColorInput.Text = ColorCode(color);
        SetStatus(UiText.Format("Text_67CAE5B118A3", ColorCode(color)));
        return true;
    }

    /// <summary>The color input, for tests.</summary>
    internal TextBox CustomColorInputForTest => _customColorInput;

    /// <summary>
    /// The color as people write it: <c>#RRGGBB</c> when opaque, and <c>#AARRGGBB</c> only when it
    /// is see-through. The input accepts either form.
    /// </summary>
    internal static string ColorCode(ColorRgba color) => color.A == byte.MaxValue
        ? string.Create(CultureInfo.InvariantCulture, $"#{color.R:X2}{color.G:X2}{color.B:X2}")
        : color.ToHex();

    /// <summary>
    /// After a mouse pick from <paramref name="combo"/>'s list, returns the keyboard to the
    /// canvas so letter shortcuts work again. A keyboard user keeps focus on the list.
    /// </summary>
    private void ReturnFocusAfterMousePick(ComboBox combo) =>
        combo.DropDownClosed += (_, _) =>
        {
            if (InputManager.Current.MostRecentInputDevice is not MouseDevice) return;
            // Deferred: the combo box restores its own focus while the drop-down closes.
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (combo.IsKeyboardFocusWithin) Focus();
            });
        };

    private FrameworkElement BuildShapeStyleSection()
    {
        var panel = PropertyGroup("AnnotationShapeProperties");
        panel.Children.Add(PropertyLabel(UiText.Get("EditorProperty_StrokeStyleLabel")));
        _strokeStyleComboBox = new ComboBox { MinHeight = 32, Width = 108, FontSize = TypeScale.Caption, VerticalAlignment = VerticalAlignment.Center };
        foreach ((AnnotationStrokeStyle style, string label) in new[]
        {
            (AnnotationStrokeStyle.Solid, UiText.Get("Text_99851CC7E6A4")),
            (AnnotationStrokeStyle.Dashed, UiText.Get("Text_2428B662D585")),
            (AnnotationStrokeStyle.Dotted, UiText.Get("Text_68CAE75183FF")),
            (AnnotationStrokeStyle.ThickDashed, UiText.Get("Text_071DBD0C6E2C")),
        })
        {
            _strokeStyleComboBox.Items.Add(new ComboBoxItem { Content = label, Tag = style });
        }

        _strokeStyleComboBox.SelectedIndex = 0;
        AutomationName(_strokeStyleComboBox, UiText.Get("Text_3084C5AA0845"));
        _strokeStyleComboBox.SelectionChanged += (_, _) =>
        {
            if (!_syncingInspector && _strokeStyleComboBox.SelectedItem is ComboBoxItem { Tag: AnnotationStrokeStyle style })
            {
                _controller.ApplyStrokeStyle(style);
                RememberPreferences();
                UpdateInspector();
            }
        };
        ReturnFocusAfterMousePick(_strokeStyleComboBox);
        panel.Children.Add(_strokeStyleComboBox);
        var fillPanel = PropertyGroup("AnnotationFillProperties");
        _fillSection = fillPanel;
        _fillOpacityLabel = PropertyLabel(UiText.Get("EditorProperty_FillTransparency"));
        fillPanel.Children.Add(_fillOpacityLabel);
        // The slider shows opacity (100 = solid fill); the model keeps transparency (100 = hollow).
        _fillOpacitySlider = new Slider
        {
            Minimum = 0,
            Maximum = 100,
            Value = FillOpacityOf(100),
            SmallChange = 1,
            LargeChange = 10,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            ToolTip = UiText.Get("Text_27FD5EFB7773"),
            Width = InspectorSliderWidth,
            MinHeight = 32,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationName(_fillOpacitySlider, UiText.Get("Text_35E5667BB610"));
        AutomationProperties.SetHelpText(_fillOpacitySlider, (string)_fillOpacitySlider.ToolTip);
        _fillOpacitySlider.ValueChanged += (_, args) =>
        {
            if (!_syncingInspector)
            {
                _controller.ApplyFillTransparency(FillTransparencyOf(args.NewValue));
                RememberPreferences();
            }
        };
        fillPanel.Children.Add(ValueEntry(_fillOpacitySlider, "%", UiText.Get("Text_35E5667BB610")).Element);
        fillPanel.Children.Add(_fillOpacitySlider);
        return panel;
    }

    /// <summary>The fill opacity the property bar shows for a stored fill transparency (the mapping is its own inverse).</summary>
    internal static double FillOpacityOf(double fillTransparency) => 100 - fillTransparency;

    /// <summary>The fill transparency the model stores for a fill opacity chosen on the property bar.</summary>
    internal static double FillTransparencyOf(double fillOpacity) => 100 - fillOpacity;

    private Slider CreateFontSizeModel() => new()
    {
        Minimum = SettingsRanges.FontSize.Min,
        Maximum = SettingsRanges.FontSize.Max,
        Value = _controller.DefaultFontSize,
        SmallChange = 1,
        LargeChange = 4,
        TickFrequency = 1,
        Margin = new Thickness(8, 0, 0, 0),
        ToolTip = UiText.Get("Text_5F3A9C8D1E20"),
        Width = 64,
        MinHeight = 32,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private FrameworkElement BuildFontSizeSection()
    {
        var panel = PropertyGroup("AnnotationFontSizeProperties");
        panel.Children.Add(PropertyLabel(UiText.Get("Text_5F3A9C8D1E20")));

        AutomationName(_fontSizeSlider, UiText.Get("Text_5F3A9C8D1E20"));
        SliderValueEntry entry = ValueEntry(_fontSizeSlider, UiText.Get("Editor_UnitPx"), UiText.Get("Text_5F3A9C8D1E20"));
        AutomationProperties.SetAutomationId(entry.Box, "AnnotationFontSizeValue");
        var stepper = new NumberStepperField(_fontSizeSlider, entry,
            UiText.Get("EditorProperty_FontSizeDecrease"), UiText.Get("EditorProperty_FontSizeIncrease"));
        AutomationProperties.SetAutomationId(stepper.Element, "AnnotationFontSizeField");
        AutomationProperties.SetAutomationId(stepper.DecreaseButton, "AnnotationFontSizeDecrease");
        AutomationProperties.SetAutomationId(stepper.IncreaseButton, "AnnotationFontSizeIncrease");
        panel.Children.Add(stepper.Element);
        _fontSizeSlider.ValueChanged += (_, args) =>
        {
            if (_syncingInspector)
            {
                return;
            }

            _controller.ApplyFontSize(args.NewValue);
            RememberPreferences();
            if (_activeTextBox is not null && _editingText is not null)
            {
                _activeTextBox.FontSize = Math.Max(1, _editingText.FontSize * _surface.DipPerPixel);
                LayoutLiveTextBox(_activeTextBox);
            }

            if (_controller.Selected is TextAnnotation)
            {
                SetStatus(UiText.Format("Text_5F3A9C8D1E21", args.NewValue));
            }
        };
        return panel;
    }

    private FrameworkElement BuildTextStyleSection()
    {
        var panel = PropertyGroup("AnnotationTextStyleProperties");
        ToggleButton Toggle(string key, string automationId, FrameworkElement glyph, Action<bool> apply)
        {
            var toggle = new ToggleButton
            {
                Content = glyph, Width = 32, Height = 32, MinHeight = 32, MinWidth = 32,
                Padding = new Thickness(0), ToolTip = UiText.Get(key),
                VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0),
                Focusable = true, IsTabStop = true,
            };
            toggle.SetResourceReference(StyleProperty, "ToggleButton.Tool");
            AutomationName(toggle, UiText.Get(key));
            AutomationProperties.SetAutomationId(toggle, automationId);
            toggle.Click += (_, _) =>
            {
                if (_syncingInspector) return;
                bool enabled = toggle.IsChecked == true;
                CommitActiveText();
                apply(enabled);
                RememberPreferences();
                UpdateInspector();
            };
            panel.Children.Add(toggle);
            return toggle;
        }
        _textBold = Toggle("EditorText_Bold", "AnnotationTextBold", BuildTextStyleGlyph(TextStyleGlyphKind.Bold), enabled =>
        {
            if (_controller.SelectedItems.OfType<TextAnnotation>().Any(text => !text.IsStepNumber)) _controller.ApplyTextBold(enabled);
            else _defaultTextBold = enabled;
        });
        _textBackground = Toggle("EditorText_Background", "AnnotationTextBackground", BuildTextStyleGlyph(TextStyleGlyphKind.Background), enabled =>
        {
            if (_controller.SelectedItems.OfType<TextAnnotation>().Any(text => !text.IsStepNumber)) _controller.ApplyTextBackground(enabled);
            else _defaultTextBackground = enabled;
        });
        _textOutline = Toggle("EditorText_Outline", "AnnotationTextOutline", BuildTextStyleGlyph(TextStyleGlyphKind.Outline), ApplyTextOutline);
        _textOutline.Margin = new Thickness(0);
        return panel;
    }

    private FrameworkElement BuildBlurSection()
    {
        var panel = PropertyGroup("AnnotationBlurProperties");
        AddObscureStyleChoice(panel, EditorTool.Blur);
        panel.Children.Add(PropertyLabel(UiText.Get("EditorBlur_Strength")));

        _blurSlider = new Slider
        {
            Minimum = BlurAnnotation.MinimumRadius,
            Maximum = BlurAnnotation.MaximumRadius,
            Value = _controller.BlurRadius,
            SmallChange = 1,
            LargeChange = 4,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            Margin = new Thickness(8, 0, 0, 0),
            ToolTip = UiText.Get("EditorBlur_StrengthHint"),
            Width = InspectorSliderWidth,
            MinHeight = 32,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationName(_blurSlider, UiText.Get("EditorBlur_Strength"));
        panel.Children.Add(ValueEntry(_blurSlider, UiText.Get("Editor_UnitPx"), UiText.Get("EditorBlur_Strength")).Element);
        AutomationProperties.SetHelpText(_blurSlider, UiText.Get("EditorBlur_StrengthHint"));
        _blurSlider.ValueChanged += (_, args) =>
        {
            if (_syncingInspector)
            {
                return;
            }

            _controller.ApplyBlurRadius(args.NewValue);
            RememberPreferences();
            if (_controller.SelectedItems.Any(item => item is BlurAnnotation))
            {
                SetStatus(UiText.Format("EditorBlur_StrengthChanged", _controller.BlurRadius));
            }
        };
        panel.Children.Add(_blurSlider);
        return panel;
    }

    private UIElement BuildStatusBar()
    {
        var grid = new Grid { Name = "AnnotationStatusBar" };
        var sourceColumn = new ColumnDefinition { Width = new GridLength(0), MaxWidth = 332 };
        grid.ColumnDefinitions.Add(sourceColumn);
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var source = new Border { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 12, 0) };
        grid.Children.Add(source);
        void ShowSource(MyCapture.Core.Capture.CaptureProvenance provenance)
        {
            source.Child = provenance.HasSource
                ? MyCapture.App.Sources.SourceChip.CreateButton(provenance, message => SetStatus(message))
                : null;
            source.Visibility = provenance.HasSource ? Visibility.Visible : Visibility.Collapsed;
            sourceColumn.Width = provenance.HasSource ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        }
        ShowSource(_provenance);
        if (_prewarm) _setPrewarmCaptureSource = ShowSource;
        if (_pendingProvenance is { } pending) _ = ShowConfirmedSourceAsync(pending);

        async Task ShowConfirmedSourceAsync(Task<MyCapture.Core.Capture.CaptureProvenance> pending)
        {
            try
            {
                var provenance = await pending.ConfigureAwait(false);
                if (Dispatcher.HasShutdownStarted) return;
                await Dispatcher.InvokeAsync(() => ShowSource(provenance));
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Keep the already confirmed capture context if optional enrichment fails.
            }
        }

        _statusText = new TextBlock
        {
            Text = string.Empty,
            Foreground = Brush("Text.Secondary", Colors.LightGray),
            FontSize = TypeScale.Caption,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "Text.Secondary");
        AutomationProperties.SetLiveSetting(_statusText, AutomationLiveSetting.Polite);
        AutomationName(_statusText, UiText.Get("Text_4D6051F71010"));
        Grid.SetColumn(_statusText, 1);
        grid.Children.Add(_statusText);

        var dimensions = _dimensionsText = new TextBlock
        {
            Text = UiText.Format("Text_009548FC2109", _canvasWidth, _canvasHeight),
            Foreground = Brush("Text.Muted", Colors.Gray),
            FontFamily = FontFamilyResource("Font.Mono", "Consolas"),
            FontSize = TypeScale.Caption,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16, 0, 0, 0),
        };
        dimensions.SetResourceReference(TextBlock.ForegroundProperty, "Text.Muted");
        Grid.SetColumn(dimensions, 2);
        grid.Children.Add(dimensions);

        // These window-wide commands stay in the existing footer through both edit and crop
        // mode, leaving the 680-DIP editing toolbar and its shortcut labels intact.
        var commands = new StackPanel { Name = "AnnotationStatusCommands", Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
        _retryCopyButton = new Button
        {
            Content = UiText.Get("EditorFlow_RetryCopy"),
            Visibility = Visibility.Collapsed,
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 0, 6, 0),
        };
        AutomationName(_retryCopyButton, UiText.Get("EditorFlow_RetryCopy"));
        AutomationProperties.SetAutomationId(_retryCopyButton, "AnnotationRetryCopy");
        _retryCopyButton.Click += (_, _) => Commit(EditorCommitAction.CopyToClipboard);
        commands.Children.Add(_retryCopyButton);
        commands.Children.Add(MyCapture.App.Capture.CaptureCommandMenu.CreateSplitButton(compact: true));
        Grid.SetColumn(commands, 3);
        grid.Children.Add(commands);

        return ThemedBorder(new Border
        {
            Name = "AnnotationStatusBarHost",
            Padding = new Thickness(12, 6, 12, 7),
            Child = grid,
            SnapsToDevicePixels = true,
        }, "Surface.Base");
    }

    // ---- Tool rail / command helpers -----------------------------------------------

    private void AddToolButton(
        Panel parent,
        EditorTool tool,
        string label,
        string tooltip,
        string iconResourceKey,
        Func<Geometry> fallbackGeometry)
    {
        var button = new ToggleButton
        {
            Content = BuildIcon(iconResourceKey, fallbackGeometry, 20),
            ToolTip = label,
            Width = 40, Height = 38, MinHeight = 0, MinWidth = 0, Padding = new Thickness(2), Margin = new Thickness(0, 1, 0, 1),
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, "Rail.ToolButton");
        AutomationName(button, UiText.Format("Text_1BA9F7001237", label, ShortcutCatalog.Get(ShortcutScope.Annotation, tool.ToString()).Hint));
        AttachEditorShortcut(button, ShortcutScope.Annotation, tool.ToString(), corner: true);
        if (tool == EditorTool.Mosaic)
        {
            string keys = UiText.Format("EditorObscure_Shortcuts",
                ShortcutCatalog.Get(ShortcutScope.Annotation, nameof(EditorTool.Mosaic)).Hint,
                ShortcutCatalog.Get(ShortcutScope.Annotation, nameof(EditorTool.Blur)).Hint);
            button.ToolTip = $"{label} ({keys})";
            AutomationName(button, $"{label} ({keys})");
            string gestures = ShortcutCatalog.Hints(ShortcutScope.Annotation, nameof(EditorTool.Mosaic), nameof(EditorTool.Blur));
            AutomationProperties.SetAcceleratorKey(button, gestures);
            ((Grid)button.Content).Children.OfType<TextBlock>().Single().Text = gestures;
        }
        PreserveEditorMouseFocus(button);
        button.Click += (_, _) => SelectTool(tool == EditorTool.Mosaic ? _obscureStyle : tool);
        _toolButtons[tool] = button;
        parent.Children.Add(button);
    }

    private Button IconButton(
        string automationName,
        string tooltip,
        string iconResourceKey,
        Func<Geometry> fallback,
        Action onClick)
    {
        var button = new Button
        {
            Content = BuildIcon(iconResourceKey, fallback, CommandButtonPresentation.IconSize),
            ToolTip = tooltip,
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, "Button.GhostCompact");
        CommandButtonPresentation.Apply(button, compact: true);
        AutomationName(button, automationName);
        PreserveEditorMouseFocus(button);
        button.Click += (_, _) => onClick();
        return button;
    }

    private Button IconTextButton(string label, string tooltip, string iconResourceKey, Func<Geometry> fallback, Action onClick)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(BuildIcon(iconResourceKey, fallback, CommandButtonPresentation.IconSize));
        content.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = TypeScale.Caption,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(CommandButtonPresentation.IconLabelGap, 0, 0, 0),
        });

        var button = new Button
        {
            Content = content,
            ToolTip = tooltip,
            MinWidth = 48,
            Margin = new Thickness(2, 0, 2, 0),
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, "Button.GhostCompact");
        AutomationName(button, label);
        PreserveEditorMouseFocus(button);
        button.Click += (_, _) => onClick();
        return button;
    }

    private Button TextButton(string label, string tooltip, string styleKey, Action onClick)
    {
        var button = new Button
        {
            Content = label,
            ToolTip = tooltip,
            MinWidth = 48,
            Margin = new Thickness(2, 0, 2, 0),
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, styleKey);
        AutomationName(button, label);
        PreserveEditorMouseFocus(button);
        button.Click += (_, _) => onClick();
        return button;
    }

    private void PreserveEditorMouseFocus(ButtonBase button)
    {
        // Mouse commands leave shortcuts on the canvas. Tab and automation can
        // still focus the same button and activate it with Space or Enter.
        button.PreviewGotKeyboardFocus += (_, e) =>
        {
            if (ReferenceEquals(e.NewFocus, button) && Mouse.LeftButton == MouseButtonState.Pressed)
            {
                e.Handled = true;
                Focus();
            }
        };
    }

    private Border Separator() => new()
    {
        Width = 1,
        Height = 28,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(6, 4, 6, 4),
        Background = Brush("Border.Subtle", Colors.Gray),
    };

    private static TextBlock SectionLabel(string text)
    {
        var label = MyCapture.App.Themes.ControlLabelTypography.Apply(new TextBlock
        {
            Text = text, FontSize = TypeScale.Caption, Margin = new Thickness(0, 0, 0, 4),
        });
        label.SetResourceReference(TextBlock.ForegroundProperty, "Text.Secondary");
        return label;
    }

    /// <summary>
    /// The number box for an inspector slider. Enter and Esc hand the keyboard back to the
    /// canvas, as the custom colour box does, so the next letter is a tool shortcut again.
    /// </summary>
    private SliderValueEntry ValueEntry(Slider slider, string unit, string name)
    {
        var entry = new SliderValueEntry(slider, unit, name);
        entry.Finished += (_, _) => Focus();
        // A value past the range is applied at the nearest limit; the status says which.
        entry.Clamped += (_, value) => SetStatus(UiText.Format("SliderValue_Clamped",
            SliderValueEntry.Format(slider.Minimum), SliderValueEntry.Format(slider.Maximum), unit, SliderValueEntry.Format(value)));
        return entry;
    }

    /// <summary>A section label with the slider's value box at the right of the same row.</summary>
    private static FrameworkElement SliderHeader(string label, SliderValueEntry entry)
    {
        var row = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(entry.Element, Dock.Right);
        row.Children.Add(entry.Element);
        TextBlock text = SectionLabel(label);
        text.Margin = new Thickness(0, 0, 8, 0);
        text.VerticalAlignment = VerticalAlignment.Center;
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        row.Children.Add(text);
        return row;
    }

    /// <summary>
    /// Renders every shared glyph on its authored 20x20 grid. A fixed canvas prevents WPF's
    /// Viewbox from normalising each geometry by its own bounds (the root cause of narrow icons
    /// becoming oversized and apparently clipped). Stroke follows the nearest control foreground,
    /// so hover, selected, primary and disabled states stay coherent.
    /// </summary>
    private Viewbox BuildIcon(string resourceKey, Func<Geometry> fallback, double size)
    {
        Geometry geometry;
        try
        {
            geometry = Application.Current?.TryFindResource(resourceKey) as Geometry ?? SharedFallbackIcon(resourceKey, fallback);
        }
        catch (ResourceReferenceKeyNotFoundException)
        {
            geometry = SharedFallbackIcon(resourceKey, fallback);
        }

        var glyph = new Path
        {
            Data = geometry,
            StrokeThickness = 1.6,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = Brushes.Transparent,
            Stretch = Stretch.None,
            SnapsToDevicePixels = false,
        };
        glyph.SetBinding(
            Shape.StrokeProperty,
            new Binding(nameof(Control.Foreground))
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Control), 1),
                FallbackValue = Brush("Text.Secondary", Colors.LightGray),
            });

        var grid = new Canvas
        {
            Width = 20,
            Height = 20,
            ClipToBounds = false,
        };
        grid.Children.Add(glyph);

        return new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            Child = grid,
            SnapsToDevicePixels = false,
        };
    }

    // Built-in 20x20 outline fallbacks (round caps/joins) matching the design symbol family, used
    // only when no shared Icon.* resource is present so tools always render.
    private static Geometry FallbackSelect() => Geometry.Parse("M4,3 L4,15 L8,11 L11,17 L13,16 L10,10 L16,10 Z");

    private static Geometry FallbackRectangle() => Geometry.Parse("M3,4 H17 V16 H3 Z");

    private static Geometry FallbackArrow() => Geometry.Parse("M4,16 L16,4 M16,4 L16,10 M16,4 L10,4");

    private static Geometry FallbackPen() => Geometry.Parse("M3,17 C6,10 9,13 12,7 C13,5 15,4 16,5 C17,6 16,8 14,9");

    private static Geometry FallbackText() => Geometry.Parse("M4,4 H16 M10,4 V16 M7,16 H13");

    private static Geometry FallbackImage() => Geometry.Parse("M3,4 H17 V16 H3 Z M3,13 L8,9 L11,12 L14,9 L17,12 M12.5,7.5 A1,1 0 1 1 12.4,7.5");

    private static Geometry FallbackLock() => Geometry.Parse("M4,9 H16 V18 H4 Z M6,9 V6 A4,4 0 0 1 14,6 V9 M10,12 V15");
    private static Geometry FallbackMosaic() => Geometry.Parse("M3,4 H17 V16 H3 Z M3,9 H9 V4 M9,9 H15 M9,9 V16 M15,9 V14 A2,2 0 0 1 13,16");

    private static Geometry FallbackBlur() => Geometry.Parse("M10,2.75 C10,2.75 4.75,8.6 4.75,12 A5.25,5.25 0 0 0 15.25,12 C15.25,8.6 10,2.75 10,2.75 Z M7.6,12.4 A2.4,2.4 0 0 0 10,14.8");

    private static Geometry FallbackCrop() => Geometry.Parse("M5,2 V14 A1,1 0 0 0 6,15 H18 M2,5 H14 A1,1 0 0 1 15,6 V18");

    private static Geometry FallbackUndo() => Geometry.Parse("M8,6 L4,10 L8,14 M4,10 H13 A4,4 0 0 1 13,18");

    private static Geometry FallbackRedo() => Geometry.Parse("M12.75,5.25 L16.5,9 L12.75,12.75 M16.25,9 H8.75 A5,5 0 0 0 5.25,17");

    // Same as the shared Icon.RotateLeft/RotateRight: a picture under a half-turn arrow.
    private static Geometry FallbackRotateLeft() => Geometry.Parse("M8.5,8 H15 A1,1 0 0 1 16,9 V16 A1,1 0 0 1 15,17 H8.5 A1,1 0 0 1 7.5,16 V9 A1,1 0 0 1 8.5,8 Z M11.5,3.5 A7.5,7.5 0 0 0 4,11 M1.75,8.75 L4,11 L6.25,8.75");

    private static Geometry FallbackRotateRight() => Geometry.Parse("M11.5,8 H5 A1,1 0 0 0 4,9 V16 A1,1 0 0 0 5,17 H11.5 A1,1 0 0 0 12.5,16 V9 A1,1 0 0 0 11.5,8 Z M8.5,3.5 A7.5,7.5 0 0 1 16,11 M13.75,8.75 L16,11 L18.25,8.75");

    private static Geometry FallbackCopy() => Geometry.Parse("M7,3.5 H15.25 A1.25,1.25 0 0 1 16.5,4.75 V13 H7 Z M5,6.5 H4.75 A1.25,1.25 0 0 0 3.5,7.75 V15.25 A1.25,1.25 0 0 0 4.75,16.5 H12.25 A1.25,1.25 0 0 0 13.5,15.25 V15");

    private static Geometry FallbackCheck() => Geometry.Parse("M3.75,10.25 L8.15,14.65 L16.25,5.35");

    private static Geometry FallbackSave() => Geometry.Parse("M4,3.5 H13.25 L16.5,6.75 V16.5 H3.5 V4 Z M6.5,3.5 V8 H13.5 V3.75 M6.5,16.5 V11 H13.5 V16.5");

    private static Geometry FallbackSaveAs() => Geometry.Parse("M3.5,3.75 H11.75 L14.75,6.75 V10 M6.25,3.75 V7.75 H11.75 V4 M6,16.25 H3.5 V4.25 M8.5,15.75 L9.15,12.95 L14.7,7.4 A1.35,1.35 0 0 1 16.6,9.3 L11.05,14.85 Z");

    private static Geometry FallbackChevronDown() => Geometry.Parse("M5.25,7.5 L10,12.25 L14.75,7.5");

    // ---- Selection & tool state ----------------------------------------------------

    internal PracticeEditorTarget? PracticeTarget { get; set; }
    internal PracticeEditorTarget? CompletedPracticeCopy { get; private set; }
    internal void NotifyPractice(PracticeEventKind kind)
    {
        if (PracticeTarget is { } target) PracticeSignals.Publish(new(kind, target.SessionId, RecordId: target.RecordId, EditorId: target.EditorId));
    }

    private void SelectTool(EditorTool tool)
    {
        CancelColorPicking();
        using var update = BatchInspectorUpdate();
        _heldTool = _startingHeldTool;
        _spaceHeld = false;
        EndPan(cancel: true);
        if (tool is EditorTool.Mosaic or EditorTool.Blur) _obscureStyle = tool;
        _autoTrimCts?.Cancel();
        CancelFrozenPointerGesture();
        if (_edgeCropStart is not null) { _edgeCropStart = null; ReleasePointer(); }
        if (_activeTextBox is not null)
        {
            CommitActiveText();
        }

        bool cancelledCrop = _crop is not null && tool != EditorTool.Crop;
        if (cancelledCrop) { _crop = null; ReleasePointer(); }
        _controller.Tool = tool;
        if (tool == EditorTool.Arrow) NotifyPractice(PracticeEventKind.ArrowSelected);
        if (tool == EditorTool.Crop && _crop is null)
        {
            EnsureSection(ref _cropSection, BuildCropSection);
            _controller.SetSelected(null);
            _crop = new CropSelection(_canvasWidth, _canvasHeight);
            _cropRatio.SelectedIndex = 0;
        }
        RefreshCrop();
        // A new capture has nothing to erase, so the eraser is not the tool the next editor opens with.
        if (tool is not (EditorTool.Select or EditorTool.Crop or EditorTool.Eraser)) _preferredTool = tool;
        RememberPreferences();
        SyncToolButtons();
        RefreshPointerFeedback();
        UpdateInspector();
        // Switching tools is not a result to report (the rail shows the active tool); leaving
        // crop without applying it is.
        if (cancelledCrop && _heldTool is null) SetStatus(UiText.Get("Crop.Cancelled"));
    }

    private void RememberPreferences(StampSettings? stamp = null)
    {
        if (!_preferencesReady || AnnotationEditorPreferences.Write is null) return;
        AnnotationDefaults previous = AnnotationEditorPreferences.Read?.Invoke() ?? new AnnotationDefaults();
        AnnotationEditorPreferences.Write(new AnnotationDefaults
        {
            LastTool = _preferredTool.ToString(), StrokeColor = _controller.StrokeColor,
            SizesRevision = previous.SizesRevision,
            StrokeThickness = ToStore(ref _strokeSize, _controller.StrokeThickness),
            HighlighterThickness = ToStore(ref _highlighterSize, _controller.HighlighterThickness),
            HighlighterColor = _controller.HighlighterColor,
            StrokeStyle = _controller.StrokeStyle, ArrowHeads = _controller.ArrowHeads,
            FillTransparency = _controller.FillTransparency, FontSize = ToStore(ref _fontSize, _controller.DefaultFontSize),
            FontFamily = _controller.DefaultFontFamily, TextColor = previous.TextColor,
            TextBold = _defaultTextBold, TextBackground = _defaultTextBackground, TextOutline = _defaultTextOutline,
            RecentFontFamilies = [.. _recentFontFamilies],
            MosaicBlockSize = _mosaicBlockSize, HighlighterAlpha = previous.HighlighterAlpha,
            RecentColors = [.. previous.RecentColors], BlurRadius = _controller.BlurRadius,
            Stamp = stamp ?? previous.Stamp.Clone(),
        });
    }

    /// <summary>
    /// The size to remember for one that is <paramref name="pixels"/> on this picture. An unchanged one
    /// keeps the size it was read from: a limit of the editor may have held it back here.
    /// </summary>
    private double ToStore(ref (double Pixels, double Stored) size, double pixels)
    {
        if (pixels != size.Pixels || !double.IsFinite(size.Stored)) size = (pixels, AnnotationSizes.ToStore(pixels, _markScale));
        return size.Stored;
    }

    private void SyncToolButtons()
    {
        foreach ((EditorTool tool, ToggleButton button) in _toolButtons)
        {
            button.IsChecked = _controller.Tool == tool || tool == EditorTool.Mosaic && _controller.Tool == EditorTool.Blur;
        }
    }

    private void DeleteSelected()
    {
        using var update = BatchInspectorUpdate();
        bool had = _controller.Selected is not null;
        _controller.DeleteSelected();
        if (had)
        {
            SetStatus(UiText.Get("Text_5D27F0D47A0B"));
        }
    }

    private bool SelectAdjacentObject(bool reverse)
    {
        var items = _controller.Document.Items;
        int i = _controller.Selected is { } selected ? items.IndexOf(selected) : reverse ? items.Count : -1;
        for (i += reverse ? -1 : 1; i >= 0 && i < items.Count; i += reverse ? -1 : 1)
        {
            if (items[i] is PendingMosaicAnnotation) continue;
            if (_controller.Tool != EditorTool.Select) SelectTool(EditorTool.Select);
            _controller.SetSelected(items[i]);
            SetStatus(UiText.Format("Editor.ObjectPosition", ItemName(items[i]), i + 1, items.Count));
            return true;
        }
        return false; // WPF moves focus to the next control outside the canvas.
    }

    private void OnSelectionChanged()
    {
        UpdateInspector();
        RefreshHistoryButtons();
        RefreshPointerFeedback();

        if (_controller.SelectedItems.Count > 1)
        {
            SetStatus(UiText.Format("EditorSelection_Count", _controller.SelectedItems.Count));
        }
        else if (_controller.Selected is TextAnnotation { IsStepNumber: true } badge && _controller.Tool == EditorTool.StepNumber)
        {
            // The step tool selects the badge it just added: report the result only. The next
            // number is already on the panel.
            SetStatus(UiText.Format("EditorFlow_StepNumberAdded", badge.Text));
        }
        else if (_controller.Selected is { } selected)
        {
            SetStatus(UiText.Format("EditorFlow_Selected", ItemName(selected)));
        }
    }

    private static string ItemName(AnnotationItem item) =>
        item is TextAnnotation { IsStepNumber: true } badge ? UiText.Format("EditorUx_StepNumberSelected", badge.Text) : item.DisplayName;

    private void OnHistoryChanged()
    {
        _documentRevision++;
        ForgetDiscardedMosaics();
        _autoTrimCts?.Cancel();
        _imageStore.PruneToReachable(_controller.Document, _controller.Undo);
        _insertedPng.KeepOnly(name => _controller.Document.Items.OfType<ImageAnnotation>()
            .Any(item => item.AssetFileName == name));
        BitmapSource previousBase = _surface.Frame.Bitmap;
        SyncBaseBitmapWithDocument();
        RefreshDimensionsText();
        if (_heldTool?.Crop is not null && !ReferenceEquals(previousBase, _surface.Frame.Bitmap))
            RestoreHeldTool();
        if (_crop is not null && !ReferenceEquals(previousBase, _surface.Frame.Bitmap))
        {
            // Only a changed canvas invalidates the range; annotation undo/redo keeps it.
            _crop = new CropSelection(_canvasWidth, _canvasHeight);
            ApplyCropRatio();
            RefreshCrop(notifyDraft: false);
        }
        RefreshHistoryButtons();
        UpdateInspector();
        RefreshPointerFeedback();
        _lastNotifiedCropRegion = DraftCrop?.Region;
        DraftChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Re-derives the base bitmap after any undo-stack change so the visible pixels match
    /// the document canvas in its current orientation: the capture rotated by the live
    /// turn count, with any crop cut back out of it at the crop origin. Re-cutting from
    /// the rotated base keeps crop undo/redo correct after a rotation, which the unrotated
    /// selection alone cannot supply (its coordinate space no longer matches). The turn
    /// count lives on the controller because canvas width/height cannot distinguish 0
    /// from 180 degrees.
    /// </summary>
    private void SyncBaseBitmapWithDocument()
    {
        int turns = _controller.RotationTurns;
        int width = Math.Max(1, _controller.Document.CanvasWidth);
        int height = Math.Max(1, _controller.Document.CanvasHeight);
        if (turns == _rotationTurns && width == _canvasWidth && height == _canvasHeight)
        {
            return;
        }

        _rotationTurns = turns;
        if (_cropBaseForHistory is { } cropped)
        {
            // ApplyCrop's own command: its pixels are the base the crop ends with.
            _cropBaseForHistory = null;
            SwapBaseBitmap(cropped, new RectD(0, 0, cropped.PixelWidth, cropped.PixelHeight));
            return;
        }

        BitmapSource rotated = _selectedBitmap;
        for (int pass = 0; pass < turns; pass++)
        {
            rotated = RotateQuarterClockwise(rotated);
        }

        if (width == rotated.PixelWidth && height == rotated.PixelHeight)
        {
            SwapBaseBitmap(rotated, new RectD(0, 0, rotated.PixelWidth, rotated.PixelHeight));
            return;
        }

        ApplyCropFromOriginal(width, height, rotated);
    }

    /// <summary>Apply saved crop and rotation to the original before a library editor's first frame.</summary>
    internal void RestoreSavedGeometry()
    {
        AnnotationDocument document = _controller.Document;
        int turns = document.SourceQuarterTurns;
        PointD origin = document.SourceCropOrigin;
        if (turns is < 0 or > 3 || !double.IsFinite(origin.X) || !double.IsFinite(origin.Y)
            || origin.X < 0 || origin.Y < 0 || document.CanvasWidth <= 0 || document.CanvasHeight <= 0
            || origin.X + document.CanvasWidth > (turns % 2 == 0 ? _selectedBitmap.PixelWidth : _selectedBitmap.PixelHeight)
            || origin.Y + document.CanvasHeight > (turns % 2 == 0 ? _selectedBitmap.PixelHeight : _selectedBitmap.PixelWidth))
            return;
        _controller.RestoreDraftGeometry(turns, origin);
        SyncBaseBitmapWithDocument();
        RefreshDimensionsText();
    }

    private static BitmapSource CopyCrop(BitmapSource source, Int32Rect region)
    {
        // Copy straight into a detached destination. No frame-sized managed array,
        // lazy WIC crop or shared source lock survives a crop, undo or redo.
        var copy = new WriteableBitmap(region.Width, region.Height, source.DpiX, source.DpiY, PixelFormats.Bgra32, null);
        copy.Lock();
        try
        {
            BitmapSource pixels = source.Format == PixelFormats.Bgra32 || source.Format == PixelFormats.Pbgra32
                ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            pixels.CopyPixels(region, copy.BackBuffer, checked(copy.BackBufferStride * region.Height), copy.BackBufferStride);
            copy.AddDirtyRect(new Int32Rect(0, 0, region.Width, region.Height));
        }
        finally { copy.Unlock(); }
        copy.Freeze();
        return copy;
    }

    private void ApplyCropFromOriginal(int width, int height, BitmapSource baseBitmap)
    {
        PointD origin = _controller.CropOrigin;
        int x = Math.Clamp((int)Math.Round(origin.X), 0, baseBitmap.PixelWidth - 1);
        int y = Math.Clamp((int)Math.Round(origin.Y), 0, baseBitmap.PixelHeight - 1);
        width = Math.Min(width, baseBitmap.PixelWidth - x);
        height = Math.Min(height, baseBitmap.PixelHeight - y);
        if (width < 1 || height < 1)
        {
            return;
        }

        BitmapSource cropped = CopyCrop(baseBitmap, new Int32Rect(x, y, width, height));
        SwapBaseBitmap(cropped, new RectD(0, 0, width, height));
    }

    /// <summary>
    /// The base pixels inside <paramref name="x"/>, <paramref name="y"/>,
    /// <paramref name="width"/>, <paramref name="height"/> as Bgra32 rows of
    /// <c>width * 4</c> bytes, for the mosaic averages.
    /// </summary>
    /// <remarks>
    /// Bgra32 and Pbgra32 keep their raw channel bytes. Bgr32 keeps its colour bytes and
    /// becomes opaque: its fourth byte is undefined, not alpha. Any other format is converted.
    /// A capture reopened from the library is a 24-bit PNG (Bgr24), and reading its
    /// three-byte pixels four bytes at a time skewed and striped every crop of it.
    /// Only the region is read or converted, never the whole image.
    /// </remarks>
    private static byte[] ReadBgraPixels(BitmapSource bitmap, int x, int y, int width, int height)
    {
        int stride = width * 4;
        byte[] pixels = new byte[stride * height];
        var region = new Int32Rect(x, y, width, height);
        PixelFormat format = bitmap.Format;
        if (format == PixelFormats.Bgra32 || format == PixelFormats.Pbgra32 || format == PixelFormats.Bgr32)
        {
            bitmap.CopyPixels(region, pixels, stride, 0);
            if (format == PixelFormats.Bgr32)
            {
                for (int alpha = 3; alpha < pixels.Length; alpha += 4) pixels[alpha] = 255;
            }
        }
        else
        {
            new FormatConvertedBitmap(new CroppedBitmap(bitmap, region), PixelFormats.Bgra32, null, 0)
                .CopyPixels(pixels, stride, 0);
        }
        return pixels;
    }

    private void RefreshHistoryButtons()
    {
        if (_undoButton is null)
        {
            return;
        }

        _undoButton.IsEnabled = HasMosaicWork || _controller.CanUndo;
        _redoButton.IsEnabled = _controller.CanRedo;
        SetToolTipText(_undoButton, _controller.Undo.NextUndoDescription is { } undo
            ? UiText.Format("EditorSelection_UndoHint", undo) : UiText.Get("Text_C61A081610C9"));
        SetToolTipText(_redoButton, _controller.Undo.NextRedoDescription is { } redo
            ? UiText.Format("EditorSelection_RedoHint", redo) : UiText.Get("Text_F457141C336A"));
    }

    /// <summary>
    /// Sets a text tooltip only when the text differs. <see cref="FrameworkElement.ToolTip"/>
    /// compares objects by reference, so a freshly formatted equal string re-raised its change
    /// on every history and selection event.
    /// </summary>
    private static void SetToolTipText(FrameworkElement element, string text)
    {
        if (element.ToolTip is string current && string.Equals(current, text, StringComparison.Ordinal)) return;
        element.ToolTip = text;
    }

    /// <summary>
    /// Reflects the current tool and selection into the inspector: the object or tool name and
    /// the values that apply to it (colour, thickness, the next step number, the crop size),
    /// and Delete only when there is a selection.
    /// </summary>
    private void UpdateInspector()
    {
        if (_inspectorUpdateDepth > 0) { _inspectorUpdatePending = true; return; }
        if (_inspectorTitle is null)
        {
            return;
        }

        InspectorSynchronizationCount++;

        AnnotationItem? selected = _controller.Selected;
        bool hasSelection = selected is not null;
        TextAnnotation? selectedText = _controller.SelectedItems.OfType<TextAnnotation>().LastOrDefault(text => !text.IsStepNumber);

        _deleteButton.IsEnabled = hasSelection;

        bool stepTool = _controller.Tool == EditorTool.StepNumber
            || (_controller.SelectedItems.Count == 1 && selected is TextAnnotation { IsStepNumber: true });
        _inspectorTitle.Text = _controller.SelectedItems.Count > 1
            ? UiText.Format("EditorSelection_Count", _controller.SelectedItems.Count)
            : selected is not null ? ItemName(selected) : ToolName(_controller.Tool);

        bool colorApplies = hasSelection ? _controller.SelectedItems.Any(item => ColorApplies(item, _controller.Tool)) : ColorApplies(null, _controller.Tool);
        bool thicknessApplies = hasSelection ? _controller.SelectedItems.Any(item => ThicknessApplies(item, _controller.Tool)) : ThicknessApplies(null, _controller.Tool);
        bool shapeApplies = _controller.SelectedItems.Any(item => item is ShapeAnnotation) || (selected is null && _controller.Tool is EditorTool.Rectangle or EditorTool.Ellipse);
        bool fontSizeApplies = selectedText is not null || (selected is null && _controller.Tool == EditorTool.Text);
        var selectedBlur = _controller.SelectedItems.OfType<BlurAnnotation>().LastOrDefault();
        bool blurApplies = selectedBlur is not null || (selected is null && _controller.Tool == EditorTool.Blur);

        bool cropping = _crop is not null;
        bool arrowApplies = _controller.SelectedItems.Any(item => item is PolylineAnnotation)
            || (selected is null && _controller.Tool == EditorTool.Arrow);
        if (arrowApplies && !cropping) EnsureSection(ref _arrowHeadSection, BuildArrowHeadSection);
        _arrowHeadSection.Visibility = arrowApplies && !cropping ? Visibility.Visible : Visibility.Collapsed;
        if (arrowApplies && !cropping) RefreshArrowHeads();
        var groups = (cropping, hasSelection, colorApplies, thicknessApplies, shapeApplies, fontSizeApplies,
            text: fontSizeApplies,
            blurApplies, mosaic: _controller.Tool == EditorTool.Mosaic, stepTool);
        bool textStyleApplies = groups.text;
        if (cropping) EnsureSection(ref _cropSection, BuildCropSection);
        else
        {
            if (colorApplies) EnsureSection(ref _colorSection, BuildColorSection);
            if (thicknessApplies) EnsureSection(ref _thicknessSection, BuildThicknessSection);
            if (shapeApplies) EnsureShapeSection();
            if (fontSizeApplies) EnsureSection(ref _fontSizeSection, BuildFontSizeSection);
            if (textStyleApplies)
            {
                EnsureSection(ref _fontFamilySection, BuildFontFamilySection);
                EnsureSection(ref _textStyleSection, BuildTextStyleSection);
            }
            if (blurApplies) EnsureSection(ref _blurSection, BuildBlurSection);
            if (_controller.Tool == EditorTool.Mosaic) EnsureSection(ref _mosaicSection, BuildMosaicSection);
            if (stepTool) EnsureSection(ref _stepSection, BuildStepNumberSection);
        }
        if (_inspectorGroupState != groups)
        {
            _inspectorGroupState = groups;
            _cropSection.Visibility = cropping ? Visibility.Visible : Visibility.Collapsed;
            _deleteButton.Visibility = hasSelection && !cropping ? Visibility.Visible : Visibility.Collapsed;
            _colorSection.Visibility = colorApplies && !cropping ? Visibility.Visible : Visibility.Collapsed;
            _thicknessSection.Visibility = thicknessApplies && !cropping ? Visibility.Visible : Visibility.Collapsed;
            _shapeStyleSection.Visibility = shapeApplies && !cropping ? Visibility.Visible : Visibility.Collapsed;
            _fillSection.Visibility = _shapeStyleSection.Visibility;
            _fontSizeSection.Visibility = fontSizeApplies && !cropping ? Visibility.Visible : Visibility.Collapsed;
            _fontFamilySection.Visibility = textStyleApplies && !cropping ? Visibility.Visible : Visibility.Collapsed;
            _textStyleSection.Visibility = textStyleApplies && !cropping
                ? Visibility.Visible : Visibility.Collapsed;
            _blurSection.Visibility = blurApplies && !cropping ? Visibility.Visible : Visibility.Collapsed;
            _mosaicSection.Visibility = _controller.Tool == EditorTool.Mosaic && !cropping ? Visibility.Visible : Visibility.Collapsed;
            _stepSection.Visibility = stepTool && !cropping ? Visibility.Visible : Visibility.Collapsed;
            // Reconsider Auto scrollbar visibility at the full width. Otherwise a
            // previous mixed selection's scrollbar can keep a single row wrapped.
            (_inspectorPanel.Child as ScrollViewer)?.InvalidateMeasure();
        }
        AutomationName(_inspectorPanel, _inspectorTitle.Text);
        UpdateColorSwatches();
        if (_colorSection.Visibility != Visibility.Visible) CloseCustomColorFlyout(returnFocus: false);
        if (stepTool) UpdateStepPreview();

        _syncingInspector = true;
        try
        {
            if (textStyleApplies)
            {
                TextAnnotation? text = selectedText;
                _textBold.IsChecked = text?.Bold ?? _defaultTextBold;
                _textBackground.IsChecked = text is null ? _defaultTextBackground : text.Background.A > 0;
                _textOutline.IsChecked = text?.HasOutline ?? _defaultTextOutline;
                SelectFontFamily(text?.FontFamily ?? _controller.DefaultFontFamily);
            }
            if (thicknessApplies)
            {
                AnnotationStrokeStyle style = (selected as ShapeAnnotation)?.StrokeStyle ?? _controller.StrokeStyle;
                double minimum = (selected is ShapeAnnotation || (selected is null && _controller.Tool is EditorTool.Rectangle or EditorTool.Ellipse))
                    && style == AnnotationStrokeStyle.ThickDashed ? 6 : 1;
                if (_controller.SelectedItems.Count > 1 && _controller.SelectedItems.Any(item =>
                    item is PolylineAnnotation or PenAnnotation || item is ShapeAnnotation { StrokeStyle: not AnnotationStrokeStyle.ThickDashed }))
                    minimum = 1;
                if (selected is null && _controller.Tool == EditorTool.Highlighter) minimum = 12;
                // One assignment of the final minimum: setting 6 and then 1 re-coerced the value
                // through 6 and back, raising two value changes that ended where they began.
                _thicknessSlider.Minimum = minimum;
                SyncThicknessFromSelection(selected);
            }

            if (shapeApplies)
            {
                ShapeAnnotation? shape = selected as ShapeAnnotation;
                AnnotationStrokeStyle[] styles = _controller.SelectedItems.OfType<ShapeAnnotation>()
                    .Select(item => item.StrokeStyle).Distinct().Take(2).ToArray();
                _strokeStyleComboBox.SelectedIndex = styles.Length > 1 ? -1
                    : (int)(styles.Length == 1 ? styles[0] : _controller.StrokeStyle);
                _fillOpacitySlider.Value = FillOpacityOf(shape?.FillTransparency ?? _controller.FillTransparency);
            }

            if (fontSizeApplies)
            {
                double fontSize = selectedText?.FontSize ?? _controller.DefaultFontSize;
                double clamped = Math.Clamp(fontSize, _fontSizeSlider.Minimum, _fontSizeSlider.Maximum);
                if (Math.Abs(_fontSizeSlider.Value - clamped) > 0.001)
                {
                    _fontSizeSlider.Value = clamped;
                }
            }

            if (blurApplies)
            {
                _blurSlider.Value = selectedBlur?.Radius ?? _controller.BlurRadius;
            }
        }
        finally
        {
            _syncingInspector = false;
        }
    }

    private void SyncThicknessFromSelection(AnnotationItem? selected)
    {
        double thickness = selected switch
        {
            ShapeAnnotation shape => shape.StrokeThickness,
            PolylineAnnotation line => line.StrokeThickness,
            PenAnnotation pen => pen.StrokeThickness,
            _ when _controller.Tool == EditorTool.Highlighter => _controller.HighlighterThickness,
            _ => _controller.StrokeThickness,
        };

        double clamped = Math.Clamp(thickness, _thicknessSlider.Minimum, _thicknessSlider.Maximum);
        if (Math.Abs(_thicknessSlider.Value - clamped) > 0.001)
        {
            _thicknessSlider.Value = clamped;
        }
    }

    private static bool ColorApplies(AnnotationItem? selected, EditorTool tool)
    {
        if (selected is not null)
        {
            return selected is ShapeAnnotation or PolylineAnnotation or PenAnnotation or TextAnnotation;
        }

        return tool is EditorTool.Rectangle or EditorTool.Ellipse or EditorTool.Arrow or EditorTool.Pen or EditorTool.Highlighter or EditorTool.StepNumber or EditorTool.Text;
    }

    private static bool ThicknessApplies(AnnotationItem? selected, EditorTool tool)
    {
        if (selected is not null)
        {
            return selected is ShapeAnnotation or PolylineAnnotation or PenAnnotation;
        }

        return tool is EditorTool.Rectangle or EditorTool.Ellipse or EditorTool.Arrow or EditorTool.Pen or EditorTool.Highlighter;
    }

    private static string ToolName(EditorTool tool) => tool switch
    {
        EditorTool.Crop => UiText.Get("Tools_Crop"),
        EditorTool.Ellipse => UiText.Get("Tools.Ellipse"),
        EditorTool.Highlighter => UiText.Get("Tools.Highlighter"),
        EditorTool.Eraser => UiText.Get("Tools.Eraser"),
        EditorTool.StepNumber => UiText.Get("Tools.StepNumber"),
        EditorTool.Select => UiText.Get("Text_33406FC582BE"),
        EditorTool.Rectangle => UiText.Get("Text_4A48782E904C"),
        EditorTool.Arrow => UiText.Get("Text_D5A82B3B1F83"),
        EditorTool.Pen => UiText.Get("Text_CEFF481585C2"),
        EditorTool.Text => UiText.Get("Text_DAB3F35F5BD0"),
        EditorTool.Image => UiText.Get("Text_A5E52C2DDFC0"),
        EditorTool.Blur or EditorTool.Mosaic => UiText.Get("EditorObscure_Name"),
        _ => UiText.Get("Text_36C416EAD2CE"),
    };

    private void SetStatus(string message)
    {
        if (_activeTextBox is not null)
            message = UiText.Get(_controller.IsCreatingText ? "EditorText_Entering" : "EditorText_Editing");
        if (_statusText is null)
        {
            return;
        }

        if (string.Equals(_statusText.Text, message, StringComparison.Ordinal))
        {
            // Re-raise the automation event even when the text is identical, so repeated
            // gestures (e.g. adding two rectangles) are still announced.
            RaiseStatusAutomationEvent();
            return;
        }

        _statusText.Text = message;
        RaiseStatusAutomationEvent();
    }

    /// <summary>Runs local OCR and adds every high-confidence privacy cover as one undo step.</summary>
    internal async Task ApplyPrivacyRedactionsAsync()
    {
        if (RedactionBusy || _commitInProgress || _completed || _mosaicClosed)
        {
            return;
        }

        if (_privacyRedactionService is null || !_privacyRedactionService.IsAvailable)
        {
            SetStatus(UiText.Get("Text_EE36971D5C4B"));
            return;
        }

        CommitActiveText();
        var operation = _redactionCts = new CancellationTokenSource();
        CancellationToken token = operation.Token;
        RefreshRedactAvailability();
        SetStatus(UiText.Get("Text_3B5DD12EE3D1"));

        try
        {
            // A paste may still be decoding when Ctrl+Shift+R follows Ctrl+V.
            // Wait for the whole queue, including a later text paste behind the PNG.
            while (_pendingImageInserts > 0 || HasUnsettledMosaicWork)
            {
                await Task.WhenAll(ImageInsertsSettledAsync(), MosaicOperationsSettledAsync()).WaitAsync(token);
                if (token.IsCancellationRequested || _completed || _mosaicClosed) return;
            }
            if (!MosaicsReadyForExport)
            {
                SetStatus(UiText.Get("Text_06F58809C083"));
                return;
            }
            _redactionInProgress = true;
            BitmapSource source = DisplayedBitmap;
            long revision = _documentRevision;
            CropSelection? crop = _crop;
            RectD? cropRegion = crop?.Region;
            bool Changed() => revision != _documentRevision || !ReferenceEquals(source, DisplayedBitmap)
                || !ReferenceEquals(crop, _crop) || cropRegion != _crop?.Region
                || _activeTextBox is not null || PointerBusy || _pendingImageInserts > 0 || !MosaicsReadyForExport;
            // Composite editable layers at document resolution, without viewport zoom,
            // handles, or the export title painted above even the redaction covers.
            BitmapSource pixels = source;
            if (_controller.Document.Items.Count > 0)
            {
                AnnotationDocument snapshot = CaptureCommitService.CreatePersistenceSnapshot(_controller.Document);
                snapshot.NormalizeZIndices();
                pixels = await RenderSnapshotAsync(snapshot, title: null);
                if (token.IsCancellationRequested) return;
            }
            if (Changed())
            {
                SetStatus(UiText.Get("EditorFlow_RedactChanged"));
                return;
            }
            SetStatus(UiText.Get("Text_3B5DD12EE3D1"));
            PrivacyRedactionResult result = await _privacyRedactionService.FindAsync(pixels, token);
            if (token.IsCancellationRequested) return;
            // Undo can restore dimensions while changing the content or origin.
            if (Changed())
            {
                SetStatus(UiText.Get("EditorFlow_RedactChanged"));
                return;
            }

            switch (result.Status)
            {
                case PrivacyRedactionStatus.Success:
                    int count = _controller.AddPrivacyRedactions(result.Regions);
                    // The controller switches to the select tool; the rail follows like every other switch.
                    SyncToolButtons();
                    SetStatus(UiText.Format("Text_E68817537C75", count));
                    break;
                case PrivacyRedactionStatus.NoMatches:
                    SetStatus(UiText.Get("Text_5DBC2621FC1E"));
                    break;
                case PrivacyRedactionStatus.Unavailable:
                    SetStatus(UiText.Get("Text_EE36971D5C4B"));
                    break;
                case PrivacyRedactionStatus.Failed:
                    SetStatus(UiText.Get("Text_6D63E8966A24"));
                    break;
                case PrivacyRedactionStatus.Cancelled:
                    SetStatus(UiText.Get("Text_6AE98E57E121"));
                    break;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!token.IsCancellationRequested) SetStatus(UiText.Get("Text_6D63E8966A24"));
        }
        finally
        {
            if (ReferenceEquals(_redactionCts, operation))
            {
                _redactionCts.Dispose();
                _redactionCts = null;
            }

            _redactionInProgress = false;
            ResumeDeferredDraft();
            RefreshRedactAvailability();
        }
    }

    /// <summary>
    /// Enables the privacy command only when the search service is available and none is running,
    /// and lets its tooltip say which of the two it is while the button is disabled.
    /// </summary>
    private void RefreshRedactAvailability()
    {
        bool available = _privacyRedactionService?.IsAvailable == true;
        _redactButton.IsEnabled = available && !RedactionBusy;
        _redactButton.ToolTip = UiText.Get(!available ? "Text_39E626945336"
            : RedactionBusy ? "EditorFlow_RedactBusy" : "Text_A31A72A338DD");
        // The tooltip names the key after the command; setting a new text must keep that.
        ShortcutPresentation.Describe(_redactButton, ShortcutScope.Annotation, "Privacy");
        AutomationProperties.SetHelpText(_redactButton,
            UiText.Get(available ? "Text_EB9AB8D7D13C" : "Text_39E626945336"));
    }

    /// <summary>
    /// Recognises the text in the image as edited so far (marks, covers, crop and rotation
    /// included) and opens it in the shared text recognition window.
    /// </summary>
    internal async Task RecognizeCurrentTextAsync()
    {
        if (_textRecognitionInProgress || _commitInProgress || _completed) return;
        if (!TextRecognitionRoute.CanShow || TextRecognitionRoute.Show is not { } show)
        {
            SetStatus(UiText.Get("TextCapture_Unavailable"));
            RefreshCopyTextAvailability();
            return;
        }

        CommitActiveText();
        _textRecognitionInProgress = true;
        _copyTextButton.IsEnabled = false;
        try
        {
            BitmapSource image = await RenderCurrentImageAsync();
            if (_completed) return;
            show(image, string.IsNullOrWhiteSpace(_sourceWindowTitle) ? UiText.Get("EditorFlow_CopyText") : _sourceWindowTitle);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            SetStatus(UiText.Get("TextCapture_Failed"));
        }
        finally
        {
            _textRecognitionInProgress = false;
            RefreshCopyTextAvailability();
        }
    }

    private void RefreshCopyTextAvailability()
    {
        bool available = TextRecognitionRoute.CanShow;
        _copyTextButton.IsEnabled = available && !_textRecognitionInProgress;
        _copyTextButton.ToolTip = UiText.Get(!available ? "TextCapture_Unavailable"
            : _textRecognitionInProgress ? "EditorFlow_CopyTextBusy" : "EditorFlow_CopyTextHint");
        AutomationProperties.SetHelpText(_copyTextButton,
            UiText.Get(available ? "EditorFlow_CopyTextHint" : "TextCapture_Unavailable"));
    }

    private void RaiseStatusAutomationEvent()
    {
        if (_statusText is null || !AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
        {
            return;
        }

        AutomationPeer? peer = UIElementAutomationPeer.FromElement(_statusText)
            ?? UIElementAutomationPeer.CreatePeerForElement(_statusText);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    // ---- Responsive layout ---------------------------------------------------------

    private void UpdateResponsiveLayout()
    {
        // Let the wrap panel use the actual window width. On very short windows its own
        // scroll viewer keeps every property reachable without consuming the whole canvas.
        if (_inspectorPanel is not null && ActualHeight > 0)
            _inspectorPanel.MaxHeight = Math.Max(48, ActualHeight * 0.36);
    }

    // ---- Commit / cancel -----------------------------------------------------------

    private async void Commit(EditorCommitAction action, bool reduceExport = false)
    {
        if (_completed || _commitInProgress || _mosaicClosed)
        {
            return;
        }

        if (RedactionBusy)
        {
            SetStatus(UiText.Get("Text_D0FD12A01E4A"));
            return;
        }

        if (HasMosaicWork)
        {
            await CommitAfterMosaicsAsync(action, reduceExport);
            return;
        }

        CancelTemporaryInput();
        CancelFrozenPointerGesture();
        if (_activeTextBox is not null)
        {
            CommitActiveText();
        }

        // Validate both inputs even when the crop still spans the full image.
        if (_crop is not null && !CommitCropInputs()) return;
        bool appliedCrop = _crop is { } pending && pending.Region != pending.Bounds;
        bool awaitedImages = false;
        if (_pendingImageInserts > 0)
        {
            // A picture picked just before this command is still being read. The synchronous
            // insert it replaced had always added it first, before any crop frame was applied,
            // so the commit waits for it here and saves it too. The editor is held as during
            // the save, so a second command is ignored.
            awaitedImages = true;
            _commitInProgress = true;
            IsHitTestVisible = false;
            _commitAwaitingImages = true;
            CancellationToken closed = (_imageInsertCts ??= new CancellationTokenSource()).Token;
            RectD? framed = _crop?.Region;
            try
            {
                await ImageInsertsSettledAsync();
            }
            finally
            {
                _commitAwaitingImages = false;
            }

            if (closed.IsCancellationRequested)
            {
                // The editor closed while waiting: there is nothing left to save into.
                _commitInProgress = false;
                IsHitTestVisible = true;
                return;
            }

            // Adding the picture is a history change, which starts an open crop frame over on
            // the whole canvas. The picture never changes the canvas size, so the frame the user
            // drew is put back before it is applied.
            if (framed is RectD region && _crop is { } frame && frame.Region != region)
            {
                frame.SetRegion(region);
                RefreshCrop();
            }
        }

        if (appliedCrop)
        {
            ApplyPendingCrop();
            if (_crop is not null)
            {
                // An invalid tiny crop stays editable.
                if (awaitedImages)
                {
                    _commitInProgress = false;
                    ResumeDeferredDraft();
                    IsHitTestVisible = true;
                }
                return;
            }
        }

        AnnotationDocument document = _controller.Document;
        document.NormalizeZIndices();
        RememberStampPlacement();

        // Flatten exactly what the editor showed: the surface's base already carries any
        // rotation and crop, and committing the untouched selection would place transformed
        // annotations at stale offsets (or write rotated annotations onto an unrotated
        // image). The reported region keeps the captured desktop rect while the document is
        // untouched, follows the crop origin once a crop shrinks the canvas, and falls back
        // to the canvas rect under rotation where the desktop mapping no longer applies.
        BitmapSource baseBitmap = _surface.Frame.Bitmap;
        RectD baseRegion = _rotationTurns == 0
            ? new RectD(
                _originalCropRegion.X + _controller.CropOrigin.X,
                _originalCropRegion.Y + _controller.CropOrigin.Y,
                Math.Max(1, document.CanvasWidth),
                Math.Max(1, document.CanvasHeight))
            : _surface.CropRegion;

        IEnumerable<string> usedAssets = document.Items
            .OfType<ImageAnnotation>()
            .Select(i => i.AssetFileName)
            .ToList();

        var result = new AnnotationEditingResult(
            _frame,
            baseRegion,
            baseBitmap,
            document,
            action,
            _imageStore.DecodedFor(usedAssets),
            _imageStore.SourcesFor(usedAssets),
            reduceExport,
            _sourceWindowTitle,
            _showSourceWindowTitle,
            _rotationTurns,
            _controller.CropOrigin)
        {
            UnchangedSavedCapture = action == EditorCommitAction.CopyToClipboard && !HasUnsavedChanges
                ? _lastSavedCapture : null,
        };

        // Keep the editor still while background PNG encoding or clipboard contention
        // resolves, so a second command cannot interleave with this one.
        _commitInProgress = true;
        IsHitTestVisible = false;
        bool copyOnly = action == EditorCommitAction.CopyToClipboard;
        string commitStatus = copyOnly ? UiText.Get("Text_78666F37A521") : UiText.Get("Text_88DAAEEDFE4C");
        SetStatus(appliedCrop ? UiText.Get("Crop.Applied") + " · " + commitStatus : commitStatus);
        bool succeeded;
        PracticeEditorTarget? practiceCopy = action == EditorCommitAction.Done && CommitRequested is not null ? PracticeTarget : null;
        try
        {
            // Copy needs a host that can reach the clipboard; a closing commit with no host
            // simply finishes, as before.
            succeeded = CommitRequested is null ? !copyOnly : await CommitRequested(result);
        }
        catch (Exception)
        {
            succeeded = false;
        }

        // Save As writes the export before persisting the library revision. If that
        // second write failed, retrying Done must not copy the old library image.
        bool exportOnly = action == EditorCommitAction.SaveAs && !succeeded
            && result.SavedImage is null && !result.ClipboardCopyFailed;
        if (result.SaveCompleted && !exportOnly)
        {
            if (result.SavedImage is not null) RepairedCaption = false;
            _controller.Undo.MarkSaved();
            _lastSavedCapture = result.SavedImage is { } saved ? new ClipboardCapture(saved.Id, saved.Revision) : null;
        }
        bool savedCopyFailed = result.SaveCompleted && result.ClipboardCopyFailed;
        if (savedCopyFailed) _savedCopyPending = true;
        else if (copyOnly && !succeeded && _savedCopyPending && !HasUnsavedChanges) savedCopyFailed = true;
        if (succeeded) _savedCopyPending = false;
        if (savedCopyFailed || copyOnly && !succeeded)
            _retryCopyButton.Visibility = Visibility.Visible;
        else if (succeeded)
            _retryCopyButton.Visibility = Visibility.Collapsed;

        if (succeeded && !copyOnly)
        {
            CompletedPracticeCopy = practiceCopy;
            _completed = true;
            EditingCompleted?.Invoke(this, result);
            return;
        }

        // Copy is a secondary action: the editor stays open either way and the status line
        // reports the outcome. A failed closing commit also stays open so the user can retry.
        _commitInProgress = false;
        ResumeDeferredDraft();
        IsHitTestVisible = true;
        SetStatus(result.CommitFailure ?? (savedCopyFailed
            ? UiText.Get("EditorFlow_SavedCopyFailed")
            : copyOnly
            ? UiText.Get(succeeded ? "EditorFlow_Copied" : "Text_3D1E714B56CA")
            : UiText.Get("Text_06F58809C083")));
    }

    /// <summary>
    /// Esc: finish typing (handled before this runs), else clear the selection, else go back
    /// to the select tool, then request close. Crop mode has its own Esc (cancel the frame).
    /// </summary>
    private void StepBack()
    {
        if (_completed || _commitInProgress)
        {
            return;
        }

        // The running search announces "취소하려면 Esc"; honour it before any other step back.
        if (_redactionCts is { IsCancellationRequested: false } search)
        {
            search.Cancel();
            SetStatus(UiText.Get("Text_6AE98E57E121"));
            return;
        }

        bool gesture = _mosaicDragging || _edgeCropStart is not null || _inspectorHeightBeforeGesture.HasValue;
        CancelFrozenPointerGesture();
        _edgeCropStart = null;
        _controller.CancelGesture();
        ReleasePointer();
        if (gesture) return;
        if (_controller.Selected is not null)
        {
            _controller.SetSelected(null);
            SetStatus(UiText.Get("EditorFlow_SelectionCleared"));
        }
        else if (_controller.Tool != EditorTool.Select)
        {
            SelectTool(EditorTool.Select);
        }
        else RequestClose();
    }

    /// <summary>The Cancel command: asks the host window to close (it confirms unsaved edits).</summary>
    private void RequestClose()
    {
        if (_completed || _commitInProgress)
        {
            return;
        }

        CancelFrozenPointerGesture();
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    // ---- Resource helpers ----------------------------------------------------------

    private static Border ThemedBorder(Border border, string background)
    {
        border.SetResourceReference(Border.BackgroundProperty, background);
        border.SetResourceReference(Border.BorderBrushProperty, "Border.Subtle");
        return border;
    }

    private static Brush Brush(string key, Color fallback) => ThemeBrushes.Follow(key, fallback);

    private static FontFamily FontFamilyResource(string key, string fallback) =>
        Application.Current?.TryFindResource(key) as FontFamily ?? new FontFamily(fallback);

    private static void AutomationName(DependencyObject element, string name) =>
        AutomationProperties.SetName(element, name);
}
