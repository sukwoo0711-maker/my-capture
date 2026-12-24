using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using MyCapture.App.Editing;
using MyCapture.App.Threading;
using MyCapture.Core.Diagnostics;
using MyCapture.Core.Pin;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Platform.Imaging;

namespace MyCapture.App.Pinning;

internal enum PinSaveMode
{
    SaveAs,
    QuickSave,
}

internal enum PinSaveStatus
{
    Saved,
    Cancelled,
    Failed,
}

/// <param name="Path">The saved file, or for a failure the file or folder the save used.</param>
/// <param name="Error">The failure, so the dialog can say what to do (full disk, file in use).</param>
internal readonly record struct PinSaveResult(
    PinSaveStatus Status,
    string? Path = null,
    string? ErrorMessage = null,
    Exception? Error = null);

internal sealed class PinSaveRequestedEventArgs(PinSaveMode mode, BitmapSource image, string sourcePageUrl = "") : EventArgs
{
    internal PinSaveMode Mode { get; } = mode;

    internal BitmapSource Image { get; } = image;

    internal string SourcePageUrl { get; } = sourcePageUrl;
}

/// <summary>A pin image copy request: the frozen image plus the page it came from.</summary>
/// <param name="Formatted">The look of <paramref name="OriginalText"/> in a pin that shows it with its formatting.</param>
internal readonly record struct PinImageCopyRequest(BitmapSource Image, string SourcePageUrl, string? OriginalText = null, PinRichDocument? Formatted = null);

/// <summary>
/// Resolves pin export names and writes the frozen source image away from the UI thread.
/// </summary>
/// <remarks>
/// The native save dialog remains on the owning pin's STA thread. PNG encoding and disk I/O
/// then run in the background because a tall scrolling capture can otherwise make every WPF
/// window appear frozen. The source is cloned and frozen before dispatch, so closing the pin
/// during a save cannot invalidate the export.
/// </remarks>
internal sealed class PinImageSaveService
{
    private readonly Func<AppSettings> _settings;
    private readonly ImageExportLocation _exportLocation;
    private readonly ILogger<PinImageSaveService> _log;
    private readonly Action<ImageExportOptions> _rememberExportOptions;
    private readonly Action<string, ImageExportOptions>? _rememberSavedExport;

    internal PinImageSaveService(
        Func<AppSettings> settings,
        Func<AppPaths> paths,
        ILogger<PinImageSaveService> log,
        Action<ImageExportOptions>? rememberExportOptions = null,
        ImageExportLocation? exportLocation = null,
        Action<string, ImageExportOptions>? rememberSavedExport = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        ArgumentNullException.ThrowIfNull(paths);
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _rememberExportOptions = rememberExportOptions ?? (options => _settings().Export.LastImageExport = options);
        _exportLocation = exportLocation ?? new ImageExportLocation(settings, paths, log);
        _rememberSavedExport = rememberSavedExport;
    }

    /// <summary>
    /// Optional dialog seam. The arguments are owner and suggested path; <see langword="null"/>
    /// means the user cancelled.
    /// </summary>
    internal Func<Window?, string, string?>? SaveAsPrompt { get; set; }

    /// <param name="ownerHandle">The native window that owns the dialogs when there is no WPF owner (a native-hosted pin).</param>
    internal async Task<PinSaveResult> SaveAsAsync(BitmapSource image, Window? owner, string sourcePageUrl = "", IntPtr ownerHandle = default)
    {
        ArgumentNullException.ThrowIfNull(image);

        // Serialize suggestion/dialog/write as one transaction. If two pins target the same
        // name, the second dialog observes the first completed file and shows its normal
        // overwrite confirmation instead of silently replacing a just-created export.
        return await ImageExportTransaction.RunAsync(async () =>
        {
            string suggested;
            string? chosen;
            ImageExportOptions options = _settings().Export.LastImageExport;
            try
            {
                suggested = BuildSuggestedPath();
                if (SaveAsPrompt is null)
                {
                    ImageExportOptions? selected = ImageExportOptionsPanel.ShowCopyOptions(owner, options, ownerHandle);
                    if (selected is null) return new PinSaveResult(PinSaveStatus.Cancelled);
                    options = selected;
                }
                chosen = SaveAsPrompt is null
                    ? ShowSaveDialog(owner, suggested, ownerHandle)
                    : SaveAsPrompt(owner, suggested);
            }
            catch (Exception ex) when (IsExpectedSaveFailure(ex))
            {
                _log.LogWarning(ex, "Could not prepare pinned-image Save As");
                return new PinSaveResult(PinSaveStatus.Failed, ErrorMessage: ex.Message, Error: ex);
            }

            if (chosen is null)
            {
                _log.LogInformation("Pinned-image Save As cancelled");
                return new PinSaveResult(PinSaveStatus.Cancelled);
            }

            if (!HasPngExtension(chosen))
            {
string message = UiText.Get("Text_932DB1A4ED7F");
                _log.LogWarning("Rejected pinned-image export with a non-PNG extension: {Path}", LogText.SingleLine(chosen));
                return new PinSaveResult(PinSaveStatus.Failed, ErrorMessage: message);
            }

            PinSaveResult result = await SaveToPathAsync(image, chosen, sourcePageUrl, options);
            if (result.Status == PinSaveStatus.Saved)
            {
                if (_rememberSavedExport is not null) _rememberSavedExport(chosen, options);
                else
                {
                    _exportLocation.RememberSavedPath(chosen);
                    _rememberExportOptions(options);
                }
            }
            return result;
        });
    }

    internal async Task<PinSaveResult> QuickSaveAsync(BitmapSource image, string sourcePageUrl = "")
    {
        ArgumentNullException.ThrowIfNull(image);
        return await ImageExportTransaction.RunAsync(async () =>
        {
            string? directory = null;
            try
            {
                AppSettings settings = _settings();
                string target = _exportLocation.QuickSaveDirectory;
                directory = target;
                string stem = QuickSaveNaming.BuildStem(
                    settings.Export.FileNamePattern,
                    DateTimeOffset.Now);
                BitmapSource frozen = Freeze(image);
                (string path, long bytes) = await Task.Run(() =>
                {
                    byte[] encoded = ImageCodec.EncodePng(frozen, sourcePageUrl);
                    string savedPath = QuickSaveNaming.WriteCollisionFreeExport(
                        target,
                        stem,
                        ".png",
                        encoded);
                    return (savedPath, (long)encoded.Length);
                });

                _log.LogInformation("Quick-saved pinned image ({Bytes} bytes) to {Path}", bytes, LogText.SingleLine(path));
                return new PinSaveResult(PinSaveStatus.Saved, path);
            }
            catch (Exception ex) when (IsExpectedSaveFailure(ex))
            {
                _log.LogWarning(ex, "Could not prepare pinned-image quick save");
                return new PinSaveResult(PinSaveStatus.Failed, directory, ex.Message, ex);
            }
        });
    }

    private async Task<PinSaveResult> SaveToPathAsync(BitmapSource image, string path, string sourcePageUrl, ImageExportOptions options)
    {
        BitmapSource frozen = Freeze(image);

        try
        {
            long bytes = await StaThreadTask.RunAsync(() =>
            {
                byte[] encoded = ImageExportEncoder.EncodePngCopy(frozen, options, sourcePageUrl);
                AtomicFile.WriteExportBytes(path, encoded);
                return encoded.LongLength;
            }, "MyCapture image export")
                .ConfigureAwait(false);
            _log.LogInformation("Saved pinned image ({Bytes} bytes) to {Path}", bytes, LogText.SingleLine(path));
            return new PinSaveResult(PinSaveStatus.Saved, path);
        }
        catch (Exception ex) when (IsExpectedSaveFailure(ex))
        {
            _log.LogWarning(ex, "Could not save pinned image to {Path}", LogText.SingleLine(path));
            return new PinSaveResult(PinSaveStatus.Failed, path, ex.Message, ex);
        }
    }

    private string BuildSuggestedPath()
    {
        AppSettings settings = _settings();
        string directory = _exportLocation.SaveAsDirectory;
        string stem = QuickSaveNaming.BuildStem(
            settings.Export.FileNamePattern,
            DateTimeOffset.Now);
        return QuickSaveNaming.ResolvePath(directory, stem, ".png");
    }

    private static string? ShowSaveDialog(Window? owner, string suggested, IntPtr ownerHandle)
    {
        string? directory = Path.GetDirectoryName(suggested);
        var dialog = new SaveFileDialog
        {
            Title = UiText.Get("Text_A97A3B71F038"),
            Filter = UiText.Get("Text_FA2ADD387F12"),
            DefaultExt = ".png",
            AddExtension = true,
            OverwritePrompt = true,
            ValidateNames = true,
            InitialDirectory = directory is not null && Directory.Exists(directory) ? directory : null,
            FileName = Path.GetFileName(suggested),
        };

        dialog.FileOk += (_, e) =>
        {
            if (HasPngExtension(dialog.FileName))
            {
                return;
            }

            e.Cancel = true;
            _ = owner is null
                ? MyCapture.App.Themes.ThemedDialog.Show(
                    null,
                    UiText.Get("Text_932DB1A4ED7F"),
                    UiText.Get("Text_A97A3B71F038"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information,
                    ownerHandle: ownerHandle)
                : MyCapture.App.Themes.ThemedDialog.Show(
                    owner,
                    UiText.Get("Text_932DB1A4ED7F"),
                    UiText.Get("Text_A97A3B71F038"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
        };

        // Without a WPF owner the common dialog takes the thread's active window as its owner;
        // a native pin that asks for the dialog is made that window first.
        if (owner is null && ownerHandle != IntPtr.Zero) _ = NativePinWindowInterop.SetActiveWindow(ownerHandle);
        bool? accepted = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
        return accepted == true ? dialog.FileName : null;
    }

    private static bool HasPngExtension(string path)
    {
        try
        {
            return string.Equals(
                Path.GetExtension(path),
                ".png",
                StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool IsExpectedSaveFailure(Exception ex) =>
        ex is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException;

    private static BitmapSource Freeze(BitmapSource image)
    {
        if (image.IsFrozen)
        {
            return image;
        }

        BitmapSource copy = image.Clone();
        copy.Freeze();
        return copy;
    }
}
