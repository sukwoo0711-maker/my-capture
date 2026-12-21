using System.IO;
using System.Windows.Media.Imaging;
using MyCapture.Core.Queue;
using MyCapture.Platform.Imaging;

namespace MyCapture.App.Gallery;

/// <summary>Bounds path inspection and native image decoding across every gallery request.</summary>
internal sealed class GalleryThumbnailLoader
{
    // A card may become visible after binding has queued its request. Read only this
    // flag on the worker, never WPF state or the live capture record.
    internal sealed class Priority
    {
        internal volatile bool InViewport;
    }

    private sealed record Waiter(Priority? Priority, TaskCompletionSource Ready);
    private static readonly LinkedList<Waiter> Waiting = [];
    private static int _freeSlots = 2;
    private readonly Func<string, int, BitmapSource?> _decode;

    internal GalleryThumbnailLoader(Func<string, int, BitmapSource?>? decode = null) =>
        _decode = decode ?? ImageCodec.TryLoadScaled;

    // Capture only the values GetDirectory needs; never read a live mutable record on a worker.
    // The queue still performs its normal root and reparse-point checks for every request.
    internal static Func<string> CreateQueuePathRequest(CaptureQueue queue, CaptureRecord record)
    {
        Guid id = record.Id;
        string relativeDirectory = record.RelativeDirectory;
        return () => Path.Combine(queue.GetDirectory(new CaptureRecord
        {
            Id = id,
            RelativeDirectory = relativeDirectory,
        }), CaptureFileNames.Thumbnail);
    }

    internal Task<BitmapSource?> LoadAsync(string path, int size, CancellationToken cancellationToken) =>
        LoadAsync(() => path, size, cancellationToken);

    internal async Task<BitmapSource?> LoadAsync(Func<string> resolvePath, int size, CancellationToken cancellationToken,
        Priority? priority = null)
    {
        await AcquireAsync(priority, cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                string path = resolvePath();
                cancellationToken.ThrowIfCancellationRequested();
                BitmapSource? result = _decode(path, size);
                result?.Freeze();
                cancellationToken.ThrowIfCancellationRequested();
                return result;
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { Release(); }
    }

    private static async ValueTask AcquireAsync(Priority? priority, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        LinkedListNode<Waiter> node;
        lock (Waiting)
        {
            if (_freeSlots > 0)
            {
                _freeSlots--;
                return;
            }
            node = Waiting.AddLast(new Waiter(priority, new(TaskCreationOptions.RunContinuationsAsynchronously)));
        }

        using var registration = token.Register(() =>
        {
            lock (Waiting)
            {
                if (node.List is null) return; // Already handed a slot. LoadAsync will release it.
                Waiting.Remove(node);
                node.Value.Ready.TrySetCanceled(token);
            }
        });
        await node.Value.Ready.Task.ConfigureAwait(false);
    }

    private static void Release()
    {
        lock (Waiting)
        {
            if (Waiting.First is not { } next)
            {
                _freeSlots++;
                return;
            }
            // FIFO within each priority. A queued request can move up without cancelling
            // or restarting a path inspection already in progress.
            for (var candidate = next; candidate is not null; candidate = candidate.Next)
            {
                if (candidate.Value.Priority?.InViewport != true) continue;
                next = candidate;
                break;
            }
            Waiting.Remove(next);
            next.Value.Ready.SetResult();
        }
    }
}
