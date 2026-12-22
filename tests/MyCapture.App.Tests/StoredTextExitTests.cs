using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Tests;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// The text of a large library takes a while to delete. An exit waits for it only a moment, and the next
/// launch deletes the rest without being asked again.
/// </summary>
public sealed class StoredTextExitTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const int Captures = 40;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnExitLeavesTheRestToTheNextLaunch(bool keptAgain) => StaTestHost.Run(() =>
    {
        TimeSpan limit = App.StoredTextExitLimit;
        SynchronizationContext? context = SynchronizationContext.Current;
        AppPaths paths = AppPaths.CreateForRoot(TestRecycleBin.CreateTempSubdirectory("mc-stored-text-exit-").FullName);
        try
        {
            paths.EnsureCreated();
            CaptureQueue queue = Queue(paths);
            var store = new SettingsStore(paths, NullLogger<SettingsStore>.Instance);
            AppSettings settings = store.Load();
            settings.Ocr.CacheResults = false;
            store.Save(settings);
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            App.StoredTextExitLimit = TimeSpan.Zero;

            App app = Launch(queue, settings, store);
            var deletion = (Task)Call(app, "DeleteStoredText", CancellationToken.None)!;
            Assert.False(deletion.IsCompleted);
            Wait((Task)Call(app, "StopStoredTextDeletionForExitAsync")!);
            Assert.True(deletion.IsCanceled);
            Assert.InRange(queue.CountStoredText(), Captures / 2, Captures);
            Assert.True(store.WaitForPendingSaves(TimeSpan.FromSeconds(10)));

            AppSettings next = store.Load();
            Assert.True(next.Ocr.StoredTextDeletionPending);
            next.Ocr.CacheResults = keptAgain;
            var reloaded = new CaptureQueue(paths, new QueueSettings { MaxItems = 1000 }, NullLogger<CaptureQueue>.Instance);
            reloaded.Load();
            int left = reloaded.CountStoredText();
            Assert.Equal(queue.CountStoredText(), left);

            app = Launch(reloaded, next, store);
            Call(app, "ResumeStoredTextDeletion");
            Wait((Task)typeof(App).GetField("_storedTextDeletion", Private)!.GetValue(app)!);
            Assert.Equal(keptAgain ? left : 0, reloaded.CountStoredText()); // Text kept again is not deleted.
            Assert.True(store.WaitForPendingSaves(TimeSpan.FromSeconds(10)));
            Assert.False(store.Load().Ocr.StoredTextDeletionPending);
        }
        finally
        {
            App.StoredTextExitLimit = limit;
            SynchronizationContext.SetSynchronizationContext(context);
            TestRecycleBin.DeleteDirectory(paths.DataRoot, recursive: true);
        }
    });

    private static CaptureQueue Queue(AppPaths paths)
    {
        var queue = new CaptureQueue(paths, new QueueSettings { MaxItems = 1000 }, NullLogger<CaptureQueue>.Instance);
        DateTimeOffset now = DateTimeOffset.Now;
        for (int index = 0; index < Captures; index++)
        {
            var record = new CaptureRecord { Width = 2, Height = 2, CreatedAt = now.AddMinutes(-index), UpdatedAt = now.AddMinutes(-index) };
            record.RelativeDirectory = CaptureQueue.BuildRelativeDirectory(record.Id, record.CreatedAt);
            Directory.CreateDirectory(queue.GetDirectory(record));
            File.WriteAllBytes(queue.GetFilePath(record, CaptureFileNames.Original), [1]); // Loading drops a record without its image.
            queue.Add(record);
        }
        queue.CacheMissingOcrAsync(queue.Records.Select(record => new OcrCacheEntry(record.Id, record.ContentRevision,
            "Recognised text", "en-US", OcrQuality.Fast)).ToArray()).GetAwaiter().GetResult();
        Assert.Equal(Captures, queue.CountStoredText());
        return queue;
    }

    private static App Launch(CaptureQueue queue, AppSettings settings, SettingsStore store)
    {
        var app = (App)RuntimeHelpers.GetUninitializedObject(typeof(App));
        foreach ((string field, object value) in new (string, object)[]
                 {
                     ("_queue", queue), ("_settings", settings), ("_storedTextDeletion", Task.CompletedTask),
                     ("_services", new ServiceCollection().AddSingleton(store).BuildServiceProvider()),
                 })
            typeof(App).GetField(field, Private)!.SetValue(app, value);
        return app;
    }

    private static object? Call(App app, string method, params object[] arguments) =>
        typeof(App).GetMethod(method, Private)!.Invoke(app, arguments);

    private static void Wait(Task task)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(30);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);
            Thread.Sleep(1);
        }
        Assert.True(task.IsCompleted, "The deletion did not end.");
        task.GetAwaiter().GetResult();
    }
}
