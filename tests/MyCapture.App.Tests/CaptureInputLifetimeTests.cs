using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using MyCapture.App.Capture;
using MyCapture.App.Themes;
using MyCapture.Core.Primitives;
using MyCapture.Core.Settings;
using MyCapture.Platform.Interop;
using MyCapture.Platform.Recording;
using MyCapture.Platform.Shell;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class CaptureInputLifetimeTests
{
    [Fact]
    public void WgcReusedBufferRestoresBeforeRepaintingMovingHidingAndReplacingFrames()
    {
        const int width = 86, height = 71, stride = width * 4 + 12;
        var patch = new RegionFrameGrabber.CursorHighlightPatch();
        var clean = new byte[stride * height];
        new Random(42).NextBytes(clean);
        byte[] pixels = [.. clean];
        foreach (var (x, y, pressed, changed) in new[] { (43, 30, true, true), (43, 30, false, true), (43, 30, false, false),
            (20, 18, false, true), (1, 1, true, true), (85, 70, true, true), (-8, 45, false, true), (100, 28, true, true),
            (120, 200, false, true), (300, 200, true, false) })
        {
            patch.Restore(pixels, stride);
            Assert.Equal(clean, pixels);
            if (x == 1) // A fresh frame follows a marked one, using the very same destination.
            {
                new Random(67).NextBytes(clean);
                clean.CopyTo(pixels, 0);
            }
            byte[] expected = [.. clean];
            RegionFrameGrabber.PaintRing(expected, stride, width, height, x, y, pressed);
            Assert.Equal(changed, patch.Paint(pixels, stride, width, height, (x, y, pressed)));
            Assert.Equal(expected, pixels);
        }
        Assert.True(patch.Paint(pixels, stride, width, height, (43, 30, false)));
        patch.Restore(pixels, stride);
        Assert.Equal(clean, pixels);
        Assert.True(patch.Paint(pixels, stride, width, height, null)); // Hidden: the ring is gone, once.
        Assert.False(patch.Paint(pixels, stride, width, height, null));
        Assert.Equal(clean, pixels);
    }

    [Fact]
    public void LostKeyUpAfterDesktopChangeDoesNotSwallowTextOrTheNextCommand()
    {
        var keys = new LowLevelHotkeyState();
        var modifiers = HotkeyModifiers.Control | HotkeyModifiers.Shift;
        LowLevelHotkeyClaim[] claims = [new(8, new Hotkey(modifiers, Hotkey.VkC))];
        int reads = 0;
        HotkeyModifiers Read() { reads++; return modifiers; }
        LowLevelHotkeyMatch Down() => keys.Process(Hotkey.VkC, NativeMethods.WM_KEYDOWN, claims, Read, out _);
        Assert.False(keys.Process(Hotkey.VkX, NativeMethods.WM_KEYDOWN, claims, Read, out _).Swallow);
        Assert.False(keys.Process(Hotkey.VkX, NativeMethods.WM_KEYUP, claims, Read, out _).Swallow);
        Assert.Equal(0, reads);
        Assert.Equal(8, Down().CommandId);
        modifiers = HotkeyModifiers.None;
        Assert.Equal(new LowLevelHotkeyMatch(true, null, false), Down());
        keys.ResetOnNextInput();
        Assert.False(Down().Swallow);
        keys.ResetOnNextInput();
        modifiers = HotkeyModifiers.Control | HotkeyModifiers.Shift;
        Assert.Equal(8, Down().CommandId);
        Assert.True(keys.Process(Hotkey.VkC, NativeMethods.WM_SYSKEYUP, [], Read, out _).ReleaseKey);
        Assert.False(keys.Process(Hotkey.VkC, NativeMethods.WM_KEYUP, [], Read, out _).Swallow);
        Assert.Equal(3, reads);
    }

    [Fact]
    public void WorkerCancelledAtStartupAlwaysLeavesItsDispatcher() => StaTestHost.Run(() =>
    {
        var errors = new List<Exception>();
        var completions = new List<Task>();
        for (int i = 0; i < 16; i++)
        {
            using var worker = new FreeformPreviewWorker<string, string>(Dispatcher.CurrentDispatcher, value => value,
                _ => errors.Add(new Exception("Late presentation")), errors.Add);
            worker.Submit("first");
            completions.Add(worker.Completion);
        }
        WindowDetectOverlayTests.PumpUntil(() => completions.All(task => task.IsCompletedSuccessfully));
        Assert.Empty(errors);
    });

    [Fact]
    public void ClearingHoverReleasesBothLayoutsAndAllowsTheSameTargetToReturn() => StaTestHost.Run(() =>
    {
        var hover = new NativeSelectorHoverTab(CaptureGuidePalette.Resolve());
        var area = new RectD(25, 36, 300, 200);
        void Render() => hover.Render(area, area, false, false, 1, new Size(640, 360), []);
        Render();
        var size = Assert.IsType<string>(hover.SizeTextForTest);
        var layout = hover.LabelLayout;
        hover.Clear();
        hover.Clear();
        Assert.Null(hover.SizeTextForTest);
        Assert.Null(hover.LabelLayout);
        Render();
        Assert.Equal(size, hover.SizeTextForTest);
        Assert.NotSame(layout, hover.LabelLayout);
        hover.Clear();
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ContinuousCaptureDoesNotActivateOnClickAndReleasesKeyboardRouteWhenHidden(bool available) => StaTestHost.Run(() =>
    {
        using var router = new ReceiptKeyboardRouter(_ => new Registrar(available));
        var window = new ContinuousCaptureWindow(new RectD(24, 24, 340, 110), "Ctrl+Shift+C", _ => throw new Exception(),
            () => throw new Exception(), (_, _) => throw new Exception(), _ => throw new Exception())
        {
            KeyboardRouter = router, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000
        };
        try
        {
            window.Show();
            var hwnd = new WindowInteropHelper(window).Handle;
            Assert.Equal(3, SendMessage(hwnd, 0x0021, hwnd, (0x0201 << 16) | 1)); // WM_MOUSEACTIVATE
            Assert.Equal(available, router.IsRegisteredFor(window));
            Assert.Equal(!available, window.ShowInTaskbar);
            if (available)
                Assert.NotEqual(0, NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64() & NativeMethods.WS_EX_NOACTIVATE);
            var panel = Assert.IsType<StackPanel>(Assert.IsType<Border>(window.Content).Child);
            Assert.Contains(available ? "Alt+Q" : "Alt+Tab", Assert.IsType<string>(panel.ToolTip));
            Assert.All(panel.Children.OfType<Button>(), button => Assert.False(button.Focusable));
            window.Hide();
            Assert.False(router.IsRegisteredFor(window));
            window.Show();
            Assert.Equal(available, router.IsRegisteredFor(window));
        }
        finally { window.Close(); }
        Assert.False(router.IsRegisteredFor(window));
    });

    private sealed class Registrar(bool available) : IHotkeyRegistrar
    {
        public bool TryRegister(int id, Hotkey hotkey, out int errorCode, out string errorMessage)
        {
            errorCode = available ? 0 : 1409;
            errorMessage = string.Empty;
            return available;
        }
        public void Unregister(int id) { }
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, int message, nint wParam, nint lParam);
}
