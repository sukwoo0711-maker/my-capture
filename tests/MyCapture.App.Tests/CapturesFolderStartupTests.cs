using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Primitives;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Core.Themes;
using MyCapture.Platform.Display;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// A captures folder on a drive that is not there yet used to end the app at startup. It starts with
/// the default folder and says so, on a card that waits for an answer.
/// </summary>
public sealed class CapturesFolderStartupTests
{
    [Fact]
    public Task AnUnavailableFolder_StartsWithTheDefaultOneAndSaysSo() =>
        SettingsThemePreviewTests.RunIsolated(nameof(AnUnavailableFolder_StartsWithTheDefaultOneAndSaysSo), () =>
        {
            string root = OwnedTestDirectory.Create("mc-captures-folder-start-");
            try
            {
                using var language = UiText.UseLanguage("ko-KR");
                var app = new StartupSuppressedApp { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                foreach (string name in new[] { "Tokens", "Symbols", "Controls" })
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary
                    { Source = new Uri($"pack://application:,,,/MyCapture;component/Themes/{name}.xaml") });
                ThemeService.Apply(AppTheme.Daylight);
                AppPaths defaults = AppPaths.CreateForRoot(Path.Combine(root, "data"));
                string file = Path.Combine(root, "offline");
                File.WriteAllText(file, "");
                string unavailable = Path.Combine(file, "captures");

                // The usual folder, and a chosen one that can be opened, need no word.
                Assert.Same(defaults, Resolve(app, defaults, ""));
                string available = Path.Combine(root, "chosen");
                Assert.Equal(available, Resolve(app, defaults, available).CapturesRoot);
                using var presenter = new ThemedShellPresenter(() => false)
                {
                    NotificationMonitor = () => new MonitorInfo("TEST", new RectD(-20000, -20000, 1080, 1920),
                        new RectD(-20000, -20000, 1080, 1880), 96, false),
                };
                Field("_shellPresenter").SetValue(app, presenter);
                Show(app);
                Assert.False(presenter.NotificationForTest.Open);

                AppPaths started = Resolve(app, defaults, unavailable);
                Assert.Same(defaults, started);
                started.EnsureCreated();
                Show(app);

                Assert.True(presenter.NotificationForTest.Open);
                Assert.Null(presenter.NotificationForTest.Remaining); // it stays until it is closed or answered
                Window card = presenter.NotificationWindowForTest!;
                string[] texts = [.. FirstRunWelcomeTests.Descendants(card).OfType<TextBlock>()
                    .Select(text => KoreanWordWrap.Strip(text.Text))];
                Assert.Contains("캡처 저장 폴더를 열 수 없습니다", texts);
                Assert.Contains($"{unavailable} 폴더를 열 수 없어 기본 폴더로 시작했습니다. 드라이브를 연결하고 MyCapture를 " +
                    "다시 시작하면 기존 캡처가 다시 표시됩니다. 그동안 저장한 캡처는 기본 폴더에 남습니다.", texts);
                Button action = FirstRunWelcomeTests.Descendants(card).OfType<Button>()
                    .Single(button => "설정 열기".Equals(button.Content));
                Assert.Equal("설정 열기", AutomationProperties.GetName(action));
                presenter.Dismiss();
            }
            finally { OwnedTestDirectory.Delete(root); }
        }, typeof(CapturesFolderStartupTests));

    private static AppPaths Resolve(MyCapture.App.App app, AppPaths defaults, string chosen) =>
        (AppPaths)Method("ResolveCapturePaths").Invoke(app, [defaults, new QueueSettings { CapturesDirectoryOverride = chosen }])!;

    private static void Show(MyCapture.App.App app) => Method("ShowUnavailableCapturesFolder").Invoke(app, []);

    private static MethodInfo Method(string name) =>
        typeof(MyCapture.App.App).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(nameof(MyCapture.App.App), name);

    private static FieldInfo Field(string name) =>
        typeof(MyCapture.App.App).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(nameof(MyCapture.App.App), name);

    private sealed class StartupSuppressedApp : MyCapture.App.App
    {
        // Never the product startup path: no tray, clipboard, registration or user data.
        protected override void OnStartup(StartupEventArgs e) { }
    }
}
