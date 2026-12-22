using System.Diagnostics;
using MyCapture.Core.Settings;
using MyCapture.Platform.Interop;
using MyCapture.Platform.Shell;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// Windows removes a low-level hook that once answered too late and tells nobody. The shortcut then goes to
/// the other program until the hook is installed again, which happens after an unlock and after a resume.
/// </summary>
/// <remarks>No key is sent. The chord uses F24, which no keyboard has, so a real key press is never swallowed.</remarks>
public sealed class HotkeyHookRecoveryTests
{
    private const int CommandId = 0x7103;
    private static readonly Hotkey Chord = new(HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x87);

    [Theory]
    [InlineData(NativeMethods.WM_WTSSESSION_CHANGE, 8)] // WTS_SESSION_UNLOCK
    [InlineData(NativeMethods.WM_POWERBROADCAST, NativeMethods.PBT_APMRESUMEAUTOMATIC)]
    public void AHookThatWindowsDroppedIsInstalledAgain(uint message, int reason) => StaTestHost.Run(() =>
    {
        using var window = new NativeMessageWindow();
        using var keys = new LowLevelKeyboardHotkeyOverride(window);
        Assert.True(keys.TryClaim(CommandId, Chord));
        IntPtr first = keys.HookForTest;
        Assert.NotEqual(IntPtr.Zero, first);
        Assert.True(NativeMethods.UnhookWindowsHookEx(first));

        Assert.True(window.Post(message, new IntPtr(reason), IntPtr.Zero));
        WindowDetectOverlayTests.PumpUntil(() => keys.HookForTest != first);
        // Windows removes only a hook that is really installed.
        Assert.True(NativeMethods.UnhookWindowsHookEx(keys.HookForTest));

        keys.Release(CommandId);
        Assert.Equal(IntPtr.Zero, keys.HookForTest);
        // Without a claim nothing listens, so the next resume installs nothing.
        Assert.True(window.Post(message, new IntPtr(reason), IntPtr.Zero));
        Settle();
        Assert.Equal(IntPtr.Zero, keys.HookForTest);
    });

    [Fact]
    public void AWorkingHookIsReplacedWithoutLeavingTheOldOneBehind() => StaTestHost.Run(() =>
    {
        using var window = new NativeMessageWindow();
        using var keys = new LowLevelKeyboardHotkeyOverride(window);
        Assert.True(keys.TryClaim(CommandId, Chord));
        IntPtr first = keys.HookForTest;
        Assert.True(window.Post(NativeMethods.WM_WTSSESSION_CHANGE, new IntPtr(8), IntPtr.Zero));
        WindowDetectOverlayTests.PumpUntil(() => keys.HookForTest != first);
        IntPtr second = keys.HookForTest;
        Assert.NotEqual(IntPtr.Zero, second);
        Settle();
        Assert.False(NativeMethods.UnhookWindowsHookEx(first), "The replaced hook was still installed.");

        // Going to sleep is no reason to touch it.
        Assert.True(window.Post(NativeMethods.WM_POWERBROADCAST, new IntPtr(4), IntPtr.Zero)); // PBT_APMSUSPEND
        Settle();
        Assert.Equal(second, keys.HookForTest);
    });

    /// <summary>Lets a posted message and the hook thread's answer to it go by.</summary>
    private static void Settle()
    {
        var elapsed = Stopwatch.StartNew();
        WindowDetectOverlayTests.PumpUntil(() => elapsed.ElapsedMilliseconds > 100);
    }
}
