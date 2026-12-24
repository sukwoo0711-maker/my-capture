using System.Windows;
using System.Windows.Interop;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Interop;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>Finds windows this test opened, off screen and never activated, in the real window list.</summary>
public sealed class SourceAppWindowsTests
{
    [Fact]
    public void ReadListsTheAppsTaskbarWindowsFromTheFront() => StaTestHost.Run(() =>
    {
        string mark = "source windows " + Guid.NewGuid().ToString("N");
        var windows = new List<Window>();
        Window Open(string name, Action<Window>? prepare = null)
        {
            var window = new Window
            {
                Title = mark + name, Left = -10000, Top = -10000, Width = 200, Height = 120, ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
            };
            prepare?.Invoke(window);
            window.Show();
            windows.Add(window);
            return window;
        }
        try
        {
            IntPtr back = new WindowInteropHelper(Open("back")).Handle, front = new WindowInteropHelper(Open("front")).Handle;
            // A file name of a Mac, whose letters a capture puts together.
            Window minimized = Open("\u1107\u1169\u1100\u1169.xlsx", window => window.WindowState = WindowState.Minimized);
            // Off the taskbar: WPF keeps even an owned or a tool window on it unless told otherwise.
            _ = Open("tool", window => { window.WindowStyle = WindowStyle.ToolWindow; window.ShowInTaskbar = false; });
            _ = Open("owned", window => { window.Owner = windows[0]; window.ShowInTaskbar = false; });
            _ = Open("hidden");
            windows[^1].Hide();
            Assert.True(NativeMethods.SetWindowPos(back, front, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE));

            SourceAppWindow[] Mine(string app, string id) => [.. SourceAppWindows.Read(app, id)
                .Where(window => window.Title.StartsWith(mark, StringComparison.Ordinal))];
            SourceAppWindow[] found = Mine(Environment.ProcessPath!, string.Empty);

            Assert.Equal(new HashSet<IntPtr> { back, front, new WindowInteropHelper(minimized).Handle },
                found.Select(window => window.Handle).ToHashSet());
            Assert.Equal([front, back], found.Select(window => window.Handle).Where(handle => handle == back || handle == front));
            Assert.Equal(mark + "보고.xlsx", found.Single(window => window.Handle == new WindowInteropHelper(minimized).Handle).Title);
            Assert.Empty(Mine(@"C:\Windows\explorer.exe", string.Empty));
            Assert.Empty(Mine(string.Empty, "Contoso.Tool_8wekyb3d8bbwe!App"));
        }
        finally { foreach (Window window in Enumerable.Reverse(windows)) window.Close(); }
    });
}
