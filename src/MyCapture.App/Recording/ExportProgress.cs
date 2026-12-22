namespace MyCapture.App.Recording;

/// <summary>How far a whole export is, whichever of its encodes is running.</summary>
/// <param name="Fraction">Share of the export that is done, 0 to 1. It never goes back.</param>
/// <param name="RemainingSeconds">What the whole export still takes; null while nothing tells.</param>
/// <param name="CompletedFrames">Frames the running encode has made.</param>
/// <param name="TotalFrames">Frames the running encode makes.</param>
/// <param name="Fitting">The GIF was over the share limit and is being made again, smaller.</param>
internal readonly record struct ExportProgress(
    double Fraction,
    double? RemainingSeconds,
    int CompletedFrames,
    int TotalFrames,
    bool Fitting);

/// <summary>
/// Joins the encodes one export takes into one progress. A GIF over its share limit is made
/// several times and how often is only known at the end, so each encode fills its share of what is
/// left by the encodes still to be expected, and the time left counts those at the pace of the
/// running one. Showing every encode on its own ran the bar back to 0% each time and divided the
/// whole export's time by a single encode's frames.
/// </summary>
/// <param name="target">Receives the export's progress.</param>
/// <param name="clock">Time since the export began.</param>
internal sealed class ExportProgressTracker(IProgress<ExportProgress> target, Func<TimeSpan> clock)
    : IProgress<VideoFrameRenderProgress>
{
    // An encode's pace is known once a few frames and a moment of it are over.
    private const int PaceFrames = 5;
    private const double PaceSeconds = 0.4;

    private double _expected = 1;
    private double _start;
    private double _done;
    private bool _fitting;
    private TimeSpan _began;
    private double? _encodeSeconds;

    /// <summary>
    /// The next encode begins; <paramref name="expected"/> are still to be expected, this one
    /// included. Only a number above one leaves room on the bar for an encode after it.
    /// </summary>
    internal void Begin(double expected, bool fitting)
    {
        TimeSpan now = clock();
        if (_fitting || _done > 0) _encodeSeconds = (now - _began).TotalSeconds;
        _expected = Math.Max(1, expected);
        _start = _done;
        _fitting = fitting;
        _began = now;
        if (fitting) Report(new VideoFrameRenderProgress(0, 1, 0));
    }

    public void Report(VideoFrameRenderProgress value)
    {
        int total = Math.Max(1, value.TotalFrames);
        int completed = Math.Clamp(value.CompletedFrames, 0, total);
        double own = (double)completed / total;
        _done = Math.Max(_done, _start + ((1 - _start) * own / _expected));
        double elapsed = (clock() - _began).TotalSeconds;
        double? encode = completed >= PaceFrames && elapsed >= PaceSeconds ? elapsed / own : _encodeSeconds;
        target.Report(new ExportProgress(_done, encode * (_expected - own), completed, total, _fitting));
    }
}
