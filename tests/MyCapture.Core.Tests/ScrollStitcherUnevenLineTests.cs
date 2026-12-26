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

    /// <summary>Text of another size in the same line. Its nearest row is not always as far away as that of the rest.</summary>
    [Theory]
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
            }

            PaintNames(window);
        }
    }

    private static int RowOfLine(int line, double pitch, double below = 0) => (int)Math.Round(Names + (line * pitch) + below);

    // Turns the wheel as the app does, by three lines a notch, until 60 lines have gone, by two at the end of the list, and
    // once more there. Tells how many lines the picture has to show.
    private static ScrollFrame Capture(ScrollLayer window, double pitch, out int lines)
    {
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        stitcher.Append(Paint(0, Height, window));
        int first = 0, notch = 0, notches = 1;
        while (first < 60)
        {
            int rows = Step(notches * 3, ScrollAppendKind.Appended);
            notch = rows / notches;
            notches = Math.Clamp(Math.Min(stitcher.PageRows / 2, stitcher.OpenRows) / notch, 1, notches * 2);
        }

        Step(2, ScrollAppendKind.Appended);
        Step(0, ScrollAppendKind.NoNewContent);
        lines = first + (int)((Height - Names) / pitch);
        return stitcher.ToImage();

        int Step(int turned, ScrollAppendKind kind)
        {
            bool isFirst = first == 0;
            ScrollAppendResult result = stitcher.Append(Paint(first += turned, Height, window), notch * notches,
                movement => movement.IsPage || (isFirst && movement.Bottom - movement.Top >= Height * 0.6), default);
            Assert.Equal((kind, first), (result.Kind, first));
            Assert.InRange(result.AppendedRows, (turned * pitch) - 1.5, (turned * pitch) + 1.5);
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
