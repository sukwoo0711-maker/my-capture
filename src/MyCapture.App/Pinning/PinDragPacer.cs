using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

namespace MyCapture.App.Pinning;

/// <summary>Combines small, closely spaced movements of a pin. All coordinates are physical screen pixels.</summary>
internal sealed class PinDragPacer(Action<Point> place, Func<long>? timestamp = null)
{
    // At high mouse polling rates several positions arrive between display frames.
    // Never hold the first placement, a fast move, or a change to snap bypass.
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(4);
    // Keep the error below six physical pixels, the snap speed detector's
    // smallest jitter threshold. A radial bound treats either axis equally.
    private const int MaximumDistance = 6;
    private DispatcherTimer? _timer;
    private long _placedAt;
    private Point _placed;
    private bool _bypass;
    private Point? _pending;
    internal bool BypassSnap => _bypass;

    internal void Move(Point point, bool bypass, bool snapping = false)
    {
        long now = timestamp?.Invoke() ?? Stopwatch.GetTimestamp();
        // With snapping a five-pixel move can enter the 8-DIP zone and
        // immediately turn back. Keep the original per-axis threshold there.
        Vector delta = point - _placed;
        if (_placedAt != 0 && bypass == _bypass && Stopwatch.GetElapsedTime(_placedAt, now) < Interval
            && (snapping && !bypass ? Math.Abs(delta.X) <= 4 && Math.Abs(delta.Y) <= 4
                : delta.LengthSquared < MaximumDistance * MaximumDistance))
        {
            // Returning to the last displayed pixel supersedes a pending move.
            if (point == _placed) { _pending = null; return; }
            _pending = point;
            // A final small motion followed by a pause must reach the window too.
            if (_timer is null)
            {
                _timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = Interval };
                _timer.Tick += OnTick;
            }
            if (!_timer.IsEnabled) _timer.Start();
            return;
        }
        _pending = null;
        _placedAt = now;
        _bypass = bypass;
        _placed = point;
        place(point);
    }

    private void OnTick(object? sender, EventArgs args) => Flush();

    // A stationary pointer sends no mouse message when Shift changes.
    internal void RefreshBypass(bool bypass)
    {
        if (_placedAt != 0 && bypass != _bypass) Move(_pending ?? _placed, bypass);
    }

    internal void Flush()
    {
        _timer?.Stop();
        if (_pending is not { } point) return;
        _pending = null;
        _placed = point;
        _placedAt = timestamp?.Invoke() ?? Stopwatch.GetTimestamp();
        place(point);
    }

    internal void Reset()
    {
        _timer?.Stop();
        _pending = null;
        _placedAt = 0;
    }
}
