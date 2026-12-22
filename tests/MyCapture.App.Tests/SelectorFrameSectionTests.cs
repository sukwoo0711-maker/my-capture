using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// The selector dims the memory the screen was grabbed into instead of copying it into a second desktop-sized
/// bitmap. What it shows must be the same pixels, and that memory must go when nobody shows it any more.
/// </summary>
public sealed class SelectorFrameSectionTests
{
    [Theory]
    [InlineData(96, 64)]
    // Large enough for several cores to dim it, with a height the row bands do not divide.
    [InlineData(1024, 601)]
    public void TheGrabsMemoryShowsTheSamePixelsAsACopyOfThem(int width, int height) => StaTestHost.Run(() =>
    {
        BitmapSource source = Source(width, height);
        var dimmer = new SolidColorBrush(Color.FromArgb(128, 30, 70, 110)) { Opacity = 0.5 };
        FrameSection section = Section(source);
        IntPtr bitmap = section.DangerousGetHandle();
        using var copied = new NativeSelectorDib(source, dimmer);
        using var shown = new NativeSelectorDib(source, dimmer, section: section);
        Assert.Equal(bitmap, shown.Bitmap);
        Assert.Equal(section.Bits, shown.Bits);
        Assert.Equal(bitmap, NativeSelectorInterop.GetCurrentObject(shown.Dc, 7));
        Assert.Equal(Bits(copied), Bits(shown));
        Assert.Equal((copied.PixelsUpdated, 0L, 0L), (shown.PixelsUpdated, shown.PixelsDimmedInPlace, shown.PixelsDimmedInParallel));
        Assert.Throws<InvalidOperationException>(shown.InitializePixels);

        // Everything after the first frame reads the frozen picture, which nothing here may change.
        var stamp = new NativeSelectorStamp(new Int32Rect(20, 20, 9, 5),
            Enumerable.Range(0, 45).SelectMany(_ => new byte[] { 40, 50, 60, 200 }).ToArray());
        foreach (Int32Rect reveal in new Int32Rect[] { new(4, 4, 40, 30), new(12, 18, 17, 8), new(0, 0, width, height), Int32Rect.Empty })
        {
            copied.SetReveal(reveal);
            shown.SetReveal(reveal);
            Assert.Equal(Bits(copied), Bits(shown));
        }
        copied.SetStamps([stamp]);
        shown.SetStamps([stamp]);
        Assert.Equal(Bits(copied), Bits(shown));
        Assert.Equal(Pixels(Source(width, height)), Pixels(source));

        shown.Dispose();
        Assert.True(section.IsClosed);
        Assert.Equal(0, ReadObject(bitmap));
        Assert.Equal(IntPtr.Zero, shown.Bits);
    });

    [Fact]
    public void MemoryThatDoesNotHoldTheFrameIsRefusedAndFreed() => StaTestHost.Run(() =>
    {
        FrameSection section = Section(Source(32, 24));
        IntPtr bitmap = section.DangerousGetHandle();
        Assert.Throws<ArgumentException>(() => new NativeSelectorDib(Source(24, 32), Brushes.Black, section: section));
        Assert.True(section.IsClosed);
        Assert.Equal(0, ReadObject(bitmap));
    });

    [Fact]
    public void AFrameHandsItsMemoryOverOnceAndNotWithADifferentPicture() => StaTestHost.Run(() =>
    {
        BitmapSource source = Source(64, 48);
        using FrameSection section = Section(source);
        var frame = new FrozenFrame(source, new RectD(-30000, -30000, 64, 48), null, 0)
        {
            Section = section,
            Cursor = new CapturedCursor(new Int32Rect(4, 4, 2, 2), new byte[16], new byte[16]),
        };
        Assert.Null(frame.WithCursorToggled().TakeSection());
        FrozenFrame copy = frame with { ElapsedMilliseconds = 3 };
        Assert.Same(section, copy.TakeSection());
        Assert.Null(copy.TakeSection());
        Assert.Null(frame.TakeSection());
        Assert.False(section.IsClosed);
    });

    [Theory]
    [InlineData("native")]
    [InlineData("wpf")]
    [InlineData("native-fails")]
    [InlineData("cancelled")]
    public void ACaptureFreesTheGrabsMemoryHoweverItEnds(string how) => StaTestHost.Run(() =>
    {
        BitmapSource source = Source(80, 60);
        var bounds = new RectD(100, 100, 80, 60);
        FrameSection? section = null;
        IntPtr bitmap = IntPtr.Zero;
        using var grabbing = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim(how != "cancelled");
        int prepared = 0;
        using var coordinator = new CaptureOverlayCoordinator(
            new ScreenCaptureEngine(NullLogger<ScreenCaptureEngine>.Instance),
            new WindowCandidateService(NullLogger<WindowCandidateService>.Instance), NullLogger<CaptureOverlayCoordinator>.Instance,
            _ =>
            {
                section = Section(source);
                bitmap = section.DangerousGetHandle();
                grabbing.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
                return new FrozenFrame(source, bounds, null, 0) { Section = section };
            },
            () => bounds, _ => [])
        {
            UseNativeDibSelector = how != "wpf",
            AutoDetectWindows = () => false,
            OpenEditorAfterCapture = () => false,
            ReadPageUrls = _ => Task.FromResult<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>>(new Dictionary<IntPtr, BrowserDocumentSnapshot>()),
            ReadWindowSources = null,
            // The first call prepares the hidden window; the second comes with the frame.
            ApplyNativeCaptureExclusion = _ => ++prepared < 2 || how != "native-fails" ? true
                : throw new InvalidOperationException("Synthetic native selector failure"),
            ApplyCaptureExclusion = _ => true,
        };
        coordinator.Start(false, false, false, showSelectionGrid: false);
        Assert.True(grabbing.Wait(TimeSpan.FromSeconds(10)));
        if (how == "cancelled")
        {
            coordinator.Cancel();
            release.Set();
        }
        PinHistoryTestSupport.Await(coordinator.LastPreparationForTest);
        if (how == "native")
        {
            Assert.Equal(bitmap, coordinator.NativeOverlayForProbe!.DisplayDib!.Bitmap);
            Assert.True(ReadObject(bitmap) > 0);
            coordinator.Cancel();
        }
        else if (how != "cancelled")
        {
            // The WPF selector draws the frozen picture, so the memory goes as soon as that shows.
            Assert.True(new CoordinatorSelector(coordinator, native: false).IsVisible);
        }
        WindowDetectOverlayTests.PumpUntil(() => section!.IsClosed);
        Assert.Equal(0, ReadObject(bitmap));
        coordinator.Cancel();
    });

    [Fact]
    public void OnlyAGrabForDisplayKeepsItsMemory() => StaTestHost.Run(() =>
    {
        var engine = new ScreenCaptureEngine(NullLogger<ScreenCaptureEngine>.Instance);
        Assert.Null(engine.CaptureVirtualDesktop(includeCursor: false).TakeSection());
        FrozenFrame frame = engine.CaptureVirtualDesktopForDisplay(includeCursor: false);
        using FrameSection section = Assert.IsType<FrameSection>(frame.TakeSection());
        Assert.Equal((frame.PixelWidth, frame.PixelHeight), (section.Width, section.Height));
        var kept = new byte[section.Width * section.Height * 4];
        Marshal.Copy(section.Bits, kept, 0, kept.Length);
        Assert.True(Pixels(frame.Bitmap).AsSpan().SequenceEqual(kept));
        IntPtr bitmap = section.DangerousGetHandle();
        Assert.True(ReadObject(bitmap) > 0);
        section.Dispose();
        Assert.Equal(0, ReadObject(bitmap));
    });

    private static int ReadObject(IntPtr handle) => NativeSelectorInterop.GetObject(handle,
        Marshal.SizeOf<NativeSelectorInterop.BitmapObject>(), out _);

    /// <summary>What the grab leaves behind: a top-down bitmap in no device context, holding the frame's rows.</summary>
    private static FrameSection Section(BitmapSource source)
    {
        int width = source.PixelWidth, height = source.PixelHeight;
        var info = new NativeSelectorInterop.BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, BitCount = 32 };
        IntPtr bitmap = NativeSelectorInterop.CreateDIBSection(IntPtr.Zero, ref info, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (bitmap == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        byte[] pixels = Pixels(source);
        Marshal.Copy(pixels, 0, bits, pixels.Length);
        return new FrameSection(bitmap, bits, width, height);
    }

    // The fourth byte of a screen grab is undefined; the selector must not show it.
    private static BitmapSource Source(int width, int height)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int offset = 0; offset < pixels.Length; offset++) pixels[offset] = (byte)(offset * 7 + offset / 251);
        BitmapSource source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4);
        source.Freeze();
        return source;
    }

    private static byte[] Pixels(BitmapSource source)
    {
        var pixels = new byte[source.PixelWidth * source.PixelHeight * 4];
        source.CopyPixels(pixels, source.PixelWidth * 4, 0);
        return pixels;
    }

    private static byte[] Bits(NativeSelectorDib dib)
    {
        var pixels = new byte[dib.ByteLength];
        Marshal.Copy(dib.Bits, pixels, 0, pixels.Length);
        return pixels;
    }
}
