using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyCapture.App.Capture;
using MyCapture.Core.Capture;
using MyCapture.Core.Localization;
using Xunit;
using static MyCapture.Tests.ScrollPainter;

namespace MyCapture.App.Tests;

/// <summary>When a scrolling capture reads the view, and that it never keeps a view that was not ready.</summary>
public sealed class AdvancedCaptureScrollRepaintTests
{
    private const int PageRows = 3000;

    [Theory]
    [InlineData(0, 100, 0, 3100)]
    [InlineData(30, 100, 0, 3600)]
    [InlineData(280, 100, 0, 6000)]
    [InlineData(550, 100, 0, 9500)]
    [InlineData(20, 0, 0, 2400)]
    [InlineData(20, 300, 0, 5300)]
    [InlineData(20, 100, 40, 4600)]
    public void View_IsReadAsSoonAsThePageStandsStill(int answer, int glide, int halt, int longest) => StaTestHost.Run(() =>
    {
        var window = new ScrolledWindow(PageRows, Page(), Header(60)) { Answer = answer, Glide = glide, Halt = halt };
        AssertCompleted(window);
        window.AssertPicture(PageRows);
        Assert.All(window.Reads, read => Assert.Equal(0, read.Top % window.RowsPerNotch));
        Assert.InRange(window.Now, 0, longest);
    });

    [Theory]
    [InlineData(1800, 0)]
    [InlineData(100, 60)]
    [InlineData(100, 120)]
    [InlineData(100, 400)]
    public void ViewThatStillMoves_LosesNoRow(int glide, int halt) => StaTestHost.Run(() =>
    {
        var window = new ScrolledWindow(PageRows, Page(), Header(60)) { Glide = glide, Halt = halt };
        AssertCompleted(window);
        window.AssertPicture(PageRows);
        Assert.Contains(window.Reads, read => read.Top % window.RowsPerNotch != 0 || halt > 0);
    });

    [Fact]
    public void VideoBesideThePage_DoesNotHoldUpEveryStep() => StaTestHost.Run(() =>
    {
        ScrolledWindow window = null!;
        window = new ScrolledWindow(PageRows, Page(right: 560), (paint, _) => paint.Picture(600, 200, 160, 120, window.Now), Header(60));
        AssertCompleted(window);
        window.AssertPart(PageRows, 0, 592);
        window.AssertPart(PageRows, 768, Width);
        Assert.InRange(window.Now, 0, 3800);
    });

    [Theory]
    [InlineData(100)]
    [InlineData(400)]
    public void ScreenThatCannotBeSampled_IsReadAfterAFixedWait(int glide) => StaTestHost.Run(() =>
    {
        var window = new ScrolledWindow(PageRows, Page(), Header(60)) { CannotLook = true, Glide = glide };
        window.OnRead = () => Assert.True(window.Turns.Count == 0 || window.Now - window.TurnedAt >= 160);
        AssertCompleted(window);
        window.AssertPicture(PageRows);
        Assert.Equal(1, window.Looks);
    });

    [Theory]
    [InlineData(200)]
    [InlineData(350)]
    [InlineData(500)]
    [InlineData(800)]
    public void RowsThatAreShownBeforeTheyArePainted_AreReadAgain(int late) => StaTestHost.Run(() =>
    {
        ScrolledWindow window = null!;
        window = new ScrolledWindow(PageRows, (paint, top) => Page(end: window.Painted)(paint, top), Header(60)) { PaintsLate = late };
        AssertCompleted(window);
        window.AssertPicture(PageRows, Page(), Header(60));
    });

    [Fact]
    public void EndOfTheViewThatIsStillBlank_IsReadAgain() => StaTestHost.Run(() =>
    {
        ScrolledWindow window = null!;
        window = new ScrolledWindow(PageRows, Page(), (paint, _) =>
        {
            if (window.Turns.Count > 0 && window.Now - window.TurnedAt < 300) paint.Fill(0, 400, Width, 200, 0xFFFFFFFF);
        }, Header(60));
        AssertCompleted(window);
        window.AssertPicture(PageRows, Page(), Header(60));
    });

    [Fact]
    public void ImageThatLoadsOnceItIsInView_IsInThePicture() => StaTestHost.Run(() =>
    {
        ScrolledWindow window = null!;
        ScrollLayer Image(Func<bool> isLoaded) => OnPage(1500, (paint, row) => paint.Picture(100, row, 500, 90, isLoaded() ? 7 : 8));
        window = new ScrolledWindow(PageRows, Page(), Image(() => window.Page.Top > 1100), Header(60));
        AssertCompleted(window);
        window.AssertPicture(PageRows, Page(), Image(() => true), Header(60));
    });

    [Theory]
    [InlineData("jump", 900, 2, "Text_39B10B03FD99")]
    [InlineData("limit", 900, 3, "Text_45E6B157C051")]
    [InlineData("input", 700, 5, "Text_257BE22416F8")]
    public void LaterFailure_OpensOnlyTheRowsThatAreCertain(string reason, int rows, int end, string message) => StaTestHost.Run(() =>
    {
        using var culture = UiText.UseLanguage("ko-KR");
        ScrolledWindow window = null!;
        window = new ScrolledWindow(PageRows, (paint, top) =>
            Page()(paint, top + (reason == "jump" && window.Turns.Count >= 3 ? 40000 : 0)), Header(60))
        {
            RefusedTurn = reason == "input" ? 2 : 0,
        };
        CaptureOutcome result = window.Run(ScrollStitchOptions.Default with { MaxOutputHeight = reason == "limit" ? 1000 : 32760 });
        Assert.True(result.IsCompleted);
        Assert.Equal(UiText.Get(message), result.Message);
        Assert.Equal(end, window.Ended["End"]);
        window.AssertPicture(rows, Page(), Header(60));
    });

    [Theory]
    [InlineData("input", "Text_B3B047802E13")]
    [InlineData("limit", "Text_E33E531B40C6")]
    public void FailureAtTheFirstStep_OpensNothing(string reason, string message) => StaTestHost.Run(() =>
    {
        using var culture = UiText.UseLanguage("ko-KR");
        var window = new ScrolledWindow(PageRows, Page(), Header(60)) { RefusedTurn = reason == "input" ? 1 : 0 };
        CaptureOutcome result = window.Run(ScrollStitchOptions.Default with { MaxOutputHeight = reason == "limit" ? 650 : 32760 });
        Assert.Equal((CaptureOutcomeKind.Failed, UiText.Get(message)), (result.Kind, result.Message));
        Assert.Null(window.Opened);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Cancel_WhileWaitingOrProcessing_TurnsNoMoreAndOpensNothing(bool whileWaiting) => StaTestHost.Run(() =>
    {
        using var cancellation = new CancellationTokenSource();
        var window = new ScrolledWindow(PageRows, Page(), Header(60));
        window.OnLook = () => { if (whileWaiting && window.Turns.Count == 1) cancellation.Cancel(); };
        window.OnRead = () =>
        {
            if (!whileWaiting && window.Turns.Count == 1)
                window.ScrollDispatcher.BeginInvoke(DispatcherPriority.Send, new Action(cancellation.Cancel));
        };
        Assert.Equal(CaptureOutcomeKind.Cancelled, window.Run(cancellation: cancellation.Token).Kind);
        Assert.Null(window.Opened);
        Assert.Single(window.Turns);
        Assert.Equal(whileWaiting ? 1 : 2, window.Reads.Count);
    });

    [Theory]
    [InlineData(1, 600)]
    [InlineData(2, 700)]
    [InlineData(4, 1200)]
    public void Enter_KeepsWhatIsStitchedAndEscapeDiscardsIt(int turn, int rows) => StaTestHost.Run(() =>
    {
        foreach (bool escapes in new[] { false, true })
        {
            using var finish = new CancellationTokenSource();
            using var cancel = new CancellationTokenSource();
            var window = new ScrolledWindow(PageRows, Page(), Header(60));
            window.OnLook = () =>
            {
                if (window.Turns.Count < turn) return;
                finish.Cancel();
                if (escapes) cancel.Cancel();
            };
            CaptureOutcome result = window.Run(cancellation: cancel.Token, finish: finish.Token);
            Assert.Equal((turn, turn), (window.Turns.Count, window.Reads.Count));
            if (escapes)
            {
                Assert.Equal(CaptureOutcomeKind.Cancelled, result.Kind);
                Assert.Null(window.Opened);
                continue;
            }

            Assert.True(result.IsCompleted);
            Assert.Empty(result.Message);
            Assert.Equal(1, window.Ended["End"]);
            window.AssertPicture(rows);
        }
    });

    [Theory]
    [InlineData("cover")]
    [InlineData("finish")]
    [InlineData("escape")]
    public void FirstExtension_SurvivesAnInterruptedImageRefresh(string action) => StaTestHost.Run(() =>
    {
        using var finish = new CancellationTokenSource();
        using var cancel = new CancellationTokenSource();
        ScrolledWindow window = null!;
        window = new ScrolledWindow(PageRows, Page(440), Header(60), Pictures(row => row < window.Painted))
        {
            PaintsLate = 400,
            IsCovered = (_, _) => action == "cover" && window.Reads.Count == 2 && window.Now > window.Reads[1].At,
        };
        window.OnTick = () =>
        {
            if (window.Reads.Count != 2) return;
            if (action == "finish") finish.Cancel();
            if (action == "escape") cancel.Cancel();
        };
        CaptureOutcome outcome = window.Run(cancellation: cancel.Token, finish: finish.Token);
        Assert.Equal(1, window.PointerReturns);
        Assert.Single(window.Turns);
        Assert.Equal(2, window.Reads.Count);
        if (action == "escape")
        {
            Assert.Equal(CaptureOutcomeKind.Cancelled, outcome.Kind);
            Assert.Null(window.Opened);
            return;
        }
        Assert.True(outcome.IsCompleted);
        Assert.Equal((action == "cover" ? 5 : 1, 1), (window.Ended["End"], window.Ended["Steps"]));
        window.AssertPicture(700, Page(440), Header(60), Pictures(row => row < Height));
    });

    [Theory]
    [InlineData("notches")]
    [InlineData("modifier")]
    [InlineData("firstImage")]
    [InlineData("replace")]
    public void Enter_StopsWithinABurstOrFirstFrameRefresh(string during) => StaTestHost.Run(() =>
    {
        using var finish = new CancellationTokenSource();
        bool hasImage = during is "firstImage" or "replace";
        var window = new ScrolledWindow(PageRows, Page(hasImage ? 440 : 40), Header(60),
            hasImage ? Pictures(_ => false) : (_, _) => { })
        {
            Redraw = 10, WheelLines = 1, RowsPerNotch = 50,
            HoldsKey = now => during == "modifier" && now < 2000,
        };
        window.OnTick = () =>
        {
            if (during != "replace" && window.Reads.Count == 1 &&
                (during != "notches" || window.Turns.Count == 1)) finish.Cancel();
        };
        window.OnRead = () => { if (during == "replace" && window.Reads.Count == 1) finish.Cancel(); };
        CaptureOutcome outcome = window.Run(finish: finish.Token);
        Assert.True(outcome.IsCompleted);
        Assert.Equal((1, 0), (window.Ended["End"], window.Ended["Steps"]));
        Assert.Equal(during == "notches" ? 1 : 0, window.Turns.Count);
        Assert.Equal(during == "replace" ? 2 : 1, window.Reads.Count);
        Assert.True(window.Now < 500);
        Assert.Equal(1, window.PointerReturns);
        window.AssertPicture(Height);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FinishDuringTheInitialRead_KeepsTheSeedUnlessEscapeWins(bool escape) => StaTestHost.Run(() =>
    {
        using var finish = new CancellationTokenSource();
        using var cancel = new CancellationTokenSource();
        var window = new ScrolledWindow(PageRows, Page(440), Header(60), Pictures(_ => false));
        window.OnRead = () =>
        {
            finish.Cancel();
            if (escape) cancel.Cancel();
        };
        CaptureOutcome result = window.Run(cancellation: cancel.Token, finish: finish.Token);
        Assert.Empty(window.Turns);
        Assert.Single(window.Reads);
        Assert.Equal(1, window.PointerReturns);
        if (escape)
        {
            Assert.Equal(CaptureOutcomeKind.Cancelled, result.Kind);
            Assert.Null(window.Opened);
        }
        else
        {
            Assert.True(result.IsCompleted);
            Assert.Equal(1, window.Ended["End"]);
            window.AssertPicture(Height);
        }
    });

    [Fact]
    public void IdleWindow_BacksOffSamplingButAllowsALateFirstMovement() => StaTestHost.Run(() =>
    {
        var idle = new ScrolledWindow(Height, Page(), Header(60));
        Assert.True(idle.Run().IsCompleted);
        Assert.InRange(idle.Looks, 3, 70);
        idle.AssertPicture(Height);

        var slow = new ScrolledWindow(PageRows, Page(), Header(60)) { WakesAt = 2300 };
        AssertCompleted(slow);
        slow.AssertPicture(PageRows);
    });

    [Fact]
    public void SlowSample_UsesTheResponseBudgetAndStillReadsTheFinalRepaint() => StaTestHost.Run(() =>
    {
        var idle = new ScrolledWindow(Height, Page(), Header(60)) { SampleMilliseconds = 80 };
        Assert.True(idle.Run().IsCompleted);
        Assert.InRange(idle.Now, 5400, 6000);
        Assert.InRange(idle.Looks, 3, 36);
        Assert.Equal(4, idle.Reads.Count);
        idle.AssertPicture(Height);

        ScrolledWindow page = null!;
        page = new ScrolledWindow(PageRows, Page(), (paint, _) =>
        {
            if (page.Turns.Count > 0 && page.Now - page.TurnedAt < 300) paint.Fill(0, 400, Width, 200, 0xFFFFFFFF);
        }, Header(60)) { SampleMilliseconds = 80 };
        AssertCompleted(page);
        page.AssertPicture(PageRows, Page(), Header(60));
    });

    [Fact]
    public void InstantSteps_ShareScreenReadsButGiveBothEndChecksTheirFullDeadline() => StaTestHost.Run(() =>
    {
        var page = new ScrolledWindow(PageRows, Page(), Header(60)) { Answer = 0, Glide = 0 };
        int looksAtEnd = 0;
        page.OnRead = () =>
        {
            if (looksAtEnd == 0 && page.Page.Top == page.Page.End) looksAtEnd = page.Looks;
        };

        AssertCompleted(page);
        page.AssertPicture(PageRows);
        Assert.True(looksAtEnd > 0);
        Assert.Equal(page.Turns.Count + 1, page.Reads.Count);
        Assert.InRange(looksAtEnd, 1, 4 + 2 * (page.Turns.Count - 3));
        Assert.InRange(page.Looks - looksAtEnd, 2, 14);
        Assert.InRange(page.Reads[^1].At - page.Reads[^2].At, 625, 630);
        Assert.InRange(page.Reads[^2].At - page.Reads[^3].At, 600, 605);
    });

    [Theory]
    [InlineData(2, 600)]
    [InlineData(2, 1180)]
    [InlineData(2, 1200)]
    [InlineData(6, 600)]
    [InlineData(6, 1180)]
    [InlineData(6, 1200)]
    public void DelayedJump_AtTheAnswerDeadline_IsStillCaptured(int afterTurn, int delay) => StaTestHost.Run(() =>
    {
        var page = new ScrolledWindow(PageRows, Page(), Header(60)) { Answer = 0, Glide = 0 };
        page.OnRead = () =>
        {
            if (page.Turns.Count == afterTurn && page.WakesAt == 0) page.WakesAt = page.Now + delay;
        };
        AssertCompleted(page);
        Assert.True(page.WakesAt > 0);
        page.AssertPicture(PageRows);
    });

    [Theory]
    [InlineData(2)]
    [InlineData(7)]
    public void FullView_ThatDisagreesWithTheBand_WaitsForTheRepaintBeforeStitching(int turn) => StaTestHost.Run(() =>
    {
        bool repaint = false;
        int firstLook = 0, looks = 0, nextLooks = 0;
        var page = new ScrolledWindow(PageRows, Page(), Header(60), (paint, _) =>
        {
            if (repaint) paint.Fill(0, Height / 2, Width, 1, 0xFFFF00FF);
        }) { Answer = 0, Glide = 0 };
        int reads = 0;
        page.OnLook = () =>
        {
            if (page.Turns.Count == turn && ++looks == 1) firstLook = page.Now;
            if (page.Turns.Count == turn + 1) nextLooks++;
        };
        page.OnRead = () =>
        {
            repaint = page.Turns.Count == turn && ++reads == 1;
            if (page.Turns.Count == turn + 1) Assert.True(nextLooks >= 2);
            if (!repaint) return;
            Assert.Equal(turn == 2 ? 2 : 1, looks);
            Assert.True(page.Now - firstLook >= (turn == 2 ? 50 : 75));
        };
        page.OnTick = () => repaint = false;
        AssertCompleted(page);
        Assert.True(reads >= 2);
        Assert.True(nextLooks >= 2);
        page.AssertPicture(PageRows);
    });

    [Theory]
    [InlineData("finish")]
    [InlineData("escape")]
    [InlineData("cover")]
    public void InterruptionDuringFullViewConfirmation_NeverAddsThePendingFrame(string action) => StaTestHost.Run(() =>
    {
        using var finish = new CancellationTokenSource();
        using var cancel = new CancellationTokenSource();
        bool covered = false;
        var page = new ScrolledWindow(PageRows, Page(), Header(60))
        {
            Answer = 0, Glide = 0,
            IsCovered = (_, _) => covered,
        };
        page.OnRead = () =>
        {
            if (page.Turns.Count != 7) return;
            if (action == "finish") finish.Cancel();
            if (action == "escape") cancel.Cancel();
            if (action == "cover") covered = true;
        };
        CaptureOutcome outcome = page.Run(cancellation: cancel.Token, finish: finish.Token);
        Assert.Equal(7, page.Turns.Count);
        Assert.Equal(1, page.PointerReturns);
        if (action == "escape")
        {
            Assert.Equal(CaptureOutcomeKind.Cancelled, outcome.Kind);
            Assert.Null(page.Opened);
            return;
        }
        Assert.True(outcome.IsCompleted);
        Assert.Equal((action == "cover" ? 5 : 1, 6), (page.Ended["End"], page.Ended["Steps"]));
        Assert.True(page.Reads[^1].Top > page.Reads[^2].Top);
        page.AssertPicture(page.Reads[^2].Top + Height);
    });

    [Fact]
    public void DesktopAlpha_IsMadeOpaqueOnlyForBgr32AndOnlyInsideTheFrame() => StaTestHost.Run(() =>
    {
        const int width = 37, stride = width * ScrollFrame.BytesPerPixel;
        byte[] packed = Enumerable.Range(0, 3 * stride).Select(i => (byte)(i * 53)).ToArray();
        byte[] spare = new byte[packed.Length + 1];
        spare[^1] = 21;
        var reusable = new ScrollFrame(width, 3, spare);
        foreach (PixelFormat format in new[] { PixelFormats.Bgr32, PixelFormats.Bgra32 })
        {
            var source = BitmapSource.Create(width, 3, 96, 96, format, null, packed, stride);
            byte[] expected = (byte[])packed.Clone();
            if (format == PixelFormats.Bgr32)
                for (int i = 3; i < expected.Length; i += 4) expected[i] = 255;
            Assert.Same(reusable, ScrollFrameBridge.ToScrollFrame(source, reusable));
            Assert.Equal(expected, spare[..^1]);
            Assert.Equal(21, spare[^1]);
        }
    });

    [Fact]
    public void ViewportBufferIsReusedAndFrozenResultOwnsItsPixels() => StaTestHost.Run(() =>
    {
        static BitmapSource View(int top) => BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgr32, null,
            Paint(top, Height, Page(), Header(60)).Pixels, Width * ScrollFrame.BytesPerPixel);

        ScrollFrame first = ScrollFrameBridge.ToScrollFrame(View(0));
        var stitcher = new ScrollStitcher(first.Width, ScrollStitchOptions.Default);
        stitcher.Append(first);
        BitmapSource snapshot = ScrollFrameBridge.ToBitmap(stitcher);
        ScrollFrame second = ScrollFrameBridge.ToScrollFrame(View(300), first);
        Assert.Same(first, second);
        Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(second).Kind);
        Assert.True(snapshot.IsFrozen);
        Assert.Equal(Paint(0, Height, Page(), Header(60)).Pixels, ScrollFrameBridge.ToScrollFrame(snapshot).Pixels);
        Assert.Equal(Paint(0, Height + 300, Page(), Header(60)).Pixels,
            ScrollFrameBridge.ToScrollFrame(ScrollFrameBridge.ToBitmap(stitcher)).Pixels);
    });

    private static void AssertCompleted(ScrolledWindow window)
    {
        CaptureOutcome result = window.Run();
        Assert.True(result.IsCompleted, result.Message);
        Assert.Empty(result.Message);
        Assert.Equal(0, window.Ended["End"]);
    }
}
