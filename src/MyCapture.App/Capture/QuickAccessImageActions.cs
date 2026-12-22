using System.IO;
using System.Windows.Media.Imaging;
using MyCapture.App.Gallery;
using MyCapture.Core.Queue;

namespace MyCapture.App.Capture;

/// <summary>All receipt outputs resolve the current edited image through one source.</summary>
/// <param name="savedCapture">
/// The capture whose saved file is the current image, or null while an open editor holds a newer one.
/// </param>
internal sealed class QuickAccessImageActions(
    Func<Task<BitmapSource>> render,
    Func<BitmapSource, Task<bool>> copy,
    Action<BitmapSource> pin,
    Func<BitmapSource, Task<bool>> save,
    string? sourceUrl = null, GalleryDragExportService? exportService = null,
    Func<CaptureRecord?>? savedCapture = null)
{
    private (string Path, object Picture)? _undropped;

    internal async Task<bool> CopyAsync() => await copy(await render());
    internal async Task PinAsync() => pin(await render());
    internal async Task<bool> SaveAsync() => await save(await render());
    internal async Task<string> ExportAsync()
    {
        // The saved file is the image already encoded, so a copy of it needs no decoding or encoding.
        if (exportService is not null && savedCapture?.Invoke() is { } record)
            return await exportService.PrepareOpenWithAsync(record);
        BitmapSource image = await render();
        return await Task.Run(() => (exportService ?? new GalleryDragExportService()).PrepareExport(image, sourceUrl));
    }

    /// <summary>
    /// Makes the file a drag carries and hands it to <paramref name="start"/>, which answers whether the
    /// drag began. A file whose drag did not begin is kept for the next drag of the same image. The
    /// program a file is dropped on may write to it, so a dropped file is never handed out again.
    /// </summary>
    internal async Task<bool> DragAsync(Func<string, bool> start)
    {
        object? picture = SavedPicture();
        string path = _undropped is { } kept && kept.Picture.Equals(picture) && await Task.Run(() => File.Exists(kept.Path))
            ? kept.Path : await ExportAsync();
        _undropped = null;
        if (start(path)) return true;
        if (picture is not null) _undropped = (path, picture);
        return false;
    }

    // Everything the exported file and its name come from.
    private object? SavedPicture() => savedCapture?.Invoke() is { } record
        ? (record.ContentRevision, record.Title, record.FolderId, record.SourcePageUrl) : null;
}
