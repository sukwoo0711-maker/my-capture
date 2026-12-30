using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class ScrollPaneWindowTests
{
    private const uint VisibleChild = 0x50000000, Wheel = 0x020A, TopIndex = 0x018E;

    // A private, never-activated desktop lets WindowFromPoint perform a real hit test without
    // competing with the user, another test's windows, or sending input to a visible app.
    [Fact]
    public void WheelStaysWithTheSelectedListAndDoesNotFollowAReplacementUnderTheSameRoot() => OnItsOwnDesktop(_ => TestPanes());

    [Fact]
    public void HiddenPointer_IsOverNothingWhileTheWheelStillReachesTheList() => OnItsOwnDesktop(TestHiddenPointer);

    // The real wheel is turned nowhere in the tests.
    [Fact]
    public void WindowOfWpf_GetsTheRealWheelOneNotchAtATime() => OnItsOwnDesktop(_ =>
    {
        IntPtr root = Create("STATIC", 0x90000000, 0, 400, 0);
        try
        {
            Create("LISTBOX", VisibleChild, 0, 200, root);
            Create(CopyOfAList("HwndWrapper[MyCapture.App.Tests;;ScrollPaneWindowTests]"), VisibleChild, 200, 200, root);
            var input = new NativeScrollInputSink();
            IScrollInputSink list = input.BindTarget(root, new PointD(55, 60))!, wpf = input.BindTarget(root, new PointD(255, 60))!;
            Assert.Equal((false, false, true, true), (list.HasPointer, list.TurnsOneByOne, wpf.HasPointer, wpf.TurnsOneByOne));
        }
        finally { Assert.True(DestroyWindow(root)); }
    });

    private static void OnItsOwnDesktop(Action<IntPtr> test)
    {
        IntPtr desktop = CreateDesktopW($"capture-scroll-{Guid.NewGuid():N}", 0, 0, 0, 0xC3, 0);
        if (desktop == IntPtr.Zero) throw new Win32Exception();
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (!SetThreadDesktop(desktop)) throw new Win32Exception();
                test(desktop);
            }
            catch (Exception e) { failure = ExceptionDispatchInfo.Capture(e); }
        });
        thread.Start();
        thread.Join();
        // Windows itself may keep a thread there, and then the desktop goes with this process.
        CloseDesktop(desktop);
        failure?.Throw();
    }

    private static IntPtr Create(string type, uint style, int x, int width, IntPtr owner)
    {
        IntPtr hwnd = CreateWindowExW(0, type, "", style, x, 0, width, 150, owner, 0, 0, 0);
        if (hwnd == IntPtr.Zero) throw new Win32Exception();
        return hwnd;
    }

    private static void TestHiddenPointer(IntPtr desktop)
    {
        IntPtr root = Create("STATIC", 0x90000000, 0, 400, 0);
        try
        {
            IntPtr list = Create("LISTBOX", VisibleChild, 0, 200, root), beside = Create("LISTBOX", VisibleChild, 200, 200, root);
            // The nearest place beside the pointer belongs to another list.
            foreach (PointD click in new[] { new PointD(55, 60), new PointD(196, 60) })
            {
                var capture = Assert.IsType<NativeScrollInputSink>(new NativeScrollInputSink().BindTarget(root, click));
                Assert.Equal(list, OtherProgramFinds(click));
                Assert.True(capture.Shield.Put(new() { X = (int)click.X, Y = (int)click.Y }));

                // The pointer is over the shield, and the app still finds the window and the list below it.
                IntPtr shield = OtherProgramFinds(click);
                Assert.DoesNotContain(shield, new[] { IntPtr.Zero, root, list, beside });
                Assert.Equal(0x08200088, GetWindowLongW(shield, -20) & 0x08280088);
                Assert.Equal((true, root), (capture.TargetMatches(root, click), new WindowTitleService().ResolveAt(click)?.Handle));

                // Another program that looks up the place of the wheel finds the list as well.
                Assert.True(capture.ScrollDown(root, click, 3));
                Assert.True(PeekMessageW(out Message message, 0, Wheel, Wheel, 1));
                var place = new PointD((short)message.LParam.ToInt64(), (short)(message.LParam.ToInt64() >> 16));
                Assert.Equal((list, list), (message.Window, OtherProgramFinds(place)));
                Assert.InRange(Math.Abs(place.X - click.X) + Math.Abs(place.Y - click.Y), 1, 12);

                // Waiting for a modifier to be released must not leave a click shield behind.
                capture.UncoverPointer();
                Assert.Equal(list, OtherProgramFinds(click));
                Assert.True(capture.Shield.Put(new() { X = (int)click.X, Y = (int)click.Y }));
                capture.ReturnPointer();
                Assert.Equal(list, OtherProgramFinds(click));
                Assert.True(capture.ScrollDown(root, click, 3));
                Assert.True(PeekMessageW(out message, 0, Wheel, Wheel, 1));
                Assert.Equal((click.X, click.Y), ((short)message.LParam.ToInt64(), (short)(message.LParam.ToInt64() >> 16)));
            }
        }
        finally { Assert.True(DestroyWindow(root)); }

        IntPtr OtherProgramFinds(PointD point)
        {
            IntPtr found = 0;
            var other = new Thread(() =>
            {
                if (SetThreadDesktop(desktop)) found = WindowFromPoint(new() { X = (int)point.X, Y = (int)point.Y });
            });
            other.Start();
            other.Join();
            return found;
        }
    }

    private static void TestPanes()
    {
        IntPtr root = Create("STATIC", 0x90000000, 0, 400, 0);
        try
        {
            IntPtr panel = Create("STATIC", VisibleChild, 20, 360, root);
            IntPtr left = Create("LISTBOX", VisibleChild | 0x00200000, 0, 180, panel);
            IntPtr right = Create("LISTBOX", VisibleChild | 0x00200000, 180, 180, panel);
            foreach (IntPtr list in new[] { left, right })
                for (int i = 0; i < 150; i++)
                    Assert.Equal(i, SendMessageW(list, 0x0180, 0, "row").ToInt32());

            var input = new NativeScrollInputSink();
            PointD click = new(55, 60);
            IScrollInputSink? capture = input.BindTarget(root, click);
            Assert.NotNull(capture);
            Assert.True(capture.ScrollDown(root, click, 3));
            Assert.True(PeekMessageW(out Message message, 0, Wheel, Wheel, 1));
            Assert.Equal(left, message.Window);
            Assert.Equal(-360, (short)(message.WParam.ToInt64() >> 16));
            DispatchMessageW(ref message);
            Assert.True(SendMessageW(left, TopIndex, 0, null).ToInt32() > 0);
            Assert.Equal(0, SendMessageW(right, TopIndex, 0, null).ToInt32());

            // The splitter moved after the first frame. Both panes have the same PID and root.
            Assert.True(MoveWindow(left, 180, 0, 180, 150, false));
            Assert.True(MoveWindow(right, 0, 0, 180, 150, false));
            Assert.False(capture.TargetMatches(root, click));
            Assert.False(capture.ScrollDown(root, click, 3));
            Assert.False(PeekMessageW(out _, 0, Wheel, Wheel, 1));
            IScrollInputSink? next = input.BindTarget(root, click);
            Assert.NotNull(next);
            Assert.True(next.ScrollDown(root, click, 3));
            Assert.True(PeekMessageW(out message, 0, Wheel, Wheel, 1));
            Assert.Equal(right, message.Window);
        }
        finally { Assert.True(DestroyWindow(root)); }
    }

    private static string CopyOfAList(string name)
    {
        var type = new WindowClass { Size = Marshal.SizeOf<WindowClass>() };
        if (!GetClassInfoExW(0, "LISTBOX", ref type)) throw new Win32Exception();
        type.Name = Marshal.StringToHGlobalUni(name);
        try { return RegisterClassExW(ref type) != 0 ? name : throw new Win32Exception(); }
        finally { Marshal.FreeHGlobal(type.Name); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowClass
    {
        internal int Size;
        internal uint Style;
        internal IntPtr Procedure;
        internal int ClassExtra, WindowExtra;
        internal IntPtr Instance, Icon, Cursor, Background, Menu, Name, SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { internal int X, Y; }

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
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetClassInfoExW(IntPtr instance, string name, ref WindowClass type);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WindowClass type);
    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")]
    private static extern int GetWindowLongW(IntPtr hwnd, int index);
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
