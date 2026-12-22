using MyCapture.App.Themes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MyCapture.Core.Settings;
using MyCapture.Ocr;

namespace MyCapture.App.Ocr;

internal sealed partial class OcrResultWindow
{
    private OcrAccuracyOptions? _accuracy;
    private Func<OcrQuality, Task>? _changeQuality;
    private bool _updatingQuality;
    private bool _qualityOperation;
    private bool _recognitionOperation;
    private bool _accuracyReleased;
    private OcrModelState? _modelState;
    private Task<OcrModelState>? _modelReadiness;
    private long _accuracyRefreshVersion;
    private string _generatedText = string.Empty;
    private StackPanel _accuracyHeading = null!;
    private WrapPanel _accuracyCommands = null!;
    private Action? _cancelAccuracy;
    private bool _accuracyPresented;

    internal bool AccuracyControlsCreated => AccuracySelector is not null;

    internal bool SuppressPresentation { get; set; }
    internal Task AccuracyModelCheckTask { get; private set; } = Task.CompletedTask;
    internal ComboBox AccuracySelector { get; private set; } = null!;
    internal FrameworkElement AccuracySuggestion { get; private set; } = null!;
    internal TextBlock AccuracySuggestionText { get; private set; } = null!;
    internal Button AccuracyAction { get; private set; } = null!;
    internal Button AccuracyCancel { get; private set; } = null!;
    internal Button AccuracyDismiss { get; private set; } = null!;
    internal ProgressBar AccuracyProgress { get; private set; } = null!;
    internal OcrQuality? ResultQuality { get; private set; }
    internal TextBox ResultTextBox => _textBox;
    internal bool HasEditedText => _tableEdits.Count > 0 || _textEdits.Count > 0;
    private bool _confirming;
    private bool _discarding;
    private Action? _queuedPresentation;
    internal Func<bool> ConfirmReplaceEditedText { get; set; } = null!;

    private void InitializeAccuracyPresentation(StackPanel heading, WrapPanel commands)
    {
        _accuracyHeading = heading;
        _accuracyCommands = commands;
        ConfirmReplaceEditedText = () =>
        {
            if (_discarding)
            {
                var dialog = new ThemedDialog(UiText.Get("Ocr_DiscardChanges"), Title,
                    MessageBoxButton.OKCancel, MessageBoxResult.Cancel, okLabel: UiText.Get("Ocr_Discard"),
                    destructive: true, cancelLabel: UiText.Get("Ocr_KeepEditing"));
                return ThemedDialog.Present(this, dialog, MessageBoxImage.Question) == MessageBoxResult.OK;
            }
            // Keep the operating-system dialog under either contrast palette.
            MessageBoxResult result = TryFindResource("ControlLanguage.Enabled") is false
                ? MessageBox.Show(this, UiText.Get("Ocr_ReplaceEditedText"), Title,
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
                : ThemedDialog.Present(this, CreateReplacementConfirmation(), MessageBoxImage.Question);
            return result == MessageBoxResult.Yes;
        };
        ContentRendered += (_, _) => CompleteAccuracyPresentation();
    }

    internal ThemedDialog CreateReplacementConfirmation() =>
        new(UiText.Get("Ocr_ReplaceEditedText"), Title, MessageBoxButton.YesNo,
            MessageBoxResult.No, cancelResult: MessageBoxResult.No);

    // The presenter is created at app startup. Neither its hidden window nor the first
    // visible frame needs the accuracy UI, model verification or Windows cost query.
    // Offscreen tests call this same boundary after simulating the initial render.
    internal void CompleteAccuracyPresentation()
    {
        if (_accuracyReleased || _accuracyPresented) return;
        _accuracyPresented = true;
        if (!AccuracyControlsCreated) BuildAccuracyControls();
        RestoreQualitySelection();
        RefreshAccuracy();
    }

    private void BuildAccuracyControls()
    {
        var choice = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0) };
        var label = new TextBlock { Text = UiText.Get("Ocr_Accuracy"), VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0) };
        label.SetResourceReference(TextBlock.ForegroundProperty, "Text.Secondary");
        choice.Children.Add(label);
        AccuracySelector = new ComboBox { MinWidth = 100, MinHeight = 32, SelectedValuePath = "Tag" };
        AutomationProperties.SetName(AccuracySelector, UiText.Get("Ocr_Accuracy"));
        foreach ((OcrQuality quality, string key) in new[] {
            (OcrQuality.Fast, "Ocr_QualityFast"), (OcrQuality.Balanced, "Ocr_QualityBalanced"),
            (OcrQuality.Accurate, "Ocr_QualityAccurate") })
            AccuracySelector.Items.Add(new ComboBoxItem { Content = UiText.Get(key), Tag = quality });
        AccuracySelector.SelectionChanged += async (_, _) =>
        {
            if (_updatingQuality) return;
            if (_recognitionOperation || _qualityOperation)
            {
                RestoreQualitySelection();
                return;
            }
            if (AccuracySelector.SelectedValue is OcrQuality selected
                && selected != ResultQuality && _changeQuality is not null)
                await _changeQuality(selected);
        };
        choice.Children.Add(AccuracySelector);
        _accuracyCommands.Children.Insert(0, choice);

        var suggestion = new WrapPanel { Margin = new Thickness(0, 10, 0, 0),
            VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        AccuracySuggestion = suggestion;
        AccuracySuggestionText = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 560,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 12, 4), FontSize = TypeScale.Caption };
        AccuracySuggestionText.SetResourceReference(TextBlock.ForegroundProperty, "Text.Secondary");
        AutomationProperties.SetLiveSetting(AccuracySuggestionText, AutomationLiveSetting.Polite);
        suggestion.Children.Add(AccuracySuggestionText);
        AccuracyAction = MakeButton(UiText.Get("Ocr_AccurateAgain"), UiText.Get("Ocr_AccurateAgain"));
        AccuracyAction.SetResourceReference(StyleProperty, "Button.Secondary");
        AccuracyAction.Click += async (_, _) =>
        {
            if (!_recognitionOperation && !_qualityOperation && _changeQuality is not null)
                await _changeQuality(OcrQuality.Accurate);
        };
        suggestion.Children.Add(AccuracyAction);
        AccuracyProgress = new ProgressBar { Minimum = 0, Maximum = 1, Width = 120, Height = 4,
            Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(AccuracyProgress, UiText.Get("Ocr_ModelDownloading"));
        suggestion.Children.Add(AccuracyProgress);
        AccuracyCancel = MakeButton(UiText.Get("Ocr_CancelDownload"), UiText.Get("Ocr_CancelDownload"));
        AccuracyCancel.SetResourceReference(StyleProperty, "Button.Ghost");
        AccuracyCancel.Visibility = Visibility.Collapsed;
        AccuracyCancel.Click += (_, _) => _cancelAccuracy?.Invoke();
        suggestion.Children.Add(AccuracyCancel);
        AccuracyDismiss = MakeButton("×", UiText.Get("Ocr_DismissAccuracy"));
        AccuracyDismiss.SetResourceReference(StyleProperty, "Button.Icon");
        AccuracyDismiss.MinWidth = 32;
        AccuracyDismiss.ToolTip = UiText.Get("Ocr_DismissAccuracy");
        AccuracyDismiss.Click += (_, _) => DismissAccuracySuggestion();
        suggestion.Children.Add(AccuracyDismiss);
        _accuracyHeading.Children.Add(suggestion);
    }

    internal void ConfigureAccuracy(OcrAccuracyOptions options, Func<OcrQuality, Task> changeQuality, Action cancel)
    {
        _accuracy = options;
        _modelState = null;
        _modelReadiness = null;
        _changeQuality = changeQuality;
        _cancelAccuracy = cancel;
        RefreshAccuracy();
    }

    internal void PresentAfterConfirmation(Action present)
    {
        // A modal dialog pumps the dispatcher. Only the newest incoming capture
        // may replace this one, and only after the user agrees to discard edits.
        if (_confirming) _queuedPresentation = present;
        else if (ConfirmReplacement(discard: true)) present();
    }

    internal bool ConfirmReplacement(bool discard = false)
    {
        if (_confirming) return false;
        CommitTableEdit();
        if (!HasEditedText || (discard && (_tableEdits.Count == 0 || _delivered.Contains(OcrExtractionMode.Table))
            && _textEdits.Keys.All(_delivered.Contains))) return true;
        _confirming = true;
        _discarding = discard;
        long revision = EditRevision;
        bool accepted;
        Action? queued;
        try { accepted = ConfirmReplaceEditedText(); }
        finally
        {
            _confirming = _discarding = false;
            queued = _queuedPresentation;
            _queuedPresentation = null;
        }
        if (!accepted || revision != EditRevision || _allowClose) return false;
        if (queued is null) return true;
        queued();
        return false;
    }

    internal void SetResultQuality(OcrQuality? quality)
    {
        _accuracyReleased = false;
        ResultQuality = quality is { } value ? OcrQualityNames.Normalize(value) : null;
        RestoreQualitySelection();
        RefreshAccuracy();
    }

    internal void RestoreQualitySelection()
    {
        if (!AccuracyControlsCreated) return;
        _updatingQuality = true;
        AccuracySelector.SelectedValue = ResultQuality;
        if (ResultQuality is null) AccuracySelector.SelectedIndex = -1;
        _updatingQuality = false;
    }

    internal void RefreshAccuracy()
    {
        long version = ++_accuracyRefreshVersion;
        UpdateAccuracyControls();
        if (!_accuracyPresented || _accuracy is not { } accuracy || !accuracy.Model.IsSupported
            || _qualityOperation || _accuracyReleased)
        {
            AccuracyModelCheckTask = Task.CompletedTask;
            return;
        }
        // State can verify model hashes or wait on the store's verification lock.
        // Only the worker reads it; rendering uses the last completed answer.
        Task<OcrModelState> check = _modelReadiness is { IsCompleted: false } pending ? pending
            : _modelReadiness = Task.Run(() =>
            {
                try { return accuracy.Model.State; }
                catch (Exception) { return OcrModelState.Missing; }
            });
        AccuracyModelCheckTask = ApplyModelReadinessAsync(accuracy, check, version);
    }

    private async Task ApplyModelReadinessAsync(OcrAccuracyOptions accuracy, Task<OcrModelState> check, long version)
    {
        OcrModelState state = await check.ConfigureAwait(false);
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        try
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(_accuracy, accuracy) || !ReferenceEquals(_modelReadiness, check)) return;
                _modelState = state;
                if (version == _accuracyRefreshVersion) UpdateAccuracyControls();
            });
        }
        catch (TaskCanceledException) when (Dispatcher.HasShutdownStarted) { }
        catch (InvalidOperationException) when (Dispatcher.HasShutdownStarted) { }
    }

    private void UpdateAccuracyControls()
    {
        if (!AccuracyControlsCreated || !_accuracyPresented) return;
        if (_accuracyReleased)
        {
            AccuracySuggestion.Visibility = Visibility.Collapsed;
            AccuracySelector.IsEnabled = false;
            return;
        }
        if (_qualityOperation) return;
        AccuracySelector.IsEnabled = !_recognitionOperation && _changeQuality is not null;
        AccuracyAction.IsEnabled = !_recognitionOperation;
        AccuracyDismiss.IsEnabled = !_recognitionOperation;
        AccuracyProgress.Visibility = Visibility.Collapsed;
        AccuracyCancel.Visibility = Visibility.Collapsed;
        if (ResultQuality == OcrQuality.Accurate && _modelState == OcrModelState.BundledDetector)
        {
            AccuracySuggestion.Visibility = Visibility.Visible;
            AccuracyAction.Visibility = AccuracyDismiss.Visibility = Visibility.Collapsed;
            KoreanWordWrap.Show(AccuracySuggestionText, UiText.Get("Ocr_BundledDetector"));
            return;
        }
        AccuracyAction.Visibility = Visibility.Visible;
        AccuracyDismiss.Visibility = Visibility.Visible;
        bool show = _accuracy is not null && _accuracy.Model.IsSupported && _modelState.HasValue
            && ResultQuality != OcrQuality.Accurate
            && !_accuracy.ReadSettings().AccuracySuggestionDismissed;
        AccuracySuggestion.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;
        OcrAccuracyOptions accuracy = _accuracy!;
        bool ready = _modelState == OcrModelState.Complete;
        long bytes = _modelState == OcrModelState.BundledDetector
            ? OcrModelCatalog.Detection.ExpectedBytes!.Value : accuracy.Model.DownloadBytes;
        string key = ready ? "Ocr_AccurateAgain" : "Ocr_DownloadAccurateAgain";
        AccuracyAction.Content = UiText.Get(key);
        AutomationProperties.SetName(AccuracyAction, UiText.Get(key));
        KoreanWordWrap.Show(AccuracySuggestionText, UiText.Get("Ocr_AccuracySuggestion") + (ready ? string.Empty : " " +
            UiText.Format("Ocr_AccuracyDownloadSize", Math.Ceiling(bytes / 1_000_000d)) +
            (accuracy.Model.IsMetered ? " " + UiText.Get("Ocr_AccuracyMetered") : string.Empty)));
    }

    private void DismissAccuracySuggestion()
    {
        if (_accuracy is null || _qualityOperation || _recognitionOperation) return;
        OcrSettings settings = _accuracy.ReadSettings();
        bool previous = settings.AccuracySuggestionDismissed;
        try
        {
            settings.AccuracySuggestionDismissed = true;
            _accuracy.SaveSettings();
            RefreshAccuracy();
        }
        catch (Exception)
        {
            settings.AccuracySuggestionDismissed = previous;
            ShowAccuracyFailure(UiText.Get("Ocr_AccuracySaveFailed"));
        }
    }

    internal void BeginQualityOperation(bool downloading)
    {
        CompleteAccuracyPresentation();
        ++_accuracyRefreshVersion;
        _modelReadiness = null;
        _deferredSelection = _imageOverlay.Selection;
        _qualityOperation = true;
        UpdatePinButtons();
        AccuracySelector.IsEnabled = false;
        _rerunButton.IsEnabled = false;
        _tabs.IsEnabled = false;
        AccuracySuggestion.Visibility = Visibility.Visible;
        AccuracyAction.Visibility = Visibility.Collapsed;
        AccuracyDismiss.Visibility = Visibility.Collapsed;
        AccuracyCancel.Visibility = Visibility.Visible;
        AccuracyCancel.Content = UiText.Get(downloading ? "Ocr_CancelDownload" : "Ocr_CancelRecognition");
        AutomationProperties.SetName(AccuracyCancel, AccuracyCancel.Content.ToString());
        AccuracyProgress.Value = 0;
        AccuracyProgress.IsIndeterminate = !downloading;
        AccuracyProgress.Visibility = Visibility.Visible;
        KoreanWordWrap.Show(AccuracySuggestionText, UiText.Get(downloading ? "Ocr_ModelDownloading" : "Ocr_RecognizingAgain"));
        if (downloading && _accuracy?.Model.IsMetered == true)
            KoreanWordWrap.Show(AccuracySuggestionText, KoreanWordWrap.Strip(AccuracySuggestionText.Text) + (" " + UiText.Get("Ocr_AccuracyMetered")));
    }

    internal void ReportQualityProgress(double progress)
    {
        if (!_qualityOperation) return;
        AccuracyProgress.IsIndeterminate = false;
        AccuracyProgress.Value = Math.Clamp(progress, 0, 1);
        KoreanWordWrap.Show(AccuracySuggestionText, UiText.Format("Ocr_ModelDownloadProgress", Math.Round(AccuracyProgress.Value * 100)));
    }

    internal void EndQualityOperation()
    {
        _qualityOperation = false;
        UpdatePinButtons();
        _rerunButton.IsEnabled = true;
        _tabs.IsEnabled = true;
        RestoreQualitySelection();
        RefreshAccuracy();
    }

    internal void ShowAccuracyFailure(string text)
    {
        EndQualityOperation();
        ++_accuracyRefreshVersion;
        AccuracySuggestion.Visibility = Visibility.Visible;
        KoreanWordWrap.Show(AccuracySuggestionText, text);
    }

    private void SetRecognitionOperation(bool active)
    {
        if (active) _accuracyReleased = false;
        _recognitionOperation = active;
        if (_pinButton is not null) UpdatePinButtons();
        ++_accuracyRefreshVersion;
        if (active) UpdateAccuracyControls();
        else RefreshAccuracy();
    }

    private void ReleaseAccuracy()
    {
        ++_accuracyRefreshVersion;
        _modelReadiness = null;
        _recognitionOperation = false;
        _qualityOperation = false;
        _accuracyReleased = true;
        _accuracyPresented = false;
        if (!AccuracyControlsCreated) return;
        AccuracySuggestion.Visibility = Visibility.Collapsed;
        AccuracySelector.IsEnabled = false;
    }
}
