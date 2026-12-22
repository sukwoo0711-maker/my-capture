using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using MyCapture.App.Editing;
using MyCapture.App.Themes;
using MyCapture.Core.Storage;
using MyCapture.Core.Themes;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// A finished draft is the app's own copy, including the original pixels under a mosaic. Its files leave
/// the disk without the Recycle Bin, and files still in use never make a save or a discard look failed.
/// </summary>
public sealed class EditDraftCleanupTests
{
    [Fact]
    public void AFinishedDraftWhoseFilesAreInUse_DoesNotReportAFailedSave() => StaTestHost.Run(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        string root = TestRecycleBin.CreateTempSubdirectory("mc-draft-in-use-").FullName;
        int deletions = 0;
        var store = new EditDraftStore(root, _ => { deletions++; throw new IOException("In use"); });
        var failures = new List<Exception>();
        var session = new EditDraftSession(store, Dispatcher.CurrentDispatcher,
            () => Task.FromResult<DraftSnapshot?>(new DraftSnapshot("image", "{}", [], new Dictionary<string, byte[]>())), failures.Add);
        session.Changed();
        Wait(session.FlushAsync());
        Assert.Single(store.ReadAvailable());

        Task<bool> saved = session.RetireAsync();
        Wait(saved);
        Assert.True(saved.Result);
        Assert.Empty(failures);
        Assert.Empty(store.ReadAvailable());
        // The close that follows the save tries the deletion once more.
        Task<bool> closed = session.RetireAsync();
        Wait(closed);
        Assert.True(closed.Result);
        Assert.Equal(2, deletions);
        Assert.Empty(failures);
    });

    [Fact]
    public Task Startup_DeletesFinishedDraftsAndDiscardSucceedsWhileFilesAreInUse() =>
        SettingsThemePreviewTests.RunIsolated(nameof(Startup_DeletesFinishedDraftsAndDiscardSucceedsWhileFilesAreInUse), () =>
        {
            string root = OwnedTestDirectory.Create("mc-draft-startup-");
            try
            {
                var app = new StartupSuppressedApp { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                foreach (string name in new[] { "Tokens", "Symbols", "Controls" })
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary
                    { Source = new Uri($"pack://application:,,,/MyCapture;component/Themes/{name}.xaml") });
                ThemeService.Apply(AppTheme.Daylight);
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                AppPaths paths = AppPaths.CreateForRoot(Path.Combine(root, "data"));
                using ServiceProvider services = new ServiceCollection().AddSingleton(paths).BuildServiceProvider();
                Field("_services").SetValue(app, services);
                string drafts = Path.Combine(paths.DataRoot, "edit-drafts");
                var earlier = new EditDraftStore(drafts, _ => throw new IOException("In use"));
                Guid finished = Guid.NewGuid();
                WriteDraft(earlier, finished);
                Assert.Throws<IOException>(() => earlier.RetireAsync(finished).GetAwaiter().GetResult());
                Directory.CreateDirectory(Path.Combine(drafts, ".removed-" + Guid.NewGuid().ToString("N"), "blobs"));

                Wait(app.InitializeEditRecoveryAsync());
                PumpUntil(() => Directory.GetFileSystemEntries(drafts).Length == 0);

                // The user discards a draft while something still reads its files.
                int errors = 0;
                var watch = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(50) };
                watch.Tick += (_, _) =>
                {
                    foreach (ThemedDialog dialog in app.Windows.OfType<ThemedDialog>().ToArray()) { errors++; dialog.Close(); }
                };
                watch.Start();
                typeof(MyCapture.App.App).GetProperty("DraftStore", Private)!.SetValue(app, earlier);
                Guid unwanted = Guid.NewGuid();
                WriteDraft(earlier, unwanted);
                EditDraft draft = Assert.Single(earlier.ReadAvailable()).Draft;
                var discard = (Task<bool>)typeof(MyCapture.App.App).GetMethod("ResolveDraftAsync", Private)!
                    .Invoke(app, [draft, DraftRecoveryChoice.Discard, null])!;
                Wait(discard);
                watch.Stop();
                Assert.True(discard.Result);
                Assert.Equal(0, errors);
                Assert.Empty(earlier.ReadAvailable());
                Assert.True(earlier.IsRetired(unwanted));
            }
            finally { OwnedTestDirectory.Delete(root); }
        }, typeof(EditDraftCleanupTests));

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static FieldInfo Field(string name) => typeof(MyCapture.App.App).GetField(name, Private)
        ?? throw new MissingFieldException(nameof(MyCapture.App.App), name);

    private static void WriteDraft(EditDraftStore store, Guid id) => store.WriteAsync(id, 1, "image", "edit", [],
        new Dictionary<string, byte[]> { ["original.png"] = [1, 2, 3] }, () => true).GetAwaiter().GetResult();

    private static void Wait(Task task)
    {
        PumpUntil(() => task.IsCompleted);
        task.GetAwaiter().GetResult();
    }

    private static void PumpUntil(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), "timed out");
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
    }

    private sealed class StartupSuppressedApp : MyCapture.App.App
    {
        // Never the product startup path: no tray, clipboard, registration or user data.
        protected override void OnStartup(StartupEventArgs e) { }
    }
}
