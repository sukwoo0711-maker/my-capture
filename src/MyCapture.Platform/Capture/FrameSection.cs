using Microsoft.Win32.SafeHandles;
using MyCapture.Platform.Interop;

namespace MyCapture.Platform.Capture;

/// <summary>
/// The bitmap memory a grab was drawn into: top-down 32-bit rows that still hold the frame's pixels after its
/// frozen copy was made. A selector dims them where they are to show the frame, which saves it a second
/// desktop-sized bitmap and one copy of every pixel before anything appears.
/// </summary>
/// <remarks>It has one holder at a time (<see cref="FrozenFrame.TakeSection"/>), and that holder frees it.</remarks>
public sealed class FrameSection : SafeHandleZeroOrMinusOneIsInvalid
{
    private int _taken;

    /// <param name="bitmap">A DIB section that is selected into no device context. Owned from here on.</param>
    /// <param name="bits">Its topmost row.</param>
    public FrameSection(IntPtr bitmap, IntPtr bits, int width, int height)
        : base(ownsHandle: true)
    {
        Bits = bits;
        Width = width;
        Height = height;
        SetHandle(bitmap);
    }

    public IntPtr Bits { get; }

    public int Width { get; }

    public int Height { get; }

    internal bool TryTake() => Interlocked.Exchange(ref _taken, 1) == 0;

    protected override bool ReleaseHandle() => NativeMethods.DeleteObject(handle);
}
