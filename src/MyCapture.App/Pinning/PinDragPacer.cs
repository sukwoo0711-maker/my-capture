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
    private DispatcherTimer? _timer;
    private long _placedAt;
    private Point _placed;
    private bool _bypass;
    private Point? _pending;

    internal void Move(Point point, bool bypass)
    {
        long now = timestamp?.Invoke() ?? Stopwatch.GetTimestamp();
        if (_placedAt != 0 && bypass == _bypass && Stopwatch.GetElapsedTime(_placedAt, now) < Interval
            && Math.Abs(point.X - _placed.X) <= 4 && Math.Abs(point.Y - _placed.Y) <= 4)
        {
            _pending = point;
            // A final small motion followed by a pause must reach the window too.
            if (_timer is null)
            {
                _timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = Interval };
                _timer.Tick += OnTick;
            }
            _timer.Start();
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
