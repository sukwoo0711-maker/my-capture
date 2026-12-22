using System.IO;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using MyCapture.Core.Storage;

namespace MyCapture.Platform.Shell;

public sealed record RecycledPathReceipt(string OriginalPath, string RecycledPath, string Identity,
    string ShellIdList, bool IsDirectory);

/// <summary>
/// One item of a batch move to the Recycle Bin: its receipt, or the exception that the same item
/// would have thrown from <see cref="IRecoverableTrash.RecycleDirectory"/> on its own.
/// </summary>
public sealed record RecycleOutcome(string Path, RecycledPathReceipt? Receipt, Exception? Failure);

public interface IRecoverableTrash
{
    string GetIdentity(string path);
    RecycledPathReceipt RecycleDirectory(string path);
    void RestoreDirectory(RecycledPathReceipt receipt);
    RecycledPathReceipt? FindRecycledDirectory(string originalPath, string identity);

    /// <summary>
    /// Moves several directories to the Recycle Bin: one outcome per path, in order.
    /// <paramref name="progress"/> receives how many items are finished. This default moves them
    /// one at a time; the Windows implementation uses one Shell operation for all of them.
    /// </summary>
    IReadOnlyList<RecycleOutcome> RecycleDirectories(IReadOnlyList<string> paths, Action<int>? progress = null)
    {
        var outcomes = new RecycleOutcome[paths.Count];
        for (int index = 0; index < paths.Count; index++)
        {
            try { outcomes[index] = new RecycleOutcome(paths[index], RecycleDirectory(paths[index]), null); }
            catch (Exception ex) { outcomes[index] = new RecycleOutcome(paths[index], null, ex); }
            progress?.Invoke(index + 1);
        }
        return outcomes;
    }

    /// <summary>
    /// Restores several recorded items: per receipt, in order, the exception that kept it in the
    /// Recycle Bin, or null once it is back. This default restores them one at a time; the Windows
    /// implementation uses one Recycle Bin restore for all of them.
    /// </summary>
    IReadOnlyList<Exception?> RestoreDirectories(IReadOnlyList<RecycledPathReceipt> receipts)
    {
        var failures = new Exception?[receipts.Count];
        for (int index = 0; index < receipts.Count; index++)
        {
            try { RestoreDirectory(receipts[index]); }
            catch (Exception ex) { failures[index] = ex; }
        }
        return failures;
    }
}

/// <summary>
/// Windows Shell recycling for captures that leave the library, deleted by the user or cleaned up
/// automatically, with no permanent-delete fallback and identity-bound restoration. App-owned
/// files never come here.
/// </summary>
public sealed class WindowsRecycleBin : IRecoverableTrash
{
    private static readonly object ShellGate = new();
    [ThreadStatic] private static bool _insideShellThread;

    /// <summary>
    /// FOFX_RECYCLEONDELETE | FOFX_EARLYFAILURE | FOF_NOERRORUI | FOF_NOCONFIRMATION | FOF_SILENT.
    /// FOF_WANTNUKEWARNING is deliberately absent: it shows an ownerless "permanently delete?"
    /// prompt that can block the caller. With it absent, NOCONFIRMATION would silently delete an
    /// item that cannot be recycled, so <see cref="PreDeleteDecision"/> cancels that delete.
    /// </summary>
    internal const uint RecycleFlags = 0x00080000 | 0x00100000 | 0x00000400 | 0x00000010 | 0x00000004;

    /// <summary>TSF_DELETE_RECYCLE_IF_POSSIBLE: the Shell will recycle, not destroy, this item.</summary>
    internal const uint RecycleIfPossible = 0x00000080;

    /// <summary>HRESULT_FROM_WIN32(ERROR_CANCELLED).</summary>
    internal const int Cancelled = unchecked((int)0x800704C7);

    internal Action<string>? DiagnosticStageForTest { get; set; }

    /// <summary>
    /// IFileOperationProgressSink.PreDeleteItem result: allow only a delete the Shell will
    /// recycle. Anything else (bin turned off, removable or network volume, item larger than
    /// the bin) is cancelled, so nothing is destroyed and no prompt appears.
    /// </summary>
    internal static int PreDeleteDecision(uint flags) => (flags & RecycleIfPossible) != 0 ? 0 : Cancelled;

    public string GetIdentity(string path)
    {
        path = ValidatePath(path);
        using SafeFileHandle handle = CreateFileW(path, 0, 7, 0, 3, 0x02200000, 0);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out FileInformation info))
            throw new IOException("Could not verify the filesystem identity.", Marshal.GetExceptionForHR(Marshal.GetHRForLastWin32Error()));
        if ((info.Attributes & (uint)FileAttributes.ReparsePoint) != 0)
            throw new IOException("Recycle operations cannot follow filesystem links.");
        return $"{info.VolumeSerial:X8}:{info.IndexHigh:X8}{info.IndexLow:X8}";
    }

    public RecycledPathReceipt RecycleDirectory(string path) => Recycle(path, true);
    public RecycledPathReceipt RecycleFile(string path) => Recycle(path, false);
    public void RestoreDirectory(RecycledPathReceipt receipt) => Restore(receipt);
    public void RestoreFile(RecycledPathReceipt receipt) => Restore(receipt);

    private const string RecycleBinFolder = "::{645FF040-5081-101B-9F08-00AA002F954E}";

    /// <summary>
    /// Moves the directories to the Recycle Bin in one Shell operation. Every Shell operation costs
    /// the Recycle Bin about 0.2 s before its first item, so a hundred captures took over 20 s one at
    /// a time and take a few seconds together. Each item is checked before and after exactly as
    /// <see cref="RecycleDirectory"/> checks it. The Shell stops at the first item that fails or is
    /// refused, so any item the operation did not confirm is then tried alone: every outcome is the
    /// one the item would have had by itself.
    /// </summary>
    public IReadOnlyList<RecycleOutcome> RecycleDirectories(IReadOnlyList<string> paths, Action<int>? progress = null)
    {
        var outcomes = new RecycleOutcome[paths.Count];
        int finished = 0, reported = 0;
        void Report(int count)
        {
            count = Math.Min(count, paths.Count);
            if (count <= reported) return;
            reported = count;
            progress?.Invoke(count);
        }
        void Finish(int index, RecycledPathReceipt? receipt, Exception? failure)
        {
            outcomes[index] = new RecycleOutcome(paths[index], receipt, failure);
            Report(++finished);
        }

        var queued = new List<(int Index, string Path, string Identity)>(paths.Count);
        for (int index = 0; index < paths.Count; index++)
        {
            try
            {
                string path = ValidatePath(paths[index]);
                if (!Directory.Exists(path)) throw new IOException("The recycle target does not exist.");
                RejectLinks(path, true);
                queued.Add((index, path, GetIdentity(path)));
            }
            catch (Exception ex) { Finish(index, null, ex); }
        }

        if (queued.Count == 1)
        {
            (int index, string path, _) = queued[0];
            try { Finish(index, Recycle(path, true), null); }
            catch (Exception ex) { Finish(index, null, ex); }
            return outcomes;
        }

        ProgressSink?[] sinks;
        int before = finished, processed = 0;
        try { sinks = queued.Count == 0 ? [] : OnSta(() => DeleteTogether(queued, () => Report(before + ++processed))); }
        catch (Exception) { sinks = new ProgressSink?[queued.Count]; } // nothing confirmed: each is tried alone

        for (int item = 0; item < queued.Count; item++)
        {
            (int index, string path, string identity) = queued[item];
            ProgressSink? sink = sinks[item];
            if (sink?.RefusedPermanentDelete == true)
            {
                Finish(index, null, new RecycleBinUnavailableException());
                continue;
            }

            if (sink is { Result: >= 0, RecycledPath: { } recycled, IdList: { } idList })
            {
                try
                {
                    if (Exists(path) || !Exists(recycled) || GetIdentity(recycled) != identity)
                        throw new IOException("The Recycle Bin item did not match the original filesystem object.");
                    Finish(index, new RecycledPathReceipt(path, recycled, identity, idList, true), null);
                }
                catch (Exception ex) { Finish(index, null, ex); }
                continue;
            }

            // Not confirmed. An item the operation stopped before is still in place and moves alone;
            // an original that left without a confirmation is reported the way one move reports it.
            if (Directory.Exists(path))
            {
                try { Finish(index, Recycle(path, true), null); }
                catch (Exception ex) { Finish(index, null, ex); }
            }
            else
            {
                Finish(index, null, new IOException("The Shell did not confirm a recoverable Recycle Bin move."));
            }
        }

        return outcomes;
    }

    /// <summary>Queues every item on one operation and performs it; the sinks say what it confirmed.</summary>
    private ProgressSink?[] DeleteTogether(IReadOnlyList<(int Index, string Path, string Identity)> queued, Action processed)
    {
        IFileOperation? operation = null;
        var items = new IShellItem?[queued.Count];
        var sinks = new ProgressSink?[queued.Count];
        try
        {
            operation = (IFileOperation)new FileOperation();
            operation.SetOperationFlags(RecycleFlags);
            for (int item = 0; item < queued.Count; item++)
            {
                try
                {
                    items[item] = ItemFromPath(queued[item].Path);
                    var sink = new ProgressSink(deleted: processed);
                    operation.DeleteItem(items[item]!, sink);
                    sinks[item] = sink;
                }
                catch (Exception) { } // not queued: tried alone after the operation
            }

            DiagnosticStageForTest?.Invoke("recycle-batch:queued");
            // A refused or failing item stops the operation; the items after it stay where they are.
            try { operation.PerformOperations(); }
            catch (COMException) { }
            DiagnosticStageForTest?.Invoke("recycle-batch:performed");
            return sinks;
        }
        finally
        {
            foreach (IShellItem? item in items) Release(item);
            Release(operation);
        }
    }

    /// <summary>
    /// Restores the recorded items with one Recycle Bin restore, as Explorer restores a selection,
    /// instead of one Shell restore per item (about a second each). Each item is checked before and
    /// after exactly as <see cref="RestoreDirectory"/> checks it, nothing is ever overwritten, and an
    /// item the batch did not bring back is then tried alone.
    /// </summary>
    public IReadOnlyList<Exception?> RestoreDirectories(IReadOnlyList<RecycledPathReceipt> receipts)
    {
        var failures = new Exception?[receipts.Count];
        var queued = new List<(int Index, RecycledPathReceipt Receipt, string Original)>(receipts.Count);
        for (int index = 0; index < receipts.Count; index++)
        {
            try
            {
                RecycledPathReceipt receipt = receipts[index];
                string original = ValidatePath(receipt.OriginalPath);
                if (Exists(original)) throw new IOException("The original location is occupied; nothing was overwritten.");
                if (!Exists(receipt.RecycledPath) || GetIdentity(receipt.RecycledPath) != receipt.Identity)
                    throw new IOException("The recorded Recycle Bin item is no longer available.");
                string parent = Path.GetDirectoryName(original)!;
                ValidatePath(parent);
                Directory.CreateDirectory(parent);
                queued.Add((index, receipt, original));
            }
            catch (Exception ex) { failures[index] = ex; }
        }

        if (queued.Count > 1)
        {
            try { OnSta(() => RestoreTogether(queued)); }
            catch (Exception) { } // each item still in the Recycle Bin is tried alone below
        }

        foreach ((int index, RecycledPathReceipt receipt, string original) in queued)
        {
            try
            {
                if (queued.Count > 1 && Exists(original) && !Exists(receipt.RecycledPath))
                {
                    if (GetIdentity(original) != receipt.Identity)
                        throw new IOException("The Shell could not restore the exact recorded item.");
                    continue;
                }

                Restore(receipt);
            }
            catch (Exception ex) { failures[index] = ex; }
        }

        return failures;
    }

    /// <summary>Invokes the Recycle Bin's own restore once for every exactly matching item.</summary>
    private bool RestoreTogether(IReadOnlyList<(int Index, RecycledPathReceipt Receipt, string Original)> queued)
    {
        IShellFolder? desktop = null, folder = null;
        IContextMenu? context = null;
        nint menu = 0, root = 0, childArray = 0;
        var children = new List<nint>(queued.Count);
        var originals = new List<string>(queued.Count);
        try
        {
            DiagnosticStageForTest?.Invoke("restore-batch:namespace-lookup-start");
            Marshal.ThrowExceptionForHR(SHGetDesktopFolder(out desktop));
            uint eaten = 0, attributes = 0;
            desktop.ParseDisplayName(0, 0, RecycleBinFolder, ref eaten, out root, ref attributes);
            Guid folderId = typeof(IShellFolder).GUID;
            desktop.BindToObject(root, 0, ref folderId, out folder);
            Guid itemId = typeof(IShellItem).GUID;
            foreach ((_, RecycledPathReceipt receipt, string original) in queued)
            {
                nint child = 0;
                IShellItem? item = null;
                try
                {
                    eaten = 0;
                    attributes = 0;
                    folder.ParseDisplayName(0, 0, receipt.RecycledPath, ref eaten, out child, ref attributes);
                    Marshal.ThrowExceptionForHR(SHCreateItemWithParent(root, folder, child, ref itemId, out item));
                    // Only the exact recorded item joins; anything else is left to the single restore.
                    if (!string.Equals(GetPath(item), receipt.RecycledPath, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(ReadDeletedOriginalPath(receipt.RecycledPath), original, StringComparison.OrdinalIgnoreCase))
                        continue;
                    children.Add(child);
                    originals.Add(original);
                    child = 0;
                }
                catch (Exception) { }
                finally
                {
                    Release(item);
                    if (child != 0) Marshal.FreeCoTaskMem(child);
                }
            }

            if (children.Count == 0) return false;
            DiagnosticStageForTest?.Invoke("restore-batch:namespace-lookup-end");
            Guid contextId = typeof(IContextMenu).GUID;
            childArray = Marshal.AllocHGlobal(nint.Size * children.Count);
            for (int index = 0; index < children.Count; index++) Marshal.WriteIntPtr(childArray, index * nint.Size, children[index]);
            folder.GetUIObjectOf(0, (uint)children.Count, childArray, ref contextId, 0, out nint pointer);
            try { context = (IContextMenu)Marshal.GetObjectForIUnknown(pointer); }
            finally { Marshal.Release(pointer); }
            menu = CreatePopupMenu();
            Marshal.ThrowExceptionForHR(context.QueryContextMenu(menu, 0, 1, 0x7FFF, 1));
            // A location taken since the check sends every item to the single restore, which refuses it.
            if (originals.Any(Exists)) return false;
            var command = new InvokeCommandInfo
            {
                Size = Marshal.SizeOf<InvokeCommandInfo>(), Mask = 0x00000400 | 0x00000100,
                Verb = "undelete", Show = 0,
            };
            DiagnosticStageForTest?.Invoke("restore-batch:undelete-start");
            Marshal.ThrowExceptionForHR(context.InvokeCommand(ref command));
            DiagnosticStageForTest?.Invoke("restore-batch:undelete-end");
            return true;
        }
        finally
        {
            if (menu != 0) DestroyMenu(menu);
            Release(context); Release(folder); Release(desktop);
            if (childArray != 0) Marshal.FreeHGlobal(childArray);
            foreach (nint child in children) Marshal.FreeCoTaskMem(child);
            if (root != 0) Marshal.FreeCoTaskMem(root);
        }
    }

    private RecycledPathReceipt Recycle(string path, bool directory)
    {
        path = ValidatePath(path);
        if (directory ? !Directory.Exists(path) : !File.Exists(path)) throw new IOException("The recycle target does not exist.");
        RejectLinks(path, directory);
        string identity = GetIdentity(path);
        return OnSta(() =>
        {
            IFileOperation? operation = null;
            IShellItem? item = null;
            try
            {
                operation = (IFileOperation)new FileOperation();
                operation.SetOperationFlags(RecycleFlags);
                DiagnosticStageForTest?.Invoke("recycle:queued");
                item = ItemFromPath(path);
                var sink = new ProgressSink();
                operation.DeleteItem(item, sink);
                try { operation.PerformOperations(); }
                catch (COMException error) when (sink.RefusedPermanentDelete)
                {
                    throw new RecycleBinUnavailableException(
                        "Windows cannot move this item to the Recycle Bin; it was left in place.", error);
                }
                DiagnosticStageForTest?.Invoke("recycle:performed");
                operation.GetAnyOperationsAborted(out bool aborted);
                if (sink.RefusedPermanentDelete) throw new RecycleBinUnavailableException();
                if (aborted || sink.Result < 0 || sink.RecycledPath is null || sink.IdList is null)
                    throw new IOException("The Shell did not confirm a recoverable Recycle Bin move.");
                var receipt = new RecycledPathReceipt(path, sink.RecycledPath, identity, sink.IdList, directory);
                if (Exists(path) || !Exists(receipt.RecycledPath) || GetIdentity(receipt.RecycledPath) != identity)
                    throw new IOException("The Recycle Bin item did not match the original filesystem object.");
                return receipt;
            }
            finally
            {
                Release(item);
                Release(operation);
            }
        });
    }

    private void Restore(RecycledPathReceipt receipt)
    {
        string original = ValidatePath(receipt.OriginalPath);
        if (Exists(original)) throw new IOException("The original location is occupied; nothing was overwritten.");
        if (!Exists(receipt.RecycledPath) || GetIdentity(receipt.RecycledPath) != receipt.Identity)
            throw new IOException("The recorded Recycle Bin item is no longer available.");
        string parent = Path.GetDirectoryName(original)!;
        ValidatePath(parent);
        Directory.CreateDirectory(parent);
        OnSta(() =>
        {
            IShellItem? item = null;
            IShellFolder? desktop = null, folder = null;
            IContextMenu? context = null;
            nint menu = 0, root = 0, child = 0, childArray = 0;
            try
            {
                // The delete callback can return a filesystem PIDL, whose MoveItem moves
                // only $R content and leaves $I metadata behind. Resolve the exact item in
                // the Recycle Bin namespace and invoke its canonical restore operation.
                DiagnosticStageForTest?.Invoke("restore:namespace-lookup-start");
                Marshal.ThrowExceptionForHR(SHGetDesktopFolder(out desktop));
                uint eaten = 0, attributes = 0;
                desktop.ParseDisplayName(0, 0, "::{645FF040-5081-101B-9F08-00AA002F954E}", ref eaten, out root, ref attributes);
                Guid folderId = typeof(IShellFolder).GUID;
                desktop.BindToObject(root, 0, ref folderId, out folder);
                folder.ParseDisplayName(0, 0, receipt.RecycledPath, ref eaten, out child, ref attributes);
                Guid itemId = typeof(IShellItem).GUID;
                Marshal.ThrowExceptionForHR(SHCreateItemWithParent(root, folder, child, ref itemId, out item));
                if (!string.Equals(GetPath(item), receipt.RecycledPath, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(ReadDeletedOriginalPath(receipt.RecycledPath), original, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The exact Shell Recycle Bin identity did not match.");
                DiagnosticStageForTest?.Invoke("restore:namespace-lookup-end");
                Guid contextId = typeof(IContextMenu).GUID;
                childArray = Marshal.AllocHGlobal(nint.Size);
                Marshal.WriteIntPtr(childArray, child);
                folder.GetUIObjectOf(0, 1, childArray, ref contextId, 0, out nint pointer);
                DiagnosticStageForTest?.Invoke("restore:context-bound");
                try { context = (IContextMenu)Marshal.GetObjectForIUnknown(pointer); }
                finally { Marshal.Release(pointer); }
                menu = CreatePopupMenu();
                Marshal.ThrowExceptionForHR(context.QueryContextMenu(menu, 0, 1, 0x7FFF, 1));
                DiagnosticStageForTest?.Invoke("restore:context-menu-ready");
                if (Exists(original)) throw new IOException("The original location became occupied; nothing was overwritten.");
                var command = new InvokeCommandInfo
                {
                    Size = Marshal.SizeOf<InvokeCommandInfo>(), Mask = 0x00000400 | 0x00000100,
                    Verb = "undelete", Show = 0,
                };
                DiagnosticStageForTest?.Invoke("restore:undelete-start");
                Marshal.ThrowExceptionForHR(context.InvokeCommand(ref command));
                DiagnosticStageForTest?.Invoke("restore:undelete-end");
                // Explorer's own canonical restore can retain $I metadata after the $R
                // payload disappears. The restored exact object and unavailable payload
                // define completion; metadata is never manually removed here.
                if (!Exists(original) || GetIdentity(original) != receipt.Identity || Exists(receipt.RecycledPath))
                    throw new IOException("The Shell could not restore the exact recorded item.");
                if (DiagnosticStageForTest is not null)
                {
                    try
                    {
                        item.GetAttributes(0x61000000, out _); // SFGAO_VALIDATE + FILESYSTEM + FOLDER
                        DiagnosticStageForTest("restore:namespace-availability-unconfirmed");
                    }
                    catch (COMException)
                    {
                        DiagnosticStageForTest("restore:namespace-unavailable");
                    }
                }
                return true;
            }
            finally
            {
                if (menu != 0) DestroyMenu(menu);
                Release(context); Release(item); Release(folder); Release(desktop);
                if (childArray != 0) Marshal.FreeHGlobal(childArray);
                if (child != 0) Marshal.FreeCoTaskMem(child);
                if (root != 0) Marshal.FreeCoTaskMem(root);
            }
        });
    }

    public RecycledPathReceipt? FindRecycledDirectory(string originalPath, string identity)
        => FindRecycledPath(originalPath, identity, true);

    private RecycledPathReceipt? FindRecycledPath(string originalPath, string identity, bool directory, string? recycledPath = null)
    {
        originalPath = ValidatePath(originalPath);
        return OnSta(() =>
        {
            IShellFolder? desktop = null, folder = null;
            IEnumIdList? items = null;
            nint root = 0;
            try
            {
                Marshal.ThrowExceptionForHR(SHGetDesktopFolder(out desktop));
                uint eaten = 0, attributes = 0;
                desktop.ParseDisplayName(0, 0, "::{645FF040-5081-101B-9F08-00AA002F954E}", ref eaten, out root, ref attributes);
                Guid folderId = typeof(IShellFolder).GUID;
                desktop.BindToObject(root, 0, ref folderId, out folder);
                folder.EnumObjects(0, 0x20 | 0x40 | 0x80, out items);
                DiagnosticStageForTest?.Invoke("lookup:recyclebin-enumerator-ready");
                if (items is null) return null;
                var budget = Stopwatch.StartNew();
                while (items.Next(1, out nint child, out uint fetched) == 0 && fetched == 1)
                {
                    IShellItem? candidate = null;
                    try
                    {
                        if (budget.Elapsed > TimeSpan.FromSeconds(5))
                            throw new TimeoutException("Recycle Bin lookup exceeded its bounded recovery budget.");
                        Guid itemId = typeof(IShellItem).GUID;
                        Marshal.ThrowExceptionForHR(SHCreateItemWithParent(root, folder, child, ref itemId, out candidate));
                        string path = GetPath(candidate);
                        if (recycledPath is not null && !string.Equals(path, recycledPath, StringComparison.OrdinalIgnoreCase)) continue;
                        if (!string.Equals(ReadDeletedOriginalPath(path), originalPath, StringComparison.OrdinalIgnoreCase)) continue;
                        if ((directory ? !Directory.Exists(path) : !File.Exists(path)) || GetIdentity(path) != identity) continue;
                        DiagnosticStageForTest?.Invoke("lookup:exact-child-identity-matched");
                        return new RecycledPathReceipt(originalPath, path, identity, GetIdList(candidate), directory);
                    }
                    catch (Exception ex) when (ex is IOException or COMException) { }
                    finally { Release(candidate); Marshal.FreeCoTaskMem(child); }
                }
                return null;
            }
            finally { Release(items); Release(folder); Release(desktop); if (root != 0) Marshal.FreeCoTaskMem(root); }
        });
    }

    // Read-only validation of Windows' v1/v2 Recycle Bin identity metadata. Never edit
    // or delete $I/$R files; only the namespace's restore operation may consume them.
    private static string ReadDeletedOriginalPath(string recycledPath)
    {
        string name = Path.GetFileName(recycledPath);
        if (!name.StartsWith("$R", StringComparison.Ordinal)) return "";
        string metadata = Path.Combine(Path.GetDirectoryName(recycledPath)!, "$I" + name[2..]);
        using var reader = new BinaryReader(File.OpenRead(metadata), System.Text.Encoding.Unicode);
        long version = reader.ReadInt64();
        _ = reader.ReadInt64(); // original byte count
        _ = reader.ReadInt64(); // deletion FILETIME
        int characters = version switch { 1 => 260, 2 => reader.ReadInt32(), _ => 0 };
        if (characters is < 1 or > 32768) throw new IOException("Unknown Recycle Bin metadata format.");
        return new string(reader.ReadChars(characters)).TrimEnd('\0');
    }

    private static string ValidatePath(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new IOException("A fully qualified filesystem path is required.");
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (path == Path.GetPathRoot(path)) throw new IOException("A volume root cannot be recycled.");
        for (DirectoryInfo? parent = Directory.GetParent(path); parent is not null; parent = parent.Parent)
            if (parent.Exists && (parent.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Recycle operations cannot traverse linked ancestors.");
        return path;
    }

    private static void RejectLinks(string path, bool directory)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked content cannot be recycled.");
        if (!directory) return;
        foreach (string child in Directory.EnumerateFileSystemEntries(path)) RejectLinks(child, Directory.Exists(child));
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);
    internal static T RunShellOperation<T>(Func<T> run)
    {
        try { return run(); }
        catch (COMException error)
        {
            // Shell failures (including locked targets) are filesystem operation failures.
            // Keep the native HRESULT/cause for diagnostics while callers retain their
            // existing IOException-based preservation and recovery-journal contract.
            throw new IOException("The Windows Shell could not complete the recoverable filesystem operation.", error);
        }
    }

    private static T OnSta<T>(Func<T> run)
    {
        if (_insideShellThread) return RunShellOperation(run);
        lock (ShellGate)
        {
            T result = default!;
            ExceptionDispatchInfo? failure = null;
            var thread = new Thread(() =>
            {
                _insideShellThread = true;
                try { result = RunShellOperation(run); } catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
                finally { _insideShellThread = false; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start(); thread.Join();
            failure?.Throw();
            return result;
        }
    }

    private static IShellItem ItemFromPath(string path)
    {
        Guid id = typeof(IShellItem).GUID;
        Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, 0, ref id, out IShellItem item));
        return item;
    }
    private static IShellItem ItemFromIdList(string encoded)
    {
        byte[] bytes = Convert.FromBase64String(encoded);
        nint list = Marshal.AllocCoTaskMem(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, list, bytes.Length);
            Guid id = typeof(IShellItem).GUID;
            Marshal.ThrowExceptionForHR(SHCreateItemFromIDList(list, ref id, out IShellItem item));
            return item;
        }
        finally { Marshal.FreeCoTaskMem(list); }
    }
    private static string GetIdList(object item)
    {
        Marshal.ThrowExceptionForHR(SHGetIDListFromObject(item, out nint list));
        try
        {
            int size = checked((int)ILGetSize(list));
            var bytes = new byte[size]; Marshal.Copy(list, bytes, 0, size);
            return Convert.ToBase64String(bytes);
        }
        finally { Marshal.FreeCoTaskMem(list); }
    }
    private static string GetPath(IShellItem item)
    {
        item.GetDisplayName(0x80058000, out nint name);
        try { return Marshal.PtrToStringUni(name) ?? throw new IOException("Missing recycled filesystem path."); }
        finally { Marshal.FreeCoTaskMem(name); }
    }
    private static void Release(object? value) { if (value is not null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value); }

    /// <param name="restoreTarget">A restore's original location, which a move must never overwrite.</param>
    /// <param name="deleted">Told when the Shell has finished with this sink's item (moved or not).</param>
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class ProgressSink(string? restoreTarget = null, Action? deleted = null) : IFileOperationProgressSink
    {
        public int Result { get; private set; } = unchecked((int)0x80004005);
        public string? RecycledPath { get; private set; }
        public string? IdList { get; private set; }
        public int StartOperations() => 0;
        public int FinishOperations(int result) => 0;
        public int PreRenameItem(uint flags, IShellItem item, string name) => 0;
        public int PostRenameItem(uint flags, IShellItem item, string name, int result, IShellItem? created) => 0;
        public int PreMoveItem(uint flags, IShellItem item, IShellItem destination, string name)
            => restoreTarget is not null && (Exists(restoreTarget) || (flags & 4) != 0) ? unchecked((int)0x80070050) : 0;
        public int PostMoveItem(uint flags, IShellItem item, IShellItem destination, string name, int result, IShellItem? created)
            { Result = result; return 0; }
        public int PreCopyItem(uint flags, IShellItem item, IShellItem destination, string name) => 0;
        public int PostCopyItem(uint flags, IShellItem item, IShellItem destination, string name, int result, IShellItem? created) => 0;
        public bool RefusedPermanentDelete { get; private set; }
        public int PreDeleteItem(uint flags, IShellItem item)
        {
            int decision = PreDeleteDecision(flags);
            if (decision != 0) RefusedPermanentDelete = true;
            return decision;
        }
        public int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? created)
        {
            Result = result;
            if (result >= 0 && created is not null)
            {
                try { RecycledPath = GetPath(created); IdList = GetIdList(created); }
                catch (Exception) { Result = unchecked((int)0x80004005); }
            }
            try { deleted?.Invoke(); }
            catch (Exception) { } // progress is advisory and never reaches the Shell
            return 0;
        }
        public int PreNewItem(uint flags, IShellItem destination, string name) => 0;
        public int PostNewItem(uint flags, IShellItem destination, string name, string template, uint attributes, int result, IShellItem? created) => 0;
        public int UpdateProgress(uint total, uint done) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);
    [StructLayout(LayoutKind.Sequential)] private struct FileInformation
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh, VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHCreateItemFromParsingName(string path, nint context, ref Guid id, [MarshalAs(UnmanagedType.Interface)] out IShellItem item);
    [DllImport("shell32.dll")] private static extern int SHCreateItemFromIDList(nint list, ref Guid id, [MarshalAs(UnmanagedType.Interface)] out IShellItem item);
    [DllImport("shell32.dll")] private static extern int SHGetIDListFromObject([MarshalAs(UnmanagedType.IUnknown)] object item, out nint list);
    [DllImport("shell32.dll")] private static extern uint ILGetSize(nint list);
    [DllImport("shell32.dll")] private static extern int SHGetDesktopFolder(out IShellFolder folder);
    [DllImport("shell32.dll")] private static extern int SHCreateItemWithParent(nint parentList, IShellFolder parent, nint child, ref Guid id, out IShellItem item);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyMenu(nint menu);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct InvokeCommandInfo
    {
        public int Size; public uint Mask; public nint Owner;
        [MarshalAs(UnmanagedType.LPStr)] public string Verb;
        [MarshalAs(UnmanagedType.LPStr)] public string? Parameters;
        [MarshalAs(UnmanagedType.LPStr)] public string? Directory;
        public int Show; public uint Hotkey; public nint Icon;
    }
    [ComImport, Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(nint menu, uint index, uint first, uint last, uint flags);
        [PreserveSig] int InvokeCommand(ref InvokeCommandInfo command);
        [PreserveSig] int GetCommandString(nuint command, uint flags, nint reserved, nint name, uint count);
    }
    [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellFolder
    {
        void ParseDisplayName(nint owner, nint context, [MarshalAs(UnmanagedType.LPWStr)] string name, ref uint eaten, out nint list, ref uint attributes);
        void EnumObjects(nint owner, uint flags, out IEnumIdList? items);
        void BindToObject(nint list, nint context, ref Guid id, out IShellFolder folder);
        void BindToStorage(nint list, nint context, ref Guid id, out nint storage);
        [PreserveSig] int CompareIds(nint parameter, nint first, nint second);
        void CreateViewObject(nint owner, ref Guid id, out nint view);
        void GetAttributesOf(uint count, nint lists, ref uint attributes);
        void GetUIObjectOf(nint owner, uint count, nint lists, ref Guid id, nint reserved, out nint value);
    }
    [ComImport, Guid("000214F2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumIdList
    {
        [PreserveSig] int Next(uint count, out nint list, out uint fetched);
        [PreserveSig] int Skip(uint count);
        void Reset(); void Clone(out IEnumIdList copy);
    }
    [ComImport, Guid("3AD05575-8857-4850-9277-11B85BDB8E09")] private class FileOperation { }
    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(nint context, ref Guid handler, ref Guid id, out nint result);
        void GetParent(out IShellItem parent);
        void GetDisplayName(uint kind, out nint name);
        void GetAttributes(uint mask, out uint attributes);
        void Compare(IShellItem item, uint hint, out int order);
    }
    [ComVisible(true), Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int result);
        [PreserveSig] int PreRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int PostRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, int result, IShellItem? created);
        [PreserveSig] int PreMoveItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int PostMoveItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, int result, IShellItem? created);
        [PreserveSig] int PreCopyItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int PostCopyItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, int result, IShellItem? created);
        [PreserveSig] int PreDeleteItem(uint flags, IShellItem item);
        [PreserveSig] int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? created);
        [PreserveSig] int PreNewItem(uint flags, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int PostNewItem(uint flags, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string template, uint attributes, int result, IShellItem? created);
        [PreserveSig] int UpdateProgress(uint total, uint done);
        [PreserveSig] int ResetTimer(); [PreserveSig] int PauseTimer(); [PreserveSig] int ResumeTimer();
    }
    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        void Advise(nint sink, out uint cookie); void Unadvise(uint cookie); void SetOperationFlags(uint flags);
        void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message); void SetProgressDialog(nint dialog); void SetProperties(nint changes); void SetOwnerWindow(nint owner);
        void ApplyPropertiesToItem(IShellItem item); void ApplyPropertiesToItems(nint items);
        void RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, nint sink); void RenameItems(nint items, [MarshalAs(UnmanagedType.LPWStr)] string name);
        void MoveItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, IFileOperationProgressSink sink); void MoveItems(nint items, IShellItem destination);
        void CopyItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, nint sink); void CopyItems(nint items, IShellItem destination);
        void DeleteItem(IShellItem item, IFileOperationProgressSink sink); void DeleteItems(nint items);
        void NewItem(IShellItem destination, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string template, nint sink);
        void PerformOperations(); void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
}
