using System.Runtime.InteropServices;
using MyCapture.Core.Capture;
using Xunit;
using static MyCapture.Core.Tests.ScrollPictureAssert;
using static MyCapture.Tests.ScrollPainter;

namespace MyCapture.Core.Tests;

/// <summary>
/// Menus, bars and titles that go up with the page and then stay. Where they stop within a step decides what the
/// two viewports have in common, so each starts at several rows of the page and is scrolled with several wheels.
/// </summary>
public sealed class ScrollStitcherStickyTests
{
    private const int FooterRow = 1500;
    private const uint White = 0xFFFFFFFF;
    private const uint Line = 0xFFB0B4BC;

    private static readonly int[] Notches = [43, 60, 100, 150];

    // By the row at which it starts: what the window shows, and what the picture has to show, in which nothing
    // stays. The minimap of an editor is too small to be read and stays at the right.
    private sealed record Layout(Func<int, ScrollLayer[]> Shown, Func<int, ScrollLayer[]> Picture, int Right = Width);

    private static readonly Dictionary<string, Layout> Layouts = new()
    {
        ["menu"] = Both(stick => row => [Page(260), Menu(20, 200, 9, row, stick), Header(60)], 100),
        ["menu on the color of the page"] = Both(stick => row => [Page(260), Menu(20, 200, 9, row, stick, background: White), Header(60)], 100),
        ["menu without a bar at the top"] = Both(stick => row => [Page(260), Menu(20, 200, 9, row, stick)], 16),
        ["short menu"] = Both(stick => row => [Page(260), Menu(20, 200, 4, row, stick), Header(60)], 100),
        ["menu above a footer"] =
            Both(stick => row => [Page(260, 740, FooterRow), Menu(20, 200, 9, row, stick, FooterRow), Footer(), Header(60)], 100),
        ["card"] = Both(stick => row => [Page(40, 520), Card(row, stick), Header(60)], 90),
        // Its edges share their cells with the end of the shadow at the top.
        ["column that waits at its end"] = new(row => [Page(40, 500), Column(500 + row, 87), Header(60, 60), StatusBar(24)],
            row => [Page(40, 500), Column(500 + row, 0), Header(60, 60), StatusBar(24)]),
        ["menus on both sides"] = Both(stick => row =>
            [Page(240, 520), Menu(20, 200, 9, row, stick), Menu(560, 200, 6, row / 2 + 60, stick, background: White), Header(60)], 100),
        // It marks the section in view once it stays, which the picture has no place for.
        ["contents"] = new(row => [Page(40, 520), Contents(row, 100, top => Math.Clamp((top - row + 100) / 130, 0, 9)), Header(60)],
            row => [Page(40, 520), Contents(row, int.MinValue, _ => 0), Header(60)]),

        ["bar"] = Both(stick => row => [Page(), Bar(0, Width, row, stick), Header(60)], 60),
        ["bar on the color of the page"] = Both(stick => row => [Page(), Bar(0, Width, row, stick, White), Header(60)], 60),
        ["bar without another at the top"] = Both(_ => row => [Page(), Bar(0, Width, row, 0)], 0),
        ["bar above the page beside a menu"] =
            Both(stick => row => [Page(260), Bar(250, 500, row, stick), Menu(20, 200, 9, 60, 60), Header(60)], 60),
        ["titles"] = Both(stick => row => [Page(), Titles(60 + row % 640, stick, 700), Header(60)], 60),
        ["titles close to each other"] = Both(stick => row => [Page(), Titles(60 + row % 200, stick, 260), Header(60)], 60),

        // The first line of the function in view stays at the top of an editor.
        ["editor"] = new(row => [Code(row), FixedLines(row)], row => [Code(row)]),
        ["editor below tabs"] = new(row => [Code(row), FixedLine(row, 60), Header(60)], row => [Code(row), Header(60)]),
        ["editor with a minimap"] = new(row => [Source(row), Scopes(row), Minimap(), Tabs()], row => [Source(row), Tabs()], SourceWidth),
    };

    public static TheoryData<string> LayoutNames => [.. Layouts.Keys];

    [Theory]
    [MemberData(nameof(LayoutNames))]
    public void WhatStaysAppearsOnceWhereverItStarts(string name)
    {
        Layout layout = Layouts[name];
        Parallel.For(0, 24, index =>
        {
            int row = 103 + index / Notches.Length * 149 + index, notch = Notches[index % Notches.Length];
            // Below the four items of the short menu its box is empty.
            AssertCaptured(layout.Shown(row), layout.Picture(row), notch, 163, right: layout.Right, reason: $"row {row}, notch {notch}",
                empty: name == "short menu" ? 200 / 16 : 0);
        });
    }

    // Lines that a program draws at fractions of a pixel go a row or two less than others as well.
    [Theory]
    [InlineData("menu", 100)]
    [InlineData("menu on the color of the page", 100)]
    [InlineData("menu without a bar at the top", 16)]
    [InlineData("short menu", 100)]
    [InlineData("menu above a footer", 100)]
    [InlineData("menus on both sides", 100)]
    [InlineData("card", 90)]
    [InlineData("contents", 100)]
    [InlineData("column that waits at its end", 100)]
    [InlineData("bar", 60, 2)]
    [InlineData("bar on the color of the page", 60, 2)]
    [InlineData("bar above the page beside a menu", 60, 2)]
    [InlineData("titles", 0, 2)]
    [InlineData("titles close to each other", 0, 2)]
    public void WhatStaysARowOrTwoBeforeThePageStopsAppearsOnce(string name, int stick, int least = 1)
    {
        Layout layout = Layouts[name];
        foreach (int notch in Notches)
            for (int less = least; less <= 2; less++)
            {
                int row = stick + Math.Clamp(Height / 4 / notch, 1, 3) * notch - less;
                AssertCaptured(layout.Shown(row), layout.Picture(row), notch, 163, right: layout.Right, reason: $"row {row}, notch {notch}",
                    empty: name == "short menu" ? 200 / 16 : 0);
            }
    }

    [Theory]
    [InlineData(107, 53, 300, 6, 52, 272)]
    [InlineData(44, 16, 300, 6, 52, 272)]
    public void WhereOnlyAMenuIsSelectedTheBarBelowItStaysTheEnd(int left, int width, int row, int from, int first, int second)
    {
        // It goes up with the page at first, and nothing else does.
        ScrollLayer[] window = [Menu(24, 200, 8, row, 0), StatusBar(40)];
        var stitcher = new ScrollStitcher(width, ScrollStitchOptions.Default);
        stitcher.Append(Show(from));
        Assert.Equal(first, stitcher.Append(Show(from + first), first, null, default).AppendedRows);
        Assert.Equal(second, stitcher.Append(Show(from + first + second), second, null, default).AppendedRows);
        AssertSame(Show(from, Height + first + second), stitcher);

        ScrollFrame Show(int top, int height = Height) => Cut(Paint(top, height, window), left, width);
    }

    // The edges of a bar run through all the columns of the window, and a wide one has many of them.
    [Theory]
    [InlineData(0)]
    [InlineData(1400)]
    [InlineData(2800)]
    public void HowFarABarGoesUntilItStaysDoesNotHideHowFarThePageGoes(int margin)
    {
        var stitcher = new ScrollStitcher(Width + margin * 2, ScrollStitchOptions.Default);
        stitcher.Append(Widen(Paint(0, Height, Layers(0))));
        foreach (int top in (int[])[300, 540, 780, 900])
            Assert.Equal((ScrollAppendKind.Appended, top), (stitcher.Append(Widen(Paint(top, Height, Layers(0)))).Kind, stitcher.Height - Height));
        AssertSame(Widen(Paint(0, Height + 900, Layers(int.MinValue))), stitcher);

        ScrollLayer[] Layers(int stick) =>
        [
            Page(260, 580), Menu(20, 200, 12, 110, stick + 50), Menu(600, 180, 10, 110, stick + 50, background: White),
            OnPage(0, (window, at) => window.Fill(0, at, Width, 60, 0xFFE0E4EA)), Bar(0, Width, 60, stick),
        ];

        ScrollFrame Widen(ScrollFrame window)
        {
            int width = Width + margin * 2;
            byte[] pixels = new byte[width * window.Height * ScrollFrame.BytesPerPixel];
            for (int row = 0; row < window.Height; row++)
            {
                Span<uint> wide = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan()).Slice(row * width, width);
                ReadOnlySpan<uint> line = RowOf(window, row);
                wide[..margin].Fill(line[0]);
                line.CopyTo(wide[margin..]);
                wide[(margin + Width)..].Fill(line[^1]);
            }

            return new ScrollFrame(width, window.Height, pixels);
        }
    }

    // The same layers with nothing that stays.
    private static Layout Both(Func<int, Func<int, ScrollLayer[]>> layers, int stick) => new(layers(stick), layers(int.MinValue));

    private static int Place(int row, int top, int stick) => Math.Max(row - top, stick);

    private static ScrollLayer Footer() => (window, top) =>
    {
        window.Fill(0, FooterRow - top, Width, 900, 0xFFF0F2F6);
        for (int line = 0; line < 24; line++) window.Text(40 + line % 3 * 240, FooterRow - top + 20 + line * 26, 80000 + line, 22);
    };

    private static ScrollLayer Card(int row, int stick) => (window, top) =>
    {
        int at = Place(row, top, stick);
        window.Fill(560, at, 200, 180, Line);
        window.Fill(561, at + 1, 198, 178, White);
        for (int line = 0; line < 5; line++) window.Text(576, at + 16 + line * 30, 45000 + line, 18 - line);
    };

    // Once its end has come into view it stays for some rows, and then goes on with the page.
    private static ScrollLayer Column(int height, int wait) => (window, top) =>
    {
        int own = 76 + height - top, end = Math.Max(own, Math.Min(window.Rows - 40, own + wait));
        for (int card = 0; card * 150 < height; card++)
        {
            int at = end - height + card * 150, rows = Math.Min(130, height - card * 150);
            window.Fill(524, at, 230, rows, 0xFFE4E8F0);
            window.Picture(540, at, 200, rows, 45100 + card);
        }
    };

    private static ScrollLayer Contents(int row, int stick, Func<int, int> section) => (window, top) =>
    {
        int at = Place(row, top, stick), now = section(top);
        for (int line = 0; line < 10; line++)
        {
            if (line == now) window.Fill(560, at + line * 28, 3, 22, 0xFF3264C8);
            window.Text(572, at + line * 28 + 6, 48000 + line, 18 - line % 5, line == now ? 0xFF3264C8 : 0xFF606468);
        }
    };

    private static ScrollLayer Bar(int left, int width, int row, int stick, uint fill = 0xFFF4F6FA) => (window, top) =>
    {
        int at = Place(row, top, stick);
        window.Fill(left, at, width, 44, fill);
        window.Fill(left, at + 43, width, 1, Line);
        window.Text(left + 16, at + 17, 46000, 14);
        window.Text(left + width - 120, at + 17, 46001, 10);
    };

    // Each stays until the next one pushes it out.
    private static ScrollLayer Titles(int row, int stick, int every) => (window, top) =>
    {
        for (int title = 0; title < 12; title++)
        {
            int own = row + title * every - top, at = Math.Min(Math.Max(own, stick), own + every - 30);
            if (at > window.Rows || at < -30) continue;
            window.Fill(0, at, Width, 30, 0xFFE8ECF4);
            window.Text(20, at + 10, 47000 + title, 20);
        }
    };

    // Lines of code with their numbers, in functions of forty lines with blocks of thirteen in them.
    private const int CodeRows = 19;

    private static ScrollLayer Code(int offset) => (window, top) =>
    {
        for (int line = Math.Max(0, top / CodeRows - 1); line * CodeRows < top + window.Rows; line++)
            if ((line + offset) % 40 != 39) CodeLine(window, line * CodeRows - top, line, (line + offset) % 40);
    };

    private static void CodeLine(ScrollPainter window, int at, int line, int place)
    {
        window.Text(8, at + 5, 70000 + line, 4, 0xFF9098A0);
        window.Text(56 + (place == 0 ? 0 : place % 13 == 1 ? 32 : 64), at + 5, 71000 + line, place == 0 ? 30 : 12 + line * 7 % 40);
    }

    private static ScrollLayer FixedLines(int offset) => (window, top) =>
    {
        int line = top / CodeRows, place = (line + offset) % 40, block = place % 13, lines = 0;
        if (top == 0 || place is 0 or 39) return;
        Fix(line - place);
        if (place > 13 && block > 1) Fix(line - block + 1);
        window.Fill(0, lines * CodeRows, 740, 1, 0xFFD0D4DC);

        void Fix(int first)
        {
            window.Fill(0, lines * CodeRows, 740, CodeRows, White);
            CodeLine(window, lines++ * CodeRows, first, (first + offset) % 40);
        }
    };

    private static ScrollLayer FixedLine(int offset, int at) => (window, top) =>
    {
        int line = top / CodeRows, place = (line + offset) % 40;
        if (top == 0 || place is 0 or 39) return;
        window.Fill(0, at, 740, CodeRows, White);
        CodeLine(window, at, line - place, 0);
        window.Fill(0, at + CodeRows, 740, 1, 0xFFD0D4DC);
    };

    // The same below tabs, with guides for the blocks, numbers of which only the last digits change, and up to
    // three lines that stay and that the end of their block pushes out.
    private const int SourceTop = 35;
    private const int SourceWidth = 700;
    private const int Function = 60;

    private static ScrollLayer Source(int offset) => (window, top) =>
    {
        for (int line = 0; line * CodeRows < top + window.Rows; line++)
            if ((line + 1) * CodeRows > top - SourceTop) SourceLine(window, SourceTop + line * CodeRows - top, line, offset);
        window.Fill(SourceWidth, 0, Width - SourceWidth, window.Rows, White);
    };

    private static void SourceLine(ScrollPainter window, int at, int line, int offset)
    {
        string number = $"{line + 1}";
        for (int digit = 0; digit < number.Length; digit++)
            window.Text(40 - (number.Length - digit) * 8, at + 5, 90100 + number[digit], 1, 0xFF9098A0);
        int place = (line + offset) % Function, depth = place == 0 ? 0 : place is <= 15 or >= 40 ? 1 : place % 8 > 1 ? 3 : 2;
        if (place == Function - 1 || line % 11 == 7) return;
        for (int guide = 0; guide < depth; guide++) window.Fill(56 + guide * 32, at, 1, CodeRows, 0xFFE0E4EA);
        window.Text(60 + depth * 32, at + 5, place == 0 ? 75000 + line : 72000 + line % 97,
            place == 0 ? 26 : 8 + line * 7 % (71 - depth * 4), line % 5 == 0 ? 0xFF2060C0 : 0xFF202020);
    }

    private static ScrollLayer Scopes(int offset) => (window, top) =>
    {
        int first = top / CodeRows, start = first - (first + offset) % Function, lines = 0;
        bool isPushed = false;
        if (top == 0 || start < 0) return;
        Fix(start, start + 58);
        if (first + 1 >= start + 15 && first < start + 39)
        {
            Fix(start + 15, start + 39);
            int inner = first + 2 - (first + 2 + offset) % 8;
            if (inner > start + 15) Fix(inner, Math.Min(inner + 7, start + 39));
        }

        window.Fill(0, SourceTop + lines * CodeRows, SourceWidth, 1, 0xFFD8DCE2);
        if (lines > 0) window.Shade(0, SourceTop + lines * CodeRows + 1, SourceWidth, 3);

        void Fix(int line, int end)
        {
            int next = SourceTop + lines * CodeRows, at = Math.Min(next, SourceTop + end * CodeRows - top);
            if (isPushed || SourceTop + line * CodeRows - top >= next || at < next - CodeRows) return;
            window.Fill(0, at, SourceWidth, CodeRows, White);
            SourceLine(window, at, line, offset);
            isPushed = at < next;
            lines++;
        }
    };

    private static ScrollLayer Tabs() => (window, _) =>
    {
        window.Fill(0, 0, Width, SourceTop, 0xFFF0F2F6);
        window.Text(20, 12, 92000, 12);
        window.Text(180, 12, 92001, 14, 0xFF808890);
    };

    private static ScrollLayer Minimap() => (window, top) =>
    {
        for (int line = 0; line < 280; line++)
        {
            int at = SourceTop + line * 2 - top / 12;
            if (at >= SourceTop) window.Fill(SourceWidth + 4 + line % 4 * 4, at, 10 + line * 7 % 50, 1, 0xFFB0B8C4);
        }

        window.Fill(Width - 14, SourceTop + top / 8, 14, 60, 0xFFC4C8CE);
    };
}
