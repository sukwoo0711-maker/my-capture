using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Capture;
using MyCapture.App.Editing;
using MyCapture.Ocr;
using MyCapture.App.Pinning;
using MyCapture.App.Themes;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Core.Settings;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class PinReferenceRecaptureTests
{
    private static readonly RectD Desktop = new(-12000, -12000, 1600, 1000);
    private static readonly MonitorInfo Screen = new("TEST", Desktop, Desktop, 96, false);
    private static readonly RectD Area = new(-11800, -11800, 320, 180);
    private static readonly RegionHistoryEntry Entry = new(Area, Screen.DeviceName, Desktop, 96);

    [Fact]
    public void OnlyDirectRectanglesWithinOneScreenRememberPhysicalPixelCoordinates()
    {
        var image = PinCollapseTests.Image();
        var monitor = Screen with { Dpi = 144 };
        var frame = new FrozenFrame(PinNativeTestImages.Picture(1600, 1000), Desktop, monitor, 0);
        var box = new RectD(200, 200, 320, 180);
        CaptureSelectionCompletedEventArgs Selection(RectD local, bool pin = true, bool manual = true, bool masked = false) =>
            new(frame, local, image, recordForRepeat: manual)
            {
                PinRequested = pin,
                Freeform = masked ? FreeformMask.Create([new(200, 200), new(520, 200), new(200, 380)], local) : null,
            };
        Assert.Equal(Entry with { MonitorDpi = 144 }, PinRefreshTarget.Remember(Selection(box)));
        Assert.Null(PinRefreshTarget.Remember(Selection(box, pin: false)));
        Assert.Null(PinRefreshTarget.Remember(Selection(box, manual: false)));
        Assert.Null(PinRefreshTarget.Remember(Selection(box, masked: true)));
        Assert.Null(PinRefreshTarget.Remember(Selection(box with { Width = 321 })));
        Assert.Null(PinRefreshTarget.Remember(Selection(box with { X = 1400 })));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RefreshExcludesOnlyItsOwnWindowAndUndoPreservesTheViewAndLibraryLink(bool lightweight) => Run(() =>
    {
        uint initialClipboard = ClipboardWriter.GetVersion();
        var old = PinCollapseTests.Image();
        var current = PinNativeTestImages.Picture(320, 180);
        var source = CaptureProvenance.Create(url: "https://example.com/a");
        var link = new PinCaptureLink(Guid.NewGuid(), 3);
        RectD? read = null;
        bool excluded = false;
        IntPtr handle = IntPtr.Zero;
        int calls = 0;
        var manager = Manager(lightweight, area =>
        {
            calls++;
            read = area;
            excluded = !IsWindowVisible(handle) || GetWindowDisplayAffinity(handle, out uint affinity) && affinity == 0x11;
            return current;
        });
        try
        {
            PinWindow pin = manager.PinImageAtRegion(old, source, Area, link, Entry);
            Assert.Equal(lightweight, pin.IsNativeHosted);
            handle = pin.Handle;
            bool affinityKnown = GetWindowDisplayAffinity(handle, out uint initial);
            pin.ResizeInGroup(1.5);
            pin.MovePhysicalForTest(-11600, -11600);
            RangePatternClip.Pump(TimeSpan.FromMilliseconds(60));
            RectD bounds = pin.GroupBounds;
            Assert.NotEqual(Area, bounds);
            double zoom = pin.State.Zoom, opacity = pin.State.Opacity;
            Assert.Equal(1.5, zoom);
            Assert.Equal(.8, opacity);
            Assert.True(pin.HandleKey(Key.F5, ModifierKeys.None));
            Task work = pin.RecaptureWork;
            Assert.True(pin.HandleKey(Key.F5, ModifierKeys.None));
            Assert.Same(work, pin.RecaptureWork);
            PinNativeSpeedTestWait.Complete(work);
            Assert.Equal(1, calls);
            Assert.Equal(Area, read);
            Assert.True(excluded);
            Assert.True(IsWindowVisible(handle));
            if (affinityKnown)
            {
                Assert.True(GetWindowDisplayAffinity(handle, out uint after));
                Assert.Equal(initial, after);
            }
            Assert.Equal(lightweight, pin.IsNativeHosted);
            Assert.Equal(Pixels(current), Pixels(pin.PinnedContent.Image));
            Assert.Null(pin.PinnedContent.CaptureLink);
            Assert.False(pin.Provenance.HasSource);
            Assert.Equal(bounds, pin.GroupBounds);
            Assert.Equal(zoom, pin.State.Zoom);
            Assert.Equal(opacity, pin.State.Opacity);
            pin.ContextMenu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
            Assert.Single(pin.ContextMenu.Items.OfType<MenuItem>(), item => item.InputGestureText == "Ctrl+Z" && item.Visibility == Visibility.Visible);
            Assert.True(pin.HandleKey(Key.Z, ModifierKeys.Control));
            PinNativeSpeedTestWait.Complete(pin.RecaptureWork);
            Assert.Equal(Pixels(old), Pixels(pin.PinnedContent.Image));
            Assert.Equal(link, pin.PinnedContent.CaptureLink);
            Assert.Equal(source, pin.Provenance);
            Assert.Equal(bounds, pin.GroupBounds);
            Assert.False(pin.HandleKey(Key.Z, ModifierKeys.Control));
            Assert.Equal(initialClipboard, ClipboardWriter.GetVersion());
        }
        finally { manager.CloseAllForExit(); }
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void ASourceReadAfterTheRefreshBelongsToTheCaptureUndoBringsBack(bool lightweight, bool duringTheRefresh) => Run(() =>
    {
        var old = PinCollapseTests.Image();
        var current = PinNativeTestImages.Picture(320, 180);
        var source = CaptureProvenance.Create(url: "https://example.com/spec");
        var read = new TaskCompletionSource<CaptureProvenance>(TaskCreationOptions.RunContinuationsAsynchronously);
        PinWindow? pin = null;
        var manager = Manager(lightweight, _ =>
        {
            if (duringTheRefresh)
            {
                // The screen is read on a worker, so the pin takes its source meanwhile.
                read.SetResult(source);
                Assert.True(pin!.PendingProvenanceUpdateForTest.Wait(TimeSpan.FromSeconds(10)));
            }
            return current;
        });
        try
        {
            pin = manager.PinImageAtRegion(old, CaptureProvenance.None, Area, source: Entry, pendingProvenance: read.Task);
            Assert.True(pin.HandleKey(Key.F5, ModifierKeys.None));
            PinNativeSpeedTestWait.Complete(pin.RecaptureWork);
            read.TrySetResult(source);
            PinNativeSpeedTestWait.Complete(pin.PendingProvenanceUpdateForTest);
            // The screen was captured again: the page read for the first capture is not this picture's.
            Assert.Equal(Pixels(current), Pixels(pin.PinnedContent.Image));
            Assert.False(pin.Provenance.HasSource);

            Assert.True(pin.HandleKey(Key.Z, ModifierKeys.Control));
            PinNativeSpeedTestWait.Complete(pin.RecaptureWork);
            Assert.Equal(Pixels(old), Pixels(pin.PinnedContent.Image));
            Assert.Equal(source, pin.Provenance);
        }
        finally { manager.CloseAllForExit(); }
    });

    [Fact]
    public void NoReplayForClipboardTableMissingDeviceMovedScreenDpiChangeOrFailedCapture() => Run(() =>
    {
        var old = PinCollapseTests.Image();
        MonitorInfo display = Screen;
        int calls = 0;
        var manager = Manager(false, area =>
        {
            calls++;
            if (calls == 1) throw new InvalidOperationException("capture denied");
            if (calls == 2) return PinNativeTestImages.Picture(20, 20);
            display = Screen with { Dpi = 192 };
            return PinNativeTestImages.Picture(320, 180);
        }, () => display);
        try
        {
            var ordinary = manager.PinImage(old);
            var table = manager.PinRenderedText(old, "a\tb", true);
            var legacy = manager.PinImageAtRegion(old, CaptureProvenance.None, Area);
            foreach (PinWindow pin in new[] { ordinary, table, legacy })
            {
                Assert.False(pin.HandleKey(Key.F5, ModifierKeys.None));
                Assert.DoesNotContain(pin.ContextMenu.Items.OfType<MenuItem>(), item => item.InputGestureText == "F5");
            }
            var live = manager.PinImageAtRegion(old, CaptureProvenance.None, Area, source: Entry);
            foreach (var mismatch in new[]
            {
                Screen with { DeviceName = "Replacement" },
                Screen with { Dpi = 144 },
                Screen with { Bounds = Desktop with { X = -12001 } },
            })
            {
                display = mismatch;
                live.HandleKey(Key.F5, ModifierKeys.None);
                PinNativeSpeedTestWait.Complete(live.RecaptureWork);
                Assert.Equal(0, calls);
            }
            display = Screen;
            for (int i = 1; i <= 3; i++)
            {
                Assert.True(live.HandleKey(Key.F5, ModifierKeys.None));
                PinNativeSpeedTestWait.Complete(live.RecaptureWork);
                Assert.Equal(i, calls);
                Assert.Null(live.PreviousCapture);
                Assert.Same(old, live.PinnedContent.Image);
                Assert.True(IsWindowVisible(live.Handle));
            }
        }
        finally { manager.CloseAllForExit(); }
    });

    [Fact]
    public void KeyRoutingRequiresALiveTargetOrActualUndo()
    {
        Assert.Equal(NativePinKeyAction.None, NativePinHost.RouteKey(Key.F5, ModifierKeys.None));
        Assert.Equal(NativePinKeyAction.Handle, NativePinHost.RouteKey(Key.F5, ModifierKeys.None, canRefresh: true));
        Assert.Equal(NativePinKeyAction.None, NativePinHost.RouteKey(Key.F5, ModifierKeys.Control, canRefresh: true));
        Assert.Equal(NativePinKeyAction.None, NativePinHost.RouteKey(Key.Z, ModifierKeys.Control));
        Assert.Equal(NativePinKeyAction.Handle, NativePinHost.RouteKey(Key.Z, ModifierKeys.Control, canUndo: true));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void LateOcrCannotOverwriteTheClipboardOrRecaptureFeedback(bool alreadyQueued, bool undo) => Run(() =>
    {
        Assert.True(ClipboardWriter.IsTestOverrideInstalled);
        var old = PinCollapseTests.Image();
        var manager = Manager(false, _ => PinNativeTestImages.Picture(320, 180));
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> blocker = ClipboardImageService.RunCopySerializedAsync(() => release.Task);
        var recognition = new TaskCompletionSource<OcrResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            PinWindow pin = manager.PinImageAtRegion(old, CaptureProvenance.None, Area, source: Entry);
            var previous = pin.PinnedContent.Picture;
            long issued = ClipboardImageService.IssuedWritesForTest;
            uint initial = ClipboardWriter.GetVersion();
            Task<bool?> work = App.CopyPinTextAsync(pin, old, new FakeOcr(recognition.Task), new OcrSettings(), null);
            if (alreadyQueued)
            {
                recognition.SetResult(Success());
                PinNativeSpeedTestWait.Until(() => ClipboardImageService.IssuedWritesForTest > issued);
            }
            Assert.True(pin.HandleKey(Key.F5, ModifierKeys.None));
            PinNativeSpeedTestWait.Complete(pin.RecaptureWork);
            Assert.NotSame(previous, pin.PinnedContent.Picture);
            if (undo)
            {
                Assert.True(pin.HandleKey(Key.Z, ModifierKeys.Control));
                PinNativeSpeedTestWait.Complete(pin.RecaptureWork);
                Assert.Same(previous, pin.PinnedContent.Picture);
            }
            string feedback = pin.FeedbackTextForTest;
            Assert.NotEmpty(feedback);
            release.SetResult(true);
            if (!alreadyQueued) recognition.SetResult(Success());
            PinNativeSpeedTestWait.Complete(work);
            Assert.Null(work.Result);
            Assert.Equal(initial, ClipboardWriter.GetVersion());
            Assert.Equal(feedback, pin.FeedbackTextForTest);
        }
        finally
        {
            recognition.TrySetResult(Success());
            release.TrySetResult(true);
            PinNativeSpeedTestWait.Complete(blocker);
            manager.CloseAllForExit();
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PinOcrUsesTheVersionFromBeforeRecognition(bool external) => Run(() =>
    {
        Assert.True(ClipboardWriter.IsTestOverrideInstalled);
        var manager = Manager(false, _ => throw new InvalidOperationException());
        try
        {
            var pin = manager.PinImage(PinCollapseTests.Image());
            var recognition = new TaskCompletionSource<OcrResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = App.CopyPinTextAsync(pin, pin.PinnedContent.Image, new FakeOcr(recognition.Task), new OcrSettings(), null);
            if (external) ClipboardWriter.SetText("newer");
            recognition.SetResult(Success());
            PinNativeSpeedTestWait.Complete(pending);
            Assert.Equal(!external, pending.Result);
            Assert.Equal(external ? "newer" : "old OCR", RecordingClipboard.LastWrite!.Formats[DataFormats.UnicodeText]);
        }
        finally { manager.CloseAllForExit(); }
    });

    private static OcrResult Success() => OcrResult.Success("old OCR", "en", [], TimeSpan.Zero);

    private sealed class FakeOcr(Task<OcrResult> answer) : IOcrService
    {
        public bool IsAvailable => true;
        public IReadOnlyList<string> SupportedLanguages => ["en"];
        public Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken cancellationToken = default) => answer;
    }

    private static byte[] Pixels(BitmapSource image)
    {
        var bytes = new byte[image.PixelWidth * image.PixelHeight * 4];
        image.CopyPixels(bytes, image.PixelWidth * 4, 0);
        return bytes;
    }

    private static PinManager Manager(bool lightweight, Func<RectD, BitmapSource> capture, Func<MonitorInfo>? monitor = null) =>
        new(() => new PinSettings { LightweightImagePins = lightweight, InitialOpacity = .8 }, NullLogger.Instance)
        {
            ActivatePinForTest = _ => { },
            BeforeShowForTest = pin =>
            {
                pin.ShowActivated = false;
                pin.ReadWorkArea = _ => Desktop;
                pin.DragDesktopForTest = () => Desktop;
            },
            ReadRestoreMonitorsForTest = () => [monitor?.Invoke() ?? Screen],
            ReadPlacementMonitorForTest = () => Screen,
            CaptureOriginalArea = capture,
        };

    private static void Run(Action action) => StaTestHost.Run(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var old = FluidMotion.AnimationsEnabledOverrideForTest;
        var scale = NativePinWindow.ReadWindowScaleForTest;
        FluidMotion.AnimationsEnabledOverrideForTest = false;
        NativePinWindow.ReadWindowScaleForTest = _ => null;
        try { action(); }
        finally
        {
            NativePinWindow.ReadWindowScaleForTest = scale;
            FluidMotion.AnimationsEnabledOverrideForTest = old;
        }
    });

    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(IntPtr handle, out uint affinity);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr handle);
}
