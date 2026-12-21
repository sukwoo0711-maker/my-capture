using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using MyCapture.Core.GitHub;
using MyCapture.Core.Settings;
using MyCapture.Platform.Imaging;

namespace MyCapture.App.GitHub;

internal sealed record GitHubTokenUploadResult(bool Success, string? Url = null, string? Error = null);

/// <summary>
/// Uploads a PNG to the configured GitHub issue through the REST API using a user-supplied
/// personal access token. This bypasses the browser automation entirely: no window opens,
/// no focus is taken, and no clipboard round-trip is needed.
/// </summary>
/// <remarks>
/// The token is stored by the user in the settings file on their own machine and sent only
/// to the API host derived from the configured issue URL (api.github.com, or the enterprise
/// server's <c>/api/v3</c>). Scopes: the token needs <c>repo</c> (private issues) or
/// <c>public_repo</c> (public issues). Note that the user-attachments upload API is
/// currently served by github.com only; when an enterprise server refuses it the caller
/// falls back to the browser flow.
/// </remarks>
internal sealed class GitHubTokenUploadService
{
    private readonly Func<AppSettings> _settings;
    private readonly ILogger _log;
    private readonly HttpClient _client;
    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        // Never forward a bearer credential or replay a signed PNG POST on redirect.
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

    internal static bool AcceptsUploadTarget(GitHubIssueTarget target, Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.OriginalString.Contains('\\')) return false;
        if (string.Equals(uri.IdnHost, new Uri(target.AssetUrlBase).IdnHost, StringComparison.OrdinalIgnoreCase)) return true;
        // Private deployments use their configured server. Never trust a generic S3 bucket,
        // arbitrary sibling domains, or a suffix match on a shared hosting domain.
        return target.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            && uri.IdnHost is "uploads.github.com" or "github-cloud.s3.amazonaws.com"
                or "github-production-user-asset-6210df.s3.amazonaws.com"
                or "github-production-user-asset-6210df.s3.us-east-1.amazonaws.com";
    }

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.UserAgent.ParseAdd("MyCapture");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return _client.SendAsync(request, cancellationToken);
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

        string token = settings.GitHub.Token.Trim();
        byte[] png = image.IsFrozen
            ? await Task.Run(() => ImageCodec.EncodePng(image, sourcePageUrl), cancellationToken)
            : ImageCodec.EncodePng(image, sourcePageUrl);
        if (png.Length == 0)
        {
            return new GitHubTokenUploadResult(false, Error: "encode-failed");
        }

        try
        {

            // 1) Request a user-attachments upload policy (GitHub Images API). The token is
            //    set per request: the signed upload URL in step 2 lives on a different host
            //    and must not carry the Authorization header.
            string fileName = $"mycapture-{DateTime.Now:yyyyMMdd-HHmmss}.png";
            using var policyRequest = new HttpRequestMessage(HttpMethod.Post, $"{target.ApiBase}/upload/policies")
            {
                Content = JsonContent.Create(new
                {
                    name = fileName,
                    size = png.Length,
                    content_type = "image/png",
                }),
            };
            policyRequest.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer", token);
            using HttpResponseMessage policyResponse = await SendAsync(policyRequest, cancellationToken);
            if (!policyResponse.IsSuccessStatusCode)
            {
                _log.LogWarning("GitHub upload policy failed {Status}", policyResponse.StatusCode);
                if ((int)policyResponse.StatusCode is >= 300 and < 400)
                    return new(false, Error: "unsafe-destination");
                return new GitHubTokenUploadResult(false, Error: $"policy-{(int)policyResponse.StatusCode}");
            }

            using System.Text.Json.JsonDocument policy = System.Text.Json.JsonDocument.Parse(
                await policyResponse.Content.ReadAsStringAsync(cancellationToken));
            string uploadUrl = policy.RootElement.GetProperty("upload_url").GetString() ?? string.Empty;
            string assetId = policy.RootElement.GetProperty("asset_id").GetString() ?? string.Empty;
            if (!Uri.TryCreate(uploadUrl, UriKind.Absolute, out var destination) || !AcceptsUploadTarget(target, destination))
                return new(false, Error: "unsafe-destination");
            if (!Guid.TryParseExact(assetId, "D", out var asset))
            {
                return new GitHubTokenUploadResult(false, Error: "policy-missing-fields");
            }

            // 2) Upload the bytes to the signed URL. No Authorization header here: the
            //    URL is pre-signed, and client default headers are not merged (the token
            //    was set on the policy request only).
            using var uploadRequest = new HttpRequestMessage(HttpMethod.Post, destination)
            {
                Content = new ByteArrayContent(png),
            };
            uploadRequest.Content.Headers.Add("Content-Type", "image/png");
            using HttpResponseMessage uploadResponse = await SendAsync(uploadRequest, cancellationToken);
            if (!uploadResponse.IsSuccessStatusCode)
            {
                _log.LogWarning("GitHub upload failed {Status}", uploadResponse.StatusCode);
                if ((int)uploadResponse.StatusCode is >= 300 and < 400)
                    return new(false, Error: "unsafe-destination");
                return new GitHubTokenUploadResult(false, Error: $"upload-{(int)uploadResponse.StatusCode}");
            }

            string url = $"{target.AssetUrlBase}{asset:D}";
            _log.LogInformation("Uploaded GitHub attachment");
            return new GitHubTokenUploadResult(true, Url: url);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Signed URLs and response bodies can contain credentials.
            _log.LogWarning("Token upload failed ({Type})", ex.GetType().Name);
            return new GitHubTokenUploadResult(false, Error: "upload-failed");
        }
    }
}
