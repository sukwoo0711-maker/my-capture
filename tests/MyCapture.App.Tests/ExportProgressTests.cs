using MyCapture.App.Recording;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// The progress of an export that takes several encodes: the bar only moves forward and the time
/// left is that of the whole export, not of an encode measured with the whole export's clock.
/// </summary>
public sealed class ExportProgressTests
{
    private const int Frames = 600;
    private const double EncodeSeconds = 4.4;

    private readonly List<ExportProgress> _reports = [];
    private TimeSpan _now;

    [Fact]
    public void OneEncodeFillsTheBarAndCountsItsOwnFramesDown()
    {
        ExportProgressTracker tracker = Tracker();
        tracker.Begin(1, fitting: false);
        for (int frame = 1; frame <= Frames; frame++) Advance(tracker, frame);

        Assert.Equal(1, _reports[^1].Fraction, 6);
        Assert.Equal(0, _reports[^1].RemainingSeconds!.Value, 6);
        Assert.Equal(0.5, _reports[(Frames / 2) - 1].Fraction, 6);
        Assert.Equal(EncodeSeconds / 2, _reports[(Frames / 2) - 1].RemainingSeconds!.Value, 3);
        // The first frames say nothing about the pace yet.
        Assert.Null(_reports[3].RemainingSeconds);
        Assert.All(_reports, report => Assert.False(report.Fitting));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    [InlineData(GifShareFit.MaximumEncodes, true)]
    public void SeveralEncodesOnlyMoveForward(int encodes, bool knownOver)
    {
        ExportProgressTracker tracker = Tracker();
        for (int made = 0; made < encodes; made++)
        {
            tracker.Begin(made == 0 ? Expected(knownOver) : GifShareFit.ExpectedEncodes(made), fitting: made > 0);
            for (int frame = 1; frame <= Frames; frame++)
            {
                Advance(tracker, frame);
                double left = (((encodes - made) * Frames) - frame) * EncodeSeconds / Frames;
                // An export that takes the usual number of encodes knows its end to within half of one.
                if (_reports[^1].RemainingSeconds is double shown && knownOver && encodes < GifShareFit.MaximumEncodes)
                {
                    Assert.InRange(shown, left - (0.51 * EncodeSeconds), left + (0.51 * EncodeSeconds));
                }

                // Never more than every encode the search may make.
                Assert.True((_reports[^1].RemainingSeconds ?? 0) <= GifShareFit.MaximumEncodes * EncodeSeconds);
            }
        }

        Assert.All(_reports.Zip(_reports.Skip(1)), pair => Assert.True(pair.First.Fraction <= pair.Second.Fraction, "The bar went back."));
        Assert.All(_reports, report => Assert.InRange(report.Fraction, 0, 1));
        // The bar still has room for as long as another encode may follow.
        Assert.True(encodes == GifShareFit.MaximumEncodes || _reports[^1].Fraction < 1);
        // Once the pace is known it stays on screen from one encode to the next.
        Assert.All(_reports.SkipWhile(report => report.RemainingSeconds is null), report => Assert.NotNull(report.RemainingSeconds));
        Assert.Equal(encodes > 1, _reports[^1].Fitting);
    }

    [Fact]
    public void TheEstimateDecidesHowMuchOfTheBarTheFirstEncodeGets()
    {
        const long target = 10_000_000;
        double fits = GifShareFit.ExpectedEncodes(new GifSizeEstimate(6_000_000, 7_000_000, 8_000_000, false), target);
        double unsure = GifShareFit.ExpectedEncodes(new GifSizeEstimate(8_000_000, 9_500_000, 11_000_000, false), target);
        double over = GifShareFit.ExpectedEncodes(new GifSizeEstimate(12_000_000, 14_000_000, 16_000_000, false), target);

        Assert.InRange(fits, 1.01, 1.1);
        Assert.Equal(unsure, GifShareFit.ExpectedEncodes(null, target));
        Assert.True(fits < unsure && unsure < over);
    }

    private static double Expected(bool knownOver) => GifShareFit.ExpectedEncodes(
        knownOver ? new GifSizeEstimate(12_000_000, 14_000_000, 16_000_000, false) : new GifSizeEstimate(1, 1, 1, false), 10_000_000);

    private ExportProgressTracker Tracker() => new(new Recorder(_reports.Add), () => _now);

    private void Advance(ExportProgressTracker tracker, int frame)
    {
        _now += TimeSpan.FromSeconds(EncodeSeconds / Frames);
        tracker.Report(new VideoFrameRenderProgress(frame, Frames, frame));
    }

    private sealed class Recorder(Action<ExportProgress> add) : IProgress<ExportProgress>
    {
        public void Report(ExportProgress value) => add(value);
    }
}
