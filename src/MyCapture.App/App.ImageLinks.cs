using System.Windows.Input;
using System.Windows.Threading;

namespace MyCapture.App;

public partial class App
{
    // Sooner than the idle memory collection, which then runs once, after the image files were read.
    private static readonly TimeSpan ImageLinkDelay = TimeSpan.FromSeconds(2);
    private DispatcherTimer? _imageLinkTimer;
    private Task? _imageLinkTask;

    /// <summary>
    /// Has the pages that were read after their captures were saved written into the image files, once
    /// nothing is being captured, recorded or saved. The library already has those pages.
    /// </summary>
    private void ScheduleImageLinks()
    {
        if (_persistence?.HasUnlinkedImages != true || _shutdownRequested || Dispatcher.HasShutdownStarted) return;
        if (_imageLinkTimer is null)
        {
            _imageLinkTimer = new DispatcherTimer(DispatcherPriority.ApplicationIdle, Dispatcher) { Interval = ImageLinkDelay };
            _imageLinkTimer.Tick += (_, _) =>
            {
                // Exit waits for this one task.
                if (_imageLinkTask is not { IsCompleted: false }) _imageLinkTask = LinkImagesAtIdleAsync();
            };
        }
        // Counts from the latest capture, so a series is finished first.
        _imageLinkTimer.Stop();
        _imageLinkTimer.Start();
    }

    private async Task LinkImagesAtIdleAsync()
    {
        _imageLinkTimer?.Stop();
        if (_persistence is not { } persistence) return;
        // A pressed button may be starting a drag of the very capture.
        if (await persistence.LinkImagesAsync(() => !EditorPrewarmBusy() && Mouse.LeftButton != MouseButtonState.Pressed))
            ScheduleIdleMemoryReclamation();
        ScheduleImageLinks();
    }

    /// <summary>Before exit there is no quiet moment to wait for: the late pages and their images are finished now.</summary>
    private async Task FinishLateSourcesAsync()
    {
        await _sourceBackfillTask;
        await (_imageLinkTask ?? Task.CompletedTask);
        if (_persistence is { } persistence) await persistence.LinkImagesAsync(() => true);
    }
}
