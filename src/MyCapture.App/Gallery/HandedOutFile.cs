using System.IO;
using System.Runtime.InteropServices;
using MyCapture.Core.Storage;

namespace MyCapture.App.Gallery;

/// <summary>
/// A copy made for another program: dragged out, opened with it, or copied as a file. The app removes such a
/// copy later, but by then a program can have saved the user's work into it.
/// </summary>
/// <remarks>
/// Windows sets the archive attribute on a file whenever it is written or replaced. The app takes it off the
/// copy it has finished, so a copy that has it holds something else by now. That one goes to the Recycle Bin.
/// So does a copy whose attribute could not be taken off, which only costs the user a glance there.
/// </remarks>
internal static class HandedOutFile
{
    internal static Action<string>? RecycleForTest { get; set; }

    internal static void MarkOwn(string path)
    {
        try
        {
            FileAttributes rest = File.GetAttributes(path) & ~FileAttributes.Archive;
            File.SetAttributes(path, rest == 0 ? FileAttributes.Normal : rest);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal static bool IsOwn(FileAttributes attributes) => (attributes & FileAttributes.Archive) == 0;

    /// <exception cref="IOException">Windows cannot recycle it. It stays where it is.</exception>
    internal static void Recycle(string path)
    {
        try
        {
            if (RecycleForTest is { } recycle) recycle(path);
            else new RecoverableFileRemoval().RecycleFile(path);
        }
        catch (COMException error) { throw new IOException(error.Message, error); }
    }
}
