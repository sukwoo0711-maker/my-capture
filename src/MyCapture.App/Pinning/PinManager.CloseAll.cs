using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using MyCapture.Core.Pin;

namespace MyCapture.App.Pinning;

/// <summary>"Close all" of a pin's menu: the pins leave with one command and come back with one.</summary>
internal sealed partial class PinManager
{
    // Set while the pins of one "Close all" leave; their history entries share it.
    private ClosedTogether? _closingTogether;
    // The reopening of such pins that is still under way.
    private Task<PinWindow?>? _reopeningTogether;

    /// <summary>The user closed every pin at once; the number of pins closed.</summary>
    internal event Action<int>? AllPinsClosed;

    /// <summary>
    /// Closes every open pin for the user, shown or hidden, as one closing: <see cref="RestoreLastClosedAsync"/> brings
    /// them all back, however many the history keeps. <see cref="CloseAll()"/> closes them one by one and says nothing.
    /// </summary>
    private void CloseAllTogether()
    {
        Prune();
        int count = _pins.Count;
        _closingTogether = new ClosedTogether(count);
        try { CloseAll(); }
        finally { _closingTogether = null; }
        AllPinsClosed?.Invoke(count);
    }

    /// <summary>
    /// Reopens what the newest closing left when that is more than one pin. A second press while they are coming back
    /// asks for the same pins, so it gets the same answer instead of an older pin.
    /// </summary>
    private Task<PinWindow?>? ReopenClosedTogether()
    {
        if (_reopeningTogether is not null) return _reopeningTogether;
        IReadOnlyList<EncodedClosedPin> closed = _closed.PeekNewest();
        return closed.Count > 1 ? _reopeningTogether = ReopenTogetherAsync(closed) : null;
    }

    // Bottom to top, each in a dispatcher turn of its own, so input is answered between them.
    private async Task<PinWindow?> ReopenTogetherAsync(IReadOnlyList<EncodedClosedPin> bottomToTop)
    {
        int generation = _restoreGeneration;
        _pendingRestores++;
        var total = Stopwatch.StartNew();
        await _restoreGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var reopened = new List<PinWindow>(bottomToTop.Count);
            ExceptionDispatchInfo? failure = null;
            foreach (EncodedClosedPin closed in bottomToTop)
            {
                try
                {
                    // A pin leaves the history only as it opens, so closing every pin again in the meantime loses none.
                    PinWindow? pin = await ReopenAsync(closed, () => generation == _restoreGeneration && _closed.Remove(closed),
                        activate: false, total).ConfigureAwait(false);
                    if (pin is not null) reopened.Add(pin);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    // The others still come back, and the next press does not try this one again.
                    _log.LogWarning(error, "Could not reopen a closed pin");
                    failure ??= ExceptionDispatchInfo.Capture(error);
                    await _dispatcher.InvokeAsync(() => _closed.Remove(closed));
                }
            }

            PinWindow? top = await _dispatcher.InvokeAsync(() =>
            {
                reopened.RemoveAll(pin => pin.IsClosed);
                if (reopened.Count == 0) return null;
                if (ActivatePinForTest is { } activatePin) activatePin(reopened[^1]);
                else reopened[^1].ActivatePin();
                RestackSessionPins(reopened);
                return reopened[^1];
            });
            failure?.Throw();
            return top;
        }
        finally
        {
            _restoreGate.Release();
            await _dispatcher.InvokeAsync(() =>
            {
                _reopeningTogether = null;
                _pendingRestores--;
                if (_pendingRestores == 0 && _pendingEncodes == 0) BackgroundWorkEnded?.Invoke();
            });
        }
    }

    /// <summary>Decodes a closed pin in the background, then reopens it in a dispatcher turn of its own.</summary>
    /// <param name="wanted">Asked in that turn; false leaves the pin closed.</param>
    private async Task<PinWindow?> ReopenAsync(EncodedClosedPin closed, Func<bool> wanted, bool activate, Stopwatch total)
    {
        EncodedPinContent encoded = await closed.Content.ConfigureAwait(false);
        var decode = Stopwatch.StartNew();
        PinContent content = await Task.Run(() => DecodeClosedForTest?.Invoke(encoded) ?? encoded.Decode()).ConfigureAwait(false);
        decode.Stop();
        return await _dispatcher.InvokeAsync(() =>
        {
            if (!wanted()) return null;
            var snapshot = new ClosedPin(content, closed.ImageWidthDip, closed.ImageHeightDip,
                closed.Zoom, closed.Opacity, closed.Placement, LogicalPracticeId: closed.LogicalPracticeId,
                GroupId: closed.GroupId);
            PinWindow pin = RestorePin(snapshot, activate);
            // Reopened now, unlike the pins of the last session (SnapshotOpenPinWindows).
            _restoredOpenedOrders.Remove(pin);
            pin.NotifyPractice(PracticeEventKind.PinRestored);
            _log.LogInformation(
                "Restored a closed {Kind} pin: decode {DecodeMs:0.##} ms, reopen {ReopenMs:0.##} ms, encoded {Bytes} bytes ({Remaining} more restorable)",
                encoded.Kind, decode.Elapsed.TotalMilliseconds, total.Elapsed.TotalMilliseconds,
                encoded.Png.LongLength, _closed.Count);
            return pin;
        });
    }
}
