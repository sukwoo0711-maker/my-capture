using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class ScrollPaneWindowTests
{
    // A private, never-activated desktop lets WindowFromPoint perform a real hit test without
    // competing with the user, another test's windows, or sending input to a visible app.
    [Fact]
    public void WheelStaysWithTheSelectedListAndDoesNotFollowAReplacementUnderTheSameRoot()
    {
        IntPtr desktop = CreateDesktopW($"capture-scroll-{Guid.NewGuid():N}", 0, 0, 0, 0xC3, 0);
        if (desktop == IntPtr.Zero) throw new Win32Exception();
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (!SetThreadDesktop(desktop)) throw new Win32Exception();
                TestPanes();
            }
            catch (Exception e) { failure = ExceptionDispatchInfo.Capture(e); }
        });
        thread.Start();
        thread.Join();
        Assert.True(CloseDesktop(desktop));
        failure?.Throw();
    }

    private static void TestPanes()
    {
        const uint visibleChild = 0x50000000, wheel = 0x020A, topIndex = 0x018E;
        IntPtr Create(string type, uint style, int x, int width, IntPtr owner)
        {
            IntPtr hwnd = CreateWindowExW(0, type, "", style, x, 0, width, 150, owner, 0, 0, 0);
            if (hwnd == IntPtr.Zero) throw new Win32Exception();
            return hwnd;
        }
        IntPtr root = Create("STATIC", 0x90000000, 0, 400, 0);
        try
        {
            IntPtr panel = Create("STATIC", visibleChild, 20, 360, root);
            IntPtr left = Create("LISTBOX", visibleChild | 0x00200000, 0, 180, panel);
            IntPtr right = Create("LISTBOX", visibleChild | 0x00200000, 180, 180, panel);
            foreach (IntPtr list in new[] { left, right })
                for (int i = 0; i < 150; i++)
                    Assert.Equal(i, SendMessageW(list, 0x0180, 0, "row").ToInt32());

            var input = new NativeScrollInputSink();
            PointD click = new(55, 60);
            IScrollInputSink? capture = input.BindTarget(root, click);
            Assert.NotNull(capture);
            Assert.True(capture.ScrollDown(root, click, 3));
            Assert.True(PeekMessageW(out Message message, 0, wheel, wheel, 1));
            Assert.Equal(left, message.Window);
            Assert.Equal(-360, (short)(message.WParam.ToInt64() >> 16));
            DispatchMessageW(ref message);
            Assert.True(SendMessageW(left, topIndex, 0, null).ToInt32() > 0);
            Assert.Equal(0, SendMessageW(right, topIndex, 0, null).ToInt32());

            // The splitter moved after the first frame. Both panes have the same PID and root.
            Assert.True(MoveWindow(left, 180, 0, 180, 150, false));
            Assert.True(MoveWindow(right, 0, 0, 180, 150, false));
            Assert.False(capture.TargetMatches(root, click));
            Assert.False(capture.ScrollDown(root, click, 3));
            Assert.False(PeekMessageW(out _, 0, wheel, wheel, 1));
            IScrollInputSink? next = input.BindTarget(root, click);
            Assert.NotNull(next);
            Assert.True(next.ScrollDown(root, click, 3));
            Assert.True(PeekMessageW(out message, 0, wheel, wheel, 1));
            Assert.Equal(right, message.Window);
        }
        finally { Assert.True(DestroyWindow(root)); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        internal IntPtr Window;
        internal uint Id;
        internal IntPtr WParam, LParam;
        internal uint Time;
        internal int X, Y;
        internal uint Private;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktopW(string name, IntPtr device, IntPtr mode, uint flags, uint access, IntPtr security);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint ex, string type, string name, uint style, int x, int y,
        int w, int h, IntPtr owner, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern bool MoveWindow(IntPtr hwnd, int x, int y, int w, int h, bool repaint);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageW(IntPtr hwnd, uint msg, IntPtr wParam, string? text);
    [DllImport("user32.dll")]
    private static extern bool PeekMessageW(out Message msg, IntPtr hwnd, uint min, uint max, uint flags);
    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref Message msg);
}
