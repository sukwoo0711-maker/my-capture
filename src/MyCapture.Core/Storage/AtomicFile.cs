using System.Text;

namespace MyCapture.Core.Storage;

/// <summary>
/// Writes files so that a crash or power loss can never leave a half-written file
/// in place of a good one.
/// </summary>
/// <remarks>
/// <para>
/// The capture index and the settings file are both single points of failure: a
/// truncated index loses the user's entire 300-item history. Every write therefore
/// goes to a sibling temporary file which is flushed to disk and only then swapped
/// into place.
/// </para>
/// <para>
/// <see cref="File.Replace(string, string, string?)"/> is preferred over
/// <see cref="File.Move(string, string, bool)"/> because it performs the swap and
/// produces a backup of the previous contents in one operation, giving a recovery
/// source if the new contents turn out to be unparseable.
/// </para>
/// </remarks>
public static class AtomicFile
{
    private const string TempSuffix = ".tmp";
    public const string BackupSuffix = ".bak";

    public static void WriteAllBytes(string path, ReadOnlySpan<byte> contents) =>
        WriteAllBytesCore(path, contents, keepRecoveryBackup: true);

    /// <summary>
    /// Atomically replaces a user-facing export without leaving a sibling <c>.bak</c> file.
    /// </summary>
    /// <remarks>
    /// Settings and indexes keep a recovery backup because the app consumes it after a torn
    /// write. An explicitly exported image is different: the user already approved replacing
    /// the destination and an unexplained backup beside every PNG pollutes their Pictures
    /// folder. <see cref="File.Replace(string, string, string?)"/> remains atomic when the
    /// backup argument is <see langword="null"/>.
    /// </remarks>
    public static void WriteExportBytes(string path, ReadOnlySpan<byte> contents) =>
        WriteAllBytesCore(path, contents, keepRecoveryBackup: false);

    /// <summary>
    /// Flushes a replacement export, then checks whether it may still commit immediately
    /// before the atomic swap. A rejected replacement leaves the destination unchanged.
    /// </summary>
    public static bool TryWriteExportBytes(string path, ReadOnlySpan<byte> contents, Func<bool> canCommit)
    {
        ArgumentNullException.ThrowIfNull(canCommit);
        return WriteAllBytesCore(path, contents, keepRecoveryBackup: false, canCommit);
    }

    /// <summary>
    /// Atomically creates a new user-facing export and returns <see langword="false"/> when
    /// another writer already claimed the destination. Existing files are never replaced.
    /// </summary>
    public static bool TryWriteNewExportBytes(string path, ReadOnlySpan<byte> contents)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = $"{path}.{Guid.NewGuid():N}{TempSuffix}";
        try
        {
            using (var stream = new FileStream(
                       tempPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 64 * 1024,
                       FileOptions.WriteThrough))
            {
                stream.Write(contents);
                stream.Flush(flushToDisk: true);
            }

            try
            {
                File.Move(tempPath, path);
                return true;
            }
            catch (IOException) when (File.Exists(path))
            {
                // A concurrent quick save won the atomic create. The caller can choose the
                // next suffix without overwriting or re-encoding user data.
                return false;
            }
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    // Only the serialized library writer may wait for a short-lived
    // Windows file lock. Never retry a user export or re-run its approval callback.
    internal static void WriteCaptureIndex(string path, ReadOnlySpan<byte> contents, Action? onRetry = null) =>
        WriteAllBytesCore(path, contents, keepRecoveryBackup: true, retryLibrarySwap: true, onRetry: onRetry);

    // The original journal is private to this save. Its final metadata will replace
    // it before promotion, without leaving a second journal for recovery to find.
    internal static void WritePendingMetadata(string path, ReadOnlySpan<byte> contents, Action? onRetry = null) =>
        WriteAllBytesCore(path, contents, keepRecoveryBackup: false, retryLibrarySwap: true, onRetry: onRetry);

    internal static bool RetryableLibraryError(int hresult) => unchecked((uint)hresult) is
        0x80070020 or 0x80070021 or 0x80070497; // sharing / lock / unable to remove replaced file

    private static bool WriteAllBytesCore(
        string path,
        ReadOnlySpan<byte> contents,
        bool keepRecoveryBackup,
        Func<bool>? canCommit = null,
        bool retryLibrarySwap = false,
        Action? onRetry = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // A unique sibling temp keeps independent saves to the same destination from sharing
        // a writable file. The final replace/move is still atomic and stays on the same volume.
        string tempPath = $"{path}.{Guid.NewGuid():N}{TempSuffix}";
        string backupPath = path + BackupSuffix;

        try
        {
            using (var stream = new FileStream(
                       tempPath,
                       FileMode.Create,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 64 * 1024,
                       FileOptions.WriteThrough))
            {
                stream.Write(contents);
                stream.Flush(flushToDisk: true);
            }

            if (canCommit?.Invoke() == false) return false;
            if (File.Exists(path))
            {
                // ignoreMetadataErrors avoids failing the swap when the destination
                // lives on a volume that cannot carry all of the source's metadata,
                // which happens when the user relocates the data folder to a network
                // or removable drive.
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        File.Replace(tempPath, path, keepRecoveryBackup ? backupPath : null, ignoreMetadataErrors: true);
                        break;
                    }
                    catch (IOException ex) when (retryLibrarySwap && attempt < 3 && RetryableLibraryError(ex.HResult))
                    {
                        // Retry only the atomic swap of the same flushed data. Errors that
                        // may have moved the original (1176/1177) never enter this path.
                        var before = new FileInfo(path);
                        const FileAttributes unsafeTarget = FileAttributes.ReparsePoint | FileAttributes.ReadOnly;
                        if (!before.Exists || (before.Attributes & unsafeTarget) != 0) throw;
                        onRetry?.Invoke();
                        Thread.Sleep(attempt switch { 0 => 5, 1 => 15, _ => 35 });
                        var current = new FileInfo(path);
                        var staged = new FileInfo(tempPath);
                        if (!current.Exists || current.Length != before.Length
                            || current.LastWriteTimeUtc != before.LastWriteTimeUtc
                            || current.CreationTimeUtc != before.CreationTimeUtc
                            || (current.Attributes & unsafeTarget) != 0 || !staged.Exists
                            || (staged.Attributes & unsafeTarget) != 0 || staged.Length != contents.Length
                            || !contents.SequenceEqual(File.ReadAllBytes(tempPath))) throw;
                    }
                }
            }
            else
            {
                File.Move(tempPath, path);
            }
            return true;
        }
        finally
        {
            // A denied destination or failed volume swap must not leave an opaque .tmp beside
            // the user's chosen file. The temp is this write's own sibling, never user content,
            // so cleanup recycles it. Settings recovery still uses the separate .bak path.
            TryDelete(tempPath);
        }
    }

    public static void WriteAllText(string path, string contents) =>
        WriteAllBytes(path, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(contents));

    /// <summary>
    /// Reads <paramref name="path"/>, falling back to the backup produced by a
    /// previous atomic write when the primary file is missing or rejected by
    /// <paramref name="validate"/>.
    /// </summary>
    /// <param name="validate">
    /// Returns <see langword="true"/> when the text is usable. Supplying a real
    /// parse here (rather than a length check) is what makes the fallback
    /// meaningful: a file can exist, be non-empty, and still be corrupt.
    /// </param>
    /// <returns>
    /// The recovered text, or <see langword="null"/> when neither the primary nor
    /// the backup is usable.
    /// </returns>
    public static string? ReadAllTextWithRecovery(string path, Func<string, bool> validate) =>
        ReadAllTextWithRecovery(path, validate, out _);

    /// <param name="fromBackup">
    /// True when the text is the previous generation, which misses everything the last write added.
    /// </param>
    /// <inheritdoc cref="ReadAllTextWithRecovery(string, Func{string, bool})"/>
    public static string? ReadAllTextWithRecovery(string path, Func<string, bool> validate, out bool fromBackup)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(validate);

        fromBackup = false;
        foreach (string candidate in new[] { path, path + BackupSuffix })
        {
            if (!File.Exists(candidate))
            {
                continue;
            }

            string text;
            try
            {
                text = File.ReadAllText(candidate, Encoding.UTF8);
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            bool ok;
            try
            {
                ok = validate(text);
            }
            catch
            {
                ok = false;
            }

            if (ok)
            {
                fromBackup = candidate != path;
                return text;
            }
        }

        return null;
    }

    /// <summary>
    /// Removes any temporary file left behind by an interrupted write.
    /// </summary>
    public static void CleanUpTemp(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        string fullPath = Path.GetFullPath(path);
        TryDelete(fullPath + TempSuffix); // legacy fixed-name temp

        string? directory = Path.GetDirectoryName(fullPath);
        string fileName = Path.GetFileName(fullPath);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            return;
        }

        try
        {
            foreach (string candidate in Directory.EnumerateFiles(
                         directory,
                         fileName + ".*" + TempSuffix,
                         SearchOption.TopDirectoryOnly))
            {
                string candidateName = Path.GetFileName(candidate);
                int prefixLength = fileName.Length + 1;
                int tokenLength = candidateName.Length - prefixLength - TempSuffix.Length;
                if (tokenLength == 32
                    && Guid.TryParseExact(candidateName.Substring(prefixLength, tokenLength), "N", out _))
                {
                    TryDelete(candidate);
                }
            }
        }
        catch (IOException)
        {
            // A locked leftover is harmless and can be retried next startup.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            // Recycle the link itself while preserving its target.
            if (File.Exists(path))
            {
                global::MyCapture.Core.Storage.RecoverableFileRemoval.DeleteFile(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
