using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Windows.Media.Imaging;
using MyCapture.Core.Queue;
using MyCapture.Core.Storage;
using MyCapture.Platform.Imaging;

namespace MyCapture.App.Editing;

/// <summary>
/// Stages editor sidecars. The frozen bitmap instance identifies the exact pixels, even
/// after a layer moves, is reordered or returns from undo. Only a digest and the previous
/// location follow that instance. Neither the bitmap nor its PNG is kept alive by the table.
/// </summary>
internal sealed class CaptureAssetPng
{
    private sealed record Source(Guid CaptureId, long Revision, string Name, int Length, byte[] Digest);

    private static readonly ConditionalWeakTable<BitmapSource, Source> Sources = new();
    private readonly List<(BitmapSource Bitmap, string Name, int Length, byte[] Digest)> _staged = [];

    internal static BitmapSource? TryLoad(CaptureRecord record, string directory, string name)
    {
        if (!CaptureFileNames.IsSafeAssetFileName(name)) return null;
        try
        {
            // Decode and fingerprint the same open file. A replacement after loading
            // cannot associate another PNG's digest with the editor's frozen pixels.
            using FileStream stream = File.OpenRead(Path.Combine(directory, name));
            BitmapSource bitmap = ImageCodec.Load(stream);
            if (stream.Length <= Array.MaxLength && IsPng(stream))
            {
                stream.Position = 0;
                Sources.Add(bitmap, new Source(record.Id, record.ContentRevision, name, (int)stream.Length,
                    SHA256.HashData(stream)));
            }
            return bitmap;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException or FormatException)
        {
            return null;
        }
    }

    internal int Stage(CaptureRecord record, string directory, string stageDirectory, string canonicalName,
        BitmapSource bitmap, Func<BitmapSource, byte[]> encode)
    {
        byte[] png;
        byte[] digest;
        if (bitmap.IsFrozen && Sources.TryGetValue(bitmap, out Source? source)
            && source.CaptureId == record.Id && source.Revision == record.ContentRevision
            && ReadVerified(directory, source) is { } previous)
        {
            png = previous;
            digest = source.Digest;
        }
        else
        {
            png = InsertedImagePng.Take(bitmap) ?? encode(bitmap);
            digest = SHA256.HashData(png);
        }

        AtomicFile.WriteAllBytes(Path.Combine(stageDirectory, canonicalName), png);
        if (bitmap.IsFrozen) _staged.Add((bitmap, canonicalName, png.Length, digest));
        return png.Length;
    }

    // Only the durable marker makes a staged name and revision reusable. A rolled-back
    // save leaves the previous bindings untouched.
    internal void Publish(CaptureRecord record)
    {
        foreach (var entry in _staged)
            Sources.AddOrUpdate(entry.Bitmap, new Source(record.Id, record.ContentRevision,
                entry.Name, entry.Length, entry.Digest));
    }

    private static byte[]? ReadVerified(string directory, Source source)
    {
        try
        {
            using FileStream stream = File.OpenRead(Path.Combine(directory, source.Name));
            if (stream.Length != source.Length) return null;
            byte[] bytes = GC.AllocateUninitializedArray<byte>(source.Length);
            stream.ReadExactly(bytes);
            return SHA256.HashData(bytes).AsSpan().SequenceEqual(source.Digest) ? bytes : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The editor still owns the pixels if the old sidecar disappeared or is busy.
            return null;
        }
    }

    private static bool IsPng(FileStream stream)
    {
        // The image decoder accepts other formats too. Only reuse complete PNGs.
        if (stream.Length < 45) return false;
        Span<byte> signature = stackalloc byte[8];
        stream.Position = 0;
        stream.ReadExactly(signature);
        if (!signature.SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4e, 0x47, 13, 10, 26, 10])) return false;
        Span<byte> end = stackalloc byte[12];
        stream.Seek(-end.Length, SeekOrigin.End);
        stream.ReadExactly(end);
        return end.SequenceEqual((ReadOnlySpan<byte>)[0, 0, 0, 0, 0x49, 0x45, 0x4e, 0x44, 0xae, 0x42, 0x60, 0x82]);
    }
}
