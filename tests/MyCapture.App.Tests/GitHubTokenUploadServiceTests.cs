using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.GitHub;
using MyCapture.Core.Settings;
using MyCapture.Platform.Imaging;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// The token upload makes the requests GitHub CLI makes for an attachment: the repository's id
/// and the token's access from api.github.com, then the PNG bytes once to uploads.github.com.
/// The answers are this file's own; nothing here reaches GitHub.
/// </summary>
public sealed class GitHubTokenUploadServiceTests
{
    private const string Issue = "https://github.com/acme/app/issues/7";
    private const string Asset = "0f1e2d3c-1111-2222-3333-444455556666";
    private const string Attachment = "https://github.com/user-attachments/assets/" + Asset;

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, string? Authorization, string? ContentType)> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((
                request.Method,
                request.RequestUri!,
                request.Headers.Authorization?.ToString(),
                request.Content?.Headers.ContentType?.MediaType));
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Json(object payload, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Moved(string location) => new(HttpStatusCode.MovedPermanently)
    {
        Headers = { Location = new Uri(location, UriKind.RelativeOrAbsolute) },
    };

    /// <summary>A repository the token can write to, and the attachment its bytes become.</summary>
    private static HttpResponseMessage Answer(HttpRequestMessage request) => request.Method == HttpMethod.Get
        ? Json(new { id = 1234L, permissions = new { push = true } })
        : Json(new { url = Attachment }, HttpStatusCode.Created);

    private static BitmapSource TinyImage()
    {
        var bitmap = new WriteableBitmap(2, 2, 96, 96, PixelFormats.Bgra32, null);
        bitmap.Freeze();
        return bitmap;
    }

    private static AppSettings Settings(string issueUrl, string token = "tok") => new()
    {
        GitHub = new GitHubSettings { IssueUrl = issueUrl, Token = token },
    };

    private static GitHubTokenUploadService CreateService(AppSettings settings, StubHandler handler) =>
        new(() => settings, NullLogger.Instance, new HttpClient(handler));

    [Theory]
    [InlineData("http://github.com/user-attachments/assets/")]
    [InlineData("https://github.com.evil.test/user-attachments/assets/")]
    [InlineData("https://github.com@evil.test/user-attachments/assets/")]
    [InlineData("https://me@github.com/user-attachments/assets/")]
    [InlineData("https://github.com:8443/user-attachments/assets/")]
    [InlineData("https://upload.example.com/user-attachments/assets/")]
    [InlineData("https://bucket.s3.amazonaws.com/user-attachments/assets/")]
    [InlineData("/user-attachments/assets/")]
    public async Task RejectsAnAttachmentAddressThatIsNotGitHubs(string address)
    {
        var handler = new StubHandler(request => request.Method == HttpMethod.Get
            ? Answer(request) : Json(new { url = address + Asset }, HttpStatusCode.Created));
        var result = await CreateService(Settings(Issue), handler).UploadAsync(TinyImage());
        Assert.False(result.Success);
        Assert.Equal("unsafe-destination", result.Error);
        Assert.Equal(["api.github.com", "uploads.github.com"], handler.Requests.Select(entry => entry.Uri.Host));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectsRedirectsToAnotherHostWithoutReplayingEitherRequest(bool lookup)
    {
        var handler = new StubHandler(request => !lookup && request.Method == HttpMethod.Get
            ? Answer(request)
            : new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
            {
                Headers = { Location = new Uri("https://elsewhere.test/replay") },
            });
        var result = await CreateService(Settings(Issue), handler).UploadAsync(TinyImage());
        Assert.False(result.Success);
        Assert.Equal("unsafe-destination", result.Error);
        Assert.Equal(lookup ? 1 : 2, handler.Requests.Count);
        Assert.DoesNotContain(handler.Requests, entry => entry.Uri.Host == "elsewhere.test");
    }

    [Theory]
    [InlineData("https://api.github.com/repositories/1234")]
    [InlineData("/repositories/1234")]
    public async Task ARenamedRepositoryIsFollowedOnGitHubsOwnHost(string location)
    {
        var handler = new StubHandler(request =>
            request.RequestUri!.AbsolutePath == "/repos/acme/app" ? Moved(location) : Answer(request));
        var result = await CreateService(Settings(Issue), handler).UploadAsync(TinyImage());
        Assert.True(result.Success, result.Error);
        Assert.Equal(["https://api.github.com/repos/acme/app", "https://api.github.com/repositories/1234"],
            handler.Requests.Take(2).Select(entry => entry.Uri.ToString()));
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task ARepositoryThatMovesAgainIsNotFollowedFurther()
    {
        var handler = new StubHandler(request => Moved("https://api.github.com/repositories/1234"));
        var result = await CreateService(Settings(Issue), handler).UploadAsync(TinyImage());
        Assert.Equal("unsafe-destination", result.Error);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("https://github.samsung.com/acme/app/issues/12")]
    [InlineData("https://github.samsung.com/acme/app/issues/new")]
    public async Task EnterpriseIssue_NeverReceivesTheToken(string issue)
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("no request expected"));
        Assert.False(GitHubTokenUploadService.Supports(issue));

        GitHubTokenUploadResult result = await CreateService(Settings(issue), handler).UploadAsync(TinyImage());

        Assert.False(result.Success);
        Assert.Equal("unsupported-host", result.Error);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("https://github.com/acme/app/issues/7")]
    [InlineData("https://github.com/acme/app/issues/new")]
    public async Task GithubComIssue_AsksForItsRepositoryAndSendsTheBytesOnce(string issue)
    {
        byte[]? sent = null;
        var handler = new StubHandler(request =>
        {
            if (request.Content is { } content) sent = content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            return Answer(request);
        });
        BitmapSource image = TinyImage();
        Assert.True(GitHubTokenUploadService.Supports(issue));

        GitHubTokenUploadResult result = await CreateService(Settings(issue, " tok "), handler).UploadAsync(image);

        Assert.True(result.Success, result.Error);
        Assert.Equal(Attachment, result.Url);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal((HttpMethod.Get, "https://api.github.com/repos/acme/app", "token tok", null),
            (handler.Requests[0].Method, handler.Requests[0].Uri.ToString(), handler.Requests[0].Authorization, handler.Requests[0].ContentType));
        Assert.Equal((HttpMethod.Post, "https://uploads.github.com/user-attachments/assets", "token tok", "application/octet-stream"),
            (handler.Requests[1].Method, handler.Requests[1].Uri.GetLeftPart(UriPartial.Path), handler.Requests[1].Authorization, handler.Requests[1].ContentType));
        Assert.Matches(@"^\?name=mycapture-\d{8}-\d{6}\.png&content_type=image%2Fpng&repository_id=1234$", handler.Requests[1].Uri.Query);
        Assert.Equal(ImageCodec.EncodePng(image), sent);
    }

    [Theory]
    [InlineData(false, HttpStatusCode.OK)]
    [InlineData(null, HttpStatusCode.NotFound)]
    public async Task ATokenThatCannotWriteToTheRepositoryKeepsTheImageHere(bool? push, HttpStatusCode status)
    {
        var handler = new StubHandler(_ => push is { } allowed
            ? Json(new { id = 1234L, permissions = new { push = allowed } }, status) : new HttpResponseMessage(status));
        var result = await CreateService(Settings(Issue), handler).UploadAsync(TinyImage());
        Assert.False(result.Success);
        Assert.Equal(GitHubTokenUploadService.NoWriteAccess, result.Error);
        Assert.Equal(HttpMethod.Get, Assert.Single(handler.Requests).Method);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, GitHubTokenUploadService.NoWriteAccess)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, GitHubTokenUploadService.TooLarge)]
    [InlineData(HttpStatusCode.Unauthorized, "upload-401")]
    [InlineData(HttpStatusCode.UnprocessableEntity, "upload-422")]
    [InlineData(HttpStatusCode.TooManyRequests, "upload-429")]
    [InlineData(HttpStatusCode.InternalServerError, "upload-500")]
    [InlineData(HttpStatusCode.Created, "upload-failed")]
    public async Task ARefusedUploadIsReportedAndNeverSentAgain(HttpStatusCode status, string error)
    {
        // A refused upload, or an accepted one whose answer names no address.
        var handler = new StubHandler(request => request.Method == HttpMethod.Get
            ? Json(new { id = 1234L }) : Json(new { message = "an answer" }, status));
        var result = await CreateService(Settings(Issue), handler).UploadAsync(TinyImage());
        Assert.False(result.Success);
        Assert.Equal(error, result.Error);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task AnImageOverTheLimitIsNeverSent()
    {
        var pixels = new byte[2000 * 1500 * 4];
        new Random(7).NextBytes(pixels);
        BitmapSource image = BitmapSource.Create(2000, 1500, 96, 96, PixelFormats.Bgra32, null, pixels, 2000 * 4);
        image.Freeze();
        Assert.True(ImageCodec.EncodePng(image).Length > GitHubTokenUploadService.MaximumImageBytes);
        var handler = new StubHandler(_ => throw new InvalidOperationException("no request expected"));

        var result = await CreateService(Settings(Issue), handler).UploadAsync(image);

        Assert.Equal(GitHubTokenUploadService.TooLarge, result.Error);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task IssueUrlThatIsNotAnIssue_IsRejectedWithoutNetwork()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("no request expected"));
        GitHubTokenUploadService service = CreateService(
            Settings("https://github.com/acme/app/pulls/12"), handler);

        GitHubTokenUploadResult result = await service.UploadAsync(TinyImage());

        Assert.False(result.Success);
        Assert.Equal("invalid-url", result.Error);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task MissingToken_ReturnsNoTokenWithoutNetwork()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("no request expected"));
        GitHubTokenUploadService service = CreateService(
            Settings("https://github.samsung.com/acme/app/issues/12", token: ""), handler);

        GitHubTokenUploadResult result = await service.UploadAsync(TinyImage());

        Assert.False(result.Success);
        Assert.Equal("no-token", result.Error);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Upload_EmbedsTheSourcePageUrlInThePngBody()
    {
        const string origin = "https://example.com/from-the-capture";
        byte[]? uploaded = null;
        var handler = new StubHandler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                uploaded = request.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            }

            return Answer(request);
        });
        GitHubTokenUploadService service = CreateService(Settings(Issue), handler);

        GitHubTokenUploadResult result = await service.UploadAsync(TinyImage(), origin);

        Assert.True(result.Success, result.Error);
        Assert.NotNull(uploaded);
        Assert.Equal(origin, PngSourceUrlMetadata.TryReadSourceUrl(uploaded!));
    }
}
