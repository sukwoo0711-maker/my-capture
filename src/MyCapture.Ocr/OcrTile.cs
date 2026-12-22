using System.Windows;
using System.Windows.Media.Imaging;

namespace MyCapture.Ocr;

/// <summary>Read overlapping margins, but give each source pixel just one owner.</summary>
internal readonly record struct OcrTile(Int32Rect Crop, Int32Rect Core)
{
    /// <summary>
    /// Equal tiles within the given size. Readers ask for their full width: a cut between rows leaves every row
    /// whole in one of the two readings, while a cut through the rows can fall inside a word longer than the margins.
    /// A row too tall for the margins moves the cut to its nearer edge.
    /// </summary>
    internal static IEnumerable<OcrTile> Split(int width, int height, int maxWidth, int maxHeight,
        IReadOnlyList<(int Top, int Bottom)>? tallRows = null)
    {
        // Words are far longer than rows are tall.
        int marginX = Math.Min(400, maxWidth / 8), marginY = Math.Min(64, maxHeight / 8);
        static int Count(int size, int limit, int margin) =>
            size <= limit ? 1 : (size + limit - 2 * margin - 1) / (limit - 2 * margin);
        int columns = Count(width, maxWidth, marginX), rows = Count(height, maxHeight, marginY);
        // Equal cores avoid a very narrow final strip. Crops stay within the engine limit.
        var cuts = new List<int> { 0 };
        for (int row = 1; row < rows; row++)
        {
            // Two cuts that moved to one gap between rows are one.
            int cut = Clear(height * row / rows);
            if (cut - cuts[^1] > marginY && height - cut > marginY) cuts.Add(cut);
        }
        cuts.Add(height);
        for (int row = 0; row < cuts.Count - 1; row++)
        for (int column = 0; column < columns; column++)
        {
            int x = width * column / columns, y = cuts[row];
            int right = width * (column + 1) / columns, bottom = cuts[row + 1];
            int left = Math.Max(0, x - marginX), top = Math.Max(0, y - marginY);
            yield return new OcrTile(new Int32Rect(left, top, Math.Min(width, right + marginX) - left,
                Math.Min(height, bottom + marginY) - top), new Int32Rect(x, y, right - x, bottom - y));
        }

        int Clear(int cut)
        {
            if (tallRows is null) return cut;
            return tallRows.SelectMany(row => new[] { row.Top, row.Bottom })
                .Where(edge => Math.Abs(edge - cut) <= maxHeight / 2)
                .Prepend(cut).OrderBy(edge => Math.Abs(edge - cut))
                .Where(edge => tallRows.All(row => row.Top >= edge - marginY || row.Bottom <= edge + marginY))
                .FirstOrDefault(cut);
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

/// <summary>
/// Puts the readings of overlapping tiles together. Away from the cuts a line stays as its tile read it: the
/// separate blocks of one row can be the cells of a table.
/// </summary>
internal sealed class OcrTileResults
{
    /// <summary>In rows from this height on, the detector takes the space between two words for the gap between two columns.</summary>
    private const double TallRow = 64;

    private readonly List<OcrLine> _interior = [];
    // Tiles above each other read the same rows at their cut, tiles beside each other parts of the same rows.
    private readonly List<(OcrLine Line, OcrTile Tile, bool Margin)> _rows = [];
    private readonly List<OcrLine> _sides = [];
    private readonly List<OcrLine> _sideMargins = [];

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

            // A cut through a long row clips its last word here, and the neighboring tile has that word whole.
            // The cut can fall between two letters, so the rest of the word starts a little inside.
            var words = new List<OcrWord>(line.Words.Count);
            foreach (OcrWord word in line.Words)
            {
                OcrRect bounds = Offset(word.Bounds);
                double x = bounds.X + bounds.Width / 2, letter = bounds.Height / 2;
                if (x < core.X && bounds.X <= crop.X + letter || x >= right && bounds.Right >= cropRight - letter) continue;
                words.Add(word with { Bounds = bounds });
            }
            if (words.Count == 0) continue;
            OcrLine found = words.Count < line.Words.Count ? Line(words) : new OcrLine(line.Text, box, words);
            box = found.Bounds;

            margin |= box.X + box.Width / 2 < core.X || box.X + box.Width / 2 >= right;
            if ((core.X > crop.X && box.X <= 2 * core.X - crop.X) || (right < cropRight && box.Right >= 2 * right - cropRight))
                (margin ? _sideMargins : _sides).Add(found);
            else if ((core.Y > crop.Y && box.Y <= 2 * core.Y - crop.Y) || (bottom < cropBottom && box.Bottom >= 2 * bottom - cropBottom))
                _rows.Add((found, tile, margin));
            else
                _interior.Add(found);
        }
    }

    internal IReadOnlyList<OcrLine> Finish()
    {
        // The tile that holds the center of a row comes first. Another tile only adds the words that one missed.
        var rows = new List<(OcrLine Line, OcrTile Tile)>();
        foreach ((OcrLine line, OcrTile tile, _) in _rows.OrderBy(row => row.Margin))
        {
            OcrWord[] missed = [.. line.Words.Where(word => !rows.Any(row => row.Tile != tile && Holds(row.Line.Bounds, word.Bounds)))];
            if (missed.Length == line.Words.Count) rows.Add((line, tile));
            else if (missed.Any(word => word.Text.Any(char.IsLetterOrDigit))) rows.Add((Line(missed), tile));
        }

        var lines = new List<OcrLine>();
        foreach (OcrLine line in OcrResultMerger.OrderLines(
            [.. _interior, .. rows.Select(row => row.Line), .. OcrPlanner.MergeLines(_sides, _sideMargins)], default))
        {
            if (lines.Count > 0 && Continue(lines[^1], line) is { } whole) lines[^1] = whole;
            else lines.Add(line);
        }
        return lines;
    }

    /// <summary>The next words of a tall row, or null if this line stands for itself.</summary>
    private static OcrLine? Continue(OcrLine line, OcrLine next)
    {
        double height = Math.Min(line.Bounds.Height, next.Bounds.Height), gap = next.Bounds.X - line.Bounds.Right;
        if (height < TallRow || gap > height / 2 || !OcrResultMerger.SameRow(line.Bounds, next.Bounds)) return null;
        OcrRect bounds = OcrRect.Union(line.Bounds, next.Bounds);
        // The boxes are wider than their text, so those of two words can touch. Within a word they overlap clearly.
        if (gap > -height / 5) return new OcrLine($"{line.Text} {next.Text}", bounds, [.. line.Words, .. next.Words]);
        OcrWord last = line.Words[^1], first = next.Words[0];
        return new OcrLine(line.Text + next.Text, bounds,
            [.. line.Words.SkipLast(1), new OcrWord(last.Text + first.Text, OcrRect.Union(last.Bounds, first.Bounds)), .. next.Words.Skip(1)]);
    }

    private static OcrLine Line(IReadOnlyList<OcrWord> words) => new(OcrPlanner.BuildLineText(words.Select(word => word.Text)),
        words.Select(word => word.Bounds).Aggregate(OcrRect.Union), words);

    private static bool Holds(OcrRect line, OcrRect word)
    {
        double x = word.X + word.Width / 2, y = word.Y + word.Height / 2;
        return x >= line.X && x < line.Right && y >= line.Y && y < line.Bottom;
    }
}
