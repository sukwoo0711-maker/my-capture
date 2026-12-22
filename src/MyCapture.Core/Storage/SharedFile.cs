using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MyCapture.Core.Storage;

/// <summary>One file under two names, so that a picture two names need is written and stored once.</summary>
/// <remarks>
/// The names are equal. <see cref="AtomicFile"/> puts a new file in place of one of them, and the other
/// keeps the file it had; deleting one leaves the other as well. Only writing into the existing file
/// would change what both show, and nothing in the library does that.
/// </remarks>
public static class SharedFile
{
    /// <summary>
    /// Gives <paramref name="existing"/> the second name <paramref name="path"/>, in one step even when that
    /// name is taken. False leaves the name as it was: FAT and many network drives know no second names, and
    /// the folder of a sync client gets none.
    /// </summary>
    public static bool TryLink(string existing, string path)
    {
        const int alreadyExists = 183, replaceExisting = 1;
        if (IsSynced(existing)) return false;
        if (Link(path, existing)) return true;
        if (Marshal.GetLastWin32Error() != alreadyExists) return false;
        string staged = $"{path}.{Guid.NewGuid():N}.tmp";
        if (!Link(staged, existing)) return false;
        if (MoveFileExW(RecoverableFileRemoval.NativePath(staged), RecoverableFileRemoval.NativePath(path), replaceExisting))
            return true;
        try { OwnedFileRemoval.DeleteFile(staged); }
        catch (IOException) { }
        return false;
    }

    /// <summary>Whether both names lead to one file. A name that cannot be read leads to none.</summary>
    public static bool IsSame(string first, string second) =>
        Read(first) is { NumberOfLinks: > 1 } one && Read(second) is { } other
        && (one.VolumeSerialNumber, one.FileIndexHigh, one.FileIndexLow)
            == (other.VolumeSerialNumber, other.FileIndexHigh, other.FileIndexLow);

    /// <summary>
    /// Whether OneDrive or another client keeps this path in step with a server. Windows lets such a client
    /// refuse files with two names, and by default it does.
    /// </summary>
    internal static bool IsSynced(string path)
    {
        const int basicInformation = 0;
        try { return CfGetSyncRootInfoByPath(path, basicInformation, out _, sizeof(long), 0) == 0; }
        catch (TypeLoadException) { return false; } // An edition of Windows without cloud files.
    }

    private static DirectoryIdentity.FileInformation? Read(string path)
    {
        const uint shareAll = 7, openExisting = 3, entryItself = 0x00200000;
        using SafeFileHandle file = DirectoryIdentity.CreateFileW(RecoverableFileRemoval.NativePath(path),
            0, shareAll, 0, openExisting, entryItself, 0);
        return !file.IsInvalid && DirectoryIdentity.GetFileInformationByHandle(file, out var found) ? found : null;
    }

    private static bool Link(string path, string existing) =>
        CreateHardLinkW(RecoverableFileRemoval.NativePath(path), RecoverableFileRemoval.NativePath(existing), 0);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string fileName, string existingFileName, nint securityAttributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string existingFileName, string newFileName, int flags);

    [DllImport("cldapi.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int CfGetSyncRootInfoByPath(string path, int informationClass, out long information, int size, nint returnedLength);
}
