using System.Windows;
using System.Windows.Media.Imaging;

namespace MyCapture.App.Capture;

/// <summary>
/// A thin closing triangle revisits hundreds of adjacent one- or two-pixel spans per move.
/// Read the immutable 32-bit frame a tile at a time instead of calling WIC for each span.
/// The cache belongs to the selector's UI thread and is bounded to just under 4 MiB,
/// independent of monitor count. A collision just reads the original tile again.
/// </summary>
internal sealed class FreeformPixelCache
{
    private const int Side = 32;
    private const int TilePixels = Side * Side;
    private const int MaxTiles = 1021; // Prime so typical monitor widths don't alias whole columns.
    private readonly BitmapSource _source;
    private readonly int _width, _height, _columns;
    private readonly int[] _tags;
    private readonly uint[] _pixels;

    internal FreeformPixelCache(BitmapSource source)
    {
        _source = source;
        _width = source.PixelWidth;
        _height = source.PixelHeight;
        _columns = (_width + Side - 1) / Side;
        _tags = new int[Math.Min(MaxTiles, checked(_columns * ((_height + Side - 1) / Side)))];
        Array.Fill(_tags, -1);
        _pixels = GC.AllocateUninitializedArray<uint>(_tags.Length * TilePixels);
    }

    internal void CopyRow(int x, int y, Span<uint> destination)
    {
        int tileY = y / Side;
        while (!destination.IsEmpty)
        {
            int tileX = x / Side;
            int tile = tileY * _columns + tileX;
            int slot = tile % _tags.Length;
            if (_tags[slot] != tile)
            {
                int left = tileX * Side, top = tileY * Side;
                var region = new Int32Rect(left, top, Math.Min(Side, _width - left), Math.Min(Side, _height - top));
                _source.CopyPixels(region, _pixels, Side * sizeof(uint), slot * TilePixels);
                _tags[slot] = tile;
            }
            int count = Math.Min(destination.Length, Side - x % Side);
            _pixels.AsSpan(slot * TilePixels + y % Side * Side + x % Side, count).CopyTo(destination);
            x += count;
            destination = destination[count..];
        }
    }
}
