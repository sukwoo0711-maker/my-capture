using System.Windows;
using System.Windows.Controls;
using MyCapture.App.Settings;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Queue;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>Turning off the text kept with captures asks once about the text that is kept already.</summary>
public sealed partial class SettingsInstantSaveTests
{
    [Fact]
    public Task TurningOffSavedTextAsksOnceAboutTheTextAlreadySaved() => Isolated(nameof(TurningOffSavedTextAsksOnceAboutTheTextAlreadySaved), () =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        Application app = CreateApplication();
        try
        {
            using var host = new LibraryLimitHost(captures: 3);
            List<int> asked = [];
            bool delete = false;
            StoreText(host);
            host.Window.StoredTextCount = host.Queue.CountStoredText;
            host.Window.DeleteStoredText = cancellationToken => host.Queue.DeleteStoredTextAsync(cancellationToken);
            host.Window.ConfirmDeleteStoredText = captures => { asked.Add(captures); return delete; };
            var row = (FrameworkElement)host.Window.FindName("StoredTextField");
            var count = (TextBlock)host.Window.FindName("StoredTextStatus");
            var button = (Button)host.Window.FindName("StoredTextDelete");
            string Status() => KoreanWordWrap.Strip(((TextBlock)host.Window.FindName("SettingsStatus")).Text);
            Assert.Equal(Visibility.Collapsed, row.Visibility);

            // Kept, as answered: the setting is off, and the row still offers to delete the text.
            host.Draft.CacheResults = false;
            host.Settle();
            Assert.Equal([3], asked);
            Assert.False(host.Store.Load().Ocr.CacheResults);
            Assert.Equal(3, host.Queue.CountStoredText());
            Assert.Equal(Visibility.Visible, row.Visibility);
            Assert.Equal("캡처 3개", KoreanWordWrap.Strip(count.Text));
            Assert.Equal("저장됨", Status());
            host.Draft.PlayCaptureSound = !host.Draft.PlayCaptureSound;
            host.Settle();
            Assert.Equal([3], asked);

            delete = true;
            host.Window.Dispatcher.Invoke(() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
            Assert.Equal("삭제하는 중", KoreanWordWrap.Strip(count.Text));
            Assert.False(button.IsEnabled);
            WaitFor(() => row.Visibility == Visibility.Collapsed);
            Assert.Equal([3, 3], asked);
            Assert.Equal(0, host.Queue.CountStoredText());
            Assert.Equal("저장된 글자 삭제됨", Status());

            // Nothing is saved now, so off and on again there is nothing to ask.
            host.Draft.CacheResults = true;
            host.Settle();
            host.Draft.CacheResults = false;
            host.Settle();
            Assert.Equal([3, 3], asked);

            // Nobody can answer while the app closes: the text stays, and the row says so later.
            host.Draft.CacheResults = true;
            host.Settle();
            StoreText(host);
            host.Window.CanAskQuestions = () => false;
            host.Draft.CacheResults = false;
            host.Settle();
            Assert.Equal([3, 3], asked);
            Assert.Equal(3, host.Queue.CountStoredText());
            Assert.Equal(Visibility.Visible, row.Visibility);
        }
        finally { app.Shutdown(); }
    });

    [Fact]
    public Task TurningSavedTextOnAgainStopsItsDeletion() => Isolated(nameof(TurningSavedTextOnAgainStopsItsDeletion), () =>
    {
        using var language = UiText.UseLanguage("en-US");
        Application app = CreateApplication();
        try
        {
            using var host = new LibraryLimitHost(captures: 1);
            StoreText(host);
            var deletion = new TaskCompletionSource();
            bool stopped = false;
            host.Window.StoredTextCount = host.Queue.CountStoredText;
            host.Window.DeleteStoredText = cancellationToken =>
            {
                cancellationToken.Register(() => { stopped = true; deletion.TrySetCanceled(cancellationToken); });
                return deletion.Task;
            };
            host.Window.ConfirmDeleteStoredText = _ => true;
            host.Draft.CacheResults = false;
            host.Settle();
            Assert.Equal("Deleting", ((TextBlock)host.Window.FindName("StoredTextStatus")).Text);
            Assert.False(stopped);

            host.Draft.CacheResults = true;
            host.Settle();
            Assert.True(stopped);
            Assert.Equal(1, host.Queue.CountStoredText());
            Assert.Equal(Visibility.Collapsed, ((FrameworkElement)host.Window.FindName("StoredTextField")).Visibility);
            Assert.True(host.Store.Load().Ocr.CacheResults);
        }
        finally { app.Shutdown(); }
    });

    [Fact]
    public Task TextLeftFromAnEarlierVersionCanStillBeDeleted() => Isolated(nameof(TextLeftFromAnEarlierVersionCanStillBeDeleted), () =>
    {
        Application app = CreateApplication();
        try
        {
            foreach ((string name, string count) in new[] { ("ko-KR", "캡처 3개"), ("en-US", "3 captures") })
            {
                using var language = UiText.UseLanguage(name);
                using var host = new LibraryLimitHost(captures: 3, configure: settings => settings.Ocr.CacheResults = false);
                StoreText(host);
                host.Window.DeleteStoredText = cancellationToken => host.Queue.DeleteStoredTextAsync(cancellationToken);
                host.Window.StoredTextCount = host.Queue.CountStoredText;
                Assert.Equal(Visibility.Visible, ((FrameworkElement)host.Window.FindName("StoredTextField")).Visibility);
                Assert.Equal(count, KoreanWordWrap.Strip(((TextBlock)host.Window.FindName("StoredTextStatus")).Text));
                Assert.True(((Button)host.Window.FindName("StoredTextDelete")).IsEnabled);
                Assert.True(host.Window.NavigateToSetting("CacheResults"));
                Pump(300);
                foreach ((string size, double width, double height) in new[] { ("", 940.0, 700.0), ("-narrow", 780, 560) })
                {
                    host.Window.Width = width;
                    host.Window.Height = height;
                    Pump(50);
                    RenderShown(host.Window, $"settings-stored-text-{name}{size}.png");
                }
            }
        }
        finally { app.Shutdown(); }
    });

    private static void StoreText(LibraryLimitHost host)
    {
        foreach (CaptureRecord record in host.Queue.Records) record.OcrText = "Recognised text";
        host.Queue.Save();
    }

    private static void WaitFor(Func<bool> done)
    {
        for (int turn = 0; turn < 4000 && !done(); turn++) Pump(5);
        Assert.True(done());
    }
}
