using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Capture;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;
using MyCapture.Tests;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// A delayed capture takes its picture seconds after the region was chosen. What it records about that picture
/// - the window, its page and application, and the pointer - belongs to the later picture too.
/// </summary>
public sealed class DelayedCaptureSourceTests
{
    private static readonly RectD Desktop = new(0, 0, 320, 200);
    private static readonly WindowCandidate Page = new((IntPtr)11, new RectD(20, 20, 200, 120), "기사", ProcessId: 101);
    private static readonly WindowCandidate Memo = new((IntPtr)12, new RectD(10, 10, 300, 180), "메모", ProcessId: 102);
    private static readonly WindowCandidate Shell = new((IntPtr)99, Desktop, "Program Manager", ProcessId: 9, ClassName: "Progman");
    private static readonly RectD Drawn = new(40, 40, 60, 40);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARegionNamesTheWindowItsPictureShows(bool native) => StaTestHost.Run(() =>
    {
        static void Draw(CoordinatorSelector selector) => selector.CompleteSelection(Drawn);
        Taken same = Take(native, [Page, Shell], [Page, Shell], Draw);
        Assert.Equal(new Named("기사", "https://example.com/11/2", "App 101"), same.Named);
        Assert.Equal(0x20, same.Blue);

        // Another application came forward during the countdown.
        Assert.Equal(new Named("메모", "https://example.com/12/2", "App 102"),
            Take(native, [Page, Shell], [Memo, Page, Shell], Draw).Named);
        // The window went away and the picture shows the desktop.
        Assert.Equal(new Named("", "", ""), Take(native, [Page, Shell], [Shell], Draw).Named);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AClickedWindowStaysTheSourceOnlyWhileThePictureShowsIt(bool native) => StaTestHost.Run(() =>
    {
        static void Click(CoordinatorSelector selector)
        {
            // Below the mode bar, which spans the top of this small desktop.
            selector.SetPointer(() => new PointD(30, 130));
            selector.HandleKeyDown(WindowDetectOverlayTests.KeyArgs(Key.Enter), ModifierKeys.None);
        }
        // A dialog of its own over the middle: still the clicked window.
        WindowCandidate dialog = new((IntPtr)13, new RectD(80, 50, 80, 60), "다른 이름으로 저장", ProcessId: Page.ProcessId);
        Taken own = Take(native, [Page, Shell], [dialog, Page, Shell], Click);
        Assert.Equal(new RectD(20, 20, 200, 120), own.Selection.BitmapRegion);
        Assert.Equal("기사", own.Named.Title);
        Assert.Equal("메모", Take(native, [Page, Shell], [Memo, Page, Shell], Click).Named.Title);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AClickOnTheDesktopNamesNoWindowWhateverComesForward(bool native) => StaTestHost.Run(() =>
    {
        static void Click(CoordinatorSelector selector)
        {
            selector.SetPointer(() => new PointD(100, 100));
            selector.HandleKeyDown(WindowDetectOverlayTests.KeyArgs(Key.Enter), ModifierKeys.None);
        }
        Assert.Equal(new Named("", "", ""), Take(native, [Shell], [Memo, Shell], Click).Named);
    });

    [Fact]
    public void TheClickedWindowIsRecognisedInTheLaterList()
    {
        RectD region = Page.ScreenBounds;
        WindowCandidate palette = new((IntPtr)14, new RectD(90, 60, 60, 40), "도구", ProcessId: 103);
        CaptureClickTarget clicked = CaptureClickTarget.From([Page, Shell], region, Page, wholeMonitor: false)!;
        WindowCandidate renamed = Page with { Title = "기사 - 2쪽" };
        Assert.Equal(renamed, clicked.StillShown([renamed, Shell], region));
        // A window beside the middle hides only a part of it.
        Assert.Equal(Page, clicked.StillShown([Memo with { ScreenBounds = new RectD(200, 0, 100, 200) }, Page, Shell], region));
        Assert.Null(clicked.StillShown([palette, Page, Shell], region));
        Assert.Null(clicked.StillShown([Shell], region));
        Assert.Null(clicked.StillShown([Page with { ScreenBounds = new RectD(24, 20, 200, 120) }, Shell], region));
        // Windows reused the handle for another program.
        Assert.Null(clicked.StillShown([Page with { ProcessId = 555 }, Shell], region));
        // The palette already lay over the middle when the window was clicked.
        CaptureClickTarget covered = CaptureClickTarget.From([palette, Page, Shell], region, Page, wholeMonitor: false)!;
        Assert.Equal(Page, covered.StillShown([palette, Page, Shell], region));
        Assert.Null(covered.StillShown([Memo, palette, Page, Shell], region));

        Assert.Null(CaptureClickTarget.From([Page, Shell], region, null, wholeMonitor: false));
        Assert.True(CaptureClickTarget.From([Page, Shell], region, null, wholeMonitor: true)!.WholeMonitor);
        Assert.True(CaptureClickTarget.From([Shell], Desktop, Shell, wholeMonitor: false)!.WholeMonitor);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public void TheLaterPictureShowsThePointerAsChosen(bool native, bool setting, bool switched) => StaTestHost.Run(() =>
    {
        Taken taken = Take(native, [Page, Shell], [Page, Shell], selector =>
        {
            if (switched) selector.HandleKeyDown(WindowDetectOverlayTests.KeyArgs(Key.M), ModifierKeys.None);
            selector.CompleteSelection(Drawn);
        }, setting);
        Assert.Equal([setting, setting != switched], taken.PointerAsked);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AScreenChangedDuringTheCountdownIsNamedToTheUser(bool native) => StaTestHost.Run(() =>
    {
        Exception? error = null;
        Taken taken = Take(native, [Page, Shell], [Page, Shell], selector => selector.CompleteSelection(Drawn),
            later: new RectD(0, 0, 300, 200), failed: failure => error = failure);
        Assert.Null(taken.Selection);
        Assert.Equal(UiText.Get("Capture.DisplayChanged"), UserFacingError.GetMessage(error!));
    });

    private sealed record Named(string Title, string PageUrl, string App);

    private sealed record Taken(CaptureSelectionCompletedEventArgs Selection, Named Named, List<bool> PointerAsked, byte Blue);

    /// <summary>One delayed capture whose windows are <paramref name="before"/> at first and <paramref name="after"/> once the countdown ends.</summary>
    private static Taken Take(bool native, WindowCandidate[] before, WindowCandidate[] after,
        Action<CoordinatorSelector> select, bool includeCursor = false, RectD? later = null, Action<Exception>? failed = null)
    {
        WindowCandidate[] windows = before;
        int moment = 1;
        var pointerAsked = new List<bool>();
        using var coordinator = new CaptureOverlayCoordinator(
            new ScreenCaptureEngine(NullLogger<ScreenCaptureEngine>.Instance),
            new WindowCandidateService(NullLogger<WindowCandidateService>.Instance),
            NullLogger<CaptureOverlayCoordinator>.Instance,
            shown =>
            {
                pointerAsked.Add(shown);
                return Frame(moment == 1 ? (byte)0x7A : (byte)0x20, moment == 1 ? Desktop : later ?? Desktop, shown);
            },
            static () => Desktop, _ => windows)
        {
            UseNativeDibSelector = native,
            SelectorActionRequested = _ => { },
            ApplyCaptureExclusion = _ => true,
            OpenEditorAfterCapture = () => false,
            AutoDetectWindows = () => true,
            ReadEditorDocuments = null,
            // Each reads what the window shows at this moment.
            ReadPageUrls = asked => Task.FromResult<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>>(asked.ToDictionary(
                window => window.Handle, window => new BrowserDocumentSnapshot(window.ProcessId, window.Title, $"document-{moment}",
                    $"https://example.com/{window.Handle}/{moment}"))),
            ReadWindowSources = asked => Task.FromResult<IReadOnlyDictionary<IntPtr, WindowSourceSnapshot>>(asked.ToDictionary(
                window => window.Handle, window => new WindowSourceSnapshot(window.ProcessId, $"App {window.ProcessId}",
                    $@"C:\Apps\{window.ProcessId}.exe", ""))),
        };
        CaptureSelectionCompletedEventArgs? kept = null;
        Exception? failure = null;
        coordinator.SelectionPersistRequested = selection => { kept = selection; return Task.CompletedTask; };
        coordinator.TransitionFailed += error => failure = error;
        coordinator.RunDelay = (_, _, _) =>
        {
            windows = after;
            moment = 2;
            return Task.FromResult(CaptureOverlayCoordinator.DelayOutcome.Elapsed);
        };
        coordinator.Start(includeCursor, false, false, delaySeconds: 3);
        WindowDetectOverlayTests.PumpUntil(() => coordinator.LastPreparationForTest.IsCompleted);
        select(new CoordinatorSelector(coordinator, native));
        WindowDetectOverlayTests.PumpUntil(() => kept is not null || failure is not null);
        WindowDetectOverlayTests.PumpUntil(() => coordinator.LastTransitionForTest.IsCompleted);
        if (failure is not null)
        {
            Assert.NotNull(failed);
            failed(failure);
            return new Taken(null!, null!, pointerAsked, 0);
        }
        CaptureSelectionSource source = new(kept!.SourceTitle, kept.SourcePageUrl, kept.SourceDetails);
        if (kept.PendingSource is { } pending)
        {
            WindowDetectOverlayTests.PumpUntil(() => pending.IsCompleted);
            source = pending.Result;
        }
        var pixel = new byte[4];
        kept.SelectedBitmap.CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, 4, 0);
        return new Taken(kept, new Named(source.Title, source.PageUrl, source.Details.AppName), pointerAsked, pixel[0]);
    }

    private static FrozenFrame Frame(byte value, RectD bounds, bool showsCursor)
    {
        int width = (int)bounds.Width, height = (int)bounds.Height;
        byte[] pixels = Enumerable.Repeat(value, width * height * 4).ToArray();
        BitmapSource bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4);
        bitmap.Freeze();
        return new FrozenFrame(bitmap, bounds, null, 0)
        {
            Cursor = new CapturedCursor(new Int32Rect(5, 5, 2, 2), new byte[16], new byte[16]), ShowsCursor = showsCursor,
        };
    }
}
