using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Pinning;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Primitives;
using MyCapture.Core.Settings;
using MyCapture.Platform.Display;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// "Close all" of a pin's menu: it says how to take it back, and one "Reopen closed pin" brings every pin back.
/// </summary>
public sealed class PinCloseAllTests : KoreanCaptionTest
{
    private static readonly RectD OffscreenArea = new(-12000, -12000, 1600, 1000);
    private static readonly MonitorInfo Offscreen = new("CLOSEALL-OFFSCREEN", OffscreenArea, OffscreenArea, 96, false);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnePressBringsEveryPinBackAsItWas(bool light) => Run(light, manager =>
    {
        var told = new List<int>();
        manager.AllPinsClosed += told.Add;
        manager.PinImage(Picture(30, 20)).Close();
        PinWindow[] pins = [manager.PinImage(Picture(120, 80)), manager.PinImage(Picture(90, 60)), manager.PinImage(Picture(60, 40))];
        Assert.All(pins, pin => Assert.Equal(light, pin.IsNativeHosted));
        BitmapSource[] pictures = pins.Select(pin => pin.PinnedContent.Image).ToArray();
        var places = pins.Select(pin => pin.PhysicalBounds).ToArray();
        pins[0].State.SetOpacity(0.6);

        CloseAllFromMenu(pins[1]);

        Assert.All(pins, pin => Assert.True(pin.IsClosed));
        Assert.Equal(0, manager.Count);
        Assert.Equal([3], told);
        Assert.Equal(4, manager.ClosedCount);

        var activated = new List<PinWindow>();
        manager.ActivatePinForTest = activated.Add;
        PinWindow? top = PinHistoryTestSupport.Restore(manager);

        PinWindow[] back = manager.SnapshotOpenPinWindows().Reverse().ToArray();
        Assert.Equal(3, back.Length);
        for (int i = 0; i < back.Length; i++)
        {
            Assert.Equal(light, back[i].IsNativeHosted);
            Assert.True(back[i].IsShown);
            PinHistoryTestSupport.EqualPixels(pictures[i], back[i].PinnedContent.Image);
            Assert.InRange(back[i].PhysicalBounds.Left, places[i].Left - 1, places[i].Left + 1);
            Assert.InRange(back[i].PhysicalBounds.Top, places[i].Top - 1, places[i].Top + 1);
            Assert.InRange(back[i].PhysicalBounds.Right, places[i].Right - 1, places[i].Right + 1);
            Assert.InRange(back[i].PhysicalBounds.Bottom, places[i].Bottom - 1, places[i].Bottom + 1);
        }
        Assert.Equal(0.6, back[0].State.Opacity, 6);
        // Only the top one takes the keys, as a single reopened pin does.
        Assert.Same(back[^1], top);
        Assert.Equal([top!], activated);

        // The pin closed before them is still the next one.
        Assert.Equal(1, manager.ClosedCount);
        Assert.Equal(30, PinHistoryTestSupport.Restore(manager)!.PinnedContent.PixelWidth);
        Assert.Null(PinHistoryTestSupport.Restore(manager));
        Assert.Equal([3], told);
    });

    [Fact]
    public void TheyComeBackStackedAsTheyWere() => Run(light: false, manager =>
    {
        PinWindow[] pins = [manager.PinImage(Picture(120, 80)), manager.PinImage(Picture(90, 60)), manager.PinImage(Picture(60, 40))];
        // The first one opened was brought to the front since.
        PinWindow[] stack = [pins[1], pins[2], pins[0]];
        PinWindowOrder.StackBottomToTop(stack.Select(pin => pin.Handle).ToArray());
        int[] widths = [90, 60, 120];
        Assert.Equal(widths, Widths(manager));

        CloseAllFromMenu(pins[2]);
        PinWindow? top = PinHistoryTestSupport.Restore(manager);

        Assert.Equal(widths, Widths(manager));
        Assert.Equal(120, top!.PinnedContent.PixelWidth);

        static int[] Widths(PinManager manager) => manager.SnapshotOpenPins().Select(pin => pin.Content.PixelWidth).ToArray();
    });

    [Fact]
    public void MorePinsThanTheHistoryKeepsAllComeBack() => Run(light: true, manager =>
    {
        for (int i = 0; i < 5; i++) manager.PinImage(Picture(40 + i, 30));
        CloseAllFromMenu(manager.SnapshotOpenPinWindows()[0]);
        Assert.Equal(5, manager.ClosedCount);

        Assert.NotNull(PinHistoryTestSupport.Restore(manager));
        Assert.Equal(5, manager.Count);
        Assert.False(manager.CanRestoreClosed);
    }, limit: 2);

    [Fact]
    public void AnImpatientSecondPressDoesNotReopenAnOlderPin() => Run(light: true, manager =>
    {
        manager.PinImage(Picture(30, 20)).Close();
        manager.PinImage(Picture(120, 80));
        CloseAllFromMenu(manager.PinImage(Picture(90, 60)));
        using var release = new ManualResetEventSlim();
        manager.DecodeClosedForTest = encoded => { release.Wait(TimeSpan.FromSeconds(10)); return encoded.Decode(); };

        Task<PinWindow?> first = manager.RestoreLastClosedAsync(), second = manager.RestoreLastClosedAsync();
        release.Set();

        Assert.Same(PinHistoryTestSupport.Await(first), PinHistoryTestSupport.Await(second));
        Assert.Equal(2, manager.Count);
        Assert.Equal(1, manager.ClosedCount);
        manager.DecodeClosedForTest = null;
        Assert.Equal(30, PinHistoryTestSupport.Restore(manager)!.PinnedContent.PixelWidth);
    });

    [Fact]
    public void OnePinThatCannotBeReadDoesNotKeepTheOthersClosed() => Run(light: true, manager =>
    {
        manager.PinImage(Picture(120, 80));
        manager.PinImage(Picture(90, 60));
        CloseAllFromMenu(manager.PinImage(Picture(60, 40)));
        int reads = 0;
        manager.DecodeClosedForTest = encoded => Interlocked.Increment(ref reads) == 2
            ? throw new InvalidDataException("damaged") : encoded.Decode();

        Task<PinWindow?> reopening = manager.RestoreLastClosedAsync();
        PinHistoryTestSupport.Await(Task.WhenAny(reopening));

        Assert.IsType<InvalidDataException>(reopening.Exception?.InnerException);
        Assert.Equal([120, 60], manager.SnapshotOpenPinWindows().Reverse().Select(pin => pin.PinnedContent.PixelWidth));
        Assert.False(manager.CanRestoreClosed);
    });

    [Fact]
    public void ClosingThemAllAgainWhileTheyComeBackLosesNone() => Run(light: true, manager =>
    {
        manager.PinImage(Picture(120, 80));
        manager.PinImage(Picture(90, 60));
        CloseAllFromMenu(manager.PinImage(Picture(60, 40)));
        using var release = new ManualResetEventSlim();
        int reads = 0;
        manager.DecodeClosedForTest = encoded =>
        {
            if (Interlocked.Increment(ref reads) == 2) release.Wait(TimeSpan.FromSeconds(10));
            return encoded.Decode();
        };

        Task<PinWindow?> reopening = manager.RestoreLastClosedAsync();
        PinNativeSpeedTestWait.Until(() => manager.Count == 1);
        CloseAllFromMenu(manager.SnapshotOpenPinWindows()[0]);
        release.Set();

        Assert.Null(PinHistoryTestSupport.Await(reopening));
        Assert.Equal(0, manager.Count);
        Assert.Equal(3, manager.ClosedCount);
        manager.DecodeClosedForTest = null;
        Assert.Equal(120, PinHistoryTestSupport.Restore(manager)!.PinnedContent.PixelWidth);
        Assert.NotNull(PinHistoryTestSupport.Restore(manager));
        Assert.Equal(3, manager.Count);
    });

    [Theory]
    [InlineData("ko-KR", 5, "Ctrl+Shift+F3", "핀 5개 닫음", "다시 열기: Ctrl+Shift+F3")]
    [InlineData("ko-KR", 1, "Ctrl+Alt+F2", "핀 1개 닫음", "다시 열기: Ctrl+Alt+F2")]
    [InlineData("ko-KR", 5, null, "핀 5개 닫음", "다시 열기: 트레이 메뉴의 닫은 핀 다시 열기")]
    [InlineData("en-US", 5, "Ctrl+Shift+F3", "5 pins closed", "Reopen: Ctrl+Shift+F3")]
    [InlineData("en-US", 1, null, "1 pin closed", "Reopen: Tray menu > Reopen closed pin")]
    public void TheNoticeSaysHowManyClosedAndHowTheyComeBack(string language, int count, string? key, string title, string message)
    {
        using IDisposable culture = UiText.UseLanguage(language);
        Hotkey? assigned = key is null ? null : Hotkey.TryParse(key, out Hotkey parsed) ? parsed : throw new ArgumentException(key);
        Assert.Equal((title, message), App.AllPinsClosedNotice(count, assigned, remembered: true));
        Assert.Equal((title, UiText.Get("PinRestore_DisabledMessage")), App.AllPinsClosedNotice(count, assigned, remembered: false));
        // The menu item it names is the one in the tray.
        Assert.EndsWith(UiText.Get("Onboard_TrayReopenPin"), UiText.Get("PinRestore_FromTray"), StringComparison.Ordinal);
    }

    private static void CloseAllFromMenu(PinWindow pin) => pin.ContextMenu.Items.OfType<MenuItem>()
        .Single(item => Equals(item.Header, "모두 닫기")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

    private static BitmapSource Picture(int width, int height) => PinNativeTestImages.Picture(width, height);

    private static void Run(bool light, Action<PinManager> test, int limit = 20) => StaTestHost.Run(() =>
    {
        bool? motion = FluidMotion.AnimationsEnabledOverrideForTest;
        Func<IntPtr, double?>? scale = NativePinWindow.ReadWindowScaleForTest;
        FluidMotion.AnimationsEnabledOverrideForTest = false;
        NativePinWindow.ReadWindowScaleForTest = static _ => null;
        var settings = new PinSettings { LightweightImagePins = light, ClosedWindowRestoreLimit = limit };
        var manager = new PinManager(() => settings, NullLogger.Instance) { ActivatePinForTest = static _ => { } };
        if (light)
        {
            manager.ReadPlacementMonitorForTest = static () => Offscreen;
            manager.ReadRestoreMonitorsForTest = static () => [Offscreen];
        }
        try
        {
            test(manager);
        }
        finally
        {
            manager.CloseAllForExit();
            PinNativeSpeedTestWait.Until(() => NativePinWindow.LiveWindowCount == 0);
            FluidMotion.AnimationsEnabledOverrideForTest = motion;
            NativePinWindow.ReadWindowScaleForTest = scale;
        }
    });
}
