using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MyCapture.App.Themes;

namespace MyCapture.App.Gallery;

internal sealed partial class GalleryWindow
{
    // What the left column needs with its two hints, while they are hidden for want of it. Zero while they show.
    private double _navigationHintRoom;

    /// <summary>
    /// The library's text follows the Windows text size. The window keeps its own size: the cards take wider tracks
    /// and the toolbar folds its labels, as they do at any narrow width.
    /// </summary>
    private void InitializeTextScale()
    {
        TagEmptyHint.SetResourceReference(TextBlock.FontSizeProperty, "FontSize.Caption");
        UpdateAvailableButton.SetResourceReference(FontSizeProperty, "FontSize.Caption");
        UpdateDismissButton.SetResourceReference(FontSizeProperty, "FontSize.Caption");
        TextScale.Follow(this, grow: false, changed: () =>
        {
            // Before the first layout there is nothing to measure; Loaded measures both.
            if (!IsLoaded) return;
            UpdateMetadataMinimumWidths();
            LimitTagSection(GalleryFilterRail.ActualHeight);
            ShowNavigationHints(true);
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => { FitContentToolbar(); FitNavigationHints(); });
        });
        LibraryNavigationSurface.SizeChanged += (_, _) => FitNavigationHints();
    }

    /// <summary>
    /// Larger text puts the hints of the empty tag and search sections on two lines each. A window too low for that hides
    /// them, because the column would push its dates out at the bottom.
    /// </summary>
    private void FitNavigationHints()
    {
        double room = LibraryNavigationSurface.ActualHeight - GalleryFilterRail.Margin.Top;
        // Less than 1 over is only the rounding to whole pixels.
        bool overflows = GalleryFilterRail.ActualHeight > room + 1;
        if (_navigationHintRoom > 0)
        {
            if (room >= _navigationHintRoom) ShowNavigationHints(true);
        }
        else if (TextScale.Current > 1 && overflows)
        {
            _navigationHintRoom = GalleryFilterRail.ActualHeight;
            ShowNavigationHints(false);
        }
    }

    private void ShowNavigationHints(bool shown)
    {
        if (shown) _navigationHintRoom = 0;
        foreach (TextBlock hint in new[] { TagEmptyHint, SavedSearchEmptyHint })
        {
            // Shown, the hint's style decides: it stays hidden once its section has something in it.
            if (shown) hint.ClearValue(VisibilityProperty);
            else hint.Visibility = Visibility.Collapsed;
        }
    }
}
