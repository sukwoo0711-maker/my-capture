using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Display;
using MyCapture.Platform.Interop;

namespace MyCapture.Platform.Capture;

/// <summary>
/// A captured screen image plus the context needed to interpret its coordinates.
/// </summary>
/// <param name="Bitmap">Frozen bitmap in physical pixels, BGRA32.</param>
/// <param name="ScreenBounds">
/// Where the bitmap came from, in virtual-desktop physical pixels.
/// </param>
/// <param name="Monitor">The source display, when the capture came from exactly one.</param>
/// <param name="ElapsedMilliseconds">
/// Time spent acquiring the frame. Surfaced so the response-time budget can be
/// measured in the field rather than assumed.
/// </param>
public sealed record FrozenFrame(
    BitmapSource Bitmap,
    RectD ScreenBounds,
    MonitorInfo? Monitor,
    double ElapsedMilliseconds)
{
    /// <summary>The mouse pointer when the frame was taken; null when none was visible or it was not kept.</summary>
    public CapturedCursor? Cursor { get; init; }

    /// <summary>Whether the bitmap shows <see cref="Cursor"/>.</summary>
    public bool ShowsCursor { get; init; }

    /// <summary>The memory the screen was drawn into, kept only by a grab that is about to be shown.</summary>
    public FrameSection? Section { private get; init; }

    /// <summary>Hands that memory over once; null when it was not kept or somebody has it already.</summary>
    public FrameSection? TakeSection() => Section is { } kept && kept.TryTake() ? kept : null;

    /// <summary>The same moment with the pointer in the picture if it was out of it, and the other way round.</summary>
    public FrozenFrame WithCursorToggled() => Cursor is { } cursor
        ? this with { Bitmap = cursor.Apply(Bitmap, !ShowsCursor), ShowsCursor = !ShowsCursor, Section = null }
        : throw new InvalidOperationException("The frame holds no pointer.");

    public int PixelWidth => Bitmap.PixelWidth;

    public int PixelHeight => Bitmap.PixelHeight;

    /// <summary>
    /// The scale of the display the captured part was on, for a frame that spans displays or was put
    /// together and so has no <see cref="Monitor"/>.
    /// </summary>
    public double? SourceScale { get; init; }

    /// <summary>The scale of the display the captured part was on, or null for a picture from elsewhere.</summary>
    public double? KnownScale => Monitor?.ScaleFactor ?? SourceScale;

    public double DpiScale => KnownScale ?? 1.0;

    /// <summary>
    /// Converts a virtual-desktop point into a pixel offset inside the bitmap.
    /// </summary>
    public PointD ToBitmapSpace(PointD screenPoint) =>
        new(screenPoint.X - ScreenBounds.Left, screenPoint.Y - ScreenBounds.Top);

    /// <summary>
    /// Converts a virtual-desktop rectangle into bitmap pixel coordinates, clamped to
    /// the bitmap.
    /// </summary>
    public RectD ToBitmapSpace(RectD screenRect)
    {
        RectD n = screenRect.Normalized();
        var shifted = new RectD(
            n.Left - ScreenBounds.Left,
            n.Top - ScreenBounds.Top,
            n.Width,
            n.Height);

        return shifted.ClampTo(new RectD(0, 0, PixelWidth, PixelHeight));
    }
}

/// <summary>
/// Acquires screen pixels.
/// </summary>
/// <remarks>
/// <para>
/// GDI <c>BitBlt</c> is used rather than the Desktop Duplication API. Duplication is
/// faster for continuous streams but requires a D3D device, a per-adapter duplication
/// session, and re-acquisition handling on mode changes and desktop switches. This app
/// takes one frame per hotkey press, where BitBlt on a 4K display measures in tens of
/// milliseconds — comfortably inside the response budget — for a fraction of the
/// complexity and failure surface.
/// </para>
/// <para>
/// <c>CAPTUREBLT</c> is always set. Without it, layered and translucent windows are
/// absent from the result, which is the single most common defect in naive screenshot
/// code.
/// </para>
/// <para>
/// A display in HDR mode is the exception to "GDI only": its 8-bit GDI picture cannot hold what
/// the display shows, so a still capture reads that display once more in scRGB through Desktop
/// Duplication and writes the converted pixels over the GDI copy (<see cref="HdrStillCapture"/>).
/// Displays without HDR, recording, and any HDR read that fails or is late keep the GDI copy.
/// </para>
/// <para>
/// Every returned bitmap is frozen. The capture overlay is created after the frame is
/// acquired and the frame is handed across threads to be encoded; an unfrozen
/// <see cref="BitmapSource"/> would be bound to the acquiring thread and throw on
/// first cross-thread access.
/// </para>
/// </remarks>
public sealed class ScreenCaptureEngine
{
    private static readonly IntPtr HgdiError = new(-1);

    // Read once: the switch is a diagnostic for a whole run, and the capture path stays free of it.
    private static readonly HdrCaptureMode EnvironmentHdrMode = HdrCaptureModeSelection.FromEnvironment();

    private readonly ILogger<ScreenCaptureEngine> _log;
    private int _hdrReadLogged;
    private int _hdrProblemLogged;

    public ScreenCaptureEngine(ILogger<ScreenCaptureEngine> log)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>
    /// Diagnostic override of the HDR correction for this engine; <see langword="null"/> follows
    /// <see cref="HdrCaptureModeSelection.EnvironmentVariable"/>, which defaults to
    /// <see cref="HdrCaptureMode.Auto"/>.
    /// </summary>
    public HdrCaptureMode? HdrMode { get; set; }

    /// <summary>
    /// Treatment of pixels brighter than SDR white. Captures use the default; diagnostics set the
    /// soft knee to render the comparison picture.
    /// </summary>
    public HdrToneOperator HdrToneOperator { get; set; }

    /// <summary>The D3D device an HDR read keeps for the next one is alive. It is shared by every engine.</summary>
    public static bool HoldsHdrDevice => HdrDesktopReader.HasKeptDevice;

    /// <summary>
    /// Releases the D3D device kept between HDR reads now instead of after its idle period; the next
    /// HDR capture creates one again. Returns false when a read still uses it.
    /// </summary>
    public static bool ReleaseHdrDevice() => HdrDesktopReader.ReleaseKeptDevice();

    /// <summary>
    /// Step timings of the last HDR read that ended after its capture had stopped waiting for it,
    /// returned once; <see langword="null"/> when there is none. Diagnostic: they show which step was slow.
    /// </summary>
    public static IReadOnlyList<HdrOutputRead>? TakeLateHdrRead() => HdrDesktopReader.TakeLateRead();

    private static bool IsInvalidGdiHandle(IntPtr handle) =>
        handle == IntPtr.Zero || handle == HgdiError;

    /// <summary>
    /// Initialises the GDI and WPF imaging path with a one-pixel capture.
    /// </summary>
    /// <returns>Elapsed warm-up time in milliseconds.</returns>
    /// <remarks>
    /// The first call into GDI plus WPF imaging pays JIT, DLL-load
    /// and WPF imaging initialisation costs. On the test workstation that made the
    /// first 3440x1440 capture take 827ms while subsequent captures took 21-51ms.
    /// A one-pixel capture performs the same initialisation without allocating a
    /// full frame, and is started in the background as soon as the tray app launches.
    /// A display in HDR mode gets a one-pixel capture of its own, so the D3D device and the
    /// conversion table its captures need exist before the first hotkey; a system without
    /// HDR pays one more display-configuration query here and nothing else.
    /// </remarks>
    public double Prewarm()
    {
        var stopwatch = Stopwatch.StartNew();
        MonitorInfo monitor = MonitorEnumerator.GetFromCursor();
        _ = CaptureRegion(
            new RectD(monitor.Bounds.Left, monitor.Bounds.Top, 1, 1),
            includeCursor: false);
        if ((HdrMode ?? EnvironmentHdrMode) == HdrCaptureMode.Auto)
        {
            foreach (HdrDisplayState display in HdrDisplayDetector.Detect())
            {
                if (!display.IsHdrActive || string.Equals(display.DeviceName, monitor.DeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (MonitorInfo other in MonitorEnumerator.GetAll())
                {
                    if (string.Equals(other.DeviceName, display.DeviceName, StringComparison.OrdinalIgnoreCase))
                    {
                        _ = CaptureRegion(new RectD(other.Bounds.Left, other.Bounds.Top, 1, 1), includeCursor: false);
                    }
                }
            }
        }

        stopwatch.Stop();

        _log.LogDebug("Capture pipeline prewarmed in {Elapsed:0.0}ms", stopwatch.Elapsed.TotalMilliseconds);
        return stopwatch.Elapsed.TotalMilliseconds;
    }

    /// <summary>
    /// Captures one display.
    /// </summary>
    public FrozenFrame CaptureMonitor(MonitorInfo monitor, bool includeCursor)
    {
        ArgumentNullException.ThrowIfNull(monitor);

        var stopwatch = Stopwatch.StartNew();
        BitmapSource bitmap = CaptureRegion(monitor.Bounds, includeCursor);
        stopwatch.Stop();

        _log.LogDebug(
            "Captured {Device} {Width}x{Height} at {Dpi}dpi in {Elapsed:0.0}ms",
            monitor.DeviceName, bitmap.PixelWidth, bitmap.PixelHeight, monitor.Dpi,
            stopwatch.Elapsed.TotalMilliseconds);

        return new FrozenFrame(bitmap, monitor.Bounds, monitor, stopwatch.Elapsed.TotalMilliseconds);
    }

    /// <summary>
    /// Captures every display as one bitmap.
    /// </summary>
    /// <remarks>
    /// Used by free-region selection, recording, pin and scrolling features. The bitmap is a
    /// physical-pixel plane, so mixed-DPI monitors remain unscaled and a selection can cross
    /// their boundary without being split or clipped. The pointer is kept with the frame either
    /// way: the selector can put it into the picture or take it out.
    /// </remarks>
    public FrozenFrame CaptureVirtualDesktop(bool includeCursor) => CaptureVirtualDesktop(includeCursor, forDisplay: false);

    /// <summary>
    /// The same grab for a selector that shows it: the frame also keeps the memory it was drawn into
    /// (<see cref="FrozenFrame.TakeSection"/>), and whoever asked for it frees that memory.
    /// </summary>
    public FrozenFrame CaptureVirtualDesktopForDisplay(bool includeCursor) =>
        CaptureVirtualDesktop(includeCursor, forDisplay: true);

    private FrozenFrame CaptureVirtualDesktop(bool includeCursor, bool forDisplay)
    {
        var stopwatch = Stopwatch.StartNew();
        RectD bounds = MonitorEnumerator.GetVirtualDesktopBounds();
        BitmapSource bitmap = CaptureRegionToDibSection(bounds, includeCursor, keepCursor: true, out CapturedCursor? cursor,
                forDisplay, out FrameSection? section, out _)
            ?? CaptureRegionCore(bounds, includeCursor, ToBitmapSource);
        stopwatch.Stop();

        return new FrozenFrame(bitmap, bounds, null, stopwatch.Elapsed.TotalMilliseconds)
        {
            Cursor = cursor, ShowsCursor = includeCursor, Section = section,
        };
    }

    /// <summary>
    /// Captures an arbitrary virtual-desktop rectangle.
    /// </summary>
    public BitmapSource CaptureRegion(RectD screenBounds, bool includeCursor) =>
        CaptureRegion(screenBounds, includeCursor, out _);

    /// <summary>
    /// Captures an arbitrary virtual-desktop rectangle and reports what the HDR correction did.
    /// </summary>
    /// <param name="hdr">
    /// <see langword="null"/> when the capture touched no display that needed the correction, which
    /// is every capture on a system without HDR.
    /// </param>
    public BitmapSource CaptureRegion(RectD screenBounds, bool includeCursor, out HdrCaptureReport? hdr)
    {
        // BitBlt straight into a DIB section: its memory already holds top-down BGRX rows, so the
        // frame is copied once into the frozen bitmap instead of read back with GetDIBits first.
        return CaptureRegionToDibSection(screenBounds, includeCursor, keepCursor: false, out _, keepSection: false, out _, out hdr)
            ?? CaptureRegionCore(screenBounds, includeCursor, ToBitmapSource);
    }

    /// <summary>
    /// The still-capture path. Returns null only when GDI cannot create the DIB section, and the
    /// caller then uses the compatible-bitmap readback.
    /// </summary>
    private BitmapSource? CaptureRegionToDibSection(RectD screenBounds, bool includeCursor, bool keepCursor,
        out CapturedCursor? cursor, bool keepSection, out FrameSection? kept, out HdrCaptureReport? hdr)
    {
        cursor = null;
        kept = null;
        hdr = null;
        RectD pixels = screenBounds.ToPixelBounds();
        int width = Math.Max(1, (int)pixels.Width);
        int height = Math.Max(1, (int)pixels.Height);
        int originX = (int)pixels.Left;
        int originY = (int)pixels.Top;
        int stride = checked(width * 4);
        _ = checked(stride * height);

        IntPtr desktopWindow = NativeMethods.GetDesktopWindow();
        IntPtr screenDc = NativeMethods.GetWindowDC(desktopWindow);
        if (screenDc == IntPtr.Zero)
        {
            throw new InvalidOperationException("Could not obtain a device context for the desktop.");
        }

        IntPtr memoryDc = IntPtr.Zero;
        IntPtr section = IntPtr.Zero;
        IntPtr previousObject = IntPtr.Zero;
        try
        {
            memoryDc = NativeMethods.CreateCompatibleDC(screenDc);
            if (memoryDc == IntPtr.Zero)
            {
                throw new InvalidOperationException("Could not create a memory device context.");
            }

            NativeMethods.BITMAPINFO info = TopDownBgrx(width, height);
            section = NativeMethods.CreateDIBSection(screenDc, ref info, NativeMethods.DIB_RGB_COLORS, out IntPtr bits,
                IntPtr.Zero, 0);
            if (section == IntPtr.Zero || bits == IntPtr.Zero)
            {
                return null;
            }

            previousObject = NativeMethods.SelectObject(memoryDc, section);
            if (IsInvalidGdiHandle(previousObject))
            {
                throw new InvalidOperationException(
                    $"Could not select bitmap into memory device context (Win32 error {Marshal.GetLastWin32Error()}).");
            }

            if (!NativeMethods.BitBlt(memoryDc, 0, 0, width, height, screenDc, originX, originY,
                NativeMethods.SRCCOPY | NativeMethods.CAPTUREBLT))
            {
                throw new InvalidOperationException(
                    $"BitBlt failed with Win32 error {Marshal.GetLastWin32Error()}.");
            }

            // Before the cursor, which is drawn over the corrected pixels as it is over the others.
            hdr = CorrectHdrDisplays(bits, width, height, originX, originY);

            if (keepCursor)
            {
                cursor = DrawAndKeepCursor(memoryDc, bits, stride, originX, originY, width, height, includeCursor);
            }
            else if (includeCursor)
            {
                DrawCursor(memoryDc, originX, originY, width, height);
            }

            // GDI batches per thread; the section memory is complete only after a flush.
            _ = NativeMethods.GdiFlush();
            BitmapSource bitmap = FromTopDownBgrx(bits, width, height);
            if (keepSection)
            {
                kept = new FrameSection(section, bits, width, height);
                section = IntPtr.Zero;
            }

            return bitmap;
        }
        finally
        {
            if (!IsInvalidGdiHandle(previousObject) && memoryDc != IntPtr.Zero)
            {
                NativeMethods.SelectObject(memoryDc, previousObject);
            }

            if (section != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(section);
            }

            if (memoryDc != IntPtr.Zero)
            {
                NativeMethods.DeleteDC(memoryDc);
            }

            NativeMethods.ReleaseDC(desktopWindow, screenDc);
        }
    }

    /// <summary>
    /// Writes the converted scRGB read of HDR displays over their part of the GDI copy. Never
    /// throws: whatever goes wrong, the section still holds the GDI copy and the capture goes on.
    /// </summary>
    private HdrCaptureReport? CorrectHdrDisplays(IntPtr bits, int width, int height, int originX, int originY)
    {
        HdrCaptureMode mode = HdrMode ?? EnvironmentHdrMode;
        if (mode == HdrCaptureMode.Off)
        {
            return null;
        }

        try
        {
            HdrCaptureReport? report = HdrStillCapture.Apply(bits, width, height, originX, originY, mode, HdrToneOperator);
            if (report is not null)
            {
                LogHdrReport(report);
            }

            return report;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (Interlocked.Exchange(ref _hdrProblemLogged, 1) == 0)
            {
                _log.LogWarning(ex, "HDR colour correction failed; the capture keeps the GDI copy");
            }

            return null;
        }
    }

    /// <summary>The first corrected capture and the first failed or late read are logged; later ones only at debug level.</summary>
    private void LogHdrReport(HdrCaptureReport report)
    {
        foreach (HdrOutputRead output in report.Outputs)
        {
            if (output.Applied)
            {
                if (Interlocked.Exchange(ref _hdrReadLogged, 1) == 0)
                {
                    _log.LogInformation(
                        "HDR display {Device} read in scRGB and converted (SDR white {WhiteNits:0} nits, read {ReadMs:0.0}ms)",
                        output.DeviceName, output.SdrWhiteNits, report.ReadMs);
                }
            }
            else if (output.Outcome is HdrReadOutcome.Failed or HdrReadOutcome.TimedOut
                && Interlocked.Exchange(ref _hdrProblemLogged, 1) == 0)
            {
                _log.LogWarning(
                    "HDR display {Device} kept the GDI copy: {Reason} (waited {ReadMs:0.0}ms)",
                    output.DeviceName, output.Detail, report.ReadMs);
            }
            else
            {
                _log.LogDebug("HDR display {Device} kept the GDI copy: {Reason}", output.DeviceName, output.Detail);
            }
        }

        // A read that was too late for its capture still ended; its timings name the slow step.
        if (HdrDesktopReader.TakeLateRead() is { } late)
        {
            foreach (HdrOutputRead output in late)
            {
                _log.LogInformation(
                    "An HDR read of {Device} ended after its capture stopped waiting ({Outcome}): output {FindMs:0.0}ms, device {DeviceMs:0.0}ms, duplicate {DuplicateMs:0.0}ms, frame {FrameMs:0.0}ms, copy {CopyMs:0.0}ms, convert {ConvertMs:0.0}ms",
                    output.DeviceName, output.Outcome, output.FindOutputMs, output.DeviceMs, output.DuplicateMs,
                    output.AcquireMs, output.CopyMs, output.ConvertMs);
            }
        }
    }

    private static NativeMethods.BITMAPINFO TopDownBgrx(int width, int height) => new()
    {
        bmiHeader = new NativeMethods.BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
            biWidth = width,
            // Negative height is a top-down DIB, the row order WPF bitmaps use.
            biHeight = -height,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0, // BI_RGB
        },
    };

    /// <summary>
    /// Copies top-down 32-bit BGRX rows into a frozen <see cref="PixelFormats.Bgr32"/> bitmap.
    /// </summary>
    /// <remarks>
    /// <see cref="BitmapSource.Create(int, int, double, double, PixelFormat, BitmapPalette, IntPtr, int, int)"/>
    /// owns its copy and needs no WPF compositor. A <see cref="WriteableBitmap"/> built here would
    /// give every capture worker thread its own dispatcher media context, and copy the frame again
    /// when frozen.
    /// </remarks>
    internal static BitmapSource FromTopDownBgrx(IntPtr bits, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (bits == IntPtr.Zero) throw new ArgumentNullException(nameof(bits));
        int stride = checked(width * 4);
        int size = checked(stride * height);
        // Desktop alpha is undefined. Bgr32 deliberately ignores that byte, keeping
        // captures opaque without a second pass over the pixels.
        BitmapSource bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, bits, size, stride);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>
    /// Captures a region into a reusable BGRA32 buffer. Recording uses this to avoid a
    /// <see cref="WriteableBitmap"/> allocation on every frame.
    /// </summary>
    public void CaptureRegionInto(
        RectD screenBounds,
        bool includeCursor,
        byte[] destination,
        int destinationStride)
    {
        ArgumentNullException.ThrowIfNull(destination);

        RectD pixels = screenBounds.ToPixelBounds();
        int width = Math.Max(1, (int)pixels.Width);
        int height = Math.Max(1, (int)pixels.Height);
        if (destinationStride < width * 4)
        {
            throw new ArgumentOutOfRangeException(nameof(destinationStride));
        }

        if (destination.Length < checked(destinationStride * height))
        {
            throw new ArgumentException("The destination buffer is too small.", nameof(destination));
        }

        _ = CaptureRegionCore(screenBounds, includeCursor, (memoryDc, bitmapHandle, capturedWidth, capturedHeight) =>
        {
            CopyTopDownBgra(memoryDc, bitmapHandle, capturedWidth, capturedHeight, destination, destinationStride);
            return 0;
        });
    }

    private T CaptureRegionCore<T>(
        RectD screenBounds,
        bool includeCursor,
        Func<IntPtr, IntPtr, int, int, T> consume)
    {
        RectD pixels = screenBounds.ToPixelBounds();

        int width = Math.Max(1, (int)pixels.Width);
        int height = Math.Max(1, (int)pixels.Height);
        int originX = (int)pixels.Left;
        int originY = (int)pixels.Top;

        IntPtr desktopWindow = NativeMethods.GetDesktopWindow();
        IntPtr screenDc = NativeMethods.GetWindowDC(desktopWindow);

        if (screenDc == IntPtr.Zero)
        {
            throw new InvalidOperationException("Could not obtain a device context for the desktop.");
        }

        IntPtr memoryDc = IntPtr.Zero;
        IntPtr bitmapHandle = IntPtr.Zero;
        IntPtr previousObject = IntPtr.Zero;

        try
        {
            memoryDc = NativeMethods.CreateCompatibleDC(screenDc);
            if (memoryDc == IntPtr.Zero)
            {
                throw new InvalidOperationException("Could not create a memory device context.");
            }

            bitmapHandle = NativeMethods.CreateCompatibleBitmap(screenDc, width, height);
            if (bitmapHandle == IntPtr.Zero)
            {
                throw new InvalidOperationException(
                    $"Could not allocate a {width}x{height} bitmap for the capture.");
            }

            previousObject = NativeMethods.SelectObject(memoryDc, bitmapHandle);
            if (IsInvalidGdiHandle(previousObject))
            {
                throw new InvalidOperationException(
                    $"Could not select bitmap into memory device context (Win32 error {Marshal.GetLastWin32Error()}).");
            }

            bool copied = NativeMethods.BitBlt(
                memoryDc, 0, 0, width, height,
                screenDc, originX, originY,
                NativeMethods.SRCCOPY | NativeMethods.CAPTUREBLT);

            if (!copied)
            {
                throw new InvalidOperationException(
                    $"BitBlt failed with Win32 error {Marshal.GetLastWin32Error()}.");
            }

            if (includeCursor)
            {
                DrawCursor(memoryDc, originX, originY, width, height);
            }

            // Deselect bitmap before consumer readback as required by GetDIBits Win32 contract.
            IntPtr restored = NativeMethods.SelectObject(memoryDc, previousObject);
            if (IsInvalidGdiHandle(restored))
            {
                throw new InvalidOperationException(
                    $"Could not restore original object to memory device context (Win32 error {Marshal.GetLastWin32Error()}).");
            }

            previousObject = IntPtr.Zero;

            return consume(memoryDc, bitmapHandle, width, height);
        }
        finally
        {
            if (!IsInvalidGdiHandle(previousObject) && memoryDc != IntPtr.Zero)
            {
                NativeMethods.SelectObject(memoryDc, previousObject);
            }

            if (bitmapHandle != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(bitmapHandle);
            }

            if (memoryDc != IntPtr.Zero)
            {
                NativeMethods.DeleteDC(memoryDc);
            }

            NativeMethods.ReleaseDC(desktopWindow, screenDc);
        }
    }

    /// <summary>
    /// Creates a fixed-region capture surface owned by the calling thread.
    /// </summary>
    public CaptureSession CreateSession(RectD screenBounds, bool includeCursor) =>
        new(this, screenBounds, includeCursor);

    /// <summary>Reusable native resources; never shared with still captures or another recorder.</summary>
    public sealed class CaptureSession : IDisposable
    {
        private readonly ScreenCaptureEngine _owner;
        private readonly int _threadId = Environment.CurrentManagedThreadId;
        private readonly RectD _pixels;
        private readonly bool _includeCursor;
        private readonly IntPtr _desktop = NativeMethods.GetDesktopWindow();
        private IntPtr _screenDc;
        private IntPtr _memoryDc;
        private IntPtr _bitmap;
        private bool _disposed;

        internal CaptureSession(ScreenCaptureEngine owner, RectD bounds, bool includeCursor)
        {
            _owner = owner;
            _pixels = bounds.Normalized().ToPixelBounds();
            _includeCursor = includeCursor;
            Width = Math.Max(1, checked((int)_pixels.Width));
            Height = Math.Max(1, checked((int)_pixels.Height));
            try
            {
                _screenDc = NativeMethods.GetWindowDC(_desktop);
                if (_screenDc == IntPtr.Zero) throw new InvalidOperationException("Could not obtain desktop DC.");
                _memoryDc = NativeMethods.CreateCompatibleDC(_screenDc);
                if (_memoryDc == IntPtr.Zero) throw new InvalidOperationException("Could not create capture DC.");
                _bitmap = NativeMethods.CreateCompatibleBitmap(_screenDc, Width, Height);
                if (_bitmap == IntPtr.Zero) throw new InvalidOperationException("Could not allocate capture bitmap.");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public int Width { get; }
        public int Height { get; }

        /// <summary>
        /// Draws an emphasis ring around the pointer on every captured frame. Recording
        /// only: still captures never set this.
        /// </summary>
        public bool CursorHighlight { get; set; }

        public void CaptureInto(byte[] destination, int stride)
        {
            VerifyThread();
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(destination);
            if (stride < checked(Width * 4)) throw new ArgumentOutOfRangeException(nameof(stride));
            if (destination.Length < checked(stride * Height)) throw new ArgumentException("Buffer is too small.", nameof(destination));
            IntPtr previous = NativeMethods.SelectObject(_memoryDc, _bitmap);
            if (IsInvalidGdiHandle(previous)) throw new InvalidOperationException("Could not select capture bitmap.");
            try
            {
                if (!NativeMethods.BitBlt(_memoryDc, 0, 0, Width, Height, _screenDc,
                    (int)_pixels.Left, (int)_pixels.Top, NativeMethods.SRCCOPY | NativeMethods.CAPTUREBLT))
                    throw new InvalidOperationException($"BitBlt failed (Win32 {Marshal.GetLastWin32Error()}).");
                if (_includeCursor) _owner.DrawCursor(_memoryDc, (int)_pixels.Left, (int)_pixels.Top, Width, Height);
                if (_includeCursor && CursorHighlight)
                {
                    _owner.DrawCursorHighlight(_memoryDc, (int)_pixels.Left, (int)_pixels.Top, Width, Height);
                }
            }
            finally
            {
                // GetDIBits requires deselection on every frame, including error paths.
                if (IsInvalidGdiHandle(NativeMethods.SelectObject(_memoryDc, previous)))
                {
                    Dispose();
                    throw new InvalidOperationException("Could not deselect capture bitmap.");
                }
            }
            CopyTopDownBgra(_memoryDc, _bitmap, Width, Height, destination, stride);
        }

        private void VerifyThread()
        {
            if (_threadId != Environment.CurrentManagedThreadId)
                throw new InvalidOperationException("Capture resources belong to their creating thread.");
        }

        public void Dispose()
        {
            VerifyThread();
            if (_disposed) return;
            _disposed = true;
            // Deleting the DC first releases a selection even if restoration failed.
            if (_memoryDc != IntPtr.Zero) { NativeMethods.DeleteDC(_memoryDc); _memoryDc = IntPtr.Zero; }
            if (_bitmap != IntPtr.Zero) { NativeMethods.DeleteObject(_bitmap); _bitmap = IntPtr.Zero; }
            if (_screenDc != IntPtr.Zero) { NativeMethods.ReleaseDC(_desktop, _screenDc); _screenDc = IntPtr.Zero; }
        }
    }

    /// <summary>
    /// Crops a frozen frame.
    /// </summary>
    /// <remarks>
    /// Selection crops from the already-captured frame rather than re-capturing the
    /// selected region. Re-capturing would pick up whatever moved on screen while the
    /// user was dragging, so the saved image would not match what they framed.
    /// </remarks>
    public static BitmapSource Crop(FrozenFrame frame, RectD bitmapRegion)
    {
        ArgumentNullException.ThrowIfNull(frame);

        RectD clamped = bitmapRegion
            .ToPixelBounds()
            .ClampTo(new RectD(0, 0, frame.PixelWidth, frame.PixelHeight));

        int x = (int)clamped.Left;
        int y = (int)clamped.Top;
        int w = Math.Max(1, (int)clamped.Width);
        int h = Math.Max(1, (int)clamped.Height);

        // The whole frame is already one picture of exactly these pixels.
        if (w == frame.PixelWidth && h == frame.PixelHeight && frame.Bitmap is CachedBitmap { IsFrozen: true })
            return frame.Bitmap;

        var cropped = new CroppedBitmap(frame.Bitmap, new Int32Rect(x, y, w, h));
        // CroppedBitmap retains its Source, including every unselected desktop pixel.
        // Materialize only the selection so a small pin cannot keep an entire desktop alive.
        int stride = checked((w * cropped.Format.BitsPerPixel + 7) / 8);
        var pixels = new byte[checked(stride * h)];
        cropped.CopyPixels(pixels, stride, 0);
        BitmapSource detached = BitmapSource.Create(w, h, cropped.DpiX, cropped.DpiY,
            cropped.Format, cropped.Palette, pixels, stride);
        detached.Freeze();
        return detached;
    }

    /// <summary>
    /// Draws the pointer into the section and keeps its spot with and without it. A picture that must not
    /// show it gets its own pixels back.
    /// </summary>
    private CapturedCursor? DrawAndKeepCursor(IntPtr sectionDc, IntPtr bits, int stride, int originX, int originY,
        int width, int height, bool include)
    {
        Int32Rect spot = default;
        byte[]? hidden = null;
        DrawCursor(sectionDc, originX, originY, width, height, drawing: area =>
        {
            int left = Math.Max(0, area.X), top = Math.Max(0, area.Y);
            int right = Math.Min(width, area.X + area.Width), bottom = Math.Min(height, area.Y + area.Height);
            if (right <= left || bottom <= top) return;
            spot = new Int32Rect(left, top, right - left, bottom - top);
            _ = NativeMethods.GdiFlush();
            hidden = CapturedCursor.Read(bits, stride, spot);
        });
        if (hidden is null) return null;
        _ = NativeMethods.GdiFlush();
        byte[] shown = CapturedCursor.Read(bits, stride, spot);
        if (!include) CapturedCursor.Write(bits, stride, spot, hidden);
        return new CapturedCursor(spot, shown, hidden);
    }

    /// <param name="drawing">Told where the pointer is about to be drawn, in target pixels.</param>
    private void DrawCursor(IntPtr targetDc, int originX, int originY, int width, int height,
        Action<Int32Rect>? drawing = null)
    {
        var info = new NativeMethods.CURSORINFO
        {
            cbSize = Marshal.SizeOf<NativeMethods.CURSORINFO>(),
        };

        if (!NativeMethods.GetCursorInfo(ref info) || (info.flags & NativeMethods.CURSOR_SHOWING) == 0)
        {
            return;
        }

        // CopyIcon is required: the handle from GetCursorInfo is owned by the system
        // and GetIconInfo on it is not reliable across cursor changes.
        IntPtr cursor = NativeMethods.CopyIcon(info.hCursor);
        if (cursor == IntPtr.Zero)
        {
            return;
        }

        try
        {
            if (!NativeMethods.GetIconInfo(cursor, out NativeMethods.ICONINFO iconInfo))
            {
                return;
            }

            Size size = drawing is null ? default : ReadCursorSize(iconInfo);
            // Bitmaps returned by GetIconInfo are caller-owned.
            if (iconInfo.hbmMask != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(iconInfo.hbmMask);
            }

            if (iconInfo.hbmColor != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(iconInfo.hbmColor);
            }

            // The hotspot, not the cursor's top-left, is what sits at the pointer
            // position; ignoring it offsets the drawn cursor by up to its own size.
            int drawX = info.ptScreenPos.X - originX - iconInfo.xHotspot;
            int drawY = info.ptScreenPos.Y - originY - iconInfo.yHotspot;

            if (drawX > width || drawY > height)
            {
                return;
            }

            drawing?.Invoke(new Int32Rect(drawX, drawY, (int)size.Width, (int)size.Height));
            NativeMethods.DrawIconEx(
                targetDc, drawX, drawY, cursor, 0, 0, 0, IntPtr.Zero, NativeMethods.DI_NORMAL);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A missing cursor is cosmetic; losing the capture is not.
            _log.LogDebug(ex, "Could not composite the mouse cursor into the capture");
        }
        finally
        {
            NativeMethods.DestroyIcon(cursor);
        }
    }

    /// <summary>The pixels <c>DrawIconEx</c> covers for a cursor at its own size.</summary>
    private static Size ReadCursorSize(NativeMethods.ICONINFO icon)
    {
        bool color = icon.hbmColor != IntPtr.Zero;
        // A cursor without a colour bitmap stacks its two masks in one of twice the height.
        return NativeMethods.GetObject(color ? icon.hbmColor : icon.hbmMask, Marshal.SizeOf<NativeMethods.BITMAP>(),
            out NativeMethods.BITMAP bitmap) == 0
            ? default
            : new Size(bitmap.bmWidth, color ? bitmap.bmHeight : bitmap.bmHeight / 2);
    }

    /// <summary>
    /// Draws an emphasis ring around the recorded pointer position so viewers can follow
    /// it on a recording. The ring colour signals the left-button state, which is what
    /// turns a silent screencast into a legible click-by-click walkthrough.
    /// </summary>
    private void DrawCursorHighlight(IntPtr targetDc, int originX, int originY, int width, int height)
    {
        var info = new NativeMethods.CURSORINFO
        {
            cbSize = Marshal.SizeOf<NativeMethods.CURSORINFO>(),
        };

        if (!NativeMethods.GetCursorInfo(ref info) || (info.flags & NativeMethods.CURSOR_SHOWING) == 0)
        {
            return;
        }

        bool pressed = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) != 0;
        int radius = pressed ? 18 : 13;
        int penWidth = pressed ? 5 : 3;
        // COLORREF is 0x00BBGGRR: warm amber when idle, coral red while the button is down.
        uint color = pressed ? 0x004040FFu : 0x0000C7FFu;
        IntPtr pen = NativeMethods.CreatePen(NativeMethods.PS_SOLID, penWidth, color);
        if (IsInvalidGdiHandle(pen))
        {
            return;
        }

        IntPtr previousPen = NativeMethods.SelectObject(targetDc, pen);
        IntPtr previousBrush = NativeMethods.SelectObject(targetDc, NativeMethods.GetStockObject(NativeMethods.NULL_BRUSH));
        try
        {
            int centerX = info.ptScreenPos.X - originX;
            int centerY = info.ptScreenPos.Y - originY;
            _ = NativeMethods.Ellipse(
                targetDc,
                centerX - radius,
                centerY - radius,
                centerX + radius,
                centerY + radius);
        }
        finally
        {
            _ = NativeMethods.SelectObject(targetDc, previousPen);
            _ = NativeMethods.SelectObject(targetDc, previousBrush);
            _ = NativeMethods.DeleteObject(pen);
        }
    }

    /// <summary>
    /// Copies a GDI bitmap into a frozen WPF bitmap. The still capture reads a DIB section
    /// directly; this readback serves a compatible bitmap when no section can be created.
    /// </summary>
    /// <remarks>
    /// <c>Imaging.CreateBitmapSourceFromHBitmap</c> is avoided deliberately: it leaks
    /// unless the HBITMAP is deleted at exactly the right moment and it forces an
    /// extra internal copy. Reading the DIB bits directly is both cheaper and
    /// predictable about ownership.
    /// </remarks>
    internal static BitmapSource ToBitmapSource(IntPtr memoryDc, IntPtr bitmapHandle, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        int stride = checked(width * 4);
        int size = checked(stride * height);

        // Top-down rows, the order WPF bitmaps use; bottom-up would need a second copy to flip.
        NativeMethods.BITMAPINFO info = TopDownBgrx(width, height);
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            // GetDIBits has no destination-stride parameter: a 32-bit BI_RGB DIB has
            // DWORD-aligned rows of exactly width * 4 bytes, the stride used below.
            // CaptureRegionCore has already deselected bitmapHandle.
            int scanLines = NativeMethods.GetDIBits(
                memoryDc, bitmapHandle, 0, (uint)height, buffer, ref info,
                NativeMethods.DIB_RGB_COLORS);
            if (scanLines != height)
            {
                throw new InvalidOperationException(
                    $"GetDIBits returned {scanLines} of {height} scan lines (Win32 error {Marshal.GetLastWin32Error()}).");
            }

            // Publish only a complete frame; failed readbacks stay local.
            return FromTopDownBgrx(buffer, width, height);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void CopyTopDownBgra(
        IntPtr memoryDc,
        IntPtr bitmapHandle,
        int width,
        int height,
        byte[] destination,
        int destinationStride)
    {
        int packedStride = width * 4;
        var info = new NativeMethods.BITMAPINFO
        {
            bmiHeader = new NativeMethods.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            },
        };

        if (destinationStride == packedStride)
        {
            unsafe
            {
                fixed (byte* pinned = destination)
                {
                    int scanLines = NativeMethods.GetDIBits(
                        memoryDc, bitmapHandle, 0, (uint)height, (IntPtr)pinned, ref info,
                        NativeMethods.DIB_RGB_COLORS);
                    if (scanLines != height)
                    {
                        throw new InvalidOperationException(
                            $"GetDIBits returned {scanLines} of {height} scan lines (Win32 error {Marshal.GetLastWin32Error()}).");
                    }
                }
            }
        }
        else
        {
            byte[] packed = new byte[checked(packedStride * height)];
            unsafe
            {
                fixed (byte* pinned = packed)
                {
                    int scanLines = NativeMethods.GetDIBits(
                        memoryDc, bitmapHandle, 0, (uint)height, (IntPtr)pinned, ref info,
                        NativeMethods.DIB_RGB_COLORS);
                    if (scanLines != height)
                    {
                        throw new InvalidOperationException(
                            $"GetDIBits returned {scanLines} of {height} scan lines (Win32 error {Marshal.GetLastWin32Error()}).");
                    }
                }
            }

            for (int y = 0; y < height; y++)
            {
                Buffer.BlockCopy(packed, y * packedStride, destination, y * destinationStride, packedStride);
            }
        }

        // BitBlt leaves alpha undefined. Opaque pixels match the still-capture Bgr32 conversion.
        if (destinationStride == packedStride)
            BgrxPixels.MakeOpaque(MemoryMarshal.Cast<byte, uint>(destination.AsSpan(0, packedStride * height)));
        else
            for (int y = 0; y < height; y++)
                BgrxPixels.MakeOpaque(MemoryMarshal.Cast<byte, uint>(destination.AsSpan(y * destinationStride, packedStride)));
    }
}
