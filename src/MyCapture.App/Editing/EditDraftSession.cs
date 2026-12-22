using System.Windows.Threading;
using MyCapture.Core.Storage;

namespace MyCapture.App.Editing;

internal sealed record DraftSnapshot(string Kind, string Document, Dictionary<string, string> Metadata,
    IReadOnlyDictionary<string, byte[]> Files);

/// <summary>Only the debounced snapshot runs on the dispatcher; all durable I/O runs off it.</summary>
/// <remarks>
/// The dispatcher never waits for a lock: the revision and the retired flag are atomic fields
/// that the writer reads just before its one atomic publication. A revision whose check passed
/// may still finish publishing after a later edit or a retirement, which changes nothing: one
/// writer runs at a time, so a later revision is published by a later write under a higher
/// number, recovery reads the highest, and retirement waits for the writer before its tombstone.
/// </remarks>
internal sealed class EditDraftSession
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Task, byte> Finishing = new();
    internal static void TrackFinalization(Task task)
    {
        Finishing.TryAdd(task, 0);
        _ = task.ContinueWith(done => { _ = done.Exception; Finishing.TryRemove(done, out _); }, TaskScheduler.Default);
    }
    internal static Task WaitForFinalizationsAsync() => Task.WhenAll(Finishing.Keys.ToArray());
    private readonly EditDraftStore _store;
    private readonly Func<Task<DraftSnapshot?>> _snapshot;
    private readonly Action<Exception> _failed;
    private readonly DispatcherTimer _timer;
    private readonly Dispatcher _dispatcher;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private long _revision;
    private volatile bool _retired;
    private bool _retiredDurably;
    // Guarded by _writer. An interrupted write can leave a directory even if publication failed.
    private bool _mayHaveDraft;
    internal Guid Id { get; }
    internal Task LastWrite { get; private set; } = Task.CompletedTask;
    internal EditDraftSession(EditDraftStore store, Dispatcher dispatcher, Func<Task<DraftSnapshot?>> snapshot,
        Action<Exception> failed, Guid? id = null, long initialRevision = 0)
    {
        _store = store; _snapshot = snapshot; _failed = failed; Id = id ?? Guid.NewGuid();
        _dispatcher = dispatcher;
        _revision = initialRevision;
        _mayHaveDraft = id.HasValue;
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(750) };
        _timer.Tick += (_, _) => { _timer.Stop(); LastWrite = WriteAsync(); };
    }
    internal void Changed()
    {
        if (_retired) return;
        Interlocked.Increment(ref _revision);
        _timer.Stop(); _timer.Start();
    }
    internal async Task FlushAsync(bool protectCurrentState = true)
    {
        _timer.Stop();
        await LastWrite;
        LastWrite = WriteAsync(protectCurrentState);
        await LastWrite;
    }
    private async Task WriteAsync(bool protectCurrentState = true)
    {
        await _writer.WaitAsync();
        try
        {
            if (_retired) return;
            long revision = Interlocked.Read(ref _revision);
            // Exit also flushes untouched editors. Protect recovered and previously
            // written drafts, and captures not yet in the library, even at revision zero.
            if (!protectCurrentState && revision == 0 && !_mayHaveDraft) return;
            DraftSnapshot? snapshot = await _dispatcher.InvokeAsync(_snapshot).Task.Unwrap();
            if (snapshot is null || _retired || revision != Interlocked.Read(ref _revision)) return;
            _mayHaveDraft = true;
            await Task.Run(() => _store.WriteAsync(Id, revision, snapshot.Kind, snapshot.Document,
                snapshot.Metadata, snapshot.Files, () => !_retired && revision == Interlocked.Read(ref _revision)));
        }
        catch (Exception error) { await _dispatcher.InvokeAsync(() => _failed(error)); }
        finally { _writer.Release(); }
    }
    internal async Task<bool> RetireAsync()
    {
        _retired = true;
        _timer.Stop();
        await _writer.WaitAsync();
        // Only after the writer exits can we know whether there is a session to retire.
        // Saving and then closing must not create a second, empty tombstone directory.
        try
        {
            if (!_retiredDurably && _mayHaveDraft) await Task.Run(() => _store.RetireAsync(Id));
            _retiredDurably = true;
            return true;
        }
        catch (Exception error)
        {
            // Once the tombstone is there, the draft is finished and only its files are left for the next
            // start to delete. The save or discard succeeded, so nothing is reported as failed.
            if (_store.IsRetired(Id)) return true;
            await _dispatcher.InvokeAsync(() => _failed(error));
            _retired = false;
            return false;
        }
        finally { _writer.Release(); }
    }
}
