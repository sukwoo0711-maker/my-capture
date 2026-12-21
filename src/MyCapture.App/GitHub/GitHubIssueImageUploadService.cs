using System.Diagnostics;
using System.Net.Http;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using MyCapture.Core.GitHub;
using MyCapture.Core.Settings;

namespace MyCapture.App.GitHub;

internal enum GitHubIssueImageUploadStatus
{
    CopiedUrl,
    NeedImage,
    InvalidUrl,
    Failed,
    Busy,
}

internal sealed record GitHubIssueImageUploadResult(GitHubIssueImageUploadStatus Status, string? Url = null);

/// <summary>One clipboard read: the image, and the source page URL carried by its PNG.</summary>
internal readonly record struct ClipboardImageSnapshot(BitmapSource? Image, string SourcePageUrl);

/// <summary>
/// Opens the configured GitHub issue, pastes the clipboard image into the Write box,
/// waits for a user-attachments URL, and copies that URL. A source page carried by the
/// clipboard PNG is copied on the next paragraph.
/// </summary>
internal sealed class GitHubIssueImageUploadService
{
    private readonly Func<AppSettings> _settings;
    private readonly Func<BitmapSource, string?, uint, Task<uint>> _copyImageAsync;
    private readonly HttpClient? _client;
    private readonly Func<string, uint, Task<bool>> _copyTextAsync;
    private readonly Func<string, bool> _openUrl;
    private readonly Func<string, uint, TimeSpan, CancellationToken, Task<string?>> _waitForAttachment;
    private readonly Func<uint> _clipboardVersion;
    private readonly Func<CancellationToken, Task<ClipboardImageSnapshot>> _readClipboardImage;
    private readonly ILogger _log;
    private int _inFlight;

    internal GitHubIssueImageUploadService(
        Func<AppSettings> settings,
        ILogger log)
        : this(
            settings,
            GitHubClipboardCommit.CopyImageAsync,
            GitHubClipboardCommit.CopyUrlAsync,
            OpenDefaultBrowser,
            GitHubCommentUploadAutomation.WaitAsync,
            ReadClipboardImageAsync,
            log,
            GitHubClipboardCommit.GetVersion)
    {
    }

    internal GitHubIssueImageUploadService(
        Func<AppSettings> settings,
        Func<BitmapSource, string?, uint, Task<uint>> copyImageAsync,
        Func<string, uint, Task<bool>> copyTextAsync,
        Func<string, bool> openUrl,
        Func<string, uint, TimeSpan, CancellationToken, Task<string?>> waitForAttachment,
        Func<CancellationToken, Task<ClipboardImageSnapshot>> readClipboardImage,
        ILogger log,
        Func<uint> clipboardVersion,
        HttpClient? client = null)
    {
        _client = client;
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _copyImageAsync = copyImageAsync ?? throw new ArgumentNullException(nameof(copyImageAsync));
        _copyTextAsync = copyTextAsync ?? throw new ArgumentNullException(nameof(copyTextAsync));
        _openUrl = openUrl ?? throw new ArgumentNullException(nameof(openUrl));
        _waitForAttachment = waitForAttachment ?? throw new ArgumentNullException(nameof(waitForAttachment));
        _readClipboardImage = readClipboardImage ?? throw new ArgumentNullException(nameof(readClipboardImage));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _clipboardVersion = clipboardVersion ?? throw new ArgumentNullException(nameof(clipboardVersion));
    }

    internal async Task<GitHubIssueImageUploadResult> UploadClipboardImageAsync(
        CancellationToken cancellationToken = default, Action<bool>? openingBrowser = null)
    {
        if (Interlocked.Exchange(ref _inFlight, 1) != 0)
        {
            return new GitHubIssueImageUploadResult(GitHubIssueImageUploadStatus.Busy);
        }

        try
        {
            // Pin the target, credential and image to this invocation, before the first
            // clipboard read. A token failure must never pick up a newer clipboard item.
            GitHubSettings settings = _settings().GitHub;
            string token = settings.Token;
            if (!GitHubIssueImageUrl.TryNormalize(settings.IssueUrl, out string issueUrl))
                return new(GitHubIssueImageUploadStatus.InvalidUrl);

            uint requested = _clipboardVersion();
            if (requested == 0) return new(GitHubIssueImageUploadStatus.Failed);
            ClipboardImageSnapshot snapshot = await _readClipboardImage(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (snapshot.Image is null) return new(GitHubIssueImageUploadStatus.NeedImage);
            if (_clipboardVersion() != requested) return new(GitHubIssueImageUploadStatus.Failed);

            bool useToken = !string.IsNullOrWhiteSpace(token);
            if (useToken)
            {
                var pinned = new AppSettings { GitHub = new GitHubSettings { IssueUrl = issueUrl, Token = token } };
                var uploader = new GitHubTokenUploadService(() => pinned, _log, _client);
                var uploaded = await uploader.UploadAsync(snapshot.Image, snapshot.SourcePageUrl, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (uploaded.Success && uploaded.Url is { } asset)
                    return await CommitAsync(asset, requested);
                if (uploaded.Error == "unsafe-destination" || _clipboardVersion() != requested)
                    return new(GitHubIssueImageUploadStatus.Failed);
            }

            uint clipboardVersion = await _copyImageAsync(snapshot.Image, snapshot.SourcePageUrl, requested);
            cancellationToken.ThrowIfCancellationRequested();
            if (clipboardVersion == 0 || _clipboardVersion() != clipboardVersion)
                return new(GitHubIssueImageUploadStatus.Failed);
            openingBrowser?.Invoke(useToken);
            if (!_openUrl(issueUrl))
            {
                return new GitHubIssueImageUploadResult(GitHubIssueImageUploadStatus.Failed);
            }

            string? extracted = await _waitForAttachment(issueUrl, clipboardVersion, TimeSpan.FromSeconds(60), cancellationToken);
            if (string.IsNullOrWhiteSpace(extracted)
                || !GitHubIssueImageUrl.TryExtractAttachmentUrl(extracted, out string url)
                || !Uri.TryCreate(url, UriKind.Absolute, out var attachment) || attachment.UserInfo.Length > 0
                || !attachment.IsDefaultPort || attachment.IdnHost != new Uri(issueUrl).IdnHost
                || attachment.Query.Length != 0 || attachment.Fragment.Length != 0
                || !attachment.AbsolutePath.StartsWith("/user-attachments/assets/", StringComparison.OrdinalIgnoreCase))
                return new(GitHubIssueImageUploadStatus.Failed);

            return await CommitAsync(url, clipboardVersion);

            async Task<GitHubIssueImageUploadResult> CommitAsync(string link, uint version)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!await _copyTextAsync(GitHubUploadText.Compose(link, snapshot.SourcePageUrl), version))
                    return new(GitHubIssueImageUploadStatus.Failed, link);
                _log.LogInformation("Copied GitHub attachment URL");
                return new(GitHubIssueImageUploadStatus.CopiedUrl, link);
            }
        }
        catch (OperationCanceledException)
        {
            return new GitHubIssueImageUploadResult(GitHubIssueImageUploadStatus.Failed);
        }
        catch (Exception ex)
        {
            _log.LogWarning("GitHub image URL upload failed ({Type})", ex.GetType().Name);
            return new GitHubIssueImageUploadResult(GitHubIssueImageUploadStatus.Failed);
        }
        finally
        {
            Volatile.Write(ref _inFlight, 0);
        }
    }

    private static async Task<ClipboardImageSnapshot> ReadClipboardImageAsync(CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        Pinning.ClipboardImageReader.PinReadAttempt read = await Pinning.ClipboardImageReader.ReadPinAsync();
        return new ClipboardImageSnapshot(read.Content?.Image, read.Content?.SourcePageUrl ?? string.Empty);
    }

    private static bool OpenDefaultBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

}
