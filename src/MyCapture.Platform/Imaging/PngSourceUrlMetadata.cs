using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace MyCapture.Platform.Imaging;

/// <summary>
/// Reads and writes the source page URL as a PNG <c>tEXt</c> chunk under the
/// <see cref="Keyword"/> keyword.
/// </summary>
/// <remarks>
/// <para>
/// Library PNGs retain this chunk. File exports can remove it from their own copy with
/// <see cref="StripSourceUrl"/>; clipboard and ordinary drag handoffs retain their existing
/// source-link behavior.
/// </para>
/// <para>
/// The PNG spec restricts tEXt keywords and text to Latin-1, so callers pass a value that
/// <c>MyCapture.Core.Capture.SourcePageUrl.Normalize</c> already accepted
/// (<see cref="Uri.AbsoluteUri"/> percent-encodes non-ASCII). Anything outside Latin-1 is
/// skipped rather than written lossily.
/// </para>
/// </remarks>
public static class PngSourceUrlMetadata
{
    /// <summary>Keyword of the chunk that carries the capture's source page URL.</summary>
    public const string Keyword = "SourceURL";

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private const int ChunkHeaderLength = 8;   // length + type
    private const int ChunkCrcLength = 4;
    private const int IhdrDataLength = 13;

    /// <summary>The signature and IHDR, after which <see cref="WithSourceUrl"/> inserts the page.</summary>
    public const int HeaderLength = 8 + ChunkHeaderLength + IhdrDataLength + ChunkCrcLength;

    /// <summary>
    /// Returns <paramref name="png"/> with a tEXt chunk carrying <paramref name="sourceUrl"/>
    /// inserted directly after IHDR. The original array is returned when the URL is empty,
    /// not Latin-1, or the input is not a well-formed PNG.
    /// </summary>
    public static byte[] WithSourceUrl(byte[] png, string? sourceUrl)
    {
        ArgumentNullException.ThrowIfNull(png);
        if (string.IsNullOrWhiteSpace(sourceUrl)) return png;

        int insertAt = IhdrEnd(png);
        if (insertAt < 0)
        {
            return png;
        }

        if (BuildTextChunk(sourceUrl) is not { } chunk) return png;
        byte[] result = new byte[png.Length + chunk.Length];
        Buffer.BlockCopy(png, 0, result, 0, insertAt);
        Buffer.BlockCopy(chunk, 0, result, insertAt, chunk.Length);
        Buffer.BlockCopy(png, insertAt, result, insertAt + chunk.Length, png.Length - insertAt);
        return result;
    }

    /// <summary>Removes every SourceURL tEXt chunk, including those after IDAT. Other chunks
    /// and their CRCs are copied verbatim. A malformed PNG fails closed instead of leaking a URL.</summary>
    public static byte[] StripSourceUrl(byte[] png)
    {
        ArgumentNullException.ThrowIfNull(png);
        if (IhdrEnd(png) < 0) throw new InvalidDataException("Invalid PNG header.");
        List<(int Start, int End)>? removed = null;
        int outputLength = png.Length;
        int offset = PngSignature.Length;
        while ((long)offset + 12 <= png.Length)
        {
            long length = ReadUInt32BigEndian(png, offset);
            long end = offset + length + 12;
            if (end > png.Length) throw new InvalidDataException("Truncated PNG chunk.");
            bool source = png.AsSpan(offset + 4, 4).SequenceEqual("tEXt"u8)
                && length >= 10 && png.AsSpan(offset + 8, 10).SequenceEqual("SourceURL\0"u8);
            if (source)
            {
                (removed ??= []).Add((offset, (int)end));
                outputLength -= (int)end - offset;
            }
            bool last = png.AsSpan(offset + 4, 4).SequenceEqual("IEND"u8);
            offset = (int)end;
            if (last)
            {
                if (length != 0 || offset != png.Length) throw new InvalidDataException("Invalid PNG ending.");
                if (removed is null) return png;
                var output = new byte[outputLength];
                int from = 0, to = 0;
                foreach ((int start, int next) in removed)
                {
                    png.AsSpan(from, start - from).CopyTo(output.AsSpan(to));
                    to += start - from;
                    from = next;
                }
                png.AsSpan(from).CopyTo(output.AsSpan(to));
                return output;
            }
        }
        throw new InvalidDataException("Missing PNG ending.");
    }

    /// <summary>Reads the source page URL from PNG bytes, or an empty string when absent.</summary>
    public static string TryReadSourceUrl(byte[] png)
    {
        ArgumentNullException.ThrowIfNull(png);
        using var stream = new MemoryStream(png, writable: false);
        return ReadSourceUrl(stream);
    }

    /// <summary>Reads the source page URL of the PNG that starts at the stream's position, or an empty string.</summary>
    // Seek past compressed pixels and unrelated metadata, including large text chunks.
    // A normalized URL is bounded by System.Uri even after percent escaping.
    public static string ReadSourceUrl(Stream stream)
    {
        const int maxUrlBytes = 128 * 1024;
        Span<byte> header = stackalloc byte[ChunkHeaderLength];
        ReadOnlySpan<byte> prefix = "SourceURL\0"u8;
        Span<byte> keyword = stackalloc byte[prefix.Length];
        long remaining = stream.Length - stream.Position;
        if (remaining < header.Length) return string.Empty;
        stream.ReadExactly(header);
        if (!header.SequenceEqual(PngSignature)) return string.Empty;
        remaining -= header.Length;
        while (remaining >= ChunkHeaderLength + ChunkCrcLength)
        {
            stream.ReadExactly(header);
            long length = BinaryPrimitives.ReadUInt32BigEndian(header);
            remaining -= ChunkHeaderLength + length + ChunkCrcLength;
            if (remaining < 0 || header[4..].SequenceEqual("IEND"u8)) return string.Empty;
            if (header[4..].SequenceEqual("tEXt"u8) && length > prefix.Length && length <= maxUrlBytes + prefix.Length)
            {
                stream.ReadExactly(keyword);
                length -= prefix.Length;
                if (keyword.SequenceEqual(prefix))
                {
                    var text = new byte[(int)length];
                    stream.ReadExactly(text);
                    return Encoding.Latin1.GetString(text);
                }
            }
            stream.Seek(length + ChunkCrcLength, SeekOrigin.Current);
        }

        return string.Empty;
    }

    /// <summary>Reads the source page URL from a PNG file, or an empty string when absent.</summary>
    public static string TryReadSourceUrl(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return string.Empty;
        }

        try
        {
            using var stream = File.OpenRead(path);
            return ReadSourceUrl(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                      or NotSupportedException)
        {
            return string.Empty;
        }
    }

    internal static byte[]? BuildTextChunk(string? sourceUrl)
    {
        if (string.IsNullOrWhiteSpace(sourceUrl) || !IsLatin1(sourceUrl)) return null;
        byte[] keyword = Encoding.Latin1.GetBytes(Keyword);
        byte[] text = Encoding.Latin1.GetBytes(sourceUrl);
        int dataLength = keyword.Length + 1 + text.Length;

        byte[] chunk = new byte[ChunkHeaderLength + dataLength + ChunkCrcLength];
        WriteUInt32BigEndian(chunk, 0, (uint)dataLength);
        chunk[4] = (byte)'t';
        chunk[5] = (byte)'E';
        chunk[6] = (byte)'X';
        chunk[7] = (byte)'t';
        keyword.CopyTo(chunk, ChunkHeaderLength);
        chunk[ChunkHeaderLength + keyword.Length] = 0;
        text.CopyTo(chunk, ChunkHeaderLength + keyword.Length + 1);
        WriteUInt32BigEndian(chunk, chunk.Length - ChunkCrcLength, Crc32(chunk.AsSpan(4, 4 + dataLength)));
        return chunk;
    }

    /// <summary>Offset just past the IHDR chunk, or -1 when the input is not a PNG with IHDR first.</summary>
    private static int IhdrEnd(byte[] png)
    {
        if (png.Length < PngSignature.Length + ChunkHeaderLength + IhdrDataLength + ChunkCrcLength
            || !png.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature))
        {
            return -1;
        }

        int offset = PngSignature.Length;
        if (ReadUInt32BigEndian(png, offset) != IhdrDataLength
            || !png.AsSpan(offset + 4, 4).SequenceEqual("IHDR"u8))
        {
            return -1;
        }

        return offset + ChunkHeaderLength + IhdrDataLength + ChunkCrcLength;
    }

    private static bool IsLatin1(string value)
    {
        foreach (char c in value)
        {
            if (c > 0xFF)
            {
                return false;
            }
        }

        return true;
    }

    private static long ReadUInt32BigEndian(byte[] buffer, int offset) =>
        ((long)buffer[offset] << 24) | ((long)buffer[offset + 1] << 16)
        | ((long)buffer[offset + 2] << 8) | buffer[offset + 3];

    private static void WriteUInt32BigEndian(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static readonly uint[] CrcTable = CreateCrcTable();

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint crc = i;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ (0xEDB88320u & (uint)(-(int)(crc & 1)));
            table[i] = crc;
        }
        return table;
    }

    internal static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte value in bytes)
            crc = (crc >> 8) ^ CrcTable[(byte)(crc ^ value)];
        return ~crc;
    }
}
