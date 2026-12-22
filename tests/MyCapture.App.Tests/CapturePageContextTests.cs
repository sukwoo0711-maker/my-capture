using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Capture;
using MyCapture.App.Gallery;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Core.Queue;
using MyCapture.Platform.Capture;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class CapturePageContextTests
{
    private const string Url = "https://example.com/pull/313?view=split#review";
    private static readonly WindowCandidate Browser = new(new IntPtr(10), new RectD(-400, 0, 400, 300), "Review — Browser", ProcessId: 42);
    private static BrowserDocumentSnapshot Page => new(42, Browser.Title, "document-1", Url);

    [Theory]
    [InlineData("stable", true)]
    [InlineData("url", false)]
    [InlineData("document", false)]
    [InlineData("process", false)]
    [InlineData("title", false)]
    [InlineData("missing", false)]
    public async Task OnlyStableDocumentAroundThePixelsIsFrozen(string change, bool expected)
    {
        int reads = 0;
        bool acquired = false;
        BrowserDocumentSnapshot after = change switch
        {
            "url" => Page with { Url = "https://example.com/other" },
            "document" => Page with { DocumentId = "document-2" },
            "process" => Page with { ProcessId = 43 },
            "title" => Page with { WindowTitle = "Other tab" },
            _ => Page
        };
        var result = await CapturePageContext.AcquireAsync([Browser], () =>
        {
            Assert.Equal(1, reads);
            acquired = true;
            return Frame();
        }, _ =>
        {
            reads++;
            if (reads == 2) Assert.True(acquired);
            IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot> snapshot = reads == 2 && change == "missing"
                ? new Dictionary<IntPtr, BrowserDocumentSnapshot>()
                : new Dictionary<IntPtr, BrowserDocumentSnapshot> { [Browser.Handle] = reads == 1 ? Page : after };
            return Task.FromResult(snapshot);
        });
        Assert.Equal(2, reads);
        Assert.Equal(expected ? Url : "", Assert.Single(result.Windows).SourcePageUrl);
        Assert.Empty(Browser.SourcePageUrl);
    }

    [Fact]
    public async Task FrameIsReturnedWhileTheConfirmingReadIsStillRunning()
    {
        var confirming = new TaskCompletionSource<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<string>();
        FrozenFrame expected = Frame();
        (FrozenFrame frame, Task<IReadOnlyList<WindowCandidate>> windows) = await CapturePageContext.AcquireFrameAsync(
            [Browser], () =>
            {
                events.Add("pixels");
                return expected;
            }, _ =>
            {
                events.Add("document");
                return events.Count == 1
                    ? Task.FromResult<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>>(
                        new Dictionary<IntPtr, BrowserDocumentSnapshot> { [Browser.Handle] = Page })
                    : confirming.Task;
            }, () => [Browser]);

        // The confirming read starts right after the pixels, as before; only the caller no longer waits for it.
        Assert.Same(expected, frame);
        Assert.Equal(new[] { "document", "pixels", "document" }, events);
        Assert.False(windows.IsCompleted);
        confirming.SetResult(new Dictionary<IntPtr, BrowserDocumentSnapshot> { [Browser.Handle] = Page });
        Assert.Equal(Url, Assert.Single(await windows).SourcePageUrl);
    }

    [Fact]
    public async Task OptionalMetadataFailureDoesNotFailOrRepeatPixelAcquisition()
    {
        int acquisitions = 0;
        var result = await CapturePageContext.AcquireAsync([Browser], () => { acquisitions++; return Frame(); },
            _ => throw new InvalidOperationException("unavailable accessibility provider"));
        Assert.Equal(1, acquisitions);
        Assert.Empty(Assert.Single(result.Windows).SourcePageUrl);
    }

    [Fact]
    public async Task NativeWindowSnapshotsImmediatelyBracketPixelsAfterTheDocumentProbe()
    {
        var events = new List<string>();
        var result = await CapturePageContext.AcquireAsync([Browser], () =>
        {
            events.Add("pixels");
            return Frame();
        }, _ =>
        {
            events.Add("document");
            return Task.FromResult<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>>(
                new Dictionary<IntPtr, BrowserDocumentSnapshot> { [Browser.Handle] = Page });
        }, () =>
        {
            events.Add("windows");
            return [Browser];
        });
        Assert.Equal(new[] { "document", "windows", "pixels", "windows", "document" }, events);
        Assert.Equal(Url, Assert.Single(result.Windows).SourcePageUrl);
    }

    [Theory]
    [InlineData("move-before-probe-completes", false)]
    [InlineData("move-during-frame", false)]
    [InlineData("raised-occluder", false)]
    [InlineData("new-window", false)]
    [InlineData("removed-window", true)] // It was behind the browser; no pixel of the browser changed.
    [InlineData("window-title", false)]
    [InlineData("process-reuse", false)]
    [InlineData("window-handle", false)]
    public async Task WindowLayoutOrIdentityDrift_OmitsUrlEvenWhenDocumentSnapshotRemainsEqual(string drift, bool kept)
    {
        WindowCandidate other = new(new IntPtr(11), new RectD(-300, 50, 200, 200), "Other", ProcessId: 99);
        WindowCandidate[] original = [Browser, other];
        WindowCandidate moved = Browser with { ScreenBounds = new RectD(0, 0, 400, 300) };
        WindowCandidate[] changed = drift switch
        {
            "raised-occluder" => [other, Browser],
            "new-window" => [new(new IntPtr(12), Browser.ScreenBounds, "New", ProcessId: 100), Browser, other],
            "removed-window" => [Browser],
            "window-title" => [Browser with { Title = "Other title" }, other],
            "process-reuse" => [Browser with { ProcessId = 43 }, other],
            "window-handle" => [Browser with { Handle = new IntPtr(13) }, other],
            _ => [moved, other],
        };
        int acquisitions = 0, reads = 0, refreshes = 0;
        FrozenFrame expectedFrame = Frame();
        var result = await CapturePageContext.AcquireAsync(original, () =>
        {
            acquisitions++;
            return expectedFrame;
        }, _ =>
        {
            reads++;
            return Task.FromResult<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>>(
                new Dictionary<IntPtr, BrowserDocumentSnapshot> { [Browser.Handle] = Page });
        }, () =>
        {
            refreshes++;
            return drift == "move-before-probe-completes" || acquisitions > 0 ? changed : original;
        });
        Assert.Equal(1, acquisitions);
        Assert.Equal(2, refreshes);
        Assert.Equal(kept ? 2 : 1, reads); // No reason to probe a later document once geometry is untrustworthy.
        Assert.Same(expectedFrame, result.Frame);
        Assert.Equal(kept ? Url : "", result.Windows[0].SourcePageUrl);
        Assert.Empty(result.Windows[1].SourcePageUrl);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CandidateRefreshFailure_OmitsMetadataButPreservesTheSingleCapture(int failingRead)
    {
        int refreshes = 0, acquisitions = 0;
        var result = await CapturePageContext.AcquireAsync([Browser], () =>
        {
            acquisitions++;
            return Frame();
        }, _ => Task.FromResult<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>>(
            new Dictionary<IntPtr, BrowserDocumentSnapshot> { [Browser.Handle] = Page }), () =>
        {
            if (++refreshes == failingRead) throw new InvalidOperationException("Window enumeration unavailable");
            return [Browser];
        });
        Assert.Equal(1, acquisitions);
        Assert.Equal(2, refreshes);
        Assert.Empty(Assert.Single(result.Windows).SourcePageUrl);
    }

    [Theory]
    [InlineData(-450, -50, 500, 400, true)] // Fully covered on a negative-origin display.
    [InlineData(-400, 0, 400, 300, true)] // Equal bounds are also covered.
    [InlineData(0, 300, -400, -300, true)] // RectD edges normalize negative dimensions.
    [InlineData(-400, 0, 200, 300, false)] // Partly exposed.
    [InlineData(-400, 0, 399, 300, false)] // One physical pixel remains exposed.
    [InlineData(-400, 0, 399.999999, 300, false)] // Never round away a sliver.
    [InlineData(-400, 0, 400, 299.999999, false)]
    [InlineData(0, 0, 400, 300, false)] // Adjacent monitor/window.
    [InlineData(-500, 0, 101, 300, false)] // Tiny overlap is not containment.
    [InlineData(-400, 0, 0, 300, false)] // Empty geometry cannot establish occlusion.
    public async Task OnlyExactContainmentByAnEarlierWindowSkipsTheUrlProbe(
        double x, double y, double width, double height, bool covered)
    {
        var front = new WindowCandidate(new IntPtr(11), new RectD(x, y, width, height),
            Title: "", ProcessId: 99);
        WindowCandidate[] original = [front, Browser];
        var requests = new List<IntPtr[]>();
        var result = await CapturePageContext.AcquireAsync(original, Frame, candidates =>
        {
            requests.Add(candidates.Select(candidate => candidate.Handle).ToArray());
            IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot> snapshot =
                candidates.Any(candidate => candidate.Handle == Browser.Handle)
                    ? new Dictionary<IntPtr, BrowserDocumentSnapshot> { [Browser.Handle] = Page }
                    : new Dictionary<IntPtr, BrowserDocumentSnapshot>();
            return Task.FromResult(snapshot);
        }, () => original);

        Assert.Equal(covered ? new[] { front.Handle } : new[] { front.Handle, Browser.Handle }, requests[0]);
        Assert.Equal(covered ? 1 : 2, requests.Count);
        if (!covered) Assert.Equal(new[] { Browser.Handle }, requests[1]);
        Assert.Equal(original.Select(candidate => candidate.Handle), result.Windows.Select(candidate => candidate.Handle));
        Assert.Equal(front, result.Windows[0]);
        Assert.Equal(Browser with { SourcePageUrl = covered ? "" : Url }, result.Windows[1]);
        Assert.Empty(Browser.SourcePageUrl);
        if (covered)
        {
            var selection = new RectD(-300, 50, 100, 100);
            Assert.Equal(Browser.Title, WindowCandidateService.ResolveSourceTitle(result.Windows, selection));
            Assert.Empty(WindowCandidateService.ResolveSourcePageUrl(result.Windows, selection));
        }
    }

    [Fact]
    public async Task AContainingWindowBehindTheBrowserDoesNotPruneTheBrowser()
    {
        WindowCandidate behind = new(new IntPtr(11), new RectD(-450, -50, 500, 400), "Behind", ProcessId: 99);
        WindowCandidate[] original = [Browser, behind];
        var requests = new List<IntPtr[]>();
        var result = await CapturePageContext.AcquireAsync(original, Frame, candidates =>
        {
            requests.Add(candidates.Select(candidate => candidate.Handle).ToArray());
            return Task.FromResult<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>>(
                new Dictionary<IntPtr, BrowserDocumentSnapshot> { [Browser.Handle] = Page });
        }, () => original);

        Assert.Equal(new[] { Browser.Handle, behind.Handle }, requests[0]);
        Assert.Equal(new[] { Browser.Handle }, requests[1]);
        Assert.Equal(Url, result.Windows[0].SourcePageUrl);
        Assert.Equal(behind, result.Windows[1]);
    }

    [Fact]
    public async Task SeparatePartialOccludersAreNotCombinedToPruneAWindow()
    {
        WindowCandidate left = new(new IntPtr(11), new RectD(-400, 0, 200, 300));
        WindowCandidate right = new(new IntPtr(12), new RectD(-200, 0, 200, 300));
        WindowCandidate[] original = [left, right, Browser];
        var requests = new List<IntPtr[]>();
        var result = await CapturePageContext.AcquireAsync(original, Frame, candidates =>
        {
            requests.Add(candidates.Select(candidate => candidate.Handle).ToArray());
            return Task.FromResult<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>>(
                new Dictionary<IntPtr, BrowserDocumentSnapshot> { [Browser.Handle] = Page });
        }, () => original);

        Assert.Equal(original.Select(candidate => candidate.Handle), requests[0]);
        Assert.Equal(new[] { Browser.Handle }, requests[1]);
        Assert.Equal(Url, result.Windows[2].SourcePageUrl);
    }

    [Fact]
    public async Task AfterProbeReadsOnlySuccessfulBeforeCandidatesInOriginalOrder()
    {
        const string oldUrl = "https://example.com/old-capture";
        WindowCandidate failed = new(new IntPtr(11), new RectD(0, 0, 400, 300), "Unavailable", oldUrl, 43);
        WindowCandidate second = new(new IntPtr(12), new RectD(400, 0, 400, 300), "Second", oldUrl, 44);
        WindowCandidate[] original = [Browser with { SourcePageUrl = oldUrl }, failed, second];
        var secondPage = new BrowserDocumentSnapshot(44, second.Title, "document-2", "https://example.org/second");
        var requests = new List<IntPtr[]>();
        var result = await CapturePageContext.AcquireAsync(original, Frame, candidates =>
        {
            requests.Add(candidates.Select(candidate => candidate.Handle).ToArray());
            // The provider's dictionary order must not change the window probe order.
            return Task.FromResult<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>>(
                new Dictionary<IntPtr, BrowserDocumentSnapshot>
                {
                    [second.Handle] = secondPage,
                    [Browser.Handle] = Page,
                    [new IntPtr(999)] = Page,
                });
        }, () => original);

        Assert.Equal(2, requests.Count);
        Assert.Equal(original.Select(candidate => candidate.Handle), requests[0]);
        Assert.Equal(new[] { Browser.Handle, second.Handle }, requests[1]);
        Assert.Equal(Url, result.Windows[0].SourcePageUrl);
        Assert.Empty(result.Windows[1].SourcePageUrl);
        Assert.Equal(secondPage.Url, result.Windows[2].SourcePageUrl);
        Assert.All(original, candidate => Assert.Equal(oldUrl, candidate.SourcePageUrl));
    }

    [Theory]
    [InlineData("move", 1, true)]
    [InlineData("move", 2, true)]
    [InlineData("title", 2, true)]
    [InlineData("pid", 2, true)]
    [InlineData("remove", 2, true)]
    [InlineData("reorder", 2, false)] // It came in front of the browser.
    public async Task ExcludedWindowDriftInvalidatesTheUrlOnlyFromInFront(string drift, int changedRefresh, bool kept)
    {
        WindowCandidate covered = new(new IntPtr(11), new RectD(-300, 50, 100, 100), "Covered", ProcessId: 99);
        WindowCandidate[] original = [Browser, covered];
        WindowCandidate changed = drift switch
        {
            "title" => covered with { Title = "Changed" },
            "pid" => covered with { ProcessId = 100 },
            _ => covered with { ScreenBounds = new RectD(-299, 50, 100, 100) },
        };
        WindowCandidate[] mutated = drift switch
        {
            "remove" => [Browser],
            "reorder" => [covered, Browser],
            _ => [Browser, changed],
        };
        int reads = 0, refreshes = 0, acquisitions = 0;
        var result = await CapturePageContext.AcquireAsync(original, () => { acquisitions++; return Frame(); }, candidates =>
        {
            reads++;
            Assert.Equal(new[] { Browser.Handle }, candidates.Select(candidate => candidate.Handle));
            return Task.FromResult<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>>(
                new Dictionary<IntPtr, BrowserDocumentSnapshot> { [Browser.Handle] = Page });
        }, () => ++refreshes == changedRefresh ? mutated : original);

        Assert.Equal(1, acquisitions);
        Assert.Equal(kept ? 2 : 1, reads);
        Assert.Equal(2, refreshes);
        Assert.Equal([kept ? Browser with { SourcePageUrl = Url } : Browser, covered], result.Windows);
    }

    private static readonly CaptureSourceDetails BrowserApp = new("Browser", @"C:\Apps\browser.exe");

    private static Task<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>> BrowserPages(IReadOnlyList<WindowCandidate> _) =>
        Task.FromResult<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>>(
            new Dictionary<IntPtr, BrowserDocumentSnapshot> { [Browser.Handle] = Page });

    private static Task<IReadOnlyDictionary<IntPtr, WindowSourceSnapshot>> BrowserApps(IReadOnlyList<WindowCandidate> _) =>
        Task.FromResult<IReadOnlyDictionary<IntPtr, WindowSourceSnapshot>>(new Dictionary<IntPtr, WindowSourceSnapshot>
        {
            [Browser.Handle] = new(Browser.ProcessId, BrowserApp.AppName, BrowserApp.AppPath, string.Empty),
        });

    [Theory]
    // Another window on the desktop, away from the browser or behind it.
    [InlineData("counting title", true)]
    [InlineData("counting title in front", true)] // Its pixels are its own; the browser's are where they were.
    [InlineData("moved elsewhere", true)]
    [InlineData("opened elsewhere", true)]
    [InlineData("opened behind", true)]
    [InlineData("closed elsewhere", true)]
    // Anything that can put other pixels over the browser, or show the browser changed.
    [InlineData("opened in front", false)]
    [InlineData("opened over one corner", false)]
    [InlineData("moved in front", false)]
    [InlineData("front window moved", false)]
    [InlineData("front window closed", false)]
    [InlineData("front window raised over it", false)]
    [InlineData("front handle reused", false)]
    [InlineData("front window lost its title", false)]
    [InlineData("own title", false)]
    [InlineData("own place", false)]
    [InlineData("own process", false)]
    [InlineData("closed", false)]
    public async Task AWindowKeepsItsSourceWhileItAndTheWindowsOverItHold(string change, bool kept)
    {
        // In front of the browser's left edge; the browser; a window away from both.
        WindowCandidate front = new(new IntPtr(11), new RectD(-450, 0, 100, 100), "Player 0:41", ProcessId: 99);
        WindowCandidate away = new(new IntPtr(12), new RectD(100, 0, 200, 200), "Build 12%", ProcessId: 77);
        WindowCandidate opened(double x, double y) => new(new IntPtr(13), new RectD(x, y, 120, 120), "Note", ProcessId: 55);
        WindowCandidate[] original = [front, Browser, away];
        WindowCandidate[] changed = change switch
        {
            "counting title" => [front, Browser, away with { Title = "Build 13%" }],
            "counting title in front" => [front with { Title = "Player 0:42" }, Browser, away],
            "moved elsewhere" => [front, Browser, away with { ScreenBounds = new RectD(120, 0, 200, 200) }],
            "opened elsewhere" => [opened(400, 400), front, Browser, away],
            "opened behind" => [front, Browser, opened(-300, 100), away],
            "closed elsewhere" => [front, Browser],
            "opened in front" => [opened(-300, 100), front, Browser, away],
            "opened over one corner" => [opened(-20, 280), front, Browser, away],
            "moved in front" => [away with { ScreenBounds = new RectD(-200, 0, 200, 200) }, front, Browser],
            "front window moved" => [front with { ScreenBounds = new RectD(-440, 0, 100, 100) }, Browser, away],
            "front window closed" => [Browser, away],
            "front window raised over it" => [Browser, front, away],
            "front handle reused" => [front with { ProcessId = 100 }, Browser, away],
            "front window lost its title" => [front with { Title = "" }, Browser, away],
            "own title" => [front, Browser with { Title = "Other tab — Browser" }, away],
            "own place" => [front, Browser with { ScreenBounds = new RectD(-399, 0, 400, 300) }, away],
            "own process" => [front, Browser with { ProcessId = 43 }, away],
            "closed" => [front, away],
            _ => throw new ArgumentOutOfRangeException(nameof(change)),
        };
        foreach (int changedSample in new[] { 1, 2, 0 }) // Before the pixels, after them, and both.
        {
            int samples = 0;
            var result = await CapturePageContext.AcquireAsync(original, Frame, BrowserPages,
                () => ++samples == changedSample || changedSample == 0 ? changed : original, BrowserApps);
            CaptureSelectionSource source = CaptureOverlayWindow.ResolveSelectionSource(result.Windows,
                new RectD(-300, 50, 100, 100), detectedWindow: null, wholeMonitor: false);
            Assert.Equal(Browser.Title, source.Title);
            Assert.Equal(kept ? Url : "", source.PageUrl);
            Assert.Equal(kept ? BrowserApp.AppName : "", source.Details.AppName);
        }
    }

    [Theory]
    [InlineData("counting title", true)]
    [InlineData("opened at the centre", false)]
    [InlineData("moved to the centre", false)]
    [InlineData("opened elsewhere", false)]
    public async Task ASelectionCentredOnTheDesktopNamesNoWindowOnceTheDesktopChanged(string change, bool kept)
    {
        // The region takes in the browser's right edge and its centre is empty desktop, so the browser is named by
        // how much of it is inside, although a window that came to the centre is what the picture shows.
        WindowCandidate away = new(new IntPtr(12), new RectD(600, 0, 200, 200), "Build 12%", ProcessId: 77);
        WindowCandidate[] original = [Browser, away];
        WindowCandidate[] changed = change switch
        {
            "counting title" => [Browser, away with { Title = "Build 13%" }],
            "opened at the centre" => [new(new IntPtr(13), new RectD(50, 50, 100, 100), "Note", ProcessId: 55), Browser, away],
            "moved to the centre" => [Browser, away with { ScreenBounds = new RectD(50, 0, 200, 200) }],
            _ => [Browser, away, new(new IntPtr(13), new RectD(900, 900, 100, 100), "Note", ProcessId: 55)],
        };
        int samples = 0;
        var result = await CapturePageContext.AcquireAsync(original, Frame, BrowserPages,
            () => ++samples == 2 ? changed : original, BrowserApps);
        var region = new RectD(-100, 0, 400, 200);
        CaptureSelectionSource source = CaptureOverlayWindow.ResolveSelectionSource(result.Windows, region, null, false);
        Assert.Equal(Browser.Title, source.Title);
        Assert.Empty(source.PageUrl); // No page is ever taken from a window that is not at the centre.
        Assert.Equal(kept ? BrowserApp.AppName : "", source.Details.AppName);
        // The same window clicked is named by itself, and it held.
        Assert.Equal(BrowserApp.AppName, CaptureOverlayWindow.ResolveSelectionSource(result.Windows, Browser.ScreenBounds,
            Browser, false).Details.AppName);
    }

    /// <summary>
    /// Whatever happens to the desktop around the pixels, a page or application that is kept belongs to the
    /// window that the lists taken beside the pixels name for the same selection. The readers here notice
    /// nothing, so only the window checks stand between one window's address and another's picture.
    /// </summary>
    [Fact]
    public async Task ASourceIsNeverKeptForAWindowThePixelsDoNotShow()
    {
        var random = new Random(700);
        static string AppOf(WindowCandidate window) => "App" + window.Handle;
        static string UrlOf(WindowCandidate window) => "https://example.com/window/" + window.Handle;
        static Task<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>> Pages(IReadOnlyList<WindowCandidate> windows) =>
            Task.FromResult<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>>(windows.ToDictionary(window => window.Handle,
                window => new BrowserDocumentSnapshot(window.ProcessId, window.Title, "document", UrlOf(window))));
        static Task<IReadOnlyDictionary<IntPtr, WindowSourceSnapshot>> Apps(IReadOnlyList<WindowCandidate> windows) =>
            Task.FromResult<IReadOnlyDictionary<IntPtr, WindowSourceSnapshot>>(windows.ToDictionary(window => window.Handle,
                window => new WindowSourceSnapshot(window.ProcessId, AppOf(window), @"C:\Apps\" + window.Handle + ".exe", string.Empty)));
        RectD Place() => new(random.Next(0, 9) * 100, random.Next(0, 7) * 100, random.Next(1, 6) * 100, random.Next(1, 5) * 100);
        WindowCandidate Open(int handle) => new(new IntPtr(handle), Place(),
            random.Next(5) == 0 ? "" : "Window " + handle, ProcessId: (uint)handle);
        WindowCandidate[] Drift(WindowCandidate[] windows)
        {
            var list = windows.ToList();
            for (int step = random.Next(0, 3); step > 0 && list.Count > 0; step--)
            {
                int index = random.Next(list.Count);
                switch (random.Next(8))
                {
                    case 0: case 1: list[index] = list[index] with { Title = list[index].Title.Length == 0 ? "Named" : "Window *" }; break;
                    case 2: list[index] = list[index] with { ScreenBounds = Place() }; break;
                    case 3: list.RemoveAt(index); break;
                    case 4: list.Insert(random.Next(list.Count + 1), Open(90 + step)); break;
                    case 5: (WindowCandidate raised, int from) = (list[index], index); list.RemoveAt(from); list.Insert(0, raised); break;
                    case 6: list[index] = list[index] with { ProcessId = 500 }; break;
                    default: break;
                }
            }
            return list.ToArray();
        }

        int kept = 0, keptThroughChange = 0, dropped = 0;
        for (int round = 0; round < 1500; round++)
        {
            WindowCandidate[] original = Enumerable.Range(1, random.Next(2, 7)).Select(Open).ToArray();
            WindowCandidate[] before = random.Next(2) == 0 ? original : Drift(original);
            WindowCandidate[] after = random.Next(2) == 0 ? before : Drift(before);
            int samples = 0;
            var result = await CapturePageContext.AcquireAsync(original, Frame, Pages, () => samples++ == 0 ? before : after, Apps);
            bool changed = !original.SequenceEqual(before) || !original.SequenceEqual(after);
            for (int pick = 0; pick < 8; pick++)
            {
                WindowCandidate? clicked = pick % 4 == 0 ? original[random.Next(original.Length)] : null;
                RectD region = clicked?.ScreenBounds ?? Place();
                CaptureSelectionSource source = CaptureOverlayWindow.ResolveSelectionSource(result.Windows, region, clicked, false);
                if (source.HasNoDetails) { dropped++; continue; }
                kept++;
                if (changed) keptThroughChange++;
                bool named = clicked is { Title.Length: > 0 };
                foreach (WindowCandidate[] sample in new[] { before, after })
                {
                    if (!source.Details.IsEmpty)
                    {
                        WindowCandidate shown = Assert.IsType<WindowCandidate>(named
                            ? sample.FirstOrDefault(window => window.Handle == clicked!.Handle)
                            : WindowCandidateService.ResolveSourceWindow(sample, region));
                        Assert.Equal((source.Title, source.Details.AppName), (shown.Title, AppOf(shown)));
                        if (named) Assert.Equal(InFront(original, shown.Handle), InFront(sample, shown.Handle));
                    }
                    if (source.PageUrl.Length > 0)
                    {
                        // A page is taken from the window at the centre, titled or not.
                        WindowCandidate shown = Assert.IsType<WindowCandidate>(sample.FirstOrDefault(window => named
                            ? window.Handle == clicked!.Handle : window.ScreenBounds.Contains(region.Center)));
                        Assert.Equal((source.Title, source.PageUrl), (shown.Title, UrlOf(shown)));
                    }
                }
            }
        }
        // Without these the rule could hold by keeping nothing.
        Assert.True(keptThroughChange > 500, $"kept {kept}, through a change {keptThroughChange}, dropped {dropped}");

        static IEnumerable<(IntPtr, RectD)> InFront(WindowCandidate[] windows, IntPtr handle)
        {
            RectD own = windows.First(window => window.Handle == handle).ScreenBounds;
            return windows.TakeWhile(window => window.Handle != handle)
                .Where(window => window.ScreenBounds.Left < own.Right && window.ScreenBounds.Right > own.Left
                    && window.ScreenBounds.Top < own.Bottom && window.ScreenBounds.Bottom > own.Top)
                .Select(window => (window.Handle, window.ScreenBounds)).ToArray();
        }
    }

    [Fact]
    public async Task PrunedAndUnavailableCandidatesDoNotKeepUrlsFromAnEarlierCapture()
    {
        const string oldUrl = "https://example.com/old-capture";
        WindowCandidate front = new(new IntPtr(11), Browser.ScreenBounds, "", oldUrl, 99);
        WindowCandidate[] original = [front, Browser with { SourcePageUrl = oldUrl }];
        int reads = 0;
        var result = await CapturePageContext.AcquireAsync(original, Frame, candidates =>
        {
            reads++;
            Assert.Equal(new[] { front.Handle }, candidates.Select(candidate => candidate.Handle));
            return Task.FromResult<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>>(
                new Dictionary<IntPtr, BrowserDocumentSnapshot>());
        }, () => original);

        Assert.Equal(1, reads);
        Assert.Equal(2, result.Windows.Count);
        Assert.All(result.Windows, candidate => Assert.Empty(candidate.SourcePageUrl));
        Assert.All(original, candidate => Assert.Equal(oldUrl, candidate.SourcePageUrl));
    }

    [Fact]
    public void UrlSelectionUsesFrozenFrontmostWindowAndNeverFallsThroughAnOccluder()
    {
        WindowCandidate page = Browser with { SourcePageUrl = Url };
        var selected = new RectD(-300, 50, 100, 100);
        Assert.Equal(Url, WindowCandidateService.ResolveSourcePageUrl([page], selected));
        var occluder = new WindowCandidate(new IntPtr(11), new RectD(-350, 0, 200, 300));
        Assert.Equal(Browser.Title, WindowCandidateService.ResolveSourceTitle([occluder, page], selected));
        Assert.Empty(WindowCandidateService.ResolveSourcePageUrl([occluder, page], selected));
        Assert.Empty(WindowCandidateService.ResolveSourcePageUrl([page], new RectD(0, 0, 100, 100)));
        WindowCandidate second = new(new IntPtr(12), new RectD(0, 0, 400, 300), "Second", "https://example.org/second", 43);
        Assert.Equal(second.SourcePageUrl, WindowCandidateService.ResolveSourcePageUrl([page, second], new RectD(20, 20, 100, 100)));
    }

    [Theory]
    [InlineData(Url, true)]
    [InlineData("", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData(null, false)]
    public void LibraryActionsOnlyExposeValidatedUrl(string? value, bool expected)
    {
        var tile = new GalleryItemViewModel(new CaptureRecord { SourcePageUrl = value! }, _ => "missing.png", 64);
        Assert.Equal(expected, tile.HasSourcePageUrl);
        Assert.Equal(expected ? Url : "", tile.SourcePageUrl);
    }

    private static FrozenFrame Frame()
    {
        BitmapSource bitmap = BitmapSource.Create(8, 8, 96, 96, PixelFormats.Bgra32, null, new byte[256], 32);
        bitmap.Freeze();
        return new FrozenFrame(bitmap, new RectD(-400, 0, 8, 8), null, 0);
    }
}
