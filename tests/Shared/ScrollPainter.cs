using MyCapture.Core.Capture;

namespace MyCapture.Tests;

/// <summary>Paints one layer of a window whose page is scrolled down by <paramref name="top"/> rows.</summary>
internal delegate void ScrollLayer(ScrollPainter window, int top);

/// <summary>
/// Paints windows with a page that is taller than they are. The same layers in a window that is tall
/// enough for all that has been scrolled through give the picture a scrolling capture has to make.
/// </summary>
internal sealed class ScrollPainter
{
    internal const int Width = 800;
    internal const int Height = 600;
    private const int Letter = 8;
    private const uint White = 0xFFFFFFFF;
    private const uint Ink = 0xFF202020;

    private readonly uint[] _pixels;

    private ScrollPainter(int height)
    {
        Rows = height;
        _pixels = new uint[Width * height];
        Array.Fill(_pixels, White);
    }

    internal int Rows { get; }

    internal static ScrollFrame Paint(int top, int height, params ScrollLayer[] layers)
    {
        var window = new ScrollPainter(height);
        foreach (ScrollLayer layer in layers) layer(window, top);
        byte[] bytes = new byte[window._pixels.Length * ScrollFrame.BytesPerPixel];
        Buffer.BlockCopy(window._pixels, 0, bytes, 0, bytes.Length);
        return new ScrollFrame(Width, height, bytes);
    }

    internal void Fill(int left, int top, int width, int height, uint color)
    {
        int first = Math.Max(0, left), end = Math.Min(Width, left + width);
        for (int row = Math.Max(0, top); row < Math.Min(Rows, top + height); row++)
            _pixels.AsSpan(row * Width + first, end - first).Fill(color);
    }

    /// <summary>One line of letters. The same number gives the same letters.</summary>
    internal void Text(int left, int top, int number, int letters, uint ink = Ink)
    {
        for (int letter = 0; letter < letters; letter++)
        {
            uint shape = Mix((uint)(number * 131 + letter));
            for (int row = 0; row < 10; row++)
            {
                uint bits = Mix(shape + (uint)row);
                for (int x = 0; x < Letter - 2; x++)
                    if ((bits >> x & 3) == 0) Fill(left + letter * Letter + x, top + row, 1, 1, ink);
            }
        }
    }

    /// <summary>A picture. The same number gives the same pixels.</summary>
    internal void Picture(int left, int top, int width, int height, int number)
    {
        for (int row = Math.Max(0, -top); row < Math.Min(height, Rows - top); row++)
            for (int x = 0; x < width; x++)
                _pixels[(top + row) * Width + left + x] = 0xFF000000 | Mix((uint)(number * 7919 + row * 811 + x / 3));
    }

    /// <summary>A soft shadow, through which the page shows.</summary>
    internal void Shade(int left, int top, int width, int height)
    {
        for (int row = Math.Max(0, top); row < Math.Min(Rows, top + height); row++)
        {
            int keep = 255 - 60 * (top + height - row) / height;
            foreach (ref uint pixel in _pixels.AsSpan(row * Width + left, width))
                pixel = 0xFF000000 | Darken(pixel >> 16, keep) << 16 | Darken(pixel >> 8, keep) << 8 | Darken(pixel, keep);
        }

        static uint Darken(uint channel, int keep) => (uint)((channel & 0xFF) * keep / 255);
    }

    // Layers of a page.

    /// <summary>Lines of text between two edges, some of them short or empty.</summary>
    internal static ScrollLayer Page(int left = 40, int right = Width - 60, int end = int.MaxValue) => (window, top) =>
    {
        for (int line = Math.Max(0, top / 24 - 1); line * 24 < Math.Min(end, top + window.Rows); line++)
        {
            uint length = Mix((uint)line) % 8;
            if (length > 0) window.Text(left, line * 24 + 8 - top, line + 1, (int)((right - left) / Letter * Math.Min(length, 5) / 5));
        }
    };

    /// <summary>Pictures at the left of the page. The place of one that has not loaded yet is empty.</summary>
    internal static ScrollLayer Pictures(Func<int, bool> isLoaded, int height = 220, uint place = 0xFFE9ECEF) => (window, top) =>
    {
        for (int row = 80; row < top + window.Rows; row += height + 24)
        {
            if (isLoaded(row)) window.Picture(40, row - top, 360, height, row);
            else window.Fill(40, row - top, 360, height, place);
        }
    };

    /// <summary>Something with its own place on the page.</summary>
    internal static ScrollLayer OnPage(int row, Action<ScrollPainter, int> paint) => (window, top) => paint(window, row - top);

    // Layers that do not move with the page.

    /// <summary>A bar across the top.</summary>
    internal static ScrollLayer Header(int rows, int shadow = 0) => (window, _) =>
    {
        if (shadow > 0) window.Shade(0, rows, Width, shadow);
        window.Fill(0, 0, Width, rows, 0xFF283048);
        window.Text(24, rows / 2 - 5, 90001, 30, White);
        window.Text(Width - 160, rows / 2 - 5, 90002, 12, White);
    };

    /// <summary>A bar across the bottom.</summary>
    internal static ScrollLayer StatusBar(int rows) => (window, _) =>
    {
        window.Fill(0, window.Rows - rows, Width, rows, 0xFFE4E8F0);
        window.Text(16, window.Rows - rows / 2 - 5, 90003, 40);
    };

    /// <summary>
    /// A menu beside the page. It starts at a row of the page, goes up with it, stays below the bars at
    /// the top, and is pushed out by the end of its place, such as a footer.
    /// </summary>
    internal static ScrollLayer Menu(int left, int width, int items, int row, int stick, int end = int.MaxValue, uint background = 0xFFF2F4F8) =>
        (window, top) =>
        {
            int height = items * 30 + 10, place = Math.Min(Math.Max(row - top, stick), end == int.MaxValue ? int.MaxValue : end - top - height);
            window.Fill(left, Math.Max(row - top, 0), width, (end == int.MaxValue ? window.Rows : end - top) - Math.Max(row - top, 0), background);
            for (int item = 0; item < items; item++)
            {
                if (item == 3) window.Fill(left + 4, place + item * 30 + 2, width - 8, 26, 0xFFCFE2FF);
                window.Text(left + 16, place + item * 30 + 10, 50000 + left + item, (width - 40) / Letter - item % 3);
            }
        };

    /// <summary>A round button that floats over the page, above the footer when there is one.</summary>
    internal static ScrollLayer Button(int fromRight = 90, int fromBottom = 90, int end = int.MaxValue) => (window, top) =>
    {
        int place = Math.Min(window.Rows - fromBottom, end - top - 60);
        for (int row = 0; row < 48; row++)
        {
            int half = (int)Math.Sqrt(24 * 24 - (row - 23.5) * (row - 23.5));
            window.Fill(Width - fromRight + 24 - half, place + row, half * 2, 1, 0xFF3264C8);
        }

        window.Text(Width - fromRight + 16, place + 19, 90004, 2, White);
    };

    /// <summary>A picture that keeps its place in the window.</summary>
    internal static ScrollLayer Banner(int left, int row, int width, int height, int shadow = 0) => (window, _) =>
    {
        if (shadow > 0) window.Shade(left, row + height, width, shadow);
        window.Picture(left, row, width, height, 60000);
    };

    /// <summary>The track and the thumb of a scroll bar at the right edge.</summary>
    internal static ScrollLayer ScrollBar(int pageRows, int above = 0, int below = 0, bool thumb = true) => (window, top) =>
    {
        int rows = window.Rows - above - below;
        window.Fill(Width - 17, above, 17, rows, 0xFFF0F0F0);
        if (thumb) window.Fill(Width - 15, above + (int)((long)top * rows / pageRows), 13, Math.Max(20, rows * rows / pageRows), 0xFFA0A0A0);
    };

    internal static uint Mix(uint value)
    {
        value = unchecked((value ^ (value >> 16)) * 0x45D9F3B);
        value = unchecked((value ^ (value >> 16)) * 0x45D9F3B);
        return value ^ (value >> 16);
    }
}
