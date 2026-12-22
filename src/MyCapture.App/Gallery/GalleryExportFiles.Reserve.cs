using System.IO;

namespace MyCapture.App.Gallery;

internal static partial class GalleryExportFiles
{
    /// <summary>
    /// A free name, like a dragged-out file's, for a file an export makes only to be copied. It goes in
    /// <paramref name="root"/>, the folder dragged-out files use, whose older files are removed first.
    /// </summary>
    internal static string Reserve(string root, string extension, DateTimeOffset now)
    {
        Cleanup(root, now - GalleryDragExportService.DefaultRetention);
        EnsureDirectory(root);
        string stem = Path.GetFileNameWithoutExtension(GalleryDragExportService.BuildBaseFileName(now));
        for (int sequence = 1; sequence <= 9_999; sequence++)
        {
            string path = Child(root, (sequence == 1 ? stem : $"{stem}-{sequence:00}") + extension);
            if (!File.Exists(path)) return path;
        }

        throw new IOException("Could not allocate a unique export filename.");
    }
}
