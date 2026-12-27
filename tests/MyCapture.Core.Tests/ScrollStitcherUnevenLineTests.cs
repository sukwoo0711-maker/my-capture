using MyCapture.Core.Capture;
using MyCapture.Tests;
using Xunit;
using static MyCapture.Core.Tests.ScrollPictureAssert;
using static MyCapture.Tests.ScrollPainter;

namespace MyCapture.Core.Tests;

/// <summary>
/// Lists and tables whose lines are not a whole number of rows high, as in many programs for Windows. Each line is drawn
/// in the nearest row, so on the way up some of them go a row more than others.
/// </summary>
public sealed class ScrollStitcherUnevenLineTests
{
    private const int Names = 48;
    private const int Bar = Width - 17;
    private const uint Border = 0xFF000000;
    private const uint PaneColor = 0xFFF2F4F8;

    [Theory]
    [InlineData(17.25, false)]
    [InlineData(18.5, false)]
    [InlineData(18.96, false)]
    [InlineData(18.96, true)]
    [InlineData(19.96, true)]
    [InlineData(20.24, false)]
    [InlineData(21.28, true)]
    [InlineData(24.8, false)]
    [InlineData(39.18, true)]
    public void EachLineOfATableStaysWhole(double pitch, bool beside)
    {
        int left = beside ? 240 : 0, last = Names;
        ScrollFrame picture = Capture(PaintTable, pitch, out int lines), tall = Paint(0, picture.Height + 40, PaintTable);
        for (int line = 0; line < lines; line++)
        {
            int at = RowOfLine(line, pitch) + 4, found = Find(tall, at, picture, last, left);
            Assert.True(found >= 0, $"The text of line {line} at {at} is not whole after row {last}.");
            Assert.True(line == 0 || found - last <= pitch, $"Line {line} at {found} is too far below row {last}.");
            last = found + 10;
            for (int row = last; row < Math.Min(found + pitch - 4, picture.Height); row++)
                Assert.True(RowOf(picture, row)[left..Bar].IndexOfAnyExcept(Border) < 0 == IsBorder(picture, row, left), $"The border at {row} is not whole.");
        }

        Assert.Equal(lines - 1, Enumerable.Range(Names, last - Names).Count(row => IsBorder(picture, row, left)));
        if (beside) Assert.Equal(PaneColor, RowOf(picture, picture.Height - 2)[2]);

        void PaintTable(ScrollPainter window, int first) => PaintLines(window, first, pitch, left);
    }

    /// <summary>The same picture in front of each line, which looks the same before and after the wheel has been turned.</summary>
    [Theory]
    [InlineData(18.96)]
    [InlineData(19.2)]
    [InlineData(19.96)]
    [InlineData(24.96)]
    [InlineData(32.21)]
    public void EachLineOfAListKeepsItsIcon(double pitch)
    {
        ScrollFrame picture = Capture(PaintList, pitch, out int lines), tall = Paint(0, picture.Height + 40, PaintList);
        for (int line = 0, last = Names; line < lines; line++)
        {
            int found = Find(tall, RowOfLine(line, pitch) + 4, picture, last, 0);
            Assert.True(found >= 0, $"Line {line} is not whole after row {last}.");
            last = found + 10;
        }

        void PaintList(ScrollPainter window, int first)
        {
            for (int line = first; RowOfLine(line - first, pitch) < window.Rows; line++)
            {
                int at = RowOfLine(line - first, pitch);
                window.Picture(12, at + 3, 14, 12, 7);
                window.Text(40, at + 4, line + 1, 8 + (int)(Mix((uint)line) % 50));
            }

            PaintNames(window);
        }
    }

    /// <summary>
    /// Text of another size in the same line, with a dash behind it. Its nearest row is not always as far away as that of
    /// the rest.
    /// </summary>
    [Theory]
    [InlineData(17, 0.5)]
    [InlineData(17.5, 0.5)]
    [InlineData(18.75, 0.5)]
    [InlineData(19, 0.5)]
    [InlineData(21, 0.5)]
    [InlineData(21.75, 0.5)]
    [InlineData(22.75, 0.5)]
    [InlineData(24.75, 0.5)]
    [InlineData(26.5, 0.5)]
    [InlineData(27, 0.5)]
    [InlineData(18.96, 0.5)]
    [InlineData(19.2, 0.35)]
    [InlineData(19.96, 0.5)]
    [InlineData(22.4, 0.8)]
    [InlineData(39.18, 0.5)]
    public void EachPartOfALineStaysWhole(double pitch, double lower)
    {
        ScrollFrame picture = Capture(PaintParts, pitch, out int lines), tall = Paint(0, picture.Height + 40, PaintParts);
        foreach ((int left, int right, double below) in new[] { (0, 240, 0), (240, Bar, lower) })
            for (int line = 0, last = Names; line < lines; line++)
            {
                int found = Find(tall, RowOfLine(line, pitch, below) + 4, picture, last, left, right);
                Assert.True(found >= 0, $"The part at {left} of line {line} is not whole after row {last}.");
                last = found + 10;
            }

        void PaintParts(ScrollPainter window, int first)
        {
            for (int line = first; RowOfLine(line - first, pitch) < window.Rows; line++)
            {
                window.Text(8, RowOfLine(line - first, pitch) + 4, line + 1, 10 + (int)(Mix((uint)line) % 12));
                window.Text(248, RowOfLine(line - first, pitch, lower) + 4, 4000 + line, 10 + (int)(Mix((uint)line * 7) % 40));
                window.Fill(720, RowOfLine(line - first, pitch, lower) + 8, 8, 2, Border);
            }

            PaintNames(window);
        }
    }

    /// <summary>The same in a window that moves by pixels, so that the names at the top cut a line after most steps.</summary>
    [Theory]
    [InlineData(19, 0.5)]
    [InlineData(20, 0.65)]
    [InlineData(21.28, 0.5)]
    [InlineData(22.4, 0.35)]
    [InlineData(39.18, 0.5)]
    public void EachPartOfALineStaysWholeBehindTheNames(double pitch, double lower)
    {
        const double notch = 48.4;
        ScrollFrame picture = Capture(PaintParts, notch, out _, wheel: 1), tall = Paint(0, picture.Height + 40, PaintParts);
        foreach ((int left, int right, double below) in new[] { (0, 240, 0), (240, Bar, lower) })
            for (int line = 0, last = Names; RowOfLine(line + 1, pitch) < picture.Height; line++)
            {
                int found = Find(tall, RowOfLine(line, pitch, below) + 4, picture, last, left, right);
                Assert.True(found >= 0, $"The part at {left} of line {line} is not whole after row {last}.");
                last = found + 10;
            }

        void PaintParts(ScrollPainter window, int first)
        {
            double gone = first * notch;
            for (int line = (int)(gone / pitch); RowOfLine(line, pitch, -gone) < window.Rows; line++)
            {
                window.Text(8, RowOfLine(line, pitch, -gone) + 4, line + 1, 10 + (int)(Mix((uint)line) % 12));
                window.Text(248, RowOfLine(line, pitch, lower - gone) + 4, 4000 + line, 10 + (int)(Mix((uint)line * 7) % 40));
            }

            PaintNames(window);
        }
    }

    /// <summary>
    /// Borders that run on through cells without words. Those look the same before and after, and some of the borders have
    /// gone a row less than the words, as if they had stayed. The words may come again, so that the table could have gone
    /// back as well.
    /// </summary>
    [Theory]
    [InlineData(17.25, 505, 1, 0.4, 33)]
    [InlineData(17.25, 748, 1, 0.4, 0)]
    [InlineData(18.96, 420, 5, 0.4, 0)]
    [InlineData(18.5, 860, 3, 0, 20)]
    [InlineData(18.96, 860, 3, 0, 0)]
    [InlineData(18.96, 860, 3, 0, 20)]
    [InlineData(19.96, 540, 3, 0, 20)]
    [InlineData(22.4, 361, 1, 0, 0)]
    [InlineData(24.8, 600, 3, 0, 0)]
    [InlineData(26.6, 300, 5, 0, 0)]
    [InlineData(39.18, 661, 1, 0, 0)]
    public void EachBorderRunsOnThroughEmptyCells(double pitch, int height, int wheel, double lower, int again)
    {
        double words = (int)((pitch - 11) / 2) + lower;
        ScrollFrame picture = Capture(PaintTable, pitch, out int lines, height, wheel), tall = Paint(0, picture.Height + 40, PaintTable);
        for (int line = 0, last = Names; line < lines; line++)
        {
            int found = Find(tall, RowOfLine(line, pitch, words), picture, last, 0);
            Assert.True(found >= 0, $"The words of line {line} are not whole after row {last}.");
            for (last = found + 10; last < picture.Height && RowOf(picture, last)[Bar - 1] != Border;) last++;
            Assert.True(last < Math.Min(found + pitch - 2, picture.Height), $"There is no border below line {line} at {found}.");
            Assert.True(RowOf(picture, last)[..Bar].IndexOfAnyExcept(Border) < 0, $"The border at {last} is not whole.");
            last++;
        }

        void PaintTable(ScrollPainter window, int first)
        {
            for (int line = first; RowOfLine(line - first, pitch) < window.Rows; line++)
            {
                int row = RowOfLine(line - first, pitch, words), name = again > 0 ? line % again : line;
                window.Text(8, row, line + 1, 3);
                window.Text(68, row, 1000 + name, 8);
                window.Text(208, row, 2000 + (line % 3), 4);
                window.Text(338, row, 3000 + name, 6);
                window.Fill(0, RowOfLine(line - first + 1, pitch) - 1, Bar, 1, Border);
            }

            foreach (int x in new[] { 60, 200, 330, 440 }) window.Fill(x, Names, 1, window.Rows, Border);
            PaintNames(window);
            ScrollBar(4000, above: Names)(window, (int)(first * pitch));
        }
    }

    /// <summary>What a window shows below its lines and does not scroll.</summary>
    public enum Below { Edge, StatusBar, StatusBarThatCounts, PlainStatusBar, Totals }

    /// <summary>
    /// A column with the same word in every line or every few lines, above something that stays. The line that this
    /// covers would tell that the words have stayed as well.
    /// </summary>
    [Theory]
    [InlineData(Below.Edge, 17.25, 420, 3, 3, 0, true)]
    [InlineData(Below.Edge, 18.96, 1000, 1, 1, 0, true)]
    [InlineData(Below.StatusBar, 17.25, 1000, 1, 3, 0.5, true)]
    [InlineData(Below.StatusBarThatCounts, 17.25, 361, 1, 1, 0.5, false)]
    [InlineData(Below.PlainStatusBar, 17.25, 420, 3, 3, 0.5, false)]
    [InlineData(Below.PlainStatusBar, 18.96, 361, 5, 1, 0.5, true)]
    [InlineData(Below.Totals, 17.25, 700, 3, 3, 0, false)]
    [InlineData(Below.Totals, 17.25, 1000, 3, 2, 0, true)]
    [InlineData(Below.Totals, 18.96, 420, 1, 3, 0, false)]
    public void EachLineStaysWholeAboveWhatDoesNotScroll(Below below, double pitch, int height, int wheel, int again, double lower,
        bool hasBorders)
    {
        int bar = below switch { Below.Edge => 1, Below.Totals => 21, _ => 24 };
        double words = (int)((pitch - 11) / 2) + lower;
        ScrollFrame picture = Capture(PaintWindow, pitch, out _, height, wheel), tall = Paint(0, picture.Height + 60, PaintTable);
        for (int line = 0, last = Names; RowOfLine(line + 1, pitch) < picture.Height - bar - 2; line++)
        {
            int at = RowOfLine(line, pitch, words), name = Find(tall, at, picture, last, 66, 199);
            Assert.True(name >= 0, $"The name of line {line} is not whole after row {last}.");
            Assert.InRange(Find(tall, at, picture, name - 2, 204, 326), name - 2, name + 2);
            last = name + 10;
        }

        Assert.Equal(below is Below.StatusBar or Below.StatusBarThatCounts ? bar : 0,
            Enumerable.Range(Names, picture.Height - Names).Count(row => RowOf(picture, row)[3] == BarColor));

        void PaintWindow(ScrollPainter window, int first)
        {
            PaintTable(window, first);
            PaintBelow(window, below, bar, first);
        }

        void PaintTable(ScrollPainter window, int first)
        {
            for (int line = first; RowOfLine(line - first, pitch) < window.Rows; line++)
            {
                int row = RowOfLine(line - first, pitch, words);
                window.Text(8, row, line + 1, 3);
                window.Text(68, row, 1000 + line, 8);
                window.Text(208, row, 2000 + (again > 1 && line % again == 1 ? 1 : 0), 4);
                window.Text(338, row, 3000 + line, 6);
                window.Text(450, row, 5000 + (line * 7), 12 + (int)(Mix((uint)line) % 16));
                if (hasBorders) window.Fill(0, RowOfLine(line - first + 1, pitch) - 1, Bar, 1, Border);
            }

            if (hasBorders) foreach (int x in new[] { 60, 200, 330, 440 }) window.Fill(x, Names, 1, window.Rows, Border);
            PaintNames(window);
            ScrollBar(4000, above: Names)(window, (int)(first * pitch));
        }
    }

    private const uint BarColor = 0xFFDDE4EE;

    private static void PaintBelow(ScrollPainter window, Below below, int rows, int first)
    {
        int top = window.Rows - rows;
        if (below == Below.Edge)
        {
            window.Fill(0, top, Width, 1, 0xFF7A7A7A);
            return;
        }

        window.Fill(0, top, Width, rows, below is Below.StatusBar or Below.StatusBarThatCounts ? BarColor : 0xFFFFFFFF);
        if (below == Below.PlainStatusBar) window.Fill(0, top, Width, 1, 0xFFB0B0B0);
        window.Text(12, top + 7, 9000, below == Below.Totals ? 4 : 9);
        window.Text(420, top + 7, 9100 + (below is Below.StatusBarThatCounts or Below.PlainStatusBar ? first : 0), 7);
        if (below != Below.Totals) return;
        // A line of the table like the others.
        window.Fill(0, top, Width, 1, Border);
        window.Text(208, top + 7, 9002, 4);
        window.Text(338, top + 7, 9003, 6);
        foreach (int x in new[] { 60, 200, 330, 440 }) window.Fill(x, top, 1, rows, Border);
    }

    private static int RowOfLine(int line, double pitch, double below = 0) => (int)Math.Round(Names + (line * pitch) + below);

    // Turns the wheel as the app does, by some lines a notch, until 60 lines have gone, by two at the end of the list, and
    // once more there. Tells how many lines the picture has to show.
    private static ScrollFrame Capture(ScrollLayer window, double pitch, out int lines, int height = Height, int wheel = 3)
    {
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, height, window));
        var measured = new List<double>();
        int first = 0, notches = 1;
        while (first < 60)
        {
            measured.Add((double)Step(notches * wheel, ScrollAppendKind.Appended) / notches);
            notches = Math.Clamp((int)(Math.Min(stitcher.PageRows / 2, stitcher.OpenRows) / Notch()), 1, Math.Min(notches * 2, 12));
        }

        Step(2, ScrollAppendKind.Appended);
        Step(0, ScrollAppendKind.NoNewContent);
        lines = first + (int)((height - Names) / pitch);
        return stitcher.ToImage();

        double Notch() => measured.Count == 0 ? 0 : measured.GroupBy(rows => Math.Round(rows, 1)).MaxBy(group => group.Count())!.Key;

        int Step(int turned, ScrollAppendKind kind)
        {
            bool isFirst = first == 0;
            ScrollAppendResult result = stitcher.Append(Paint(first += turned, height, window), (int)Math.Round(Notch() * notches),
                movement => (movement.IsPage && !movement.MayBeBox) || (isFirst && movement.Bottom - movement.Top >= height * 0.6), default);
            Assert.Equal((kind, first), (result.Kind, first));
            Assert.InRange(result.AppendedRows, (turned * pitch) - 2, (turned * pitch) + 2);
            return result.AppendedRows;
        }
    }

    private static void PaintLines(ScrollPainter window, int first, double pitch, int left)
    {
        for (int line = first; RowOfLine(line - first, pitch) < window.Rows; line++)
        {
            int at = RowOfLine(line - first, pitch), end = RowOfLine(line - first + 1, pitch) - 1;
            window.Text(left + 8, at + 4, line + 1, 4);
            window.Text(left + 128, at + 4, 3000 + (int)(Mix((uint)line) % 30), 7);
            // Only two different words, and a column with nothing but the lines of the table.
            window.Text(left + 240, at + 4, 4000 + (line % 7 / 4), 4);
            window.Text(left + 320, at + 4, 5000 + (int)(Mix((uint)line * 7) % 30), 9);
            window.Fill(left, end, Bar - left, 1, Border);
        }

        foreach (int x in new[] { 0, 120, 232, 312, 440 }) window.Fill(left + x, Names, 1, window.Rows, Border);
        // A pane beside the table.
        window.Fill(0, Names, left, window.Rows, PaneColor);
        for (int item = 0; item < 14 && left > 0; item++) window.Text(24, Names + 8 + (item * 20), 6000 + item, 12 + (item % 5));
        PaintNames(window);
        ScrollBar(4000, above: Names)(window, first * 19);
    }

    private static void PaintNames(ScrollPainter window)
    {
        window.Fill(0, 0, Width, Names, 0xFFF0F0F0);
        window.Fill(0, Names - 1, Width, 1, 0xFFC0C0C0);
        for (int name = 0; name < 6; name++) window.Text(8 + (name * 120), 20, 8000 + name, 6);
    }

    private static bool IsBorder(ScrollFrame picture, int row, int left)
    {
        // The narrowest column has words in every line, so only a border goes through it.
        ReadOnlySpan<uint> cells = RowOf(picture, row)[(left + 460)..Bar];
        return cells.IndexOf(Border) >= 0;
    }

    // The first row of the picture from the given one on that shows ten rows of the tall window.
    private static int Find(ScrollFrame tall, int top, ScrollFrame picture, int from, int left, int right = Bar)
    {
        for (int row = from; row < Math.Min(from + 60, picture.Height - 10); row++)
        {
            int same = 0;
            while (same < 10 && RowOf(tall, top + same)[left..right].SequenceEqual(RowOf(picture, row + same)[left..right])) same++;
            if (same == 10) return row;
        }

        return -1;
    }
}
