using System.Windows;
using System.Windows.Threading;

namespace MyCapture.App.Gallery;

/// <summary>
/// Prepares the library window while the resident app is idle after launch, so the first open only has to show
/// it. This is the window the user gets: closing it hides it, so it is built once either way.
/// </summary>
internal static class GalleryPrewarm
{
    /// <summary>Runs one step per idle turn; false when <paramref name="shouldStop"/> ended it, to be asked again.</summary>
    internal static async Task<bool> RunAtIdleAsync(Func<GalleryWindow?> window, Func<bool> shouldStop)
    {
        GalleryWindow? prepared = null;
        foreach (Action step in new Action[] { () => prepared = Create(window), () => prepared?.PrepareLayout() })
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (shouldStop()) return false;
            step();
        }
        return true;
    }

    private static GalleryWindow? Create(Func<GalleryWindow?> window)
    {
        Application? application = Application.Current;
        Window? mainWindow = application?.MainWindow;
        GalleryWindow? created = null;
        try { return created = window(); }
        finally
        {
            // WPF takes the first window built as MainWindow, even one that is not shown.
            if (application is not null && (created is null || ReferenceEquals(application.MainWindow, created)))
                application.MainWindow = mainWindow;
        }
    }
}
