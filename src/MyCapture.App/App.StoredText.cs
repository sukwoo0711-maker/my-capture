using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MyCapture.App.Settings;
using MyCapture.Core.Settings;

namespace MyCapture.App;

/// <summary>
/// Follows the choice to keep recognised text with captures, and deletes what is kept on request. In a large
/// library that takes a while, so an exit leaves the rest to the next launch.
/// </summary>
public partial class App
{
    /// <summary>How long an exit waits for the deletion. A usual library is done by then.</summary>
    internal static TimeSpan StoredTextExitLimit { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Completes with the running deletion, whatever its outcome; the settings window reports a failure.</summary>
    private Task _storedTextDeletion = Task.CompletedTask;

    /// <summary>Ends the running deletion after the captures it is writing.</summary>
    private CancellationTokenSource? _storedTextStop;
    private bool _storedTextLeftForNextLaunch;

    private void ConfigureStoredText(SettingsWindow window)
    {
        window.IsDeletingStoredText = () => !_storedTextDeletion.IsCompleted;
        window.StoredTextCount = () => _queue?.CountStoredText() ?? 0;
        window.DeleteStoredText = DeleteStoredText;
        bool storedText = _settings!.Ocr.CacheResults;
        window.Applied += (_, _) =>
        {
            bool storesText = _settings!.Ocr.CacheResults;
            if (storesText == storedText) return;
            storedText = storesText;
            if (storesText)
            {
                // Text recognised from now on belongs to the new choice, not to the deletion.
                _storedTextStop?.Cancel();
                RequestAutomaticIndexing();
            }
            else _automaticIndexer?.StopPass();
            // The library offers to index what is missing only while text is kept.
            _galleryWindow?.RefreshFromQueue();
        };
    }

    private Task DeleteStoredText(CancellationToken cancellationToken)
    {
        Task deletion = DeleteStoredTextAsync(cancellationToken);
        _storedTextDeletion = Task.WhenAny(deletion);
        return deletion;
    }

    private async Task DeleteStoredTextAsync(CancellationToken cancellationToken)
    {
        if (_queue is null) return;
        using var stop = _storedTextStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _storedTextLeftForNextLaunch = false;
        // First, so that a process that ends in the middle leaves the rest to the next launch as well.
        MarkStoredTextDeletion(pending: true);
        try
        {
            await _queue.DeleteStoredTextAsync(stop.Token);
            _storedTextLeftForNextLaunch = false;
        }
        finally
        {
            _storedTextStop = null;
            if (!_storedTextLeftForNextLaunch) MarkStoredTextDeletion(pending: false);
            _galleryWindow?.RefreshFromQueue();
        }
    }

    /// <summary>Nothing asks the person any more: what is not deleted within a moment waits for the next launch.</summary>
    private async Task StopStoredTextDeletionForExitAsync()
    {
        if (_storedTextStop is null) return;
        await Task.WhenAny(_storedTextDeletion, Task.Delay(StoredTextExitLimit));
        if (_storedTextStop is { } stop)
        {
            _storedTextLeftForNextLaunch = true;
            stop.Cancel();
        }
        await _storedTextDeletion;
    }

    /// <summary>Goes on with a deletion that an exit interrupted, at the next launch or when that exit was called off.</summary>
    private void ResumeStoredTextDeletion()
    {
        if (_queue is null || _settings?.Ocr is not { StoredTextDeletionPending: true } ocr || _storedTextStop is not null) return;
        // Even with no capture left to clear: the previous copy of the index may still name the last ones.
        if (ocr.CacheResults) MarkStoredTextDeletion(pending: false);
        else _ = FinishAsync(DeleteStoredText(CancellationToken.None));

        async Task FinishAsync(Task deletion)
        {
            _settingsWindow?.RefreshStoredText();
            try { await deletion; }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The settings still say how many captures keep text, and delete it.
                _log?.LogWarning(ex, "Could not delete the recognised text");
            }
            _settingsWindow?.RefreshStoredText();
        }
    }

    private void MarkStoredTextDeletion(bool pending)
    {
        if (_settings is null || _settings.Ocr.StoredTextDeletionPending == pending) return;
        _settings.Ocr.StoredTextDeletionPending = pending;
        _services?.GetRequiredService<SettingsStore>().SaveInBackground(_settings.DeepClone(),
            "Could not save that the recognised text is being deleted");
    }
}
