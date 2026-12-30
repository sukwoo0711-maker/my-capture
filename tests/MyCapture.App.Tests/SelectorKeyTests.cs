using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Capture;
using MyCapture.App.Themes;
using MyCapture.Core.Capture;
using MyCapture.Core.Localization;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;
using Xunit;
using static MyCapture.App.Tests.WindowDetectOverlayTests;

namespace MyCapture.App.Tests;

/// <summary>
/// The keys that aim, place and adjust a region or choose what the picture shows, and the presses that move a
/// placed region, in the native selector and the WPF fallback. The pointer is a value the test holds; the
/// real mouse is never moved.
/// </summary>
public sealed class SelectorKeyTests
{
    private static readonly RectD Bounds = new(-200, 100, 1600, 900);
    private static readonly MonitorInfo Monitor = new("test", Bounds, Bounds, 96, true);
    // In frame pixels the window is (100, 80, 600, 400).
    private static readonly WindowCandidate Editor = new(new IntPtr(77), new RectD(-100, 180, 600, 400), "Editor", ProcessId: 42);
    private static readonly WindowCandidate Desktop = new(new IntPtr(78), Bounds, "Program Manager", ProcessId: 4, ClassName: "Progman");
    private static readonly RectD EditorRegion = new(100, 80, 600, 400);
    private static readonly RectD Frame = new(0, 0, 1600, 900);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ThePinKeyTakesTheHighlightedWindowOrMonitorLikeEnter(bool native) => StaTestHost.Run(() =>
    {
        foreach (bool overWindow in new[] { true, false })
        {
            using var selector = new Selector(native) { At = overWindow ? new PointD(300, 200) : new PointD(1200, 700) };
            selector.DetectWindows();
            selector.Pin();
            Confirmation pinned = Assert.Single(selector.Confirmed);
            Assert.True(pinned.Pin);
            Assert.Equal(overWindow ? EditorRegion : Frame, pinned.Region);
            Assert.Equal(overWindow ? "Editor" : string.Empty, pinned.Window);
        }

        // Nothing to pin: no window detection, a text capture, and the colour mode.
        foreach (Action<Selector> prepare in new Action<Selector>[]
        {
            selector => { },
            selector => { selector.DetectWindows(); Assert.True(selector.Press(Key.T)); },
            selector => { selector.DetectWindows(); Assert.True(selector.Press(Key.C)); },
        })
        {
            using var selector = new Selector(native) { At = new PointD(300, 200) };
            prepare(selector);
            selector.Pin();
            Assert.Empty(selector.Confirmed);
        }
    });

    [Theory]
    [InlineData(true, ModifierKeys.None)]
    [InlineData(true, ModifierKeys.Shift)]
    [InlineData(true, ModifierKeys.Control)]
    [InlineData(false, ModifierKeys.None)]
    [InlineData(false, ModifierKeys.Shift)]
    [InlineData(false, ModifierKeys.Control)]
    public void AnArrowDuringADragMovesTheCornerTheReleaseCaptures(bool native, ModifierKeys modifiers) => StaTestHost.Run(() =>
    {
        using var selector = new Selector(native) { At = new PointD(300, 200) };
        selector.Down();
        selector.At = new PointD(500, 340);
        selector.Move();
        Assert.Equal(new RectD(300, 200, 200, 140), selector.Selection);
        int step = modifiers == ModifierKeys.Control ? 10 : 1;
        Assert.True(selector.Press(Key.Right, modifiers));
        Assert.True(selector.Press(Key.Right, modifiers));
        Assert.True(selector.Press(Key.Up, modifiers));
        RectD shown = new(300, 200, 200 + (2 * step), 140 - step);
        Assert.Equal(shown, selector.Selection);
        Assert.Equal(new PointD(500 + (2 * step), 340 - step), selector.At);
        selector.Up();
        Assert.Equal(shown, Assert.Single(selector.Confirmed).Region);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void KeysAloneAimStartSizeAndConfirmARegion(bool native) => StaTestHost.Run(() =>
    {
        using var selector = new Selector(native) { At = new PointD(705, 480) };
        selector.DetectWindows();
        Assert.Equal(Frame, selector.Highlight);
        // The arrows carry the pointer, and the highlight with it, onto the window.
        Assert.True(selector.Press(Key.Left, ModifierKeys.Control));
        Assert.True(selector.Press(Key.Up));
        Assert.Equal(new PointD(695, 479), selector.At);
        Assert.Equal(EditorRegion, selector.Highlight);
        Assert.Null(selector.Selection);

        Assert.True(selector.Press(Key.Right, ModifierKeys.Shift));
        Assert.Equal(new RectD(695, 479, 2, 2), selector.Selection);
        Assert.Null(selector.Highlight);
        Assert.True(selector.Press(Key.Right, ModifierKeys.Shift | ModifierKeys.Control));
        Assert.True(selector.Press(Key.Down, ModifierKeys.Shift));
        Assert.True(selector.Press(Key.Left));
        Assert.Equal(new RectD(694, 479, 12, 3), selector.Selection);
        Assert.True(selector.Press(Key.Enter));
        Confirmation confirmed = Assert.Single(selector.Confirmed);
        Assert.Equal(new RectD(694, 479, 12, 3), confirmed.Region);
        Assert.False(confirmed.Pin);
    });

    [Theory]
    [InlineData(SelectionRatio.Free, 1599, 899, false)]
    [InlineData(SelectionRatio.Ratio16x9, 1599, 899, false)]
    [InlineData(SelectionRatio.Ratio9x16, 1599, 899, true)]
    [InlineData(SelectionRatio.Ratio16x9, 400, 300, true)]
    [InlineData(SelectionRatio.Ratio1x1, 0, 0, false)]
    public void ARegionStartedByAKeyFitsTheFrameAndTheRatio(SelectionRatio ratio, int x, int y, bool even)
    {
        foreach (double step in new[] { 1d, 10d })
        {
            RectD region = SelectionEdits.StartAt(new PointD(x, y), step, Frame, ratio, even);
            Assert.True(region.Width >= 2 && region.Height >= 2, $"{region}");
            Assert.True(region.Left >= 0 && region.Top >= 0 && region.Right <= Frame.Right && region.Bottom <= Frame.Bottom, $"{region}");
            if (x < 1000) Assert.Equal(new PointD(x, y), region.TopLeft);
            if (ratio != SelectionRatio.Free)
                Assert.True(SelectionRatios.Matches((int)region.Width, (int)region.Height, ratio), $"{region} is not {ratio}");
            if (even) Assert.True(region.Width % 2 == 0 && region.Height % 2 == 0, $"{region}");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CommaAndPeriodBringBackTheRegionsOfTheSession(bool native) => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        int reads = 0;
        using var selector = new Selector(native) { At = new PointD(300, 200) };
        selector.DetectWindows();
        // Without the owner's list the keys are not the selector's.
        Assert.False(selector.Press(Key.OemComma));
        selector.Recent = () =>
        {
            reads++;
            return
            [
                Entry(new RectD(-150, 150, 320, 180)), Entry(new RectD(0, 200, 200, 100)),
                Entry(new RectD(-150, 150, 320, 180)), Entry(new RectD(40, 240, 64, 48), "another monitor"),
                Entry(new RectD(-200, 100, 50, 40)),
            ];
        };
        RectD[] regions = [new(50, 50, 320, 180), new(200, 100, 200, 100), new(0, 0, 50, 40)];

        // Either key starts from the latest region; the list has ends instead of wrapping around.
        Expect(Key.OemPeriod, 0);
        Expect(Key.OemComma, 1);
        Expect(Key.OemComma, 2);
        Expect(Key.OemComma, 2);
        Expect(Key.OemPeriod, 1);
        Assert.Equal(1, reads);

        // It is an ordinary region now: the arrows adjust it and Enter confirms what is on the screen.
        Assert.True(selector.Press(Key.Right));
        Assert.True(selector.Press(Key.Down, ModifierKeys.Shift));
        Assert.True(selector.Press(Key.Enter));
        Assert.Equal(new RectD(201, 100, 200, 101), Assert.Single(selector.Confirmed).Region);

        void Expect(Key key, int index)
        {
            Assert.True(selector.Press(key));
            Assert.Equal(regions[index], selector.Selection);
            Assert.Equal($"최근 영역 {index + 1}/3", selector.Toast);
            Assert.Null(selector.Highlight);
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARegionThatCannotBeBroughtBackSaysWhyAndSelectsNothing(bool native) => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        foreach ((RegionHistoryEntry[] entries, string message) in new[]
        {
            (Array.Empty<RegionHistoryEntry>(), "최근 영역이 없습니다."),
            ([Entry(new RectD(40, 240, 64, 48), "another monitor")], "이전 영역의 모니터가 연결되어 있지 않습니다. 새 영역을 선택하십시오."),
        })
        {
            using var selector = new Selector(native) { At = new PointD(300, 200) };
            selector.DetectWindows();
            selector.Recent = () => entries;
            Assert.True(selector.Press(Key.OemComma));
            Assert.Equal(message, selector.Toast);
            Assert.Null(selector.Selection);
            Assert.Equal(EditorRegion, selector.Highlight);
        }

        // The recorder, the colour mode and a drag in progress leave the region alone.
        using var recorder = new Selector(native, recording: true) { Recent = () => [Entry(new RectD(0, 200, 200, 100))] };
        Assert.False(recorder.Press(Key.OemComma));
        Assert.Null(recorder.Selection);
        using var other = new Selector(native) { At = new PointD(300, 200), Recent = () => [Entry(new RectD(0, 200, 200, 100))] };
        Assert.True(other.Press(Key.C));
        Assert.False(other.Press(Key.OemComma));
        Assert.True(other.Press(Key.C));
        other.Down();
        other.At = new PointD(360, 240);
        other.Move();
        Assert.True(other.Press(Key.OemComma));
        Assert.Equal(new RectD(300, 200, 60, 40), other.Selection);
    });

    [Fact]
    public void AnEarlierRegionFollowsItsMonitorToANewPlaceAndScale()
    {
        // The monitor the region was captured on now lies elsewhere and is scaled 150 %.
        var now = new MonitorInfo("right", new RectD(1600, 0, 1920, 1080), new RectD(1600, 0, 1920, 1080), 144, false);
        var entry = new RegionHistoryEntry(new RectD(-1820, 50, 200, 100), "right", new RectD(-1920, 0, 1920, 1080), 96);
        var steps = new RecentRegionSteps();
        (RectD? region, _) = steps.Step(older: true, restart: true, () => [entry], [Monitor, now], new RectD(-200, 0, 3720, 1080));
        // 100 px from the monitor's left edge at 100 % is 150 px at 150 %, and the desktop starts at -200.
        Assert.Equal(new RectD(1600 + 150 + 200, 75, 300, 150), region);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APressInsideAPlacedRegionMovesItAndLeavesItWaiting(bool native) => StaTestHost.Run(() =>
    {
        using var selector = new Selector(native) { At = new PointD(300, 200) };
        selector.DetectWindows();
        Assert.True(selector.PlaceFixedSize(new FixedSelectionSize(1280, 720)));
        Assert.Equal(new RectD(160, 90, 1280, 720), selector.Selection);

        selector.Down();
        selector.At = new PointD(250, 260);
        selector.Move();
        Assert.Equal(new RectD(110, 150, 1280, 720), selector.Selection);
        Assert.Null(selector.Anchor);
        // The far corner stops at the edge of the frame; the size never changes.
        selector.At = new PointD(1500, 800);
        selector.Move();
        Assert.Equal(new RectD(320, 180, 1280, 720), selector.Selection);
        selector.At = new PointD(270, 230);
        selector.Up();
        Pump();
        Assert.Equal(new RectD(130, 120, 1280, 720), selector.Selection);
        Assert.Empty(selector.Confirmed);

        // Losing the mouse capture ends the move, not the region.
        selector.Down();
        selector.At = new PointD(280, 240);
        selector.Move();
        selector.LoseCapture();
        Assert.Equal(new RectD(140, 130, 1280, 720), selector.Selection);
        selector.At = new PointD(400, 400);
        selector.Move();
        Assert.Equal(new RectD(140, 130, 1280, 720), selector.Selection);

        Assert.True(selector.Press(Key.Enter));
        Assert.Equal(new RectD(140, 130, 1280, 720), Assert.Single(selector.Confirmed).Region);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APressOutsideAPlacedRegionOrOnTheWholeFrameStartsANewOne(bool native) => StaTestHost.Run(() =>
    {
        foreach (bool whole in new[] { false, true })
        {
            using var selector = new Selector(native) { At = new PointD(20, 20) };
            if (whole) Assert.True(selector.Press(Key.A, ModifierKeys.Control));
            else Assert.True(selector.PlaceFixedSize(new FixedSelectionSize(1280, 720)));
            selector.Down();
            selector.At = new PointD(120, 80);
            selector.Move();
            Assert.Equal(new RectD(20, 20, 100, 60), selector.Selection);
            Assert.Equal(new PointD(20, 20), selector.Anchor);
            selector.Up();
            Assert.Equal(new RectD(20, 20, 100, 60), Assert.Single(selector.Confirmed).Region);
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARatioChosenWhileMovingKeepsTheRegionUnderThePointer(bool native) => StaTestHost.Run(() =>
    {
        using var selector = new Selector(native) { At = new PointD(800, 450) };
        Assert.True(selector.PlaceFixedSize(new FixedSelectionSize(1280, 720)));
        selector.Down();
        Assert.True(selector.Press(Key.R));
        Assert.True(selector.Press(Key.R));
        RectD refit = selector.Selection!.Value;
        Assert.Equal(new RectD(320, 90, 960, 720), refit);
        selector.At = new PointD(810, 440);
        selector.Move();
        Assert.Equal(new RectD(330, 80, 960, 720), selector.Selection);
        selector.Up();
        Pump();
        Assert.Empty(selector.Confirmed);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BracketsMoveEverySideOfTheRegionOrTheHighlightedWindow(bool native) => StaTestHost.Run(() =>
    {
        using var selector = new Selector(native) { At = new PointD(300, 200) };
        // Nothing to size: the key is taken, and nothing appears.
        Assert.True(selector.Press(Key.OemCloseBrackets));
        Assert.Null(selector.Selection);
        selector.DetectWindows();
        Assert.True(selector.Press(Key.OemOpenBrackets));
        Assert.Equal(new RectD(101, 81, 598, 398), selector.Selection);
        Assert.True(selector.Press(Key.OemOpenBrackets, ModifierKeys.Control));
        Assert.Equal(new RectD(111, 91, 578, 378), selector.Selection);
        Assert.True(selector.Press(Key.OemCloseBrackets));
        Assert.Equal(new RectD(110, 90, 580, 380), selector.Selection);
        // It can be picked up like any other placed region, and still captures that window.
        Assert.True(selector.Press(Key.Enter));
        Confirmation confirmed = Assert.Single(selector.Confirmed);
        Assert.Equal(new RectD(110, 90, 580, 380), confirmed.Region);
        Assert.Equal("Editor", confirmed.Window);
    });

    [Fact]
    public void GrowingAndShrinkingStayInsideTheFrameAndTheRatio()
    {
        RectD corner = SelectionEdits.Inflate(new RectD(0, 5, 100, 50), 10, Frame, SelectionRatio.Free, false);
        Assert.Equal(new RectD(0, 0, 110, 65), corner);
        Assert.Equal(Frame, SelectionEdits.Inflate(Frame, 10, Frame, SelectionRatio.Free, false));
        // Two pixels are the least a selector confirms; each axis stops there by itself.
        Assert.Equal(new RectD(14, 10, 2, 11), SelectionEdits.Inflate(new RectD(10, 6, 10, 19), -4, Frame, SelectionRatio.Free, false));
        Assert.Equal(new RectD(10, 10, 3, 2), SelectionEdits.Inflate(new RectD(10, 10, 3, 2), -10, Frame, SelectionRatio.Free, false));

        foreach (SelectionRatio ratio in SelectionRatios.All.Where(item => item != SelectionRatio.Free))
        foreach (bool even in new[] { false, true })
        {
            RectD placed = SelectionRatios.PlaceFixed(new FixedSelectionSize(1280, 720), Frame, Frame, even)!.Value;
            RectD region = placed = SelectionRatios.Refit(placed, Frame, ratio, even);
            // As many presses back bring back the same region: rounding never carries it along.
            foreach (int step in new[] { -1, 1 })
            for (int press = 0; press < 150; press++) region = SelectionEdits.Inflate(region, step, Frame, ratio, even);
            Assert.Equal(placed, region);
            for (int press = 0; press < 400; press++)
            {
                RectD next = SelectionEdits.Inflate(region, -1, Frame, ratio, even);
                Assert.True(next.Width <= region.Width && next.Height <= region.Height, $"{region} → {next} ({ratio})");
                AssertFits(next, ratio, even);
                region = next;
            }
            RectD smallest = region;
            for (int press = 0; press < 1200; press++)
            {
                RectD next = SelectionEdits.Inflate(region, 1, Frame, ratio, even);
                Assert.True(next.Width >= region.Width && next.Height >= region.Height, $"{region} → {next} ({ratio})");
                AssertFits(next, ratio, even);
                region = next;
            }
            Assert.True(region.Width > smallest.Width && region.Height > smallest.Height);
        }

        static void AssertFits(RectD region, SelectionRatio ratio, bool even)
        {
            Assert.True(region.Left >= 0 && region.Top >= 0 && region.Right <= Frame.Right && region.Bottom <= Frame.Bottom, $"{region}");
            Assert.True(SelectionRatios.Matches((int)region.Width, (int)region.Height, ratio), $"{region} is not {ratio}");
            Assert.True(!even || (region.Width % 2 == 0 && region.Height % 2 == 0), $"{region} is not even");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APlacedRegionSurvivesAModeChangeAndIsStillMovable(bool native) => StaTestHost.Run(() =>
    {
        using var selector = new Selector(native) { At = new PointD(300, 200) };
        Assert.True(selector.PlaceFixedSize(new FixedSelectionSize(1280, 720)));
        Assert.True(selector.Press(Key.C));
        Assert.Null(selector.Selection);
        Assert.True(selector.Press(Key.T));
        Assert.Equal(new RectD(160, 90, 1280, 720), selector.Selection);
        selector.Down();
        // A mode change in the middle of a move ends the move and keeps the region.
        selector.At = new PointD(310, 210);
        selector.Move();
        Assert.True(selector.Press(Key.T));
        Assert.Equal(new RectD(170, 100, 1280, 720), selector.Selection);
        selector.At = new PointD(400, 400);
        selector.Move();
        Assert.Equal(new RectD(170, 100, 1280, 720), selector.Selection);
        selector.Up();
        Pump();
        Assert.Empty(selector.Confirmed);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APlacedRegionIsScrolledAtOnce(bool native) => StaTestHost.Run(() =>
    {
        // It starts 40 columns to the left of the window, and only the window scrolls.
        using var selector = new Selector(native) { At = new PointD(1200, 700), Recent = () => [Entry(new RectD(-140, 220, 400, 200))] };
        List<CaptureSelectorRequest> requests = selector.OfferScrolling();
        Assert.True(selector.Press(Key.OemComma));
        Assert.Equal(new RectD(60, 120, 400, 200), selector.Selection);
        Assert.True(selector.Press(Key.S));
        CaptureSelectorRequest request = Assert.Single(requests);
        Assert.Equal(CaptureSelectorAction.ScrollingCapture, request.Action);
        Assert.Equal(Editor.Handle, request.ScrollTarget!.Handle);
        Assert.Equal(new RectD(-100, 220, 360, 200), request.ScrollTarget.Region);
        Assert.Equal(new PointD(80, 320), request.ScrollTarget.InputPoint);
        Assert.Empty(selector.Confirmed);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APlacedRegionThatIsNotInOneWindowOnlyEntersTheScrollMode(bool native) => StaTestHost.Run(() =>
    {
        foreach (RectD region in new[]
        {
            Bounds,                      // The window is a sixth of it.
            new(-250, 200, 300, 200),    // The pointer would be in the window; half of the region is not.
            new(900, 700, 300, 200),     // On the desktop.
            // In the window, and too low to find the page again after a turn.
            new(100, 200, 300, ScrollStitchOptions.Default.MinOverlapRows),
        })
        {
            using var selector = new Selector(native) { At = new PointD(1200, 700), Recent = () => [Entry(region)] };
            List<CaptureSelectorRequest> requests = selector.OfferScrolling();
            Assert.True(selector.Press(Key.OemComma));
            Assert.NotNull(selector.Selection);
            Assert.True(selector.Press(Key.S));
            Assert.Empty(requests);
            Assert.Equal(CaptureSelectorMode.Scroll, selector.Mode);
            Assert.Null(selector.Selection);
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheWheelScrollsTheWindowUnderThePointer(bool native) => StaTestHost.Run(() =>
    {
        using var selector = new Selector(native) { At = new PointD(300, 200) };
        List<CaptureSelectorRequest> requests = selector.OfferScrolling();
        selector.Turn(-120);
        Assert.Empty(requests);
        Assert.True(selector.Press(Key.S));

        // The desktop does not scroll, and the selector says so instead of doing nothing.
        selector.At = new PointD(1200, 700);
        selector.Turn(-120);
        Assert.Empty(requests);
        Assert.Equal(UiText.Get("Text_A57954F341E2"), selector.Toast);

        // A turn in the middle of a drag belongs to nobody.
        selector.At = new PointD(300, 200);
        selector.Down();
        selector.Turn(-120);
        Assert.Empty(requests);
        selector.At = new PointD(300, 201);
        selector.Move();
        selector.Up();
        CaptureSelectorRequest clicked = Assert.Single(requests);

        using var turned = new Selector(native) { At = new PointD(300, 200) };
        requests = turned.OfferScrolling();
        Assert.True(turned.Press(Key.S));
        for (int i = 0; i < 12; i++) turned.Turn(-120);
        Assert.Empty(requests);
        Assert.True(turned.ScrollStart.IsPending);
        WaitForScrollStart(turned);
        CaptureSelectorRequest request = Assert.Single(requests);
        Assert.Equal(Editor.Handle, request.ScrollTarget!.Handle);
        Assert.Equal(Editor.ScreenBounds, request.ScrollTarget.Region);
        Assert.Equal(new PointD(100, 300), request.ScrollTarget.InputPoint);
        Assert.Equal(clicked.ScrollTarget!.Region, request.ScrollTarget.Region);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AScrollStartCannotFollowThePointerOrOutliveTheSelection(bool native) => StaTestHost.Run(() =>
    {
        using var selector = new Selector(native) { At = new PointD(300, 200) };
        List<CaptureSelectorRequest> requests = selector.OfferScrolling();
        Assert.True(selector.Press(Key.S));
        selector.Turn(-120);
        Assert.True(selector.ScrollStart.IsPending);
        selector.At = new PointD(1200, 700);
        WaitForScrollStart(selector);
        Assert.Empty(requests);

        selector.At = new PointD(300, 200);
        selector.Turn(-120);
        Assert.True(selector.ScrollStart.IsPending);
        Assert.True(selector.Press(Key.S));
        Assert.False(selector.ScrollStart.IsPending);
        Assert.True(selector.Press(Key.S));
        selector.Turn(-120);
        Assert.True(selector.ScrollStart.IsPending);
        Assert.True(selector.Press(Key.Escape));
        Assert.False(selector.ScrollStart.IsPending);
        Assert.Empty(requests);
    });

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void StartingKeyIsReleasedBeforeHandingOffToTheCapture(bool native, bool placed) => StaTestHost.Run(() =>
    {
        using var selector = new Selector(native) { At = new PointD(300, 200), Recent = () => [Entry(new RectD(-100, 220, 360, 200))] };
        List<CaptureSelectorRequest> requests = selector.OfferScrolling();
        if (placed) Assert.True(selector.Press(Key.OemComma));
        else Assert.True(selector.Press(Key.S));
        bool held = true;
        selector.ScrollStart.KeyDown = () => held;
        Assert.True(selector.Press(placed ? Key.S : Key.Enter));
        Assert.True(selector.ScrollStart.IsPending);
        Assert.Empty(requests);
        if (selector.Native is { } overlay)
        {
            _ = SendMessage(overlay.Handle, 0x0100, new IntPtr(placed ? 0x53 : 0x0D), new IntPtr(0x40000001));
            Assert.True(selector.ScrollStart.IsPending);
        }
        held = false;
        WaitForScrollStart(selector);
        Assert.Equal(Editor.Handle, Assert.Single(requests).ScrollTarget!.Handle);
    });

    [Fact]
    public void AStuckStartKeyTimesOutAndTheSelectorRemainsUsable() => StaTestHost.Run(() =>
    {
        using var selector = new Selector(true) { At = new PointD(300, 200) };
        List<CaptureSelectorRequest> requests = selector.OfferScrolling();
        Assert.True(selector.Press(Key.S));
        selector.ScrollStart.KeyDown = () => true;
        Assert.True(selector.Press(Key.Enter));
        Assert.True(selector.ScrollStart.IsPending);
        WaitForScrollStart(selector, 9);
        Assert.Empty(requests);
        Assert.Equal(UiText.Get("ScrollCapture_StartExpired"), selector.Toast);
        selector.ScrollStart.KeyDown = () => false;
        Assert.True(selector.Press(Key.Enter));
        Assert.Equal(Editor.Handle, Assert.Single(requests).ScrollTarget!.Handle);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AClickSupersedesThePendingWheelWithoutASecondStart(bool native) => StaTestHost.Run(() =>
    {
        using var selector = new Selector(native) { At = new PointD(300, 200) };
        List<CaptureSelectorRequest> requests = selector.OfferScrolling();
        Assert.True(selector.Press(Key.S));
        selector.Turn(-120);
        Assert.True(selector.ScrollStart.IsPending);
        selector.Down();
        Assert.False(selector.ScrollStart.IsPending);
        selector.Up();
        Assert.Equal(Editor.Handle, Assert.Single(requests).ScrollTarget!.Handle);
        Assert.False(selector.ScrollStart.IsPending);
    });

    [Fact]
    public void HeldSDoesNotToggleTheNativeSelectorBackToRectangle() => StaTestHost.Run(() =>
    {
        using var selector = new Selector(true) { At = new PointD(300, 200) };
        List<CaptureSelectorRequest> requests = selector.OfferScrolling();
        Assert.True(selector.Press(Key.S));
        _ = SendMessage(selector.Native!.Handle, 0x0100, new IntPtr(0x53), new IntPtr(0x40000001));
        Assert.Equal(CaptureSelectorMode.Scroll, selector.Mode);
        Assert.Empty(requests);
    });

    private static void WaitForScrollStart(Selector selector, int timeoutSeconds = 3)
    {
        Assert.True(SpinWait.SpinUntil(() =>
        {
            Pump();
            return !selector.ScrollStart.IsPending;
        }, TimeSpan.FromSeconds(timeoutSeconds)));
    }

    [Fact]
    public void TheMoveCursorShowsOnlyInsideAPlacedRegion() => StaTestHost.Run(() =>
    {
        using var selector = new Selector(native: true) { At = new PointD(20, 20) };
        NativeCaptureOverlay overlay = selector.Native!;
        IntPtr move = NativeSelectorInterop.LoadCursor(IntPtr.Zero, new IntPtr(32646));
        Assert.True(selector.PlaceFixedSize(new FixedSelectionSize(1280, 720)));
        Assert.NotEqual(move, CursorAt(20, 20));
        Assert.Equal(move, CursorAt(400, 300));
        Assert.NotEqual(move, CursorAt(1440, 300));
        // The whole frame has nowhere to move to.
        Assert.True(selector.Press(Key.A, ModifierKeys.Control));
        Assert.NotEqual(move, CursorAt(400, 300));

        IntPtr CursorAt(double x, double y)
        {
            selector.At = new PointD(x, y);
            _ = SendMessage(overlay.Handle, 0x0020, overlay.Handle, new IntPtr((0x0200 << 16) | 1));
            return NativeSelectorInterop.GetCursor();
        }
    });

    [Fact]
    public void TheMoveCursorShowsInTheFallbackToo() => StaTestHost.Run(() =>
    {
        using var selector = new Selector(native: false) { At = new PointD(20, 20) };
        CaptureOverlayView view = selector.Wpf!;
        Assert.True(selector.PlaceFixedSize(new FixedSelectionSize(1280, 720)));
        selector.Move();
        Assert.Same(Cursors.Cross, view.Cursor);
        selector.At = new PointD(400, 300);
        selector.Move();
        Assert.Same(Cursors.SizeAll, view.Cursor);
        Assert.True(selector.Press(Key.A, ModifierKeys.Control));
        selector.Move();
        Assert.Same(Cursors.Cross, view.Cursor);
    });

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void MPutsThePointerIntoThePictureOrTakesItOut(bool native, bool included) => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        using var selector = new Selector(native, pointer: Pointer, showsPointer: included) { At = new PointD(700, 500) };
        FrozenFrame first = selector.Picture;
        byte before = included ? (byte)0xEE : (byte)0x11, after = included ? (byte)0x11 : (byte)0xEE;
        Assert.Equal(before, Blue(first, 301, 202));

        Assert.True(selector.Press(Key.M));
        Assert.Equal(included ? "마우스 커서 제외" : "마우스 커서 포함", selector.Toast);
        FrozenFrame second = selector.Picture;
        Assert.Equal(!included, second.ShowsCursor);
        // Only the pointer's spot changed, and everything that reads the picture follows it.
        for (int y = 198; y < 206; y++)
        for (int x = 298; x < 308; x++)
            Assert.Equal(Pointer.Bounds.X <= x && x < 304 && Pointer.Bounds.Y <= y && y < 204 ? after : Blue(first, x, y), Blue(second, x, y));
        if (selector.Native is { } overlay)
        {
            var dimmer = (SolidColorBrush)CaptureGuidePalette.Resolve()["CaptureGuide.Dimmer"];
            using var fresh = new NativeSelectorDib(second.Bitmap, dimmer);
            Assert.Equal(Pixels(fresh), Pixels(overlay.DisplayDib!));
        }

        // The other picture is kept, so going back and forth copies nothing again.
        Assert.True(selector.Press(Key.M));
        Assert.Same(first, selector.Picture);
        Assert.Equal(included ? "마우스 커서 포함" : "마우스 커서 제외", selector.Toast);
        Assert.True(selector.Press(Key.M, ModifierKeys.Shift));
        Assert.Same(second, selector.Picture);
        if (selector.Native is null) return;
        Assert.True(selector.Press(Key.A, ModifierKeys.Control));
        Assert.True(selector.Press(Key.Enter));
        Assert.Equal(after, Blue(Assert.Single(selector.Pictures), 301, 202));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MSaysWhenThereIsNoPointerAndLeavesTheOtherModesAlone(bool native) => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        using (var selector = new Selector(native))
        {
            FrozenFrame picture = selector.Picture;
            Assert.True(selector.Press(Key.M));
            Assert.Equal("화면에 마우스 커서가 없습니다.", selector.Toast);
            Assert.Same(picture, selector.Picture);
        }
        using var recorder = new Selector(native, recording: true, pointer: Pointer);
        Assert.False(recorder.Press(Key.M));
        using var color = new Selector(native, pointer: Pointer);
        Assert.True(color.Press(Key.C));
        Assert.False(color.Press(Key.M));
        Assert.False(color.Picture.ShowsCursor);
        Assert.False(color.Press(Key.M, ModifierKeys.Control));
    });

    [Fact]
    public void TheFallbackWindowCutsThePictureTheViewShows() => StaTestHost.Run(() =>
    {
        var window = new CaptureOverlayWindow(Picture(Pointer, shown: false), abortOnFocusLoss: false, showMagnifier: false);
        CaptureSelectionCompletedEventArgs? selection = null;
        window.SelectionCompleted += (_, e) => selection = e;
        ((CaptureOverlayView)window.Content).TogglePointerInCapture();
        Assert.True(window.CurrentFrame!.ShowsCursor);
        window.CompleteSelection(new RectD(300, 200, 40, 30));
        Assert.True(selection!.Frame.ShowsCursor);
        Assert.Equal(0xEE, Blue(selection.SelectedBitmap, 1, 2));
        Assert.Equal(0x11, Blue(selection.SelectedBitmap, 20, 2));
    });

    [Fact]
    public void AGrabKeepsThePointerWhetherOrNotThePictureShowsIt()
    {
        var engine = new ScreenCaptureEngine(Microsoft.Extensions.Logging.Abstractions.NullLogger<ScreenCaptureEngine>.Instance);
        foreach (bool include in new[] { false, true })
        {
            FrozenFrame frame = engine.CaptureVirtualDesktop(include);
            Assert.Equal(include, frame.ShowsCursor);
            // Nothing to keep on a session without a visible pointer.
            if (frame.Cursor is not { } pointer) continue;
            Assert.True(pointer.Bounds.X >= 0 && pointer.Bounds.Y >= 0
                && pointer.Bounds.X + pointer.Bounds.Width <= frame.PixelWidth
                && pointer.Bounds.Y + pointer.Bounds.Height <= frame.PixelHeight, $"{pointer.Bounds}");
            FrozenFrame other = frame.WithCursorToggled();
            Assert.Equal(!include, other.ShowsCursor);
            byte[] here = Pixels(frame.Bitmap), there = Pixels(other.Bitmap);
            int stride = frame.PixelWidth * 4, inside = 0, outside = 0;
            for (int offset = 0; offset < here.Length; offset += 4)
            {
                // The fourth byte of a desktop pixel is undefined.
                if (here[offset] == there[offset] && here[offset + 1] == there[offset + 1] && here[offset + 2] == there[offset + 2]) continue;
                int x = offset % stride / 4, y = offset / stride;
                bool spot = x >= pointer.Bounds.X && x < pointer.Bounds.X + pointer.Bounds.Width
                    && y >= pointer.Bounds.Y && y < pointer.Bounds.Y + pointer.Bounds.Height;
                if (spot) inside++; else outside++;
            }
            Assert.Equal(0, outside);
            Assert.True(inside > 0, "The pointer drew nothing.");
            Assert.Equal(here, Pixels(other.WithCursorToggled().Bitmap));
        }
    }

    private static readonly CapturedCursor Pointer = new(new Int32Rect(300, 200, 4, 4),
        Enumerable.Repeat((byte)0xEE, 64).ToArray(), Enumerable.Repeat((byte)0x11, 64).ToArray());

    private static FrozenFrame Picture(CapturedCursor? pointer, bool shown)
    {
        var pixels = new byte[(int)Bounds.Width * (int)Bounds.Height * 4];
        if (pointer is not null) Array.Fill(pixels, (byte)0x11);
        BitmapSource bitmap = BitmapSource.Create((int)Bounds.Width, (int)Bounds.Height, 96, 96, PixelFormats.Bgr32, null,
            pixels, (int)Bounds.Width * 4);
        bitmap.Freeze();
        var frame = new FrozenFrame(bitmap, Bounds, null, 0) { Cursor = pointer };
        return shown ? frame.WithCursorToggled() : frame;
    }

    private static byte Blue(FrozenFrame frame, int x, int y) => Blue(frame.Bitmap, x, y);

    private static byte Blue(BitmapSource bitmap, int x, int y)
    {
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return pixel[0];
    }

    private static byte[] Pixels(BitmapSource bitmap)
    {
        var pixels = new byte[bitmap.PixelWidth * 4 * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        return pixels;
    }

    private static byte[] Pixels(NativeSelectorDib dib)
    {
        _ = NativeSelectorInterop.GdiFlush();
        var pixels = new byte[dib.ByteLength];
        Marshal.Copy(dib.Bits, pixels, 0, pixels.Length);
        return pixels;
    }

    [Fact]
    public void AKeyAnInputMethodClaimsStillReachesTheNativeSelector() => StaTestHost.Run(() =>
    {
        using var selector = new Selector(native: true) { At = new PointD(300, 200), Recent = () => [Entry(new RectD(0, 200, 200, 100))] };
        NativeCaptureOverlay overlay = selector.Native!;
        // The window takes no text, so a letter never opens a composition over the frozen screen.
        Assert.Equal(IntPtr.Zero, ImmGetContext(overlay.Handle));
        Process(0x2E); // C
        Assert.Equal(CaptureSelectorMode.Color, overlay.Mode);
        Process(0x2E);
        Assert.Equal(CaptureSelectorMode.Capture, overlay.Mode);
        Process(0x33); // comma
        Assert.Equal(new RectD(200, 100, 200, 100), overlay.Selection);
        Process(0x1B); // ]
        Assert.Equal(new RectD(199, 99, 202, 102), overlay.Selection);
        Process(0x32); // M
        Assert.Equal(UiText.Get("CapturePointer_None"), overlay.ToastMessage);

        void Process(int scanCode) => _ = SendMessage(overlay.Handle, 0x0100, new IntPtr(0xE5), new IntPtr((scanCode << 16) | 1));
    });

    private static RegionHistoryEntry Entry(RectD screen, string monitor = "test") => new(screen, monitor, Bounds, 96);

    private static void Pump() => System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
        () => { }, System.Windows.Threading.DispatcherPriority.Background);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetContext(IntPtr hwnd);

    private sealed record Confirmation(RectD Region, bool Pin, string Window);

    /// <summary>One selector of either kind over a synthetic desktop, driven through the pointer value it reads.</summary>
    private sealed class Selector : IDisposable
    {
        internal NativeCaptureOverlay? Native { get; }
        internal CaptureOverlayView? Wpf { get; }
        internal List<Confirmation> Confirmed { get; } = [];
        internal List<BitmapSource> Pictures { get; } = [];
        private PointD _screen = new(Bounds.Left + 20, Bounds.Top + 20);

        internal Selector(bool native, bool recording = false, CapturedCursor? pointer = null, bool showsPointer = false)
        {
            FrozenFrame frame = SelectorKeyTests.Picture(pointer, showsPointer);
            if (native)
            {
                Native = new NativeCaptureOverlay(Bounds, false, false)
                {
                    ReadCursor = () => _screen, PlaceCursor = Place, ReadMonitors = () => [Monitor],
                    RecordingSelection = recording, TextCaptureAvailable = true, CopyColorText = _ => Task.FromResult(true),
                    SourceWindows = [Editor, Desktop],
                };
                Native.AttachFrame(frame);
                Native.SelectionCompleted += (_, e) =>
                {
                    Confirmed.Add(new(e.BitmapRegion, e.PinRequested, e.SourceTitle));
                    Pictures.Add(e.SelectedBitmap);
                };
            }
            else
            {
                Wpf = new CaptureOverlayView(frame, showMagnifier: false)
                {
                    ReadCursor = () => _screen, PlaceCursor = Place, ReadMonitors = () => [Monitor],
                    RecordingSelection = recording, TextCaptureAvailable = true, CopyColorText = _ => Task.FromResult(true),
                    WindowCandidates = [Editor, Desktop],
                };
                Wpf.InitializePointer();
                Wpf.SelectionConfirmed += (_, e) =>
                    Confirmed.Add(new(e.BitmapRegion, e.PinRequested, e.WholeMonitor ? string.Empty : e.DetectedWindow?.Title ?? string.Empty));
            }
        }

        private bool Place(PointD point) { _screen = point; return true; }

        /// <summary>The pointer, in frame pixels.</summary>
        internal PointD At
        {
            get => _screen.Offset(-Bounds.Left, -Bounds.Top);
            set => _screen = value.Offset(Bounds.Left, Bounds.Top);
        }

        internal Func<IReadOnlyList<RegionHistoryEntry>>? Recent
        {
            set { if (Native is { } native) native.ReadRecentRegions = value; else Wpf!.ReadRecentRegions = value; }
        }

        internal FrozenFrame Picture => (Native is { } native ? native.Frame : Wpf!.Frame)!;
        internal RectD? Selection => Native is { } native ? native.Selection : Wpf!.Selection;
        internal RectD? Highlight => Native is { } native ? native.HoverRegion : Wpf!.HoverRegionForTest;
        internal string? Toast => Native is { } native ? native.ToastMessage : Wpf!.ToastMessageForTest;

        internal PointD? Anchor
        {
            get
            {
                if (Native is { } native) return native.SelectionAnchor;
                const System.Reflection.BindingFlags members = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                bool creating = typeof(CaptureOverlayView).GetField("_interaction", members)!.GetValue(Wpf)!.ToString() == "Create";
                return creating ? (PointD)typeof(CaptureOverlayView).GetField("_dragAnchor", members)!.GetValue(Wpf)! : null;
            }
        }

        internal CaptureSelectorMode Mode => Native?.Mode ?? Wpf!.Mode;
        internal ScrollStartDelay ScrollStart => Native?.ScrollStart ?? Wpf!.ScrollStart;

        /// <summary>Lets the selector hand over to a scrolling capture, and keeps what it asks for.</summary>
        internal List<CaptureSelectorRequest> OfferScrolling()
        {
            ScrollStart.KeyDown = () => false;
            var requests = new List<CaptureSelectorRequest>();
            if (Native is { } native)
            {
                native.OffersOtherActions = true;
                native.ActionRequested += (_, request) => requests.Add(request);
            }
            else
            {
                Wpf!.OffersOtherActions = true;
                Wpf.ActionRequested += (_, request) => requests.Add(request);
            }
            return requests;
        }

        internal void Turn(int delta)
        {
            if (Native is { } native) _ = SendMessage(native.Handle, 0x020A, new IntPtr(delta << 16), IntPtr.Zero);
            else Wpf!.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta) { RoutedEvent = Mouse.MouseWheelEvent });
        }

        internal void DetectWindows()
        {
            if (Native is { } native) { native.DetectWindows = true; native.RefreshHover(); }
            else { Wpf!.DetectWindows = true; Wpf.SimulatePointerMove(); }
        }

        internal bool Press(Key key, ModifierKeys modifiers = ModifierKeys.None)
        {
            if (Native is { } native) return native.HandleKey(key, modifiers);
            KeyEventArgs args = KeyArgs(key);
            Wpf!.HandleKeyDown(args, modifiers);
            return args.Handled;
        }

        internal void Pin()
        {
            if (Native is { } native) native.ConfirmSelectionAsPin(); else Wpf!.ConfirmSelectionAsPin();
        }

        internal bool PlaceFixedSize(FixedSelectionSize size) => Native?.PlaceFixedSize(size) ?? Wpf!.PlaceFixedSize(size);

        internal void Down()
        {
            if (Native is { } native) native.BeginSelection(At); else Wpf!.SimulatePointerDown();
        }

        internal void Move()
        {
            if (Native is { } native) native.MoveSelection(At); else Wpf!.SimulatePointerMove();
        }

        internal void Up()
        {
            if (Native is { } native) native.EndSelection(At);
            else { Wpf!.SimulatePointerUp(); Pump(); }
        }

        internal void LoseCapture()
        {
            if (Native is { } native) _ = SendMessage(native.Handle, 0x0215, IntPtr.Zero, IntPtr.Zero);
            else
                Invoke(Wpf!, "OnLostMouseCapture", new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.LostMouseCaptureEvent });
        }

        public void Dispose()
        {
            Native?.Close();
            Wpf?.ReleaseResources();
        }
    }
}
