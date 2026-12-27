using System.Buffers;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;

namespace MyCapture.App.Editing;

/// <summary>
/// A picture that strokes of the current look's highlighter colour, inked a block at a time as they
/// reach it (see <see cref="HighlighterInk"/>): the unannotated capture, or a picture inserted over it.
/// </summary>
/// <remarks>
/// A block belongs to the picture and the ink, not to a stroke. Strokes of one colour share it, a stroke
/// that grows needs only the blocks it newly enters, and one that moves back finds its blocks again.
/// Nothing is read or kept for the rest of a large capture.
/// </remarks>
internal sealed class HighlighterPage
{
    /// <summary>The size of a block in pixels: wide and low, like most strokes.</summary>
    internal const int BlockWidth = 256, BlockHeight = 128;

    /// <summary>
    /// How far a block's picture extends past the block, so that scaling it down on screen reads the
    /// same neighbours at its edges as scaling the capture itself.
    /// </summary>
    private const int Margin = 8;

    /// <summary>Blocks kept for strokes that may come to them; those in use stay with their strokes.</summary>
    private const int BlocksKept = 48;

    private readonly BitmapSource _pixels;
    private readonly bool _inkGaps;
    private readonly int _width;
    private readonly int _height;
    private readonly int _cellColumns;
    private readonly int _cellRows;
    private readonly (float R, float G, float B)?[] _cells;
    private readonly Dictionary<(int Column, int Row, ColorRgba Ink), Block> _blocks = [];
    // Strokes own their blocks while visible. After eviction, keep only a weak
    // lookup so another stroke on the same page can reuse a still-live brush.
    private readonly Dictionary<(int Column, int Row, ColorRgba Ink), WeakReference<Block>> _evicted = [];
    private int _pruneAt = BlocksKept;
    private int _uses;

    /// <param name="inkGaps">Whether ink also shows where <paramref name="source"/> is transparent.</param>
    internal HighlighterPage(BitmapSource source, bool inkGaps)
    {
        Source = source;
        _inkGaps = inkGaps;
        _pixels = source.Format == PixelFormats.Pbgra32 ? source : new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
        _width = source.PixelWidth;
        _height = source.PixelHeight;
        _cellColumns = Math.Max(1, _width / HighlighterInk.PageCell);
        _cellRows = Math.Max(1, _height / HighlighterInk.PageCell);
        _cells = new (float, float, float)?[_cellColumns * _cellRows];
    }

    internal BitmapSource Source { get; }

    internal int Columns => (_width + BlockWidth - 1) / BlockWidth;
    internal int Rows => (_height + BlockHeight - 1) / BlockHeight;

    /// <summary>One block of the picture under one ink.</summary>
    internal sealed class Block(Rect bounds, Size picture, ImageBrush pixels)
    {
        private Pen? _pen;
        private RectangleGeometry? _area;
        private (double Scale, Point Origin) _areaOn;

        /// <summary>
        /// The part of the picture that only this block shows. The sides it shares with other blocks lie on
        /// whole pixels of the target: one that two blocks each covered in part would let the picture
        /// through between them.
        /// </summary>
        /// <param name="scale">How many pixels of the target one pixel of the picture takes.</param>
        /// <param name="origin">Where the picture's corner lies on the target, in its pixels.</param>
        internal RectangleGeometry Area(double scale, Point origin)
        {
            if (_area is null || _areaOn != (scale, origin))
            {
                _areaOn = (scale, origin);
                _area = Frozen(new RectangleGeometry(new Rect(
                    new Point(Shared(bounds.Left, origin.X, picture.Width), Shared(bounds.Top, origin.Y, picture.Height)),
                    new Point(Shared(bounds.Right, origin.X, picture.Width), Shared(bounds.Bottom, origin.Y, picture.Height)))));
            }

            return _area;

            double Shared(double side, double from, double end) =>
                side <= 0 || side >= end ? side : (Math.Round(from + (side * scale)) - from) / scale;
        }

        /// <summary>The inked picture, in place.</summary>
        internal ImageBrush Pixels { get; } = pixels;

        internal int Used;

        /// <summary>A pen that uncovers the inked picture along a stroke.</summary>
        internal Pen Pen(double thickness)
        {
            if (_pen is null || !_pen.Thickness.Equals(thickness))
            {
                _pen = Frozen(new Pen(Pixels, thickness)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                    LineJoin = PenLineJoin.Round,
                });
            }

            return _pen;
        }
    }

    /// <summary>Forgets the blocks, which no stroke uses any more.</summary>
    internal void Clear()
    {
        _blocks.Clear();
        _evicted.Clear();
        _pruneAt = BlocksKept;
    }

    internal Block BlockAt(int column, int row, ColorRgba ink)
    {
        if (_blocks.TryGetValue((column, row, ink), out Block? block))
        {
            block.Used = ++_uses;
            return block;
        }

        var address = (column, row, ink);
        if (_evicted.Remove(address, out WeakReference<Block>? known)) known.TryGetTarget(out block);
        if (_blocks.Count >= BlocksKept)
        {
            int half = _uses - (BlocksKept / 2);
            foreach (((int, int, ColorRgba) key, Block old) in _blocks)
            {
                if (old.Used > half) continue;
                _blocks.Remove(key);
                _evicted[key] = new WeakReference<Block>(old);
            }

            if (_evicted.Count >= _pruneAt)
            {
                foreach (var pair in _evicted)
                    if (!pair.Value.TryGetTarget(out _)) _evicted.Remove(pair.Key);
                _pruneAt = Math.Max(BlocksKept, _evicted.Count * 2);
            }
        }

        block ??= Build(column, row, ink);
        block.Used = ++_uses;
        _blocks.Add(address, block);
        return block;
    }

    private Block Build(int column, int row, ColorRgba ink)
    {
        int left = column * BlockWidth, top = row * BlockHeight;
        int right = Math.Min(_width, left + BlockWidth), bottom = Math.Min(_height, top + BlockHeight);
        var area = new Rect(left, top, right - left, bottom - top);
        left = Math.Max(0, left - Margin);
        top = Math.Max(0, top - Margin);
        right = Math.Min(_width, right + Margin);
        bottom = Math.Min(_height, bottom + Margin);
        int width = right - left, height = bottom - top, stride = width * 4;

        // The averages around the block, whose centres its brightness is interpolated between.
        const int cell = HighlighterInk.PageCell;
        int firstColumn = Math.Clamp((left - (cell / 2)) / cell, 0, _cellColumns - 1), lastColumn = Math.Clamp((right + (cell / 2)) / cell, 0, _cellColumns - 1);
        int firstRow = Math.Clamp((top - (cell / 2)) / cell, 0, _cellRows - 1), lastRow = Math.Clamp((bottom + (cell / 2)) / cell, 0, _cellRows - 1);
        int columns = lastColumn - firstColumn + 1, rows = lastRow - firstRow + 1;
        Span<float> light = stackalloc float[columns * rows];
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < columns; c++) light[(r * columns) + c] = Luma(Cell(firstColumn + c, firstRow + r));
        }

        byte[] pixels = ArrayPool<byte>.Shared.Rent(stride * height);
        try
        {
            _pixels.CopyPixels(new Int32Rect(left, top, width, height), pixels, stride, 0);
            HighlighterInk.Fill(pixels.AsSpan(0, stride * height), width, height, ink, _inkGaps,
                light, columns, (firstColumn * cell) + (cell / 2) - left, (firstRow * cell) + (cell / 2) - top);
            BitmapSource picture = Frozen(BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, pixels, stride));
            return new Block(area, new Size(_width, _height), Frozen(new ImageBrush(picture)
            {
                ViewportUnits = BrushMappingMode.Absolute,
                Viewport = new Rect(left, top, width, height),
            }));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pixels, clearArray: true);
        }
    }

    /// <summary>The average colour around <paramref name="point"/>.</summary>
    internal ColorRgba ColourAt(PointD point)
    {
        (float r, float g, float b) = Cell(
            (int)Math.Clamp(point.X / HighlighterInk.PageCell, 0, _cellColumns - 1), (int)Math.Clamp(point.Y / HighlighterInk.PageCell, 0, _cellRows - 1));
        return ColorRgba.FromRgb((byte)MathF.Round(r * 255), (byte)MathF.Round(g * 255), (byte)MathF.Round(b * 255));
    }

    private static float Luma((float R, float G, float B) colour) => (0.299f * colour.R) + (0.587f * colour.G) + (0.114f * colour.B);

    /// <summary>
    /// The average colour of one cell, 0 to 1, measured when it is first asked for. The last ones reach to
    /// the picture's edge.
    /// </summary>
    private (float R, float G, float B) Cell(int column, int row)
    {
        ref (float, float, float)? known = ref _cells[(row * _cellColumns) + column];
        if (known is { } colour) return colour;
        const int cell = HighlighterInk.PageCell;
        int left = column * cell, top = row * cell;
        int width = (column == _cellColumns - 1 ? _width : left + cell) - left;
        int height = (row == _cellRows - 1 ? _height : top + cell) - top;
        int size = width * height * 4;
        byte[] pixels = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            _pixels.CopyPixels(new Int32Rect(left, top, width, height), pixels, width * 4, 0);
            long blue = 0, green = 0, red = 0, gaps = 0;
            for (int at = 0; at < size; at += 4)
            {
                blue += pixels[at];
                green += pixels[at + 1];
                red += pixels[at + 2];
                gaps += 255 - pixels[at + 3];
            }

            // Where the picture is transparent it will lie on a page, most often a white one.
            float full = 255f * width * height;
            (float, float, float) average = ((red + gaps) / full, (green + gaps) / full, (blue + gaps) / full);
            known = average;
            return average;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pixels, clearArray: true);
        }
    }

    private static T Frozen<T>(T freezable)
        where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
