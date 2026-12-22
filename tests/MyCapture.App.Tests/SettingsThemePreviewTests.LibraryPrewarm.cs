using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using MyCapture.App.Gallery;
using MyCapture.Core.Localization;
using MyCapture.Core.Queue;
using Xunit;

namespace MyCapture.App.Tests;

public sealed partial class SettingsThemePreviewTests
{
    [Fact]
    public Task LibraryPrewarm_BuildsTheWindowOnceUnseenAndTheFirstOpenShowsWhatWasSavedSince() =>
        RunIsolated(nameof(LibraryPrewarm_BuildsTheWindowOnceUnseenAndTheFirstOpenShowsWhatWasSavedSince), () =>
        {
            Application application = CreateLibraryMotionApplication();
            using var scope = UiText.UseLanguage("ko-KR");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            LibraryUxFixture? made = null;
            int built = 0;
            GalleryWindow Window()
            {
                built++;
                return (made ??= CreatePrewarmFixture("mc-library-prewarm-")).Window;
            }
            try
            {
                Assert.Null(application.MainWindow);
                Task<bool> prepared = GalleryPrewarm.RunAtIdleAsync(Window, static () => false);
                Assert.Null(made); // Not on the caller's turn.
                PumpIdle();
                Assert.True(prepared.IsCompletedSuccessfully, prepared.Exception?.ToString());
                Assert.True(prepared.Result);
                Assert.Equal(1, built);
                GalleryWindow window = made!.Window;
                var rows = (ListBox)window.FindName("RowsList");
                Assert.True(rows.ActualWidth > 0);
                Assert.False(window.IsVisible);
                Assert.False(window.IsLoaded);
                Assert.Equal(IntPtr.Zero, new WindowInteropHelper(window).Handle);
                Assert.Null(application.MainWindow); // WPF would have taken the unseen window.

                CaptureRecord later = AddLibraryFolderCapture(made.Queue, new DateTimeOffset(DateTime.Today).AddHours(12),
                    "Saved while prepared", System.Windows.Media.Colors.SteelBlue);
                window.ShowGallery();
                SettleGalleryLayout(window);
                Assert.True(window.IsVisible);
                Assert.NotNull(RealizedCard(rows, later.Id));
                Assert.Equal(made.Records.Count + 1, made.Queue.Count);

                // Once shown there is nothing left to prepare.
                double width = rows.ActualWidth;
                window.PrepareLayout();
                Assert.Equal(width, rows.ActualWidth);
            }
            finally { made?.Window.CloseForExit(); application.Shutdown(); }
        });

    [Fact]
    public Task LibraryPrewarm_StopsBetweenStepsAndGoesOnWithTheSameWindow() =>
        RunIsolated(nameof(LibraryPrewarm_StopsBetweenStepsAndGoesOnWithTheSameWindow), () =>
        {
            Application application = CreateLibraryMotionApplication();
            using var scope = UiText.UseLanguage("ko-KR");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            LibraryUxFixture? made = null;
            GalleryWindow Window() => (made ??= CreatePrewarmFixture("mc-library-prewarm-stop-")).Window;
            try
            {
                Task<bool> blocked = GalleryPrewarm.RunAtIdleAsync(Window, static () => true);
                PumpIdle();
                Assert.False(blocked.Result);
                Assert.Null(made);

                int turn = 0;
                Task<bool> interrupted = GalleryPrewarm.RunAtIdleAsync(Window, () => ++turn > 1);
                PumpIdle();
                Assert.False(interrupted.Result);
                GalleryWindow window = made!.Window;
                var rows = (ListBox)window.FindName("RowsList");
                Assert.Equal(0, rows.ActualWidth);

                Task<bool> again = GalleryPrewarm.RunAtIdleAsync(Window, static () => false);
                PumpIdle();
                Assert.True(again.Result);
                Assert.Same(window, made.Window);
                Assert.True(rows.ActualWidth > 0);

                // The shell is not ready yet: nothing to prepare, and nothing to ask again.
                Task<bool> none = GalleryPrewarm.RunAtIdleAsync(static () => null, static () => false);
                PumpIdle();
                Assert.True(none.Result);
            }
            finally { made?.Window.CloseForExit(); application.Shutdown(); }
        });

    [Fact]
    public Task LibraryPrewarm_WaitsForTheEditorAndForWorkAndIsAskedAgainWhenTheAppFallsIdle() =>
        RunIsolated(nameof(LibraryPrewarm_WaitsForTheEditorAndForWorkAndIsAskedAgainWhenTheAppFallsIdle), () =>
        {
            Application application = CreateLibraryMotionApplication();
            using var scope = UiText.UseLanguage("ko-KR");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            LibraryUxFixture f = CreatePrewarmFixture("mc-library-prewarm-app-");
            var rows = (ListBox)f.Window.FindName("RowsList");
            var app = (App)RuntimeHelpers.GetUninitializedObject(typeof(App));
            const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
            void Set(string field, object value) => typeof(App).GetField(field, Instance)!.SetValue(app, value);
            void Call(string method, params object?[] arguments) => typeof(App).GetMethod(method, Instance)!.Invoke(app, arguments);
            typeof(DispatcherObject).GetField("_dispatcher", Instance)!.SetValue(app, Dispatcher.CurrentDispatcher);
            Set("_capturePersistenceTask", Task.CompletedTask);
            Set("_sourceBackfillTask", Task.CompletedTask);
            Set("_galleryWindow", f.Window);
            var memory = new IdleMemoryReclamation();
            Set("_idleMemory", memory);
            try
            {
                // The image editor goes first.
                Call("RequestLibraryPrewarm");
                PumpIdle();
                Assert.Equal(0, rows.ActualWidth);

                // Work in progress drops the request without a timer that would ask again.
                Set("_editorPrewarmEnded", true);
                Set("_indexingRunning", true);
                Call("RequestLibraryPrewarm");
                PumpIdle();
                Assert.Equal(0, rows.ActualWidth);

                // The end of that work reaches the idle collection, which asks again. A mouse button held on
                // the real desktop counts as work too, so ask until it is free.
                Set("_indexingRunning", false);
                DateTime deadline = DateTime.UtcNow.AddSeconds(20);
                while (rows.ActualWidth == 0 && DateTime.UtcNow < deadline)
                {
                    Call("ReclaimIdleMemory", null, EventArgs.Empty);
                    PumpIdle();
                }
                Assert.True(rows.ActualWidth > 0);
                Assert.False(f.Window.IsVisible);

                // What the preparation left behind is collected once, before a capture needs the time.
                Assert.True(memory.IsPending);
                Assert.True(memory.TryCollect(long.MaxValue, isIdle: true, static () => { }));
                Call("RequestLibraryPrewarm");
                PumpIdle();
                Assert.False(memory.IsPending);
            }
            finally { f.Window.CloseForExit(); application.Shutdown(); }
        });

    /// <summary>The sample library waits for its own files, which a dispatcher turn's context would deadlock.</summary>
    private static LibraryUxFixture CreatePrewarmFixture(string prefix)
    {
        SynchronizationContext? turn = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { return CreateLibraryUxFixture(prefix); }
        finally { SynchronizationContext.SetSynchronizationContext(turn); }
    }

    /// <summary>Runs everything queued down to ApplicationIdle, twice: a step may queue the next one.</summary>
    private static void PumpIdle()
    {
        for (int turn = 0; turn < 2; turn++)
            Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.SystemIdle);
    }
}
