using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MyCapture.Core.Storage;

/// <summary>
/// Deletes what the app made for itself: temporary files, edit drafts, replaced renders, export
/// staging, downloads and installer files. They are gone at once, because in the Recycle Bin they only
/// fill the disk and bury what the user deleted. Captures and recordings are the user's own and go
/// through <see cref="RecoverableFileRemoval"/>; only a deletion that the user has confirmed as permanent
/// comes here, to <see cref="DeleteWholeDirectory"/>.
/// </summary>
/// <remarks>
/// Every entry is deleted through a handle on the entry itself, so a link goes without its target. Every
/// failure is an <see cref="IOException"/> and keeps the entry. The .NET Framework installer shares this file.
/// </remarks>
public static class OwnedFileRemoval
{
    /// <summary>Deletes a file; a missing one is already done.</summary>
    /// <param name="expectedIdentity">
    /// From <see cref="RecoverableFileRemoval.GetIdentity"/>. A file that has taken this path since is kept.
    /// </param>
    public static void DeleteFile(string path, string? expectedIdentity = null)
    {
        path = RecoverableFileRemoval.ValidatePath(path);
        if (File.Exists(path)) Delete(path, expectedIdentity);
    }

    /// <summary>
    /// Deletes a directory with everything in it, or only an empty one without <paramref name="recursive"/>.
    /// One entry that cannot be deleted does not keep the others.
    /// </summary>
    public static void DeleteDirectory(string path, bool recursive = false, string? expectedIdentity = null)
    {
        path = RecoverableFileRemoval.ValidatePath(path);
        var directory = new DirectoryInfo(RecoverableFileRemoval.NativePath(path));
        if (!directory.Exists) throw new DirectoryNotFoundException(path);
        if (recursive && !IsLink(directory))
        {
            if (expectedIdentity is not null) using (Open(path, expectedIdentity)) { }
            try { DeleteChildren(directory); }
            catch (UnauthorizedAccessException error) { throw new IOException(error.Message, error.HResult); }
        }
        Delete(path, expectedIdentity);
    }

    /// <summary>
    /// Deletes a directory with everything in it, or nothing at all while something in it is in use: every
    /// entry is opened for deletion before the first one goes.
    /// </summary>
    /// <param name="last">The file that goes after all the others. While it is there, the rest may be there too.</param>
    public static void DeleteWholeDirectory(string path, string? last = null)
    {
        path = RecoverableFileRemoval.ValidatePath(path);
        var directory = new DirectoryInfo(RecoverableFileRemoval.NativePath(path));
        if (!directory.Exists) throw new DirectoryNotFoundException(path);
        var entries = new List<SafeFileHandle>();
        try
        {
            OpenTree(directory, entries, last);
            foreach (SafeFileHandle entry in entries)
            {
                Delete(entry);
                entry.Dispose(); // The name goes with its handle, and the directory has to be empty.
            }
        }
        catch (UnauthorizedAccessException error) { throw new IOException(error.Message, error.HResult); }
        finally { foreach (SafeFileHandle entry in entries) entry.Dispose(); }
    }

    // Every entry before the directory that holds it.
    private static void OpenTree(DirectoryInfo directory, List<SafeFileHandle> entries, string? last)
    {
        if (!IsLink(directory))
        {
            foreach (FileSystemInfo entry in directory.GetFileSystemInfos()
                .OrderBy(entry => string.Equals(entry.Name, last, StringComparison.OrdinalIgnoreCase)))
            {
                if (entry is DirectoryInfo child) OpenTree(child, entries, last);
                else if (Open(entry.FullName, null) is { } file) entries.Add(file);
            }
        }
        if (Open(directory.FullName, null) is { } self) entries.Add(self);
    }

    private static void DeleteChildren(DirectoryInfo directory)
    {
        ExceptionDispatchInfo? failure = null;
        foreach (FileSystemInfo entry in directory.GetFileSystemInfos())
        {
            try
            {
                if (entry is DirectoryInfo child && !IsLink(child)) DeleteChildren(child);
                Delete(entry.FullName, null);
            }
            catch (DirectoryNotFoundException) { } // Another cleanup of the same directory was first.
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { failure ??= ExceptionDispatchInfo.Capture(error); }
        }
        failure?.Throw();
    }

    private static bool IsLink(FileSystemInfo entry) => (entry.Attributes & FileAttributes.ReparsePoint) != 0;

    private static void Delete(string path, string? expectedIdentity)
    {
        using SafeFileHandle? handle = Open(path, expectedIdentity);
        if (handle is not null) Delete(handle);
    }

    private static void Delete(SafeFileHandle handle)
    {
        const int invalidFunction = 1, notSupported = 50, invalidParameter = 87;
        // DELETE | POSIX_SEMANTICS | IGNORE_READONLY_ATTRIBUTE: the name is free at once even while a
        // scanner still reads the file. FAT and network volumes only know the plain flag.
        int flags = 0x1 | 0x2 | 0x10, plain = 1;
        if (SetFileInformationByHandle(handle, 21, ref flags, sizeof(int))) return;
        int error = Marshal.GetLastWin32Error();
        if (error is invalidFunction or notSupported or invalidParameter)
        {
            if (SetFileInformationByHandle(handle, 4, ref plain, sizeof(int))) return;
            error = Marshal.GetLastWin32Error();
        }
        throw Failure(error);
    }

    // Null when nothing is there any more.
    private static SafeFileHandle? Open(string path, string? expectedIdentity)
    {
        const uint delete = 0x00010000, readAttributes = 0x80, shareAll = 7, openExisting = 3, entryItself = 0x02200000;
        const int fileNotFound = 2, pathNotFound = 3;
        SafeFileHandle handle = RecoverableFileRemoval.CreateFileW(RecoverableFileRemoval.NativePath(path),
            delete | readAttributes, shareAll, 0, openExisting, entryItself, 0);
        int error = handle.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        if (error is fileNotFound or pathNotFound) return null;
        if (error != 0) throw Failure(error);
        try
        {
            if (expectedIdentity is not null && RecoverableFileRemoval.GetIdentity(handle) != expectedIdentity)
                throw new IOException("The cleanup target was replaced; preserving it.");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private static IOException Failure(int error) =>
        new(new Win32Exception(error).Message, unchecked((int)0x80070000) | error);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, ref int information, int size);
}
