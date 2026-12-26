using System.Runtime.InteropServices;
using MyCapture.Core.Capture;
using Xunit;
using static MyCapture.Tests.ScrollPainter;

namespace MyCapture.Core.Tests;

/// <summary>Compares the picture of a scrolling capture with the one a tall window shows.</summary>
internal static class ScrollPictureAssert
{
    internal static ReadOnlySpan<uint> RowOf(ScrollFrame frame, int row) =>
        MemoryMarshal.Cast<byte, uint>(frame.Pixels.AsSpan(row * frame.Stride, frame.Stride));

    /// <summary>A part of the window over its whole height, such as one that a person has selected.</summary>
    internal static ScrollFrame Cut(ScrollFrame window, int left, int width)
    {
        if (width == window.Width) return window;
        byte[] pixels = new byte[width * window.Height * ScrollFrame.BytesPerPixel];
        for (int row = 0; row < window.Height; row++)
            RowOf(window, row).Slice(left, width).CopyTo(MemoryMarshal.Cast<byte, uint>(pixels.AsSpan())[(row * width)..]);
        return new ScrollFrame(width, window.Height, pixels);
    }

    /// <summary>Tells where the pictures differ, which is what a person would look at first.</summary>
    /// <param name="expected">The picture that a tall window shows.</param>
    /// <param name="stitcher">What the capture has made.</param>
    /// <param name="allowed">How many pixels may differ.</param>
    /// <param name="right">The first column that does not matter.</param>
    /// <param name="reason">What is being captured.</param>
    internal static void AssertSame(ScrollFrame expected, ScrollStitcher stitcher, int allowed = 0, int right = int.MaxValue, string reason = "")
    {
        ScrollFrame actual = stitcher.ToImage();
        Assert.Equal((expected.Width, expected.Height, reason), (actual.Width, actual.Height, reason));
        if (expected.Pixels.AsSpan().SequenceEqual(actual.Pixels)) return;
        (int left, int top, int last, int bottom, int count) = (expected.Width, expected.Height, 0, 0, 0);
        for (int row = 0; row < expected.Height; row++)
        {
            ReadOnlySpan<uint> a = RowOf(expected, row), b = RowOf(actual, row);
            for (int x = 0; x < Math.Min(right, a.Length); x++)
            {
                if (a[x] == b[x]) continue;
                (left, top, last, bottom, count) = (Math.Min(left, x), Math.Min(top, row), Math.Max(last, x), Math.Max(bottom, row), count + 1);
            }
        }

        Assert.True(count <= allowed, $"{count} pixels differ in x {left}-{last}, y {top}-{bottom} {reason}");
    }

    /// <summary>
    /// Scrolls a window in steps as long as the app makes them, one that is shorter, and one that no longer
    /// moves it, and compares the picture.
    /// </summary>
    /// <param name="shown">What the window shows.</param>
    /// <param name="picture">What the picture has to show.</param>
    /// <param name="notch">The rows that a notch of the wheel moves the page by.</param>
    /// <param name="last">The rows that are left for the last step.</param>
    /// <param name="allowed">How many pixels may differ.</param>
    /// <param name="right">The first column that does not matter.</param>
    /// <param name="reason">What is being captured.</param>
    /// <param name="left">The first column of the window that is captured.</param>
    /// <param name="scale">The scale of the display.</param>
    /// <param name="empty">In how many columns an empty box looks as if its image had not loaded yet.</param>
    internal static void AssertCaptured(ScrollLayer[] shown, ScrollLayer[] picture, int notch, int last, int allowed = 0,
        int right = int.MaxValue, string reason = "", int left = 0, double scale = 1, int empty = 0)
    {
        var stitcher = new ScrollStitcher(Width - left, ScrollStitchOptions.Default with { Scale = scale });
        stitcher.Append(Show(0));
        int top = 0, notches = Math.Clamp(Height / 4 / notch, 1, 3);
        while (top < 900)
        {
            Step(notches * notch, notches * notch);
            notches = Math.Clamp(Math.Min(stitcher.PageRows / 2, stitcher.OpenRows) / notch, 1, notches * 2);
        }

        Step(last, notches * notch);
        Assert.Equal((ScrollAppendKind.NoNewContent, reason), (stitcher.Append(Show(top), notch, null, default).Kind, reason));
        AssertSame(Cut(Paint(0, Height + top, picture), left, Width - left), stitcher, allowed, right, reason);

        ScrollFrame Show(int row) => Cut(Paint(row, Height, shown), left, Width - left);

        void Step(int rows, int expected)
        {
            bool isFirst = top == 0;
            ScrollAppendResult result = stitcher.Append(Show(top += rows), isFirst ? 0 : expected,
                movement => movement.IsPage || (isFirst && movement.Bottom - movement.Top >= Height * 0.6), default);
            Assert.Equal((ScrollAppendKind.Appended, rows, reason), (result.Kind, result.AppendedRows, reason));
            // Nothing here loads late.
            Assert.True(stitcher.CountMissing(Height) <= empty, reason);
        }
    }
}
