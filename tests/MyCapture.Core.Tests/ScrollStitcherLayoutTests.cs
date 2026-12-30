using System.Runtime.InteropServices;
using MyCapture.Core.Capture;
using Xunit;
using static MyCapture.Core.Tests.ScrollPictureAssert;
using static MyCapture.Tests.ScrollPainter;

namespace MyCapture.Core.Tests;

/// <summary>
/// The layouts of pages that float something over their text or keep something beside it, scrolled in
/// steps as long as different mouse settings and programs make them. Where what floats has covered
/// something, or where a pane is pushed away by the footer, depends on the length of the steps.
/// </summary>
public sealed class ScrollStitcherLayoutTests
{
    private const int FooterRow = 1200;
    private const uint White = 0xFFFFFFFF;

    // What the window shows, what the picture has to show if that is not the same, and how many pixels of it
    // may be different: all of them are parts of an edge, a shadow or the track of a small scroll bar. With
    // steps of half the window more of the page would stay behind these, and behind what is tall.
    private sealed record Layout(ScrollLayer[] Shown, ScrollLayer[]? Picture = null, int Allowed = 0, bool IsTall = false);

    private static readonly Dictionary<string, Layout> Layouts = new()
    {
        // Cards and buttons over the text.
        ["card"] = new([Page(), Card()]),
        ["card below a bar at the top"] = new([Page(), Header(56), Card()]),
        ["low card"] = new([Page(), Card(rows: 120, fromBottom: 150)]),
        ["high card"] = new([Page(), Card(rows: 300, fromBottom: 330)], Allowed: 40),
        ["chat window over half the page"] = new([Page(), Card(rows: 346, fromBottom: 370)], Allowed: 2000),
        ["card with a shadow"] = new([Page(), Card(shadow: 8)]),
        ["card over the end of the lines"] = new([Page(right: 560), Card(width: 360)]),
        ["card beside the text"] = new([Page(right: 420), Card(left: 440)]),
        ["card in the corner"] = new([Page(), Card(left: 0, fromBottom: 196)]),
        ["card without an outline"] = new([Page(), Card(fill: 0xFFE8ECF8, outline: 0xFFE8ECF8)]),
        ["card over the footer"] = new([Page(end: FooterRow), Footer(), Card()]),
        ["chat window"] = new([Page(), Chat(500, 280, 240)], IsTall: true),
        ["chat window below a bar at the top"] = new([Page(), Chat(500, 280, 240), Header(60)], IsTall: true),
        ["large chat window"] = new([Page(), Chat(440, 340, 300)], IsTall: true),
        ["large chat window below a bar at the top"] = new([Page(), Chat(440, 340, 300), Header(60)], IsTall: true),
        ["advertisement"] = new([Page(), Advertisement(), Header(60)], IsTall: true),
        ["advertisement at the bottom"] = new([Page(), Advertisement(fromBottom: 250), Header(60)], IsTall: true),
        ["advertisement over the end of the lines"] = new([Page(40, 600), Advertisement(), Header(60)], IsTall: true),
        ["large advertisement"] = new([Page(), Advertisement(440, 340, 300, 320), Header(60)], IsTall: true),
        ["button"] = new([Page(), Button()]),
        ["button at the edge"] = new([Page(), Button(fromBottom: 50)]),
        ["button far up"] = new([Page(), Button(fromBottom: 260)]),
        ["two buttons"] = new([Page(), Button(), Button(fromBottom: 160)]),
        ["button in the margin"] = new([Page(right: 700), Button(fromRight: 120)]),
        ["arrows in both margins"] = new([Page(120, 660), Arrow(20), Arrow(Width - 60)]),
        ["arrows in both margins below a bar"] = new([Page(120, 660), Header(56), Arrow(20), Arrow(Width - 60)]),

        // Near the top, where the page may never be seen above them. The picture begins with them.
        ["card near the top"] = new([Page(), HighCard(20)]),
        ["card near the top below a bar"] = new([Page(), Header(60), HighCard(76)]),
        ["wide card near the top below a bar"] = new([Page(), Header(60), HighCard(130, left: 390, width: 390)], IsTall: true),
        ["card near the top beside the text"] = new([Page(right: 420), HighCard(20)]),
        ["card near the top over short lines below a bar"] = new([Page(right: 420), Header(60), HighCard(130, left: 20)], IsTall: true),
        ["card near the top over the end of the lines below a bar"] = new([Page(right: 600), Header(60), HighCard(76)]),
        ["card near the top over cards"] = new([Backdrop(1), RoundCards(40, 720, 220), HighCard(20)]),
        ["card near the top over cards below a bar"] = new([Backdrop(1), RoundCards(40, 720, 220), Header(60), HighCard(76)]),
        ["button over the edge of a bar"] = new([Page(), Header(60), Pill(36, 376, 48, 64)]),
        ["button over the edge of a bar and cards"] = new([Backdrop(1), RoundCards(40, 720, 220), Header(60), Pill(36, 640, 48, 48)]),
        ["button at the top"] = new([Page(), Pill(0, 600, 160, 44)]),
        ["button at the top over cards"] = new([Backdrop(1), RoundCards(40, 720, 220), Pill(0, 600, 160, 44)]),
        ["button near the top"] = new([Page(), Pill(16)]),
        ["small button near the top"] = new([Page(), Pill(120, 640, 48, 48)]),
        ["small button near the top over cards"] = new([Backdrop(1), RoundCards(40, 720, 220), Pill(40, 640, 48, 48)]),
        ["button near the top below a bar"] = new([Page(), Header(60), Pill(76)]),
        ["button right below a bar"] = new([Page(), Header(60), Pill(60)]),
        ["small button near the top below a bar"] = new([Page(), Header(60), Pill(76, 640, 48, 48)]),
        ["button near the top over cards"] = new([Backdrop(1), RoundCards(40, 720, 220), Header(60), Pill(76)]),

        // What comes or goes while the page scrolls. A window tall enough shows it at the end, or not at all.
        ["card that appears"] = new([Page(), When(top => top >= 420, Card())]),
        ["card that appears late"] = new([Page(), When(top => top >= 660, Card())]),
        ["card that goes away"] = new([Page(), When(top => top < 660, Card())]),
        ["button that appears"] = new([Page(), When(top => top >= 180, Button())]),
        ["bar that appears"] = new([Page(), When(top => top >= 420, StatusBar(48))]),
        ["bar that goes away"] = new([Page(), When(top => top < 660, StatusBar(48))]),
        ["header that appears"] = new([Page(), When(top => top >= 420, Header(99))], [Page()]),
        // The next edge is far below the header.
        ["header that appears over large pictures"] = new([Pictures(), When(top => top >= 250, Header(59))], [Pictures()]),

        // A column of boxes beside the text.
        ["boxes"] = new([Page(20, 440, FooterRow), Boxes(_ => 0), Footer(), SmallCard()]),
        ["boxes that stop at their end"] =
            new([Page(20, 440, FooterRow), Boxes(StopsLate, 900), Footer()], [Page(20, 440, FooterRow), Boxes(_ => 0, 900), Footer()]),
        ["boxes that stop at their end below a card"] =
            new([Page(20, 440, FooterRow), Boxes(StopsLate, 900), Footer(), SmallCard()], [Page(20, 440, FooterRow), Boxes(_ => 0, 900), Footer(), SmallCard()]),
        ["boxes that stop early"] =
            new([Page(20, 440, FooterRow), Boxes(StopsEarly, 780), Footer()], [Page(20, 440, FooterRow), Boxes(_ => 0, 780), Footer()]),
        ["boxes that stop early below a card"] =
            new([Page(20, 440, FooterRow), Boxes(StopsEarly, 780), Footer(), SmallCard()], [Page(20, 440, FooterRow), Boxes(_ => 0, 780), Footer(), SmallCard()]),
        ["boxes that an advertisement pushes down"] =
            new([Page(20, 440, FooterRow), Boxes(Pushed), Footer(Pushed)], [Page(20, 440, FooterRow), Boxes(_ => 0), Footer(_ => 77)]),
        ["boxes that an advertisement pushes down below a card"] =
            new([Page(20, 440, FooterRow), Boxes(Pushed), Footer(Pushed), SmallCard()], [Page(20, 440, FooterRow), Boxes(_ => 0), Footer(_ => 77), SmallCard()], 400),

        // Two columns of cards. The one on the right is shorter, and stays once its last card is in view. The color
        // behind the cards never moves, and may be another one at the top of the window.
        ["cards"] = new([Backdrop(1), RoundCards(40, 420, 260), RoundCards(480, 220, 150, cards: 4, stick: 162)]),
        ["many cards"] = new([Backdrop(1), RoundCards(40, 420, 260), RoundCards(480, 220, 150, cards: 6, stick: 490)]),
        ["cards on a color that changes"] =
            new([Backdrop(100), RoundCards(40, 420, 260), RoundCards(480, 220, 150, cards: 4, stick: 162)], Allowed: 2200),

        // The contents of an article, with a mark at the current section.
        ["contents"] = new([Page(40, 520), Contents(14, 364, Section)], [Page(40, 520), Contents(14, 364, _ => 0)]),
        ["contents below a bar"] =
            new([Page(40, 520), Header(56), Contents(14, 364, Section, 76)], [Page(40, 520), Header(56), Contents(14, 364, _ => 0, 76)]),
        ["contents that scroll by themselves"] =
            new([Page(40, 520), Contents(40, 420, LateSection)], [Page(40, 520), Contents(40, 420, _ => 6)], 8),
        ["contents that scroll by themselves above the footer"] =
            new([Page(40, 520, FooterRow), Contents(40, 420, LateSection, end: 1180), Footer()],
                [Page(40, 520, FooterRow), Contents(40, 420, _ => 6, end: 1180), Footer()], 100),
        ["contents and a button"] = new([Page(40, 520), Contents(8, 208, _ => 0), Button(fromRight: 120)]),
        ["contents and a button above the footer"] =
            new([Page(40, 520, FooterRow), Contents(8, 208, _ => 0), Footer(), Button(fromRight: 120)], Allowed: 200),
        ["long contents and a button"] = new([Page(40, 520), Contents(16, 416, _ => 0), Button(fromRight: 120)]),
        ["long contents and a button above the footer"] =
            new([Page(40, 520, FooterRow), Contents(16, 416, _ => 0, end: 1180), Footer(), Button(fromRight: 120)]),

        // A menu with something at the bottom of the window.
        ["menu with an account at its bottom"] = new([Page(280, 740), Sidebar(), Account()]),
        ["menu with an account at its bottom and a button"] = new([Page(280, 740), Sidebar(), Account(), Button()]),
        ["menu on the color of the page"] = new([Page(280, 740), Items(12), Account()]),
        ["short menu on the color of the page"] = new([Page(280, 740), Items(5), Account()]),
        ["menu with a button over the footer"] = new([Page(280, 740, FooterRow), Items(10), Footer(), LargeButton()]),
        ["menu with a notice over its end"] = new([Page(280, 740), Items(20), Border(239), Notice()], Allowed: 3000),
        ["menu with a round notice over its end"] = new([Page(280, 740), Items(20), Border(239), RoundNotice()], Allowed: 3000),
        // The top of the button in the notice goes on as an edge of the picture.
        ["menu with a round notice beside a picture"] =
            new([Page(280, 780), Items(11), RoundNotice(), (window, _) => window.Picture(430, window.Rows - 94, 280, 90, 60000)]),
        ["menu in two parts"] = new([Page(280, 740), Items(8, row: 40), Items(3, row: 326, first: 100)]),
        ["menu in two parts far from each other"] = new([Page(280, 740), Items(8, row: 40), Items(3, row: 366, first: 100)]),
        ["menu whose last line goes up and comes down again"] = new(
            [Page(280, 740), (window, top) => Items(8, Math.Max(100 - top, 20))(window, top), (window, top) => window.Text(24, top < 300 ? 430 - Math.Min(top, 80) : 430, 42100, 14)],
            [Page(280, 740), Items(8, 100), (window, _) => window.Text(24, 430, 42100, 14)], IsTall: true),

        // Menus on both sides that mark the current line, which may lie above the one marked before. Some edges of
        // their letters happen to agree with the movement of the page.
        ["menus"] = Menus(12, 22, Section, 2000),
        ["menus of a few lines"] = Menus(5, 60, Section),
        ["menus that mark a line above"] = Menus(12, 22, Back),
        ["menus with lines far apart"] = Menus(9, 60, Section, 7000),
        ["menus with a step of whole lines"] = Menus(12, 30, Section, 3000),
        ["menus of a few high lines"] = Menus(6, 50, Section, 1000),
        ["menus of many high lines"] = Menus(12, 50, Section, 1000),
        ["menus of higher lines"] = Menus(8, 80, Section, 2000) with { IsTall = true },
    };

    // The rows that a notch of the wheel moves the page by, and those that are left for the last step.
    private static readonly (int Notch, int Last)[] Wheels = [(43, 97), (60, 2), (60, 16), (77, 163), (100, 230), (300, 120)];

    public static TheoryData<string> LayoutNames => [.. Layouts.Keys];

    [Theory]
    [MemberData(nameof(LayoutNames))]
    public void WhatFloatsAndWhatStaysAppearOnceWithAnyWheel(string name)
    {
        Layout layout = Layouts[name];
        foreach ((int notch, int last) in Wheels)
        {
            if ((layout.IsTall || layout.Allowed > 0) && notch >= Height / 2) continue;
            AssertCaptured(layout.Shown, layout.Picture ?? layout.Shown, notch, last, layout.Allowed, reason: $"notch {notch}");
        }
    }

    [Theory]
    [InlineData(43, 97)]
    [InlineData(60, 16)]
    [InlineData(77, 163)]
    public void ALargeCardNearTheTopIsWhole(int notch, int last)
    {
        // The page goes on behind it for several steps, and no view shows what is there.
        ScrollLayer[] layers = [Page(), Header(60), HighCard(130, left: 390, width: 390, rows: 280)];
        AssertCaptured(layers, layers, notch, last);
    }

    [Theory]
    [InlineData(43, 97)]
    [InlineData(60, 16)]
    public void ALargeCardBelowWhichThePageOnlyGoesAwayIsWhole(int notch, int last)
    {
        // Right below it nothing of the page can be seen to move.
        ScrollLayer[] layers = [Backdrop(1), RoundCards(40, 720, 220), Header(60), HighCard(180, left: 390, width: 390, rows: 280)];
        AssertCaptured(layers, layers, notch, last);
    }

    [Theory]
    [InlineData(32)]
    [InlineData(66)]
    public void WhatPlaysInAColumnBesideACardDoesNotMakeTheStepsShorter(int film)
    {
        // The last line of the column is right beside the card. Once the column has stuck, the line belongs to that, and so
        // does what is above it, although parts of the film there look the same for a step now and then.
        ScrollLayer column = (window, top) =>
        {
            int at = Math.Max(377 - top, 60);
            window.Text(560, at, 98000, 18);
            for (int part = 0; part < 30; part++)
            {
                int shown = Enumerable.Range(0, (top + 300) / 200).Last(step => step == 0 || Mix((uint)(film * 4096 + part * 64 + step)) % 5 > 0);
                window.Picture(560, at + 50 + part * 10, 200, 10, 7000 + shown * 100 + part);
            }

            window.Text(560, at + 380, 98001, 12);
        };
        ScrollLayer[] layers = [Page(40, 500), column, Card(left: 256, width: 288, rows: 102, fromBottom: 122)];
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, layers));
        for (int top = 100; top < 2400; top += 200)
        {
            ScrollAppendResult result = stitcher.Append(Paint(top, Height, layers), top == 100 ? 0 : 200, null, default);
            Assert.Equal((ScrollAppendKind.Appended, top), (result.Kind, stitcher.Height - Height));
            if (top > 500) Assert.True(stitcher.OpenRows >= stitcher.PageRows / 2, $"{stitcher.OpenRows} rows at {top}");
        }
    }

    [Theory]
    [InlineData("boxes")]
    [InlineData("contents")]
    [InlineData("menu in two parts")]
    [InlineData("menu with an account at its bottom and a button")]
    public void WindowsOfAnyWidthAreCaptured(string name)
    {
        // The scroll bar and what lies beside the page begin at another place in the cells each time.
        Layout layout = Layouts[name];
        Parallel.For(1, 32, left =>
        {
            (int notch, int last) = Wheels[left % 4];
            AssertCaptured([.. layout.Shown, ScrollBar(4000)], [.. layout.Picture ?? layout.Shown, ScrollBar(4000, thumb: false), FirstThumb],
                notch, last, reason: $"without {left}, notch {notch}", left: left);
        });

        // Where the page is before it scrolls.
        static void FirstThumb(ScrollPainter window, int top) => window.Fill(Width - 15, 0, 13, Height * Height / 4000, 0xFFA0A0A0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AScrollBarAtAnyScaleLeavesOnlyItsFirstThumb(bool hasMore)
    {
        // A wide thumb takes up more than one column, the last of which has the outline of the window as well. The mark in the
        // menu reaches as far as the scroll bar, below which there may be another one and a bar.
        Parallel.For(17, 44, width =>
        {
            int left = Width - width - 5, below = hasMore ? width + 30 : 0, track = Height - below - width * 2;
            (int notch, int last) = Wheels[width % 4];
            AssertCaptured([.. Layers(Section), Thumb], [.. Layers(_ => 0), FirstThumb], notch, last, right: Width - 5,
                reason: $"width {width}, notch {notch}", scale: width / 17.0);

            ScrollLayer[] Layers(Func<int, int> section) =>
            [
                Page(40, 520), (window, top) => window.Fill(700, 16 + section(top) * 26, left - 700, 22, 0xFFDCE8FF), Contents(14, 364, section),
                (window, _) =>
                {
                    window.Fill(left, 0, width, window.Rows, 0xFFFCFCFC);
                    for (int row = 0; row < window.Rows; row++) window.Fill(Width - 5, row, 1, 1, Mix((uint)row / 16) % 4 == 0 ? 0xFFF0F0F0 : 0xFFEFEFEF);
                    if (!hasMore) return;
                    window.Fill(0, window.Rows - below, Width, width, 0xFFFCFCFC);
                    window.Fill(width, window.Rows - below + width / 4, 300, width / 2, 0xFF8B8B8B);
                    StatusBar(30)(window, 0);
                },
            ];

            // The thumb, and the arrow below it.
            void Thumb(ScrollPainter window, int top)
            {
                window.Fill(left + width / 4, width + (int)((long)top * track / 4000), width / 2, track * Height / 4000, 0xFF8B8B8B);
                for (int row = 0; row < width / 4; row++) window.Fill(left + width / 4 + row, Height - below - width * 3 / 4 + row, width / 2 - row * 2, 1, 0xFF8B8B8B);
            }

            void FirstThumb(ScrollPainter window, int top) => window.Fill(left + width / 4, width, width / 2, track * Height / 4000, 0xFF8B8B8B);
        });
    }

    [Fact]
    public void AMarkThatGoesDownLikeAThumbKeepsTheOutlineBelowIt()
    {
        // It has columns of its own, beside the contents of an article. Below the outline of the window there is the color of the page.
        foreach ((int notch, int last) in Wheels)
            AssertCaptured([Page(40, 520), (window, top) => Mark(window, 100 + top / 10), Outline], [Page(40, 520), (window, _) => Mark(window, 100), Outline],
                notch, last, reason: $"notch {notch}");

        static void Mark(ScrollPainter window, int row) => window.Fill(600, row, 4, 30, 0xFF1F6FEB);

        static void Outline(ScrollPainter window, int top)
        {
            window.Fill(0, window.Rows - 4, Width, 4, White);
            window.Fill(0, window.Rows - 4, Width, 1, 0xFFD0D0D0);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1.5)]
    [InlineData(2.5)]
    public void AThinBarAtTheTopAndRoundCornersLeaveNoTrace(double scale)
    {
        // The bar shows how far the page has been read, and grows to the side. The first view has the upper corners
        // of the window, and the last one the others.
        foreach ((int notch, int last) in Wheels)
        {
            AssertCaptured([Page(80, 700), Frame], [Page(80, 700), Frame], notch, last, reason: $"frame, notch {notch}", scale: scale);
            AssertCaptured([Page(280, 740), Items(17), Frame], [Page(280, 740), Items(17), Frame], notch, last, 12, reason: $"menu, notch {notch}", scale: scale);
            AssertCaptured([Page(), ReadSoFar], [Page()], notch, last, reason: $"bar, notch {notch}", scale: scale);
            AssertCaptured([Pictures(margin: 0), RoundCorners], [Pictures(margin: 0), RoundCorners], notch, last, reason: $"corners, notch {notch}", scale: scale);
        }

        void ReadSoFar(ScrollPainter window, int top) => window.Fill(0, 0, Width * top / 3000, (int)(4 * scale), 0xFF1F6FEB);

        void RoundCorners(ScrollPainter window, int top) => Round(window, 0);

        // Its line is not as dark in the corners.
        void Frame(ScrollPainter window, int top)
        {
            window.Fill(0, 0, Width, 1, 0xFFD0D0D0);
            window.Fill(0, window.Rows - 1, Width, 1, 0xFFD0D0D0);
            window.Fill(0, 0, 1, window.Rows, 0xFFD0D0D0);
            window.Fill(Width - 1, 0, 1, window.Rows, 0xFFD0D0D0);
            Round(window, 2);
        }

        void Round(ScrollPainter window, int line)
        {
            double radius = 8 * scale;
            for (int row = 0; row < radius; row++)
            {
                int inset = (int)(radius - Math.Sqrt(radius * radius - (radius - row) * (radius - row)));
                foreach (int at in (int[])[row, window.Rows - 1 - row])
                {
                    window.Fill(0, at, inset, 1, White);
                    window.Fill(Width - inset, at, inset, 1, White);
                    window.Fill(inset, at, line, 1, 0xFFE4E4E4);
                    window.Fill(Width - inset - line, at, line, 1, 0xFFE4E4E4);
                }
            }
        }
    }

    [Fact]
    public void RegionsOfAnySizeAreCapturedWhateverChangesInThem()
    {
        // Low and narrow regions at any scale, windows that change from one view to the next, and steps in both directions.
        ScrollLayer[] all = [.. Layouts.Values.SelectMany(layout => layout.Shown)];
        Parallel.For(0, 3000, seed =>
        {
            var random = new Random(seed);
            int width = random.Next(1, Width + 1), left = random.Next(0, Width - width + 1), height = random.Next(8, 60), top = random.Next(400);
            ScrollLayer[] layers = [Page(random.Next(300), random.Next(320, Width)), .. random.GetItems(all, random.Next(4))];
            var stitcher = new ScrollStitcher(width, ScrollStitchOptions.Default with { Scale = 1 + seed % 4 });
            stitcher.Append(Region());
            int rows = height;
            for (int step = 0; step < 8; step++)
            {
                top = Math.Max(0, top + random.Next(-4, height * 3 / 4));
                if (random.Next(4) == 0) layers[random.Next(layers.Length)] = all[random.Next(all.Length)];
                bool takesAll = random.Next(2) == 0;
                rows += stitcher.Append(Region(), random.Next(height), movement => takesAll || movement.IsPage, default).AppendedRows;
                Assert.Equal((seed, width, rows), (seed, stitcher.ToImage().Width, stitcher.ToImage().Height));
            }

            ScrollFrame Region() => Cut(Paint(top, height, layers), left, width);
        });
    }

    // A card with a picture, two lines and a button, or a chat window.
    private static ScrollLayer Card(int left = 430, int width = 330, int rows = 196, int fromBottom = 220, int shadow = 0,
        uint fill = White, uint outline = 0xFF5068E8) => (window, _) =>
    {
        int at = window.Rows - fromBottom;
        if (shadow > 0) window.Shade(left, at + rows, width, shadow);
        window.Fill(left, at, width, rows, outline);
        window.Fill(left + 2, at + 2, width - 4, rows - 4, fill);
        window.Picture(left + 16, at + 16, 48, 48, 77);
        window.Text(left + 80, at + 20, 91001, (width - 120) / 8);
        window.Text(left + 80, at + 42, 91002, (width - 110) / 8);
        if (rows > 110)
        {
            window.Fill(left + 16, at + rows - 70, width - 32, 30, 0xFF6A5AF0);
            window.Text(left + width / 2 - 40, at + rows - 60, 91003, 10, White);
        }

        if (rows > 80) window.Text(left + width / 2 - 60, at + rows - 26, 91004, 15);
    };

    private static ScrollLayer SmallCard() => Card(left: 560, width: 236);

    // A title with messages below it.
    private static ScrollLayer Chat(int left, int width, int rows) => (window, _) =>
    {
        int at = window.Rows - rows - 20;
        window.Fill(left, at, width, rows, 0xFFB0B4BC);
        window.Fill(left + 1, at + 1, width - 2, rows - 2, White);
        window.Fill(left + 1, at + 1, width - 2, 44, 0xFF3264C8);
        for (int line = 0; line * 24 + 80 < rows; line++) window.Text(left + 20, at + 60 + line * 24, 61000 + line, 30 - line % 4 * 5);
    };

    // What asks for something at the top of the window.
    private static ScrollLayer HighCard(int top, int left = 500, int width = 280, int rows = 200) => (window, _) =>
    {
        window.Fill(left, top, width, rows, 0xFFDADCE0);
        window.Fill(left + 1, top + 1, width - 2, rows - 2, White);
        window.Text(left + 48, top + 16, 96000, (width - 100) / 8);
        window.Fill(left + 1, top + 40, width - 2, 1, 0xFFDADCE0);
        window.Text(left + 24, top + 56, 96001, (width - 48) / 8);
        window.Text(left + 24, top + 74, 96002, (width - 90) / 8);
        window.Fill(left + 16, top + rows - 48, width - 32, 32, 0xFF1A73E8);
        window.Text(left + 60, top + rows - 38, 96003, (width - 120) / 8, White);
    };

    private static ScrollLayer Pill(int top, int left = 300, int width = 200, int rows = 32) => (window, _) =>
    {
        window.Fill(left, top, width, rows, 0xFF1A73E8);
        window.Text(left + 14, top + rows / 2 - 5, 96010, (width - 28) / 8, White);
    };

    // All of it is a picture, which has more edges than the page.
    private static ScrollLayer Advertisement(int left = 484, int width = 300, int rows = 250, int fromBottom = 266) =>
        (window, _) => window.Picture(left, window.Rows - fromBottom, width, rows, 60000);

    // To the page before this one or after it, in the middle of the window.
    private static ScrollLayer Arrow(int left) => (window, _) => window.Text(left, Height / 2, 90006, 3);

    private static ScrollLayer Pictures(int margin = 60) => (window, top) =>
    {
        for (int picture = Math.Max(0, top / 420 - 1); picture * 420 < top + window.Rows; picture++)
        {
            window.Picture(margin, picture * 420 + 30 - top, Width - margin * 2, 280, 40000 + picture);
            window.Text(60, picture * 420 + 340 - top, 41000 + picture, 50);
        }
    };

    private static ScrollLayer When(Func<int, bool> shown, ScrollLayer layer) => (window, top) =>
    {
        if (shown(window.Rows > Height ? window.Rows - Height : top)) layer(window, top);
    };

    private static ScrollLayer Footer(Func<int, int>? pushed = null) => (window, top) =>
    {
        int at = FooterRow + (pushed?.Invoke(top) ?? 0) - top;
        window.Fill(0, at, Width, 900, 0xFFF0F2F6);
        for (int line = 0; line < 24; line++) window.Text(40 + line % 3 * 240, at + 20 + line * 26, 80000 + line, 22);
    };

    // They go down on the page by some rows, which depends on how far it has scrolled.
    private static ScrollLayer Boxes(Func<int, int> down, int end = FooterRow) => (window, top) =>
    {
        for (int box = 0; box * 130 + 130 <= end; box++)
        {
            int at = box * 130 + 10 - top + down(top);
            window.Fill(480, at, 260, 118, 0xFFD8DCE4);
            window.Fill(481, at + 1, 258, 116, White);
            window.Text(494, at + 14, 30000 + box, 14);
            window.Picture(494, at + 34, 70, 70, 300 + box);
            window.Text(580, at + 44, 31000 + box, 10);
            window.Text(580, at + 66, 32000 + box, 12);
        }
    };

    private static int StopsLate(int top) => Math.Clamp(top - 300, 0, 300);

    private static int StopsEarly(int top) => Math.Clamp(top - 180, 0, 420);

    private static int Pushed(int top) => top < 400 ? 0 : top < 650 ? 37 : 77;

    private static int Section(int top) => Math.Min(13, top / 90);

    private static int LateSection(int top) => 6 + Math.Min(33, top / 90);

    // Lines that stay below the top of the window, with the current one marked. If they do not fit, they scroll
    // so that it is in the middle, and have a scroll bar.
    private static ScrollLayer Contents(int lines, int rows, Func<int, int> section, int stick = 16, int end = int.MaxValue) => (window, top) =>
    {
        int now = section(top), all = lines * 26, scrolled = all <= rows ? 0 : Math.Clamp(now * 26 - rows / 2, 0, all - rows);
        int place = end == int.MaxValue ? stick : Math.Min(stick, end - top - rows);
        for (int line = 0; line < lines; line++)
        {
            int at = place + line * 26 - scrolled;
            if (at < place || at + 22 > place + rows) continue;
            if (line == now) window.Fill(560, at, 176, 22, 0xFFDCE8FF);
            window.Text(570, at + 6, 41000 + line, 14 + line % 5, line == now ? 0xFF1840C0 : 0xFF404448);
        }

        if (all <= rows) return;
        window.Fill(744, place, 8, rows, 0xFFF0F0F0);
        window.Fill(745, place + scrolled * rows / all, 6, rows * rows / all, 0xFFB0B0B0);
    };

    private static ScrollLayer Items(int items, int row = 70, int first = 0) => (window, _) =>
    {
        for (int item = first; item < first + items; item++) window.Text(20, row + (item - first) * 28, 42000 + item, 12 + item % 7);
    };

    private static int Back(int top) => top == 0 ? 2 : Section(top);

    private static Layout Menus(int lines, int height, Func<int, int> section, int text = 0)
    {
        return new([Page(200, 600), Lines(0, 20, section), Lines(610, 14, section)], [Page(200, 600), Lines(0, 20, _ => section(0)), Lines(610, 14, _ => section(0))]);

        ScrollLayer Lines(int left, int row, Func<int, int> section) => (window, top) =>
        {
            for (int line = 0; line < lines; line++)
            {
                int at = row + line * height;
                bool isCurrent = line == section(top);
                if (at + height > Height) continue;
                if (isCurrent) window.Fill(left, at, 170, height, 0xFFDDF2FF);
                if (isCurrent) window.Fill(left, at, 2, height, 0xFF1060D0);
                window.Text(left + 12, at + height / 2 - 5, 43000 + text + left + line, 4 + line % 4, isCurrent ? 0xFF1060D0 : 0xFF202020);
            }
        };
    }

    private static ScrollLayer Sidebar() => (window, top) =>
    {
        window.Fill(0, 0, 240, window.Rows, 0xFFF6F7F9);
        window.Fill(239, 0, 1, window.Rows, 0xFFD8DCE2);
        window.Fill(16, window.Rows - 52, 208, 1, 0xFFD0D4DA);
        Items(12)(window, top);
    };

    private static ScrollLayer Account() => (window, _) => window.Text(24, window.Rows - 34, 42100, 14);

    private static ScrollLayer Border(int left) => (window, _) => window.Fill(left, 0, 1, window.Rows, 0xFFD8DCE2);

    // What a page asks for at the bottom of the window.
    private static ScrollLayer Notice() => Card(left: 20, width: 400, rows: 176, fromBottom: 198, fill: 0xFFEDF5FD);

    // Its corners are round, and there is a shadow all around it.
    private static ScrollLayer RoundNotice() => (window, _) =>
    {
        const int left = 21, right = 420, corner = 8;
        int top = window.Rows - 198, bottom = window.Rows - 22;
        for (int row = top - corner; row < bottom + corner; row++)
        {
            for (int x = left - corner; x < right + corner; x++)
            {
                int beside = Math.Max(0, Math.Max(left + corner - x, x - (right - corner - 1)));
                int above = Math.Max(0, Math.Max(top + corner - row, row - (bottom - corner - 1)));
                double inside = corner - Math.Sqrt(beside * beside + above * above);
                if (inside >= 0) window.Fill(x, row, 1, 1, inside < 1 ? 0xFF2445B3 : 0xFFEDF5FD);
                else window.Fill(x, row, 1, 1, White - (uint)Math.Max(0, 24 + inside * 3) * 0x010101);
            }
        }

        window.Text(left + 24, top + 30, 95100, 40);
        window.Text(left + 24, top + 60, 95101, 44);
        window.Text(left + 24, top + 90, 95102, 30);
        window.Fill(left + 24, top + 120, 160, 30, 0xFF10121C);
    };

    // White at the top of the window, and gray below these rows.
    private static ScrollLayer Backdrop(int rows) => (window, _) =>
    {
        for (int row = 0; row < window.Rows; row++) window.Fill(0, row, Width, 1, White - (uint)(14 * Math.Min(row, rows) / rows) * 0x010101);
    };

    // They stay where they are after the page has moved by some rows.
    private static ScrollLayer RoundCards(int left, int width, int rows, int cards = 12, int stick = int.MaxValue) => (window, top) =>
    {
        for (int card = 0; card < cards; card++)
        {
            int at = 100 + card * (rows + 14) - Math.Min(top, stick);
            for (int row = 0; row < rows; row++)
            {
                int corner = Math.Max(0, 12 - Math.Min(row, rows - 1 - row)), inset = 12 - (int)Math.Sqrt(144 - corner * corner);
                window.Fill(left + inset, at + row, width - inset * 2, 1, White);
            }

            window.Text(left + 20, at + 20, 33000 + left + card, width / 16);
            window.Picture(left + 20, at + 46, 60, 60, 400 + left + card);
            for (int line = 0; line * 24 + 60 < rows; line++) window.Text(left + 96, at + 50 + line * 24, 34000 + left + card * 20 + line, (width - 130) / 8 - line % 3);
        }
    };

    private static ScrollLayer LargeButton() => (window, _) =>
    {
        window.Fill(16, window.Rows - 60, 160, 44, 0xFF284890);
        window.Text(24, window.Rows - 42, 42100, 14, White);
    };
}
