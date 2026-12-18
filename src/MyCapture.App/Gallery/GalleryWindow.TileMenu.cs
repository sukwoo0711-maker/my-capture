using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation;
using System.Windows.Data;
using System.Windows.Interop;
using MyCapture.Platform.Shell;
using MyCapture.App.Themes;

namespace MyCapture.App.Gallery;

/// <summary>
/// The capture card's menu. The library has one, built the first time any menu opens; a card, its
/// More button and the Menu key all open that instance with themselves as its placement target.
/// </summary>
internal sealed partial class GalleryWindow
{
    private ContextMenu? _tileMenu;
    private OpenWithMenu? _openWithMenu;
    private GalleryItemViewModel? _openWithTile;
    private bool _openingWith;
    internal IOpenWithHandlerSource OpenWithSource { get; set; } = new OpenWithService();

    /// <summary>The one card menu (the <c>Gallery.TileContextMenu</c> resource), created on first use.</summary>
    internal ContextMenu TileMenu
    {
        get
        {
            if (_tileMenu is not null) return _tileMenu;
            _tileMenu = (ContextMenu)FindResource("Gallery.TileContextMenu");
            MenuItem openWith = _tileMenu.Items.OfType<MenuItem>().Single(item => item.Tag as string == "OpenWith");
            _openWithMenu = new OpenWithMenu(openWith, _tileMenu, () => OpenWithSource,
                () => _openWithTile?.IsVideo == true ? ".mp4" : ".png", OpenWithAsync,
                () => new WindowInteropHelper(this).Handle);
            var info = new MenuItem { Tag = "MediaInfo", Header = UiText.Get("Library.Properties"),
                InputGestureText = ShortcutCatalog.Get(ShortcutScope.Library, "Info").Hint };
            info.SetBinding(MenuItem.CommandParameterProperty, new Binding());
            AutomationProperties.SetName(info, UiText.Get("Library.Properties"));
            AutomationProperties.SetAcceleratorKey(info, info.InputGestureText);
            info.Click += OnMediaDetailsClick;
            _tileMenu.Items.Add(info);
            // A closed menu keeps no card: recycled cards are never held through the shared instance.
            _tileMenu.Closed += (_, _) =>
            {
                _tileMenu.ClearValue(ContextMenu.PlacementTargetProperty);
                _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
                {
                    if (!_tileMenu.IsOpen) _openWithTile = null;
                }));
            };
            Closed += (_, _) => _openWithMenu.Dispose();
            return _tileMenu;
        }
    }

    /// <summary>
    /// Opens the card menu for a right click (or the Menu key) anywhere on a capture card. Blank
    /// space, headers and folder cards keep their own menus.
    /// </summary>
    private void OnTileContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (FindLibraryCard(e.OriginalSource as DependencyObject) is not ListBoxItem { DataContext: GalleryItemViewModel } card) return;
        // A negative cursor position means the keyboard asked for the menu.
        OpenTileMenu(card, e.CursorLeft < 0 ? PlacementMode.Bottom : PlacementMode.MousePoint);
        e.Handled = true;
    }

    /// <summary>
    /// Opens the card menu on <paramref name="target"/>, a card or its More button. The same rule applies however
    /// the menu was asked for (right click, More, Shift+F10 or the Menu key): a card outside the selection becomes
    /// the selection first, so the menu's commands work on the whole selection when the card is part of it.
    /// </summary>
    internal void OpenTileMenu(FrameworkElement target, PlacementMode placement)
    {
        if (target.DataContext is GalleryItemViewModel tile && !_viewModel.Selection.Contains(tile.Id))
            _viewModel.Select(tile.Id);
        ContextMenu menu = TileMenu;
        menu.PlacementTarget = target;
        menu.Placement = placement;
        if (target.DataContext is GalleryItemViewModel opened) PrepareTileMenu(menu, opened);
        menu.IsOpen = true;
    }

    /// <summary>
    /// Brings the shared menu up to date for the card it opens on: the keep label (it keeps or releases the whole
    /// selection the card belongs to), whether compare is possible (exactly two images selected, this card one of
    /// them) and which groups show. Every open does it; nothing from the last open is kept.
    /// </summary>
    internal void PrepareTileMenu(ContextMenu menu, GalleryItemViewModel tile)
    {
        _openWithMenu?.Reset();
        _openWithTile = tile;
        IReadOnlyList<GalleryItemViewModel> targets = CommandTargets(tile);
        foreach (MenuItem item in menu.Items.OfType<MenuItem>())
        {
            switch (item.Tag as string)
            {
                case "Edit":
                    item.FontWeight = tile.IsImage ? FontWeights.Bold : FontWeights.Normal;
                    break;
                case "Play":
                    item.FontWeight = tile.IsVideo ? FontWeights.Bold : FontWeights.Normal;
                    break;
                case "OpenSource":
                    item.Visibility = tile.HasSourceBadge && tile.SourceProvenance.CanOpen
                        ? Visibility.Visible : Visibility.Collapsed;
                    break;
                // Explorer's order after Open source: the file's location, then copying its path or address.
                case "OpenSourceLocation" or "CopySourcePath":
                    item.Visibility = tile.HasSourceDocumentPath ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case "CopySourceUrl":
                    item.Visibility = tile.HasSourcePageUrl ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case "Keep":
                    item.Header = UiText.Get(targets.Count > 0 && targets.All(target => target.IsPinned) ? "LibraryUx_Unkeep" : "LibraryUx_Keep");
                    break;
                case "CreatePdf":
                    item.IsEnabled = ContactSheetTargets(tile).Any(record => record.IsImage);
                    break;
                case "Combine":
                    item.Visibility = CanCombine(tile) ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case "Compare":
                    item.Visibility = _viewModel.CanCompareSelected && _viewModel.Selection.Contains(tile.Id)
                        ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case "OpenWith":
                    item.IsEnabled = targets.Count == 1 && !_openingWith;
                    break;
            }
        }

        // A source-less card has no source group. Hide its separator rather than leave two in a row.
        foreach (Separator separator in menu.Items.OfType<Separator>().Where(candidate => candidate.Tag as string == "SeparatorSource"))
            separator.Visibility = tile.HasSourceBadge ? Visibility.Visible : Visibility.Collapsed;
        // Between the source's own commands and the library's views of it, only when both groups show.
        foreach (Separator separator in menu.Items.OfType<Separator>().Where(candidate => candidate.Tag as string == "SeparatorSourceViews"))
            separator.Visibility = tile.HasSourceBadge && tile.SourceProvenance.CanOpen ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task OpenWithAsync(Func<string, Task> invoke)
    {
        GalleryItemViewModel? tile = _openWithTile;
        if (_openingWith || tile is null || CommandTargets(tile).Count != 1 || !EnsureRecordReady(tile.Id)) return;
        var record = _controller.Find(tile.Id);
        if (record is null) return;
        _openingWith = true;
        try
        {
            ShowStatus(UiText.Get("OpenWith.Preparing"));
            string path = await _dragExport.PrepareOpenWithAsync(record);
            await invoke(path);
            ShowStatus(UiText.Get("OpenWith.Opened"));
        }
        catch (OperationCanceledException) { ShowStatus(string.Empty); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ShowStatus(OpenWithMenu.FailureMessage(error));
        }
        finally { _openingWith = false; }
    }
}
