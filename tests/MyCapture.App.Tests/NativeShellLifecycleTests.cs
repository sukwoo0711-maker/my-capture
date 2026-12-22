using System.IO;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.Platform.Interop;
using MyCapture.Platform.Shell;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class NativeShellLifecycleTests
{
    [Fact]
    public void MessageWindow_IsHiddenTopLevel_AndReceivesBroadcast() => StaTestHost.Run(() =>
    {
        using var window = new NativeMessageWindow();
        bool enumerated = false;
        NativeMethods.EnumWindows((handle, _) =>
        {
            enumerated |= handle == window.Handle;
            return true;
        }, IntPtr.Zero);
        Assert.True(enumerated);
        Assert.False(NativeMethods.IsWindowVisible(window.Handle));
        uint message = NativeMethods.RegisterWindowMessage("MyCapture.Test." + Guid.NewGuid());
        bool received = false;
        window.MessageReceived += (_, args) => received |= args.Message == message;
        Assert.True(NativeMethods.PostMessage(new IntPtr(0xffff), message, IntPtr.Zero, IntPtr.Zero));
        Pump();
        Assert.True(received);
    });

    [Theory]
    [InlineData(NativeMethods.NIN_SELECT)]
    [InlineData(NativeMethods.WM_LBUTTONDBLCLK)]
    public void TrayActivation_ReturnsFromNativeCallbackBeforeOpeningGallery(int notification) => StaTestHost.Run(() =>
    {
        using var window = new NativeMessageWindow();
        string root = Path.Combine(AppContext.BaseDirectory, "Assets");
        using var tray = new TrayIconService(window,
            new TrayIconAssets(Path.Combine(root, "tray-idle.ico"), Path.Combine(root, "tray-capturing.ico"),
                Path.Combine(root, "tray-busy.ico"), Path.Combine(root, "tray-error.ico")),
            NullLogger<TrayIconService>.Instance);
        bool activated = false;
        bool returnedBeforeActivation = false;
        tray.GalleryRequested += (_, _) => activated = true;
        window.MessageReceived += (_, args) =>
        {
            if (args.Message == NativeMethods.NOTIFYICON_CALLBACK_MESSAGE)
            {
                returnedBeforeActivation = !activated;
            }
        };
        Assert.True(window.Post(NativeMethods.NOTIFYICON_CALLBACK_MESSAGE, IntPtr.Zero,
            new IntPtr(notification)));
        Pump();
        Assert.True(returnedBeforeActivation);
        Assert.True(activated);
    });

    [Fact]
    public void TrayPointer_IsReportedOncePerVisitAndNotWhenItOnlyCrossesTheIcon() => StaTestHost.Run(() =>
    {
        using var window = new NativeMessageWindow();
        string root = Path.Combine(AppContext.BaseDirectory, "Assets");
        using var tray = new TrayIconService(window,
            new TrayIconAssets(Path.Combine(root, "tray-idle.ico"), Path.Combine(root, "tray-capturing.ico"),
                Path.Combine(root, "tray-busy.ico"), Path.Combine(root, "tray-error.ico")),
            NullLogger<TrayIconService>.Instance);
        int visits = 0;
        tray.PointerSettled += (_, _) => visits++;
        void Move(params long[] times)
        {
            foreach (long time in times) tray.NotePointer(time);
            Pump();
        }

        Move(1_000, 1_020, 1_059);
        Assert.Equal(0, visits);
        Move(5_000, 5_030);
        Assert.Equal(0, visits);
        Move(5_060, 5_100);
        Assert.Equal(1, visits);
        // Resting on the icon sends nothing, so a short silence is still the same visit.
        Move(5_600);
        Assert.Equal(1, visits);
        Move(7_000, 7_080);
        Assert.Equal(2, visits);
        // A quick click presses before the pointer has rested.
        tray.NotePointer(9_000);
        tray.NotePointer(9_010, pressed: true);
        tray.NotePointer(9_200);
        Pump();
        Assert.Equal(3, visits);

        // The taskbar's own message leads there too.
        Thread.Sleep(TrayIconService.PointerLeftMs + 20);
        Assert.True(window.Post(NativeMethods.NOTIFYICON_CALLBACK_MESSAGE, IntPtr.Zero, new IntPtr(NativeMethods.WM_MOUSEMOVE)));
        Pump();
        Assert.Equal(3, visits);
        Thread.Sleep(TrayIconService.PointerSettledMs + 20);
        Assert.True(window.Post(NativeMethods.NOTIFYICON_CALLBACK_MESSAGE, IntPtr.Zero, new IntPtr(NativeMethods.WM_MOUSEMOVE)));
        Pump();
        Assert.Equal(4, visits);
    });

    [Fact]
    public void TrayBeforeInitialize_ReportsItSoStartupWorkCanSkipIconUpdates() => StaTestHost.Run(() =>
    {
        // Startup expires history before the icon is added; App.MaintainHistory checks this
        // instead of calling SetCaptureCount, which throws until Initialize.
        using var window = new NativeMessageWindow();
        string root = Path.Combine(AppContext.BaseDirectory, "Assets");
        using var tray = new TrayIconService(window,
            new TrayIconAssets(Path.Combine(root, "tray-idle.ico"), Path.Combine(root, "tray-capturing.ico"),
                Path.Combine(root, "tray-busy.ico"), Path.Combine(root, "tray-error.ico")),
            NullLogger<TrayIconService>.Instance);

        Assert.False(tray.IsInitialized);
        Assert.Throws<InvalidOperationException>(() => tray.SetCaptureCount(1));
    });

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }
}
