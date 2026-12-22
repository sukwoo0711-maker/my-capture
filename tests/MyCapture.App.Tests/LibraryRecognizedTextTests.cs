using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.App.Ocr;
using MyCapture.App.Recording;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Ocr;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>Text recognised from the library is stored without the window waiting for the disk.</summary>
public sealed class LibraryRecognizedTextTests
{
    [Fact]
    public Task StoringRecognizedText_KeepsTheWindowRespondingWhileTheIndexIsWritten() =>
        SettingsThemePreviewTests.RunIsolated(nameof(StoringRecognizedText_KeepsTheWindowRespondingWhileTheIndexIsWritten), () =>
        {
            var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            application.Resources["BoolToVisibility"] = new BoolToVisibilityConverter();
            application.Resources["PinLabel"] = new PinLabelConverter();
            application.Resources["IsHeaderRow"] = new IsHeaderRowConverter();
            string root = OwnedTestDirectory.Create("mc-library-ocr-");
            var paths = AppPaths.CreateForRoot(root);
            paths.EnsureCreated();
            var settings = new AppSettings();
            var queue = new CaptureQueue(paths, settings.Queue, NullLogger<CaptureQueue>.Instance);
            var record = new CaptureRecord { Width = 2, Height = 2 };
            queue.Add(record);
            Directory.CreateDirectory(queue.GetDirectory(record));
            File.WriteAllBytes(queue.GetFilePath(record, CaptureFileNames.Original), [0]);
            var controller = new GalleryController(queue, NullLogger<GalleryController>.Instance);
            var model = new GalleryViewModel(controller, _ => "missing.jpg", 96);
            var persistence = new CapturePersistenceService(queue, paths, () => settings.Queue,
                NullLogger<CapturePersistenceService>.Instance);
            var commit = new CaptureCommitService(persistence, () => settings, () => paths,
                NullLogger<CaptureCommitService>.Instance, (_, _) => Task.FromResult(true));
            var ocr = new NoOcr();
            using var presenter = new OcrResultPresenter(ocr, Dispatcher.CurrentDispatcher, _ => { }, NullLogger.Instance);
            var indexing = new OcrIndexingService(controller, ocr, queue.GetDirectory, () => settings.Ocr,
                NullLogger<OcrIndexingService>.Instance, Dispatcher.CurrentDispatcher);
            var window = new GalleryWindow(model, controller,
                new GalleryReeditLoader(queue, NullLogger<GalleryReeditLoader>.Instance), commit, queue,
                new VideoLibraryService(queue, paths, NullLogger<VideoLibraryService>.Instance), paths,
                NullLoggerFactory.Instance, presenter, () => settings.Ocr, indexing, new NoPrivacy(), NullLogger.Instance);
            using var writing = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            queue.BeforePublicationWriteForTest = (_, _) =>
            {
                writing.Set();
                if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
            };
            Task storing = Task.CompletedTask;
            try
            {
                storing = window.CacheRecognizedTextAsync(model.FindTile(record.Id)!, record.ContentRevision,
                    OcrResult.Success("회의실 예약", "ko-KR", [], TimeSpan.Zero));
                Assert.True(writing.Wait(TimeSpan.FromSeconds(15)));
                bool answered = false;
                window.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => answered = true));
                Pump(() => answered);
                Assert.False(storing.IsCompleted, "The window waited for the index to be written.");
            }
            finally
            {
                release.Set();
                Pump(() => storing.IsCompleted);
                window.CloseForExit();
            }

            storing.GetAwaiter().GetResult();
            Assert.True(controller.Find(record.Id)!.HasCurrentOcrIndex);
            var reloaded = new CaptureQueue(paths, settings.Queue, NullLogger<CaptureQueue>.Instance);
            reloaded.Load();
            Assert.Equal("회의실 예약", Assert.Single(reloaded.Records).OcrText);
            application.Shutdown();
        }, typeof(LibraryRecognizedTextTests));

    private static void Pump(Func<bool> condition)
    {
        DateTime until = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException();
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }
    }

    private sealed class NoOcr : IOcrService
    {
        public bool IsAvailable => false;
        public IReadOnlyList<string> SupportedLanguages => [];
        public Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Storing a result must not recognise again.");
    }

    private sealed class NoPrivacy : IPrivacyRedactionService
    {
        public bool IsAvailable => false;
        public Task<PrivacyRedactionResult> FindAsync(System.Windows.Media.Imaging.BitmapSource bitmap,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Storing a result must not recognise again.");
    }
}
