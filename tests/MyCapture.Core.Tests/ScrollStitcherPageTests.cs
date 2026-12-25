using MyCapture.Core.Capture;
using Xunit;
using static MyCapture.Core.Tests.ScrollPictureAssert;
using static MyCapture.Tests.ScrollPainter;

namespace MyCapture.Core.Tests;

/// <summary>
/// Pages as they really look: with menus beside them, buttons over them, pictures that load late and
/// scroll bars. The result has to be the picture that a window tall enough for the page would show.
/// </summary>
public sealed class ScrollStitcherPageTests
{
    private const int Footer = 1500;
    private static readonly int[] Steps = [180, 240, 240, 97, 240, 240, 163];

    // What stays while the page moves.
    private static readonly Dictionary<string, ScrollLayer[]> Windows = new()
    {
        ["page"] = [Page()],
        ["bar at the top"] = [Page(), Header(56)],
        ["bar at the bottom"] = [Page(), StatusBar(28)],
        ["menu on the left"] = [Page(280), Menu(0, 240, 14, row: 0, stick: 0)],
        ["menus on both sides"] = [Page(260, 540), Header(56), Menu(0, 220, 12, 56, 56), Menu(570, 213, 9, 56, 56, background: 0xFFFFFFFF)],
        ["menu that sticks later"] = [Page(300), Header(56), Menu(20, 230, 11, row: 210, stick: 76, background: 0xFFFFFFFF)],
        ["menu that sticks in the second step"] = [Page(300), Menu(20, 230, 11, row: 330, stick: 16, background: 0xFFFFFFFF)],
        ["menu pushed out by the footer"] =
            [Page(300, end: Footer), OnPage(Footer, PaintFooter), Header(56), Menu(20, 230, 11, 76, 76, Footer, 0xFFFFFFFF)],
        ["bar with a shadow over menus on both sides"] =
            [Page(260, 540), Menu(0, 220, 12, 56, 56), Menu(570, 213, 9, 56, 56, background: 0xFFFFFFFF), Header(56, shadow: 10)],
        ["bar with a shadow below menus with lines beside them"] =
            [Page(270, 530), Menu(0, 220, 13, 0, 0), Menu(570, 230, 9, 0, 0, background: 0xFFFFFFFF), Line(224), Line(560), Line(568), Notice(96, 6)],
        ["bar at the top of a narrow page"] = [Page(300, 500), Header(56)],
        ["picture beside the page"] = [Page(360), Banner(20, 90, 300, 400)],
        ["picture with a shadow over bands of colour"] =
            [Page(330), OnPage(700, (window, at) => window.Fill(0, at, 320, 260, 0xFFF0E0C0)), Banner(20, 90, 270, 240, shadow: 12)],
        ["hatched margin"] = [Page(120), Hatched(100)],
        ["button beside the page"] = [Page(right: 600), Button()],
        ["button pushed up by the footer"] = [Page(end: Footer), OnPage(Footer, PaintFooter), Button(end: Footer)],
        ["button over the page"] = [Page(), Button()],
        ["button over the page and a bar at the bottom"] = [Page(), Button(fromBottom: 120), StatusBar(28)],
        ["everything"] = [Page(280, 560), Button(), Menu(0, 240, 14, 48, 48), Header(48), StatusBar(24)],
    };

    public static TheoryData<string> WindowNames => [.. Windows.Keys];

    [Theory]
    [MemberData(nameof(WindowNames))]
    public void WhatStaysAppearsOnceAsInATallWindow(string name)
    {
        ScrollLayer[] layers = Windows[name];
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        Assert.Equal(ScrollAppendKind.Seeded, stitcher.Append(Paint(0, Height, layers)).Kind);
        int top = 0;
        foreach (int step in Steps)
        {
            top += step;
            ScrollFrame view = Paint(top, Height, layers);
            ScrollAppendResult result = stitcher.Append(view);
            Assert.Equal((ScrollAppendKind.Appended, step, Height - step), (result.Kind, result.AppendedRows, result.OverlapRows));
            Assert.True(result.Movement.IsPage);
            // The end of the page, which any capture looks at twice.
            Assert.Equal(ScrollAppendKind.NoNewContent, stitcher.Append(view).Kind);
        }

        AssertSame(Paint(0, Height + top, layers), stitcher);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ATableIsJoinedByItsRowNumbersToItsVeryEnd(bool filled)
    {
        // The lines and the empty cells look the same after every row of the table.
        ScrollLayer Table() => (window, top) =>
        {
            for (int line = top / 24; line * 24 < top + window.Rows; line++)
            {
                int at = line * 24 - top;
                window.Fill(0, at, Width, 1, 0xFFD0D4DC);
                window.Text(8, at + 7, line + 1, 4);
                if (filled && line % 40 < 12) window.Text(80, at + 7, 3000 + line, 40);
            }
        };
        ScrollLayer[] layers = [Table(), Header(40), StatusBar(24)];
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, layers));
        int top = 0, expected = 0;
        foreach (int step in new[] { 216, 288, 288, 288, 37 })
        {
            Assert.Equal((ScrollAppendKind.Appended, step), Outcome(stitcher.Append(Paint(top += step, Height, layers), expected, null, default)));
            expected = 288;
        }

        Assert.Equal(ScrollAppendKind.NoNewContent, stitcher.Append(Paint(top, Height, layers), expected, null, default).Kind);
        AssertSame(Paint(0, Height + top, layers), stitcher);
    }

    [Theory]
    [InlineData(19, 30, 3, false, 3, 47, 65)]
    [InlineData(20, 8, 5, true, 1, 47, 85)]
    [InlineData(22, 30, 3, false, 0, 24, 85)]
    [InlineData(24, 30, 5, false, 0, 0, 85)]
    [InlineData(25, 30, 5, true, 2, 24, 65)]
    [InlineData(30, 8, 3, false, 2, 0, 85)]
    public void AListOfAFewWordsKeepsEachOfThem(int pitch, int words, int columns, bool lined, int seed, int header, int percent) =>
        AssertJoinedByLongSteps(Words(pitch, words, columns, lined, seed), pitch * 3, header, percent);

    [Theory]
    [InlineData(17, 0, 3, 24, 65)]
    [InlineData(17, 0, 3, 47, 65)]
    [InlineData(19, 9, 2, 24, 85)]
    [InlineData(24, 0, 3, 47, 85)]
    public void NumberedLinesKeepEachOfTheirWords(int pitch, int every, int seed, int header, int percent) =>
        AssertJoinedByLongSteps(Lines(pitch, every, seed), pitch * 3, header, percent);

    /// <summary>Something else has turned the wheel as well, so a part of the page was never on the screen.</summary>
    [Theory]
    [InlineData(17, 0, 1)]
    [InlineData(19, 0, 2)]
    [InlineData(22, 9, 3)]
    [InlineData(24, 9, 2)]
    public void NothingIsJoinedAcrossAGapBetweenNumberedLines(int pitch, int every, int seed) =>
        AssertNotJoinedAcrossAGap(Lines(pitch, every, seed));

    [Theory]
    [InlineData(17, 5, 0)]
    [InlineData(17, 5, 2)]
    [InlineData(19, 5, 2)]
    [InlineData(22, 5, 0)]
    public void NothingIsJoinedAcrossAGapInAListOfAFewWords(int pitch, int columns, int seed) =>
        AssertNotJoinedAcrossAGap(Words(pitch, 30, columns, lined: false, seed));

    [Theory]
    [InlineData(103)]
    [InlineData(271)]
    public void PicturesThatLoadAtTheLastStepDoNotStopIt(int rows)
    {
        // Most of the view was empty before. Its first line of text is at the top, as a bar may have come in above
        // that.
        ScrollLayer[] Layers(bool loaded) =>
        [
            Page(20, 260, end: Height + 240 + rows), Page(300, end: 260),
            OnPage(300, (window, at) =>
            {
                for (int picture = 0; loaded && picture < 8; picture++) window.Picture(300 + picture % 2 * 240, at + picture / 2 * 160, 220, 140, picture);
            }),
        ];
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Layers(false)));
        Assert.Equal((ScrollAppendKind.Appended, 240), Outcome(stitcher.Append(Paint(240, Height, Layers(false)), 0, null, default)));
        Assert.Equal((ScrollAppendKind.Appended, rows), Outcome(stitcher.Append(Paint(240 + rows, Height, Layers(true)), 240, null, default)));
        // What had left the view by then was never seen with its pictures.
        ScrollFrame expected = Paint(0, Height + 240 + rows, Layers(true)), before = Paint(0, 240 + rows, Layers(false));
        before.Pixels.CopyTo(expected.Pixels.AsSpan());
        AssertSame(expected, stitcher);
    }

    [Fact]
    public void AtTheLastStepWhatIsBesideThePageMayChangeAltogether()
    {
        static ScrollLayer[] Layers(int shown) => [Page(280, 540), Side(20, shown), Side(560, shown + 1)];
        static ScrollLayer Side(int left, int shown) => (window, _) =>
        {
            for (int line = 0; line * 24 < window.Rows; line++) window.Text(left, line * 24 + 8, shown * 500 + line, 26);
        };
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Layers(1)));
        Assert.Equal((ScrollAppendKind.Appended, 240), Outcome(stitcher.Append(Paint(240, Height, Layers(1)), 0, null, default)));
        Assert.Equal((ScrollAppendKind.Appended, 97), Outcome(stitcher.Append(Paint(337, Height, Layers(5)), 240, null, default)));
    }

    [Theory]
    [InlineData(240)]
    [InlineData(360)]
    public void APaneMayGoFurtherThanThePage(int further)
    {
        // An outline. Its headings start further to the left, and seldom is more than one in view.
        ScrollLayer Outline() => (window, top) =>
        {
            int at = -top * further / 60;
            for (int line = Math.Max(0, -at / 24); at + line * 24 < window.Rows; line++)
            {
                bool isHeading = line % 24 == 23;
                window.Text(isHeading ? 20 : 68, at + line * 24 + 4, 3000 + line, isHeading ? 20 : 14);
            }
        };
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Page(300), Outline()));
        for (int step = 1; step <= 6; step++)
            Assert.Equal((ScrollAppendKind.Appended, 60), Outcome(stitcher.Append(Paint(step * 60, Height, Page(300), Outline()), step == 1 ? 0 : 60, null, default)));
    }

    [Fact]
    public void OneLineOnALargeEmptyScreenIsNotEnoughToJoinBy()
    {
        const int width = 2560, height = 1440;
        static ScrollFrame Screen(int line, byte ink)
        {
            byte[] pixels = new byte[width * height * ScrollFrame.BytesPerPixel];
            pixels.AsSpan().Fill(255);
            pixels.AsSpan(line * width * ScrollFrame.BytesPerPixel, width * ScrollFrame.BytesPerPixel).Fill(ink);
            return new ScrollFrame(width, height, pixels);
        }

        var stitcher = new ScrollStitcher(width, ScrollStitchOptions.Default);
        ScrollFrame first = Screen(900, 40);
        stitcher.Append(first);
        Assert.Equal(ScrollAppendKind.NoOverlap, stitcher.Append(Screen(500, 90)).Kind);
        AssertSame(first, stitcher);
    }

    [Theory]
    [InlineData(0, 4000, 7)]
    [InlineData(28, 4000, 7)]
    [InlineData(0, 1357, 4)]
    [InlineData(28, 1357, 4)]
    public void AScrollBarShowsItsFirstThumbAndThenOnlyItsTrack(int statusBar, int pageRows, int steps)
    {
        // On a short page the thumb is so long that it covers a part of where it was.
        ScrollLayer[] Layers(bool thumb) => [Page(20), ScrollBar(pageRows, below: statusBar, thumb: thumb), StatusBar(statusBar)];
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        ScrollFrame first = Paint(0, Height, Layers(true));
        stitcher.Append(first);
        int top = 0;
        foreach (int step in Steps.Take(steps))
            Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(Paint(top += step, Height, Layers(true))).Kind);

        ScrollFrame expected = Paint(0, Height + top, Layers(false));
        first.Pixels.AsSpan(0, Height / 2 * first.Stride).CopyTo(expected.Pixels);
        AssertSame(expected, stitcher);
    }

    [Fact]
    public void APictureThatLoadsLateReplacesItsPlaceholder()
    {
        ScrollLayer[] Layers(bool loaded) =>
        [
            Page(end: 620), Page(end: int.MaxValue, left: 460),
            OnPage(640, (window, at) => { if (loaded) window.Picture(60, at, 360, 260, 3); else window.Fill(60, at, 360, 260, 0xFFEEEEEE); }),
        ];
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Layers(false)));
        Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(Paint(240, Height, Layers(false))).Kind);
        Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(Paint(480, Height, Layers(true))).Kind);
        AssertSame(Paint(0, Height + 480, Layers(true)), stitcher);
    }

    // They have far more to show than the text, and may look as if the page had gone on.
    [Theory]
    [InlineData(140, 300)]
    [InlineData(140, 200)]
    [InlineData(420, 300)]
    [InlineData(76, 240)]
    public void PicturesThatLoadLateBesideTheTextDoNotMoveThePage(int height, int expected)
    {
        ScrollLayer[] Layers(int loaded) => [Page(440), Pictures(row => row < loaded, height), Header(60)];
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Layers(Height)));
        int top = 0;
        while (top < 1800)
        {
            int loaded = top + Height;
            top += expected;
            Assert.Equal((ScrollAppendKind.Appended, expected), Outcome(stitcher.Append(Paint(top, Height, Layers(loaded)), expected, null, default)));
            Assert.Equal(ScrollAppendKind.NoNewContent, stitcher.Append(Paint(top, Height, Layers(top + Height)), expected, null, default).Kind);
        }

        AssertSame(Paint(0, Height + top, Layers(top + Height)), stitcher);
    }

    [Fact]
    public void AnEmptyBoxLacksItsPictureUntilThatHasLoaded()
    {
        ScrollLayer[] Layers(int loaded) => [Page(440), Pictures(row => row < loaded, 220), Header(60)];
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Layers(Height)));
        Assert.Equal(0, stitcher.CountMissing(Height));
        stitcher.Append(Paint(300, Height, Layers(Height)));
        // The first one that has not loaded is at row 812 of the page.
        Assert.Equal((0, 22), (stitcher.CountMissing(812 - 300 - 60), stitcher.CountMissing(812 - 300)));
        stitcher.Append(Paint(500, Height, Layers(Height)));
        Assert.Equal(22, stitcher.CountMissing(Height));
        stitcher.Append(Paint(500, Height, Layers(1000)));
        Assert.Equal(0, stitcher.CountMissing(Height));
        AssertSame(Paint(0, Height + 500, Layers(1000)), stitcher);
    }

    [Fact]
    public void ABoxThatStaysEmptyInTheFirstViewIsNoPicture()
    {
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        for (int top = 0; top <= 800; top += 200)
        {
            stitcher.Append(Paint(top, Height, Page(440), Pictures(_ => false, 220), Header(60)));
            Assert.Equal(0, stitcher.CountMissing(Height));
        }
    }

    [Fact]
    public void WhereAPictureHasLoadedLateAnEmptyPlaceLacksOne()
    {
        ScrollLayer[] Layers(int loaded) => [Page(440), Pictures(row => row < loaded, 220, 0xFFFFFFFF), Header(60)];
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Layers(Height)));
        stitcher.Append(Paint(320, Height, Layers(Height)));
        Assert.Equal(0, stitcher.CountMissing(Height));
        // Only now the one at row 812 of the page is there.
        stitcher.Append(Paint(500, Height, Layers(1000)));
        Assert.Equal(0, stitcher.CountMissing(Height));
        stitcher.Append(Paint(700, Height, Layers(1000)));
        Assert.Equal((0, 23), (stitcher.CountMissing(1056 - 700 - 24 - 60), stitcher.CountMissing(1056 - 700)));
        stitcher.Append(Paint(700, Height, Layers(1200)));
        Assert.Equal(0, stitcher.CountMissing(Height));
    }

    [Fact]
    public void OnlyWhatHasPicturesMayShowThatTheyLoadLate()
    {
        ScrollLayer[] Layers(int loaded) => [Page(440), Pictures(row => row < loaded, 220, 0xFFFFFFFF), Header(60)];
        var text = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        text.Append(Paint(0, Height, Page(40), Header(60)));
        text.Append(Paint(300, Height, Page(40), Header(60)));
        Assert.False(text.MayLearnFromImage);
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Layers(Height)));
        stitcher.Append(Paint(300, Height, Layers(Height)));
        Assert.True(stitcher.MayLearnFromImage);
        // It has come late now.
        stitcher.Append(Paint(500, Height, Layers(1000)));
        Assert.False(stitcher.MayLearnFromImage);
    }

    // The rows of the page that the second view and the third one begin with, and how many are loaded by the third.
    [Theory]
    // Two of them come at once.
    [InlineData(120, 300, 500, 900)]
    // Only the beginning of one had been in view.
    [InlineData(220, 280, 680, 1000)]
    public void APictureThatHasLoadedLateTellsHowHighOneIs(int height, int second, int third, int loaded)
    {
        ScrollLayer[] Layers(int loaded) => [Page(440), Pictures(row => row < loaded, height, 0xFFFFFFFF), Header(60)];
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Layers(Height)));
        stitcher.Append(Paint(second, Height, Layers(Height)));
        Assert.Equal(0, stitcher.CountMissing(Height));
        stitcher.Append(Paint(second + 200, Height, Layers(loaded)));
        if (third != second + 200) stitcher.Append(Paint(third, Height, Layers(loaded)));
        Assert.Equal(23, stitcher.CountMissing(Height));
        stitcher.Append(Paint(third, Height, Layers(third + Height)));
        Assert.Equal(0, stitcher.CountMissing(Height));
    }

    [Fact]
    public void AtTheEndOfThePageAPictureThatLoadsLateStillAppears()
    {
        ScrollLayer[] Layers(bool loaded) =>
            [Page(end: 760), OnPage(790, (window, at) => window.Picture(60, at, 360, 40, loaded ? 3 : 4))];
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Layers(false)));
        Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(Paint(240, Height, Layers(false))).Kind);
        ScrollAppendResult end = stitcher.Append(Paint(240, Height, Layers(true)));
        // Something near the end has changed, so more of the page may be on its way.
        Assert.Equal((ScrollAppendKind.NoNewContent, true), (end.Kind, end.IsLoading));
        AssertSame(Paint(0, Height + 240, Layers(true)), stitcher);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AVideoBesideTheTextDoesNotStopTheCapture(bool wide)
    {
        ScrollLayer[] Layers(int shot) =>
        [
            Page(left: wide ? 40 : 320), OnPage(300, (window, at) => window.Picture(wide ? 40 : 20, at, wide ? 640 : 270, 300, shot)),
        ];
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Layers(0)));
        int top = 0;
        for (int shot = 1; shot <= Steps.Length; shot++)
            Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(Paint(top += Steps[shot - 1], Height, Layers(shot))).Kind);

        // Any of its frames will do, as long as nothing else has moved.
        ScrollFrame expected = Paint(0, Height + top, Layers(0)), actual = stitcher.ToImage();
        for (int row = 300; row < 600; row++)
            actual.Pixels.AsSpan(row * actual.Stride, actual.Stride).CopyTo(expected.Pixels.AsSpan(row * actual.Stride));
        AssertSame(expected, stitcher);
    }

    [Fact]
    public void ABoxThatScrollsInsideThePageLeavesThePictureAsItIs()
    {
        static ScrollLayer[] Layers(int inside) =>
        [
            Page(), OnPage(150, (window, at) =>
            {
                window.Fill(180, at, 420, 300, 0xFFFFFFFF);
                for (int line = inside / 20; line * 20 < inside + 280; line++)
                    if (line * 20 >= inside) window.Text(200, at + 5 + line * 20 - inside, 7000 + line, 40);
            }),
        ];
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        ScrollFrame first = Paint(0, Height, Layers(0));
        stitcher.Append(first);
        ScrollAppendResult result = stitcher.Append(Paint(0, Height, Layers(100)));
        Assert.Equal(ScrollAppendKind.InnerBoxMoved, result.Kind);
        Assert.Equal((100, false), (result.Movement.Rows, result.Movement.IsPage));
        Assert.False(result.Movement.IsBesidePage);
        Assert.InRange(result.Movement.Left, 180, 208);
        Assert.InRange(result.Movement.Right, 500, 600);
        Assert.InRange(result.Movement.Top, 150, 180);
        Assert.InRange(result.Movement.Bottom, 420, 451);
        AssertSame(first, stitcher);

        // The page then goes on with the box as it is now.
        Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(Paint(200, Height, Layers(100))).Kind);
        Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(Paint(400, Height, Layers(100))).Kind);
        Assert.Equal(Height + 400, stitcher.Height);
    }

    [Fact]
    public void OnlyAMenuBesideThePageThatMovesIsNotThePage()
    {
        ScrollLayer[] Layers(int menu) => [Page(300), Menu(20, 230, 11, menu, 0, background: 0xFFFFFFFF)];
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Layers(120)));
        Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(Paint(60, Height, Layers(180))).Kind);
        ScrollFrame before = stitcher.ToImage();
        // The page has come to its end, and the menu goes up by another 58 rows.
        ScrollAppendResult result = stitcher.Append(Paint(60, Height, Layers(122)));
        Assert.Equal((ScrollAppendKind.InnerBoxMoved, false, true), (result.Kind, result.Movement.IsPage, result.Movement.IsBesidePage));
        AssertSame(before, stitcher);
    }

    [Theory]
    [InlineData(100, ScrollAppendKind.InnerBoxMoved)]
    [InlineData(300, ScrollAppendKind.NoOverlap)]
    public void ABoxAcrossTheWholePageIsNotThePage(int rows, ScrollAppendKind kind)
    {
        // The box shows 260 rows of a picture, so that nothing of it is left after 300.
        static ScrollLayer[] Layers(int inside) =>
            [Page(), OnPage(620, (window, at) => { for (int row = 0; row < 260; row++) window.Picture(0, at + row, Width, 1, inside + row); }), Header(60)];
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Layers(0)));
        stitcher.Append(Paint(200, Height, Layers(0)));
        stitcher.Append(Paint(400, Height, Layers(0)), 200, null, default);
        ScrollFrame before = stitcher.ToImage();
        ScrollAppendResult result = stitcher.Append(Paint(400, Height, Layers(rows)), 300, null, default);
        Assert.Equal((kind, false), (result.Kind, result.Movement.IsPage));
        AssertSame(before, stitcher);

        // Back where it was, the box goes on with the page.
        Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(Paint(700, Height, Layers(0)), 300, null, default).Kind);
        AssertSame(Paint(0, Height + 700, Layers(0)), stitcher);
    }

    [Fact]
    public void ABoxThatMovesByMoreThanItShowsAsksWhetherItBelongsInThePicture()
    {
        static ScrollLayer[] Layers(int inside) =>
            [Page(), OnPage(420, (window, at) => { for (int row = 0; row < 160; row++) window.Picture(208, at + row, 384, 1, inside + row); })];
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Layers(0)));
        stitcher.Append(Paint(200, Height, Layers(0)));
        ScrollFrame before = stitcher.ToImage(), after = Paint(200, Height, Layers(300));

        // The wheel has turned the box, so it goes back.
        ScrollMovement asked = default;
        ScrollAppendResult result = stitcher.Append(after, 300, movement => { asked = movement; return false; }, default);
        Assert.Equal(ScrollAppendKind.InnerBoxMoved, result.Kind);
        Assert.Equal(new ScrollMovement(0, false, 208, 220, 592, 380) { StaysAbove = 219, StaysBelow = 408 }, asked);
        Assert.Equal(asked, result.Movement);
        AssertSame(before, stitcher);

        // Or it is a picture that has loaded late.
        Assert.Equal(ScrollAppendKind.NoNewContent, stitcher.Append(after, 300, _ => true, default).Kind);
        AssertSame(Paint(0, Height + 200, Layers(300)), stitcher);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WhenOnlyABoxScrollsWhatIsBesideItIsShownOnce(bool header)
    {
        const int boxRows = 1500;
        ScrollLayer[] bar = header ? [Header(60)] : [];
        static ScrollLayer Box(int at, int inside, int rows) => (window, _) =>
        {
            window.Fill(198, at - 2, 404, rows + 4, 0xFF808890);
            for (int row = 0; row < rows; row++) window.Picture(200, at + row, 400, 1, inside + row);
        };
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        ScrollFrame first = Paint(0, Height, [Page(), .. bar, Box(200, 0, 300)]);
        stitcher.Append(first);
        for (int inside = 100; inside <= boxRows - 300; inside += 100)
            Assert.Equal((ScrollAppendKind.Appended, 100),
                Outcome(stitcher.Append(Paint(0, Height, [Page(), .. bar, Box(200, inside, 300)]), 0, _ => true, default)));

        ScrollFrame actual = stitcher.ToImage(), box = Paint(0, actual.Height, Box(200, 0, boxRows));
        Assert.Equal(Height + boxRows - 300, actual.Height);
        for (int row = 0; row < actual.Height; row++)
        {
            Assert.True(row is < 200 or >= 200 + boxRows || RowOf(box, row)[208..592].SequenceEqual(RowOf(actual, row)[208..592]), $"row {row} of the box");
            if (row < Height) Assert.True(RowOf(first, row)[..192].SequenceEqual(RowOf(actual, row)[..192]), $"row {row} beside the box");
            else Assert.True(RowOf(actual, row)[..192].IndexOfAnyExcept(0xFFFFFFFF) < 0, $"row {row} below what is beside the box");
        }
    }

    [Theory]
    [InlineData(100)]
    [InlineData(300)]
    [InlineData(500)]
    public void WhatIsBesideABoxThatScrollsMayGoAway(int row)
    {
        // Such as a message about something that has just been saved.
        static ScrollLayer Box(int inside) => (window, _) =>
        {
            for (int line = 0; line < 520; line++) window.Picture(200, 40 + line, 400, 1, inside + line);
        };
        ScrollLayer message = (window, _) =>
        {
            window.Fill(640, row, 140, 40, 0xFF283048);
            window.Text(650, row + 15, 90007, 14, 0xFFFFFFFF);
        };
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Box(0), message));
        for (int inside = 100; inside <= 800; inside += 100)
            Assert.Equal((ScrollAppendKind.Appended, 100),
                Outcome(stitcher.Append(Paint(0, Height, inside <= 400 ? [Box(inside), message] : [Box(inside)]), 100, _ => true, default)));

        ScrollFrame actual = stitcher.ToImage(), whole = Paint(0, actual.Height, (window, _) =>
        {
            for (int line = 0; line < 520 + 800; line++) window.Picture(200, 40 + line, 400, 1, line);
        });
        Assert.Equal(Height + 800, actual.Height);
        for (int line = 0; line < actual.Height; line++)
            Assert.True(RowOf(whole, line)[208..592].SequenceEqual(RowOf(actual, line)[208..592]), $"row {line} of the box");
    }

    [Fact]
    public void OnlyTheThumbOfTheScrollBarThatMovesIsNotThePage()
    {
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Page(20), ScrollBar(2000)));
        stitcher.Append(Paint(200, Height, Page(20), ScrollBar(2000)));
        Assert.Equal(ScrollAppendKind.NoNewContent, stitcher.Append(Paint(200, Height, Page(20), ScrollBar(3000))).Kind);
        Assert.Equal(Height + 200, stitcher.Height);
    }

    [Fact]
    public void GoingBackNeverChangesThePicture()
    {
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Page()));
        stitcher.Append(Paint(240, Height, Page()));
        ScrollFrame before = stitcher.ToImage();
        Assert.Equal(ScrollAppendKind.WentBack, stitcher.Append(Paint(100, Height, Page())).Kind);
        AssertSame(before, stitcher);
        Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(Paint(360, Height, Page())).Kind);
        AssertSame(Paint(0, Height + 360, Page()), stitcher);
    }

    [Fact]
    public void LinesThatMakeRoomForAnIconAreNoMovementOfThePage()
    {
        // Three paragraphs in the middle go down by nine rows, and the rest stays.
        static ScrollLayer Layer(int down) => (window, top) =>
        {
            for (int line = 0; line < 60; line++)
                window.Text(40, line * 24 + 8 - top + (line is > 16 and < 26 ? down : 0), line + 1, 60);
        };
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Layer(0)));
        stitcher.Append(Paint(200, Height, Layer(0)));
        Assert.Equal(ScrollAppendKind.NoNewContent, stitcher.Append(Paint(200, Height, Layer(9)), 200, null, default).Kind);
        AssertSame(Paint(0, Height + 200, Layer(9)), stitcher);
    }

    [Fact]
    public void AViewThatIsNotPaintedYetSaysSoAndIsCompletedByTheNextOne()
    {
        // The rows that come into view are empty at first.
        static ScrollLayer Unpainted(int from) => (window, top) => window.Fill(0, from - top, Width, 4000, 0xFFFFFFFF);
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Page()));
        Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(Paint(240, Height, Page()), 0, null, default).Kind);

        // While it is painted, there is more to see of it from one look to the next.
        ScrollAppendResult begun = stitcher.Append(Paint(480, Height, Page(), Unpainted(960)), 240, _ => false, default);
        ScrollAppendResult done = stitcher.Append(Paint(480, Height, Page()), 240, _ => false, default);
        Assert.Equal((false, true, false), (begun.Movement.IsEmpty, begun.Movement.EndsEmpty, done.Movement.EndsEmpty));
        Assert.InRange(begun.Movement.Detail, 1, done.Movement.Detail * 3 / 4);
        Assert.Equal(Height + 240, stitcher.Height);

        ScrollFrame unpainted = Paint(480, Height, Page(), Unpainted(840));
        ScrollAppendResult waits = stitcher.Append(unpainted, 240, movement => !movement.IsEmpty, default);
        Assert.Equal((ScrollAppendKind.InnerBoxMoved, true, true), (waits.Kind, waits.Movement.IsEmpty, waits.Movement.IsPage));
        Assert.Equal(Height + 240, stitcher.Height);

        Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(unpainted, 240, null, default).Kind);
        Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(Paint(720, Height, Page()), 240, null, default).Kind);
        AssertSame(Paint(0, Height + 720, Page()), stitcher);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AViewWithNothingOnItSaysSo(bool header)
    {
        ScrollLayer[] bar = header ? [Header(56)] : [];
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, [Page(), .. bar]));
        Assert.False(stitcher.Append(Paint(240, Height, [Page(), .. bar])).IsBlank);
        Assert.False(stitcher.Append(Paint(240, Height, [Page(), .. bar])).IsBlank);
        ScrollFrame before = stitcher.ToImage();
        ScrollAppendResult result = stitcher.Append(Paint(0, Height, bar), 240, movement => !movement.IsEmpty, default);
        Assert.True(result.IsBlank || result.Movement.IsEmpty);
        AssertSame(before, stitcher);
        Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(Paint(480, Height, [Page(), .. bar]), 240, null, default).Kind);
        AssertSame(Paint(0, Height + 480, [Page(), .. bar]), stitcher);
    }

    [Fact]
    public void AStepFurtherThanABannerLeavesOpenIsNotTheEndOfThePage()
    {
        ScrollLayer banner = (window, _) =>
        {
            window.Fill(0, window.Rows - 380, Width, 380, 0xFFF4F0E4);
            for (int line = 0; line < 12; line++) window.Text(60, window.Rows - 350 + line * 28, 93000 + line, 60);
        };
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Page()));
        Assert.Equal((ScrollAppendKind.Appended, 240), Outcome(stitcher.Append(Paint(240, Height, Page()), 240, null, default)));
        Assert.Equal((ScrollAppendKind.Appended, 240), Outcome(stitcher.Append(Paint(480, Height, Page(), banner), 240, null, default)));
        ScrollFrame before = stitcher.ToImage();
        Assert.Equal(ScrollAppendKind.NoOverlap, stitcher.Append(Paint(720, Height, Page(), banner), 240, null, default).Kind);
        AssertSame(before, stitcher);
        Assert.Equal((ScrollAppendKind.Appended, 100), Outcome(stitcher.Append(Paint(580, Height, Page(), banner), 100, null, default)));
        AssertSame(Paint(0, Height + 580, Page(), banner), stitcher);
    }

    [Fact]
    public void AfterAnEmptyViewTheExpectedMovementIsEnough()
    {
        // Only the end of the last view had anything in it, and that has gone out of view.
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        ScrollLayer page = Page(end: 200), next = OnPage(900, (window, at) => window.Picture(100, at, 400, 260, 5));
        stitcher.Append(Paint(0, Height, page));
        Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(Paint(250, Height, page), 250, null, default).Kind);
        ScrollAppendResult result = stitcher.Append(Paint(500, Height, page, next), 250, null, default);
        Assert.Equal((ScrollAppendKind.Appended, 250), (result.Kind, result.AppendedRows));
        AssertSame(Paint(0, Height + 500, page, next), stitcher);
    }

    [Fact]
    public void PlaceholdersThatFillInPlaceAreNoMovement()
    {
        static ScrollLayer Cards(bool loaded) => (window, top) =>
        {
            for (int card = 0; card < 8; card++)
            {
                int at = card * 200 + 20 - top;
                window.Fill(60, at, 300, 180, 0xFFF4F4F4);
                if (loaded) window.Picture(70, at + 10, 280, 120, card);
                window.Text(400, at + 40, card + 1, 30);
                window.Text(400, at + 70, card + 101, 30);
            }
        };
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Cards(true)));
        Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(Paint(250, Height, Cards(false)), 250, null, default).Kind);
        Assert.Equal(ScrollAppendKind.NoNewContent, stitcher.Append(Paint(250, Height, Cards(true)), 250, null, default).Kind);
        AssertSame(Paint(0, Height + 250, Cards(true)), stitcher);
    }

    [Fact]
    public void APageThatLaysItselfOutAnewIsNotJoined()
    {
        // The text wraps at another width and moves aside. Only the frame of a table stays as it was.
        static ScrollLayer Frame(int row) => OnPage(row, (window, at) =>
        {
            window.Fill(30, at, 700, 2, 0xFF8090A0);
            window.Fill(30, at + 60, 700, 2, 0xFF8090A0);
        });
        static ScrollLayer Lines(int left, int first) => (window, top) =>
        {
            for (int line = 0; line < 80; line++) window.Text(left, line * 24 + 8 - top, first + line, 70);
        };
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        ScrollFrame first = Paint(0, Height, Lines(40, 1), Frame(300));
        stitcher.Append(first);
        Assert.Equal(ScrollAppendKind.NoOverlap, stitcher.Append(Paint(200, Height, Lines(53, 1001), Frame(300))).Kind);
        AssertSame(first, stitcher);
    }

    [Theory]
    [InlineData(0, ScrollAppendKind.NoOverlap)]
    [InlineData(150, ScrollAppendKind.Appended)]
    [InlineData(151, ScrollAppendKind.NoOverlap)]
    public void AmongEqualCardsOnlyTheExpectedMovementIsTaken(int expected, ScrollAppendKind kind)
    {
        static ScrollLayer Cards() => (window, top) =>
        {
            for (int card = top / 100; card * 100 < top + window.Rows; card++) window.Picture(60, card * 100 + 10 - top, 400, 80, 9);
        };
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        ScrollFrame first = Paint(0, Height, Cards());
        stitcher.Append(first);
        Assert.Equal(kind, stitcher.Append(Paint(150, Height, Cards()), expected, null, default).Kind);
        AssertSame(kind == ScrollAppendKind.Appended ? Paint(0, Height + 150, Cards()) : first, stitcher);
    }

    [Fact]
    public void EqualButtonsAStepApartDoNotFloat()
    {
        // After every step there is one where another was before.
        static ScrollLayer Buttons() => (window, top) =>
        {
            for (int button = 0; button < 8; button++)
            {
                int at = 400 + button * 240 - top;
                window.Fill(320, at, 160, 44, 0xFF1060D0);
                window.Text(350, at + 17, 700, 12, 0xFFFFFFFF);
            }
        };
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Page(end: 380), Page(500, 760), Buttons()));
        int top = 0;
        foreach (int step in new[] { 120, 240, 240, 240, 97 })
            Assert.Equal((ScrollAppendKind.Appended, step),
                Outcome(stitcher.Append(Paint(top += step, Height, Page(end: 380), Page(500, 760), Buttons()))));
        AssertSame(Paint(0, Height + top, Page(end: 380), Page(500, 760), Buttons()), stitcher);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(10)]
    [InlineData(16)]
    [InlineData(40)]
    public void AStripOfAFewRowsIsNeverJoinedWrongly(int rows)
    {
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, rows, Page()));
        int top = 0, joined = 0;
        foreach (int step in new[] { 3, 4, -5, 1, rows / 2, 2, rows, 3 })
        {
            ScrollAppendResult result = stitcher.Append(Paint(top += step, rows, Page()));
            if (result.Kind != ScrollAppendKind.Appended) break;
            joined += result.AppendedRows;
        }

        AssertSame(Paint(0, rows + joined, Page()), stitcher);
    }

    [Fact]
    public void CardsAtAnEvenDistanceMoveByWhatIsWrittenOnThem()
    {
        // The frames of the cards also fit a movement by one card less.
        static ScrollLayer Cards(int loaded) => (window, top) =>
        {
            for (int card = 0; card < 20; card++)
            {
                int at = card * 200 + 10 - top;
                window.Fill(60, at, 500, 180, 0xFFE8ECF2);
                window.Fill(62, at + 2, 496, 176, 0xFFFFFFFF);
                if (card < loaded) window.Picture(80, at + 12, 200, 100, card);
                for (int line = 0; line < 3; line++) window.Text(300, at + 20 + line * 24, card * 3 + line + 1, 28);
            }
        };
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Cards(2)));
        Assert.Equal(300, stitcher.Append(Paint(300, Height, Cards(4))).AppendedRows);
        Assert.Equal(300, stitcher.Append(Paint(600, Height, Cards(20))).AppendedRows);
        AssertSame(Paint(0, Height + 600, Cards(20)), stitcher);
    }

    [Fact]
    public void AnOverviewBesideTheTextGoesItsOwnWay()
    {
        // As in a code editor: every line once more, tiny, and only a part of the way.
        static ScrollLayer Overview() => (window, top) =>
        {
            window.Fill(720, 0, 80, window.Rows, 0xFFF8F8F8);
            for (int line = 0; line < 400; line++) window.Picture(724, line * 3 - top / 8, 40, 2, line + 1);
        };
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Page(right: 700), Overview()));
        int top = 0;
        foreach (int step in new[] { 160, 240, 240, 240 })
        {
            Assert.Equal((ScrollAppendKind.Appended, step), Outcome(stitcher.Append(Paint(top += step, Height, Page(right: 700), Overview()))));
        }

        ScrollFrame expected = Paint(0, Height + top, Page(right: 700)), actual = stitcher.ToImage();
        for (int row = 0; row < actual.Height; row++)
            Assert.True(RowOf(expected, row)[..700].SequenceEqual(RowOf(actual, row)[..700]), $"row {row}");
    }

    [Fact]
    public void CancellingNeverChangesThePicture()
    {
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        ScrollFrame first = Paint(0, Height, Page());
        stitcher.Append(first);
        Assert.Throws<OperationCanceledException>(() => stitcher.Append(Paint(200, Height, Page()), 0, null, new CancellationToken(true)));
        using var late = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => stitcher.Append(Paint(200, Height, Page()), 0, _ => { late.Cancel(); return true; }, late.Token));
        AssertSame(first, stitcher);
        Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(Paint(200, Height, Page())).Kind);
        AssertSame(Paint(0, Height + 200, Page()), stitcher);
    }

    [Fact]
    public void AViewOfAnotherSizeIsRefused()
    {
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, Page()));
        Assert.Throws<ArgumentException>(() => stitcher.Append(Paint(0, Height - 1, Page())));
        Assert.Throws<ArgumentException>(() => new ScrollStitcher(Width - 1, ScrollStitchOptions.Default).Append(Paint(0, Height, Page())));
    }

    // Where a notch of the wheel is most of the page, or two steps are seen as one, little of the page is there
    // twice. Many words then lie where the same ones did before.
    private static void AssertJoinedByLongSteps(ScrollLayer page, int notch, int header, int percent)
    {
        const int statusBar = 22;
        ScrollLayer[] layers = header > 0 ? [page, Header(header), StatusBar(statusBar)] : [page];
        int longest = (header > 0 ? Height - header - statusBar : Height) * percent / 100 / notch;
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, layers));
        for (int step = 0, top = 0, notches = 1; step < 14; step++, notches = Math.Min(notches * 2, longest))
        {
            int rows = notches * notch;
            ScrollFrame view = Paint(top += rows, Height, layers);
            Assert.Equal((ScrollAppendKind.Appended, rows), Outcome(stitcher.Append(view, step == 0 ? 0 : rows, _ => true, default)));
            AssertSame(Paint(0, Height + top, layers), stitcher, reason: $"step {step}");
        }
    }

    private static void AssertNotJoinedAcrossAGap(ScrollLayer page)
    {
        const int step = 240;
        ScrollLayer[] layers = [page, Header(24), StatusBar(22)];
        foreach (int start in new[] { 0, 130, 471, 1003, 2200 })
        {
            foreach (int gone in new[] { Height, Height + 11, Height + 40, 777, 900, 1204, 1500 })
            {
                var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
                for (int turn = 0; turn < 3; turn++) stitcher.Append(Paint(start + turn * step, Height, layers), turn < 2 ? 0 : step, _ => true, default);
                ScrollAppendResult result = stitcher.Append(Paint(start + 2 * step + gone, Height, layers), step, _ => true, default);
                Assert.True(result.Kind != ScrollAppendKind.Appended, $"{result.AppendedRows} rows joined after {gone} from {start}");
                Assert.Equal(Height + 2 * step, stitcher.Height);
            }
        }
    }

    // A list with a number and a few words in every row, which come again and again.
    private static ScrollLayer Words(int pitch, int words, int columns, bool lined, int seed) => (window, top) =>
    {
        for (int row = top / pitch; row * pitch < top + window.Rows; row++)
        {
            int at = row * pitch - top;
            if (lined) window.Fill(0, at, Width, 1, 0xFFD0D4DC);
            for (int digit = 0, number = row + 1; number > 0; digit++, number /= 10) window.Text(32 - digit * 8, at + 7, 90100 + number % 10, 1);
            for (int column = 0; column < columns; column++)
            {
                int left = 60 + column * (Width - 80) / columns;
                for (uint word = 0; word <= Mix((uint)(row * 31 + column + seed * 977)) % 3; word++)
                {
                    int which = (int)(Mix((uint)(row * 131 + column * 17 + word + seed * 7919)) % words);
                    window.Text(left, at + 7, 70000 + which, 2 + which % 2);
                    left += 8 * (3 + which % 2);
                }
            }
        }
    };

    // Lines of text of any length, each with its number, and an empty one after a few of them.
    private static ScrollLayer Lines(int pitch, int every, int seed) => (window, top) =>
    {
        for (int row = 0, at = -top; at < window.Rows; row++)
        {
            bool isEmpty = every > 0 && row % every == every - 1;
            string number = $"{row + 1}.";
            for (int digit = 0; !isEmpty && digit < number.Length; digit++) window.Text(2 + digit * 6, at + 4, 90100 + number[digit], 1);
            for (uint word = 0; !isEmpty && word < 2 + Mix((uint)(row + seed * 977)) % 12; word++)
                window.Text(10 + number.Length * 6 + (int)word * 24, at + 4, 70000 + (int)(Mix((uint)(row * 131 + word + seed * 7919)) % 30), 2);
            at += isEmpty ? pitch - 3 : pitch;
        }
    };

    private static (ScrollAppendKind Kind, int Rows) Outcome(ScrollAppendResult result) => (result.Kind, result.AppendedRows);

    // Between two columns, from the top of the window to its bottom.
    private static ScrollLayer Line(int x) => (window, _) => window.Fill(x, 0, 1, window.Rows, 0xFFC8CCD4);

    // Lies across the bottom of the window, and asks something.
    private static ScrollLayer Notice(int rows, int shadow) => (window, _) =>
    {
        window.Shade(0, window.Rows - rows - shadow, Width, shadow);
        window.Fill(0, window.Rows - rows, Width, rows, 0xFFFFFFFF);
        window.Text(60, window.Rows - rows + 30, 90005, 70);
        window.Fill(620, window.Rows - rows + 24, 120, 40, 0xFF3264C8);
    };

    // Goes along with the page, but looks the same after every ten rows.
    private static ScrollLayer Hatched(int width) => (window, top) =>
    {
        for (int row = 0; row < window.Rows; row++)
            for (int x = (top + row) % 10; x < width; x += 10) window.Fill(x, row, 1, 1, 0xFFC0C4CC);
    };

    private static void PaintFooter(ScrollPainter window, int at)
    {
        window.Fill(0, at, Width, 700, 0xFF303440);
        for (int line = 0; line < 20; line++) window.Text(40 + line % 3 * 240, at + 20 + line * 26, 80000 + line, 22, 0xFFFFFFFF);
    }
}
