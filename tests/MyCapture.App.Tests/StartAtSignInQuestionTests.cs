using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Capture;
using MyCapture.App.Diagnostics;
using MyCapture.App.Settings;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Core.Themes;
using MyCapture.Platform.Shell;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class StartAtSignInQuestionTests
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = new(2026, 12, 24, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class Registration(string? refusal = null) : IStartupRegistration
    {
        internal int Requests;
        private bool _enabled;
        public bool IsEnabled() => _enabled;
        public StartupApplyResult Apply(bool desiredEnabled)
        {
            Requests++;
            if (refusal is not null) return StartupApplyResult.Fail(desiredEnabled, refusal);
            _enabled = desiredEnabled;
            return StartupApplyResult.Ok(desiredEnabled);
        }
        public bool ReconcileOnStartup(bool settingEnabled) => throw new InvalidOperationException("The card never reconciles.");
    }

    private sealed class StartupTask(PackagedStartupState state) : IPackagedStartupTask
    {
        internal PackagedStartupState State = state;
        public PackagedStartupState GetState() => State;
        public PackagedStartupState RequestEnable() => State = PackagedStartupState.Enabled;
        public void Disable() => State = PackagedStartupState.Disabled;
    }

    private sealed class RunKeys : IRunKeyStore
    {
        public string? GetValue(string name) => null;
        public void SetValue(string name, string value) { }
        public void DeleteValue(string name) { }
    }

    private static AppSettings Due(Clock clock)
    {
        var settings = new AppSettings();
        settings.General.LaunchAtLogin = false;
        settings.StartAtSignInQuestion.UseDays = 2;
        settings.StartAtSignInQuestion.LastUseDay = DateOnly.FromDateTime(clock.Now.UtcDateTime).AddDays(-1);
        return settings;
    }

    [Fact]
    public void TheQuestionTakesOneTurnOnTheThirdDayAndNeverSharesTheRatingsDay()
    {
        var clock = new Clock();
        AppSettings settings = Due(clock);
        int saves = 0;
        var question = new StartAtSignInQuestion(true, () => settings, _ => saves++, write => write(), NullLogger.Instance, clock);

        settings.StoreRating.InvitationShownUtc = clock.Now.AddHours(-1);
        Assert.False(question.TryOffer());
        clock.Now = clock.Now.AddDays(1);
        Assert.True(question.TryOffer());
        Assert.True(question.ShownToday);
        question.NoteShown();
        Assert.False(question.TryOffer());
        clock.Now = clock.Now.AddDays(30);
        Assert.False(question.TryOffer());
        Assert.False(question.ShownToday);
        Assert.True(saves > 0);
    }

    [Fact]
    public void FirstRunAndAnAlreadyEnabledStartAreNeverAsked()
    {
        var clock = new Clock();
        AppSettings settings = Due(clock);
        var question = new StartAtSignInQuestion(true, () => settings, _ => { }, write => write(), NullLogger.Instance, clock);

        settings.General.LaunchAtLogin = true;
        Assert.False(question.TryOffer());
        settings.General.LaunchAtLogin = false;
        settings.General.IsFirstRun = true;
        Assert.False(question.TryOffer());
        Assert.Null(settings.StartAtSignInQuestion.ShownUtc);
    }

    [Fact]
    public void OnlyAStoreBuildThatNobodyTurnedOffInWindowsIsAsked()
    {
        Assert.True(StartAtSignInQuestion.CanBeAsked(new PackagedStartupRegistration(new StartupTask(PackagedStartupState.Disabled))));
        Assert.False(StartAtSignInQuestion.CanBeAsked(new PackagedStartupRegistration(new StartupTask(PackagedStartupState.DisabledByUser))));
        Assert.False(StartAtSignInQuestion.CanBeAsked(new PackagedStartupRegistration(new StartupTask(PackagedStartupState.DisabledByPolicy))));
        // Installed and portable builds start with Windows until someone turns that off.
        Assert.False(StartAtSignInQuestion.CanBeAsked(new StartupRegistrationService(new RunKeys(), @"C:\Apps\MyCapture.exe")));
        Assert.False(StartAtSignInQuestion.CanBeAsked(null));
    }

    [Fact]
    public void ABuildThatIsNotAskedCountsNothingAndStillKnowsTheQuestionsDay()
    {
        var clock = new Clock();
        AppSettings settings = Due(clock);
        int saves = 0;
        var question = new StartAtSignInQuestion(false, () => settings, _ => saves++, write => write(), NullLogger.Instance, clock);

        question.RecordUse();
        Assert.False(question.TryOffer());
        Assert.Equal(2, settings.StartAtSignInQuestion.UseDays);
        Assert.Null(settings.StartAtSignInQuestion.ShownUtc);
        Assert.Equal(0, saves);

        // Turned on from the card and started again the same day: the rating invitation still waits.
        settings.StartAtSignInQuestion.ShownUtc = clock.Now.AddHours(-1);
        Assert.True(question.ShownToday);
    }

    [Fact]
    public void AWithdrawnQuestionIsAskedAgainAndAWaitingWriteIsFlushedOnce()
    {
        var clock = new Clock();
        AppSettings settings = Due(clock);
        var deferred = new List<Action>();
        int saves = 0;
        var question = new StartAtSignInQuestion(true, () => settings, _ => saves++, deferred.Add, NullLogger.Instance, clock);

        Assert.True(question.TryOffer());
        question.Withdraw();
        Assert.True(question.TryOffer());
        question.NoteShown();
        question.Flush();
        deferred.ForEach(write => write());

        Assert.Equal(1, saves);
    }

    [Theory]
    [InlineData("enable")]
    [InlineData("refused")]
    [InlineData("close")]
    public void TheCardAsksInsteadOfTheRatingInvitationAndTheAnswerIsFinal(string answer) => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        var clock = new Clock();
        var shell = new QuickAccessCardFirstTests.Shell();
        try
        {
            var registration = new Registration(answer == "refused" ? "Windows" : null);
            shell.Settings.General.LaunchAtLogin = false;
            shell.Settings.StartAtSignInQuestion.UseDays = 2;
            shell.Settings.StartAtSignInQuestion.LastUseDay = DateOnly.FromDateTime(clock.Now.UtcDateTime).AddDays(-1);
            shell.StoreRating.RecordCapture(true);
            shell.StoreRating.RecordCapture(true);
            var question = new StartAtSignInQuestion(true, () => shell.Settings, _ => { }, write => write(), NullLogger.Instance, clock);
            Set(shell.App, "_startAtSignInQuestion", question);
            Set(shell.App, "_startupService", registration);

            QuickAccessWindow card = Capture(shell);
            (Grid row, Button enable, Button close, TextBlock message) = card.RatingInvitationForTest;
            Assert.Equal(Visibility.Visible, row.Visibility);
            Assert.False(card.ShowsRatingInvitation);
            Assert.Equal("QuickAccess.StartupMessage", AutomationProperties.GetAutomationId(message));
            Assert.Contains("F3", AutomationProperties.GetName(message), StringComparison.Ordinal);
            Assert.Equal("자동 시작 켜기", enable.Content);
            Assert.Equal(0, shell.Settings.StoreRating.InvitationShownCount);
            Assert.NotNull(shell.Settings.StartAtSignInQuestion.ShownUtc);

            QuickAccessRatingInvitationTests.Click(answer == "close" ? close : enable);

            Assert.Equal(Visibility.Hidden, row.Visibility);
            Assert.NotNull(shell.Settings.StartAtSignInQuestion.AnsweredUtc);
            Assert.Equal(answer == "close" ? 0 : 1, registration.Requests);
            Assert.Equal(answer == "enable", shell.Settings.General.LaunchAtLogin);
            if (answer == "enable") Assert.Equal("자동 시작 켜짐", card.StatusForTest.Text);

            card.CloseNow();
            QuickAccessWindow next = Capture(shell);
            Assert.NotEqual(Visibility.Visible, next.RatingInvitationForTest.Row.Visibility);
            next.CloseNow();
        }
        finally { shell.Dispose(); }
    });

    [Fact]
    public void ChangingTheSettingsBoxAnswersTheQuestion() => StaTestHost.Run(() =>
    {
        string root = OwnedTestDirectory.Create("startup-question-");
        try
        {
            AppPaths paths = AppPaths.CreateForRoot(root);
            paths.EnsureCreated();
            var store = new SettingsStore(paths, NullLogger<SettingsStore>.Instance);
            var live = new AppSettings { General = { LaunchAtLogin = false } };
            using var window = new NativeMessageWindow();
            using var hotkeys = new GlobalHotkeyService(window, new FreeHotkeys(), NullLogger<GlobalHotkeyService>.Instance, new NoOverride());
            hotkeys.Initialize(live.Hotkeys);
            var apply = new SettingsApplyService(store, () => live, next => live = next, null, hotkeys,
                new Registration(), NullLogger.Instance);

            AppSettings unchanged = live.DeepClone();
            Assert.True(apply.Apply(unchanged).Saved);
            Assert.Null(live.StartAtSignInQuestion.AnsweredUtc);

            AppSettings changed = live.DeepClone();
            changed.General.LaunchAtLogin = true;
            Assert.True(apply.Apply(changed).Saved);
            Assert.NotNull(live.StartAtSignInQuestion.AnsweredUtc);
        }
        finally { OwnedTestDirectory.Delete(root); }
    });

    [Fact]
    public void SavingAnotherSettingKeepsWhatWindowsDoesWithTheStoreBuild() => StaTestHost.Run(() =>
    {
        string root = OwnedTestDirectory.Create("startup-windows-");
        try
        {
            AppPaths paths = AppPaths.CreateForRoot(root);
            paths.EnsureCreated();
            var store = new SettingsStore(paths, NullLogger<SettingsStore>.Instance);
            var live = new AppSettings { General = { LaunchAtLogin = false } };
            var task = new StartupTask(PackagedStartupState.DisabledByUser);
            using var window = new NativeMessageWindow();
            using var hotkeys = new GlobalHotkeyService(window, new FreeHotkeys(), NullLogger<GlobalHotkeyService>.Instance, new NoOverride());
            hotkeys.Initialize(live.Hotkeys);
            var apply = new SettingsApplyService(store, () => live, next => live = next, null, hotkeys,
                new PackagedStartupRegistration(task), NullLogger.Instance);

            // Turned on in the Windows startup apps, as Settings suggests, while the app runs.
            task.State = PackagedStartupState.Enabled;
            AppSettings other = live.DeepClone();
            other.General.PlayCaptureSound = !other.General.PlayCaptureSound;
            Assert.True(apply.Apply(other).Saved);
            Assert.Equal(PackagedStartupState.Enabled, task.State);
            Assert.True(live.General.LaunchAtLogin);
            Assert.True(store.Load().General.LaunchAtLogin);

            // The box itself still turns it off.
            AppSettings off = live.DeepClone();
            off.General.LaunchAtLogin = false;
            Assert.True(apply.Apply(off).Saved);
            Assert.Equal(PackagedStartupState.Disabled, task.State);
            Assert.False(live.General.LaunchAtLogin);
        }
        finally { OwnedTestDirectory.Delete(root); }
    });

    [Fact]
    public Task RenderStartAtSignInQuestionEvidenceWhenRequested()
    {
        string? requested = Environment.GetEnvironmentVariable("MYCAPTURE_STARTUP_CARD_EVIDENCE");
        if (string.IsNullOrWhiteSpace(requested)) return Task.CompletedTask;
        string directory = DiagnosticOutputPaths.Create(requested);
        return SettingsThemePreviewTests.RunIsolated(nameof(RenderStartAtSignInQuestionEvidenceWhenRequested), () =>
        {
            var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            foreach (string name in new[] { "Tokens", "Symbols", "Controls" })
                application.Resources.MergedDictionaries.Add(new ResourceDictionary
                { Source = new Uri($"pack://application:,,,/MyCapture;component/Themes/{name}.xaml") });
            try
            {
                foreach (AppTheme theme in new[] { AppTheme.Daylight, AppTheme.Midnight })
                foreach (string language in new[] { "ko-KR", "en" })
                foreach (double scale in new[] { 1.0, 1.5, 2.0 })
                {
                    using var culture = UiText.UseLanguage(language);
                    QuickAccessWindow card = QuickAccessRatingInvitationTests.Card(scale);
                    try
                    {
                        card.OfferStartAtSignInQuestion(UiText.Format("StartupQuestion.Message", "F3"), () => { }, () => { }, () => { });
                        Border host = QuickAccessDetachedFixture.Layout(card, scale);
                        ThemeService.ApplyResources(theme, host.Resources, systemHighContrast: false);
                        QuickAccessRatingInvitationTests.Relayout(host, card.Width);
                        var visual = new DrawingVisual();
                        using (DrawingContext drawing = visual.RenderOpen())
                        {
                            drawing.DrawRectangle(Brushes.SlateGray, null, new Rect(host.RenderSize));
                            drawing.DrawRectangle(new VisualBrush(host) { Stretch = Stretch.None }, null, new Rect(host.RenderSize));
                        }
                        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(host.ActualWidth * scale),
                            (int)Math.Ceiling(host.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
                        bitmap.Render(visual);
                        bitmap.Freeze();
                        Ocr410Fixture.Save(bitmap, DiagnosticOutputPaths.Child(directory, string.Create(
                            CultureInfo.InvariantCulture, $"startup-{theme}-{language}-{scale:0.0}.png")));
                    }
                    finally { card.Close(); }
                }
            }
            finally { application.Shutdown(); }
        }, typeof(StartAtSignInQuestionTests));
    }

    private static QuickAccessWindow Capture(QuickAccessCardFirstTests.Shell shell)
    {
        shell.Wait(shell.Select());
        shell.RunIdleTurns();
        return Assert.IsType<QuickAccessWindow>(shell.Card);
    }

    private static void Set(App app, string field, object value) =>
        typeof(App).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(app, value);

    private sealed class FreeHotkeys : IHotkeyRegistrar
    {
        public bool TryRegister(int id, Hotkey hotkey, out int errorCode, out string errorMessage)
        {
            errorCode = 0;
            errorMessage = string.Empty;
            return true;
        }

        public void Unregister(int id) { }
    }

    private sealed class NoOverride : IHotkeyOverride
    {
        public bool TryClaim(int id, Hotkey hotkey) => false;
        public void Release(int id) { }
        public void Dispose() { }
    }
}
