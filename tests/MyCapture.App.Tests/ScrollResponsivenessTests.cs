using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Capture;
using MyCapture.Core.Localization;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;
using Xunit;
using NativePoint = MyCapture.Platform.Interop.NativeMethods.POINT;

namespace MyCapture.App.Tests;

public sealed class ScrollResponsivenessTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SwitchingFromASelectionKeepsOnlyTheFinalViewportAndEscapeCloses(bool extended) => StaTestHost.Run(() =>
    {
        var first = new RectD(0, 0, 800, 480);
        var second = new RectD(800, 0, 400, 480);
        var bounds = new RectD(0, 0, extended ? 1200 : 800, 480);
        var surface = new WriteableBitmap((int)bounds.Width, 480, 96, 96, PixelFormats.Bgr32, null);
        surface.Freeze();
        var viewport = new RectD(60, 50, 480, 300);
        var primary = new MonitorInfo("primary", first, first, 96, true);
        var other = new MonitorInfo("other", second, second, 120, false);
        using var owner = new NativeCaptureOverlay(bounds, false, true)
        {
            ChromeStrategy = NativeSelectorChromeStrategy.Fresh,
            ReadMonitors = () => extended ? [primary, other] : [primary],
            ReadCursor = () => new PointD(130, 105),
            PlaceCursor = _ => throw new InvalidOperationException("The selector must not take the pointer."),
            OffersOtherActions = true,
            DetectWindows = true,
            SourceWindows = [new WindowCandidate((IntPtr)77, viewport, "Test")],
            ReadScrollBounds = _ => viewport,
        };
        int requests = 0;
        owner.ActionRequested += (_, _) => requests++;
        owner.AttachFrame(new FrozenFrame(surface, bounds, null, 0));
        owner.NotifyFirstFramePresented();
        owner.ShowStartGuide = true;
        var chrome = Assert.IsType<NativeSelectorChrome>(owner.Chrome);
        Assert.NotNull(chrome.StartGuideCard);
        Assert.NotEmpty(chrome.Windows);
        Assert.All(chrome.Windows, window =>
        {
            var source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
            Assert.Equal(extended ? RenderMode.SoftwareOnly : RenderMode.Default, source!.CompositionTarget!.RenderMode);
        });
        Assert.True(owner.HandleKey(Key.A, ModifierKeys.Control));
        Assert.Equal(bounds, owner.Selection);
        owner.ModeBar.ScrollButton.IsChecked = true;
        Assert.Equal(CaptureSelectorMode.Scroll, owner.Mode);
        Assert.Null(owner.Selection);
        Assert.Equal(viewport, owner.HoverRegion);
        Assert.True(owner.HandleKey(Key.Escape, ModifierKeys.None));
        Assert.True(owner.IsClosed);
        Assert.Equal(0, requests);
        Assert.Equal(0, owner.LiveOwnedNativeHandles);
    });

    [Fact]
    public void MissedTargetAndTinyDragGiveFeedbackThenAllowAnotherClick() => StaTestHost.Run(() =>
    {
        var bounds = new RectD(0, 0, 640, 360);
        var view = new RectD(50, 60, 450, 280);
        var surface = new WriteableBitmap(640, 360, 96, 96, PixelFormats.Bgr32, null);
        surface.Freeze();
        using var owner = new NativeCaptureOverlay(bounds, false, false)
        {
            OffersOtherActions = true,
            ReadCursor = () => new PointD(100, 100),
            ReadMonitors = () => [new MonitorInfo("test", bounds, bounds, 96, true)],
            SourceWindows = [new WindowCandidate((IntPtr)77, view, "Test")],
            ReadScrollBounds = _ => view,
        };
        owner.AttachFrame(new FrozenFrame(surface, bounds, null, 0));
        ScrollCaptureTarget? picked = null;
        owner.ActionRequested += (_, request) => picked = request.ScrollTarget;
        owner.SelectMode(CaptureSelectorMode.Scroll);
        owner.BeginSelection(new PointD(20, 20));
        owner.EndSelection(new PointD(20, 20));
        Assert.Equal(UiText.Get("Text_A57954F341E2"), owner.ToastMessage);
        owner.BeginSelection(new PointD(125, 110));
        owner.MoveSelection(new PointD(160, 111));
        owner.EndSelection(new PointD(160, 111));
        Assert.Equal(UiText.Get("ScrollCapture_TooSmall"), owner.ToastMessage);
        Assert.False(owner.IsClosed);
        Assert.Null(picked);
        owner.BeginSelection(new PointD(150, 160));
        owner.EndSelection(new PointD(150, 160));
        Assert.True(owner.IsClosed);
        Assert.Equal(view, picked?.Region);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateCopyCannotReleaseAnotherCapturesSlotOrPublishResults(bool cancel)
    {
        var reader = new ScrollPixelReader(TimeSpan.FromMilliseconds(cancel ? 3000 : 500));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var abort = new CancellationTokenSource();
        Task<int> first = reader.ReadAsync<int>(() =>
        {
            entered.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(6))) throw new TimeoutException("Test signal missing");
            throw new InvalidOperationException("Late failure");
        }, abort.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        try
        {
            if (cancel)
            {
                abort.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            }
            else await Assert.ThrowsAsync<ScrollReadTimeoutException>(() => first);

            using var next = new CancellationTokenSource();
            Task<int> waiting = reader.ReadAsync<int>(() => throw new InvalidOperationException("Overlapping access"),
                next.Token, () => throw new InvalidOperationException("Validated before previous copy released its slot"));
            Assert.False(waiting.IsCompleted);
            next.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }
        finally { release.Set(); }
        Assert.Equal(27, await reader.ReadAsync(() => 27, CancellationToken.None));
    }

    [Fact]
    public async Task ChangedTargetAndCancelledInputNeverStartScreenReads()
    {
        var reader = new ScrollPixelReader();
        int copies = 0;
        await Assert.ThrowsAsync<ScrollTargetLostException>(() =>
            reader.ReadAsync(() => ++copies, CancellationToken.None, () => false));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            reader.ReadAsync(() => ++copies, new CancellationToken(true)));
        Assert.Equal(0, copies);
        Assert.Equal(1, await reader.ReadAsync(() => ++copies, CancellationToken.None, () => true));
    }

    [Theory]
    [InlineData(-8, 8, false, false)]
    [InlineData(9, 0, false, true)]
    [InlineData(2, -30, false, true)]
    [InlineData(0, 0, true, true)]
    public void PointerThatTheUserMovesIsTheirsUntilItRests(int dx, int dy, bool isPressed, bool isTheirs)
    {
        var rest = new PointerRest();
        rest.At(new() { X = -100, Y = 400 });
        NativePoint moved = new() { X = -100 + dx, Y = 400 + dy };
        Assert.Equal(isTheirs, rest.IsMoving(moved, isPressed, 5000));
        Assert.Equal(isTheirs, rest.IsMoving(moved, false, 5000 + PointerRest.Time - 1));
        Assert.False(rest.IsMoving(moved, false, 5000 + PointerRest.Time));
        // The capture takes it to another place.
        rest.At(new() { X = 700, Y = 90 });
        Assert.False(rest.IsMoving(new() { X = 703, Y = 90 }, false, 5001 + PointerRest.Time));
    }

    [Fact]
    public void OnlyAnUntouchedToolbarPositionMayBeFetchedForTheFirstRealWheel()
    {
        NativePoint toolbar = new() { X = -120, Y = 27 }, outside = new() { X = 910, Y = 470 };
        var rest = new PointerRest();
        rest.At(toolbar);
        Assert.True(rest.CanFetch(toolbar));
        Assert.False(rest.CanFetch(outside));
        Assert.True(rest.IsMoving(outside, false, 1000));
        // A posted wheel had no effect. The user is now at rest in another app.
        Assert.False(rest.IsMoving(outside, false, 1000 + PointerRest.Time));
        Assert.False(rest.CanFetch(outside));
        Assert.False(rest.CanFetch(toolbar));
        Assert.Null(rest.ReturnTo(outside));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(20, false)]
    [InlineData(0, true)]
    public void AClickOrMovementRevokesTheReturnToTheToolbar(int shift, bool pressed)
    {
        NativePoint start = new() { X = 30, Y = 40 }, first = new() { X = 70, Y = 700 }, next = new() { X = 150, Y = 800 };
        var rest = new PointerRest();
        rest.At(start);
        Assert.True(rest.Move(start, first, (_, _) => true));
        Assert.False(rest.CanFetch(first));
        Assert.True(rest.Move(first, next, (_, _) => true));
        Assert.Equal(start, rest.ReturnTo(next));
        NativePoint user = new() { X = next.X + shift, Y = next.Y };
        rest.IsMoving(user, pressed, 2000);
        Assert.False(rest.IsMoving(user, false, 2000 + PointerRest.Time));
        Assert.Null(rest.ReturnTo(user));
        Assert.Null(rest.ReturnTo(next));
        // A later wheel in the captured pane may return only to the new resting place.
        Assert.True(rest.Move(user, first, (_, _) => true));
        Assert.Equal(user, rest.ReturnTo(first));
    }

    [Fact]
    public void FailedSecondMoveCanReturnFromTheNudgeButNeverFromAUserPosition()
    {
        NativePoint start = new() { X = -40, Y = 80 }, nudge = new() { X = -39, Y = 80 };
        var rest = new PointerRest();
        rest.At(start);
        Assert.True(rest.Move(start, nudge, (x, y) => x == nudge.X && y == nudge.Y));
        Assert.False(rest.Move(nudge, start, (_, _) => false));
        Assert.Equal(start, rest.ReturnTo(nudge));
        Assert.Null(rest.ReturnTo(new() { X = -38, Y = 80 }));
    }

    [Fact]
    public void PointerThatMovesSlowlyDoesNotRest()
    {
        var rest = new PointerRest();
        for (int time = 0; time < 3000; time += 30)
            Assert.True(rest.IsMoving(new() { X = 50 + time / 20, Y = 60 }, false, time));
    }
}
