using MyCapture.Core.Primitives;
using MyCapture.Platform.Interop;

namespace MyCapture.Platform.Capture;

/// <summary>Injects one scroll step into a previously resolved target window.</summary>
public interface IScrollInputSink
{
    /// <summary>Freeze a native pane for this capture only. Scripted sinks have no child windows.</summary>
    IScrollInputSink? BindTarget(IntPtr targetWindow, PointD screenPoint) => this;
    bool TargetMatches(IntPtr targetWindow, PointD screenPoint) => true;
    bool ScrollDown(IntPtr targetWindow, PointD screenPoint, int notches);
}

/// <summary>
/// Posts WM_MOUSEWHEEL to the child under the captured viewport after confirming that child
/// still belongs to the originally selected top-level window. This avoids global SendInput
/// accidentally scrolling the tray or another app while the user invokes cancellation.
/// </summary>
public sealed class NativeScrollInputSink : IScrollInputSink
{
    // The app's sink is a singleton. Never carry a captured pane into the next gesture.
    private readonly IntPtr _pane;

    public NativeScrollInputSink() { }
    private NativeScrollInputSink(IntPtr pane) => _pane = pane;

    public IScrollInputSink? BindTarget(IntPtr targetWindow, PointD screenPoint)
    {
        IntPtr pane = ResolvePane(targetWindow, screenPoint, out _);
        return pane == IntPtr.Zero ? null : new NativeScrollInputSink(pane);
    }

    public bool TargetMatches(IntPtr targetWindow, PointD screenPoint) =>
        ResolvePane(targetWindow, screenPoint, out _) != IntPtr.Zero;

    private IntPtr ResolvePane(IntPtr targetWindow, PointD screenPoint, out NativeMethods.POINT point)
    {
        point = new NativeMethods.POINT
        {
            X = (int)Math.Round(screenPoint.X),
            Y = (int)Math.Round(screenPoint.Y),
        };
        if (targetWindow == IntPtr.Zero) return IntPtr.Zero;
        IntPtr child = NativeMethods.WindowFromPoint(point);
        if (child == IntPtr.Zero || (_pane != IntPtr.Zero && child != _pane)) return IntPtr.Zero;

        IntPtr root = NativeMethods.GetAncestor(child, NativeMethods.GA_ROOT);
        if (root == IntPtr.Zero)
        {
            root = child;
        }

        return root == targetWindow ? child : IntPtr.Zero;
    }

    public bool ScrollDown(IntPtr targetWindow, PointD screenPoint, int notches)
    {
        if (targetWindow == IntPtr.Zero) return false;
        if (notches == 0) return true;
        IntPtr child = ResolvePane(targetWindow, screenPoint, out NativeMethods.POINT point);
        if (child == IntPtr.Zero) return false;

        int delta = checked(-notches * NativeMethods.WHEEL_DELTA);
        uint packedDelta = unchecked((uint)(delta & 0xFFFF) << 16);
        uint packedPoint = unchecked((uint)(ushort)point.X | ((uint)(ushort)point.Y << 16));

        return NativeMethods.PostMessage(
            child,
            NativeMethods.WM_MOUSEWHEEL,
            new IntPtr(unchecked((int)packedDelta)),
            new IntPtr(unchecked((int)packedPoint)));
    }
}
