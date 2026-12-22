using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.App.Recording;
using MyCapture.Core.Queue;
using MyCapture.Core.Recording;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Platform.Recording;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// A window that ends an export, or replaces a prepared file, must not stand still while the temporary
/// files are deleted. Each test holds one of them open, so its deletion fails on the thread that tried it.
/// </summary>
public sealed class OffDispatcherCleanupTests
{
    [Fact]
    public void EndingAFolderExport_ReleasesItsCapturesAtOnceAndDeletesTheCopiesElsewhere() => StaTestHost.Run(() =>
    {
        string root = OwnedTestDirectory.Create("mc-export-cleanup-");
        try
        {
            AppPaths paths = AppPaths.CreateForRoot(root);
            paths.EnsureCreated();
            var queue = new CaptureQueue(paths, new QueueSettings(), NullLogger<CaptureQueue>.Instance);
            CaptureRecord[] records = [Add(queue), Add(queue)];
            string staging = Path.Combine(root, "staging");
            var exporter = new GalleryFolderExportService(queue, staging);
            GalleryFolderExportService.PreparedFolderExport prepared =
                exporter.PrepareAsync(exporter.BuildCapturePlan(records)).GetAwaiter().GetResult();
            Assert.All(records, record => Assert.False(queue.Remove(record.Id)));

            using (var deletions = new FailedDeletions())
            using (File.Open(prepared.Paths[0], FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                prepared.Dispose();
                Assert.All(records, record => Assert.True(queue.Remove(record.Id)));
                prepared.Cleanup.GetAwaiter().GetResult();
                deletions.AssertOnlyOffThisThread();
            }
            // The other copy went; the one in use is left for the two-day cleanup of this folder.
            Assert.Equal(prepared.Paths[0], Assert.Single(Directory.EnumerateFiles(prepared.BatchRoot)));
            Assert.Equal(prepared.BatchRoot, Assert.Single(Directory.EnumerateFileSystemEntries(staging)));
        }
        finally { OwnedTestDirectory.Delete(root); }
    });

    [Fact]
    public void ImageExport_DeletesAReplacedAndAnUnusedDragFileElsewhere() => StaTestHost.Run(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var stages = new ConcurrentQueue<OwnedImageExportStage>();
        var dialog = new ImageReductionExportDialog(Image(), "capture.png")
        {
            ScheduleRecalculation = (_, _) => new Scheduled(),
            CreateStage = result =>
            {
                OwnedImageExportStage stage = OwnedImageExportStage.Create(result);
                stages.Enqueue(stage);
                return stage;
            },
        };
        try
        {
            Wait(dialog.UpdatePreviewAsync());
            using (var deletions = new FailedDeletions())
            using (File.Open(stages.Last().FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                dialog.TargetReductionPercent = 40; // the slider moves on
                PumpUntil(() => deletions.Any);
                deletions.AssertOnlyOffThisThread();
            }

            Wait(dialog.UpdatePreviewAsync());
            Assert.Equal(2, stages.Count);
            using (var deletions = new FailedDeletions())
            using (File.Open(stages.Last().FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                dialog.Close();
                PumpUntil(() => deletions.Any);
                deletions.AssertOnlyOffThisThread();
            }
        }
        finally
        {
            dialog.Close();
            foreach (OwnedImageExportStage stage in stages) stage.Dispose();
        }
    });

    [Fact]
    public void GifExport_DeletesAReplacedAndAnUnusedRenderElsewhere() => StaTestHost.Run(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var recording = new RecordingResult(Path.Combine(AppContext.BaseDirectory, "never-opened.mp4"), 3000, 15, 45, 320, 180);
        var dialog = new VideoExportDialog(recording, VideoEditDocument.CreateFor(320, 180, 3000), NullLoggerFactory.Instance, gif: true);
        FieldInfo result = typeof(VideoExportDialog).GetField("_result", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var renders = new List<VideoExportCalculation>();
        VideoExportCalculation Render()
        {
            // A sample of the whole range is kept as the finished export.
            renders.Add(VideoExportCalculation.CalculateGif(path => File.WriteAllBytes(path, [71, 73, 70]), CancellationToken.None));
            result.SetValue(dialog, renders[^1]);
            Assert.True(dialog.HasMeasuredResult);
            return renders[^1];
        }
        try
        {
            using (var deletions = new FailedDeletions())
            using (File.Open(Render().ResultPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                dialog.QualityIndex = dialog.QualityIndex == 0 ? 1 : 0;
                Assert.False(dialog.HasMeasuredResult);
                PumpUntil(() => deletions.Any);
                deletions.AssertOnlyOffThisThread();
            }

            using (var deletions = new FailedDeletions())
            using (File.Open(Render().ResultPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                dialog.Close();
                PumpUntil(() => deletions.Any);
                deletions.AssertOnlyOffThisThread();
            }
        }
        finally
        {
            dialog.Close();
            foreach (VideoExportCalculation render in renders) render.Dispose();
        }
    });

    private static CaptureRecord Add(CaptureQueue queue)
    {
        var record = new CaptureRecord { Id = Guid.NewGuid(), Width = 2, Height = 2 };
        queue.Add(record);
        Directory.CreateDirectory(queue.GetDirectory(record));
        File.WriteAllBytes(queue.GetFilePath(record, CaptureFileNames.Rendered), [1, 2, 3]);
        return record;
    }

    private static BitmapSource Image()
    {
        BitmapSource image = BitmapSource.Create(32, 24, 96, 96, PixelFormats.Bgra32, null, new byte[32 * 24 * 4], 32 * 4);
        image.Freeze();
        return image;
    }

    private static void Wait(Task task)
    {
        PumpUntil(() => task.IsCompleted);
        task.GetAwaiter().GetResult();
    }

    private static void PumpUntil(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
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

    private sealed class Scheduled : IDisposable
    {
        public void Dispose() { }
    }

    /// <summary>The threads on which a file in use refused to be deleted; the handler runs on the thread that throws.</summary>
    private sealed class FailedDeletions : IDisposable
    {
        private const int SharingViolation = 32;
        private readonly ConcurrentBag<int> _threads = [];
        private readonly int _dispatcher = Environment.CurrentManagedThreadId;

        internal FailedDeletions() => AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;

        internal bool Any => !_threads.IsEmpty;

        internal void AssertOnlyOffThisThread()
        {
            Assert.NotEmpty(_threads);
            Assert.DoesNotContain(_dispatcher, _threads);
        }

        private void OnFirstChance(object? sender, FirstChanceExceptionEventArgs e)
        {
            if (e.Exception is IOException error && ((error.HResult & 0xFFFF) == SharingViolation
                || error.InnerException is Win32Exception { NativeErrorCode: SharingViolation }))
                _threads.Add(Environment.CurrentManagedThreadId);
        }

        public void Dispose() => AppDomain.CurrentDomain.FirstChanceException -= OnFirstChance;
    }
}
