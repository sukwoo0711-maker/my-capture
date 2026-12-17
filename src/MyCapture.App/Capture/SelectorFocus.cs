using System.Windows.Threading;
using MyCapture.App.Diagnostics;

namespace MyCapture.App.Capture;

/// <summary>Resolve activation after Windows has transferred focus between the selector and its toolbar.</summary>
internal sealed class SelectorFocus
{
    private bool _pending;
    internal static bool IsExternal(IntPtr foreground, IntPtr owner, CaptureModeBar? bar)
    {
        // GetForegroundWindow can be null during a switch. It is not evidence of an external app.
        if (foreground == IntPtr.Zero || owner == IntPtr.Zero || foreground == owner) return false;
        if (NativeSelectorInterop.GetAncestor(foreground, 3 /* GA_ROOTOWNER */) == owner) return false;
        return bar?.ContainsForeground(foreground) != true;
    }

    internal void CheckLater(Dispatcher dispatcher, Func<bool> active, Func<IntPtr> foreground,
        IntPtr owner, CaptureModeBar? bar, Action cancel)
    {
        if (_pending) return;
        _pending = true;
        DispatcherTimer? retry = null;
        void Check()
        {
            bool visible = active();
            IntPtr target = visible ? foreground() : IntPtr.Zero;
            if (visible && target == IntPtr.Zero)
            {
                // At most one timer per session, only while Windows has no foreground.
                if (retry is null)
                {
                    retry = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(16) };
                    retry.Tick += (_, _) => Check();
                    retry.Start();
                }
                else retry.Interval = TimeSpan.FromMilliseconds(Math.Min(250, retry.Interval.TotalMilliseconds * 2));
                return;
            }
            retry?.Stop();
            _pending = false;
            if (!visible || !IsExternal(target, owner, bar)) return;
            SelectorTimeline.Mark?.Invoke("selector-exit-external-focus");
            cancel();
        }
        _ = dispatcher.InvokeAsync(Check, DispatcherPriority.Background);
    }
}
