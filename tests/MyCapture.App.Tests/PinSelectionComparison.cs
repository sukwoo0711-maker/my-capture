using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Pinning;

namespace MyCapture.App.Tests;

/// <summary>Lays the selectable text of a pin (F2) over its picture.</summary>
internal static class PinSelectionComparison
{
    /// <summary>
    /// The part of the picture's ink that the selection draws in another place. A shift by one pixel moves about all of
    /// the ink, and a scroll bar covers some of it.
    /// </summary>
    internal static double MovedInk(PinContent content, double scale, double zoom, out PinTextSelectionView view)
    {
        // The first scale a process draws at becomes that of every element, which then hears of no change to it.
        VisualTreeHelper.SetRootDpi(new DrawingVisual(), new DpiScale(1, 1));
        BitmapSource picture = content.RenderedAt(scale * zoom).Image;
        view = new PinTextSelectionView(content) { UseLayoutRounding = true, SnapsToDevicePixels = true };
        view.SetZoom(zoom);
        var size = new Size(content.LayoutWidthDip * zoom, content.LayoutHeightDip * zoom);
        Layout(view, size);
        // A view outside a window hands its scale to the elements it has; the cells of a table are there by now.
        VisualTreeHelper.SetRootDpi(view, new DpiScale(scale, scale));
        Layout(view, size);
        var drawn = new RenderTargetBitmap(picture.PixelWidth, picture.PixelHeight, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        drawn.Render(view);
        byte[] expected = Gray(picture), actual = Gray(drawn);
        // The corner is the paper, light or dark; faint shades behind code and headings are not ink.
        int paper = expected[0];
        long ink = 0, moved = 0;
        // The picture's size is rounded up to whole pixels, so its last ones may be outside the view.
        int width = (int)Math.Floor(size.Width * scale), height = (int)Math.Floor(size.Height * scale);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int index = (y * picture.PixelWidth) + x, contrast = Math.Abs(expected[index] - paper);
            if (contrast > 48) ink += contrast;
            moved += Math.Abs(expected[index] - actual[index]);
        }
        return (double)moved / ink;
    }

    private static void Layout(UIElement view, Size size)
    {
        view.InvalidateMeasure();
        view.Measure(size);
        view.Arrange(new Rect(size));
        view.UpdateLayout();
    }

    private static byte[] Gray(BitmapSource image)
    {
        var gray = new FormatConvertedBitmap(image, PixelFormats.Gray8, null, 0);
        var pixels = new byte[gray.PixelWidth * gray.PixelHeight];
        gray.CopyPixels(pixels, gray.PixelWidth, 0);
        return pixels;
    }
}
