using System.IO;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using MyCapture.Core.Queue;
using MyCapture.Platform.Display;
using MyCapture.Platform.Imaging;
using MyCapture.Platform.Shell;

namespace MyCapture.App;

/// <summary>
/// The tray menu's last capture card: the capture card that was closed too early, shown again.
/// </summary>
public partial class App
{
    // The last still capture, or the newest image already in the library until one is taken. Once deleted
    // it leaves the command unavailable: an older capture is not the one the user asks for.
    private Guid? _lastCapture;

    /// <summary>Test hook: where a card shown again appears, instead of the pointer's monitor.</summary>
    internal MonitorInfo? CardMonitorForTest { get; set; }

    internal CaptureRecord? FindLastCapture()
    {
        if (_queue is not { } queue) return null;
        _lastCapture ??= queue.Records.Where(record => record.IsImage).MaxBy(record => record.CreatedAt)?.Id;
        return _lastCapture is { } id ? queue.Find(id) : null;
    }

    internal Task ShowLastCaptureCardAsync() =>
        FindLastCapture() is { } record ? ShowSavedCaptureCardAsync(record) : Task.CompletedTask;

    /// <summary>Shows the card of a capture already in the library, on the pointer's monitor.</summary>
    private async Task ShowSavedCaptureCardAsync(CaptureRecord record)
    {
        // The card of a capture still being saved is on screen, or about to be.
        if (_queue is not { } queue || IsQuickAccessFirstAnsweringCapture()) return;
        int turn = _captureTurn;
        try
        {
            MonitorInfo monitor = CardMonitorForTest ?? MonitorEnumerator.GetFromCursor();
            using IDisposable lease = queue.AcquireEvictionLease(record.Id);
            BitmapSource image = await Task.Run(() => ImageCodec.TryLoad(queue.GetFilePath(record, CaptureFileNames.Rendered))
                ?? throw new IOException("The rendered capture is unavailable."));
            // A capture taken while the file was read has the corner.
            if (turn != _captureTurn) return;
            _latestReceipt = record.Id;
            ShowQuickAccess(record, image, monitor, copied: null, preserveEditor: true);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _log?.LogWarning(error, "Could not show the last capture again");
            ShowCommandNotice(UiText.Get("Tray_LastCaptureCard"), UiText.Get("Tray_LastCaptureFailed"), TrayBalloonKind.Warning);
        }
    }
}
