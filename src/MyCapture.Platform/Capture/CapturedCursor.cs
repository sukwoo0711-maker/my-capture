using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;

namespace MyCapture.Platform.Capture;

/// <summary>
/// The mouse pointer at the moment of a grab: the pixels of its spot with it and without it, so the picture
/// can still show it or not after the screen has moved on.
/// </summary>
public sealed class CapturedCursor
{
    private readonly byte[] _shown, _hidden;

    /// <param name="bounds">The spot, in pixels of the frame and inside it.</param>
    /// <param name="shown">Its 32-bit rows with the pointer.</param>
    /// <param name="hidden">The same rows without it.</param>
    public CapturedCursor(Int32Rect bounds, byte[] shown, byte[] hidden)
    {
        ArgumentNullException.ThrowIfNull(shown);
        ArgumentNullException.ThrowIfNull(hidden);
        int length = checked(bounds.Width * bounds.Height * 4);
        if (length < 4 || shown.Length != length || hidden.Length != length)
            throw new ArgumentException("The pixels do not fill the spot.", nameof(bounds));
        Bounds = bounds;
        _shown = shown;
        _hidden = hidden;
    }

    public Int32Rect Bounds { get; }

    /// <summary>A frozen copy of <paramref name="frame"/> with this spot drawn one way or the other.</summary>
    internal BitmapSource Apply(BitmapSource frame, bool show)
    {
        int stride = checked(frame.PixelWidth * 4), size = checked(stride * frame.PixelHeight);
        IntPtr pixels = Marshal.AllocHGlobal(size);
        try
        {
            frame.CopyPixels(Int32Rect.Empty, pixels, size, stride);
            Write(pixels, stride, show ? _shown : _hidden);
            return ScreenCaptureEngine.FromTopDownBgrx(pixels, frame.PixelWidth, frame.PixelHeight);
        }
        finally { Marshal.FreeHGlobal(pixels); }
    }

    private void Write(IntPtr pixels, int stride, byte[] spot) => Write(pixels, stride, Bounds, spot);

    internal static byte[] Read(IntPtr pixels, int stride, Int32Rect bounds)
    {
        int row = bounds.Width * 4;
        var spot = new byte[row * bounds.Height];
        for (int y = 0; y < bounds.Height; y++)
            Marshal.Copy(pixels + ((bounds.Y + y) * stride) + (bounds.X * 4), spot, y * row, row);
        return spot;
    }

    internal static void Write(IntPtr pixels, int stride, Int32Rect bounds, byte[] spot)
    {
        int row = bounds.Width * 4;
        for (int y = 0; y < bounds.Height; y++)
            Marshal.Copy(spot, y * row, pixels + ((bounds.Y + y) * stride) + (bounds.X * 4), row);
    }
}
