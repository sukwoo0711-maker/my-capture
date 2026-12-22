using System.Collections.Concurrent;
using System.IO;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Settings;
using MyCapture.Core.Localization;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Platform.Shell;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// Saving one setting does the work that setting needs: the shortcuts stay registered and the library
/// index stays as it is unless the change concerns them, and the index is written off the UI thread.
/// </summary>
public sealed class SettingsApplyScopeTests
{
    [Fact]
    public void AnUnrelatedChangeLeavesTheIndexAndTheShortcutsAlone() => Run(host =>
    {
        SettingsApplyResult result = host.Apply(settings => settings.General.PlayCaptureSound = !settings.General.PlayCaptureSound);
        Assert.True(result.Saved);
        Assert.True(result.HotkeysApplied);
        Assert.True(result.LibraryNotice.IsCompletedSuccessfully);
        // The prefix belongs to the library settings, but nothing stored in the index depends on it.
        Assert.True(host.Apply(settings => settings.Queue.FolderFilePrefix = "sheet").Saved);
        Assert.Equal("sheet", host.Queue.FolderFilePrefix);
        host.Queue.Save();
        Assert.Single(host.IndexWriters); // Only the save this test asked for.
        Assert.Equal(0, host.Registrar.Calls);
    });

    [Fact]
    public void ANewLimitWritesTheIndexOnceWithoutHoldingTheCaller() => Run(host =>
    {
        using var disk = new ManualResetEventSlim();
        host.BeforeIndexWrite = () => disk.Wait(TimeSpan.FromSeconds(20));
        SettingsApplyResult result = host.Apply(settings => settings.Queue.MaxItems = 2);
        // The write is still waiting for the disk and the window already has its answer.
        Assert.False(disk.IsSet);
        Assert.False(result.LibraryNotice.IsCompleted);
        // The captures over the limit are the library's own background work.
        Assert.Equal((3, "capacity"), Assert.Single(host.Cleanups));
        disk.Set();
        Assert.Null(Await(result.LibraryNotice));
        Assert.NotEqual(Environment.CurrentManagedThreadId, Assert.Single(host.IndexWriters));
        Assert.Equal(5, host.Reload().Count);
        Assert.Equal(0, host.Registrar.Calls);
    });

    [Fact]
    public void TurningOffTheFolderForNewCapturesIsWrittenToTheIndexOnce() => Run(host =>
    {
        CaptureFolder folder = Await(host.Queue.CreateFolderAsync("work"));
        Assert.True(Await(host.Queue.SetNewCaptureFolderAsync(folder.Id, true)));
        host.IndexWriters.Clear();
        SettingsApplyResult result = host.Apply(settings => settings.Queue.UseCurrentFolderForNewCaptures = false);
        Assert.Null(Await(result.LibraryNotice));
        Assert.Single(host.IndexWriters);
        Assert.Null(host.Queue.DefaultCaptureFolderId);
        Assert.False(host.Reload().UseCurrentFolderForNewCaptures);
    });

    [Fact]
    public void AnIndexThatCannotBeWrittenIsReportedAndTheSettingsStay() => Run(host =>
    {
        host.BeforeIndexWrite = () => throw new IOException("Injected failure");
        SettingsApplyResult result = host.Apply(settings => settings.Queue.MaxItems = 40);
        Assert.True(result.Saved);
        Assert.Equal(UiText.Get("Text_6DDE7DF5BF97"), Await(result.LibraryNotice));
        Assert.Equal(40, host.Live.Queue.MaxItems);
        Assert.Equal(40, host.Store.Load().Queue.MaxItems);
    });

    [Fact]
    public void AShortcutThatWasTakenIsTriedAgainWithAnySetting() => Run(host =>
    {
        // Another program let go of the chord since the start.
        Assert.Single(host.Hotkeys.Failures);
        host.Registrar.Taken.Clear();
        Assert.True(host.Apply(settings => settings.General.PlayCaptureSound = !settings.General.PlayCaptureSound).HotkeysApplied);
        Assert.Empty(host.Hotkeys.Failures);
        Assert.Contains(GlobalHotkeyCommand.CaptureRegion, host.Hotkeys.RegisteredCommands);

        // From here on the same set stays registered, and a different one is registered once.
        int calls = host.Registrar.Calls;
        host.Apply(settings => settings.General.PlayCaptureSound = !settings.General.PlayCaptureSound);
        Assert.Equal(calls, host.Registrar.Calls);
        var chord = new Hotkey(HotkeyModifiers.Control | HotkeyModifiers.Alt, 'Q');
        Assert.True(host.Apply(settings => settings.Hotkeys.CaptureText = chord).HotkeysApplied);
        Assert.Equal(chord, host.Hotkeys.GetAssigned(GlobalHotkeyCommand.CaptureText));
        calls = host.Registrar.Calls;
        Assert.True(host.Apply(settings => settings.Hotkeys.ExcludedPrograms = "game.exe").HotkeysApplied);
        Assert.True(host.Registrar.Calls > calls);
    }, takeCaptureChord: true);

    [Fact]
    public void ASettingsFileThatCannotBeWrittenLeavesTheRegisteredSetInPlace() => Run(host =>
    {
        int calls = host.Registrar.Calls;
        host.FailSettingsWrite = true;
        SettingsApplyResult result = host.Apply(settings => settings.General.PlayCaptureSound = !settings.General.PlayCaptureSound);
        Assert.False(result.Saved);
        Assert.Equal(calls, host.Registrar.Calls);
        Assert.Empty(host.IndexWriters);

        // A set that was changed for the failed save still goes back.
        Hotkey before = host.Live.Hotkeys.Capture;
        Assert.False(host.Apply(settings => settings.Hotkeys.Capture = new Hotkey(HotkeyModifiers.Control | HotkeyModifiers.Alt, 'Q')).Saved);
        Assert.Equal(before, host.Hotkeys.GetAssigned(GlobalHotkeyCommand.CaptureRegion));
    });

    private static T Await<T>(Task<T> task)
    {
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        return task.GetAwaiter().GetResult();
    }

    private static void Run(Action<Host> body, bool takeCaptureChord = false)
    {
        Exception? failure = null;
        var thread = WpfTestThread.Create(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try
            {
                using var host = new Host(takeCaptureChord);
                body(host);
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private sealed class Host : IDisposable
    {
        private readonly NativeMessageWindow _messages = new();
        private readonly AppPaths _paths = AppPaths.CreateForRoot(TestRecycleBin.CreateTempSubdirectory("mc-apply-scope-").FullName);
        private readonly SettingsApplyService _service;

        internal Host(bool takeCaptureChord)
        {
            _paths.EnsureCreated();
            Live = NewInstallDefaults.Create();
            Store = new SettingsStore(_paths, NullLogger<SettingsStore>.Instance)
            {
                WriteAllText = (path, text) =>
                {
                    if (FailSettingsWrite) throw new IOException("Injected failure");
                    AtomicFile.WriteAllText(path, text);
                },
            };
            Store.Save(Live);
            Queue = new CaptureQueue(_paths, Live.Queue, NullLogger<CaptureQueue>.Instance)
            {
                // As in the app, cleanup is handed on. Nothing here goes to the Recycle Bin.
                PrepareRemoval = (_, _) => new LeftInPlace(),
                ScheduleAutomaticRemoval = (ids, reason) => Cleanups.Add((ids.Count, reason)),
            };
            DateTimeOffset now = DateTimeOffset.Now;
            for (int index = 0; index < 5; index++)
            {
                var record = new CaptureRecord { Width = 2, Height = 2, CreatedAt = now.AddMinutes(-index), UpdatedAt = now.AddMinutes(-index) };
                record.RelativeDirectory = CaptureQueue.BuildRelativeDirectory(record.Id, record.CreatedAt);
                Directory.CreateDirectory(Queue.GetDirectory(record));
                File.WriteAllBytes(Queue.GetFilePath(record, CaptureFileNames.Original), [1]); // Loading drops a record without its image.
                Queue.Add(record);
            }
            Queue.Save();
            Queue.BeforePublicationWriteForTest = (path, _) =>
            {
                if (path != _paths.IndexFile) return;
                IndexWriters.Enqueue(Environment.CurrentManagedThreadId);
                BeforeIndexWrite();
            };
            if (takeCaptureChord) Registrar.Taken.Add(Live.Hotkeys.Capture);
            // Neither the desktop's keys nor its front window: every chord goes to the counting registrar.
            Live.Hotkeys.ForceCoreShortcuts = false;
            Hotkeys = new GlobalHotkeyService(_messages, Registrar, NullLogger<GlobalHotkeyService>.Instance, new NoOverride())
            {
                ReadForegroundProgram = () => null,
                ObserveForeground = _ => new NoOverride(),
            };
            Hotkeys.Initialize(Live.Hotkeys);
            Registrar.Calls = 0;
            _service = new SettingsApplyService(Store, () => Live, next => Live = next, Queue, Hotkeys,
                new StartupRegistrationService(new RunKeys(), @"C:\Apps\MyCapture.exe"), NullLogger.Instance);
        }

        internal AppSettings Live { get; private set; }
        internal SettingsStore Store { get; }
        internal CaptureQueue Queue { get; }
        internal GlobalHotkeyService Hotkeys { get; }
        internal CountingRegistrar Registrar { get; } = new();
        /// <summary>The thread of each index write.</summary>
        internal ConcurrentQueue<int> IndexWriters { get; } = new();
        internal List<(int Captures, string Reason)> Cleanups { get; } = [];
        internal Action BeforeIndexWrite { get; set; } = () => { };
        internal bool FailSettingsWrite { get; set; }

        internal SettingsApplyResult Apply(Action<AppSettings> change)
        {
            AppSettings next = Live.DeepClone();
            change(next);
            return _service.Apply(next);
        }

        internal CaptureQueue Reload()
        {
            var queue = new CaptureQueue(_paths, new QueueSettings { MaxItems = 1000 }, NullLogger<CaptureQueue>.Instance);
            queue.Load();
            return queue;
        }

        public void Dispose()
        {
            Hotkeys.Dispose();
            _messages.Dispose();
        }
    }

    private sealed class LeftInPlace : ICaptureRemovalTransaction
    {
        public bool Rollback() => true;
    }

    private sealed class CountingRegistrar : IHotkeyRegistrar
    {
        internal HashSet<Hotkey> Taken { get; } = [];
        internal int Calls { get; set; }

        public bool TryRegister(int id, Hotkey hotkey, out int errorCode, out string errorMessage)
        {
            Calls++;
            bool taken = Taken.Contains(hotkey);
            errorCode = taken ? 1409 : 0;
            errorMessage = taken ? "Hot key is already registered." : string.Empty;
            return !taken;
        }

        public void Unregister(int id) => Calls++;
    }

    private sealed class NoOverride : IHotkeyOverride
    {
        public bool TryClaim(int id, Hotkey hotkey) => false;
        public void Release(int id) { }
        public void Dispose() { }
    }

    private sealed class RunKeys : IRunKeyStore
    {
        private readonly Dictionary<string, string> _values = [];
        public string? GetValue(string name) => _values.GetValueOrDefault(name);
        public void SetValue(string name, string value) => _values[name] = value;
        public void DeleteValue(string name) => _values.Remove(name);
    }
}
