using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Pinning;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Pin;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class PinSessionShutdownTests
{
    [Fact]
    public Task FrameworkShutdown_WithoutPreSavePreservesTheLastSavedSession() =>
        Isolated(nameof(FrameworkShutdown_WithoutPreSavePreservesTheLastSavedSession), () =>
        {
            using var fixture = new ShutdownFixture();
            PinWindow pin = fixture.OpenPin();
            pin.State.SetZoom(1.4);
            fixture.Service.SaveNow();
            pin.State.SetZoom(2.3);

            fixture.ShutdownThroughFramework();

            Assert.True(pin.IsClosed);
            Assert.Equal(0, fixture.Manager.Count);
            PinSessionPin saved = Assert.Single(fixture.Store.Load()).Pin;
            Assert.Equal(ShutdownFixture.OriginalText, saved.OriginalText);
            Assert.Equal(1.4, saved.Zoom);
        });

    [Fact]
    public Task StoreUpdatePreparation_SavesPinsBeforeDeploymentAndKeepsServiceUsable() =>
        Isolated(nameof(StoreUpdatePreparation_SavesPinsBeforeDeploymentAndKeepsServiceUsable), () =>
        {
            using var fixture = new ShutdownFixture();
            PinWindow pin = fixture.OpenPin();
            pin.State.SetZoom(1.8);

            Assert.True(fixture.PrepareStoreUpdate());

            Assert.Equal(1.8, Assert.Single(fixture.Store.Load()).Pin.Zoom);
            Assert.False(pin.IsClosed);
            pin.State.SetZoom(2.2);
            fixture.Service.SaveNow();
            Assert.Equal(2.2, Assert.Single(fixture.Store.Load()).Pin.Zoom);
            fixture.ShutdownThroughFramework();
            Assert.Equal(2.2, Assert.Single(fixture.Store.Load()).Pin.Zoom);
        });

    [Fact]
    public Task CancelledStoreUpdatePreparation_DoesNotSavePins() =>
        Isolated(nameof(CancelledStoreUpdatePreparation_DoesNotSavePins), () =>
        {
            using var fixture = new ShutdownFixture();
            PinWindow pin = fixture.OpenPin();
            fixture.App.PrepareCapturePersistenceForExitAsync = () => Task.FromResult(false);

            Assert.False(fixture.PrepareStoreUpdate());

            Assert.False(pin.IsClosed);
            Assert.False(File.Exists(Path.Combine(fixture.SessionRoot, "session.json")));
        });

    [Fact]
    public Task ExplicitShutdown_PreservesLivePinsAfterFrameworkClosesWindows() =>
        Isolated(nameof(ExplicitShutdown_PreservesLivePinsAfterFrameworkClosesWindows), () =>
        {
            using var fixture = new ShutdownFixture();
            PinWindow pin = fixture.OpenPin();
            fixture.Service.SaveNow();
            pin.State.SetZoom(1.7);
            pin.State.SetOpacity(0.6);
            bool closedBeforeExitEvent = false;
            fixture.App.Exit += (_, _) => closedBeforeExitEvent = pin.IsClosed && fixture.Manager.Count == 0;

            fixture.ShutdownExplicitly();

            Assert.True(closedBeforeExitEvent);
            PinSessionPin saved = Assert.Single(fixture.Store.Load()).Pin;
            Assert.Equal(ShutdownFixture.OriginalText, saved.OriginalText);
            Assert.Equal(1.7, saved.Zoom);
            Assert.Equal(0.6, saved.Opacity);
            Assert.Equal(0, fixture.Manager.Count);
        });

    [Fact]
    public Task SetupRequest_TakesTheNormalExitAndIsRefusedWhenThatExitIs() =>
        Isolated(nameof(SetupRequest_TakesTheNormalExitAndIsRefusedWhenThatExitIs), () =>
        {
            using var fixture = new ShutdownFixture();
            PinWindow pin = fixture.OpenPin();
            string name = @"Local\MyCapture.ExitTest." + Guid.NewGuid().ToString("N");
            using var signal = new ExitRequestSignal(name);
            signal.Listen(fixture.App.Dispatcher, fixture.App.RequestSafeShutdownAsync);
            using EventWaitHandle setup = EventWaitHandle.OpenExisting(name);

            // A capture that is still being written, or a question answered with Cancel.
            fixture.App.PrepareCapturePersistenceForExitAsync = () => Task.FromResult(false);
            setup.Set();
            WindowDetectOverlayTests.PumpUntil(() => !setup.WaitOne(0));
            Assert.False(pin.IsClosed);

            fixture.App.PrepareCapturePersistenceForExitAsync = null;
            pin.State.SetZoom(1.6);
            setup.Set();
            fixture.WaitForExit();

            Assert.True(setup.WaitOne(0));
            Assert.True(pin.IsClosed);
            Assert.Equal(1.6, Assert.Single(fixture.Store.Load()).Pin.Zoom);
        });

    [Fact]
    public Task SetupRequest_DuringAnExitGetsTheAnswerOfThatExit() =>
        Isolated(nameof(SetupRequest_DuringAnExitGetsTheAnswerOfThatExit), () =>
        {
            using var fixture = new ShutdownFixture();
            string name = @"Local\MyCapture.ExitTest." + Guid.NewGuid().ToString("N");
            using var signal = new ExitRequestSignal(name);
            signal.Listen(fixture.App.Dispatcher, fixture.App.RequestSafeShutdownAsync);
            using EventWaitHandle setup = EventWaitHandle.OpenExisting(name);
            var asked = new List<TaskCompletionSource<bool>>();
            fixture.App.PrepareCapturePersistenceForExitAsync = () => { asked.Add(new()); return asked[^1].Task; };

            // The person chose Exit in the tray and is still answering when setup starts.
            Task<bool> tray = fixture.App.RequestSafeShutdownAsync();
            setup.Set();
            WindowDetectOverlayTests.PumpUntil(() => asked.Count == 1);
            WindowDetectOverlayTests.Pump();
            Thread.Sleep(50);
            WindowDetectOverlayTests.Pump();
            Assert.True(setup.WaitOne(0));
            asked[0].SetResult(false);
            WindowDetectOverlayTests.PumpUntil(() => !setup.WaitOne(0));
            Wait(tray);
            Assert.False(tray.Result);
            Assert.Single(asked);

            tray = fixture.App.RequestSafeShutdownAsync();
            setup.Set();
            WindowDetectOverlayTests.PumpUntil(() => asked.Count == 2);
            asked[1].SetResult(true);
            fixture.WaitForExit();
            Assert.True(setup.WaitOne(0));
            Assert.Equal(2, asked.Count);
        });

    [Fact]
    public Task SetupRequest_WithdrawnWhileTheAppSavesLeavesItOpenUnlessThePersonAskedToo() =>
        Isolated(nameof(SetupRequest_WithdrawnWhileTheAppSavesLeavesItOpenUnlessThePersonAskedToo), () =>
        {
            using var fixture = new ShutdownFixture();
            PinWindow pin = fixture.OpenPin();
            string name = @"Local\MyCapture.ExitTest." + Guid.NewGuid().ToString("N");
            using var signal = new ExitRequestSignal(name);
            fixture.SetAppField("_exitRequest", signal);
            Task<bool>? exit = null;
            signal.Listen(fixture.App.Dispatcher, () => exit = fixture.App.RequestSafeShutdownAsync(forSetup: true));
            using EventWaitHandle setup = EventWaitHandle.OpenExisting(name);
            var asked = new List<TaskCompletionSource<bool>>();
            fixture.App.PrepareCapturePersistenceForExitAsync = () => { asked.Add(new()); return asked[^1].Task; };

            setup.Set();
            WindowDetectOverlayTests.PumpUntil(() => asked.Count == 1);
            setup.Reset(); // Setup is cancelled and closes.
            asked[0].SetResult(true);
            Wait(exit!);
            Assert.False(exit!.Result);
            Assert.False(pin.IsClosed);

            setup.Set();
            WindowDetectOverlayTests.PumpUntil(() => asked.Count == 2);
            Task<bool> tray = fixture.App.RequestSafeShutdownAsync();
            Assert.Same(exit, tray);
            setup.Reset();
            asked[1].SetResult(true);
            fixture.WaitForExit();
            Assert.True(pin.IsClosed);
        });

    [Fact]
    public Task AnotherExit_AskedForWhileTheFirstShowsAQuestionGetsItsAnswer() =>
        Isolated(nameof(AnotherExit_AskedForWhileTheFirstShowsAQuestionGetsItsAnswer), () =>
        {
            using var fixture = new ShutdownFixture();
            int questions = 0;
            Task<bool>? second = null;
            fixture.App.PrepareCapturePersistenceForExitAsync = () =>
            {
                questions++;
                // A message box runs its own message loop, so the tray and setup are still answered.
                second ??= fixture.App.RequestSafeShutdownAsync(forSetup: true);
                return Task.FromResult(false);
            };

            Task<bool> first = fixture.App.RequestSafeShutdownAsync();
            Wait(first);

            Assert.Same(first, second);
            Assert.False(first.Result);
            Assert.Equal(1, questions);
        });

    [Fact]
    public Task LostRendering_KeepsPinsAsksWithoutAWindowAndStartsTheAppAgain() =>
        Isolated(nameof(LostRendering_KeepsPinsAsksWithoutAWindowAndStartsTheAppAgain), () => LoseRendering(startAgain: true));

    [Fact]
    public Task LostRendering_CancelOnlyEndsTheApp() =>
        Isolated(nameof(LostRendering_CancelOnlyEndsTheApp), () => LoseRendering(startAgain: false));

    /// <summary>
    /// WPF's render thread really ends here, as a failing graphics driver ends it. Every window of the process
    /// stays blank from then on and reports the failure again whenever it opens, moves or closes.
    /// </summary>
    private static void LoseRendering(bool startAgain)
    {
        using var fixture = new ShutdownFixture();
        StartupSuppressedApp app = fixture.App;
        MethodInfo handler = typeof(MyCapture.App.App).GetMethod("OnDispatcherUnhandledException",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        app.DispatcherUnhandledException += (sender, e) => handler.Invoke(app, [sender, e]);
        string instance = @"Local\MyCapture.RenderTest." + Guid.NewGuid().ToString("N");
        fixture.SetAppField("_singleInstanceMutex", new Mutex(initiallyOwned: true, instance));
        PinWindow pin = fixture.OpenPin();
        pin.State.SetZoom(1.9);
        var messages = new List<string>();
        int dialogs = -1;
        double saved = 0;
        app.AskToStartAgain = message =>
        {
            messages.Add(message);
            dialogs = app.Windows.OfType<ThemedDialog>().Count();
            saved = Assert.Single(fixture.Store.Load()).Pin.Zoom;
            return startAgain;
        };
        var started = new List<(string File, string Arguments, bool Earlier)>();
        app.StartProcess = command => started.Add((command.FileName, command.Arguments, Mutex.TryOpenExisting(instance, out _)));

        Exception failure = EndRenderThread();
        Assert.Equal(unchecked((int)0x88980406), failure.HResult);
        app.Dispatcher.BeginInvoke(new Action(() => ExceptionDispatchInfo.Throw(failure)));
        fixture.WaitForExit();

        Assert.Equal([UiText.Get("Dialog.RenderingLost")], messages);
        Assert.Equal(0, dialogs);
        Assert.Equal(1.9, saved);
        Assert.True(pin.IsClosed);
        // The next process finds no earlier one, so it becomes the resident app, in the tray.
        Assert.Equal(startAgain ? [(Environment.ProcessPath!, "--background", false)] : [], started);
    }

    [Fact]
    public Task SessionEnding_SavesAfterExistingHandlersAndSurvivesFrameworkClosure() =>
        Isolated(nameof(SessionEnding_SavesAfterExistingHandlersAndSurvivesFrameworkClosure), () =>
        {
            using var fixture = new ShutdownFixture();
            PinWindow pin = fixture.OpenPin();
            bool existingHandlerRan = false;
            fixture.App.SessionEnding += (_, _) =>
            {
                existingHandlerRan = true;
                pin.State.SetZoom(2.1);
                pin.State.SetOpacity(0.5);
            };

            SessionEndingCancelEventArgs ending = SessionEndingArgs(ReasonSessionEnding.Logoff);
            fixture.App.RaiseSessionEnding(ending);

            Assert.True(existingHandlerRan);
            Assert.False(ending.Cancel);
            Assert.False(pin.IsClosed);
            Assert.Equal(2.1, Assert.Single(fixture.Store.Load()).Pin.Zoom);

            fixture.ShutdownThroughFramework();

            Assert.True(pin.IsClosed);
            Assert.Equal(0, fixture.Manager.Count);
            PinSessionPin saved = Assert.Single(fixture.Store.Load()).Pin;
            Assert.Equal(ShutdownFixture.OriginalText, saved.OriginalText);
            Assert.Equal(2.1, saved.Zoom);
            Assert.Equal(0.5, saved.Opacity);
        });

    [Fact]
    public Task CancelledSessionEnding_DoesNotFinalizePinsAndLaterExitSavesCurrentState() =>
        Isolated(nameof(CancelledSessionEnding_DoesNotFinalizePinsAndLaterExitSavesCurrentState), () =>
        {
            using var fixture = new ShutdownFixture();
            PinWindow pin = fixture.OpenPin();
            fixture.App.SessionEnding += (_, args) => args.Cancel = true;
            SessionEndingCancelEventArgs ending = SessionEndingArgs(ReasonSessionEnding.Shutdown);

            fixture.App.RaiseSessionEnding(ending);

            Assert.True(ending.Cancel);
            Assert.False(pin.IsClosed);
            Assert.False(File.Exists(Path.Combine(fixture.SessionRoot, "session.json")));
            pin.State.SetZoom(2.4);

            fixture.ShutdownExplicitly();

            Assert.Equal(2.4, Assert.Single(fixture.Store.Load()).Pin.Zoom);
        });

    /// <summary>
    /// Closing for exit skips and then clears the closed-pin history, so only app shutdown may use it.
    /// A pin board switch closes live pins only after a complete save reads back. The pin preview
    /// host (Debug builds only) runs its own PinManager in a separate process and shuts it down the
    /// same way on exit.
    /// </summary>
    [Fact]
    public void ProductCode_ClosesAllPinsForExitOnlyFromAppShutdown()
    {
        string? root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "MyCapture.slnx"))) root = Path.GetDirectoryName(root);
        Assert.NotNull(root);
        var uses = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(file => File.ReadLines(file).Select((line, index) => (file, line, index)))
            .Where(item => item.line.Contains("CloseAllForExit(", StringComparison.Ordinal)
                && !item.line.Contains("void CloseAllForExit(", StringComparison.Ordinal))
            .Select(item => $"{Path.GetRelativePath(root, item.file)}:{item.index + 1}")
            .ToArray();
        Assert.Equal(
            [Path.Combine("src", "MyCapture.App", "App.xaml.cs"), Path.Combine("src", "MyCapture.App", "Preview", "PinPreviewSession.cs")],
            uses.Select(static use => use[..use.LastIndexOf(':')]).Order(StringComparer.Ordinal).ToArray());
    }

    private static Task Isolated(string name, Action verify) =>
        SettingsThemePreviewTests.RunIsolated(name, verify, typeof(PinSessionShutdownTests));

    /// <summary>Sends WPF's render thread a command it does not know. It gives up, for the whole process.</summary>
    /// <returns>
    /// The error WPF reports here once the render thread has given up, as after a failing driver. An exit that
    /// starts before that closes the connection the render thread is still to report on, and the process crashes.
    /// </returns>
    private static Exception EndRenderThread()
    {
        const BindingFlags any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Type context = typeof(Visual).Assembly.GetType("System.Windows.Media.MediaContext", throwOnError: true)!;
        object current = context.GetMethod("From", any, [typeof(Dispatcher)])!.Invoke(null, [Dispatcher.CurrentDispatcher])!;
        object channel = context.GetProperty("Channel", any)!.GetValue(current)!;
        byte[] command = Enumerable.Repeat((byte)0xEE, 16).ToArray();
        Marshal.ThrowExceptionForHR(SendCommand(command, command.Length, false,
            (IntPtr)channel.GetType().GetField("_hChannel", any)!.GetValue(channel)!));
        return Assert.ThrowsAny<Exception>(() =>
            channel.GetType().GetMethod("SyncFlush", any)!.Invoke(channel, BindingFlags.DoNotWrapExceptions, null, null, null));
    }

    [DllImport("wpfgfx_cor3.dll", EntryPoint = "MilResource_SendCommand")]
    private static extern int SendCommand(byte[] command, int size, [MarshalAs(UnmanagedType.Bool)] bool separate, IntPtr channel);

    private static SessionEndingCancelEventArgs SessionEndingArgs(ReasonSessionEnding reason)
    {
        ConstructorInfo? constructor = typeof(SessionEndingCancelEventArgs).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic, binder: null, [typeof(ReasonSessionEnding)], modifiers: null);
        Assert.NotNull(constructor);
        return (SessionEndingCancelEventArgs)constructor.Invoke([reason]);
    }

    private sealed class ShutdownFixture : IDisposable
    {
        internal const string OriginalText = "spec\t원문  \r\n  value\t\r\n";
        private readonly string _root = TestRecycleBin.CreateTempSubdirectory("pin-shutdown-").FullName;
        private readonly PinSettings _settings = new() { RestoreOpenPinsOnLaunch = true };
        private bool _exited;

        internal ShutdownFixture()
        {
            App = new StartupSuppressedApp { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            App.Exit += (_, _) => _exited = true;
            foreach (string name in new[] { "Tokens", "Symbols", "Controls" })
                App.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri($"pack://application:,,,/MyCapture;component/Themes/{name}.xaml"),
                });
            SessionRoot = AppPaths.CreateForRoot(_root).PinSessionRoot;
            Store = new PinSessionStore(SessionRoot, NullLogger.Instance);
            Manager = new PinManager(() => _settings, NullLogger.Instance);
            Service = new PinSessionService(Manager, Store, () => _settings, App.Dispatcher, NullLogger.Instance);
            SetAppField("_pins", Manager);
            SetAppField("_pinSession", Service);
            Wait(Service.RestoreAsync());
        }

        internal StartupSuppressedApp App { get; }
        internal string SessionRoot { get; }
        internal PinSessionStore Store { get; }
        internal PinManager Manager { get; }
        internal PinSessionService Service { get; }

        internal PinWindow OpenPin()
        {
            var bitmap = BitmapSource.Create(24, 16, 96, 96, PixelFormats.Bgra32, null, new byte[24 * 16 * 4], 24 * 4);
            bitmap.Freeze();
            return Manager.RestoreSessionPin(new PinManager.ClosedPin(
                PinContent.FromText(bitmap, OriginalText, isTable: false), 24, 16, 1, 1, null));
        }

        internal void ShutdownExplicitly()
        {
            Task<bool> requested = App.RequestSafeShutdownAsync();
            Wait(requested);
            Assert.True(requested.GetAwaiter().GetResult());
            WaitForExit();
        }

        internal void ShutdownThroughFramework()
        {
            App.Shutdown();
            WaitForExit();
        }

        internal bool PrepareStoreUpdate()
        {
            MethodInfo method = typeof(MyCapture.App.App).GetMethod("PrepareAndHoldStoreUpdateAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var preparation = (Task<bool>)method.Invoke(App, null)!;
            Wait(preparation);
            return preparation.GetAwaiter().GetResult();
        }

        internal void SetAppField(string field, object value) =>
            typeof(MyCapture.App.App).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(App, value);

        internal void WaitForExit()
        {
            if (_exited) return;
            var frame = new DispatcherFrame();
            ExitEventHandler completed = (_, _) => frame.Continue = false;
            App.Exit += completed;
            var timeout = new DispatcherTimer(TimeSpan.FromSeconds(10), DispatcherPriority.Send,
                (_, _) => frame.Continue = false, App.Dispatcher);
            try { Dispatcher.PushFrame(frame); }
            finally { timeout.Stop(); App.Exit -= completed; }
            Assert.True(_exited, "WPF did not finish closing its windows and raising Exit.");
        }

        public void Dispose()
        {
            Service.Dispose();
            Manager.CloseAllForExit();
            if (!_exited) ShutdownThroughFramework();
            TestRecycleBin.DeleteDirectory(_root, recursive: true);
        }
    }

    private static void Wait(Task task)
    {
        if (!task.IsCompleted)
        {
            var frame = new DispatcherFrame();
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            _ = task.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)), TaskScheduler.Default);
            var timeout = new DispatcherTimer(TimeSpan.FromSeconds(10), DispatcherPriority.Send,
                (_, _) => frame.Continue = false, dispatcher);
            try { Dispatcher.PushFrame(frame); }
            finally { timeout.Stop(); }
            Assert.True(task.IsCompleted, "The pin shutdown operation did not finish.");
        }
        task.GetAwaiter().GetResult();
    }

    private sealed class StartupSuppressedApp : MyCapture.App.App
    {
        // Application construction queues Startup when the dispatcher next pumps. Never run
        // the product startup path: no tray, clipboard, registration, or user-data services.
        protected override void OnStartup(StartupEventArgs e) { }

        internal void RaiseSessionEnding(SessionEndingCancelEventArgs args) => base.OnSessionEnding(args);
    }
}
