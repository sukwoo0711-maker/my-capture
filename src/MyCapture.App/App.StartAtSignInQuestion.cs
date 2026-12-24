using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MyCapture.App.Capture;
using MyCapture.Core.Settings;
using MyCapture.Platform.Shell;

namespace MyCapture.App;

/// <summary>Shell glue for <see cref="StartAtSignInQuestion"/>.</summary>
public partial class App
{
    private StartAtSignInQuestion? _startAtSignInQuestion;

    private void InitializeStartAtSignInQuestion()
    {
        if (_services is null) return;
        // A diagnostic or isolated run has its own data root; it never asks to change how Windows starts.
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MYCAPTURE_DATA_ROOT"))) return;
        ServiceProvider services = _services;
        bool mayAsk = false;
        try { mayAsk = StartAtSignInQuestion.CanBeAsked(_startupService); }
        catch (Exception ex) { _log?.LogWarning(ex, "Could not read the startup task"); }
        _startAtSignInQuestion = new StartAtSignInQuestion(
            mayAsk,
            () => _settings!,
            settings => services.GetRequiredService<SettingsStore>()
                .SaveInBackground(settings.DeepClone(), "Could not save the start-at-sign-in question state"),
            write => Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, write),
            services.GetRequiredService<ILogger<StartAtSignInQuestion>>());
    }

    /// <summary>Whether this capture's card asks the question instead of anything else.</summary>
    private bool OfferStartAtSignInOnCard(bool practice) =>
        !practice && _startupService is not null && !IsStoreRatingDeferredOnCard() && !IsStoreInvitationVisible()
        && _startAtSignInQuestion?.TryOffer() == true;

    private void AttachStartAtSignInQuestion(QuickAccessWindow card)
    {
        StartAtSignInQuestion question = _startAtSignInQuestion!;
        Hotkey pinKey = _settings!.Hotkeys.PasteToScreen;
        card.OfferStartAtSignInQuestion(
            pinKey.IsAssigned ? UiText.Format("StartupQuestion.Message", pinKey) : UiText.Get("StartupQuestion.MessageNoKey"),
            enable: () => EnableStartAtSignInFromCard(card),
            close: question.Answer,
            withdraw: question.Withdraw);
    }

    /// <summary>
    /// Windows owns the Store build's startup task, and Settings sends people there to turn it back on: the
    /// setting follows what they did when they return to the window.
    /// </summary>
    private void FollowWindowsStartup()
    {
        if (_settings is null || _startupService is not PackagedStartupRegistration store) return;
        try
        {
            bool enabled = store.IsEnabled();
            if (_settings.General.LaunchAtLogin == enabled) return;
            _settings.General.LaunchAtLogin = enabled;
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Could not read the startup task");
            return;
        }
        _settingsWindow?.RefreshLaunchAtLogin();
    }

    /// <summary>
    /// Turns sign-in start on through the same registration Settings uses. A startup app turned off in
    /// Windows or managed by an organization is not overridden; the notice says where to change it.
    /// </summary>
    private void EnableStartAtSignInFromCard(QuickAccessWindow card)
    {
        if (_settings is null || _startupService is null || _startAtSignInQuestion is null) return;
        StartAtSignInOutcome outcome;
        try { outcome = FirstRunPlan.ApplyStartAtSignIn(true, _startupService); }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Could not turn on start at sign-in from the capture card");
            outcome = new StartAtSignInOutcome(false, UiText.Format("Text_0FA1A9D03BE3", Themes.ThemedDialog.RecoveryMessage(ex)));
        }
        _settings.General.LaunchAtLogin = outcome.Enabled;
        _startAtSignInQuestion.Answer();
        _settingsWindow?.RefreshLaunchAtLogin();
        if (outcome.Notice is { } notice)
            _shellPresenter?.ShowNotification(UiText.Get("Onboard_StartAtSignInTitle"), notice,
                TrayBalloonKind.Warning, answersCommand: true);
        else card.ReportStartAtSignInEnabled();
    }
}
