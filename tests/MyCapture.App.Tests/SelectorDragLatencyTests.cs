using System.Diagnostics;
using Xunit;
using static MyCapture.App.SelectorDragLatency;

namespace MyCapture.App.Tests;

/// <summary>The drag probe's own arithmetic: which pointer sample a composed frame shows.</summary>
public sealed class SelectorDragLatencyTests
{
    private static long At(double milliseconds) => (long)(milliseconds * Stopwatch.Frequency / 1000);

    [Fact]
    public void AFrameIsAsOldAsTheSampleItShows()
    {
        // Out by 2 px per millisecond to 200, then back over the same places.
        Reading[] samples = [.. Enumerable.Range(0, 200).Select(ms => new Reading(At(ms), ms <= 100 ? ms * 2 : 400 - ms * 2))];
        // The edge is drawn one pixel inside the pointer. The last frame shows a place no sample had.
        Reading[] frames = [new(At(53.2), 99), new(At(153.5), 99), new(At(154), 98)];

        Shown[] shown = [.. Match(samples, frames, offset: 1)];

        Assert.Equal(2, shown.Length);
        Assert.Equal((100, 6), (shown[0].X, shown[0].BehindPixels));
        Assert.Equal(3.2, shown[0].AgeMs, 1);
        // On the way back the sample at 150 ms is the one shown, not the one at 50 ms.
        Assert.Equal((100, 6), (shown[1].X, shown[1].BehindPixels));
        Assert.Equal(3.5, shown[1].AgeMs, 1);
    }

    [Fact]
    public void TheEdgeIsTheLastPixelThatIsNoLongerDimmed()
    {
        byte[] dimmed = [100, 90, 80, 255, 45, 45, 45, 255, 100, 50, 25, 255, 4, 4, 4, 255];
        byte[] source = [200, 180, 160, 255, 90, 90, 90, 255, 200, 100, 50, 255, 4, 4, 4, 255];
        Assert.Equal(2, Edge([.. source[..8], .. dimmed[8..]], dimmed));
        // The colours of a composed frame may be off by a step or two.
        Assert.Equal(-1, Edge([102, 88, 80, 255, .. dimmed[4..]], dimmed));
        // A black pixel looks the same dimmed.
        Assert.Equal(3, Edge(source, dimmed));
    }
}
