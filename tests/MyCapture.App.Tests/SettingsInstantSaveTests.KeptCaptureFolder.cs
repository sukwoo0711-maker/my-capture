using System.IO;
using System.Windows;
using System.Windows.Controls;
using MyCapture.App.Settings;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Settings;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>A reset or an import replaces the settings but never moves the app away from its library.</summary>
public sealed partial class SettingsInstantSaveTests
{
    [Fact]
    public Task ResetAndImportKeepTheCaptureFolder() => Isolated(nameof(ResetAndImportKeepTheCaptureFolder), () =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        Application app = CreateApplication();
        try
        {
            const string kept = "캡처 저장 폴더는 지금 위치를 유지합니다. 바꾸려면 따로 지정하십시오.";
            string library = OwnedTestDirectory.Create("mc-kept-library-");
            // A folder on a drive this PC does not have; the app could not start with it.
            string elsewhere = Path.Combine(Path.GetPathRoot(library)!.Replace(library[0], 'Q'), "Captures");
            Action<LibraryLimitHost> reset = host =>
                ((Button)host.Window.FindName("DefaultsButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Action<LibraryLimitHost> import(string folder) => host =>
                host.Import(settings => { settings.Queue.CapturesDirectoryOverride = folder; settings.Capture.DelaySeconds = 7; });
            foreach ((string route, string folder, Action<LibraryLimitHost> replace, int delay, bool says) in new[]
            {
                ("reset", library, reset, NewInstallDefaults.Create().Capture.DelaySeconds, true),
                ("reset with a half-typed folder", library, host => { host.Draft.CapturesDirectoryOverride = "Q"; reset(host); }, NewInstallDefaults.Create().Capture.DelaySeconds, true),
                ("reset in the default folder", string.Empty, reset, NewInstallDefaults.Create().Capture.DelaySeconds, false),
                ("import from another PC", library, import(elsewhere), 7, true),
                ("import from a PC with the default folder", library, import(string.Empty), 7, true),
                ("import into the default folder", string.Empty, import(elsewhere), 7, true),
                ("import from this PC", library, import(library), 7, false),
            })
            {
                using var host = new LibraryLimitHost(captures: 3, configure: settings =>
                {
                    settings.Queue.CapturesDirectoryOverride = folder;
                    settings.Capture.DelaySeconds = 9;
                });
                host.Window.ConfirmResetDefaults = () => true;
                string shown = host.Draft.CapturesDirectoryOverride;
                replace(host);
                host.Clock.Advance(1000);
                host.Settle();
                Assert.True(folder == host.Store.Load().Queue.CapturesDirectoryOverride, route);
                Assert.Equal(delay, host.Store.Load().Capture.DelaySeconds);
                Assert.Equal(shown, host.Draft.CapturesDirectoryOverride);
                Assert.False(host.Draft.HasErrors);
                Assert.Equal(3, host.Queue.Count);
                // The result says so, stays until the next change, and asks for no restart.
                string status = KoreanWordWrap.Strip(((TextBlock)host.Window.FindName("SettingsStatus")).Text);
                Assert.Equal(says ? $"저장됨{Environment.NewLine}{kept}" : "저장됨", status);
                host.Clock.Advance(5000);
                status = KoreanWordWrap.Strip(((TextBlock)host.Window.FindName("SettingsStatus")).Text);
                Assert.Equal(says, status.Contains(kept, StringComparison.Ordinal));
                host.Draft.PlayCaptureSound = !host.Draft.PlayCaptureSound;
                Pump(20);
                Assert.Equal("저장됨", KoreanWordWrap.Strip(((TextBlock)host.Window.FindName("SettingsStatus")).Text));
            }
        }
        finally { app.Shutdown(); }
    });

    [Fact]
    public Task ImportAsksBeforeItReplacesEverySetting() => Isolated(nameof(ImportAsksBeforeItReplacesEverySetting), () =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        Application app = CreateApplication();
        try
        {
            using var host = new LibraryLimitHost(captures: 3);
            AppSettings imported = host.Saved.DeepClone();
            imported.Capture.DelaySeconds = 7;
            string? path = Path.Combine(host.Root, "imported-settings.json");
            host.Store.ExportTo(imported, path);
            int asked = 0;
            bool agree = false;
            host.Window.ConfirmImportSettings = () => { asked++; return agree; };
            host.Window.ChooseSettingsFile = () => path;
            var button = (Button)host.Window.FindName("ImportSettingsButton");
            int before = host.Saved.Capture.DelaySeconds;

            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            host.Settle();
            Assert.Equal(1, asked);
            Assert.Equal(before, host.Store.Load().Capture.DelaySeconds);
            Assert.Equal(before.ToString(), host.Draft.DelaySeconds);
            Assert.Empty(((TextBlock)host.Window.FindName("SettingsStatus")).Text);

            agree = true;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            host.Settle();
            Assert.Equal(2, asked);
            Assert.Equal(7, host.Store.Load().Capture.DelaySeconds);

            // A file that cannot be read replaces nothing, so it says that instead of asking.
            File.WriteAllText(path, "{ invalid json }");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("설정 파일을 읽을 수 없습니다.", KoreanWordWrap.Strip(((TextBlock)host.Window.FindName("SettingsStatus")).Text));
            path = null; // The picker was cancelled.
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(2, asked);
            Assert.Equal(7, host.Store.Load().Capture.DelaySeconds);
        }
        finally { app.Shutdown(); }
    });
}
