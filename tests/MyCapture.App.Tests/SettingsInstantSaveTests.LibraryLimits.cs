using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Gallery;
using MyCapture.App.Settings;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Platform.Shell;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// No route through the settings window moves captures to the Recycle Bin without a question.
/// The window, the apply service, the queue and the automatic cleanup are the real ones; the hotkeys
/// and the Run key are stand-ins, and a removed capture moves inside the fixture, never to the Recycle Bin.
/// </summary>
public sealed partial class SettingsInstantSaveTests
{
    private const string FewerItemsQuestion = "최대 항목 수를 15개로 낮추면 캡처 25개가 휴지통으로 이동합니다. 적용하시겠습니까?";

    [Fact]
    public Task NumbersAreSavedWhenTheUserIsDoneWithThem() => Isolated(nameof(NumbersAreSavedWhenTheUserIsDoneWithThem), () =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        Application app = CreateApplication();
        try
        {
            using var host = new LibraryLimitHost(captures: 40);
            TextBox box = host.Focus(nameof(SettingsDraft.MaxItems));
            // 1500 passes through 1, 15 and 150. The pause is longer than the typing delay, and
            // neither a switch nor another field saves the number that is still being typed.
            Type(box, "15");
            host.Clock.Advance(1000);
            bool sound = !host.Saved.General.PlayCaptureSound;
            host.Draft.PlayCaptureSound = sound;
            host.Draft.FolderFilePrefix = "note";
            host.Clock.Advance(1000);
            Assert.Equal(sound, host.Store.Load().General.PlayCaptureSound);
            Assert.Equal("note", host.Store.Load().Queue.FolderFilePrefix);
            Assert.Equal(1000, host.Store.Load().Queue.MaxItems);
            // The number has no step buttons: arrows, page keys and the wheel leave it alone.
            foreach (Key key in new[] { Key.Up, Key.Down, Key.PageUp, Key.PageDown }) EditorKeysTests.Press(box, key, ime: false);
            Wheel(box, 120);
            Wheel(box, -120);
            Assert.Equal("15", box.Text);
            // Its right-click menu borrows the focus; a paste from there is still typing.
            var menu = new ContextMenu();
            MoveFocus(box, box, menu);
            box.SelectAll();
            box.SelectedText = "12";
            MoveFocus(box, menu, box);
            host.Clock.Advance(1000);
            Assert.Equal(1000, host.Store.Load().Queue.MaxItems);
            // Another app in front is not the end of the entry when captures depend on it.
            host.InFront = false;
            MoveFocus(box, box, null);
            host.Settle();
            Assert.Equal(1000, host.Store.Load().Queue.MaxItems);
            host.InFront = true;
            MoveFocus(box, null, box);
            Type(box, "1500");
            host.Focus(nameof(SettingsDraft.ThumbnailLongEdge));
            host.Settle();
            Assert.Equal(1500, host.Store.Load().Queue.MaxItems);

            // A number no capture depends on is saved by Enter, by the next field and by switching apps.
            TextBox delay = host.Focus(nameof(SettingsDraft.DelaySeconds));
            Type(delay, "7");
            host.Clock.Advance(1000);
            Assert.NotEqual(7, host.Store.Load().Capture.DelaySeconds);
            Assert.True(EditorKeysTests.Press(delay, Key.Enter, ime: false));
            Assert.Equal(7, host.Store.Load().Capture.DelaySeconds);
            Type(delay, "8");
            host.InFront = false;
            MoveFocus(delay, delay, null);
            host.Settle();
            Assert.Equal(8, host.Store.Load().Capture.DelaySeconds);
            Assert.Empty(host.Questions);
            Assert.Equal(0, host.Moved);
            Assert.Equal(40, host.Queue.Count);
        }
        finally { app.Shutdown(); }
    });

    [Fact]
    public Task EveryRouteToFewerItemsAsksBeforeCapturesMove() => Isolated(nameof(EveryRouteToFewerItemsAsksBeforeCapturesMove), () =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        Application app = CreateApplication();
        try
        {
            foreach ((string route, Action<LibraryLimitHost> lower) in new (string, Action<LibraryLimitHost>)[]
            {
                ("next field", host => { Type(host.Focus(nameof(SettingsDraft.MaxItems)), "15"); host.Focus(nameof(SettingsDraft.ThumbnailLongEdge)); }),
                ("Enter", host => { TextBox box = host.Focus(nameof(SettingsDraft.MaxItems)); Type(box, "15"); EditorKeysTests.Press(box, Key.Enter, ime: false); }),
                ("paste", host => { TextBox box = host.Focus(nameof(SettingsDraft.MaxItems)); box.SelectAll(); box.SelectedText = "15"; host.Focus(nameof(SettingsDraft.ThumbnailLongEdge)); }),
                ("Ctrl+S", host => { Type(host.Focus(nameof(SettingsDraft.MaxItems)), "15"); SettingsWindow.ApplyCommand.Execute(null, host.Window); }),
                ("Esc", host => { Type(host.Focus(nameof(SettingsDraft.MaxItems)), "15"); SettingsWindow.CloseCommand.Execute(null, host.Window); }),
                ("title bar", host => { Type(host.Focus(nameof(SettingsDraft.MaxItems)), "15"); host.Window.Close(); }),
                ("app exit", host =>
                {
                    Type(host.Focus(nameof(SettingsDraft.MaxItems)), "15");
                    host.Window.CanAskQuestions = () => false; // The app is already preparing to exit.
                    Assert.True(host.Window.PrepareForAppExit(keepVisible: false));
                }),
                ("screen reader", host =>
                {
                    // UI Automation writes the value without a keyboard focus.
                    host.Window.NavigateToSection(SettingsSection.Storage);
                    var box = Assert.IsType<TextBox>(host.Window.FindSettingControl(nameof(SettingsDraft.MaxItems)));
                    ((IValueProvider)new TextBoxAutomationPeer(box).GetPattern(PatternInterface.Value)).SetValue("15");
                }),
                ("settings file", host => host.Import(settings => settings.Queue.MaxItems = 15)),
            })
            {
                foreach (bool accept in new[] { false, true })
                {
                    using var host = new LibraryLimitHost(captures: 40) { Answer = accept };
                    lower(host);
                    host.Clock.Advance(1000);
                    host.Settle();
                    Assert.True(host.Questions.Count == 1 && host.Questions[0] == FewerItemsQuestion,
                        $"{route}: {string.Join(" / ", host.Questions)}");
                    Assert.True(accept ? host.Moved == 25 : host.Moved == 0, $"{route}, {accept}: {host.Moved} moved");
                    Assert.Equal(accept ? 15 : 40, host.Queue.Count);
                    Assert.Equal(accept ? 15 : 1000, host.Store.Load().Queue.MaxItems);
                    if (host.Window.IsVisible) Assert.Equal(accept ? "15" : "1000", host.Draft.MaxItems);
                    // The answer settles it: closing the window does not ask again.
                    host.Window.RequestClose();
                    Assert.False(host.Window.IsVisible);
                    Assert.Single(host.Questions);
                }
            }
        }
        finally { app.Shutdown(); }
    });

    [Fact]
    public Task ShorterRetentionAsksAndThenCleansUpAtOnce() => Isolated(nameof(ShorterRetentionAsksAndThenCleansUpAtOnce), () =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        Application app = CreateApplication();
        try
        {
            foreach (bool accept in new[] { false, true })
            {
                using var host = new LibraryLimitHost(captures: 40, spacing: TimeSpan.FromHours(1)) { Answer = accept };
                var list = Assert.IsType<ComboBox>(host.Window.FindName("RetentionChoiceBox"));
                host.Window.NavigateToSection(SettingsSection.Storage);
                list.SelectedValue = "24";
                host.Clock.Advance(1000);
                host.Settle();
                Assert.Equal(["보관 기간 1일이 지난 이미지 16개가 휴지통으로 이동합니다. 적용하시겠습니까?"], host.Questions);
                Assert.Equal(accept ? 16 : 0, host.Moved);
                Assert.Equal(accept ? 24 : CaptureRetention.NeverHours, host.Store.Load().Queue.ImageRetentionHours);
                Assert.Equal(accept ? "24" : SettingsUxText.CanonicalHours(CaptureRetention.NeverHours.ToString()), list.SelectedValue);
                // A longer period, or one that no image has reached, needs no question.
                list.SelectedValue = "168";
                host.Clock.Advance(1000);
                host.Settle();
                Assert.Single(host.Questions);
                Assert.Equal(168, host.Store.Load().Queue.ImageRetentionHours);
                Assert.Equal(accept ? 16 : 0, host.Moved);
            }

            // Both limits in one settings file are one question about each capture once.
            using var both = new LibraryLimitHost(captures: 40, spacing: TimeSpan.FromHours(1));
            both.Import(settings => { settings.Queue.MaxItems = 30; settings.Queue.ImageRetentionHours = 24; settings.Capture.DelaySeconds = 9; });
            both.Clock.Advance(1000);
            both.Settle();
            Assert.Equal(["최대 항목 수 30개를 넘거나 보관 기간 1일이 지난 캡처 16개가 휴지통으로 이동합니다. 적용하시겠습니까?"], both.Questions);
            Assert.Equal(0, both.Moved);
            Assert.Equal(1000, both.Store.Load().Queue.MaxItems);
            Assert.Equal(CaptureRetention.NeverHours, both.Store.Load().Queue.ImageRetentionHours);
            Assert.Equal(9, both.Store.Load().Capture.DelaySeconds); // The rest of the file is imported.
        }
        finally { app.Shutdown(); }
    });

    [Fact]
    public Task LimitsStayWhenNobodyCanAnswer() => Isolated(nameof(LimitsStayWhenNobodyCanAnswer), () =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        Application app = CreateApplication();
        try
        {
            // Windows signs out while 15 is still in the box; the other edit is kept.
            using (var host = new LibraryLimitHost(captures: 40) { Answer = true })
            {
                host.Window.NavigateToSection(SettingsSection.Capture);
                host.Draft.DelaySeconds = "9";
                Type(host.Focus(nameof(SettingsDraft.MaxItems)), "15");
                host.Window.CanAskQuestions = () => false;
                host.Window.Close();
                host.Settle();
                Assert.Empty(host.Questions);
                Assert.Equal(0, host.Moved);
                Assert.Equal(1000, host.Store.Load().Queue.MaxItems);
                Assert.Equal(9, host.Store.Load().Capture.DelaySeconds);
            }

            // A list chosen just before the exit started waits for the save that can ask.
            using (var host = new LibraryLimitHost(captures: 40, spacing: TimeSpan.FromHours(1)))
            {
                host.Window.NavigateToSection(SettingsSection.Storage);
                ((ComboBox)host.Window.FindName("RetentionChoiceBox")).SelectedValue = "24";
                host.Window.CanAskQuestions = () => false;
                host.Clock.Advance(1000);
                Assert.Empty(host.Questions);
                host.Window.CanAskQuestions = () => true; // The exit was cancelled.
                host.Window.RequestClose();
                Assert.Single(host.Questions);
                Assert.Equal(0, host.Moved);
                Assert.Equal(CaptureRetention.NeverHours, host.Store.Load().Queue.ImageRetentionHours);
            }

            // Importing an earlier version's settings keeps this library's limits, as before.
            using (var host = new LibraryLimitHost(captures: 40) { Answer = true })
            {
                AppSettings legacy = host.Saved.DeepClone();
                legacy.Queue.MaxItems = 15;
                legacy.Queue.ImageRetentionHours = 24;
                legacy.Capture.DelaySeconds = 9;
                string path = Path.Combine(host.Root, "legacy-settings.json");
                host.Store.ExportTo(legacy, path);
                host.Window.ImportLegacySettingsDraft(path);
                host.Clock.Advance(1000);
                host.Settle();
                Assert.Empty(host.Questions);
                Assert.Equal(0, host.Moved);
                Assert.Equal(1000, host.Store.Load().Queue.MaxItems);
                Assert.Equal(9, host.Store.Load().Capture.DelaySeconds);
            }
        }
        finally { app.Shutdown(); }
    });

    [Fact]
    public Task ResettingAndEditsMadeDuringTheQuestionAreSettledToo() => Isolated(nameof(ResettingAndEditsMadeDuringTheQuestionAreSettledToo), () =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        Application app = CreateApplication();
        try
        {
            // The defaults keep 1,000 items; a library of 5,000 shrinks only with consent.
            using (var host = new LibraryLimitHost(captures: 1010, configure: settings => { settings.Queue.MaxItems = 5000; settings.Capture.DelaySeconds = 9; }, files: false))
            {
                host.Window.ConfirmResetDefaults = () => true;
                host.Window.NavigateToSection(SettingsSection.About);
                ((Button)host.Window.FindName("DefaultsButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                host.Settle();
                Assert.Equal(["최대 항목 수를 1,000개로 낮추면 캡처 10개가 휴지통으로 이동합니다. 적용하시겠습니까?"], host.Questions);
                Assert.Equal(0, host.Moved);
                Assert.Equal(5000, host.Store.Load().Queue.MaxItems);
                Assert.Equal(NewInstallDefaults.Create().Capture.DelaySeconds, host.Store.Load().Capture.DelaySeconds);
            }

            // A change that lands while the question is open is saved after the answer, without a second one.
            using (var host = new LibraryLimitHost(captures: 40))
            {
                bool sound = !host.Saved.General.PlayCaptureSound;
                host.WhileAsked = () =>
                {
                    host.Draft.PlayCaptureSound = sound;
                    Pump(20);
                    Assert.NotEqual(sound, host.Store.Load().General.PlayCaptureSound);
                };
                Type(host.Focus(nameof(SettingsDraft.MaxItems)), "15");
                host.Focus(nameof(SettingsDraft.ThumbnailLongEdge));
                host.Settle();
                Assert.Single(host.Questions);
                Assert.Equal(sound, host.Store.Load().General.PlayCaptureSound);
                Assert.Equal(1000, host.Store.Load().Queue.MaxItems);
                Assert.Equal(0, host.Moved);
            }
        }
        finally { app.Shutdown(); }
    });

    [Fact]
    public Task ClosedListsLeaveTheWheelToThePage() => Isolated(nameof(ClosedListsLeaveTheWheelToThePage), () =>
    {
        Application app = CreateApplication();
        try
        {
            using var host = new LibraryLimitHost(captures: 40, spacing: TimeSpan.FromHours(1)) { Answer = true };
            foreach (string name in new[] { nameof(SettingsDraft.ImageRetentionHours), nameof(SettingsDraft.Theme), nameof(SettingsDraft.OcrQuality) })
            {
                var list = Assert.IsType<ComboBox>(host.Window.FindSettingControl(name));
                Assert.True(host.Window.NavigateToSetting(name));
                Pump(20);
                Assert.True(list.IsKeyboardFocusWithin, name);
                object? chosen = list.SelectedValue;
                int scrolled = 0;
                MouseWheelEventHandler count = (_, _) => scrolled++;
                var page = (UIElement)VisualTreeHelper.GetParent(list);
                page.AddHandler(Mouse.MouseWheelEvent, count, handledEventsToo: true);
                Wheel(list, 120);
                Wheel(list, -120);
                Assert.Equal(chosen, list.SelectedValue);
                Assert.Equal(2, scrolled);
            }
            host.Clock.Advance(1000);
            host.Settle();
            Assert.Empty(host.Questions);
            Assert.Equal(0, host.Moved);
        }
        finally { app.Shutdown(); }
    });

    [Theory]
    [InlineData("ko-KR", "라이브러리 정리", "보관 기간 1년이 지난 이미지 1개가 휴지통으로 이동합니다. 적용하시겠습니까?", "최대 항목 수 1,500개를 넘거나 보관 기간 1년이 지난 캡처 2,000개가 휴지통으로 이동합니다. 적용하시겠습니까?")]
    [InlineData("en", "Library cleanup", "1 image older than 1 year will move to the Recycle Bin. Apply this change?", "2,000 captures over the 1,500-item limit or older than 1 year will move to the Recycle Bin. Apply this change?")]
    public void TheQuestionNamesTheLimitAndTheNumberOfCaptures(string language, string title, string retention, string both)
    {
        using var scope = UiText.UseLanguage(language);
        var next = new QueueSettings { MaxItems = 1500, ImageRetentionHours = 365 * 24 };
        Assert.Equal(title, UiText.Get("Settings_LibraryRemovalTitle"));
        Assert.Equal(retention, SettingsUxText.LibraryRemovalQuestion(next, new CaptureRemovalPreview(0, 1, 1), fewerItems: false, shorterRetention: true));
        Assert.Equal(both, SettingsUxText.LibraryRemovalQuestion(next, new CaptureRemovalPreview(1200, 1300, 2000), fewerItems: true, shorterRetention: true));
    }

    private static void Type(TextBox box, string text)
    {
        box.SelectAll();
        foreach (char character in text)
            TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, box, character.ToString()));
        Assert.Equal(text, box.Text);
    }

    private static void Wheel(UIElement target, int delta)
    {
        var preview = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = Mouse.PreviewMouseWheelEvent };
        target.RaiseEvent(preview);
        if (!preview.Handled)
            target.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = Mouse.MouseWheelEvent });
    }

    private static void MoveFocus(UIElement source, IInputElement? from, IInputElement? to)
    {
        foreach (RoutedEvent moved in new[] { Keyboard.LostKeyboardFocusEvent, Keyboard.GotKeyboardFocusEvent })
            source.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, Environment.TickCount, from, to) { RoutedEvent = moved });
    }

    [Fact]
    public Task AnIndexThatCouldNotBeWrittenIsReportedOnceItIsKnown() => Isolated(nameof(AnIndexThatCouldNotBeWrittenIsReportedOnceItIsKnown), () =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        Application app = CreateApplication();
        AppSettings saved = NewInstallDefaults.Create();
        var clock = new ManualDelayClock();
        var write = new TaskCompletionSource<string?>();
        var window = new SettingsWindow(() => saved, candidate =>
        {
            saved = candidate;
            return new SettingsApplyResult(true, true, true, false, []) { LibraryNotice = write.Task };
        }, NullLogger.Instance) { ScheduleDelay = clock.Schedule };
        string Status() => KoreanWordWrap.Strip(((TextBlock)window.FindName("SettingsStatus")).Text);
        try
        {
            ((SettingsDraft)window.DataContext).MaxItems = "40";
            clock.Advance(400);
            Pump(20);
            Assert.Equal("저장됨", Status());
            // The index is written after the settings, so its failure arrives later and outlives "저장됨".
            write.SetResult(UiText.Get("Text_6DDE7DF5BF97"));
            Pump(20);
            Assert.Equal(UiText.Get("Text_6DDE7DF5BF97"), Status());
            clock.Advance(5000);
            Assert.Equal(UiText.Get("Text_6DDE7DF5BF97"), Status());
        }
        finally { window.CloseForExit(); app.Shutdown(); }
    });

    /// <summary>A shown settings window over a real library of images, evenly spaced, newest last added.</summary>
    private sealed class LibraryLimitHost : IDisposable
    {
        private readonly NativeMessageWindow _messages = new();
        private readonly GlobalHotkeyService _hotkeys;
        private readonly RecoverableLibraryService _service;
        private readonly LimitTrash _trash;

        internal LibraryLimitHost(int captures, TimeSpan? spacing = null, Action<AppSettings>? configure = null, bool files = true)
        {
            Root = OwnedTestDirectory.Create("mc-library-limits-");
            AppPaths paths = AppPaths.CreateForRoot(Root);
            paths.EnsureCreated();
            Store = new SettingsStore(paths, NullLogger<SettingsStore>.Instance);
            Saved = NewInstallDefaults.Create();
            configure?.Invoke(Saved);
            Store.Save(Saved);
            Queue = new CaptureQueue(paths, Saved.Queue, NullLogger<CaptureQueue>.Instance);
            TimeSpan step = spacing ?? TimeSpan.FromMinutes(1);
            // Half a step old at the newest, so no capture sits on the edge of a period.
            DateTimeOffset newest = DateTimeOffset.Now - step / 2;
            for (int age = captures - 1; age >= 0; age--)
            {
                var record = new CaptureRecord { Id = Guid.NewGuid(), CreatedAt = newest - step * age, UpdatedAt = newest - step * age };
                record.RelativeDirectory = record.Id.ToString("N");
                if (files)
                {
                    Directory.CreateDirectory(Queue.GetDirectory(record));
                    File.WriteAllBytes(Queue.GetFilePath(record, CaptureFileNames.Original), [1, 2, 3]);
                }
                Queue.Add(record);
            }
            _trash = new LimitTrash(Path.Combine(Root, "trash"));
            _service = new RecoverableLibraryService(Queue, paths, _trash, NullLogger.Instance)
            {
                // Cleanup recycles through the Shell itself, not through the trash above. The hook runs
                // just before that and takes the folder, so nothing is left there for the Shell to move.
                BeforePermanentDeleteForTest = id => _trash.RecycleDirectory(Path.Combine(paths.CapturesRoot, id.ToString("N"))),
            };
            _service.ConnectAutomaticMaintenance();
            _hotkeys = new GlobalHotkeyService(_messages, new FolderReplacementRegistrar(), NullLogger<GlobalHotkeyService>.Instance);
            _hotkeys.Initialize(Saved.Hotkeys);
            var apply = new SettingsApplyService(Store, () => Saved, next => Saved = next, Queue, _hotkeys,
                new StartupRegistrationService(new FolderReplacementRunKeyStore(), Path.Combine(Root, "MyCapture-test.exe")), NullLogger.Instance);
            Window = new SettingsWindow(() => Saved, candidate => apply.Apply(candidate), NullLogger.Instance,
                settingsStore: () => Store, showSaveFailureMessage: message => Assert.Fail(message), applyDraft: apply.Apply)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -10000, Top = -10000, Width = 940, Height = 700,
                ShowActivated = false, ShowInTaskbar = false,
                ScheduleDelay = Clock.Schedule,
                PreviewLibraryRemoval = limits => Queue.PreviewAutomaticRemoval(limits, DateTimeOffset.Now),
                IsInFront = () => InFront,
            };
            RealQuestion = Window.ConfirmLibraryRemoval;
            Window.ConfirmLibraryRemoval = question =>
            {
                Questions.Add(question);
                WhileAsked?.Invoke();
                return Answer;
            };
            FluidMotion.SetWindowEntrance(Window, false);
            Window.Show();
            Pump();
        }

        internal string Root { get; }
        internal SettingsStore Store { get; }
        internal AppSettings Saved { get; private set; }
        internal CaptureQueue Queue { get; }
        internal ManualDelayClock Clock { get; } = new();
        internal SettingsWindow Window { get; }
        internal SettingsDraft Draft => (SettingsDraft)Window.DataContext;
        internal List<string> Questions { get; } = [];
        internal Func<string, bool> RealQuestion { get; }
        internal bool Answer { get; init; }
        internal bool InFront { get; set; } = true;
        internal Action? WhileAsked { get; set; }
        internal int Moved => _trash.Moved;

        /// <summary>Opens the page of a number and gives its box the real keyboard focus, without activating the window.</summary>
        internal TextBox Focus(string property)
        {
            Assert.True(Window.NavigateToSetting(property));
            Pump(20);
            var box = Assert.IsType<TextBox>(Window.FindSettingControl(property));
            Assert.Same(box, Keyboard.FocusedElement);
            return box;
        }

        internal void Import(Action<AppSettings> change)
        {
            AppSettings imported = Saved.DeepClone();
            change(imported);
            string path = Path.Combine(Root, "imported-settings.json");
            Store.ExportTo(imported, path);
            Window.ImportSettingsFrom(path);
        }

        /// <summary>Runs queued work and any cleanup it started to the end.</summary>
        internal void Settle()
        {
            Pump(20);
            for (int turn = 0; turn < 4000 && _service.MaintenanceCompletion is { IsCompleted: false }; turn++) Pump(5);
            Assert.True(_service.MaintenanceCompletion is null or { IsCompleted: true }, "The automatic cleanup did not finish.");
            Pump(20);
        }

        public void Dispose()
        {
            Window.CloseForExit();
            _hotkeys.Dispose();
            _messages.Dispose();
        }
    }

    /// <summary>Moves a deleted capture into a folder of the fixture instead of the Recycle Bin.</summary>
    private sealed class LimitTrash(string root) : IRecoverableTrash
    {
        private int _moved;
        internal int Moved => Volatile.Read(ref _moved);
        public string GetIdentity(string path) => path;
        public RecycledPathReceipt RecycleDirectory(string path)
        {
            Directory.CreateDirectory(root);
            string to = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.Move(path, to);
            Interlocked.Increment(ref _moved);
            return new RecycledPathReceipt(path, to, path, "fixture", true);
        }
        public void RestoreDirectory(RecycledPathReceipt receipt) => Directory.Move(receipt.RecycledPath, receipt.OriginalPath);
        public RecycledPathReceipt? FindRecycledDirectory(string originalPath, string identity) => null;
    }
}
