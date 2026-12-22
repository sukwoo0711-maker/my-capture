using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MyCapture.Core.Storage;

/// <summary>
/// Tells which directory a path leads to at this moment. A drive that was given the letter of an
/// unplugged one, or a new folder made under an old name, has the same path and another identity.
/// </summary>
internal static class DirectoryIdentity
{
    /// <summary>
    /// The volume and directory behind <paramref name="directory"/>, following links, or
    /// <see langword="null"/> when they cannot be read. A network folder is named by its volume
    /// alone: a file server may number the same directory differently from one session to the next.
    /// </summary>
    internal static string? TryRead(string directory)
    {
        const uint shareAll = 7, openExisting = 3, backupSemantics = 0x02000000;
        try
        {
            using SafeFileHandle handle = CreateFileW(directory, 0, shareAll, 0, openExisting, backupSemantics, 0);
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out FileInformation found)) return null;
            string volume = found.VolumeSerialNumber.ToString("X8", System.Globalization.CultureInfo.InvariantCulture);
            return IsNetworkPath(directory) ? volume : $"{volume}:{found.FileIndexHigh:X8}{found.FileIndexLow:X8}";
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsNetworkPath(string directory) =>
        directory.StartsWith(@"\\", StringComparison.Ordinal)
        || new DriveInfo(directory).DriveType == DriveType.Network;

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    internal static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        nint securityAttributes, uint creationDisposition, uint flagsAndAttributes, nint templateFile);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);
}
