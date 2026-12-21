using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyCapture.App.Capture;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Core.Settings;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class NativeColorPreviewTests
{
    [Theory]
    [InlineData(ColorFormat.Hex)]
    [InlineData(ColorFormat.Rgb)]
    [InlineData(ColorFormat.Hsl)]
    public void ToolbarColourLensFollowsLastPixelAndKeyboardWithNormalMagnifierOff(ColorFormat format) => Run(f =>
    {
        f.Owner.ReadColorFormat = () => format;
        f.SelectColor();
        f.Move(0, 0);
        f.WaitForLens(format);
        for (int x = 1; x < 640; x++) f.Move(x, 359);
        f.WaitForLens(format);
        Assert.True(f.Chrome.PreviewChipBounds.IsEmpty);
        Assert.False(f.Chrome.PreviewLensBounds.IsEmpty);
        Assert.True(f.Owner.HandleKey(Key.Left, ModifierKeys.None));
        Assert.Equal(new PointD(638, 359), f.Pointer);
        f.WaitForLens(format);
        Assert.True(f.Owner.HandleKey(Key.Enter, ModifierKeys.None));
        Assert.Equal(Value(638, 359, format), Assert.Single(f.Copies));
        Assert.True(f.Owner.IsClosed);
        Assert.False(f.Chrome.ColorPreviewVisible);
        Assert.Equal(0, f.Owner.LiveOwnedNativeHandles);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BusyLensCannotDelayClickOrReplaceTheNextMode(bool click) => Run(f =>
    {
        using var release = new ManualResetEventSlim();
        Thread? renderer = null;
        int timedOut = 0;
        f.Chrome.BeforePreviewRenderForTest = () =>
        {
            Volatile.Write(ref renderer, Thread.CurrentThread);
            if (!release.Wait(TimeSpan.FromSeconds(8))) Interlocked.Exchange(ref timedOut, 1);
        };
        try
        {
            f.SelectColor();
            Wait(() => Volatile.Read(ref renderer) is not null);
            Assert.NotSame(Thread.CurrentThread, renderer);
            for (int x = 120; x < 420; x++) f.Move(x, 205);
            Assert.Equal(new PointD(419, 205), f.Owner.EffectivePointer);
            Assert.False(f.Chrome.ColorPreviewVisible);
            if (click)
            {
                // The message names the earlier pressed pixel. The pointer has already moved.
                _ = SendMessage(f.Owner.Handle, 0x201, 1, 72 | (201 << 16));
                Assert.Equal(Value(72, 201, ColorFormat.Hex), Assert.Single(f.Copies));
                Assert.True(f.Owner.IsClosed);
            }
            else
            {
                Assert.True(f.Owner.HandleKey(Key.C, ModifierKeys.None));
                Assert.Equal(CaptureSelectorMode.Capture, f.Owner.Mode);
                Assert.Empty(f.Copies);
            }
            Assert.Equal(0, Volatile.Read(ref timedOut));
        }
        finally { release.Set(); }
        Wait(() => !renderer!.IsAlive);
        Assert.Null(f.Chrome.PresentedColorForTest);
        Assert.True(f.Chrome.PreviewLensBounds.IsEmpty);
    });

    [Fact]
    public void SwitchingToFreeformRetiresColourBeforeAnyStroke() => Run(f =>
    {
        f.SelectColor();
        f.Move(184, 216);
        f.WaitForLens(ColorFormat.Hex);
        Assert.True(f.Owner.HandleKey(Key.F, ModifierKeys.None));
        Assert.Equal(CaptureSelectorMode.Freeform, f.Owner.Mode);
        Assert.False(f.Chrome.ColorPreviewVisible);
        Assert.True(f.Chrome.PreviewLensBounds.IsEmpty);
        Assert.Null(f.Chrome.PresentedColorForTest);
        f.SelectColor();
        f.Move(200, 180);
        f.WaitForLens(ColorFormat.Hex);
        Assert.True(f.Owner.HandleKey(Key.Escape, ModifierKeys.None));
        Assert.Empty(f.Copies);
        Assert.False(f.Chrome.ColorPreviewVisible);
    });

    [Fact]
    public void FailedLensRestoresWpfAtRestAndStillCopiesTheSelectedPixel() => Run(f =>
    {
        f.Chrome.BeforePreviewRenderForTest = () => throw new InvalidOperationException("fixture");
        f.SelectColor();
        Wait(() => f.Chrome.PreviewUnavailableForTest && !f.Chrome.IsMagnifierParkedForTest &&
            f.Chrome.MagnifierForTest!.ColorMode);
        _ = f.Chrome.MagnifierForTest!.DrawingForTest;
        Assert.StartsWith(Value(100, 120, ColorFormat.Hex), f.Chrome.MagnifierForTest.ColorReadoutForTest);
        f.Owner.ConfirmCurrent();
        Assert.Equal(Value(100, 120, ColorFormat.Hex), Assert.Single(f.Copies));
    });

    [Fact]
    public void SystemEyedropperUsesTheSameTipAtEachDpiAndReleasesBothCursors() => Run(f =>
    {
        f.SelectColor();
        IntPtr first = CursorAt(102, 1);
        Assert.Equal(first, CursorAt(128, 1));
        IntPtr second = CursorAt(482, 1.5);
        Assert.NotEqual(first, second);
        Assert.Equal(first, CursorAt(80, 1));
        f.Owner.Close();
        Assert.NotEqual(first, NativeSelectorInterop.GetCursor());
        Assert.Equal(0, f.Owner.LiveOwnedNativeHandles);

        IntPtr CursorAt(int x, double scale)
        {
            f.Move(x, 160);
            Assert.Equal(1, SendMessage(f.Owner.Handle, 0x20, f.Owner.Handle, 0x02000001));
            var cursor = NativeSelectorInterop.GetCursor();
            Assert.NotEqual(IntPtr.Zero, cursor);
            Assert.True(GetIconInfo(cursor, out var icon));
            try
            {
                Assert.Equal(0, icon.IsIcon);
                var pad = (uint)Math.Ceiling(2 * scale) + 1;
                Assert.Equal(pad, icon.HotspotX);
                Assert.Equal((uint)Math.Ceiling(15.4 * 1.2 * scale + 2 * pad) + 1 - pad, icon.HotspotY);
            }
            finally
            {
                NativeSelectorInterop.DeleteObject(icon.Mask);
                NativeSelectorInterop.DeleteObject(icon.Color);
            }
            return cursor;
        }
    });

    private static string Value(int x, int y, ColorFormat format) =>
        ColorSampleFormatter.Format((byte)x, (byte)y, (byte)(x + y), format);

    private static void Run(Action<Fixture> test) => StaTestHost.Run(() =>
    {
        try
        {
            using var fixture = new Fixture();
            fixture.Owner.Show();
            Wait(() => fixture.Owner.IsChromeReady);
            fixture.Chrome = Assert.IsType<NativeSelectorChrome>(fixture.Owner.Chrome);
            test(fixture);
            Assert.Empty(fixture.Failures);
        }
        finally { NativeSelectorChromeCache.Trim(); }
    });

    private sealed class Fixture : IDisposable
    {
        internal NativeCaptureOverlay Owner { get; }
        internal NativeSelectorChrome Chrome { get; set; } = null!;
        internal List<Exception> Failures { get; } = [];
        internal PointD Pointer { get; private set; } = new(100, 120);
        internal List<string> Copies { get; } = [];

        internal Fixture()
        {
            var bounds = new RectD(0, 0, 640, 360);
            var left = new RectD(0, 0, 320, 360);
            var right = new RectD(320, 0, 320, 360);
            var pixels = new byte[640 * 360 * 4];
            for (int y = 0; y < 360; y++)
            for (int x = 0; x < 640; x++)
            {
                int address = (y * 640 + x) * 4;
                pixels[address] = (byte)(x + y);
                pixels[address + 1] = (byte)y;
                pixels[address + 2] = (byte)x;
            }
            var image = BitmapSource.Create(640, 360, 96, 96, PixelFormats.Bgr32, null, pixels, 640 * 4);
            image.Freeze();
            Owner = new NativeCaptureOverlay(bounds, false, false)
            {
                ReadMonitors = () => [new MonitorInfo("a", left, left, 96, true), new MonitorInfo("b", right, right, 144, false)],
                ReadCursor = () => Pointer,
                PlaceCursor = point => { Pointer = point; return true; },
                CopyColorText = value => { Copies.Add(value); return Task.FromResult(true); },
            };
            Owner.Failed += Failures.Add;
            Owner.AttachFrame(new FrozenFrame(image, bounds, null, 0));
        }

        internal void SelectColor()
        {
            Owner.ModeBar.ColorButton.IsChecked = true;
            Assert.Equal(CaptureSelectorMode.Color, Owner.Mode);
        }

        internal void Move(int x, int y)
        {
            Pointer = new PointD(x, y);
            _ = SendMessage(Owner.Handle, 0x200, 0, x | (y << 16));
        }

        internal void WaitForLens(ColorFormat format)
        {
            Wait(() => Chrome.ColorPreviewVisible && Chrome.PresentedPointerForTest == Pointer);
            Assert.StartsWith(Value((int)Pointer.X, (int)Pointer.Y, format), Chrome.PresentedColorForTest);
        }

        public void Dispose() => Owner.Dispose();
    }

    private static void Wait(Func<bool> ready)
    {
        var watch = Stopwatch.StartNew();
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) => { if (ready() || watch.ElapsedMilliseconds > 5000) frame.Continue = false; };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Assert.True(ready());
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetIconInfo(IntPtr cursor, out NativeSelectorInterop.IconInfo icon);
}
