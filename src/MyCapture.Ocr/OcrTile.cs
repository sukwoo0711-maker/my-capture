using System.Windows;
using System.Windows.Media.Imaging;

namespace MyCapture.Ocr;

/// <summary>Read overlapping margins, but give each source pixel just one owner.</summary>
internal readonly record struct OcrTile(Int32Rect Crop, Int32Rect Core)
{
    internal static IEnumerable<OcrTile> Split(int width, int height, int limit)
    {
        int margin = Math.Min(64, limit / 8);
        int step = limit - 2 * margin;
        int Count(int size) => size <= limit ? 1 : (size + step - 1) / step;
        int columns = Count(width), rows = Count(height);
        // Equal cores avoid a very narrow final strip. Crops stay within the engine limit.
        for (int row = 0; row < rows; row++)
        for (int column = 0; column < columns; column++)
        {
            int x = width * column / columns, y = height * row / rows;
            int right = width * (column + 1) / columns, bottom = height * (row + 1) / rows;
            int left = Math.Max(0, x - margin), top = Math.Max(0, y - margin);
            yield return new OcrTile(new Int32Rect(left, top, Math.Min(width, right + margin) - left,
                Math.Min(height, bottom + margin) - top), new Int32Rect(x, y, right - x, bottom - y));
        }
    }

    internal BitmapSource Read(BitmapSource source, int rotation = 0)
    {
        OcrRect area = new OcrRect(Crop.X, Crop.Y, Crop.Width, Crop.Height)
            .MapFromClockwiseRotation(rotation, source.PixelWidth, source.PixelHeight);
        var image = new CroppedBitmap(source, new Int32Rect((int)area.X, (int)area.Y, (int)area.Width, (int)area.Height));
        image.Freeze();
        return image;
    }
}

/// <summary>Only reconcile rows along seams. Interior neural blocks can be separate table cells.</summary>
internal sealed class OcrTileResults
{
    private readonly List<OcrLine> _interior = [];
    private readonly List<OcrLine> _joined = [];
    private readonly List<OcrLine> _seams = [];
    private readonly List<OcrLine> _margins = [];
    private readonly List<OcrWord> _rightEdges = [];

    internal void Add(OcrTile tile, IReadOnlyList<OcrLine> lines, int insetX = 0, int insetY = 0)
    {
        Int32Rect crop = tile.Crop, core = tile.Core;
        int dx = crop.X + insetX, dy = crop.Y + insetY;
        int right = core.X + core.Width, bottom = core.Y + core.Height;
        int cropRight = crop.X + crop.Width, cropBottom = crop.Y + crop.Height;
        OcrRect Offset(OcrRect box) => box with { X = box.X + dx, Y = box.Y + dy };
        foreach (OcrLine line in lines)
        {
            OcrRect box = Offset(line.Bounds);
            // Discard a clipped margin, but keep complete readings there as a fallback:
            // the neighboring tile may miss a glyph or place its center just over the seam.
            bool margin = box.Y + box.Height / 2 < core.Y || box.Y + box.Height / 2 >= bottom;
            if (margin && ((core.Y > crop.Y && box.Y <= crop.Y)
                || (bottom < cropBottom && box.Bottom >= cropBottom))) continue;

            // A horizontal seam can split a long row. Remove only the clipped word.
            var words = new List<OcrWord>(line.Words.Count);
            bool joined = false;
            foreach (OcrWord word in line.Words)
            {
                OcrRect bounds = Offset(word.Bounds);
                double x = bounds.X + bounds.Width / 2;
                if (x < core.X && bounds.X <= crop.X || x >= right && bounds.Right >= cropRight) continue;
                OcrWord mapped = word with { Bounds = bounds };
                if (core.X > crop.X && bounds.X <= crop.X + 2 && JoinAtEdge(mapped) is { } whole)
                {
                    mapped = whole;
                    joined = true;
                }
                if (right < cropRight && bounds.Right >= cropRight - 2) _rightEdges.Add(mapped);
                words.Add(mapped);
            }
            if (words.Count == 0) continue;
            string text = line.Text;
            if (joined || words.Count < line.Words.Count)
            {
                box = words.Select(word => word.Bounds).Aggregate(OcrRect.Union);
                text = OcrPlanner.BuildLineText(words.Select(word => word.Text));
            }

            margin |= box.X + box.Width / 2 < core.X || box.X + box.Width / 2 >= right;
            bool alongSeam = (core.X > crop.X && box.X <= 2 * core.X - crop.X)
                || (right < cropRight && box.Right >= 2 * right - cropRight)
                || (core.Y > crop.Y && box.Y <= 2 * core.Y - crop.Y)
                || (bottom < cropBottom && box.Bottom >= 2 * bottom - cropBottom);
            var mappedLine = new OcrLine(text, box, words);
            // A punctuation-only suffix ties a clipped prefix on alphanumeric quality.
            // Give the verified join precedence when MergeLines breaks that tie.
            if (joined) _joined.Add(mappedLine);
            else (margin ? _margins : alongSeam ? _seams : _interior).Add(mappedLine);
        }
    }

    // A token wider than both margins can be truncated in both readings. A normal
    // collision would pick one half. Require the same row and matching overlapping text.
    private OcrWord? JoinAtEdge(OcrWord right)
    {
        OcrRect b = right.Bounds;
        foreach (OcrWord left in _rightEdges)
        {
            OcrRect a = left.Bounds;
            if (a.X >= b.X || a.Right <= b.X || a.Right >= b.Right
                || Math.Abs((a.Y + a.Height / 2) - (b.Y + b.Height / 2)) > Math.Min(a.Height, b.Height) / 2)
                continue;

            // Repeated characters can have many matching suffixes. Prefer the length
            // predicted by the two measured character densities.
            double expected = (a.Right - b.X) * (left.Text.Length / a.Width + right.Text.Length / b.Width) / 2;
            int match = 0;
            for (int length = 2; length < Math.Min(left.Text.Length, right.Text.Length); length++)
            {
                if (Math.Abs(length - expected) <= Math.Max(2, expected / 2)
                    && (match == 0 || Math.Abs(length - expected) < Math.Abs(match - expected))
                    && left.Text.AsSpan(^length..).SequenceEqual(right.Text.AsSpan(..length)))
                    match = length;
            }
            if (match > 0)
                return new OcrWord(left.Text + right.Text[match..], OcrRect.Union(a, b));
        }
        return null;
    }

    internal IReadOnlyList<OcrLine> Finish() => _interior.Concat(OcrPlanner.MergeLines(_joined.Concat(_seams), _margins))
        .OrderBy(line => line.Bounds.Y).ThenBy(line => line.Bounds.X).ToArray();
}
