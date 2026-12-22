using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using MyCapture.App.Capture;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.App.Pinning;
using MyCapture.App.Themes;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Core.Queue;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;
using MyCapture.Platform.Imaging;
using MyCapture.Platform.Shell;

namespace MyCapture.App;

public partial class App
{
    private ContinuousCaptureWindow? _series;
    private Task _combinedSaves = Task.CompletedTask;

    private void QueueCombinedSave(ImageCombineResult result)
    {
        if (_preparingExit || _storeInstallationPending) return;
        var task = SaveCombinedAsync(result);
        _combinedSaves = _combinedSaves.IsCompleted ? task : Task.WhenAll(_combinedSaves, task);
    }

    private async Task RunBatchAsync(CaptureSelectorRequest request)
    {
        if (_overlay is null || _settings is null || _persistence is null || _commit is null || _queue is null
            || !await GuardStillCaptureAsync(GlobalHotkeyCommand.CaptureRegion)) return;
        if (_recorder?.HasRecordingSession == true)
        {
            ShowCommandNotice(UiText.Get("Batch.Many"), UiText.Get("Text_90290F46A7D5"));
            return;
        }
        bool series = request.Action == CaptureSelectorAction.Continuous;
        _preparingAdvancedCapture = true;
        _tray?.SetState(TrayIconState.Capturing);
        var saved = new List<CaptureRecord>();
        var leases = new List<IDisposable>();
        try
        {
            var engine = _overlay.Engine;
            bool cursor = _settings.Capture.IncludeCursor;
            var frame = request.BatchFrame;
            if (frame is null)
            {
                await _overlay.WaitForPresentationDismissalAsync();
                frame = await Task.Run(() => engine.CaptureVirtualDesktop(cursor));
            }
            if (frame.ScreenBounds != MonitorEnumerator.GetVirtualDesktopBounds())
                throw UserFacingError.Mark(new InvalidOperationException(UiText.Get("Capture.DisplayChanged")));
            var selection = new BatchSelectionWindow(frame, series, _settings.Capture.AbortOnFocusLoss);
            if (selection.ShowDialog() != true || _preparingExit) return;
            var areas = selection.Areas.ToArray();
            if (selection.Combine)
            {
                if (!ImageCombineLayout.CanRead(areas.Length, selection.Regions.Pixels))
                {
                    ThemedDialog.Show(ImageCombineDialog.InputLimit, UiText.Get("Combine.Action"));
                    return;
                }
                var images = await Task.Run(() => areas.Select(r => ScreenCaptureEngine.Crop(frame, frame.ToBitmapSpace(r))).ToArray());
                await ChooseCombinationAsync(images);
                return;
            }

            uint? lastSeriesCopy = null;
            async Task Save(BitmapSource image, bool copy, uint requestedAt)
            {
                var record = CapturePersistenceService.CreatePendingRecord(image, 1, string.Empty, string.Empty);
                var png = new CapturePng(image, record.SourcePageUrl);
                leases.Add(_queue.AcquireEvictionLease(record.Id));
                var current = ClipboardWriter.GetVersion();
                // Accept our immediately preceding frame, never a newer copy by another app.
                if (lastSeriesCopy is { } own && ClipboardAvailability.SameImage(own, current)) requestedAt = current;
                uint written = 0;
                var copied = copy && current == requestedAt
                    ? ClipboardImageService.CopyCaptureAsync(Task.FromResult(image), record.SourcePageUrl, null, null,
                        png, version => { written = version; ClipboardCapture.From(record).Publish(version); }, requestedAt)
                    : null;
                try
                {
                    await _persistence.PersistPendingOriginalAsync(record, image, png: png);
                    saved.Add(record);
                    _lastCapture = record.Id;
                }
                finally
                {
                    // Even a failed save must drain its independent write before the
                    // next frame decides whether the clipboard still belongs to us.
                    if (copied is not null)
                    {
                        if (await copied) lastSeriesCopy = written;
                        else if (ClipboardWriter.GetVersion() == requestedAt) ReportBatchCopyFailure();
                    }
                }
            }

            if (!series)
            {
                uint requestedAt = ClipboardWriter.GetVersion();
                for (int i = 0; i < areas.Length; i++)
                {
                    var region = frame.ToBitmapSpace(areas[i]);
                    var image = await Task.Run(() => ScreenCaptureEngine.Crop(frame, region));
                    await Save(image, i == areas.Length - 1, requestedAt);
                }
                ShowCommandNotice(UiText.Get("Batch.Many"), UiText.Format("Batch.Saved", saved.Count), TrayBalloonKind.Information);
                return;
            }

            async Task<RectD?> Reselect()
            {
                var fresh = await Task.Run(() => engine.CaptureVirtualDesktop(cursor));
                var selector = new BatchSelectionWindow(fresh, true, _settings.Capture.AbortOnFocusLoss);
                return selector.ShowDialog() == true ? selector.Areas[0] : null;
            }

            Task<BitmapSource> Grab(RectD area)
            {
                if (area.ClampTo(MonitorEnumerator.GetVirtualDesktopBounds()) != area)
                    throw UserFacingError.Mark(new InvalidOperationException(UiText.Get("Capture.DisplayChanged")));
                return Task.Run(() => engine.CaptureRegion(area, cursor));
            }

            var first = await Task.Run(() => ScreenCaptureEngine.Crop(frame, frame.ToBitmapSpace(areas[0])));
            var strip = new ContinuousCaptureWindow(areas[0], _hotkeys?.GetAssigned(GlobalHotkeyCommand.CaptureRegion)?.ToString() ?? "", Grab,
                Reselect, (image, version) => Save(image, true, version), ex => ReportBatchError(ex, 0))
                { KeyboardRouter = _receiptKeyboard };
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            strip.Closed += (_, _) => closed.TrySetResult();
            _series = strip;
            strip.Show();
            strip.First(first);
            await closed.Task;
            await strip.Drained;
            _series = null;
            if (saved.Count > 0 && !_preparingExit && !Dispatcher.HasShutdownStarted)
                await ReviewSeriesAsync(saved);
        }
        catch (Exception ex) { ReportBatchError(ex, series ? 0 : saved.Count); }
        finally
        {
            _series = null;
            foreach (var lease in leases) lease.Dispose();
            _preparingAdvancedCapture = false;
            RestoreTrayAfterCapture();
            if (saved.Count > 0) _galleryWindow?.RefreshFromQueue();
            ScheduleIdleMemoryReclamation();
        }
    }

    private async Task ReviewSeriesAsync(List<CaptureRecord> records)
    {
        if (_queue is null) return;
        var thumbs = records.Select(r => _queue.GetFilePath(r, CaptureFileNames.Thumbnail)).ToArray();
        var previews = await Task.Run(() => thumbs.Select(ImageCodec.TryLoad).ToArray());
        var dialog = new Window { Title = UiText.Format("Batch.ReviewTitle", records.Count),
            Width = 720, Height = 410, MinWidth = 370, MinHeight = 230, WindowStartupLocation = WindowStartupLocation.CenterScreen };
        dialog.SetResourceReference(Window.BackgroundProperty, "Surface.Base");
        var root = new DockPanel { Margin = new Thickness(14) };
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(actions, Dock.Bottom);
        root.Children.Add(actions);
        var gallery = new WrapPanel();
        root.Children.Add(new ScrollViewer { Content = gallery, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Guid? open = null;
        for (int i = 0; i < records.Count; i++)
        {
            var id = records[i].Id;
            var view = new StackPanel();
            view.Children.Add(new Image { Source = previews[i], Width = 142, Height = 92, Stretch = Stretch.Uniform });
            view.Children.Add(new TextBlock { Text = $"{i + 1} · {records[i].Width} × {records[i].Height}",
                HorizontalAlignment = HorizontalAlignment.Center });
            var button = new Button { Content = view, Margin = new Thickness(3), Padding = new Thickness(5),
                Height = 132, ToolTip = UiText.Get("Batch.Review") };
            button.Click += (_, _) => { open = id; dialog.Close(); };
            gallery.Children.Add(button);
        }
        bool combine = false;
        BatchControls.Add(actions, UiText.Get("Batch.Review"), () => { open = records[^1].Id; dialog.Close(); });
        var merge = BatchControls.Add(actions, UiText.Get("Batch.Combine"), () => { combine = true; dialog.Close(); });
        merge.IsEnabled = ImageCombineLayout.CanRead(records.Count, records.Sum(r => (long)r.Width * r.Height));
        if (!merge.IsEnabled) merge.ToolTip = ImageCombineDialog.InputLimit;
        BatchControls.Add(actions, UiText.Get("Batch.Done"), dialog.Close, true);
        dialog.Content = root;
        dialog.ShowDialog();
        if (open.HasValue) EnsureGalleryWindow()?.OpenCapture(open.Value, false);
        if (!combine) return;
        var files = records.Select(r => _queue.GetFilePath(r, CaptureFileNames.Original)).ToArray();
        var images = await Task.Run(() => files.Select(p => ImageCodec.TryLoad(p) ?? throw new IOException()).ToArray());
        await ChooseCombinationAsync(images);
    }

    private async Task ChooseCombinationAsync(IReadOnlyList<BitmapSource> images)
    {
        var dialog = new ImageCombineDialog(UiText.Get("Combine.Action"), images);
        if (dialog.ShowDialog() == true && dialog.Result is { } result) await SaveCombinedAsync(result);
    }

    internal static async Task<CaptureRecord> PersistCombinedAsync(CapturePersistenceService persistence,
        CaptureQueue queue, ImageCombineResult result, Action<CaptureRecord> flattenedSaved, CapturePng? sharedPng = null)
    {
        // Commit the usable flattened capture first. A failed layer transaction
        // rolls back to the complete picture instead of an empty background.
        var record = CapturePersistenceService.CreatePendingRecord(result.Image, 1, string.Empty, string.Empty);
        using var lease = queue.AcquireEvictionLease(record.Id);
        var png = sharedPng ?? new CapturePng(result.Image, record.SourcePageUrl);
        await persistence.PersistPendingOriginalAsync(record, result.Image, png: png);
        flattenedSaved(record);
        await persistence.FinalizeAsync(record, result.Image, result.Document, result.Assets,
            record.ContentRevision, replacementOriginal: result.Background, png: png);
        return record;
    }

    private async Task SaveCombinedAsync(ImageCombineResult result)
    {
        if (_persistence is null || _queue is null || _preparingExit) return;
        uint requestedAt = ClipboardWriter.GetVersion();
        var png = new CapturePng(result.Image, string.Empty);
        CaptureRecord? saved = null;
        bool layersComplete = false;
        try
        {
            var record = await PersistCombinedAsync(_persistence, _queue, result, r => saved = r, png);
            layersComplete = true;
            _galleryWindow?.RefreshFromQueue(record.Id);
            if (ClipboardWriter.GetVersion() == requestedAt && !await ClipboardImageService.CopyCaptureAsync(
                Task.FromResult(result.Image), record.SourcePageUrl, CaptureProvenance.FromRecord(record), null, png,
                ClipboardCapture.From(record).Publish, requestedAt) && ClipboardWriter.GetVersion() == requestedAt)
                ReportBatchCopyFailure();
            if (result.EditAfterSave && !_preparingExit) EnsureGalleryWindow()?.OpenCapture(record.Id, true);
            else ShowCommandNotice(UiText.Get("Combine.Action"), UiText.Format("Batch.Saved", 1), TrayBalloonKind.Information);
        }
        catch (Exception ex)
        {
            if (saved is null || layersComplete) ReportBatchError(ex, 0);
            else
            {
                _log?.LogError(ex, "Could not complete combined image");
                _galleryWindow?.RefreshFromQueue(saved.Id);
                ShowCommandNotice(UiText.Get("Combine.Action"), UiText.Get("Batch.LayersFailed"), TrayBalloonKind.Warning);
            }
        }
    }

    private void ReportBatchCopyFailure() =>
        ShowCommandNotice("MyCapture", UiText.Get("Batch.CopyError"), TrayBalloonKind.Warning);

    private void ReportBatchError(Exception exception, int completed)
    {
        _log?.LogError(exception, "Could not finish batch capture");
        ShowCommandNotice(completed > 0 ? UiText.Format("Batch.Partial", completed) : UiText.Get("Batch.Failed"),
            ThemedDialog.RecoveryMessage(exception), TrayBalloonKind.Error);
    }
}
