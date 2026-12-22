using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MyCapture.App.Gallery;

internal static partial class GalleryExportFiles
{
    internal const string FolderBatchPrefix = "MyCapture_FolderExport_";

    internal static string RelativeChild(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains('\\'))
            throw new IOException("An export entry must be a portable relative path.");
        string current = root;
        foreach (string segment in relative.Split('/')) current = Child(current, segment);
        return WithinRoot(root, current);
    }

    internal static void EnsureDirectory(string path)
    {
        using DirectoryLease lease = DirectoryLease.Open(path, create: true);
    }

    internal static bool TryCreateNewDirectory(string path)
    {
        using DirectoryLease parents = DirectoryLease.Open(Path.GetDirectoryName(path)!, create: true);
        if (!CreateDirectoryW(NativePath(path), IntPtr.Zero))
        {
            int error = Marshal.GetLastWin32Error();
            if (error is 80 or 183) return false;
            throw NativeError("Could not create an export directory.");
        }
        using DirectoryLease created = DirectoryLease.Open(path, create: false);
        return true;
    }

    internal static string CreateUniqueDirectory(string parent, string name)
    {
        for (int sequence = 1; sequence <= 9_999; sequence++)
        {
            string candidate = Child(parent, sequence == 1 ? name : $"{name}-{sequence:00}");
            if (TryCreateNewDirectory(candidate)) return candidate;
        }
        throw new IOException("Could not allocate a new export directory.");
    }

    internal static void CopyToStream(string sourcePath, Stream output, CancellationToken cancellationToken)
    {
        using DirectoryLease parents = DirectoryLease.Open(Path.GetDirectoryName(sourcePath)!, create: false);
        using SafeFileHandle sourceHandle = OpenRegularFile(sourcePath, 0x80000000, OpenExisting);
        using var source = new FileStream(sourceHandle, FileAccess.Read);
        byte[] buffer = new byte[81920];
        int count;
        while ((count = source.Read(buffer)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            output.Write(buffer, 0, count);
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <param name="replace">
    /// True only for a file the save dialog has just asked about replacing. The new file is still written
    /// beside it first and takes its place in one step, so a failed or cancelled export leaves it as it was.
    /// </param>
    internal static void WriteStreamNew(string destination, Action<Stream> write, CancellationToken cancellationToken = default,
        bool replace = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Validate even the user-selected final component before entering native path syntax.
        string target = Child(Path.GetDirectoryName(Path.GetFullPath(destination))!, Path.GetFileName(destination));
        string parent = Path.GetDirectoryName(target)!;
        using DirectoryLease parents = DirectoryLease.Open(parent, create: false);
        if ((File.Exists(target) && !replace) || Directory.Exists(target))
            throw new IOException("Choose a new archive filename.", new System.ComponentModel.Win32Exception(183));
        string stage = Child(parent, $".mycapture-folder-{Guid.NewGuid():N}.zip.partial");
        using SafeFileHandle handle = OpenRegularFile(stage, 0x40000000 | DeleteAccess, CreateNew);
        using var output = new FileStream(handle, FileAccess.Write);
        bool published = false;
        try
        {
            write(output);
            cancellationToken.ThrowIfCancellationRequested();
            output.Flush(flushToDisk: true);
            cancellationToken.ThrowIfCancellationRequested();
            // Keep the same validated file handle through atomic publication. Reopening a
            // path for File.Move conflicts with the pinned directory share contract.
            Rename(handle, target, replace);
            published = true;
        }
        finally
        {
            if (!published)
            {
                FileInformation info = Information(handle);
                string identity = $"{info.VolumeSerialNumber:X8}:{info.FileIndexHigh:X8}{info.FileIndexLow:X8}";
                output.Dispose();
                handle.Dispose();
                try { MyCapture.Core.Storage.OwnedFileRemoval.DeleteFile(stage, identity); }
                catch (IOException) { } // The staging file stays if it cannot be deleted.
            }
        }
    }

    /// <summary>
    /// Moves a finished temporary file into the place the save dialog named. A file that is there is replaced
    /// only with <paramref name="replace"/>; one that another program has open is reported as in use.
    /// </summary>
    internal static void Publish(string stage, string target, bool replace)
    {
        try { File.Move(stage, target, overwrite: replace); }
        catch (UnauthorizedAccessException) when (replace && IsOpenElsewhere(target))
        {
            throw new IOException("The chosen file is open in another program.", unchecked((int)0x80070020));
        }
    }

    /// <summary>
    /// Windows refuses to replace an open file with "access denied", which reads as a permission problem. Asking
    /// for the file itself tells the two apart: only a missing permission is still denied.
    /// </summary>
    private static bool IsOpenElsewhere(string target)
    {
        using SafeFileHandle probe = CreateFileW(NativePath(target), DeleteAccess, 7 /* read/write/delete */, IntPtr.Zero,
            OpenExisting, OpenReparsePoint, IntPtr.Zero);
        return !probe.IsInvalid || Marshal.GetLastWin32Error() is 32;
    }

    private static void Rename(SafeFileHandle file, string target, bool replace)
    {
        byte[] name = System.Text.Encoding.Unicode.GetBytes(Path.GetFileName(target));
        // FILE_RENAME_INFORMATION: flags, pointer-aligned root, length, UTF-16 name.
        int lengthOffset = (IntPtr.Size == 8 ? 8 : 4) + IntPtr.Size;
        int nameOffset = lengthOffset + sizeof(int);
        byte[] information = new byte[nameOffset + name.Length + IntPtr.Size];
        information[0] = replace ? (byte)1 : (byte)0; // ReplaceIfExists
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(information.AsSpan(lengthOffset), name.Length);
        name.CopyTo(information, nameOffset);
        // A single name with RootDirectory=null renames within this file's existing
        // directory. Keep its parent pinned; an existing file is replaced only when that was asked.
        // https://learn.microsoft.com/windows-hardware/drivers/ddi/ntifs/ns-ntifs-_file_rename_information
        int status = NtSetInformationFile(file, out _, information, (uint)information.Length, 10);
        if (status == 0) return;
        int error = unchecked((int)RtlNtStatusToDosError(status));
        if (replace && error == 5) error = IsOpenElsewhere(target) ? 32 : 5;
        throw new IOException("Could not publish a completed archive.", new System.ComponentModel.Win32Exception(error));
    }

    internal static void DeleteFolderBatchBestEffort(string batchRoot, DateTimeOffset? cutoff = null)
    {
        // Only this product-owned temporary namespace is eligible for recursive cleanup.
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(batchRoot));
        if (!name.StartsWith(FolderBatchPrefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(name[FolderBatchPrefix.Length..], "N", out _)) return;
        DeleteTreeContentsBestEffort(batchRoot, cutoff);
    }

    // The batch's own age decides about the whole tree, except for a file a program has saved into since.
    private static void DeleteTreeContentsBestEffort(string root, DateTimeOffset? cutoff, bool expired = false)
    {
        try
        {
            using (DirectoryLease current = DirectoryLease.Open(root, create: false))
            {
                if (!expired && cutoff is { } expiry && Directory.GetLastWriteTimeUtc(root) >= expiry.UtcDateTime) return;
                foreach (string file in Directory.EnumerateFiles(root))
                    RemoveCopyBestEffort(WithinRoot(root, file), cutoff, batchExpired: true);
                foreach (string directory in Directory.EnumerateDirectories(root))
                    DeleteTreeContentsBestEffort(WithinRoot(root, directory), cutoff, expired: true);
            }
            DeleteEmptyDirectoryBestEffort(root);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void DeleteEmptyDirectoryBestEffort(string path)
    {
        try
        {
            using DirectoryLease parents = DirectoryLease.Open(Path.GetDirectoryName(path)!, create: false);
            using SafeFileHandle directory = CreateFileW(NativePath(path), ReadAttributes | ListDirectory | DeleteAccess,
                1, IntPtr.Zero, OpenExisting, OpenReparsePoint | BackupSemantics, IntPtr.Zero);
            if (directory.IsInvalid) return;
            FileAttributes attributes = (FileAttributes)Information(directory).Attributes;
            if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0) return;
            FileInformation info = Information(directory);
            string identity = $"{info.VolumeSerialNumber:X8}:{info.FileIndexHigh:X8}{info.FileIndexLow:X8}";
            directory.Dispose();
            MyCapture.Core.Storage.OwnedFileRemoval.DeleteDirectory(path, expectedIdentity: identity);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static void CleanupFolderBatches(string root, DateTimeOffset cutoff)
    {
        try
        {
            string approvedRoot = MyCapture.Core.Storage.ValidatedFilePaths.DirectoryRoot(root);
            using DirectoryLease parents = DirectoryLease.Open(approvedRoot, create: false);
            foreach (string directory in Directory.EnumerateDirectories(approvedRoot, FolderBatchPrefix + "*"))
                DeleteFolderBatchBestEffort(WithinRoot(approvedRoot, directory), cutoff);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public UIntPtr Information;
    }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtSetInformationFile(SafeFileHandle file, out IoStatusBlock ioStatus,
        [In] byte[] information, uint size, int informationClass);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern uint RtlNtStatusToDosError(int status);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr security);
}
