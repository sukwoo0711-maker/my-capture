using System.IO;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using MyCapture.App.Capture;
using MyCapture.Core.Queue;
using MyCapture.Platform.Imaging;

namespace MyCapture.App.Gallery;

internal sealed partial class GalleryWindow
{
    public static RoutedCommand CombineCommand { get; } = new();
    internal event Action<ImageCombineResult>? ImagesCombined;

    private bool CanCombine(GalleryItemViewModel? tile) => !_imagePreparationInProgress
        && _viewModel.Selection.Count >= 2 && (tile is null || _viewModel.Selection.Contains(tile.Id))
        && _viewModel.SelectedTiles.All(item => item.IsImage);

    private async void OnCombineExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        e.Handled = true;
        if (!CanCombine(e.Parameter as GalleryItemViewModel)) return;
        await CombineSelectedAsync(images =>
        {
            var dialog = new ImageCombineDialog(UiText.Get("Combine.Action"), images) { Owner = this };
            return dialog.ShowDialog() == true ? dialog.Result : null;
        });
    }

    internal async Task CombineSelectedAsync(Func<IReadOnlyList<BitmapSource>, ImageCombineResult?> choose)
    {
        if (!CanCombine(null)) return;
        var records = _viewModel.SelectedTiles.Select(tile => tile.Record).ToArray();
        if (records.Length > ImageCombineLayout.MaximumImages ||
            !ImageCombineLayout.CanRead(records.Length, records.Sum(record => (long)record.Width * record.Height)))
        {
            ShowStatus(ImageCombineDialog.InputLimit);
            return;
        }
        if (records.Any(record => !EnsureRecordReady(record.Id))) return;
        int generation = _visibilityGeneration;
        long[] revisions = records.Select(record => record.ContentRevision).ToArray();
        var leases = new List<IDisposable>();
        _imagePreparationInProgress = true;
        CommandManager.InvalidateRequerySuggested();
        try
        {
            if (!StillCurrent()) return;
            foreach (var record in records) leases.Add(_queue.AcquireEvictionLease(record.Id));
            string[] paths = records.Select(record => _queue.GetFilePath(record, CaptureFileNames.Rendered)).ToArray();
            ShowStatus(UiText.Get("Combine.Reading"));
            var images = await Task.Run(() =>
            {
                var decoded = new List<BitmapSource>(paths.Length);
                long pixels = 0;
                foreach (string path in paths)
                {
                    var source = ImageCodec.TryLoad(path) ?? throw new InvalidDataException("Missing rendered capture.");
                    pixels += (long)source.PixelWidth * source.PixelHeight;
                    if (!ImageCombineLayout.CanRead(paths.Length, pixels)) return null;
                    decoded.Add(source);
                }
                return decoded;
            });
            if (!StillCurrent()) return;
            if (images is null) { ShowStatus(ImageCombineDialog.InputLimit); return; }
            ShowStatus(string.Empty);
            if (choose(images) is { } result && StillCurrent())
                ImagesCombined?.Invoke(result with
                {
                    Source = Task.FromResult(CaptureSelectionSource.Shared(records.Select(CaptureSelectionSource.FromRecord))),
                });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.LogWarning(ex, "Could not combine selected captures");
            if (IsVisible && _visibilityGeneration == generation) ShowStatus(UiText.Get("Combine.Failed"));
        }
        finally
        {
            foreach (var lease in leases) lease.Dispose();
            _imagePreparationInProgress = false;
            CommandManager.InvalidateRequerySuggested();
        }

        bool StillCurrent()
        {
            if (!IsVisible || generation != _visibilityGeneration) return false;
            for (int index = 0; index < records.Length; index++)
            {
                var record = records[index];
                if (!ReferenceEquals(record, _controller.Find(record.Id)) || record.ContentRevision != revisions[index]
                    || _commitService.IsRecordBeingWritten(record.Id))
                {
                    ShowStatus(UiText.Get("GalleryImageChanged"));
                    return false;
                }
            }
            return true;
        }
    }
}
