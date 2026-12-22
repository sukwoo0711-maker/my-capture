using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using MyCapture.Core.Annotations;
using MyCapture.Core.Undo;

namespace MyCapture.App.Editing;

/// <summary>
/// Holds the decoded pixels of images inserted during one editing session.
/// </summary>
/// <remarks>
/// <para>
/// The domain's <see cref="MyCapture.Core.Annotations.ImageAnnotation"/> references a
/// sidecar file by name and never carries the pixels. During editing, though, the
/// renderer needs the actual bitmap, and task 8 needs to know which source file each
/// asset came from so it can copy the bytes into the capture directory. This store is
/// that in-memory bridge.
/// </para>
/// <para>
/// Images are decoded with <see cref="BitmapCacheOption.OnLoad"/> and the stream closed
/// immediately, so the source file is never left locked — a user must be able to delete
/// or move the file they just inserted.
/// </para>
/// </remarks>
internal sealed class AnnotationImageStore
{
    private readonly Dictionary<string, BitmapSource> _decoded = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _sources = new(StringComparer.OrdinalIgnoreCase);
    private int _counter;

    /// <summary>
    /// Decodes <paramref name="sourcePath"/> without locking it and registers it under a
    /// fresh, path-separator-free asset name.
    /// </summary>
    /// <returns>
    /// The decoded bitmap and the generated asset file name to store on the annotation,
    /// or <see langword="null"/> when the file could not be decoded as an image.
    /// </returns>
    internal (BitmapSource Bitmap, string AssetFileName)? LoadFromFile(string sourcePath) =>
        Decode(sourcePath) is { } decoded ? Register(decoded) : null;

    /// <summary>
    /// The decoding half of <see cref="LoadFromFile"/>: reads <paramref name="sourcePath"/>
    /// without locking it and returns frozen pixels, or <see langword="null"/> when the file
    /// could not be decoded as an image. It touches no store state, so it may run on any
    /// thread; <see cref="Register"/> then names the result on the store's thread.
    /// </summary>
    internal static DecodedFile? Decode(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            return null;
        }

        try
        {
            BitmapSource decoded = DecodeWithoutLocking(sourcePath);
            return new DecodedFile(decoded, SafeExtension(sourcePath), Path.GetFullPath(sourcePath));
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or IOException or ArgumentException)
        {
            // A file the user pointed at that is not a decodable image is a user error,
            // not a crash: report nothing here and let the caller ignore the pick.
            return null;
        }
    }

    /// <summary>
    /// Registers a file <see cref="Decode"/> read under a fresh, path-separator-free asset
    /// name, exactly as <see cref="LoadFromFile"/> does.
    /// </summary>
    internal (BitmapSource Bitmap, string AssetFileName) Register(DecodedFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        string assetName = $"image-{++_counter:D2}{file.Extension}";
        _decoded[assetName] = file.Bitmap;
        _sources[assetName] = file.FullPath;
        return (file.Bitmap, assetName);
    }

    /// <summary>A picked file's frozen pixels, asset extension and full source path.</summary>
    internal sealed record DecodedFile(BitmapSource Bitmap, string Extension, string FullPath);

    internal BitmapSource? Get(string assetFileName) =>
        _decoded.TryGetValue(assetFileName, out BitmapSource? bitmap) ? bitmap : null;

    /// <summary>
    /// Registers pixels the app produced in memory (e.g. a pixelated patch for the
    /// Mosaic tool) under a fresh asset name, exactly like <see cref="LoadFromFile"/> does
    /// for a picked file. No source path: the bytes are written to the capture's sidecar
    /// on commit from <see cref="DecodedFor"/>.
    /// </summary>
    internal (BitmapSource Bitmap, string AssetFileName) RegisterInMemory(BitmapSource bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (!bitmap.IsFrozen) bitmap.Freeze();
        string assetName = $"image-{++_counter:D2}.png";
        _decoded[assetName] = bitmap;
        return (bitmap, assetName);
    }

    /// <summary>Release assets that no live annotation or reversible command can restore.</summary>
    /// <remarks>
    /// Runs on every history change, so it looks only for the assets the store holds: it
    /// returns at once when there are none, and walks the undo and redo stacks only while
    /// some held asset has not yet been found in the document or an earlier command. The
    /// assets it releases are exactly those neither the document nor the history references.
    /// </remarks>
    internal void PruneToReachable(AnnotationDocument document, UndoStack history)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(history);
        if (_decoded.Count == 0)
        {
            return;
        }

        var unreached = new HashSet<string>(_decoded.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (ImageAnnotation item in document.Items.OfType<ImageAnnotation>())
        {
            if (item.AssetFileName is { } name) unreached.Remove(name);
        }

        if (unreached.Count != 0)
        {
            foreach (string name in history.ReferencedImageAssets)
            {
                if (name is not null && unreached.Remove(name) && unreached.Count == 0) break;
            }
        }

        foreach (string name in unreached)
        {
            _decoded.Remove(name);
            _sources.Remove(name);
        }
    }

    /// <summary>
    /// Registers already-decoded pixels under their canonical asset names, for re-editing a
    /// stored capture whose sidecars were loaded from disk.
    /// </summary>
    /// <remarks>
    /// The names are the persisted <c>asset-XX.png</c> names, so the renderer resolves them
    /// during editing and the persistence layer's canonicalisation maps them straight back
    /// to the same files on commit.
    /// </remarks>
    internal void Seed(IReadOnlyDictionary<string, BitmapSource> decoded)
    {
        ArgumentNullException.ThrowIfNull(decoded);

        foreach ((string name, BitmapSource bitmap) in decoded)
        {
            if (!string.IsNullOrEmpty(name) && bitmap is not null)
            {
                _decoded[name] = bitmap;
            }
        }
    }

    /// <summary>
    /// Builds a store whose only job is to resolve the supplied decoded bitmaps by name.
    /// </summary>
    /// <remarks>
    /// Used to back a renderer at flatten time: the flattened output must resolve every
    /// image asset from the pixels decoded during editing, never from a source file that
    /// may already be gone.
    /// </remarks>
    internal static AnnotationImageStore FromDecoded(IReadOnlyDictionary<string, BitmapSource> decoded)
    {
        ArgumentNullException.ThrowIfNull(decoded);

        var store = new AnnotationImageStore();
        foreach ((string name, BitmapSource bitmap) in decoded)
        {
            if (!string.IsNullOrEmpty(name) && bitmap is not null)
            {
                store._decoded[name] = bitmap;
            }
        }

        return store;
    }

    /// <summary>
    /// The decoded, in-memory bitmap for each asset actually used by
    /// <paramref name="usedAssetNames"/>.
    /// </summary>
    /// <remarks>
    /// This is what lets the flattener and the persistence layer write the sidecar bytes
    /// without re-reading the source file: the pixels were decoded on insert and frozen,
    /// so they survive the user deleting or moving the original. Only used assets are
    /// reported so an abandoned pick is neither drawn nor persisted.
    /// </remarks>
    internal IReadOnlyDictionary<string, BitmapSource> DecodedFor(IEnumerable<string> usedAssetNames)
    {
        ArgumentNullException.ThrowIfNull(usedAssetNames);

        var result = new Dictionary<string, BitmapSource>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in usedAssetNames)
        {
            if (!string.IsNullOrEmpty(name) && _decoded.TryGetValue(name, out BitmapSource? bitmap))
            {
                result[name] = bitmap;
            }
        }

        return result;
    }

    /// <summary>
    /// The source path each asset was decoded from, filtered to the assets actually used
    /// by <paramref name="usedAssetNames"/> so unused picks are not reported.
    /// </summary>
    internal IReadOnlyDictionary<string, string> SourcesFor(IEnumerable<string> usedAssetNames)
    {
        ArgumentNullException.ThrowIfNull(usedAssetNames);

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in usedAssetNames)
        {
            if (!string.IsNullOrEmpty(name) && _sources.TryGetValue(name, out string? source))
            {
                result[name] = source;
            }
        }

        return result;
    }

    private static BitmapSource DecodeWithoutLocking(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return DecodeUpright(stream);
    }

    /// <summary>Frozen pixels any thread may use, turned the way the camera held the picture.</summary>
    internal static BitmapSource DecodeUpright(Stream stream)
    {
        // OnLoad forces the whole image to decode before EndInit returns, so the stream can be
        // disposed immediately. Without it BitmapImage keeps the file handle open lazily and the
        // source file stays locked for the session. Unlike a decoder's own frame, the result is
        // not tied to this thread and carries none of the file's metadata into later copies.
        //
        // IgnoreImageCache is deliberately not set: with a StreamSource (no UriSource) it
        // sends BitmapImage.FinalizeCreation into ImagingCache.RemoveFromCache with a null
        // Uri, which throws. OnLoad alone already guarantees the stream can be released.
        long start = stream.Position;
        BitmapImage Load(BitmapCreateOptions options)
        {
            stream.Position = start;
            var loaded = new BitmapImage();
            loaded.BeginInit();
            loaded.CreateOptions = options;
            loaded.CacheOption = BitmapCacheOption.OnLoad;
            loaded.StreamSource = stream;
            loaded.EndInit();
            loaded.Freeze();
            return loaded;
        }

        BitmapImage bitmap;
        try { bitmap = Load(BitmapCreateOptions.None); }
        catch (Exception ex) when (ex is ArgumentException or OverflowException or FileFormatException or COMException)
        {
            // Damaged camera details also stop the search for a colour profile. A picture that is
            // damaged itself fails again here.
            bitmap = Load(BitmapCreateOptions.IgnoreColorProfile);
        }

        try
        {
            stream.Position = start;
            if (BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.None) is not JpegBitmapDecoder jpeg)
                return bitmap;
            BitmapSource turned = Gallery.GalleryImportService.OrientJpeg(jpeg.Frames[0], bitmap);
            if (ReferenceEquals(turned, bitmap)) return bitmap;
            // Turn the pixels once instead of at every paint.
            var upright = new WriteableBitmap(turned);
            upright.Freeze();
            return upright;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or ArgumentException
            or FileFormatException or IOException or COMException)
        {
            // Damaged camera details do not make the picture itself unusable.
            return bitmap;
        }
    }

    private static string SafeExtension(string path)
    {
        string ext = Path.GetExtension(path);
        return string.IsNullOrEmpty(ext) ? ".png" : ext.ToLowerInvariant();
    }
}
