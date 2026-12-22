using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MyCapture.App.Settings;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>The dialogs the settings window asks with, as the user sees them.</summary>
public sealed partial class SettingsInstantSaveTests
{
    [Fact]
    public Task EveryQuestionNamesItsActionAndKeepsTheSafeAnswerOnEnter() => Isolated(nameof(EveryQuestionNamesItsActionAndKeepsTheSafeAnswerOnEnter), () =>
    {
        Application app = CreateApplication();
        try
        {
            var next = new QueueSettings { MaxItems = 1500, ImageRetentionHours = 365 * 24 };
            var removal = new CaptureRemovalPreview(1200, 1300, 2000);
            foreach ((string name, string apply, string delete, string keep) in new[]
                { ("ko-KR", "적용", "글자 삭제", "유지"), ("en-US", "Apply", "Delete text", "Keep") })
            {
                using var language = UiText.UseLanguage(name);
                foreach ((string file, ThemedDialog dialog, string yes, string no) in new[]
                {
                    ("library-removal", SettingsWindow.CreateLibraryRemovalQuestion(
                        SettingsUxText.LibraryRemovalQuestion(next, removal, fewerItems: true, shorterRetention: true)), apply, UiText.Get("Dialog.Cancel")),
                    ("stored-text", SettingsWindow.CreateStoredTextQuestion(1234), delete, keep),
                })
                {
                    var content = (FrameworkElement)dialog.Content;
                    content.Measure(new Size(dialog.Width, double.PositiveInfinity));
                    double height = content.DesiredSize.Height;
                    Render(dialog, $"question-{file}-{name}.png", dialog.Width, height);
                    Button[] buttons = Descendants(content).OfType<Button>().ToArray();
                    Assert.Equal([yes, no], buttons.Select(SurfaceShortcutHintTests.PrimaryCaption).Select(KoreanWordWrap.Strip));
                    Assert.True(buttons[1].IsDefault && buttons[1].IsCancel && !buttons[0].IsDefault);
                    Assert.Same(dialog.TryFindResource("Button.Danger"), buttons[0].Style);
                    Assert.InRange(height, 120, 320);
                    dialog.Close();
                }
            }
        }
        finally { app.Shutdown(); }
    });

    [Fact]
    public Task TheQuestionOpensWhileTheWindowOrTheAppCloses() => Isolated(nameof(TheQuestionOpensWhileTheWindowOrTheAppCloses), () =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        Application app = CreateApplication();
        try
        {
            foreach ((bool exit, bool agree) in new[] { (false, false), (false, true), (true, false), (true, true) })
            {
                using var host = new LibraryLimitHost(captures: 40);
                host.Window.ConfirmLibraryRemoval = host.RealQuestion;
                Type(host.Focus(nameof(SettingsDraft.MaxItems)), "15");
                string? asked = null;
                var answer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromMilliseconds(20) };
                answer.Tick += (_, _) =>
                {
                    if (app.Windows.OfType<ThemedDialog>().FirstOrDefault(dialog => dialog.IsVisible) is not { } dialog) return;
                    answer.Stop();
                    asked = string.Join("|", Descendants(dialog).OfType<TextBlock>().Select(text => KoreanWordWrap.Strip(text.Text)));
                    Assert.Same(host.Window, dialog.Owner);
                    PracticeJourneyDriver.Click(Descendants(dialog).OfType<Button>().Single(button => agree != button.IsCancel));
                };
                answer.Start();
                if (exit) Assert.True(host.Window.PrepareForAppExit(keepVisible: false));
                else host.Window.Close();
                answer.Stop();
                host.Settle();
                Assert.Contains(FewerItemsQuestion, asked);
                Assert.Equal(agree ? 15 : 1000, host.Store.Load().Queue.MaxItems);
                Assert.Equal(agree ? 15 : 40, host.Queue.Count);
                Assert.Equal(agree ? 25 : 0, host.Moved);
                if (!exit) Assert.False(host.Window.IsVisible);
            }
        }
        finally { app.Shutdown(); }
    });

    [Fact]
    public Task TheKeptFolderIsSaidBesideTheResultAtEveryWidth() => Isolated(nameof(TheKeptFolderIsSaidBesideTheResultAtEveryWidth), () =>
    {
        Application app = CreateApplication();
        try
        {
            foreach (string name in new[] { "ko-KR", "en-US" })
            {
                using var language = UiText.UseLanguage(name);
                using var host = new LibraryLimitHost(captures: 0, configure: settings =>
                    settings.Queue.CapturesDirectoryOverride = OwnedTestDirectory.Create("mc-kept-folder-"));
                host.Window.ConfirmResetDefaults = () => true;
                ((Button)host.Window.FindName("DefaultsButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                host.Settle();
                foreach ((string size, double width, double height) in new[] { ("", 940.0, 700.0), ("-narrow", 780, 560) })
                {
                    host.Window.Width = width;
                    host.Window.Height = height;
                    Pump(50);
                    var content = (FrameworkElement)host.Window.Content;
                    RenderShown(host.Window, $"settings-kept-folder-{name}{size}.png");
                    var status = (TextBlock)host.Window.FindName("SettingsStatus");
                    Assert.Contains(UiText.Get("Settings_CaptureFolderKept"), KoreanWordWrap.Strip(status.Text));
                    Assert.True(status.ActualHeight + .5 >= status.DesiredSize.Height - status.Margin.Top - status.Margin.Bottom);
                    Rect shown = status.TransformToAncestor(content).TransformBounds(new Rect(status.RenderSize));
                    Assert.True(shown.Bottom <= content.ActualHeight + .5 && shown.Right <= content.ActualWidth + .5, $"{name}{size}: {shown}");
                }
            }
        }
        finally { app.Shutdown(); }
    });

    /// <summary>Renders a window that is open at its size; the content's margin is part of the picture.</summary>
    private static void RenderShown(Window window, string name)
    {
        var content = (FrameworkElement)window.Content;
        Render(window, name, content.ActualWidth + content.Margin.Left + content.Margin.Right,
            content.ActualHeight + content.Margin.Top + content.Margin.Bottom);
    }
}
