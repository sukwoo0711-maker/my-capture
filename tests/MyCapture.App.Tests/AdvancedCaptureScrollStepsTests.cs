using MyCapture.App.Capture;
using MyCapture.Core.Capture;
using MyCapture.Core.Localization;
using Xunit;
using static MyCapture.Tests.ScrollPainter;

namespace MyCapture.App.Tests;

/// <summary>Where a scrolling capture turns the wheel, how far, and where it ends.</summary>
public sealed class AdvancedCaptureScrollStepsTests
{
    private const int PageRows = 3000;
    private const uint White = 0xFFFFFFFF;

    [Fact]
    public void Page_IsOnePictureInWhichWhatFloatsIsShownOnce() => StaTestHost.Run(() =>
    {
        const int rows = 6000;
        var window = new ScrolledWindow(rows, Page(), Button(), Header(60), ScrollBar(rows));
        AssertCompleted(window);
        // The thumb stays where it was at the top of the page.
        window.AssertPicture(rows, Page(), Button(), Header(60), ScrollBar(rows, thumb: false),
            (paint, _) => paint.Fill(Width - 15, 0, 13, Height * Height / rows, 0xFFA0A0A0));
        // Every part of the page was in view twice.
        Assert.All(window.Turns, turn => Assert.InRange(turn.Notches * window.RowsPerNotch, 1, Height / 2));
        Assert.False(window.HasPointer);
    });

    [Theory]
    [InlineData(1)]
    [InlineData(1.5)]
    [InlineData(2.5)]
    public void ScrollBarAtTheScaleOfTheDisplay_ShowsOnlyItsFirstThumb(double scale) => StaTestHost.Run(() =>
    {
        int width = (int)(17 * scale), left = Width - width, track = Height - width * 2;
        var window = new ScrolledWindow(PageRows, Page(), Track, Thumb) { Scale = scale, RowsPerNotch = (int)(100 * scale) };
        AssertCompleted(window);
        window.AssertPicture(PageRows, Page(), Track,
            (paint, _) => paint.Fill(left + width / 4, width, width / 2, track * Height / PageRows, 0xFF8B8B8B));

        void Track(ScrollPainter paint, int top) => paint.Fill(left, 0, width, paint.Rows, 0xFFFCFCFC);

        // The thumb, and the arrow below it.
        void Thumb(ScrollPainter paint, int top)
        {
            paint.Fill(left + width / 4, width + top * track / PageRows, width / 2, track * Height / PageRows, 0xFF8B8B8B);
            for (int row = 0; row < width / 4; row++) paint.Fill(left + width / 4 + row, Height - width * 3 / 4 + row, width / 2 - row * 2, 1, 0xFF8B8B8B);
        }
    });

    // As a list of WPF does: it goes on by whole lines, so that a notch moves some of them a row more than others.
    [Theory]
    [InlineData(17.25, 5)]
    [InlineData(18.96, 3)]
    [InlineData(19.96, 5)]
    public void LinesThatAreNotAWholeNumberOfRowsHigh_AreAllInThePicture(double pitch, int wheelLines) => StaTestHost.Run(() =>
    {
        const int gone = 170, names = 40;
        int unit = (int)Math.Ceiling(pitch);
        var window = new ScrolledWindow(Height + gone * unit, Lines) { RowsPerNotch = wheelLines * unit, WheelLines = wheelLines, Glide = 0 };
        AssertCompleted(window);
        var bitmap = Assert.IsType<AdvancedSelection>(window.Opened).Frame.Bitmap;
        byte[] picture = new byte[Width * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(picture, Width * 4, 0);
        for (int line = 0, row = names; line < gone + (Height - names) / unit; line++)
        {
            byte[] words = ScrollPainter.Paint(line * unit, names + 14, Lines).Pixels[((names + 4) * Width * 4)..];
            int found = Enumerable.Range(row, unit + 2).FirstOrDefault(at => picture.AsSpan(at * Width * 4).StartsWith(words));
            Assert.True(found > 0, $"Line {line} is not whole after row {row}.");
            row = found + 10;
        }

        int Place(int at) => names + (int)Math.Round(at * pitch);

        void Lines(ScrollPainter paint, int top)
        {
            for (int at = 0; Place(at) < paint.Rows; at++)
            {
                paint.Text(12, Place(at) + 4, top / unit + at, 6);
                paint.Text(120, Place(at) + 4, 3000 + (top / unit + at) * 7, 40);
                paint.Fill(0, Place(at + 1) - 1, Width, 1, 0xFFDDE1E8);
            }

            Header(names)(paint, 0);
        }
    });

    // As apps from the Store do.
    [Fact]
    public void WindowThatTakesNoMessages_IsCapturedWithTheRealWheel() => StaTestHost.Run(() =>
    {
        var window = new ScrolledWindow(PageRows, Page(), Button(), Header(60)) { TakesNoMessages = true, Pointer = (200, 300) };
        AssertCompleted(window);
        window.AssertPicture(PageRows);
        Assert.Equal((200, 300), (window.Turns[1].X, window.Turns[1].Y));
        Assert.Equal((true, 1), (window.HasPointer, window.PointerReturns));
    });

    // As those of WPF do.
    [Fact]
    public void WindowThatTakesOneNotchAtATime_IsScrolledAsFarInEachStep() => StaTestHost.Run(() =>
    {
        ScrolledWindow window = Capture(redraw: 15), other = Capture(redraw: 0);
        Assert.All(window.Turns, turn => Assert.Equal(1, turn.Notches));
        Assert.Equal(other.Turns.Sum(turn => turn.Notches), window.Turns.Count);
        Assert.Equal(other.Reads.Select(read => read.Top), window.Reads.Select(read => read.Top));

        static ScrolledWindow Capture(int redraw)
        {
            var window = new ScrolledWindow(PageRows, Page(), Button(), Header(60)) { RowsPerNotch = 48, Redraw = redraw };
            AssertCompleted(window);
            window.AssertPicture(PageRows);
            return window;
        }
    });

    [Fact]
    public void Cancellation_GivesThePointerBack() => StaTestHost.Run(() =>
    {
        using var cancellation = new CancellationTokenSource();
        var window = new ScrolledWindow(PageRows, Page()) { TakesNoMessages = true };
        window.OnTick = () => { if (window.Page.Top > 500) cancellation.Cancel(); };
        Assert.Equal(CaptureOutcomeKind.Cancelled, window.Run(cancellation: cancellation.Token).Kind);
        Assert.Equal((true, 1), (window.HasPointer, window.PointerReturns));
        Assert.Null(window.Opened);
    });

    // The rows that light up are different ones in each view.
    [Theory]
    [InlineData(false, 100, 100)]
    [InlineData(false, 100, 560)]
    [InlineData(false, 37, 300)]
    [InlineData(true, 100, 100)]
    [InlineData(true, 100, 560)]
    [InlineData(true, 37, 300)]
    public void WhatLightsUpUnderThePointer_IsNotInThePicture(bool takesNoMessages, int rowsPerNotch, int pointer) => StaTestHost.Run(() =>
    {
        ScrolledWindow window = null!;
        window = new ScrolledWindow(PageRows, (paint, top) => window.LightUp(paint, top), Page(), Header(60))
            { TakesNoMessages = takesNoMessages, RowsPerNotch = rowsPerNotch, Pointer = (300, pointer), Dim = takesNoMessages ? 90 : 230 };
        AssertCompleted(window);
        window.AssertPicture(PageRows);
        Assert.Equal(1, window.PointerReturns);
    });

    [Fact]
    public void PointerThatTheUserMoves_IsHiddenAgain() => StaTestHost.Run(() =>
    {
        ScrolledWindow window = null!;
        window = new ScrolledWindow(PageRows, (paint, top) => window.LightUp(paint, top), Page(), Header(60))
            { OnTick = () => { if (window.Now % 385 == 0) window.MovePointer(); } };
        AssertCompleted(window);
        window.AssertPicture(PageRows);
    });

    [Theory]
    [InlineData(100, 3)]
    [InlineData(30, 3)]
    [InlineData(10, 3)]
    [InlineData(300, 3)]
    [InlineData(500, 3)]
    [InlineData(33, 1)]
    [InlineData(333, 10)]
    public void NotchOfAnyLength_ShowsEveryRow(int rowsPerNotch, int wheelLines) => StaTestHost.Run(() =>
    {
        var window = new ScrolledWindow(PageRows, Page(), Header(60)) { RowsPerNotch = rowsPerNotch, WheelLines = wheelLines };
        AssertCompleted(window);
        window.AssertPicture(PageRows);
        Assert.InRange(window.Turns.Count, 7, 26);
    });

    [Theory]
    [InlineData(54)]
    [InlineData(150)]
    public void PointerAnywhere_ShowsEveryRow(int rowsPerNotch) => StaTestHost.Run(() =>
    {
        foreach ((int, int) pointer in new[] { (3, 62), (796, 64), (400, 30), (400, 597), (5, 595), (797, 400) })
        {
            var window = new ScrolledWindow(2437, Page(), Button(), Header(60)) { RowsPerNotch = rowsPerNotch, Pointer = pointer };
            AssertCompleted(window);
            window.AssertPicture(2437);
        }
    });

    // With steps of half the window some rows would be behind it both before and after a step.
    // It takes up more of the window on a small display, and where the display is scaled up.
    // Some headers are not there before the page has moved that far.
    [Theory]
    [InlineData(59, 0)]
    [InlineData(139, 0)]
    [InlineData(219, 0)]
    [InlineData(139, 500)]
    [InlineData(219, 800)]
    public void HeaderOfAnyHeight_IsNotTakenForTheFrameOfABox(int rows, int from) => StaTestHost.Run(() =>
    {
        ScrollLayer header = Header(rows);
        var window = new ScrolledWindow(PageRows, Plan, (paint, top) =>
        {
            if (top >= from) header(paint, top);
        });
        AssertCompleted(window);
        window.AssertPicture(PageRows);
        // What may be a box is scrolled back, and the wheel turned beside it.
        Assert.DoesNotContain(window.Turns, turn => turn.Notches < 0);

        // Each task has a color, and there is no space between them. Some begin right below the header.
        static void Plan(ScrollPainter paint, int top)
        {
            for (int task = top / 40; task * 40 < top + paint.Rows; task++)
                paint.Fill(40 + task * 37 % 240, task * 40 - top, 280 + task * 53 % 200, 40, 0xFF000000 | ScrollPainter.Mix((uint)task) >> 8);
        }
    });

    [Fact]
    public void LargePanelOverThePage_IsScrolledInShorterSteps() => StaTestHost.Run(() =>
    {
        ScrollLayer panel = (paint, _) => paint.Picture(440, paint.Rows - 320, 340, 300, 60000);
        var window = new ScrolledWindow(PageRows, Page(), panel, Header(60));
        AssertCompleted(window);
        window.AssertPicture(PageRows);
        Assert.All(window.Turns, turn => Assert.InRange(turn.Notches, 1, 2));
    });

    [Fact]
    public void StepThatWentTooFar_GoesBackAndTakesHalf() => StaTestHost.Run(() =>
    {
        var window = new ScrolledWindow(PageRows, Page(), Header(60)) { RowsPerNotch = 300, WheelLines = 1 };
        AssertCompleted(window);
        window.AssertPicture(PageRows);
        Assert.Equal([3, -3, 1], window.Turns.Take(3).Select(turn => turn.Notches));
    });

    [Theory]
    [InlineData(900, 3)]
    [InlineData(540, -1)]
    public void NotchFartherThanTheView_OpensTheFirstViewWithAMessage(int rowsPerNotch, int wheelLines) => StaTestHost.Run(() =>
    {
        var window = new ScrolledWindow(PageRows, Page(), Header(60)) { RowsPerNotch = rowsPerNotch, WheelLines = wheelLines };
        AssertEnds(window, 2, "Text_815E84CD61AB");
        window.AssertPicture(Height);
    });

    [Fact]
    public void WindowThatDoesNotScroll_OpensWhatItShowsWithAMessage() => StaTestHost.Run(() =>
    {
        var window = new ScrolledWindow(Height, Page(), Header(60));
        AssertEnds(window, 0, "Text_D613D66285DC");
        window.AssertPicture(Height);
        Assert.Equal(1, window.PointerReturns);
        Assert.InRange(window.Now, 0, 5500);
    });

    [Theory]
    [InlineData(500, true)]
    [InlineData(1100, true)]
    [InlineData(3000, true)]
    [InlineData(6000, false)]
    public void WindowThatWakesUpSlowly_IsWaitedFor(int wakesAt, bool isCaptured) => StaTestHost.Run(() =>
    {
        var window = new ScrolledWindow(PageRows, Page(), Header(60)) { WakesAt = wakesAt };
        if (isCaptured) AssertCompleted(window);
        else AssertEnds(window, 0, "Text_D613D66285DC");
        window.AssertPicture(isCaptured ? PageRows : Height);
    });

    // A page that starts something heavy on the way answers nothing until it is done, and then everything at once.
    [Theory]
    [InlineData(500)]
    [InlineData(800)]
    [InlineData(1100)]
    public void WindowThatIsBusyForAWhile_IsStillCapturedToTheEnd(int busy) => StaTestHost.Run(() =>
    {
        var window = new ScrolledWindow(PageRows, Page(), Header(60));
        window.OnRead = () =>
        {
            if (window.Turns.Count == 3 && window.WakesAt == 0) window.WakesAt = window.Now + busy;
        };
        AssertCompleted(window);
        window.AssertPicture(PageRows);
        Assert.NotEqual(0, window.WakesAt);
    });

    // Something else may change at the same time: nothing, a picture that is sharpened, or an advertisement
    // under the pointer.
    [Theory]
    [InlineData(0, 0)]
    [InlineData(100, 1)]
    [InlineData(240, 120)]
    public void PageThatLoadsMoreAtItsEnd_IsCapturedToTheNewEnd(int row, int height) => StaTestHost.Run(() =>
    {
        ScrolledWindow window = null!;
        int since = 0, loaded = 0;
        ScrollLayer changes = (paint, top) =>
        {
            for (int end = 0; end < 3; end++) paint.Fill(300, 900 + end * 900 + row - top, 200, height, end < loaded ? 0xFF3050A0 : 0xFF8890A0);
        };
        window = new ScrolledWindow(1500, (paint, top) => Page(end: window.Page.Rows - 60)(paint, top), changes, Header(60));
        window.OnTick = () =>
        {
            since = window.Page.Top == window.Page.End ? since + 5 : 0;
            if (since < 400 || loaded == 2) return;
            window.Page.Rows += 900;
            loaded++;
        };
        AssertCompleted(window);
        window.AssertPicture(3300);
    });

    // Until then, most pages show an empty box where an image will be, and others nothing at all.
    [Theory]
    [InlineData(0xFFE9ECEF, 200, 100, 140)]
    [InlineData(0xFFE9ECEF, 300, 100, 220)]
    [InlineData(0xFFE9ECEF, 300, 150, 140)]
    [InlineData(0xFFE9ECEF, 900, 54, 300)]
    [InlineData(0xFFE9ECEF, 1800, 100, 220)]
    [InlineData(White, 250, 100, 220)]
    [InlineData(White, 350, 120, 180)]
    [InlineData(White, 300, 100, 260)]
    [InlineData(White, 400, 54, 220)]
    public void ImagesThatLoadOnlyOnceInView_AreInThePicture(uint place, int loads, int rowsPerNotch, int height) => StaTestHost.Run(() =>
    {
        ScrolledWindow window = null!;
        window = new ScrolledWindow(PageRows, Page(440), Pictures(row => row < window.Painted, height, place), Header(60))
            { PaintsLate = loads, RowsPerNotch = rowsPerNotch };
        AssertCompleted(window);
        window.AssertPicture(PageRows, Page(440), Pictures(_ => true, height), Header(60));
    });

    // The capture may begin while the page still loads those of its first view.
    [Theory]
    [InlineData(150)]
    [InlineData(500)]
    [InlineData(800)]
    [InlineData(1000)]
    public void ImagesThatLoadOneAfterAnother_AreInThePicture(int each) => StaTestHost.Run(() =>
    {
        ScrolledWindow window = null!;
        window = new ScrolledWindow(PageRows, Page(440), Pictures(row => row / 244 * each <= window.Now), Header(60));
        AssertCompleted(window);
        window.AssertPicture(PageRows, Page(440), Pictures(_ => true), Header(60));
    });

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void BoxesThatAreEmptyInTheFirstView_AreWaitedForOnce(int laterOnes) => StaTestHost.Run(() =>
    {
        ScrolledWindow window = Capture(row => row >= Height && laterOnes == 1), other = Capture(_ => true);
        // The other capture looks out for images that come late while it scrolls.
        Assert.InRange(window.Now - other.Now, 0, 500);

        static ScrolledWindow Capture(Func<int, bool> isLoaded)
        {
            var window = new ScrolledWindow(PageRows, Page(440), Pictures(isLoaded), Header(60));
            AssertCompleted(window);
            window.AssertPicture(PageRows);
            return window;
        }
    });

    [Theory]
    [InlineData(5)]
    [InlineData(1)]
    public void ImagesThatNeverLoad_AreNotWaitedForAgainAndAgain(int every) => StaTestHost.Run(() =>
    {
        ScrolledWindow window = Capture(row => row / 244 % every != 1 % every), other = Capture(_ => true);
        Assert.InRange(window.Now - other.Now, 1000, 1000 + window.Turns.Count * 400);

        static ScrolledWindow Capture(Func<int, bool> isLoaded)
        {
            // The first view has had time to load all of its images.
            var window = new ScrolledWindow(PageRows * 2, Page(440), Pictures(row => row < Height || isLoaded(row)), Header(60));
            AssertCompleted(window);
            window.AssertPicture(PageRows * 2);
            return window;
        }
    });

    // With such a key the wheel would zoom the page or scroll it to the side. Someone may be typing elsewhere.
    [Fact]
    public void KeyThatIsDownNowAndThen_HoldsBackTheWheel() => StaTestHost.Run(() =>
    {
        var window = new ScrolledWindow(PageRows, Page(), Header(60)) { HoldsKey = now => now / 170 % 3 == 0 };
        AssertCompleted(window);
        window.AssertPicture(PageRows);
    });

    [Fact]
    public void AKeyPressedDuringTheTurnAndReleasedImmediatelyStillYieldsBeforeRetry() => StaTestHost.Run(() =>
    {
        int refused = -1, retried = -1;
        ScrolledWindow window = null!;
        window = new ScrolledWindow(PageRows, Page(), Header(60))
        {
            RefusedTurn = 2,
            HoldsKey = now =>
            {
                if (window.Turns.Count != 2) return false;
                if (refused < 0)
                {
                    refused = now;
                    return true;
                }
                if (retried < 0) retried = now;
                return false;
            },
        };
        AssertCompleted(window);
        Assert.True(refused >= 0 && retried > refused);
        Assert.Equal(1, window.PointerUncovers);
        window.AssertPicture(PageRows);
    });

    [Fact]
    public void KeyThatStaysDown_OpensWhatIsThereWithAMessage() => StaTestHost.Run(() =>
    {
        var window = new ScrolledWindow(PageRows, Page(), Header(60)) { HoldsKey = now => now > 500 };
        AssertEnds(window, 5, "Text_257BE22416F8");
        window.AssertPicture(Height + window.Page.Top);
        Assert.InRange(window.Page.Top, 100, PageRows / 2);
        Assert.InRange(window.Now, 5000, 15000);
    });

    // The real wheel needs the pointer, but nothing pulls it out of the user's hand.
    [Theory]
    [InlineData(1500, int.MaxValue)]
    [InlineData(260, 1300)]
    public void MouseThatMovesNowAndThen_HoldsBackTheRealWheel(int moves, int every) => StaTestHost.Run(() =>
    {
        var window = new ScrolledWindow(PageRows, Page(), Header(60)) { TakesNoMessages = true, MovesMouse = now => now % every < moves };
        AssertCompleted(window);
        window.AssertPicture(PageRows);
        Assert.Equal((true, 1), (window.HasPointer, window.PointerReturns));
    });

    [Fact]
    public void MouseThatNeverRests_OpensWhatIsThereWithAMessage() => StaTestHost.Run(() =>
    {
        var window = new ScrolledWindow(PageRows, Page(), Header(60)) { TakesNoMessages = true, MovesMouse = now => now > 2500 };
        AssertEnds(window, 5, "Text_257BE22416F8");
        window.AssertPicture(Height + window.Page.Top);
        Assert.InRange(window.Page.Top, 100, PageRows / 2);
        Assert.InRange(window.Now, 8000, 17500);
    });

    [Fact]
    public void MouseThatNeverRests_DoesNotMatterToAWindowThatTakesMessages() => StaTestHost.Run(() =>
    {
        ScrolledWindow window = new(PageRows, Page(), Header(60)) { MovesMouse = _ => true }, still = new(PageRows, Page(), Header(60));
        AssertCompleted(window);
        window.AssertPicture(PageRows);
        Assert.False(window.HasPointer);
        AssertCompleted(still);
        Assert.InRange(window.Now, still.Now, still.Now + 1000);
    });

    // Nothing lights up any more soon after the hand has stopped, and not when it moves a little later on.
    [Fact]
    public void MouseThatStopsMoving_IsWaitedForAgain() => StaTestHost.Run(() =>
    {
        var lit = new List<int>();
        ScrolledWindow window = null!;
        window = new ScrolledWindow(PageRows, Page(), Header(60))
            { MovesMouse = now => now is < 1500 or (> 2200 and < 2300), OnRead = () => { if (window.IsLitUp) lit.Add(window.Now); } };
        AssertCompleted(window);
        window.AssertPicture(PageRows);
        Assert.InRange(window.Now, 2700, 20000);
        Assert.InRange(lit[^1], 800, 2000);
    });

    [Fact]
    public void MostViews_OpensThemWithAMessage() => StaTestHost.Run(() =>
    {
        using var culture = UiText.UseLanguage("ko-KR");
        var window = new ScrolledWindow(PageRows, Page(), Header(60));
        CaptureOutcome result = window.Run(maxFrames: 3);
        Assert.Equal((CaptureOutcomeKind.Completed, UiText.Format("Text_8C99A8AB9C4C", 3)), (result.Kind, result.Message));
        Assert.Equal((4, 2), (window.Ended["End"], window.Ended["Steps"]));
        window.AssertPicture(900);
    });

    // A box that scrolls by itself: a list in a page, or a page in an app.

    [Theory]
    [InlineData(200, 220, 400, 260)]
    [InlineData(200, 420, 400, 160)]
    [InlineData(0, 220, Width, 260)]
    [InlineData(0, 400, Width, 320)]
    [InlineData(0, 900, Width, 320)]
    [InlineData(100, 1300, 600, 440)]
    public void BoxUnderThePointer_IsLeftAsItWasAndThePageIsCaptured(int left, int row, int width, int height) => StaTestHost.Run(() =>
    {
        var box = new ScrolledWindow.Box(left, row, width, height, 900);
        var window = new ScrolledWindow(PageRows, Page(), box.Paint, Header(60)) { Boxes = [box] };
        AssertCompleted(window);
        Assert.Equal(0, box.Content.Top);
        window.AssertPicture(PageRows);
        Assert.Equal(false, window.Ended["FollowsBox"]);
    });

    // What moves in it does not tell where the box ends, and so where the page is.
    [Theory]
    [InlineData(0, 60)]
    [InlineData(0, 130)]
    [InlineData(0, 260)]
    [InlineData(0, 420)]
    [InlineData(150, 260)]
    public void BoxWithLinesOfText_IsLeftAsItWasWhereverItIs(int left, int height) => StaTestHost.Run(() =>
    {
        foreach ((int row, int pointer) in new[] { (273, 300), (386, 150), (612, 470), (951, 300), (1177, 470), (1516, 150), (1742, 300) })
        {
            var box = new ScrolledWindow.Box(left, row, Width - 2 * left, height, 900);
            var window = new ScrolledWindow(2600, Page(), box.PaintText, Header(60)) { Boxes = [box], Pointer = (400, pointer) };
            AssertLeft(window, box, 2600);
        }
    });

    [Theory]
    [InlineData(290, 400, 260)]
    [InlineData(240, 560, 260)]
    [InlineData(240, 560, 400)]
    public void BoxInAnApp_IsLeftAsItWasWhereverItIs(int left, int width, int height) => StaTestHost.Run(() =>
    {
        // The wheel does nothing over the list of folders and the bars.
        ScrollLayer folders = (paint, _) =>
        {
            paint.Fill(0, 60, 240, paint.Rows, 0xFFF0F2F6);
            for (int folder = 0; folder < 9; folder++) paint.Text(20, 90 + folder * 30, 52000 + folder, 18);
        };
        foreach ((int row, int pointer) in new[] { (197, 150), (283, 300), (406, 470), (531, 300), (654, 470), (777, 150), (960, 300) })
        {
            var box = new ScrolledWindow.Box(left, row, width, height, 900);
            var window = new ScrolledWindow(1500, Page(260, 760), box.PaintText, folders, Header(60), StatusBar(24))
                { Boxes = [box], Pointer = (460, pointer), Swallows = (x, y) => x < 240 || y is < 60 or >= Height - 24 };
            AssertLeft(window, box, 1500);
        }
    });

    [Theory]
    [InlineData(0, 380)]
    [InlineData(30, 440)]
    [InlineData(70, 520)]
    [InlineData(100, 300)]
    [InlineData(100, 440)]
    [InlineData(150, 260)]
    [InlineData(160, 200)]
    [InlineData(250, 260)]
    public void BoxInTheLastView_IsLeftAsItWas(int above, int height) => StaTestHost.Run(() =>
    {
        foreach (int rows in new[] { 2400, 2575, 2950 })
        {
            var box = new ScrolledWindow.Box(0, rows - Height + above, Width, height, 900);
            AssertLeft(new ScrolledWindow(rows, Page(), box.Paint, Header(60)) { Boxes = [box] }, box, rows);
        }
    });

    // Two viewports do not tell a banner that has only now come up from the page below a box, but the wheel does.
    [Theory]
    [InlineData(100, false)]
    [InlineData(150, false)]
    [InlineData(240, false)]
    [InlineData(340, false)]
    [InlineData(150, true)]
    [InlineData(240, true)]
    [InlineData(340, true)]
    public void BannerThatComesUpLater_IsAtTheEndOfTheWholePage(int rows, bool swallows) => StaTestHost.Run(() =>
    {
        ScrolledWindow window = null!;
        ScrollLayer banner = (paint, top) =>
        {
            if (window.Page.Top > 500 || paint.Rows > Height) paint.Picture(0, paint.Rows - rows, Width, rows, 60000);
        };
        window = new ScrolledWindow(PageRows, Page(4, Width - 4), banner, Header(60))
            { Swallows = (_, y) => swallows && window.Page.Top > 500 && y >= Height - rows };
        AssertCompleted(window);
        window.AssertPicture(PageRows);
        Assert.Equal(false, window.Ended["FollowsBox"]);
        // It comes up once, so it is looked into once.
        Assert.InRange(window.Turns.Count(turn => turn.Notches < 0), 0, 3);
    });

    [Theory]
    [InlineData(380, 80)]
    [InlineData(700, 100)]
    [InlineData(690, 100)]
    public void MenuThatStopsRightAtTheEndOfAStep_StaysBesideThePage(int row, int stick) => StaTestHost.Run(() =>
    {
        var window = new ScrolledWindow(PageRows, Page(260), Menu(20, 200, 9, row, stick), Header(60));
        AssertCompleted(window);
        window.AssertPicture(PageRows, Page(260), Menu(20, 200, 9, row, 0), Header(60));
        Assert.Equal(false, window.Ended["FollowsBox"]);
    });

    [Fact]
    public void PlaceBesideABoxThatAnotherWindowCovers_GetsNoInput() => StaTestHost.Run(() =>
    {
        var box = new ScrolledWindow.Box(200, 220, 400, 260, 900);
        var window = new ScrolledWindow(PageRows, Page(), box.Paint, Header(60)) { Boxes = [box], IsCovered = (x, _) => x < 200 };
        AssertCompleted(window);
        window.AssertPicture(PageRows);
        Assert.Contains(window.Turns, turn => turn.X >= 600);
        Assert.DoesNotContain(window.Turns, turn => turn.X < 200);
    });

    [Theory]
    [InlineData(60, 540)]
    [InlineData(160, 380)]
    public void BoxThatFillsMostOfTheWindow_IsCapturedToItsEnd(int row, int height) => StaTestHost.Run(() =>
    {
        const int rows = 2400, left = 200;
        var box = new ScrolledWindow.Box(left, row, Width - left, height, rows, stays: true);
        var window = new ScrolledWindow(Height, Page(20, 180), Header(60), box.Paint) { Boxes = [box] };
        AssertCompleted(window);
        var whole = new ScrolledWindow.Box(left, row, Width - left, rows, rows, stays: true);
        window.AssertPart(Height - height + rows, 208, Width, Header(60), whole.Paint);
    });

    [Theory]
    [InlineData(200)]
    [InlineData(300)]
    public void OnlyBoxThatScrolls_IsCapturedToItsEnd(int height) => StaTestHost.Run(() =>
    {
        const int rows = 1500, left = 200, row = 200, width = 400;
        var box = new ScrolledWindow.Box(left, row, width, height, rows, stays: true);
        var window = new ScrolledWindow(Height, Page(), Header(60), box.Paint) { Boxes = [box] };
        AssertCompleted(window);
        Assert.Equal(true, window.Ended["FollowsBox"]);
        window.AssertPart(Height - height + rows, 208, 592, Unrolled(left, row, width, height, rows));
    });

    // Most of what the user pointed at is the box, and the page goes on below it.
    [Theory]
    [InlineData(100, 440)]
    [InlineData(160, 420)]
    public void BoxThatFillsMostOfTheFirstView_IsCapturedToItsEndAndSoIsThePage(int row, int height) => StaTestHost.Run(() =>
    {
        const int rows = 900;
        var box = new ScrolledWindow.Box(0, row, Width, height, rows);
        var window = new ScrolledWindow(PageRows, Page(), box.Paint, Header(60)) { Boxes = [box] };
        AssertCompleted(window);
        Assert.Equal(box.Content.End, box.Content.Top);
        window.AssertPicture(PageRows - height + rows, Unrolled(0, row, Width, height, rows));
    });

    [Fact]
    public void MenuUnderThePointer_EndsWithTheMenu() => StaTestHost.Run(() =>
    {
        const int rows = 1500;
        var menu = new ScrolledWindow.Box(20, 80, 160, 500, rows, stays: true);
        var window = new ScrolledWindow(PageRows, Page(220), Header(60), menu.Paint) { Boxes = [menu], Pointer = (100, 300) };
        AssertCompleted(window);
        Assert.Equal(menu.Content.End, menu.Content.Top);
        var whole = new ScrolledWindow.Box(20, 80, 160, rows, rows, stays: true);
        window.AssertPart(1600, 32, 176, Header(60), whole.Paint);
    });

    [Fact]
    public void EndOfTheCapture_IsLoggedInNumbers() => StaTestHost.Run(() =>
    {
        var window = new ScrolledWindow(PageRows, Page(), Header(60));
        AssertCompleted(window);
        // The log file keeps no text of a message and at most eight of its values.
        Assert.InRange(window.Ended.Count, 1, 8);
        Assert.All(window.Ended.Values, value => Assert.True(value is int or bool, $"{value} is not kept."));
        Assert.Equal((Width, Height, 1000), (window.Ended["Width"], window.Ended["Height"], window.Ended["Rows"]));
    });

    // What is above a box, then all that is in it, then what is below it.
    private static ScrollLayer[] Unrolled(int left, int row, int width, int height, int rows) =>
    [
        (paint, _) => Page()(paint, height - rows), (paint, _) => paint.Fill(0, 0, Width, row + height, White),
        Page(end: row), Header(60), new ScrolledWindow.Box(left, row, width, rows, rows).Paint,
    ];

    private static void AssertLeft(ScrolledWindow window, ScrolledWindow.Box box, int rows)
    {
        AssertCompleted(window);
        Assert.Equal(0, box.Content.Top);
        window.AssertPicture(rows);
        Assert.Equal(false, window.Ended["FollowsBox"]);
    }

    private static void AssertCompleted(ScrolledWindow window)
    {
        CaptureOutcome result = window.Run();
        Assert.True(result.IsCompleted, result.Message);
        Assert.Empty(result.Message);
        Assert.Equal(0, window.Ended["End"]);
    }

    private static void AssertEnds(ScrolledWindow window, int end, string message)
    {
        using var culture = UiText.UseLanguage("ko-KR");
        CaptureOutcome result = window.Run();
        Assert.Equal((CaptureOutcomeKind.Completed, UiText.Get(message)), (result.Kind, result.Message));
        Assert.Equal(end, window.Ended["End"]);
    }
}
