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

    // Regions picked for one picture exist only here, so it is saved even while the app gets ready to leave:
    // the exit waits for it (see PreparePendingCaptureForExitAsync).
    private void QueueCombinedSave(ImageCombineResult result)
    {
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
        var batch = new BatchCapture();
        Func<Task>? showResult = null;
        _preparingAdvancedCapture = true;
        try
        {
            _tray?.SetState(TrayIconState.Capturing);
            showResult = await CaptureBatchAsync(request, series, batch);
        }
        catch (Exception ex) { ReportBatchError(ex, series ? 0 : batch.Saved.Count); }
        finally
        {
            _series = null;
            _preparingAdvancedCapture = false;
            RestoreTrayAfterCapture();
            if (batch.Saved.Count > 0) _galleryWindow?.RefreshFromQueue();
            ScheduleIdleMemoryReclamation();
        }

        // The capture itself is over: pins, the library and the next capture work beside its result.
        // Only the pictures the result shows stay in the library until it closes.
        try
        {
            if (showResult is not null && !_preparingExit && !Dispatcher.HasShutdownStarted)
            {
                await showResult();
                ScheduleIdleMemoryReclamation();
            }
        }
        catch (Exception ex) { ReportBatchError(ex, 0); }
        finally { foreach (var lease in batch.Leases) lease.Dispose(); }
    }

    /// <summary>One run of a multi-region or continuous capture.</summary>
    internal sealed class BatchCapture
    {
        internal List<CaptureRecord> Saved { get; } = [];
        /// <summary>The source of each saved picture, in the same order.</summary>
        internal List<CaptureRegionSource> Sources { get; } = [];
        /// <summary>Keeps the saved pictures in the library while the run or its result is open.</summary>
        internal List<IDisposable> Leases { get; } = [];
        /// <summary>The clipboard version of this run's latest copy.</summary>
        internal uint? OwnCopy { get; set; }
    }

    /// <summary>Selects, grabs and saves. Returns the window that shows the result, to open once the capture is over.</summary>
    private async Task<Func<Task>?> CaptureBatchAsync(CaptureSelectorRequest request, bool series, BatchCapture batch)
    {
        CaptureOverlayCoordinator overlay = _overlay!;
        var engine = overlay.Engine;
        bool cursor = _settings!.Capture.IncludeCursor;
        var frame = request.BatchFrame;
        var (windows, confirmed) = (request.BatchWindows, request.PendingBatchWindows);
        if (frame is null)
        {
            await overlay.WaitForPresentationDismissalAsync();
            (frame, windows, confirmed) = await overlay.CaptureRegionAsync(overlay.DesktopBounds, cursor);
        }
        if (frame.ScreenBounds != overlay.DesktopBounds)
            throw UserFacingError.Mark(new InvalidOperationException(UiText.Get("Capture.DisplayChanged")));
        var selection = new BatchSelectionWindow(frame, series, _settings.Capture.AbortOnFocusLoss);
        if (selection.ShowDialog() != true || _preparingExit) return null;
        var areas = selection.Areas.ToArray();
        CaptureRegionSource Source(IReadOnlyList<WindowCandidate> shown, Task<IReadOnlyList<WindowCandidate>>? details, RectD area) =>
            CaptureRegionSource.Resolve(shown, details, area) with { DpiScale = overlay.MonitorShowing(area)?.ScaleFactor };
        var sources = areas.Select(area => Source(windows, confirmed, area)).ToArray();
        if (selection.Combine)
        {
            if (!ImageCombineLayout.CanRead(areas.Length, selection.Regions.Pixels))
                return () =>
                {
                    ThemedDialog.Show(ImageCombineDialog.InputLimit, UiText.Get("Combine.Action"));
                    return Task.CompletedTask;
                };
            var images = await Task.Run(() => areas.Select(r => ScreenCaptureEngine.Crop(frame, frame.ToBitmapSpace(r))).ToArray());
            return () => ChooseCombinationAsync(images, sources);
        }

        if (!series)
        {
            uint requestedAt = ClipboardWriter.GetVersion();
            for (int i = 0; i < areas.Length; i++)
            {
                var region = frame.ToBitmapSpace(areas[i]);
                var image = await Task.Run(() => ScreenCaptureEngine.Crop(frame, region));
                await SaveBatchImageAsync(batch, image, sources[i], i == areas.Length - 1, requestedAt);
            }
            ShowCommandNotice(UiText.Get("Batch.Many"), UiText.Format("Batch.Saved", batch.Saved.Count), TrayBalloonKind.Information);
            return null;
        }

        async Task<RectD?> Reselect()
        {
            var fresh = await Task.Run(() => engine.CaptureVirtualDesktop(cursor));
            var selector = new BatchSelectionWindow(fresh, true, _settings.Capture.AbortOnFocusLoss);
            return selector.ShowDialog() == true ? selector.Areas[0] : null;
        }

        // A picture waits for the writes before it. Its own source waits with it: the page or window can
        // change from one picture to the next.
        var first = await Task.Run(() => ScreenCaptureEngine.Crop(frame, frame.ToBitmapSpace(areas[0])));
        var waiting = new Dictionary<BitmapSource, CaptureRegionSource> { [first] = sources[0] };

        async Task<BitmapSource> Grab(RectD area)
        {
            if (area.ClampTo(overlay.DesktopBounds) != area)
                throw UserFacingError.Mark(new InvalidOperationException(UiText.Get("Capture.DisplayChanged")));
            var (grabbed, shown, details) = await overlay.CaptureRegionAsync(area, cursor);
            waiting[grabbed.Bitmap] = Source(shown, details, area);
            return grabbed.Bitmap;
        }

        Task Save(BitmapSource image, uint requestedAt)
        {
            waiting.Remove(image, out var source);
            return SaveBatchImageAsync(batch, image, source ?? CaptureRegionSource.Empty, true, requestedAt);
        }

        var strip = new ContinuousCaptureWindow(areas[0], _hotkeys?.GetAssigned(GlobalHotkeyCommand.CaptureRegion)?.ToString() ?? "", Grab,
            Reselect, Save, ex => ReportBatchError(ex, 0))
            { KeyboardRouter = _receiptKeyboard };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        strip.Closed += (_, _) => closed.TrySetResult();
        _series = strip;
        strip.Show();
        strip.First(first);
        await closed.Task;
        await strip.Drained;
        return batch.Saved.Count > 0 ? () => ReviewSeriesAsync(batch) : null;
    }

    /// <summary>Saves one picture of a batch with its own source, and copies it while the clipboard is still this run's.</summary>
    internal async Task SaveBatchImageAsync(BatchCapture batch, BitmapSource image, CaptureRegionSource region, bool copy, uint requestedAt)
    {
        // Read before the current source: details that arrive from here on are added to the saved capture.
        var late = region.Pending;
        var record = CreateBatchRecord(image, region.DpiScale, region.Current, _settings!.Export.ShowSourceWindowTitle);
        var png = new CapturePng(image, record.SourcePageUrl,
            record.InitialRenderShowsSourceWindowTitle == true ? record.SourceWindowTitle : null);
        batch.Leases.Add(_queue!.AcquireEvictionLease(record.Id));
        var current = ClipboardWriter.GetVersion();
        // Accept our immediately preceding frame, never a newer copy by another app.
        if (batch.OwnCopy is { } own && ClipboardAvailability.SameImage(own, current)) requestedAt = current;
        uint written = 0;
        var copied = copy && current == requestedAt
            ? _commit!.CopyCapturedRegionAsync(image, record.SourceWindowTitle, record.InitialRenderShowsSourceWindowTitle,
                record.SourcePageUrl, CaptureProvenance.FromRecord(record), CaptureSelectionProvenance.Pending(region), png,
                version => { written = version; ClipboardCapture.From(record).Publish(version); }, requestedAt)
            : null;
        try
        {
            await _persistence!.PersistPendingOriginalAsync(record, image, png: png);
            batch.Saved.Add(record);
            _lastCapture = record.Id;
            batch.Sources.Add(region);
            if (late is not null)
                _sourceBackfillTask = Task.WhenAll(_sourceBackfillTask, BackfillLateSourceAsync(record, published: true, late));
        }
        finally
        {
            // Even a failed save must drain its independent write before the
            // next frame decides whether the clipboard still belongs to us.
            if (copied is not null)
            {
                CaptureCopyResult result = await copied;
                if (result == CaptureCopyResult.Copied) batch.OwnCopy = written;
                else if (result == CaptureCopyResult.Failed && ClipboardWriter.GetVersion() == requestedAt) ReportBatchCopyFailure();
            }
        }
    }

    private static CaptureRecord CreateBatchRecord(BitmapSource image, double? scale, CaptureSelectionSource source, bool showTitle)
    {
        var record = CapturePersistenceService.CreatePendingRecord(image, scale, source.Title, string.Empty,
            initialRenderShowsSourceWindowTitle: showTitle, sourcePageUrl: source.PageUrl, sourceDetails: source.Details);
        if (record.SourcePageUrl.Length > 0) record.Tags = UiText.Get("Capture.WebpageTag");
        return record;
    }

    private async Task ReviewSeriesAsync(BatchCapture batch)
    {
        if (_queue is null || _persistence is null) return;
        var records = batch.Saved;
        var thumbs = records.Select(r => _queue.GetFilePath(r, CaptureFileNames.Thumbnail)).ToArray();
        var previews = await Task.Run(() => thumbs.Select(ImageCodec.TryLoad).ToArray());
        Guid? open = null;
        bool combine = false;
        var dialog = CreateSeriesReview(records, previews, id => open = id, () => combine = true);
        await ShowUntilClosedAsync(dialog, dialog.Show);
        if (_preparingExit || _shutdownRequested || Dispatcher.HasShutdownStarted) return;
        if (_storeInstallationPending && (open.HasValue || combine))
        {
            ReportCaptureBlock(CaptureBlock.AppUpdating, dialog.Title);
            return;
        }
        if (open.HasValue) EnsureGalleryWindow()?.OpenCapture(open.Value, false);
        if (!combine) return;
        await ChooseCombinationAsync(await ReadCurrentAsync(_queue, _persistence, records), batch.Sources);
    }

    /// <summary>
    /// The pictures as the library has them by now. One can be edited while the result is open, and what was
    /// covered or cut off there has to stay out of the combined picture.
    /// </summary>
    private static async Task<BitmapSource[]> ReadCurrentAsync(CaptureQueue queue, CapturePersistenceService persistence,
        IReadOnlyList<CaptureRecord> records)
    {
        while (true)
        {
            // An edit being saved right now counts: its picture is not in the library yet.
            while (records.Any(record => persistence.IsSaving(record.Id))) await Task.Delay(30);
            long[] revisions = [.. records.Select(record => record.ContentRevision)];
            // Before any edit the rendered picture may carry the window title, which is not part of the region.
            string[] files = [.. records.Select(record => queue.GetFilePath(record,
                record.ContentRevision == 0 ? CaptureFileNames.Original : CaptureFileNames.Rendered))];
            var images = await Task.Run(() => files.Select(path => ImageCodec.TryLoad(path) ?? throw new IOException()).ToArray());
            if (records.Select(record => record.ContentRevision).SequenceEqual(revisions)) return images;
        }
    }

    /// <summary>The window listing what a continuous capture saved. A choice closes it.</summary>
    internal static Window CreateSeriesReview(IReadOnlyList<CaptureRecord> records, IReadOnlyList<BitmapSource?> previews,
        Action<Guid> open, Action combine)
    {
        var dialog = new Window { Title = UiText.Format("Batch.ReviewTitle", records.Count),
            Width = 720, Height = 410, MinWidth = 370, MinHeight = 230, WindowStartupLocation = WindowStartupLocation.CenterScreen };
        dialog.SetResourceReference(Window.BackgroundProperty, "Surface.Base");
        var root = new DockPanel { Margin = new Thickness(14) };
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(actions, Dock.Bottom);
        root.Children.Add(actions);
        var gallery = new WrapPanel();
        root.Children.Add(new ScrollViewer { Content = gallery, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        for (int i = 0; i < records.Count; i++)
        {
            var id = records[i].Id;
            var view = new StackPanel();
            view.Children.Add(new Image { Source = previews[i], Width = 142, Height = 92, Stretch = Stretch.Uniform });
            view.Children.Add(new TextBlock { Text = $"{i + 1} · {records[i].Width} × {records[i].Height}",
                HorizontalAlignment = HorizontalAlignment.Center });
            var button = new Button { Content = view, Margin = new Thickness(3), Padding = new Thickness(5),
                Height = 132, ToolTip = UiText.Get("Batch.Review") };
            button.Click += (_, _) => { open(id); dialog.Close(); };
            gallery.Children.Add(button);
        }
        BatchControls.Add(actions, UiText.Get("Batch.Review"), () => { open(records[^1].Id); dialog.Close(); });
        var merge = BatchControls.Add(actions, UiText.Get("Batch.Combine"), () => { combine(); dialog.Close(); });
        merge.IsEnabled = ImageCombineLayout.CanRead(records.Count, records.Sum(r => (long)r.Width * r.Height));
        if (!merge.IsEnabled) merge.ToolTip = ImageCombineDialog.InputLimit;
        BatchControls.Add(actions, UiText.Get("Batch.Done"), dialog.Close, true);
        dialog.Content = root;
        return dialog;
    }

    private async Task ChooseCombinationAsync(IReadOnlyList<BitmapSource> images, IReadOnlyCollection<CaptureRegionSource> sources)
    {
        var dialog = new ImageCombineDialog(UiText.Get("Combine.Action"), images);
        // Queued while the window is still one of the app's: leaving the app right after Save waits for it.
        dialog.Closed += (_, _) =>
        {
            if (dialog.Result is { } result) QueueCombinedSave(result with { Source = CaptureRegionSource.SharedAsync(sources) });
        };
        await ShowUntilClosedAsync(dialog, dialog.ShowModeless);
    }

    /// <summary>An ordinary window: unlike a modal dialog it leaves the pins and the other windows usable.</summary>
    private static Task ShowUntilClosedAsync(Window window, Action show)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        show();
        return closed.Task;
    }

    internal static async Task<CaptureRecord> PersistCombinedAsync(CapturePersistenceService persistence,
        CaptureQueue queue, ImageCombineResult result, Action<CaptureRecord> flattenedSaved, CapturePng? sharedPng = null)
    {
        // Commit the usable flattened capture first. A failed layer transaction
        // rolls back to the complete picture instead of an empty background.
        var record = CreateBatchRecord(result.Image, scale: null, await result.Source, showTitle: false);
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
        if (_persistence is null || _queue is null) return;
        uint requestedAt = ClipboardWriter.GetVersion();
        var png = new CapturePng(result.Image, SourcePageUrl.Normalize((await result.Source).PageUrl));
        CaptureRecord? saved = null;
        bool layersComplete = false;
        try
        {
            var record = await PersistCombinedAsync(_persistence, _queue, result, r => { saved = r; _lastCapture = r.Id; }, png);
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
