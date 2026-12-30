using System.Threading;

namespace MyCapture.App.Capture;

/// <summary>Only the native pixel copy leaves the dispatcher. A cancelled driver call may
/// finish later, but cannot publish a frame, move the pointer or race another screen read.</summary>
internal sealed class ScrollPixelReader
{
    private readonly SemaphoreSlim _slot = new(1, 1);
    private readonly TimeSpan _timeout;

    internal ScrollPixelReader(TimeSpan? timeout = null) => _timeout = timeout ?? TimeSpan.FromSeconds(3);

    internal async Task<T> ReadAsync<T>(Func<T> copy, CancellationToken cancellation, Func<bool>? stillCurrent = null)
    {
        // A previous cancelled capture may still own its native DC. Keep at most one copy
        // in flight for this environment, including if the user immediately tries again.
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        lifetime.CancelAfter(_timeout);
        CancellationToken token = lifetime.Token;
        Task<T>? pending = null;
        bool acquired = false;
        try
        {
            await _slot.WaitAsync(token);
            acquired = true;
            token.ThrowIfCancellationRequested();
            if (stillCurrent is not null && !stillCurrent()) throw new ScrollTargetLostException();
            pending = Task.Run(() =>
            {
                try
                {
                    // Include the wait for a worker in the deadline. A copy that was still
                    // queued when the UI gave up must never start on a later desktop.
                    token.ThrowIfCancellationRequested();
                    return copy();
                }
                finally { _slot.Release(); }
            });
            return await pending.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // WaitAsync can release the UI before a synchronous OS read returns. Observe
            // any late failure. The detached worker owns only its private pixel buffer.
            _ = pending?.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            cancellation.ThrowIfCancellationRequested();
            if (token.IsCancellationRequested) throw new ScrollReadTimeoutException();
            throw;
        }
        finally
        {
            // Once scheduled, only the worker may release this slot, even on timeout.
            if (acquired && pending is null) _slot.Release();
        }
    }
}

internal sealed class ScrollReadTimeoutException : TimeoutException { }
