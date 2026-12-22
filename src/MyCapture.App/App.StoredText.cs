using MyCapture.App.Settings;

namespace MyCapture.App;

/// <summary>Follows the choice to keep recognised text with captures, and deletes what is kept on request.</summary>
public partial class App
{
    /// <summary>Completes with the running deletion, whatever its outcome; the settings window reports a failure.</summary>
    private Task _storedTextDeletion = Task.CompletedTask;

    private void ConfigureStoredText(SettingsWindow window)
    {
        window.StoredTextCount = () => _queue?.CountStoredText() ?? 0;
        window.DeleteStoredText = cancellationToken =>
        {
            Task deletion = DeleteStoredTextAsync(cancellationToken);
            _storedTextDeletion = Task.WhenAny(deletion);
            return deletion;
        };
        bool storedText = _settings!.Ocr.CacheResults;
        window.Applied += (_, _) =>
        {
            bool storesText = _settings!.Ocr.CacheResults;
            if (storesText == storedText) return;
            storedText = storesText;
            if (storesText) RequestAutomaticIndexing();
            else _automaticIndexer?.StopPass();
            // The library offers to index what is missing only while text is kept.
            _galleryWindow?.RefreshFromQueue();
        };
    }

    private async Task DeleteStoredTextAsync(CancellationToken cancellationToken)
    {
        if (_queue is null) return;
        try { await _queue.DeleteStoredTextAsync(cancellationToken); }
        finally { _galleryWindow?.RefreshFromQueue(); }
    }
}
