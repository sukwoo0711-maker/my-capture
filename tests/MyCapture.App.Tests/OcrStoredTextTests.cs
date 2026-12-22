using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Gallery;
using MyCapture.App.Ocr;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Ocr;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>While text is not kept with captures, nothing is recognised for the library either.</summary>
public sealed class OcrStoredTextTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NothingIsRecognisedWhileTextIsNotKept(bool automatic)
    {
        var settings = new OcrSettings { CacheResults = false };
        var (queue, service, engine) = Library(captures: 2, settings);
        // The engine never answers here: a pass that started anyway fails the test instead of holding it.
        Assert.Equal(OcrIndexingOutcome.NothingToDo, await service.IndexMissingAsync(automatic).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, engine.Calls);
        Assert.Empty(queue.Activities.Running);

        settings.CacheResults = true;
        engine.Answer.SetResult(OcrResult.Success("indexed text", "en-US", [], TimeSpan.Zero));
        Assert.Equal(OcrIndexingOutcome.Completed, await service.IndexMissingAsync(automatic));
        Assert.Equal(2, engine.Calls);
        Assert.Equal(2, queue.CountStoredText());
    }

    [Fact]
    public async Task TurningItOffEndsTheRunningPassWithoutKeepingItsText()
    {
        var settings = new OcrSettings();
        var (queue, service, engine) = Library(captures: 3, settings);
        Task<OcrIndexingOutcome> pass = service.IndexMissingAsync(automatic: true);
        await engine.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        settings.CacheResults = false;
        service.StopPass();
        Assert.Equal(OcrIndexingOutcome.Cancelled, await pass.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, engine.Calls);
        Assert.Equal(0, queue.CountStoredText());
        Assert.All(queue.Records, record => Assert.False(record.HasCurrentOcrIndex));
        service.StopPass(); // Nothing runs any more.
    }

    private static (CaptureQueue Queue, OcrIndexingService Service, Engine Engine) Library(int captures, OcrSettings settings)
    {
        AppPaths paths = AppPaths.CreateForRoot(OwnedTestDirectory.Create("mc-stored-text-"));
        paths.EnsureCreated();
        var queue = new CaptureQueue(paths, new QueueSettings(), NullLogger<CaptureQueue>.Instance);
        for (int index = 0; index < captures; index++)
        {
            var record = new CaptureRecord { RelativeDirectory = Guid.NewGuid().ToString("N"), Width = 10, Height = 10 };
            queue.Add(record);
            Directory.CreateDirectory(queue.GetDirectory(record));
            File.WriteAllBytes(queue.GetFilePath(record, CaptureFileNames.Original), [1]);
        }
        var engine = new Engine();
        var service = new OcrIndexingService(new GalleryController(queue, NullLogger<GalleryController>.Instance), engine,
            queue.GetDirectory, () => settings, NullLogger<OcrIndexingService>.Instance);
        return (queue, service, engine);
    }

    private sealed class Engine : IOcrService
    {
        public int Calls { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<OcrResult> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsAvailable => true;
        public IReadOnlyList<string> SupportedLanguages => ["en-US"];

        public Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            Started.TrySetResult();
            return Answer.Task.WaitAsync(cancellationToken);
        }
    }
}
