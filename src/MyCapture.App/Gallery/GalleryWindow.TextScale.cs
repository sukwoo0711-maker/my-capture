using System.Windows.Controls;
using System.Windows.Threading;
using MyCapture.App.Themes;

namespace MyCapture.App.Gallery;

internal sealed partial class GalleryWindow
{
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
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, FitContentToolbar);
        });
    }
}
