using System.Buffers.Binary;
using System.IO;
using System.Security;
using System.Text;

namespace MyCapture.Platform.Imaging;

/// <summary>
/// Adds the source page URL to a WebP file as <c>dc:source</c> in the container's standard
/// <c>XMP </c> chunk. An extended (<c>VP8X</c>) header announces the chunk, so a simple lossy
/// file gains one first.
/// </summary>
public static class WebpSourceUrlMetadata
{
    private const byte XmpFlag = 0x04;
    private const int RiffHeaderLength = 12, ChunkHeaderLength = 8, ExtendedLength = 10;

    /// <summary>
    /// Returns <paramref name="webp"/> with the URL, or the same array when the URL is empty.
    /// <paramref name="width"/> and <paramref name="height"/> are the canvas of the image.
    /// </summary>
    public static byte[] WithSourceUrl(byte[] webp, string? sourceUrl, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(webp);
        if (string.IsNullOrWhiteSpace(sourceUrl)) return webp;
        if (webp.Length < RiffHeaderLength + ChunkHeaderLength || !webp.AsSpan(0, 4).SequenceEqual("RIFF"u8)
            || !webp.AsSpan(8, 4).SequenceEqual("WEBP"u8))
            throw new InvalidDataException("Invalid WebP header.");
        ReadOnlySpan<byte> first = webp.AsSpan(RiffHeaderLength, 4);
        bool extended = first.SequenceEqual("VP8X"u8);
        // A simple lossless file may carry alpha, which a new header would have to announce too.
        if (!extended && !first.SequenceEqual("VP8 "u8)) throw new InvalidDataException("Unsupported WebP layout.");

        byte[] xmp = Encoding.UTF8.GetBytes(
            "<?xpacket begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>"
            + "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
            + "<rdf:Description rdf:about=\"\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><dc:source>"
            + SecurityElement.Escape(sourceUrl)
            + "</dc:source></rdf:Description></rdf:RDF></x:xmpmeta><?xpacket end=\"w\"?>");
        int header = extended ? 0 : ChunkHeaderLength + ExtendedLength;
        int padding = xmp.Length & 1;
        byte[] result = new byte[checked(webp.Length + header + ChunkHeaderLength + xmp.Length + padding)];
        webp.AsSpan(0, RiffHeaderLength).CopyTo(result);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), (uint)(result.Length - ChunkHeaderLength));
        if (!extended)
        {
            Span<byte> chunk = result.AsSpan(RiffHeaderLength, header);
            "VP8X"u8.CopyTo(chunk);
            BinaryPrimitives.WriteUInt32LittleEndian(chunk[4..], ExtendedLength);
            WriteUInt24(chunk[12..], width - 1);
            WriteUInt24(chunk[15..], height - 1);
        }
        webp.AsSpan(RiffHeaderLength).CopyTo(result.AsSpan(RiffHeaderLength + header));
        result[RiffHeaderLength + ChunkHeaderLength] |= XmpFlag;
        Span<byte> tail = result.AsSpan(webp.Length + header);
        "XMP "u8.CopyTo(tail);
        BinaryPrimitives.WriteUInt32LittleEndian(tail[4..], (uint)xmp.Length);
        xmp.CopyTo(tail[ChunkHeaderLength..]);
        return result;
    }

    private static void WriteUInt24(Span<byte> target, int value)
    {
        target[0] = (byte)value;
        target[1] = (byte)(value >> 8);
        target[2] = (byte)(value >> 16);
    }
}
