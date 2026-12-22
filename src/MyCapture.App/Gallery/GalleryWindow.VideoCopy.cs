using System.Windows.Controls.Primitives;
using Microsoft.Extensions.Logging;
using MyCapture.App.Editing;
using MyCapture.App.Themes;
using MyCapture.Core.Queue;

namespace MyCapture.App.Gallery;

/// <summary>
/// Copying a recording puts its MP4 on the clipboard as a file, as Explorer does, so it pastes into a folder,
/// a message or a comment. The file is the one dragging the card gives.
/// </summary>
internal sealed partial class GalleryWindow
{
    private sealed record FileCopy(int Request, Guid[] Captures);

    private FileCopy? _copyingFiles;

    /// <summary>
    /// Copies the files of the captures a command given on <paramref name="tile"/> works on. Each is a copy with a
    /// name of its own, kept as long as a dragged-out one, so pasting still works after the recording is edited or
    /// deleted. The newest copy asked for wins, whether it is an image or files.
    /// </summary>
    /// <param name="source">The button that shows the result, or null for the status line.</param>
    private async Task CopyFilesAsync(GalleryItemViewModel tile, object? source)
    {
        Guid[] captures = CommandTargets(tile).Select(target => target.Id).ToArray();
        // Ctrl+C held down, or pressed again while a long recording is copied, asks for what is already coming.
        if (_copyingFiles is { } running && running.Request == _copyRequests && running.Captures.SequenceEqual(captures)) return;
        if (!captures.All(EnsureRecordReady)) return;
        CaptureRecord[] records = captures.Select(id => _controller.Find(id)).OfType<CaptureRecord>().ToArray();
        if (records.Length == 0) return;

        var copy = new FileCopy(++_copyRequests, captures);
        _copyingFiles = copy;
        string copying = UiText.Get("Library.File.Copying");
        ShowStatus(copying);
        var files = new List<string>(records.Length);
        bool copied = false;
        string failure = UiText.Get("Text_75425A6D9BE8");
        try
        {
            foreach (CaptureRecord record in records)
            {
                files.Add(await _dragExport.PrepareOpenWithAsync(record));
                if (copy.Request != _copyRequests) break;
            }

            if (copy.Request == _copyRequests) copied = await ClipboardImageService.CopyFilesAsync(files);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _log.LogWarning(error, "Could not prepare the files of {Count} captures to copy", records.Length);
            failure = UiText.Get("Library.File.CopyFailed");
        }

        if (!copied) _ = Task.Run(() => files.ForEach(file => GalleryExportFiles.RemoveCopyBestEffort(file)));
        if (ReferenceEquals(_copyingFiles, copy)) _copyingFiles = null;
        if (copy.Request != _copyRequests)
        {
            // The newer copy reports its own result; only the line about this one has to go.
            if (_copyingFiles is null && KoreanWordWrap.Strip(LibraryActionStatus.Text) == copying) ShowStatus(string.Empty);
        }
        else if (!copied) ShowStatus(failure);
        else if (source is ButtonBase button && GalleryCopyFeedback.Confirm(button)) ShowStatus(string.Empty);
        else ShowStatus(UiText.Format("Library.File.Copied", files.Count));
    }
}
