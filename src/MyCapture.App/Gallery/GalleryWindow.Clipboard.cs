using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using MyCapture.App.Editing;

namespace MyCapture.App.Gallery;

internal sealed partial class GalleryWindow
{
    private HwndSource? _clipboardSource;
    private int _refreshClipboardPending;

    private void InitializeClipboardTracking()
    {
        // The library normally hides instead of closing. Only listen while visible.
        SourceInitialized += (_, _) => TrackClipboardIfVisible();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) TrackClipboardIfVisible();
            else StopTrackingClipboard();
        };
        Activated += (_, _) => TrackClipboardIfVisible();
        Closed += (_, _) => StopTrackingClipboard();
    }

    private void TrackClipboardIfVisible()
    {
        if (!IsVisible) return;
        if (_clipboardSource is null)
        {
            ClipboardCapture.Published -= OnClipboardPublished;
            ClipboardCapture.Published += OnClipboardPublished;
            if (PresentationSource.FromVisual(this) is HwndSource source && AddClipboardFormatListener(source.Handle))
            {
                _clipboardSource = source;
                source.AddHook(OnClipboardMessage);
            }
        }
        RefreshClipboardCapture();
    }

    private void StopTrackingClipboard()
    {
        ClipboardCapture.Published -= OnClipboardPublished;
        if (_clipboardSource is { IsDisposed: false } source)
        {
            RemoveClipboardFormatListener(source.Handle);
            source.RemoveHook(OnClipboardMessage);
        }
        _clipboardSource = null;
    }

    private nint OnClipboardMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int WmClipboardUpdate = 0x031D;
        if (message == WmClipboardUpdate && IsVisible) OnClipboardPublished();
        return 0;
    }

    private void OnClipboardPublished()
    {
        // An OLE writer runs on its own STA. Re-read the sequence on the UI thread
        // rather than displaying an older notification after a newer write.
        // OLE publication and WM_CLIPBOARDUPDATE often announce the same copy.
        // Touch only the previous and current badges once per dispatcher turn.
        if (Dispatcher.HasShutdownStarted || Interlocked.Exchange(ref _refreshClipboardPending, 1) != 0) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            Interlocked.Exchange(ref _refreshClipboardPending, 0);
            RefreshClipboardCapture();
        }, DispatcherPriority.DataBind);
    }

    private void RefreshClipboardCapture()
    {
        if (IsVisible) _viewModel.SetClipboardCapture(ClipboardCapture.Current);
    }

    private double CurrentRowsOffset => FindVisualChild<ScrollViewer>(RowsList)?.VerticalOffset ?? 0;

    private void OnLocateClipboardClick(object sender, RoutedEventArgs e)
    {
        RefreshClipboardCapture();
        if (_foldersBusy || !_viewModel.CanLocateClipboard) return;
        _folderNavigationUpdating = true;
        try
        {
            if (_viewModel.LocateClipboard(CurrentRowsOffset) is not Guid id) return;
            CloseInlinePlayer();
            SearchBox.Text = _viewModel.SearchQuery;
            var row = _viewModel.Rows.OfType<GalleryTileRow>().FirstOrDefault(r => r.Tiles.Any(t => t.Id == id));
            if (row is not null) RowsList.ScrollIntoView(row);
        }
        finally { _folderNavigationUpdating = false; }
    }

    private async void OnReturnFromClipboardClick(object sender, RoutedEventArgs e)
    {
        if (!_foldersBusy && _viewModel.CanReturnFromClipboard)
            await NavigateLibraryAsync(LibraryNavigation.Back);
    }

    [DllImport("user32.dll")]
    private static extern bool AddClipboardFormatListener(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool RemoveClipboardFormatListener(nint hwnd);
}
