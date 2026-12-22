using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MyCapture.App.Gallery;

/// <summary>A shared, origin-aligned difference mask. Only the intersection needs pixel storage.</summary>
internal sealed record ImageDifference(BitmapSource Mask, long Count, Int32Rect Bounds, long Area)
{
    /// <summary>How much of everything the two pictures cover changed; a trace never reads as none, nor a rest as all.</summary>
    internal string Share
    {
        get
        {
            double percent = Count * 100.0 / Area;
            if (percent < 0.1) return UiText.Get("Gallery.Compare.ShareTrace");
            return UiText.Format("Gallery.Compare.Share", Count == Area ? 100 : Math.Min(percent, 99.9));
        }
    }

    internal static ImageDifference Compare(BitmapSource left, BitmapSource right, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!left.IsFrozen || !right.IsFrozen)
            throw new ArgumentException("Comparison requires detached images.");
        // Compare visible pixels, including opacity. Hidden RGB under zero alpha is irrelevant.
        static BitmapSource Normalize(BitmapSource source) => source.Format == PixelFormats.Pbgra32
            ? source : new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
        var a = Normalize(left);
        var b = Normalize(right);
        int width = Math.Min(a.PixelWidth, b.PixelWidth), height = Math.Min(a.PixelHeight, b.PixelHeight);
        int maskStride = checked((width + 7) / 8);
        var bits = new byte[checked(height * maskStride)];
        int rows = Math.Min(height, Math.Clamp(131072 / width, 1, 128));
        var first = new int[checked(width * rows)];
        var second = new int[first.Length];
        long count = (long)a.PixelWidth * a.PixelHeight + (long)b.PixelWidth * b.PixelHeight - 2L * width * height;
        long area = count + (long)width * height;
        int minX = width, minY = height, maxX = -1, maxY = -1;

        for (int y = 0; y < height; y += rows)
        {
            token.ThrowIfCancellationRequested();
            int length = Math.Min(rows, height - y);
            var strip = new Int32Rect(0, y, width, length);
            a.CopyPixels(strip, first, width * 4, 0);
            b.CopyPixels(strip, second, width * 4, 0);
            for (int row = 0; row < length; row++)
            {
                int start = row * width;
                if (first.AsSpan(start, width).SequenceEqual(second.AsSpan(start, width))) continue;
                int offset = (y + row) * maskStride;
                for (int x = 0; x < width; x++)
                {
                    if (first[start + x] == second[start + x]) continue;
                    count++;
                    bits[offset + (x >> 3)] |= (byte)(128 >> (x & 7));
                    minX = Math.Min(minX, x);
                    maxX = Math.Max(maxX, x);
                }
                minY = Math.Min(minY, y + row);
                maxY = y + row;
            }
        }

        // Keep the original text legible even when its counterpart moves into blank space.
        var palette = new BitmapPalette([Colors.Transparent, Highlight]);
        var mask = BitmapSource.Create(width, height, 96, 96, PixelFormats.Indexed1, palette, bits, maskStride);
        mask.Freeze();
        return new(mask, count, maxX < 0 ? Int32Rect.Empty : new Int32Rect(minX, minY, maxX - minX + 1, maxY - minY + 1), area);
    }

    private static readonly Color Highlight = Color.FromArgb(62, 236, 31, 98);
    private static readonly Brush Accent = FrozenAccent();
    private static Brush FrozenAccent()
    {
        var brush = new SolidColorBrush(Highlight);
        brush.Freeze();
        return brush;
    }

    internal void Draw(DrawingContext dc, Rect image, double scale)
    {
        if (Count == 0) return;
        double w = Mask.PixelWidth * scale, h = Mask.PixelHeight * scale;
        dc.DrawImage(Mask, new Rect(image.X, image.Y, w, h));
        if (image.Width > w)
            dc.DrawRectangle(Accent, null, new Rect(image.X + w, image.Y, image.Width - w, image.Height));
        if (image.Height > h)
            dc.DrawRectangle(Accent, null, new Rect(image.X, image.Y + h, w, image.Height - h));
        if (Bounds.IsEmpty) return;
        // Retain a visible locator even for a single pixel at fit zoom.
        var outline = new Rect(image.X + Bounds.X * scale, image.Y + Bounds.Y * scale,
            Bounds.Width * scale, Bounds.Height * scale);
        outline.Inflate(2, 2);
        dc.DrawRectangle(null, new Pen(Brushes.White, 3), outline);
        dc.DrawRectangle(null, new Pen(Brushes.Black, 1) { DashStyle = DashStyles.Dash }, outline);
    }
}
