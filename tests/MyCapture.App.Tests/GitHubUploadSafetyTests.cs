using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.GitHub;
using MyCapture.Core.Settings;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class GitHubUploadSafetyTests
{
    private const string Issue = "https://github.com/acme/photos/issues/7";
    [Fact]
    public void ImportedSettingsCannotRedirectAnExistingToken()
    {
        var imported = new AppSettings();
        var current = new AppSettings();
        current.GitHub.IssueUrl = Issue;
        current.GitHub.Token = "test-only";
        imported.GitHub.IssueUrl = "https://enterprise.example.org/other/repo/issues/42";
        MyCapture.App.Settings.SettingsWindow.PreserveUploadTarget(imported, current);
        Assert.Equal(Issue, imported.GitHub.IssueUrl);
        Assert.Equal(current.GitHub.Token, imported.GitHub.Token);
    }

    private const string Asset = "36e444a2-e629-4e04-b737-ea44dd5c0bd9";
    private const string Url = "https://github.com/user-attachments/assets/" + Asset;

    [Theory]
    [InlineData("foreground")]
    [InlineData("clipboard")]
    [InlineData("timeout")]
    [InlineData("cancelled")]
    [InlineData("address")]
    [InlineData("editor")]
    [InlineData("modifier")]
    [InlineData("none")]
    public void SlowProviderQueriesCannotAuthorizeAStalePaste(string changed)
    {
        int calls = 0;
        bool stillCurrent = true;
        bool sent = GitHubCommentUploadAutomation.TryPaste(() => stillCurrent,
            () => changed != "address", () =>
            {
                if (changed is "foreground" or "clipboard" or "timeout" or "cancelled") stillCurrent = false;
                return changed != "editor";
            }, () => changed == "modifier", () => { calls++; return true; });
        Assert.Equal(changed == "none", sent);
        Assert.Equal(sent ? 1 : 0, calls);
    }

    [Theory]
    [InlineData("read", false)]
    [InlineData("policy", false)]
    [InlineData("upload", false)]
    [InlineData("copy", false)]
    [InlineData("none", true)]
    [InlineData("none", false)]
    public async Task BothRoutesShareOneSnapshotAndProtectLaterCopies(string replace, bool success)
    {
        var settings = new AppSettings { GitHub = new GitHubSettings { IssueUrl = Issue, Token = "fixture" } };
        var image = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);
        image.Freeze();
        uint version = 21;
        int reads = 0, opens = 0, writes = 0;
        BitmapSource? posted = null;
        uint? commit = null, paste = null;
        using var client = new HttpClient(new Handler(request =>
        {
            bool policy = request.Headers.Authorization is not null;
            if (replace == (policy ? "policy" : "upload")) version++;
            if (!success && replace != "upload") return new(HttpStatusCode.Unauthorized);
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { upload_url = "https://uploads.github.com/signed", asset_id = Asset }),
            };
        }));
        var service = new GitHubIssueImageUploadService(() => settings, (bitmap, _, expected) =>
        {
            posted = bitmap;
            if (replace == "copy") version++;
            if (version != expected) return Task.FromResult(0u);
            writes++;
            return Task.FromResult(++version);
        }, (_, expected) =>
        {
            commit = expected;
            if (version != expected) return Task.FromResult(false);
            writes++;
            return Task.FromResult(true);
        }, url => { opens++; return url == Issue; },
        (_, expected, _, _) => { paste = expected; return Task.FromResult<string?>(Url); },
        _ =>
        {
            reads++;
            if (replace == "read") version++;
            settings.GitHub.IssueUrl = "https://elsewhere.test/a/b/issues/2";
            return Task.FromResult(new ClipboardImageSnapshot(image, ""));
        }, NullLogger.Instance, () => version, client);

        var result = await service.UploadClipboardImageAsync();
        Assert.Equal(1, reads);
        Assert.Equal(replace == "none" ? GitHubIssueImageUploadStatus.CopiedUrl : GitHubIssueImageUploadStatus.Failed, result.Status);
        Assert.Equal(replace == "none" ? success ? 1 : 2 : 0, writes);
        Assert.Equal(replace == "none" && !success ? 1 : 0, opens);
        if (opens > 0)
        {
            Assert.Same(image, posted);
            Assert.Equal(22u, paste);
            Assert.Equal(22u, commit);
        }
        else if (replace == "upload" || success) Assert.Equal(21u, commit);
        if (replace is "read" or "policy" or "upload") Assert.Null(posted);
    }

    [Fact]
    public async Task NativeGateRejectsStaleImageUnderTheRecordingClipboardOverride()
    {
        Assert.True(ClipboardWriter.IsTestOverrideInstalled);
        var image = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);
        image.Freeze();
        ClipboardWriter.SetText("first");
        uint version = ClipboardWriter.GetVersion();
        ClipboardWriter.SetText("newer");
        var newer = RecordingClipboard.LastWrite;
        Assert.Equal(0u, await GitHubClipboardCommit.CopyImageAsync(image, null, version));
        Assert.Same(newer, RecordingClipboard.LastWrite);
        version = ClipboardWriter.GetVersion();
        Assert.NotEqual(0u, await GitHubClipboardCommit.CopyImageAsync(image, null, version));
        Assert.Contains("PNG", RecordingClipboard.LastWrite!.Formats.Keys);
    }

    [Theory]
    [InlineData("https://elsewhere.test")]
    [InlineData("https://github.com:8443")]
    [InlineData("https://someone@github.com")]
    public async Task ALookalikeAttachmentNeverReplacesTheClipboard(string host)
    {
        int commits = 0;
        var image = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);
        image.Freeze();
        var service = new GitHubIssueImageUploadService(() => new AppSettings(), (_, _, v) => Task.FromResult(v),
            (_, _) => { commits++; return Task.FromResult(true); }, _ => true,
            (_, _, _, _) => Task.FromResult<string?>(host + "/user-attachments/assets/" + Asset),
            _ => Task.FromResult(new ClipboardImageSnapshot(image, "")), NullLogger.Instance, () => 45);
        Assert.Equal(GitHubIssueImageUploadStatus.Failed, (await service.UploadClipboardImageAsync()).Status);
        Assert.Equal(0, commits);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
