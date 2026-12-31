using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.Core.Capture;
using MyCapture.Platform.Capture;

namespace MyCapture.App.Capture;

/// <summary>
/// Converts between WPF <see cref="BitmapSource"/> and the pure-Core <see cref="ScrollFrame"/>
/// so the stitching algorithm never sees a WPF type.
/// </summary>
/// <remarks>
/// Scroll stitching lives in <c>MyCapture.Core</c> and works on tightly packed top-down
/// BGRA32 byte buffers. This bridge is the only place WPF imaging touches that path: a
/// captured region becomes a <see cref="ScrollFrame"/> on the way in and the stitched result
/// becomes a frozen <see cref="BitmapSource"/> on the way out.
/// </remarks>
internal sealed class ScrollFrameBridge(ScrollStitcher stitcher, bool background)
{
    private ScrollFrame? _buffer;

    // Compare the complete read against the band, before the next operation reuses this buffer.
    internal bool MatchesLastView(ScrollStillness samples) => _buffer is { } frame && samples.Matches(frame);

    /// <inheritdoc cref="ScrollStitcher.PageLeft"/>
    internal int PageLeft => stitcher.PageLeft;

    /// <inheritdoc cref="ScrollStitcher.PageRows"/>
    internal int PageRows => stitcher.PageRows;

    /// <inheritdoc cref="ScrollStitcher.OpenRows"/>
    internal int OpenRows => stitcher.OpenRows;

    /// <inheritdoc cref="ScrollStitcher.HeaderRows"/>
    internal int HeaderRows => stitcher.HeaderRows;

    /// <inheritdoc cref="ScrollStitcher.EmptyBoxes"/>
    internal int EmptyBoxes => stitcher.EmptyBoxes;

    /// <inheritdoc cref="ScrollStitcher.CountMissing"/>
    internal int CountMissing(int end) => stitcher.CountMissing(end);

    /// <inheritdoc cref="ScrollStitcher.MayLearnFromImage"/>
    internal bool MayLearnFromImage => stitcher.MayLearnFromImage;

    /// <inheritdoc cref="ScrollStitcher.Append(ScrollFrame, int, Func{ScrollMovement, bool}, CancellationToken)"/>
    internal Task<ScrollAppendResult?> TryAppendAsync(BitmapSource shot, int expectedRows, Func<ScrollMovement, bool>? accept,
        CancellationToken cancellation, bool replaceFirst, ScrollStillness? confirm) =>
        ProcessAsync<ScrollAppendResult?>(shot, frame =>
        {
            // A view doing double duty as the last stillness check must be rejected before
            // touching either the stitcher or the caller's movement predicate.
            if (confirm is not null && !confirm.Matches(frame)) return null;
            if (!replaceFirst) return stitcher.Append(frame, expectedRows, accept, cancellation);
            // Conversion and cancellation checks must finish before the previous seed is discarded.
            // Replacing it once committed is indivisible, just like extending the canvas.
            if (frame.Width != stitcher.Width || frame.Height != stitcher.Height) throw new ScrollTargetLostException();
            stitcher.BeginAgain();
            return stitcher.Append(frame);
        }, cancellation);

    internal Task<BitmapSource> FinishAsync(CancellationToken cancellation) =>
        background ? Task.Run(() => ToBitmap(stitcher), cancellation) : Task.FromResult(ToBitmap(stitcher));

    // The caller awaits every operation before issuing the next input. The stitcher copies
    // accepted rows into its own canvas, so a single viewport buffer serves the whole capture.
    private Task<T> ProcessAsync<T>(BitmapSource shot, Func<ScrollFrame, T> process, CancellationToken cancellation)
    {
        if (background && !shot.IsFrozen) shot = (BitmapSource)shot.GetAsFrozen();
        T Process()
        {
            cancellation.ThrowIfCancellationRequested();
            _buffer = ToScrollFrame(shot, _buffer);
            cancellation.ThrowIfCancellationRequested();
            return process(_buffer);
        }

        return background ? Task.Run(Process, cancellation) : Task.FromResult(Process());
    }

    internal static ScrollFrame ToScrollFrame(BitmapSource source, ScrollFrame? reusable = null)
    {
        ArgumentNullException.ThrowIfNull(source);

        // The desktop already gives us BGRX. Copy it straight into the viewport and set
        // the undefined byte there, instead of asking WIC for a converted bitmap per step.
        bool opaque = source.Format == PixelFormats.Bgr32;
        BitmapSource bgra = opaque || source.Format == PixelFormats.Bgra32
            ? source
            : Convert(source);

        int width = bgra.PixelWidth;
        int height = bgra.PixelHeight;
        int stride = checked(width * ScrollFrame.BytesPerPixel);
        long byteCount = checked((long)stride * height);
        if (byteCount > Array.MaxLength)
        {
            throw new InvalidOperationException("The scrolling frame exceeds managed-array limits.");
        }

        ScrollFrame frame = reusable is not null && reusable.Width == width && reusable.Height == height
            ? reusable
            : new ScrollFrame(width, height, GC.AllocateUninitializedArray<byte>((int)byteCount));
        bgra.CopyPixels(frame.Pixels, stride, 0);
        if (opaque) BgrxPixels.MakeOpaque(MemoryMarshal.Cast<byte, uint>(frame.Pixels.AsSpan(0, (int)byteCount)));
        return frame;
    }

    internal static unsafe BitmapSource ToBitmap(ScrollStitcher stitcher)
    {
        // BitmapSource.Create owns its copy. Pin only for that call, without an intermediate
        // canvas-sized managed snapshot or a WriteableBitmap on the worker's dispatcher.
        ReadOnlySpan<byte> pixels = stitcher.GetImagePixels();
        BitmapSource bitmap;
        fixed (byte* address = pixels)
        {
            bitmap = BitmapSource.Create(stitcher.Width, stitcher.Height, 96, 96, PixelFormats.Bgra32,
                null, (IntPtr)address, pixels.Length, checked(stitcher.Width * ScrollFrame.BytesPerPixel));
        }
        bitmap.Freeze();
        return bitmap;
    }

    private static BitmapSource Convert(BitmapSource source)
    {
        var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        converted.Freeze();
        return converted;
    }
}
