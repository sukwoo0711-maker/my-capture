using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Capture;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.Core.Annotations;
using MyCapture.Core.Capture;
using MyCapture.Core.Localization;
using MyCapture.Core.Primitives;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Imaging;
using MyCapture.Platform.Shell;
using MyCapture.Tests;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// Multi-region, continuous and combined captures record where each picture came from, and the result of
/// a continuous capture is an ordinary window: the capture is over before it opens.
/// </summary>
public sealed class BatchCaptureFlowTests
{
    private const string First = "https://example.com/guide?page=1";
    private const string Second = "https://example.com/guide?page=2";
    private static readonly RectD Desktop = new(0, 0, 640, 360);
    private static readonly CaptureSourceDetails Excel = new("Excel", @"C:\Office\EXCEL.EXE", @"C:\Docs\일정.xlsx");
    private static readonly CaptureSourceDetails Edge = new("Microsoft Edge", @"C:\Edge\msedge.exe");
    private static readonly WindowCandidate Sheet = new((IntPtr)11, new RectD(0, 0, 320, 360), "일정.xlsx - Excel", "", 101);
    private static readonly WindowCandidate Page = new((IntPtr)22, new RectD(330, 0, 310, 360), "Guide", "", 202);
    private static readonly RectD OverSheet = new(40, 100, 80, 60), OverPage = new(400, 100, 90, 50);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EachRegionKeepsTheSourceOfItsOwnWindow(bool detailsArriveLate) => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        var details = new TaskCompletionSource<IReadOnlyList<WindowCandidate>>();
        IReadOnlyList<WindowCandidate> read = new ConfirmedWindows(
            [Sheet with { Source = Excel }, Page with { Source = Edge, SourcePageUrl = First }], true);
        if (!detailsArriveLate) details.SetResult(read);

        Task run = shell.RunBatch(new CaptureSelectorRequest(CaptureSelectorAction.MultipleRegions)
        {
            BatchFrame = Frame(), BatchWindows = [Sheet, Page], PendingBatchWindows = details.Task,
        }, [OverSheet, OverPage]);
        shell.Wait(run);

        Assert.Equal(["Guide", Sheet.Title],
            shell.Reload().Records.Select(record => record.SourceWindowTitle).Order(StringComparer.Ordinal));
        if (detailsArriveLate)
        {
            Assert.All(shell.Reload().Records, record => Assert.Empty(record.SourcePageUrl));
            details.SetResult(read);
        }
        shell.Wait(shell.SourceBackfill);

        CaptureQueue saved = shell.Reload();
        CaptureRecord sheet = Assert.Single(saved.Records, record => record.SourceWindowTitle == Sheet.Title);
        CaptureRecord page = Assert.Single(saved.Records, record => record.SourceWindowTitle == "Guide");
        Assert.Equal((80, 60, "", Excel), (sheet.Width, sheet.Height, sheet.SourcePageUrl, sheet.SourceDetails));
        Assert.Equal((90, 50, First, Edge), (page.Width, page.Height, page.SourcePageUrl, page.SourceDetails));
        Assert.Empty(sheet.Tags);
        Assert.Equal(UiText.Get("Capture.WebpageTag"), page.Tags);
    });

    [Fact]
    public void ASeriesReadsTheSourceOfEveryPictureAndItsResultLeavesTheAppUsable() => StaTestHost.Run(() =>
    {
        using var shell = new Shell { Windows = [Page with { Title = "Guide 2" }], PageUrl = Second };
        var other = new Window
        {
            Left = 700, Top = 40, Width = 120, Height = 80, ShowActivated = false, ShowInTaskbar = false,
            WindowStyle = WindowStyle.None, Topmost = true,
        };
        try
        {
            other.Show();
            IntPtr otherHandle = new WindowInteropHelper(other).Handle;
            Task run = shell.RunBatch(new CaptureSelectorRequest(CaptureSelectorAction.Continuous)
            {
                BatchFrame = Frame(), BatchWindows = [Page],
                PendingBatchWindows = Task.FromResult<IReadOnlyList<WindowCandidate>>(
                    [Page with { Source = Edge, SourcePageUrl = First }]),
            }, [OverPage]);
            var strip = shell.WaitForWindow<ContinuousCaptureWindow>();
            shell.WaitUntil(() => shell.Queue.Count == 1);
            Assert.True(shell.Capturing);
            // Another capture command during the series says why it waits.
            Assert.Equal(CaptureBlock.CaptureStarting, shell.FindBlock());

            strip.RequestCapture();
            shell.WaitUntil(() => shell.Queue.Count == 2);
            Assert.NotEqual(Environment.CurrentManagedThreadId, shell.WindowReadThread);
            Assert.NotEqual(Environment.CurrentManagedThreadId, shell.PixelReadThread);
            strip.Close();

            Window review = shell.WaitForWindow<Window>(window => window.Title == UiText.Format("Batch.ReviewTitle", 2));
            Assert.False(run.IsCompleted);
            Assert.False(shell.Capturing);
            Assert.Equal(CaptureBlock.None, shell.FindBlock());
            Assert.True(IsWindowEnabled(otherHandle));
            // The pictures it lists stay until it closes.
            CaptureRecord[] records = shell.Queue.Records.OrderBy(record => record.CreatedAt).ToArray();
            Assert.False(shell.Queue.Remove(records[0].Id));

            Click(review, UiText.Get("Batch.Combine"));
            var combine = shell.WaitForWindow<ImageCombineDialog>();
            Assert.True(IsWindowEnabled(otherHandle));
            Assert.Equal(CaptureBlock.None, shell.FindBlock());
            ((ButtonBase)combine.FindName("Save")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            shell.Wait(run);
            shell.Wait(shell.CombinedSaves);
            shell.Wait(shell.SourceBackfill);

            CaptureRecord[] saved = shell.Reload().Records.OrderBy(record => record.CreatedAt).ToArray();
            Assert.Equal(3, saved.Length);
            Assert.Equal(("Guide", First, Edge), (saved[0].SourceWindowTitle, saved[0].SourcePageUrl, saved[0].SourceDetails));
            Assert.Equal(("Guide 2", Second, Edge), (saved[1].SourceWindowTitle, saved[1].SourcePageUrl, saved[1].SourceDetails));
            // Two pages in one picture: neither names it.
            Assert.Equal(("", ""), (saved[2].SourceWindowTitle, saved[2].SourcePageUrl));
            Assert.True(saved[2].SourceDetails.IsEmpty);
            Assert.True(shell.Queue.Remove(records[0].Id));
        }
        finally { other.Close(); }
    });

    [Fact]
    public void ACombinedPictureKeepsOnlyWhatEveryPictureShares()
    {
        var guide = new CaptureSelectionSource("Guide", First, Edge);
        Assert.Equal(guide, CaptureSelectionSource.Shared([guide, guide, guide with { }]));
        Assert.Equal(guide with { Title = "" }, CaptureSelectionSource.Shared([guide, guide with { Title = "(1) Guide" }, guide]));
        Assert.Equal(CaptureSelectionSource.Empty, CaptureSelectionSource.Shared([guide, guide with { PageUrl = Second }]));
        Assert.Equal(CaptureSelectionSource.Empty, CaptureSelectionSource.Shared([guide, guide with { Details = Excel }]));
        Assert.Equal(CaptureSelectionSource.Empty, CaptureSelectionSource.Shared([guide, CaptureSelectionSource.Empty]));
        Assert.Equal(CaptureSelectionSource.Empty, CaptureSelectionSource.Shared([CaptureSelectionSource.Empty, guide]));
        Assert.Equal(CaptureSelectionSource.Empty, CaptureSelectionSource.Shared([]));
        // Only how the document was found differs.
        var opened = new CaptureSelectionSource("일정", "", Excel with { DocumentOrigin = CaptureDocumentOrigin.Window });
        Assert.Equal(opened, CaptureSelectionSource.Shared([opened, opened with { Details = Excel with { DocumentOrigin = CaptureDocumentOrigin.Recent } }]));
    }

    [Fact]
    public void ACombinedPictureOfOnePageRecordsThatPage() => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        var details = new TaskCompletionSource<IReadOnlyList<WindowCandidate>>();
        Task run = shell.RunBatch(new CaptureSelectorRequest(CaptureSelectorAction.MultipleRegions)
        {
            BatchFrame = Frame(), BatchWindows = [Page], PendingBatchWindows = details.Task,
        }, [OverPage, OverPage with { Y = 200 }], combine: true);
        var combine = shell.WaitForWindow<ImageCombineDialog>();
        Assert.False(shell.Capturing);
        ((ButtonBase)combine.FindName("Save")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        shell.Wait(run);
        // The details of the regions were still being read when it was saved.
        Assert.Empty(shell.Reload().Records);
        details.SetResult([Page with { Source = Edge, SourcePageUrl = First }]);
        shell.Wait(shell.CombinedSaves);
        CaptureRecord record = Assert.Single(shell.Reload().Records);
        Assert.Equal(("Guide", First, Edge), (record.SourceWindowTitle, record.SourcePageUrl, record.SourceDetails));
        Assert.Equal(UiText.Get("Capture.WebpageTag"), record.Tags);
    });

    /// <summary>
    /// The result of a series is an ordinary window, so a picture it lists can be edited beside it. What was
    /// covered there must not come back in the combined picture, also when the edit is still being saved.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APictureCoveredWhileTheResultIsOpenIsCombinedAsItIsNow(bool saveFinished) => StaTestHost.Run(() =>
    {
        using var shell = new Shell { Windows = [Page], PageUrl = First };
        Task run = shell.RunBatch(new CaptureSelectorRequest(CaptureSelectorAction.Continuous)
        {
            BatchFrame = Frame(), BatchWindows = [Page],
            PendingBatchWindows = Task.FromResult<IReadOnlyList<WindowCandidate>>([Page]),
        }, [OverPage]);
        var strip = shell.WaitForWindow<ContinuousCaptureWindow>();
        shell.WaitUntil(() => shell.Queue.Count == 1);
        strip.RequestCapture();
        shell.WaitUntil(() => shell.Queue.Count == 2);
        strip.Close();
        Window review = shell.WaitForWindow<Window>(window => window.Title == UiText.Format("Batch.ReviewTitle", 2));

        CaptureRecord covered = shell.Queue.Records.MinBy(record => record.CreatedAt)!;
        Task edit = shell.Persistence.FinalizeAsync(covered, Black(covered.Width, covered.Height), new AnnotationDocument(),
            new Dictionary<string, BitmapSource>(), covered.ContentRevision);
        if (saveFinished) shell.Wait(edit);
        else Assert.True(shell.Persistence.IsSaving(covered.Id));
        Click(review, UiText.Get("Batch.Combine"));
        var combine = shell.WaitForWindow<ImageCombineDialog>();
        ((ButtonBase)combine.FindName("Save")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        shell.Wait(run);
        shell.Wait(shell.CombinedSaves);

        CaptureQueue saved = shell.Reload();
        CaptureRecord combined = saved.Records.MaxBy(record => record.CreatedAt)!;
        BitmapSource picture = ImageCodec.TryLoad(saved.GetFilePath(combined, CaptureFileNames.Rendered))!;
        Assert.True(picture.PixelHeight > covered.Height * 2);
        Assert.Equal([0, 0, 0], Pixel(picture, 10, 10));
        Assert.NotEqual([0, 0, 0], Pixel(picture, 10, picture.PixelHeight - 10));
    });

    /// <summary>The regions of a combined picture exist only in its window, so the exit waits for the picture.</summary>
    [Fact]
    public void ACombinedPictureSavedWhileTheAppGetsReadyToLeaveIsKept() => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        Task run = shell.RunBatch(new CaptureSelectorRequest(CaptureSelectorAction.MultipleRegions)
        {
            BatchFrame = Frame(), BatchWindows = [Page],
            PendingBatchWindows = Task.FromResult<IReadOnlyList<WindowCandidate>>([Page]),
        }, [OverPage, OverPage with { Y = 200 }], combine: true);
        var combine = shell.WaitForWindow<ImageCombineDialog>();
        shell.PreparingExit = true;
        ((ButtonBase)combine.FindName("Save")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        shell.Wait(run);
        shell.Wait(shell.CombinedSaves);
        Assert.Single(shell.Reload().Records);
    });

    /// <summary>
    /// The readers answer one capture at a time, so the first read of a picture taken right after another can
    /// start after the user has already turned the page. Both of its reads then agree on a page it does not show.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APageTurnedBeforeADelayedReadIsNotNamed(bool turned) => StaTestHost.Run(() =>
    {
        using var shell = new Shell { Windows = [Page], PageUrl = First };
        var gate = new SemaphoreSlim(1, 1);
        var hold = new TaskCompletionSource();
        // The next read starts once this one has answered: the reader has one worker.
        shell.BeforePageRead = async () =>
        {
            await gate.WaitAsync();
            await hold.Task;
            return () => gate.Release();
        };
        var first = shell.Coordinator.CaptureRegionAsync(OverPage, false);
        shell.Wait(first);
        var second = shell.Coordinator.CaptureRegionAsync(OverPage, false);
        shell.Wait(second);
        var third = shell.Coordinator.CaptureRegionAsync(OverPage, false);
        shell.Wait(third);
        Assert.False(first.Result.Confirmed.IsCompleted);
        shell.BeforePageRead = null;
        shell.BeforeAnswer = reads => { if (turned && reads == 3) shell.PageUrl = Second; };
        hold.SetResult();
        shell.Wait(Task.WhenAll(first.Result.Confirmed, second.Result.Confirmed, third.Result.Confirmed));

        string UrlOf((FrozenFrame, IReadOnlyList<WindowCandidate>, Task<IReadOnlyList<WindowCandidate>> Confirmed) shot) =>
            Assert.Single(shot.Confirmed.Result).SourcePageUrl;
        Assert.Contains(UrlOf(first.Result), turned ? ["", First] : new[] { First });
        // Never the later page: these pictures were taken before it was opened.
        Assert.Equal(turned ? "" : First, UrlOf(second.Result));
        Assert.Equal(turned ? "" : First, UrlOf(third.Result));
        // The application is still known.
        Assert.Equal(Edge, Assert.Single(third.Result.Confirmed.Result).Source);

        // The next picture is taken with the readers free, and names the page it shows.
        var next = shell.Coordinator.CaptureRegionAsync(OverPage, false);
        shell.Wait(next);
        shell.Wait(next.Result.Confirmed);
        Assert.Equal(turned ? Second : First, UrlOf(next.Result));
    });

    private static FrozenFrame Frame()
    {
        byte[] pixels = new byte[(int)(Desktop.Width * Desktop.Height) * 4];
        for (int i = 0; i < pixels.Length; i += 4) (pixels[i], pixels[i + 1], pixels[i + 3]) = ((byte)i, (byte)(i >> 9), 255);
        BitmapSource bitmap = BitmapSource.Create((int)Desktop.Width, (int)Desktop.Height, 96, 96, PixelFormats.Bgr32, null,
            pixels, (int)Desktop.Width * 4);
        bitmap.Freeze();
        return new FrozenFrame(bitmap, Desktop, null, 0);
    }

    private static BitmapSource Black(int width, int height)
    {
        BitmapSource bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, new byte[width * height * 4], width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static byte[] Pixel(BitmapSource picture, int x, int y)
    {
        byte[] pixel = new byte[4];
        new FormatConvertedBitmap(picture, PixelFormats.Bgra32, null, 0).CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return pixel[..3];
    }

    private static void Click(Window window, string label)
    {
        Button button = Descendants(window).OfType<Button>().Single(candidate => candidate.Content as string == label);
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root) =>
        LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>().SelectMany(child => Descendants(child).Prepend(child));

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr window);

    /// <summary>The App's own batch commands over a temporary library and a small synthetic desktop.</summary>
    private sealed class Shell : IDisposable
    {
        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly App _app = (App)RuntimeHelpers.GetUninitializedObject(typeof(App));
        private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
        private readonly string _root = TestRecycleBin.CreateTempSubdirectory("mycapture-batch-").FullName;
        private readonly AppPaths _paths;
        private readonly AppSettings _settings = new();
        private int _pageReads;

        internal Shell()
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            typeof(DispatcherObject).GetField("_dispatcher", Flags)!.SetValue(_app, Dispatcher.CurrentDispatcher);
            _settings.General.PlayCaptureSound = false;
            _settings.Capture.AbortOnFocusLoss = false;
            _paths = AppPaths.CreateForRoot(_root);
            Queue = new CaptureQueue(_paths, _settings.Queue, NullLogger<CaptureQueue>.Instance);
            var persistence = new CapturePersistenceService(Queue, _paths, () => _settings.Queue,
                NullLogger<CapturePersistenceService>.Instance);
            Coordinator = new CaptureOverlayCoordinator(new ScreenCaptureEngine(NullLogger<ScreenCaptureEngine>.Instance),
                new WindowCandidateService(NullLogger<WindowCandidateService>.Instance),
                NullLogger<CaptureOverlayCoordinator>.Instance, _ => Frame(), () => Desktop, _ =>
                {
                    WindowReadThread = Environment.CurrentManagedThreadId;
                    return Windows;
                })
            {
                ReadPageUrls = async windows =>
                {
                    Action? answered = BeforePageRead is { } wait ? await wait() : null;
                    try
                    {
                        lock (_paths) BeforeAnswer?.Invoke(++_pageReads);
                        return windows.ToDictionary(window => window.Handle,
                            window => new BrowserDocumentSnapshot(window.ProcessId, window.Title, PageUrl, PageUrl));
                    }
                    finally { answered?.Invoke(); }
                },
                ReadWindowSources = windows => Task.FromResult<IReadOnlyDictionary<IntPtr, WindowSourceSnapshot>>(
                    windows.ToDictionary(window => window.Handle,
                        window => new WindowSourceSnapshot(window.ProcessId, Edge.AppName, Edge.AppPath, ""))),
                ReadEditorDocuments = null,
                ReadRegion = (region, _) =>
                {
                    PixelReadThread = Environment.CurrentManagedThreadId;
                    return ScreenCaptureEngine.Crop(Frame(), region);
                },
            };
            Persistence = persistence;
            Set("_queue", Queue);
            Set("_settings", _settings);
            Set("_persistence", persistence);
            Set("_commit", new CaptureCommitService(persistence, () => _settings, () => _paths,
                NullLogger<CaptureCommitService>.Instance, (_, _) => Task.FromResult(true)));
            Set("_overlay", Coordinator);
            Set("_combinedSaves", Task.CompletedTask);
            Set("_sourceBackfillTask", Task.CompletedTask);
        }

        internal CaptureQueue Queue { get; }
        internal CapturePersistenceService Persistence { get; }
        internal CaptureOverlayCoordinator Coordinator { get; }
        internal bool PreparingExit { set => Set("_preparingExit", value); }

        /// <summary>The desktop's windows and the page they show, as the next picture finds them.</summary>
        internal IReadOnlyList<WindowCandidate> Windows { get; init; } = [];
        internal string PageUrl { get; set; } = First;
        /// <summary>Waits before a page read; what it returns runs once that read has answered.</summary>
        internal Func<Task<Action>>? BeforePageRead { get; set; }
        internal Action<int>? BeforeAnswer { get; set; }
        internal int WindowReadThread { get; private set; }
        internal int PixelReadThread { get; private set; }

        internal bool Capturing => (bool)Get("_preparingAdvancedCapture")!;
        internal Task CombinedSaves => (Task)Get("_combinedSaves")!;
        internal Task SourceBackfill => (Task)Get("_sourceBackfillTask")!;

        /// <summary>Runs a batch command. Its selection window is modal, so the regions are drawn from inside its loop.</summary>
        internal Task RunBatch(CaptureSelectorRequest request, RectD[] areas, bool combine = false)
        {
            Exception? failure = null;
            var waited = System.Diagnostics.Stopwatch.StartNew();
            var timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(15) };
            timer.Tick += (_, _) =>
            {
                if (FindWindow<BatchSelectionWindow>() is not { } window) return;
                timer.Stop();
                try { Pick(window, areas, combine); }
                catch (Exception error)
                {
                    failure = error;
                    window.Close();
                }
            };
            timer.Start();
            var run = (Task)typeof(App).GetMethod("RunBatchAsync", Flags)!.Invoke(_app, [request])!;
            timer.Stop();
            return failure is null ? run : throw new InvalidOperationException("Could not pick the regions.", failure);
        }

        internal CaptureBlock FindBlock() => CaptureGuard.Find(
            (CaptureGuardState)typeof(App).GetMethod("ReadCaptureGuardState", Flags)!.Invoke(_app, [])!,
            GlobalHotkeyCommand.CaptureRegion);

        private static void Pick(BatchSelectionWindow window, RectD[] areas, bool combine)
        {
            foreach (RectD area in areas)
            {
                window.Regions.Begin(area.TopLeft, 1, true);
                window.Regions.Update(new PointD(area.Right, area.Bottom));
                window.Regions.End();
            }
            window.Redraw();
            Assert.Equal(areas, window.Areas);
            window.Confirm(combine);
        }

        internal T WaitForWindow<T>(Func<T, bool>? matches = null) where T : Window
        {
            T? found = null;
            WaitUntil(() => (found = FindWindow(matches)) is not null);
            return found!;
        }

        private static T? FindWindow<T>(Func<T, bool>? matches = null) where T : Window =>
            PresentationSource.CurrentSources.OfType<HwndSource>().Select(source => source.RootVisual).OfType<T>()
                .FirstOrDefault(window => window.IsVisible && matches?.Invoke(window) != false);

        internal void Wait(Task task)
        {
            WaitUntil(() => task.IsCompleted);
            task.GetAwaiter().GetResult();
        }

        internal void WaitUntil(Func<bool> done)
        {
            var timeout = System.Diagnostics.Stopwatch.StartNew();
            while (!done())
            {
                var frame = new DispatcherFrame();
                _ = Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,
                    new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
                if (timeout.Elapsed > TimeSpan.FromSeconds(20)) throw new TimeoutException("The batch capture did not settle.");
                if (!done()) Thread.Sleep(2);
            }
        }

        internal CaptureQueue Reload()
        {
            var reloaded = new CaptureQueue(_paths, _settings.Queue, NullLogger<CaptureQueue>.Instance);
            reloaded.Load();
            return reloaded;
        }

        private object? Get(string name) => typeof(App).GetField(name, Flags)!.GetValue(_app);
        private void Set(string name, object? value) => typeof(App).GetField(name, Flags)!.SetValue(_app, value);

        public void Dispose()
        {
            Coordinator.Dispose();
            SynchronizationContext.SetSynchronizationContext(_previous);
            if (Directory.Exists(_root)) TestRecycleBin.DeleteDirectory(_root, recursive: true);
        }
    }
}
