using System.Windows.Input;
using System.Windows.Threading;
using MyCapture.Core.Primitives;

namespace MyCapture.App.Capture;

/// <summary>Keep the selector over the target until the starting gesture is over.
/// Otherwise a wheel burst moves the page before its first frame, or a repeated
/// Enter immediately finishes the capture that it just started.</summary>
internal sealed class ScrollStartDelay
{
    private static readonly TimeSpan WheelPause = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan KeyPoll = TimeSpan.FromMilliseconds(20);
    private readonly DispatcherTimer _timer;
    private readonly Action _expired;
    private Action? _pending;
    private long _since;

    internal ScrollStartDelay(Dispatcher dispatcher, Action expired)
    {
        _expired = expired;
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher);
        _timer.Tick += (_, _) => TryStart();
    }

    internal static bool StartsCapture(Key key) => key is Key.S or Key.Enter;

    internal Func<bool> KeyDown { get; set; } = static () =>
        NativeSelectorInterop.GetAsyncKeyState(0x0D) < 0 || NativeSelectorInterop.GetAsyncKeyState(0x53) < 0;

    internal bool IsPending => _pending is not null;

    internal void Begin(bool wheel, Func<PointD> readCursor, Func<PointD, bool> overTarget, Action start)
    {
        Stop();
        if (!wheel && !KeyDown())
        {
            start();
            return;
        }

        // The toolbar can be outside the target. Only a delayed handoff needs
        // another hit test, and it must never follow the user to a different app.
        PointD at = readCursor();
        _pending = () =>
        {
            PointD now = readCursor();
            if ((!wheel && now == at) || overTarget(now)) start();
        };
        _since = Environment.TickCount64;
        _timer.Interval = wheel ? WheelPause : KeyPoll;
        _timer.Start();
    }

    private void TryStart()
    {
        if (_pending is not { } start) return;
        // Do not dispatch a stale command after a stuck key or a suspended session.
        if (Environment.TickCount64 - _since >= 5000)
        {
            Stop();
            _expired();
            return;
        }
        if (KeyDown()) { _timer.Interval = KeyPoll; return; }
        Stop();
        start();
    }

    internal void Stop()
    {
        _timer.Stop();
        _pending = null;
    }
}
