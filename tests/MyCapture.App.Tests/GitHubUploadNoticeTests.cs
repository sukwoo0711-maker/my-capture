using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.GitHub;
using MyCapture.App.Themes;
using MyCapture.Core.Settings;
using Xunit;
using Shell = MyCapture.App.Tests.QuickAccessCardFirstTests.Shell;

namespace MyCapture.App.Tests;

/// <summary>What the GitHub upload command says while it runs, when it is pressed again and when it fails.</summary>
public sealed class GitHubUploadNoticeTests : KoreanCaptionTest
{
    private const string Asset = "36e444a2-e629-4e04-b737-ea44dd5c0bd9";
    private const string Url = "https://github.com/user-attachments/assets/" + Asset;
    private const string Uploading = "GitHub에 이미지 업로드 중…";

    [Theory]
    [InlineData("", "먼저 이미지를 복사한 뒤 다시 시도하십시오.", "이미지를 복사하고 다시 시도하십시오.")]
    [InlineData("F9", "먼저 이미지를 복사한 뒤 F9 키를 누르십시오.", "이미지를 복사하고 F9 키를 누르십시오.")]
    [InlineData("Ctrl+Alt+U", "먼저 이미지를 복사한 뒤 Ctrl+Alt+U 키를 누르십시오.", "이미지를 복사하고 Ctrl+Alt+U 키를 누르십시오.")]
    public void TheGuideNamesTheShortcutTheUploadHasNow(string shortcut, string needImage, string failed) => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        Assert.True(Hotkey.TryParse(shortcut, out Hotkey hotkey));
        fixture.Shell.Settings.Hotkeys.UploadGitHubImage = hotkey;

        fixture.Image = null;
        fixture.Shell.Wait(fixture.Upload());
        Assert.Contains(needImage, fixture.Texts());

        fixture.Image = Fixture.Pixel();
        fixture.OpensBrowser = false;
        fixture.Shell.Wait(fixture.Upload());
        string text = Assert.Single(fixture.Texts(), line => line.StartsWith("이미지 주소를 가져오지 못했습니다.", StringComparison.Ordinal));
        Assert.Contains(failed, text);
        Assert.Equal(shortcut == "F9", text.Contains("F9", StringComparison.Ordinal));
    });

    [Fact]
    public void ATokenUploadSaysThatItIsRunningAndTurnsThatCardIntoItsResult() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture(token: "fixture");
        ThemedShellPresenter presenter = fixture.Presenter;
        Task upload = fixture.Upload();
        fixture.Shell.PumpUntil(() => fixture.Http.Requests > 0);
        Assert.False(presenter.HasNotification);

        presenter.AdvanceProgressForTest!(FeedbackTiming.ProgressRevealDelay);
        Window card = presenter.NotificationWindowForTest!;
        Assert.Equal(FeedbackKind.Progress, presenter.NotificationForTest.Kind);
        Assert.Contains(Uploading, fixture.Texts());

        fixture.Http.Release();
        fixture.Shell.Wait(upload);
        Assert.Same(card, presenter.NotificationWindowForTest);
        Assert.Contains("첨부 URL을 클립보드에 복사했습니다.", fixture.Texts());
        Assert.Equal([Url], fixture.Copied);
        Assert.Equal(0, fixture.Opened);
    });

    [Fact]
    public void PressingAgainSaysThatTheUploadIsRunning() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture(token: "fixture");
        ThemedShellPresenter presenter = fixture.Presenter;
        Task upload = fixture.Upload();
        fixture.Shell.PumpUntil(() => fixture.Http.Requests > 0);
        fixture.Shell.Wait(fixture.Upload());
        Assert.Contains("이미 GitHub 업로드가 진행 중입니다.", fixture.Texts());

        // The card with the progress says the same and can stop the upload, so it stays.
        presenter.AdvanceProgressForTest!(FeedbackTiming.ProgressRevealDelay);
        Window card = presenter.NotificationWindowForTest!;
        fixture.Shell.Wait(fixture.Upload());
        Assert.Same(card, presenter.NotificationWindowForTest);
        Assert.Contains(Uploading, fixture.Texts());

        fixture.Http.Release();
        fixture.Shell.Wait(upload);
        Assert.Equal([Url], fixture.Copied);
    });

    [Fact]
    public void StoppingTheUploadCopiesNothingAndSaysNothing() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture(token: "fixture");
        ThemedShellPresenter presenter = fixture.Presenter;
        Task upload = fixture.Upload();
        fixture.Shell.PumpUntil(() => fixture.Http.Requests > 0);
        presenter.AdvanceProgressForTest!(FeedbackTiming.ProgressRevealDelay);
        Button stop = Assert.Single(Descendants<Button>(presenter.NotificationWindowForTest!));
        Assert.Equal("취소", stop.Content);

        stop.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        fixture.Shell.Wait(upload);
        Assert.False(presenter.HasNotification);
        Assert.Empty(fixture.Copied);
        Assert.Equal(0, fixture.Opened);

        // The next press starts a new upload.
        fixture.Http.Release();
        fixture.Shell.Wait(fixture.Upload());
        Assert.Equal([Url], fixture.Copied);
    });

    [Fact]
    public void TheBrowserUploadKeepsItsOwnNotice() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        ThemedShellPresenter presenter = fixture.Presenter;
        Task upload = fixture.Upload();
        fixture.Shell.PumpUntil(() => fixture.Opened > 0);
        Window opening = presenter.NotificationWindowForTest!;
        Assert.Contains("GitHub 이슈를 열고 이미지를 붙이는 중…", fixture.Texts());

        // The browser shows the rest, so no progress covers what the notice says.
        presenter.AdvanceProgressForTest!(TimeSpan.FromSeconds(1));
        Assert.Same(opening, presenter.NotificationWindowForTest);
        Assert.Equal(FeedbackKind.Result, presenter.NotificationForTest.Kind);

        fixture.Attachment.SetResult(Url);
        fixture.Shell.Wait(upload);
        Assert.Contains("첨부 URL을 클립보드에 복사했습니다.", fixture.Texts());
    });

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "토큰으로 이 저장소에 쓸 수 없음 — 브라우저 방식으로 전환합니다.")]
    [InlineData(HttpStatusCode.Unauthorized, "토큰 업로드 실패 — 브라우저 방식으로 전환합니다.")]
    public void ATokenThatDoesNotWorkSaysWhyTheBrowserOpens(HttpStatusCode answer, string message) => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture(token: "fixture");
        fixture.Http.Status = answer;
        fixture.Http.Release();
        Task upload = fixture.Upload();
        fixture.Shell.PumpUntil(() => fixture.Opened > 0);
        Assert.Contains(message, fixture.Texts());
        Assert.Equal(1, fixture.Http.Requests);
        fixture.Attachment.SetResult(Url);
        fixture.Shell.Wait(upload);
        Assert.Equal([Url], fixture.Copied);
    });

    [Fact]
    public void AnEnterpriseIssueUsesTheBrowserWithoutCallingItAFailure() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture(token: "fixture");
        fixture.Shell.Settings.GitHub.IssueUrl = "https://github.example.org/acme/photos/issues/7";
        Task upload = fixture.Upload();
        fixture.Shell.PumpUntil(() => fixture.Opened > 0);
        Assert.Contains("GitHub 이슈를 열고 이미지를 붙이는 중…", fixture.Texts());
        Assert.Equal(0, fixture.Http.Requests);
        fixture.Attachment.SetResult("https://github.example.org/user-attachments/assets/" + Asset);
        fixture.Shell.Wait(upload);
        Assert.Equal(["https://github.example.org/user-attachments/assets/" + Asset], fixture.Copied);
    });

    [Fact]
    public void AnImageOverTheLimitSaysSoInsteadOfOpeningTheBrowser() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture(token: "fixture");
        fixture.Http.Status = HttpStatusCode.RequestEntityTooLarge;
        fixture.Http.Release();
        fixture.Shell.Wait(fixture.Upload());
        Assert.Contains("이미지가 GitHub 첨부 한도인 10 MB를 넘어 업로드하지 않았습니다. 이미지를 줄인 뒤 다시 시도하십시오.", fixture.Texts());
        Assert.Equal(FeedbackKind.Warning, fixture.Presenter.NotificationForTest.Kind);
        Assert.Equal(0, fixture.Opened);
        Assert.Empty(fixture.Copied);
    });

    private static IEnumerable<T> Descendants<T>(DependencyObject root)
    {
        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is T match) yield return match;
            if (child is DependencyObject parent)
                foreach (T nested in Descendants<T>(parent)) yield return nested;
        }
    }

    /// <summary>The app's upload command with a clipboard, a browser and a server of its own.</summary>
    private sealed class Fixture : IDisposable
    {
        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        private uint _version = 7;

        internal Fixture(string token = "")
        {
            Shell.Settings.GitHub.IssueUrl = "https://github.com/acme/photos/issues/7";
            Shell.Settings.GitHub.Token = token;
            Presenter = new ThemedShellPresenter(static () => false)
            {
                NotificationMonitor = () => Shell.Frame.Monitor!,
                MonitorOfWindow = _ => Shell.Frame.Monitor!,
            };
            Shell.UseReceiptPresenter(Presenter);
            var service = new GitHubIssueImageUploadService(() => Shell.Settings,
                (_, _, _) => Task.FromResult(++_version),
                (text, _) => { Copied.Add(text); return Task.FromResult(true); },
                _ => { Opened++; return OpensBrowser; },
                (_, _, _, stop) => Attachment.Task.WaitAsync(stop),
                _ => Task.FromResult(new ClipboardImageSnapshot(Image, "")),
                NullLogger.Instance, () => _version, new HttpClient(Http));
            typeof(App).GetField("_gitHubUpload", Flags)!.SetValue(Shell.App, service);
        }

        internal Shell Shell { get; } = new();
        internal ThemedShellPresenter Presenter { get; }
        internal HeldServer Http { get; } = new();
        internal BitmapSource? Image { get; set; } = Pixel();
        internal bool OpensBrowser { get; set; } = true;
        internal int Opened { get; private set; }
        internal List<string> Copied { get; } = [];
        internal TaskCompletionSource<string?> Attachment { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal static BitmapSource Pixel()
        {
            BitmapSource pixel = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);
            pixel.Freeze();
            return pixel;
        }

        internal Task Upload() => (Task)typeof(App).GetMethod("UploadGitHubImageAsync", Flags)!.Invoke(Shell.App, null)!;

        internal IReadOnlyList<string> Texts() => [.. SelectorPinDeliveryTests.Texts(Presenter.NotificationWindowForTest!)];

        public void Dispose()
        {
            Presenter.Dispose();
            Shell.Dispose();
        }
    }

    /// <summary>A server that answers once the test says so.</summary>
    private sealed class HeldServer : HttpMessageHandler
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal int Requests { get; private set; }
        internal HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        internal void Release() => _released.SetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            await _released.Task.WaitAsync(cancellationToken);
            return new(Status) { Content = JsonContent.Create(new { id = 1234, permissions = new { push = true }, url = Url }) };
        }
    }
}
