using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using MyCapture.Core.Recording;
using MyCapture.Platform.Recording;

namespace MyCapture.App.Recording;

/// <summary>
/// The bar's sound switch. Its words say what the clip will hold, "No audio" until system audio is
/// turned on, and one press changes it: before recording, or while a recording that started with
/// sound runs.
/// </summary>
internal sealed partial class RecordingControlWindow
{
    private static readonly TimeSpan AudioMessageTime = TimeSpan.FromSeconds(8);
    private readonly Button _audioButton = new();
    private readonly HashSet<string> _reportedAudioProblems = [];
    private bool _systemAudioRequested, _systemAudioUnavailable;
    private bool _audioSessionStarted, _audioStartedWithSound;
    private string? _audioMessage;
    private double _audioMessageWidth;
    private DateTimeOffset _audioMessageUntil;

    internal event Action<bool>? SystemAudioChanged;
    internal event Action<string>? AudioMessageShown;
    internal Button AudioButtonForTest => _audioButton;
    internal Func<DateTimeOffset> AudioUtcNow { get; set; } = static () => DateTimeOffset.UtcNow;

    private double AudioMessageStripWidth => _audioMessage is null ? 0
        : _audioMessageWidth + _audioButton.DesiredSize.Width + 240;

    // A file's streams are fixed by its first frame, so a recording that started silent stays silent.
    private bool CanChangeAudio => !_stopping && !_completionPending && !_finished && !_windowClosed
        && (!_audioSessionStarted || _audioStartedWithSound);

    private void ConfigureAudioButton()
    {
        _systemAudioRequested = _settings.RecordSystemAudio;
        _audioButton.Content = _audioStatusText;
        _audioButton.Style = TryStyle("Button.Ghost");
        _audioButton.Height = _audioButton.MinHeight = 36;
        _audioButton.MinWidth = 0;
        _audioButton.Padding = new Thickness(4, 0, 4, 0);
        _audioButton.Margin = new Thickness(0, 0, 4, 0);
        _audioButton.VerticalAlignment = VerticalAlignment.Center;
        // The disabled button is where a silent recording explains why sound cannot be added.
        ToolTipService.SetShowOnDisabled(_audioButton, true);
        _audioButton.Click += (_, _) => _ = SetSystemAudio(!_systemAudioRequested);
        UpdateAudioButton();
    }

    private void BeginAudioSession()
    {
        _audioSessionStarted = true;
        _audioStartedWithSound = _systemAudioRequested;
        _systemAudioUnavailable = false;
        _reportedAudioProblems.Clear();
        _audioMessage = null;
        UpdateAudioButton();
    }

    /// <summary>A change in Settings is for the next recording, never for a running one.</summary>
    internal void RefreshSystemAudio(bool enabled)
    {
        if (_audioSessionStarted || _systemAudioRequested == enabled) return;
        _systemAudioRequested = _settings.RecordSystemAudio = enabled;
        PrepareForAudioChoice();
        PresentAudioButton();
    }

    /// <summary>The file opened ahead of the start has a sound stream or none; it is opened again for the other choice.</summary>
    private void PrepareForAudioChoice()
    {
        if (_audioSessionStarted || !IsLoaded) return;
        ReleasePreparation();
        SchedulePreparation(PreparationQuiet);
    }

    /// <summary>The bar's switch. The choice is also kept for the next recording.</summary>
    internal bool SetSystemAudio(bool enabled)
    {
        if (!CanChangeAudio) return false;
        _systemAudioRequested = _settings.RecordSystemAudio = enabled;
        _systemAudioUnavailable = false;
        PrepareForAudioChoice();
        SystemAudioChanged?.Invoke(enabled);
        _ = _recorder?.SetSystemAudio(enabled);
        PresentAudioButton();
        RefreshAudioState();
        return true;
    }

    /// <summary>Runs on every timer tick; a recording that started silent has no state to follow.</summary>
    private void RefreshAudioState()
    {
        if (!_audioStartedWithSound || _stopping || _finished) return;
        if (_recorder?.AudioDiagnostics is { } diagnostics) PresentAudioState(diagnostics);
        if (_audioMessage is null || AudioUtcNow() < _audioMessageUntil) return;
        _audioMessage = null;
        ApplyPausePresentation();
    }

    /// <summary>The UI consumes the same immutable snapshot in production and fake-source tests.</summary>
    internal void PresentAudioState(RecordingAudioDiagnostics diagnostics)
    {
        RecordingAudioSourceStatus source = diagnostics.System.Status;
        // A failed device is opened again in the background; it stays unavailable until that works.
        bool unavailable = source.Enabled && (source.State == AudioSourceState.Unavailable
            || source.State == AudioSourceState.Starting && _systemAudioUnavailable);
        if (unavailable) ReportAudioFailure(diagnostics);
        // Muted, some devices record nothing and others everything, so silence has to agree.
        else if (source.State == AudioSourceState.Capturing && diagnostics.System.OutputMuted
            && diagnostics.TrailingSilentFrames >= RecordingAudioFormat.SampleRate) ReportAudioProblem("RecordingAudio_Muted");
        if (unavailable == _systemAudioUnavailable) return;
        _systemAudioUnavailable = unavailable;
        PresentAudioButton();
    }

    private void PresentAudioButton()
    {
        double width = _audioButton.DesiredSize.Width;
        UpdateAudioButton();
        if (_audioButton.DesiredSize.Width != width) ApplyPhysicalLayout(positionHwnd: IsLoaded);
    }

    private void UpdateAudioButton()
    {
        string state = UiText.Get(_systemAudioRequested ? "RecordingAudio_System" : "Recording_NoAudio");
        _audioStatusText.Text = _systemAudioRequested && _systemAudioUnavailable
            ? UiText.Format("RecordingAudio_Unavailable", state) : state;
        string help = UiText.Get(_audioSessionStarted && !_audioStartedWithSound ? "RecordingAudio_NextRecording"
            : _systemAudioRequested ? "RecordingAudio_TurnOff" : "RecordingAudio_TurnOn");
        AutomationProperties.SetName(_audioStatusText, _audioStatusText.Text);
        AutomationProperties.SetName(_audioButton, _audioStatusText.Text);
        AutomationProperties.SetHelpText(_audioButton, help);
        _audioButton.ToolTip = help;
        _audioButton.IsEnabled = CanChangeAudio;
        // The bar is sized from the button at once, but new words alone leave everything around
        // them reporting the previous size until the next layout pass.
        for (DependencyObject? part = _audioStatusText; part is UIElement element; part = VisualTreeHelper.GetParent(part))
        {
            element.InvalidateMeasure();
            if (element == _audioButton) break;
        }
        _audioButton.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
    }

    private void ReportAudioFailure(RecordingAudioDiagnostics diagnostics)
    {
        string failure = diagnostics.EncoderState == AudioEncoderState.Unavailable
            ? string.Empty : diagnostics.System.LastFailure ?? string.Empty;
        string key = failure.Contains("80070490", StringComparison.OrdinalIgnoreCase) ? "RecordingAudio_NoDevice"
            : failure.Contains("88890004", StringComparison.OrdinalIgnoreCase) ? "RecordingAudio_Disconnected"
            : failure.Contains("8889000A", StringComparison.OrdinalIgnoreCase) ? "RecordingAudio_InUse"
            : "RecordingAudio_Failed";
        ReportAudioProblem(key);
    }

    /// <summary>Once per reason: a device that keeps failing must not cover the recording state again.</summary>
    private void ReportAudioProblem(string key)
    {
        if (_reportedAudioProblems.Add(key)) ShowAudioMessage(UiText.Get(key));
    }

    /// <summary>Takes the status cell for a few seconds; the bar is wide enough for the words meanwhile.</summary>
    private void ShowAudioMessage(string message)
    {
        _audioMessage = message;
        _audioMessageUntil = AudioUtcNow() + AudioMessageTime;
        var measure = new TextBlock { Text = message, FontFamily = _statusText.FontFamily, FontSize = _statusText.FontSize };
        measure.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        _audioMessageWidth = measure.DesiredSize.Width;
        AnnounceStatus(message);
        AudioMessageShown?.Invoke(message);
    }

    internal void PreviewAudioSessionForTest(bool startedWithSound, RecordingAudioDiagnostics diagnostics)
    {
        _systemAudioRequested = diagnostics.System.Status.Enabled;
        BeginAudioSession();
        _audioStartedWithSound = startedWithSound;
        UpdateAudioButton();
        PreviewRecordingForTest(false, TimeSpan.FromSeconds(12));
        PresentAudioState(diagnostics);
    }
}
