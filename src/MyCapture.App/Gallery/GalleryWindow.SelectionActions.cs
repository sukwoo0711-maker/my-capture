using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using MyCapture.App.Themes;
using MyCapture.Core.Queue;
using MyCapture.Platform.Imaging;

namespace MyCapture.App.Gallery;

internal sealed partial class GalleryWindow
{
    private bool _keepingSelection;
    private Window? _imagePreview;
    private GalleryItemViewModel? _displayedPreview;
    private Guid? _navigationTarget;

    // A large PNG decoded on the UI thread held the library for up to ~120 ms, so previews decode on the pool:
    // one at a time, and a newer request replaces the waiting one. An image opens only while its request is the
    // latest, the selection has not changed since, the capture is the same, the library is visible and no other
    // video player has opened.
    private PreviewRequest? _waitingPreview;
    private bool _decodingPreview;
    private bool _previewVisibilityHooked;
    private int _previewRequests;
    private Guid[] _latestPreviewSelection = [];

    private sealed record PreviewRequest(int Number, GalleryItemViewModel Tile, Guid[] Selection,
        long ContentRevision, string RenderedPath, string OriginalPath, IGalleryVideoPlayer? VideoPlayer);

    /// <summary>Decodes a preview from the rendered and original paths on a pool thread; tests replace it.</summary>
    internal Func<string, string, BitmapSource?> DecodePreviewForTest { get; set; } = DecodePreviewFiles;

    private static BitmapSource? DecodePreviewFiles(string renderedPath, string originalPath) =>
        ImageCodec.TryLoad(renderedPath) ?? ImageCodec.TryLoad(originalPath);

    internal bool IsLoadingPreviewForTest => _decodingPreview || _waitingPreview is not null;

    // A click and UI Automation's Toggle both reach the box, by different routes: a click raises Click (after the
    // box toggled itself, which raises Checked or Unchecked first), Toggle raises only Checked or Unchecked. The
    // selection changes once either way.
    private bool _checkToggleDone;

    private void OnTileCheckToggled(object sender, RoutedEventArgs e)
    {
        // The model's own changes also toggle the box; they already agree with the card.
        if (sender is not CheckBox { DataContext: GalleryItemViewModel tile } box || (box.IsChecked == true) == tile.IsSelected) return;
        _viewModel.Select(tile.Id, control: true, shift: Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        _checkToggleDone = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => _checkToggleDone = false));
    }

    private void OnTileCheckClick(object sender, RoutedEventArgs e)
    {
        if (!_checkToggleDone && sender is FrameworkElement { DataContext: GalleryItemViewModel tile })
            _viewModel.Select(tile.Id, control: true, shift: Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        _checkToggleDone = false;
        e.Handled = true;
    }

    private void OnPreviewMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveTileFromCommand(sender) is { } tile) ShowPreview(tile);
    }

    private void OnPlayMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveTileFromCommand(sender) is { IsVideo: true } tile)
        {
            CancelPendingPreview();
            PrepareVideoPlayer(tile, autoPlay: true);
        }
    }

    private void OnSourceDetailsMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveTileFromCommand(sender) is { HasSourceBadge: true } tile) ShowSourceDetails(tile);
    }

    private void OnSameSourceMenuClick(object sender, RoutedEventArgs e)
    {
        if (ResolveTileFromCommand(sender) is { HasSourceBadge: true } tile && tile.SourceSearchQuery.Length > 0)
            SearchSource(tile.SourceSearchQuery);
    }

    internal void ShowSourceDetails(GalleryItemViewModel tile)
    {
        _viewModel.Select(tile.Id);
        SetDetailsPaneOpen(true);
    }

    private void OnPreviewSelectedClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SingleSelectedTile is { } tile) ShowPreview(tile);
    }

    private void ShowPreview(GalleryItemViewModel tile)
    {
        CancelPendingPreview();
        if (tile.IsVideo) { PrepareVideoPlayer(tile, autoPlay: false); return; }
        if (!EnsureRecordReady(tile.Id) || _controller.Find(tile.Id) is not { } record) return;
        if (!_previewVisibilityHooked)
        {
            _previewVisibilityHooked = true;
            IsVisibleChanged += OnPreviewOwnerVisibilityChanged;
            _viewModel.PropertyChanged += OnPreviewSelectionChanged;
            Closed += OnPreviewOwnerClosed;
        }

        _latestPreviewSelection = [.. _viewModel.Selection.SelectedIds];
        _waitingPreview = new PreviewRequest(++_previewRequests, tile, _latestPreviewSelection,
            record.ContentRevision, _queue.GetFilePath(record, CaptureFileNames.Rendered),
            _queue.GetFilePath(record, CaptureFileNames.Original), _videoPlayer);
        if (_decodingPreview) return;
        _decodingPreview = true;
        // Started inside a dispatcher operation, so every continuation returns to the window's thread at that
        // operation's priority. Send, because UI Automation clients call into WPF at Send priority
        // (ElementUtil.Invoke): while one reads the library a call is nearly always waiting, and the opening
        // waited behind them at Normal priority, 175 ms behind 367 calls and seconds in a burst (#221).
        _ = Dispatcher.InvokeAsync(DecodeWaitingPreviewsAsync, DispatcherPriority.Send).Task.Unwrap();
    }

    private async Task DecodeWaitingPreviewsAsync()
    {
        try
        {
            while (_waitingPreview is { } request)
            {
                _waitingPreview = null;
                Func<string, string, BitmapSource?> decode = DecodePreviewForTest;
                try
                {
                    BitmapSource? bitmap = await Task.Run(() => decode(request.RenderedPath, request.OriginalPath));
                    // A dropped image is no longer referenced here; the GC frees it with its pixels.
                    if (!IsCurrentPreview(request)) continue;
                    if (bitmap is null) PreviewLoadFailed(request.Tile);
                    else OpenPreview(request.Tile, bitmap);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Could not show the preview of capture {Id}", request.Tile.Id);
                    if (IsCurrentPreview(request)) PreviewLoadFailed(request.Tile);
                }
            }
        }
        finally { _decodingPreview = false; }
    }

    private void PreviewLoadFailed(GalleryItemViewModel tile)
    {
        string message = UiText.Get("Gallery.FloatFailed");
        if (_imagePreview is { IsVisible: true } window)
        {
            // Keep the last good pixels and let the next arrow step past an unreadable file.
            _navigationTarget = tile.Id;
            window.Title = message + " · " + tile.Caption;
        }
        ShowStatus(message);
    }

    private bool IsCurrentPreview(PreviewRequest request) =>
        request.Number == _previewRequests && IsVisible
        && (_videoPlayer is null || ReferenceEquals(_videoPlayer, request.VideoPlayer))
        && _controller.Find(request.Tile.Id) is { } record && record.ContentRevision == request.ContentRevision
        && _viewModel.Selection.SelectedIds.SequenceEqual(request.Selection);

    private void CancelPendingPreview()
    {
        _navigationTarget = null;
        _previewRequests++;
        _waitingPreview = null;
    }

    private void OnPreviewSelectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if ((string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(GalleryViewModel.SelectedTiles))
            && (_decodingPreview || _waitingPreview is not null)
            && !_viewModel.Selection.SelectedIds.SequenceEqual(_latestPreviewSelection))
            CancelPendingPreview();
    }

    private void OnPreviewOwnerClosed(object? sender, EventArgs e)
    {
        _viewModel.PropertyChanged -= OnPreviewSelectionChanged;
        IsVisibleChanged -= OnPreviewOwnerVisibilityChanged;
        Closed -= OnPreviewOwnerClosed;
    }

    private void OnPreviewOwnerVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible) return;
        // Hiding the library cancels a preview that is still loading.
        CancelPendingPreview();
    }

    private void OpenPreview(GalleryItemViewModel tile, BitmapSource bitmap)
    {
        bool navigated = _navigationTarget == tile.Id;
        _navigationTarget = null;
        if (navigated) _viewModel.Select(tile.Id, false, false);
        _displayedPreview = tile;
        string caption = tile.Caption + "   ·   " + UiText.Get("Gallery.Preview.Hint");
        if (_imagePreview is GalleryImagePreviewWindow { IsVisible: true } current)
        {
            current.ShowImage(bitmap, caption, tile.AccessibleName);
            PracticeSignals.PreviewOpened(tile.Id);
            return;
        }

        var preview = (GalleryImagePreviewWindow)CreateImagePreviewWindow(bitmap, caption, tile.AccessibleName);
        preview.Owner = this;
        preview.PreviewCommand = OnImagePreviewCommand;
        preview.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_imagePreview, preview)) return;
            CancelPendingPreview();
            GalleryItemViewModel? last = _displayedPreview;
            _displayedPreview = null;
            _imagePreview = null;
            if (IsVisible && last is not null) { Activate(); FocusTile(RowsList, last); }
        };
        _imagePreview = preview;
        preview.ContentRendered += (_, _) => PracticeSignals.PreviewOpened(tile.Id);
        preview.Show();
        preview.Activate();
    }

    private void OnImagePreviewCommand(Key key)
    {
        if (_displayedPreview is not { } displayed || !IsVisible) return;
        if (key is Key.F3 or Key.P or Key.E or Key.C)
        {
            // Act on the pixels in view, even if another decode is still pending.
            CancelPendingPreview();
            if (_controller.Find(displayed.Id) is not { IsImage: true }) return;
            _viewModel.Select(displayed.Id, false, false);
            if (key == Key.C) CopyFromPreview(displayed);
            else if (key != Key.E) FloatTile(displayed);
            else { _imagePreview?.Close(); OpenReedit(displayed); }
            return;
        }
        var images = _viewModel.Rows.OfType<GalleryTileRow>()
            .SelectMany(row => row.Tiles).Where(tile => tile.IsImage).ToList();
        int from = images.FindIndex(image => image.Id == (_navigationTarget ?? displayed.Id));
        int next = from + (key == Key.Left ? -1 : 1);
        if (from < 0 || next < 0 || next >= images.Count) return;
        var tile = images[next];
        if (tile.Id == displayed.Id)
        {
            CancelPendingPreview();
            if (_imagePreview is GalleryImagePreviewWindow current) current.EndPan();
            return;
        }
        ShowPreview(tile);
        if (_decodingPreview) _navigationTarget = tile.Id;
    }

    // Ctrl+C in the preview copies what the card's Ctrl+C copies, and says so where the user is looking.
    private async void CopyFromPreview(GalleryItemViewModel displayed)
    {
        ExpireActionStatus();
        bool copied = await CopyRenderedAsync(displayed);
        if (copied) ConfirmCopy(source: null);
        // A copy that a newer one replaced left no result to show.
        if (ActionStatusText is not { Length: > 0 } result) return;
        if (_imagePreview is GalleryImagePreviewWindow { IsVisible: true } preview && ReferenceEquals(_displayedPreview, displayed))
            preview.ShowNotice(result, copied ? FeedbackKind.Confirmation : FeedbackKind.Warning);
    }

    internal static Window CreateImagePreviewWindow(BitmapSource bitmap, string caption, string accessibleName)
    {
        return new GalleryImagePreviewWindow(bitmap, caption, accessibleName);
    }

    /// <summary>The toolbar's keep works like the K key and the menu: the whole selection, kept or released together.</summary>
    private async void OnKeepSelectedClick(object sender, RoutedEventArgs e) =>
        // Started inside a dispatcher operation, so every continuation returns to the window's thread.
        await Dispatcher.InvokeAsync(async () =>
        {
            KeepSelectedButton.SetCurrentValue(IsEnabledProperty, false);
            try { await ToggleKeepAsync(_viewModel.SelectedTiles); }
            finally
            {
                KeepSelectedButton.SetCurrentValue(IsEnabledProperty, _viewModel.HasSelection);
                FitSelectionCommands();
            }
        }).Task.Unwrap();
}
