using System.Windows;

namespace MyCapture.App.Capture;

/// <summary>Physical-pixel damage: the reveal's symmetric difference and its old and new frame.</summary>
internal static class NativeSelectorDirtyRegions
{
    internal static IReadOnlyList<Int32Rect> Changed(Int32Rect previous, Int32Rect current,
        int width, int height)
    {
        var result = new List<Int32Rect>(16);
        Changed(previous, current, width, height, result);
        return result.ToArray();
    }

    /// <summary>
    /// Fills <paramref name="result"/> (cleared first) with the clipped, distinct damage. Called for every
    /// pointer sample of a drag, so it reuses the caller's list and allocates nothing.
    /// </summary>
    /// <returns>The number of leading, disjoint rectangles whose underlying pixels changed.
    /// The remaining rectangles invalidate the frame painted on the window DC.</returns>
    internal static int Changed(Int32Rect previous, Int32Rect current, int width, int height, List<Int32Rect> result)
    {
        result.Clear();
        if (previous == current) return 0;
        Difference(previous, current, result);
        Difference(current, previous, result);
        int firstBorder = result.Count;
        Border(previous, width, height, result);
        Border(current, width, height, result);
        int kept = 0, pixelRegions = 0;
        for (int index = 0; index < result.Count; index++)
        {
            Int32Rect clipped = Clip(result[index], width, height);
            if (clipped.Width == 0 || clipped.Height == 0 || Contains(result, kept, clipped)) continue;
            result[kept++] = clipped;
            if (index < firstBorder) pixelRegions++;
        }
        result.RemoveRange(kept, result.Count - kept);
        return pixelRegions;
    }

    private static bool Contains(List<Int32Rect> list, int count, Int32Rect rectangle)
    {
        for (int index = 0; index < count; index++) if (list[index] == rectangle) return true;
        return false;
    }

    internal static Int32Rect Clip(Int32Rect rectangle, int width, int height)
    {
        int left = Math.Clamp(rectangle.X, 0, width), top = Math.Clamp(rectangle.Y, 0, height);
        int right = (int)Math.Clamp((long)rectangle.X + rectangle.Width, 0, width);
        int bottom = (int)Math.Clamp((long)rectangle.Y + rectangle.Height, 0, height);
        return new Int32Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    private static void Difference(Int32Rect a, Int32Rect b, List<Int32Rect> result)
    {
        if (a.Width == 0 || a.Height == 0) return;
        int left = Math.Max(a.X, b.X), top = Math.Max(a.Y, b.Y);
        int right = Math.Min(a.X + a.Width, b.X + b.Width), bottom = Math.Min(a.Y + a.Height, b.Y + b.Height);
        if (b.Width == 0 || b.Height == 0 || right <= left || bottom <= top) { result.Add(a); return; }
        Add(result, a.X, a.Y, a.Width, top - a.Y);
        Add(result, a.X, bottom, a.Width, a.Y + a.Height - bottom);
        Add(result, a.X, top, left - a.X, bottom - top);
        Add(result, right, top, a.X + a.Width - right, bottom - top);
    }

    private static void Add(List<Int32Rect> result, int x, int y, int w, int h)
    {
        if (w > 0 && h > 0) result.Add(new Int32Rect(x, y, w, h));
    }

    // Exactly the frame's stroke and keyline: outside the target, or inside on a surface edge.
    private static void Border(Int32Rect r, int width, int height, List<Int32Rect> result)
    {
        if (!NativeSelectorFrame.TryLayout(r, width, height, out NativeSelectorFrame.Rings rings)) return;
        Span<Int32Rect> strips = stackalloc Int32Rect[4];
        int count = NativeSelectorFrame.Ring(rings.Outer, rings.Inner, strips);
        for (int index = 0; index < count; index++) result.Add(strips[index]);
    }
}
