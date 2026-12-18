using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Capture;
using MyCapture.App.Diagnostics;
using MyCapture.Core.Localization;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;
using Xunit;
using static MyCapture.App.Tests.WindowDetectOverlayTests;

namespace MyCapture.App.Tests;

public sealed class NativeSelectorChromeTests
{
    private static readonly RectD Bounds = new(0, 0, 640, 360);

    [Fact]
    public void PrimaryAndDeferredChromePreserveTheImplicitWindowStyle() => StaTestHost.Run(() =>
    {
        using var owner = Owner(NativeSelectorChromeStrategy.Fresh);
        owner.NotifyFirstFramePresented();
        owner.ShowStartGuide = true;
        var chrome = Assert.IsType<NativeSelectorChrome>(owner.Chrome);
        Assert.Equal(5, chrome.Windows.Count);
        Assert.False(owner.IsChromeReady);
        Assert.Equal(4, chrome.PendingFrameCount);
        Assert.NotNull(chrome.StartGuideCard);
        owner.ShowStartGuide = false;
        owner.ShowKeyPanel = true;
        Assert.NotNull(chrome.KeyPanel);
        Assert.Equal(6, chrome.Windows.Count);
        // The shared implicit Window style supplies the UI font and text rendering. A derived
        // window type silently loses that style, including on guides created after the first frame.
        Assert.All(chrome.Windows, window => Assert.Equal(typeof(Window), window.GetType()));
        Assert.All(chrome.Windows, window => Assert.Equal(RenderMode.Default,
            HwndSource.FromHwnd(new WindowInteropHelper(window).Handle)!.CompositionTarget!.RenderMode));
        chrome.Show();
        PumpUntil(() => owner.IsChromeReady);
        Assert.Equal(0, chrome.PendingFrameCount);
    });

    [Fact]
    public void OwnedShowCandidateKeepsFreshFramesHiddenCacheAndStablePointerOrder() => StaTestHost.Run(() =>
    {
        try
        {
            NativeSelectorChrome? previous = null;
            for (int lease = 0; lease < 2; lease++)
            {
                using var owner = Owner();
                owner.SkipChromeShowRestackForProbe = true;
                var chrome = NativeSelectorChromeCache.Acquire(owner, true, false);
                if (previous is not null) Assert.Same(previous, chrome);
                Assert.False(owner.IsChromeReady);
                Assert.Equal(4, chrome.PendingFrameCount);
                chrome.Show();
                PumpUntil(() => owner.IsChromeReady);
                Assert.Equal(0, chrome.PendingFrameCount);
                Assert.All(chrome.Windows, window =>
                {
                    Assert.True(window.IsVisible);
                    Assert.True(window.Topmost);
                    Assert.Equal(owner.Handle, new WindowInteropHelper(window).Owner);
                });
                int positionChanges = 0;
                HwndSourceHook hook = (IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                {
                    if (message == 0x0046) positionChanges++;
                    return IntPtr.Zero;
                };
                HwndSource[] sources = Handles(chrome).Select(handle => HwndSource.FromHwnd(handle)!).ToArray();
                foreach (HwndSource source in sources) source.AddHook(hook);
                try
                {
                    for (int i = 0; i < 20; i++) chrome.Update(new PointD(100, 120), Int32Rect.Empty);
                    Assert.Equal(0, positionChanges);
                    chrome.Update(new PointD(160, 180), Int32Rect.Empty);
                    Assert.True(positionChanges > 0);
                }
                finally { foreach (HwndSource source in sources) source.RemoveHook(hook); }
                NativeSelectorChromeCache.Release(chrome);
                Assert.True(chrome.IsDetached);
                Assert.All(chrome.Windows, window => Assert.False(window.IsVisible));
                previous = chrome;
            }
        }
        finally { NativeSelectorChromeCache.Trim(); }
    });

    [Fact]
    public void RepeatedLeasesReuseHandlesAndDetachOldOwnersAndPixels() => StaTestHost.Run(() =>
    {
        try
        {
            NativeSelectorChrome? previous = null;
            IntPtr[]? handles = null;
            for (int i = 0; i < 3; i++)
            {
                using var owner = Owner();
                var chrome = NativeSelectorChromeCache.Acquire(owner, true, false);
                if (previous is not null) Assert.Same(previous, chrome);
                Assert.False(owner.IsChromeReady);
                IntPtr[] current = Handles(chrome);
                if (handles is not null) Assert.Equal(handles, current);
                Assert.All(chrome.Windows, window => Assert.Equal(owner.Handle, new WindowInteropHelper(window).Owner));
                chrome.Show();
                PumpUntil(() => owner.IsChromeReady);
                Assert.True(chrome.CanRetain);
                var image = Assert.IsType<Image>(Assert.IsType<Border>(chrome.Windows.Last().Content).Child);
                NativeSelectorChromeCache.Release(chrome);
                Assert.True(chrome.IsDetached);
                Assert.Equal(4, NativeSelectorChromeCache.RetainedWindowCount);
                Assert.All(chrome.Windows, window =>
                {
                    Assert.False(window.IsVisible);
                    // ShowInTaskbar=false may substitute WPF's hidden helper owner for zero.
                    Assert.NotEqual(owner.Handle, new WindowInteropHelper(window).Owner);
                });
                var pixels = new byte[15 * 15 * 4];
                Assert.IsType<WriteableBitmap>(image.Source).CopyPixels(pixels, 60, 0);
                Assert.All(pixels, pixel => Assert.Equal((byte)0, pixel));
                owner.Close();
                Assert.Null(owner.Frame);
                Assert.All(current, hwnd => Assert.True(NativeSelectorInterop.IsWindow(hwnd)));
                previous = chrome;
                handles = current;
            }
            NativeSelectorChromeCache.Trim();
            Assert.Equal(0, NativeSelectorChromeCache.RetainedWindowCount);
            Assert.All(handles!, hwnd => Assert.False(NativeSelectorInterop.IsWindow(hwnd)));
        }
        finally { NativeSelectorChromeCache.Trim(); }
    });

    [Fact]
    public void UnrenderedLeaseIsDestroyedRatherThanReused() => StaTestHost.Run(() =>
    {
        using var owner = Owner();
        var chrome = NativeSelectorChromeCache.Acquire(owner, false, false);
        IntPtr[] handles = Handles(chrome);
        NativeSelectorChromeCache.Release(chrome);
        Assert.Equal(0, NativeSelectorChromeCache.RetainedWindowCount);
        Assert.All(handles, hwnd => Assert.False(NativeSelectorInterop.IsWindow(hwnd)));
    });

    [Fact]
    public void DispatcherShutdownReleasesTheCache()
    {
        IntPtr[] handles = [];
        StaTestHost.Run(() =>
        {
            using var owner = Owner();
            var chrome = NativeSelectorChromeCache.Acquire(owner, false, false);
            chrome.Show();
            PumpUntil(() => owner.IsChromeReady);
            handles = Handles(chrome);
            NativeSelectorChromeCache.Release(chrome);
            Assert.All(handles, hwnd => Assert.True(NativeSelectorInterop.IsWindow(hwnd)));
        });
        Assert.NotEmpty(handles);
        Assert.All(handles, hwnd => Assert.False(NativeSelectorInterop.IsWindow(hwnd)));
    }

    [Fact]
    public void CachedChromeDoesNotKeepItsPreviousSessionOrFrameAlive() => StaTestHost.Run(() =>
    {
        try
        {
            var references = CacheCompletedSession();
            Pump();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.Equal(4, NativeSelectorChromeCache.RetainedWindowCount);
            Assert.False(references.Owner.IsAlive);
            Assert.False(references.Frame.IsAlive);
        }
        finally { NativeSelectorChromeCache.Trim(); }
    });

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Owner, WeakReference Frame) CacheCompletedSession()
    {
        using var owner = Owner();
        var chrome = NativeSelectorChromeCache.Acquire(owner, true, false);
        chrome.Show();
        PumpUntil(() => owner.IsChromeReady);
        NativeSelectorChromeCache.Release(chrome);
        return (new WeakReference(owner), new WeakReference(owner.Frame));
    }

    [Fact]
    public void ParallelChromeFailureJoinsPixelFillBeforeTheOwnerCanDispose() => StaTestHost.Run(() =>
    {
        var bitmap = BitmapSource.Create(640, 360, 96, 96, PixelFormats.Bgr32, null, new byte[640 * 360 * 4], 640 * 4);
        bitmap.Freeze();
        using var owner = new NativeCaptureOverlay(Bounds, false, false)
        {
            ChromeStrategy = NativeSelectorChromeStrategy.Parallel,
            PlaceCursor = _ => false,
            ReadMonitors = () => throw new InvalidOperationException("Test chrome failure"),
        };
        Assert.Throws<InvalidOperationException>(() => owner.AttachFrame(new FrozenFrame(bitmap, Bounds, null, 0)));
        NativeSelectorDib dib = owner.DisplayDib!;
        Assert.Equal(640L * 360, dib.PixelsUpdated);
        owner.Close();
        Assert.True(dib.IsDisposed);
        Assert.Equal(0, owner.LiveOwnedNativeHandles);
    });

    [Fact]
    public void ReboundBarOnlyChangesTheCurrentSession() => StaTestHost.Run(() =>
    {
        try
        {
            using var first = Owner();
            first.TextCaptureAvailable = true;
            var chrome = NativeSelectorChromeCache.Acquire(first, false, false);
            chrome.Show();
            PumpUntil(() => first.IsChromeReady);
            CaptureModeBar bar = first.ModeBar;
            NativeSelectorChromeCache.Release(chrome);
            using var second = Owner();
            second.TextCaptureAvailable = true;
            Assert.Same(chrome, NativeSelectorChromeCache.Acquire(second, false, false));
            Assert.Same(bar, second.ModeBar);
            bar.TextButton.IsChecked = true;
            Assert.Equal(CaptureSelectorMode.Text, second.Mode);
            Assert.Equal(CaptureSelectorMode.Capture, first.Mode);
            chrome.Dispose();
        }
        finally { NativeSelectorChromeCache.Trim(); }
    });

    [Theory]
    [InlineData("monitor")]
    [InlineData("magnifier")]
    [InlineData("language")]
    public void IncompatibleLeaseRebuildsChrome(string difference) => StaTestHost.Run(() =>
    {
        try
        {
            using var owner = Owner();
            var chrome = NativeSelectorChromeCache.Acquire(owner, true, false);
            chrome.Show();
            PumpUntil(() => owner.IsChromeReady);
            NativeSelectorChromeCache.Release(chrome);
            IntPtr[] handles = Handles(chrome);
            using var nextOwner = Owner();
            if (difference == "monitor")
                nextOwner.ReadMonitors = () => [new MonitorInfo("different", Bounds, new RectD(0, 0, 640, 320), 144, true)];
            using var culture = UiText.UseLanguage(difference == "language" ? (UiText.Culture.Name == "en" ? "ko-KR" : "en") : UiText.Culture.Name);
            var next = NativeSelectorChromeCache.Acquire(nextOwner, difference != "magnifier", false);
            try
            {
                Assert.NotSame(chrome, next);
                Assert.All(handles, hwnd => Assert.False(NativeSelectorInterop.IsWindow(hwnd)));
            }
            finally { next.Dispose(); }
        }
        finally { NativeSelectorChromeCache.Trim(); }
    });

    [Fact]
    public void HiddenDisplayBroadcastReleasesRetainedWindows() => StaTestHost.Run(() =>
    {
        using var owner = Owner();
        var chrome = NativeSelectorChromeCache.Acquire(owner, false, false);
        chrome.Show();
        PumpUntil(() => owner.IsChromeReady);
        NativeSelectorChromeCache.Release(chrome);
        IntPtr[] handles = Handles(chrome);
        _ = SendMessage(handles[0], 0x007E, IntPtr.Zero, IntPtr.Zero);
        PumpUntil(() => NativeSelectorChromeCache.RetainedWindowCount == 0);
        Assert.All(handles, hwnd => Assert.False(NativeSelectorInterop.IsWindow(hwnd)));
        Assert.False(owner.IsClosed); // A detached window never calls a former session.
    });

    [Fact]
    public void ParallelPreparationFinishesBeforeAttachReturnsAndCloseReleasesEverything() => StaTestHost.Run(() =>
    {
        using var owner = Owner(NativeSelectorChromeStrategy.Parallel);
        Assert.NotNull(owner.Chrome);
        Assert.False(owner.IsChromeReady);
        Assert.False(owner.IsReady);
        Assert.False(owner.IsVisible);
        Assert.Equal(1, owner.DibAllocations);
        Assert.Equal(640L * 360, owner.DisplayDib!.PixelsUpdated);
        IntPtr[] handles = Handles(owner.Chrome!);
        owner.Close();
        Assert.Equal(0, owner.LiveOwnedNativeHandles);
        Assert.All(handles, hwnd => Assert.False(NativeSelectorInterop.IsWindow(hwnd)));
    });

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public void DibChromeUsesOnlyInteractiveAndMagnifierWindows(bool magnifier, int count) => StaTestHost.Run(() =>
    {
        using var owner = Owner(NativeSelectorChromeStrategy.Dib);
        using var chrome = new NativeSelectorChrome(owner, magnifier, false);
        Assert.Equal(count, chrome.Windows.Count);
        Assert.False(chrome.CanRetain);
        chrome.Show();
        PumpUntil(() => owner.IsChromeReady);
        Assert.True(owner.DisplayDib!.PixelsUpdated > 640L * 360);
    });

    [Theory]
    [InlineData("selector-chrome-fresh", (int)NativeSelectorChromeStrategy.Fresh)]
    [InlineData("selector-chrome-parallel", (int)NativeSelectorChromeStrategy.Parallel)]
    [InlineData("selector-chrome-dib", (int)NativeSelectorChromeStrategy.Dib)]
    public void ChromeVariantsRequireNativeAndOneStrategy(string strategy, int expected)
    {
        Assert.Throws<ArgumentException>(() => ResidentProbeOptions.ReadVariants(["--resident-variant", strategy]));
        var selected = ResidentProbeOptions.ReadVariants(["--resident-variant", "selector-native-dib," + strategy]);
        Assert.Equal(2, selected.Count);
        Assert.Contains(strategy, selected);
        Assert.True(ResidentProbeOptions.UsesNativeSelector(selected));
        Assert.Equal((NativeSelectorChromeStrategy)expected, ResidentProbeOptions.GetSelectorChromeStrategy(selected));
        string other = strategy == "selector-chrome-fresh" ? "selector-chrome-dib" : "selector-chrome-fresh";
        Assert.Throws<ArgumentException>(() => ResidentProbeOptions.ReadVariants(["--resident-variant", "selector-native-dib," + strategy + "," + other]));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RectangleTracksEveryMoveAndChromeCatchesUpAtRestOrCancels(bool detect, bool cancel) => StaTestHost.Run(() =>
    {
        using var owner = Owner(NativeSelectorChromeStrategy.Fresh);
        PointD cursor = new(50, 50);
        TimeSpan now = TimeSpan.Zero;
        owner.ReadCursor = () => cursor;
        owner.ReadClock = () => now;
        owner.DetectWindows = detect;
        owner.SourceWindows = [new WindowCandidate(new IntPtr(11), Bounds, "Fixture")];
        owner.Show();
        PumpUntil(() => owner.IsChromeReady);
        var chrome = Assert.IsType<NativeSelectorChrome>(owner.Chrome);
        chrome.FlushHoverTabForTest();
        owner.BeginSelection(cursor);
        void Move(int x)
        {
            cursor = new PointD(x, 150);
            _ = SendMessage(owner.Handle, 0x0200, new IntPtr(1), new IntPtr((150 << 16) | x));
            Assert.Equal(new Int32Rect(50, 50, x - 50, 100), owner.DisplayedRegionForTest);
        }

        now += TimeSpan.FromMilliseconds(20);
        if (detect)
        {
            Move(155);
            Assert.True(chrome.HasPendingReadoutChipForTest);
            now += TimeSpan.FromMilliseconds(20);
        }
        Move(170);
        Assert.False(chrome.HasPendingReadoutChipForTest);
        var label = Assert.IsType<TextBlock>(chrome.ReadoutPanelForTest.Child);
        string first = label.Text;
        RectD magnifier = chrome.MagnifierImageBoundsForTest;
        for (int x = 171; x <= 260; x++) Move(x);
        Assert.Equal(first, label.Text);
        Assert.Equal(magnifier, chrome.MagnifierImageBoundsForTest);

        if (cancel) _ = SendMessage(owner.Handle, 0x0215, IntPtr.Zero, IntPtr.Zero);
        now += TimeSpan.FromMilliseconds(20);
        if (cancel)
        {
            Assert.Null(owner.Selection);
            Assert.False(chrome.IsReadoutVisibleForTest);
            // A timer already in the queue must not revive the cancelled readout.
            _ = SendMessage(owner.Handle, 0x0113, (IntPtr)NativeCaptureOverlay.DragChromeTimerId, IntPtr.Zero);
            Assert.False(chrome.IsReadoutVisibleForTest);
        }
        else
        {
            // Dispatch the timer before pumping can deliver another mouse move.
            _ = SendMessage(owner.Handle, 0x0113, (IntPtr)NativeCaptureOverlay.DragChromeTimerId, IntPtr.Zero);
            Assert.NotEqual(first, label.Text);
            Assert.Equal(owner.Readout.Replace(" × ", " × ", StringComparison.Ordinal), label.Text);
            Assert.NotEqual(magnifier, chrome.MagnifierImageBoundsForTest);
            now += TimeSpan.FromMilliseconds(20);
            Move(285);
            Assert.Equal(owner.Readout.Replace(" × ", " × ", StringComparison.Ordinal), label.Text);
        }
    });

    [Fact]
    public void PointerFollowingChromeDoesNotRestackForAnUnchangedPointer() => StaTestHost.Run(() =>
    {
        // Restacking a topmost window makes Windows synthesize WM_MOUSEMOVE. When every mouse move
        // restacked the size chip and magnifier, a resting pointer fed the selector mouse moves, WPF's
        // input queue never emptied and ContentRendered (Input priority) never arrived on the desktop.
        using var owner = Owner();
        using var chrome = new NativeSelectorChrome(owner, true, false);
        chrome.Show();
        PumpUntil(() => owner.IsChromeReady);
        int positionChanges = 0;
        HwndSourceHook hook = (IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (message == 0x0046) positionChanges++; // WM_WINDOWPOSCHANGING
            return IntPtr.Zero;
        };
        HwndSource[] sources = Handles(chrome).Select(handle => HwndSource.FromHwnd(handle)!).ToArray();
        foreach (HwndSource source in sources) source.AddHook(hook);
        try
        {
            for (int i = 0; i < 20; i++) chrome.Update(new PointD(100, 120), Int32Rect.Empty);
            Assert.Equal(0, positionChanges);
            chrome.Update(new PointD(160, 180), Int32Rect.Empty);
            Assert.True(positionChanges > 0, "The size chip and magnifier still follow a moving pointer.");
        }
        finally
        {
            foreach (HwndSource source in sources) source.RemoveHook(hook);
        }
    });

    private static NativeCaptureOverlay Owner(NativeSelectorChromeStrategy strategy = NativeSelectorChromeStrategy.Retained)
    {
        BitmapSource bitmap = BitmapSource.Create(640, 360, 96, 96, PixelFormats.Bgr32, null,
            Enumerable.Repeat((byte)100, 640 * 360 * 4).ToArray(), 640 * 4);
        bitmap.Freeze();
        var owner = new NativeCaptureOverlay(Bounds, false, true)
        {
            ChromeStrategy = strategy,
            PlaceCursor = _ => false,
            ReadCursor = () => new PointD(100, 120),
            ReadMonitors = () => [new MonitorInfo("test", Bounds, Bounds, 96, true)],
        };
        owner.AttachFrame(new FrozenFrame(bitmap, Bounds, null, 0));
        return owner;
    }

    private static IntPtr[] Handles(NativeSelectorChrome chrome) => chrome.Windows.Select(window => new WindowInteropHelper(window).Handle).ToArray();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);
}
