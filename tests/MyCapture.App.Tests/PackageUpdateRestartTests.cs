using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Updates;
using MyCapture.Core.Settings;
using MyCapture.Platform.Shell;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>A Store update closes the app. Windows starts it again, in the tray, only because it asked before.</summary>
public sealed class PackageUpdateRestartTests
{
    [Theory]
    [InlineData(UpdateChannel.Store, 1)]
    [InlineData(UpdateChannel.GitHubInstall, 0)] // Its installer starts the app again itself.
    [InlineData(UpdateChannel.Portable, 0)]
    [InlineData(UpdateChannel.None, 0)]
    public void OnlyTheStoreBuildAsksWindowsToStartItAgain(UpdateChannel channel, int expected)
    {
        var requests = new List<(string Arguments, uint Flags)>();
        Func<string, uint, int> register = PackageUpdateRestart.RegisterRestart;
        PackageUpdateRestart.RegisterRestart = (arguments, flags) => { requests.Add((arguments, flags)); return 0; };
        try { App.RequestRestartAfterUpdate(channel, NullLogger.Instance); }
        finally { PackageUpdateRestart.RegisterRestart = register; }

        // The switch keeps the new process in the tray, and a second quiet process ends without a trace.
        // 1 = no crash, 2 = no hang, 8 = no reboot: only an update brings it back.
        Assert.Equal(Enumerable.Repeat((StartupRegistrationService.BackgroundSwitch, 11u), expected), requests);
    }

    [Fact]
    public void WindowsKeepsTheRequest()
    {
        using Process self = Process.GetCurrentProcess();
        try
        {
            Assert.True(PackageUpdateRestart.Request(StartupRegistrationService.BackgroundSwitch));
            var line = new StringBuilder(256);
            uint length = (uint)line.Capacity;
            Assert.Equal(0, GetApplicationRestartSettings(self.Handle, line, ref length, out uint flags));
            Assert.Equal(StartupRegistrationService.BackgroundSwitch, line.ToString());
            Assert.Equal(11u, flags);
        }
        finally { _ = UnregisterApplicationRestart(); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetApplicationRestartSettings(IntPtr process, StringBuilder line, ref uint length, out uint flags);

    [DllImport("kernel32.dll")]
    private static extern int UnregisterApplicationRestart();
}
