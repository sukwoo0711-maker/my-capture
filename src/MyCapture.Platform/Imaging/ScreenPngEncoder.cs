using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Runtime.Intrinsics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MyCapture.Platform.Imaging;

/// <summary>Encodes opaque BGRX screen captures as non-interlaced, 8-bit RGB PNGs.</summary>
internal static class ScreenPngEncoder
{
    internal static bool Supports(BitmapSource bitmap)
    {
        // Restrict this path to the concrete local pixel store created by BitmapSource.Create.
        // Frames, lazy decoders, conversions, custom sources and profiles stay with WIC.
        if (!bitmap.IsFrozen || bitmap.Format != PixelFormats.Bgr32
            || bitmap.GetType().Assembly != typeof(BitmapSource).Assembly
            || bitmap.GetType().Name != "CachedBitmap")
            return false;

        long pixels = (long)bitmap.PixelWidth * bitmap.PixelHeight;
        return pixels >= 1024 * 1024 && pixels <= (Environment.Is64BitProcess ? 4096 * 2160 : 1920 * 1200)
            && bitmap.PixelWidth <= 8192 && bitmap.PixelHeight <= 8192
            && bitmap.DpiX is >= 1 and <= 9600 && bitmap.DpiY is >= 1 and <= 9600;
    }

    internal static byte[] Encode(BitmapSource bitmap, string? sourceUrl)
    {
        using var png = new MemoryStream(64 * 1024);
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, bitmap.PixelWidth);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], bitmap.PixelHeight);
        header[8] = 8;
        header[9] = 2; // RGB
        header[10..].Clear();
        WriteChunk(png, "IHDR"u8, header);
        if (PngSourceUrlMetadata.BuildTextChunk(sourceUrl) is { } text) png.Write(text);

        Span<byte> resolution = stackalloc byte[9];
        BinaryPrimitives.WriteInt32BigEndian(resolution, (int)Math.Round(bitmap.DpiX / 0.0254));
        BinaryPrimitives.WriteInt32BigEndian(resolution[4..], (int)Math.Round(bitmap.DpiY / 0.0254));
        resolution[8] = 1; // pixels per metre
        WriteChunk(png, "pHYs"u8, resolution);

        // Compress directly into the output. Backfill the IDAT length once zlib finishes.
        int start = StartChunk(png, "IDAT"u8);
        // Level 1 expands repeated runs in filtered desktop rows. Level 4 keeps
        // the repeated rows compact without the slower search on noisy pixels.
        using (var zlib = new ZLibStream(png, new ZLibCompressionOptions { CompressionLevel = 4 }, leaveOpen: true))
            WriteRows(bitmap, zlib);
        FinishChunk(png, start);
        WriteChunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static void WriteRows(BitmapSource bitmap, Stream output)
    {
        int width = bitmap.PixelWidth, height = bitmap.PixelHeight;
        int stride = width * 4, line = width * 3 + 1;
        int rows = Math.Min(64, 256 * 1024 / stride);
        byte[] block = ArrayPool<byte>.Shared.Rent((rows + 1) * stride + rows * line);
        try
        {
            Span<byte> previous = block.AsSpan(0, stride);
            previous.Clear();
            Span<byte> filtered = block.AsSpan((rows + 1) * stride, rows * line);
            for (int y = 0; y < height; y += rows)
            {
                int count = Math.Min(rows, height - y);
                bitmap.CopyPixels(new Int32Rect(0, y, width, count), block, stride, stride);
                for (int i = 0; i < count; i++)
                {
                    Span<byte> row = filtered.Slice(i * line, line);
                    row[0] = 2; // PNG Up filter. Repeated screen rows become runs of zeros.
                    Filter(block.AsSpan((i + 1) * stride, stride), block.AsSpan(i * stride, stride), row[1..]);
                }
                output.Write(filtered[..(count * line)]);
                block.AsSpan(count * stride, stride).CopyTo(previous);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(block, clearArray: true);
        }
    }

    private static void Filter(ReadOnlySpan<byte> current, ReadOnlySpan<byte> above, Span<byte> rgb)
    {
        int src = 0, dst = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            var order = Vector128.Create((byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0, 0, 0, 0);
            // Each store packs four pixels. The next store overwrites its four spare bytes.
            for (; dst <= rgb.Length - 16; src += 16, dst += 12)
            {
                var delta = Vector128.Create<byte>(current.Slice(src, 16)) - Vector128.Create<byte>(above.Slice(src, 16));
                Vector128.Shuffle(delta, order).CopyTo(rgb.Slice(dst, 16));
            }
        }
        for (; src < current.Length; src += 4)
        {
            rgb[dst++] = (byte)(current[src + 2] - above[src + 2]);
            rgb[dst++] = (byte)(current[src + 1] - above[src + 1]);
            rgb[dst++] = (byte)(current[src] - above[src]);
        }
    }

    private static void WriteChunk(MemoryStream png, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        int start = StartChunk(png, type);
        png.Write(data);
        FinishChunk(png, start);
    }

    private static int StartChunk(MemoryStream png, ReadOnlySpan<byte> type)
    {
        int start = checked((int)png.Position);
        png.Position += 4;
        png.Write(type);
        return start;
    }

    private static void FinishChunk(MemoryStream png, int start)
    {
        Span<byte> chunk = png.GetBuffer().AsSpan(start, checked((int)png.Position) - start);
        BinaryPrimitives.WriteInt32BigEndian(chunk, chunk.Length - 8);
        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, PngSourceUrlMetadata.Crc32(chunk[4..]));
        png.Write(crc);
    }
}
