using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using MyCapture.Core.GitHub;
using MyCapture.Core.Settings;
using MyCapture.Platform.Imaging;

namespace MyCapture.App.GitHub;

internal sealed record GitHubTokenUploadResult(bool Success, string? Url = null, string? Error = null);

/// <summary>
/// Uploads a PNG as an attachment of the configured github.com repository using a user-supplied
/// personal access token. This bypasses the browser automation entirely: no window opens,
/// no focus is taken, and no clipboard round-trip is needed.
/// </summary>
/// <remarks>
/// The requests are the ones GitHub CLI 2.99 makes for <c>gh issue comment --attach</c>: the
/// repository's numeric id and the token's write access from api.github.com, then the bytes to
/// uploads.github.com. The token is stored by the user in the settings file on their own machine
/// and is sent only to those two hosts. GitHub takes a classic token with the <c>repo</c> scope
/// (<c>public_repo</c> is enough for a public repository) and images up to 10 MB. An enterprise
/// server has no such upload, so its issues use the browser flow.
/// </remarks>
internal sealed class GitHubTokenUploadService
{
    /// <summary>The token cannot write to the repository, or cannot see it.</summary>
    internal const string NoWriteAccess = "no-write-access";

    /// <summary>The PNG is over GitHub's limit for an image, which the browser flow has as well.</summary>
    internal const string TooLarge = "too-large";

    /// <summary>An answer led somewhere this upload does not go.</summary>
    internal const string UnsafeDestination = "unsafe-destination";

    internal const int MaximumImageBytes = 10 * 1024 * 1024;

    private const string UploadAddress = "https://uploads.github.com/user-attachments/assets";

    private readonly Func<AppSettings> _settings;
    private readonly ILogger _log;
    private readonly HttpClient _client;
    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        // Never forward a credential or replay a PNG POST on redirect.
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    });

    internal GitHubTokenUploadService(Func<AppSettings> settings, ILogger log, HttpClient? client = null)
    {
        _settings = settings;
        _log = log;
        _client = client ?? SharedClient;
    }

    /// <summary>Whether a token can upload to the issue's repository at all: only github.com takes one.</summary>
    internal static bool Supports(string issueUrl) =>
        GitHubIssueImageUrl.TryParseTarget(issueUrl, out GitHubIssueTarget target) && IsGitHub(target);

    private static bool IsGitHub(GitHubIssueTarget target) => target.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase);

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, Uri address, string token, HttpContent? content, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, address) { Content = content };
        request.Headers.UserAgent.ParseAdd("MyCapture");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("token", token);
        return await _client.SendAsync(request, cancellationToken);
    }

    private async Task<HttpResponseMessage> GetRepositoryAsync(GitHubIssueTarget target, string token, CancellationToken cancellationToken)
    {
        var address = new Uri($"{target.ApiBase}/repos/{Uri.EscapeDataString(target.Owner)}/{Uri.EscapeDataString(target.Repo)}");
        HttpResponseMessage response = await SendAsync(HttpMethod.Get, address, token, null, cancellationToken);
        // A renamed repository answers with its new address on the same host. The token follows it
        // there once, and never to another host.
        if ((int)response.StatusCode is not (301 or 302 or 307 or 308) || response.Headers.Location is not { } location
            || !Uri.TryCreate(address, location, out Uri? moved) || moved.Scheme != Uri.UriSchemeHttps
            || !moved.IsDefaultPort || moved.UserInfo.Length != 0 || moved.IdnHost != address.IdnHost)
            return response;
        response.Dispose();
        return await SendAsync(HttpMethod.Get, moved, token, null, cancellationToken);
    }

    internal async Task<GitHubTokenUploadResult> UploadAsync(
        BitmapSource image,
        string? sourcePageUrl = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);

        AppSettings settings = _settings();
        if (string.IsNullOrWhiteSpace(settings.GitHub.Token))
        {
            return new GitHubTokenUploadResult(false, Error: "no-token");
        }

        if (!GitHubIssueImageUrl.TryParseTarget(settings.GitHub.IssueUrl, out GitHubIssueTarget target))
        {
            return new GitHubTokenUploadResult(false, Error: "invalid-url");
        }

        if (!IsGitHub(target))
        {
            return new GitHubTokenUploadResult(false, Error: "unsupported-host");
        }

        string token = settings.GitHub.Token.Trim();
        byte[] png = image.IsFrozen
            ? await Task.Run(() => ImageCodec.EncodePng(image, sourcePageUrl), cancellationToken)
            : ImageCodec.EncodePng(image, sourcePageUrl);
        if (png.Length == 0)
        {
            return new GitHubTokenUploadResult(false, Error: "encode-failed");
        }

        if (png.Length > MaximumImageBytes)
        {
            return new GitHubTokenUploadResult(false, Error: TooLarge);
        }

        try
        {
            // 1) An upload names its repository by number, and only a token that can write there may
            //    attach files. Asking first keeps the image here when it would be refused.
            using HttpResponseMessage found = await GetRepositoryAsync(target, token, cancellationToken);
            if (!found.IsSuccessStatusCode)
            {
                _log.LogWarning("GitHub repository lookup failed {Status}", found.StatusCode);
                return Refused("repository", found);
            }

            using JsonDocument repository = JsonDocument.Parse(await found.Content.ReadAsStringAsync(cancellationToken));
            if (repository.RootElement.TryGetProperty("permissions", out JsonElement permissions)
                && permissions.TryGetProperty("push", out JsonElement push) && push.ValueKind == JsonValueKind.False)
            {
                _log.LogWarning("The GitHub token cannot write to the configured repository");
                return new GitHubTokenUploadResult(false, Error: NoWriteAccess);
            }

            long repositoryId = repository.RootElement.GetProperty("id").GetInt64();

            // 2) Send the bytes once. GitHub cannot delete an accepted attachment, so a failure is
            //    reported instead of being retried.
            string fileName = $"mycapture-{DateTime.Now:yyyyMMdd-HHmmss}.png";
            var upload = new Uri($"{UploadAddress}?name={fileName}&content_type=image%2Fpng&repository_id={repositoryId}");
            var bytes = new ByteArrayContent(png);
            bytes.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using HttpResponseMessage uploaded = await SendAsync(HttpMethod.Post, upload, token, bytes, cancellationToken);
            if (!uploaded.IsSuccessStatusCode)
            {
                _log.LogWarning("GitHub upload failed {Status}", uploaded.StatusCode);
                return Refused("upload", uploaded);
            }

            using JsonDocument asset = JsonDocument.Parse(await uploaded.Content.ReadAsStringAsync(cancellationToken));
            if (!GitHubIssueImageUrl.TryExtractAttachmentUrl(
                    asset.RootElement.GetProperty("url").GetString(), target.Host, out string url))
                return new GitHubTokenUploadResult(false, Error: UnsafeDestination);

            _log.LogInformation("Uploaded GitHub attachment");
            return new GitHubTokenUploadResult(true, Url: url);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Response bodies can name private repositories.
            _log.LogWarning("Token upload failed ({Type})", ex.GetType().Name);
            return new GitHubTokenUploadResult(false, Error: "upload-failed");
        }
    }

    private static GitHubTokenUploadResult Refused(string step, HttpResponseMessage response) =>
        new(false, Error: (int)response.StatusCode switch
        {
            >= 300 and < 400 => UnsafeDestination,
            // GitHub answers "not found" for a repository the token may not see or write to.
            404 => NoWriteAccess,
            413 => TooLarge,
            var status => $"{step}-{status}",
        });
}
