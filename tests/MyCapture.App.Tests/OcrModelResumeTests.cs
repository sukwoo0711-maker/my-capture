using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Windows;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Ocr;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Ocr;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class OcrModelResumeTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly byte[] Payload = [1, 2, 3, 4, 5, 6, 7, 8];
    private static readonly OcrModelFile Detector = OcrModelCatalog.Detection with
    {
        Uri = "https://example.test/detector", MinimumBytes = 1, ExpectedBytes = Payload.Length,
        ExpectedSha256 = Convert.ToHexString(SHA256.HashData(Payload)),
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedDetectorResumesAfterRestartAndVerifiesTheWholeFile(bool cancel)
    {
        using var fixture = new Fixture();
        using var stop = new CancellationTokenSource();
        fixture.Server.Respond = request =>
        {
            Assert.Null(request.Headers.Range);
            return new(HttpStatusCode.OK) { Content = new StreamContent(new InterruptedStream(cancel ? stop : null)) };
        };
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Store.EnsureFileAsync(Detector, stop.Token));
        else
            await Assert.ThrowsAsync<IOException>(() => fixture.Store.EnsureFileAsync(Detector, stop.Token));
        Assert.False(File.Exists(fixture.Target));
        Assert.Equal(Payload[..3], File.ReadAllBytes(fixture.Partial));

        fixture.Server.Respond = request =>
        {
            Assert.Equal("bytes=3-", request.Headers.Range?.ToString());
            return Suffix(3);
        };
        var restarted = new OcrModelStore(fixture.Paths, fixture.Http, NullLogger.Instance);
        await restarted.EnsureFileAsync(Detector, CancellationToken.None);
        Assert.Equal(Payload, File.ReadAllBytes(fixture.Target));
        Assert.False(File.Exists(fixture.Partial));
        Assert.True(restarted.IsPresent(Detector));
        Assert.Equal(2, fixture.Server.Calls);
        output.WriteLine("Model assertions completed.");
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.RequestedRangeNotSatisfiable)]
    [InlineData(HttpStatusCode.PartialContent)]
    public async Task IgnoredRejectedOrMisalignedRangeRestartsAtZero(HttpStatusCode status)
    {
        using var fixture = new Fixture();
        File.WriteAllBytes(fixture.Partial, [9, 9, 9]);
        fixture.Server.Respond = request =>
        {
            if (fixture.Server.Calls == 1)
            {
                Assert.Equal("bytes=3-", request.Headers.Range?.ToString());
                if (status == HttpStatusCode.PartialContent) return Suffix(2);
                if (status != HttpStatusCode.OK) return new(status);
            }
            else Assert.Null(request.Headers.Range);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Payload) };
        };
        await fixture.Store.EnsureFileAsync(Detector, CancellationToken.None);
        Assert.Equal(Payload, File.ReadAllBytes(fixture.Target));
        Assert.Equal(status == HttpStatusCode.OK ? 1 : 2, fixture.Server.Calls);
        output.WriteLine("Model assertions completed.");
    }

    [Fact]
    public async Task DamagedPrefixCannotBePublishedWithACorrectSuffix()
    {
        using var fixture = new Fixture();
        File.WriteAllBytes(fixture.Partial, [9, 9, 9]);
        fixture.Server.Respond = _ => Suffix(3);
        await Assert.ThrowsAsync<CryptographicException>(() => fixture.Store.EnsureFileAsync(Detector, CancellationToken.None));
        Assert.False(File.Exists(fixture.Target));
        Assert.False(File.Exists(fixture.Partial));
        output.WriteLine("Model assertions completed.");
    }

    [Fact]
    public async Task StartupRetriesMissingDetectorOnlyWhenAllowedAndKeepsRecognitionAvailable()
    {
        using var fixture = new Fixture();
        OcrModelStore store = fixture.WithRequiredModels();
        var environment = new DownloadEnvironment { Defer = true };
        var coordinator = new OcrModelDownloadCoordinator(store, environment);
        Assert.False(await coordinator.EnsureAsync(OcrQuality.Accurate, true, CancellationToken.None));
        Assert.Equal(0, fixture.Server.Calls);
        environment.Defer = false;
        fixture.Server.Respond = request =>
        {
            Assert.Equal(OcrModelCatalog.Detection.Uri, request.RequestUri!.AbsoluteUri);
            return new(HttpStatusCode.ServiceUnavailable);
        };
        Assert.True(await coordinator.EnsureAsync(OcrQuality.Accurate, true, CancellationToken.None));
        Assert.Equal(1, fixture.Server.Calls);
        Assert.True(store.HasRequiredModels);
        Assert.False(new OcrAccuracyModel(store, environment).IsReady);

        // An ordinary recognition reaches session creation with the bundled detector
        // without retrying the network or loading the synthetic weights.
        bool initializing = false;
        var runtime = new OnnxRuntimeInitialization(() =>
        {
            initializing = true;
            throw new InvalidOperationException("Stop before opening synthetic weights.");
        });
        using var engine = new NeuralOcrEngine(store, NullLogger<NeuralOcrEngine>.Instance, runtime);
        await engine.ModelVerificationTask;
        await engine.RecognizeAsync(OcrRequest.FromBytes([1], useNeuralModel: true), CancellationToken.None);
        Assert.True(initializing);
        Assert.Equal(1, fixture.Server.Calls);
        output.WriteLine("Model assertions completed.");
    }

    [Theory]
    [InlineData("ko")]
    [InlineData("en")]
    public void AccurateResultShowsBundledDetectorUntilVerifiedDownloadIsPresent(string language)
        => Ocr410Fixture.RunSta(() =>
    {
        using var culture = UiText.UseLanguage(language);
        using var fixture = new Fixture();
        OcrModelStore store = fixture.WithRequiredModels();
        var window = new OcrResultWindow { SuppressPresentation = true };
        try
        {
            var settings = new OcrSettings { AccuracySuggestionDismissed = true };
            window.ConfigureAccuracy(new OcrAccuracyOptions(() => settings, () => { },
                new OcrAccuracyModel(store, new DownloadEnvironment())), _ => Task.CompletedTask, () => { });
            window.ShowResult(OcrResult.Success("fixture", "en-US", [], TimeSpan.Zero)
                .WithQuality(OcrQuality.Accurate), "fixture");
            window.CompleteAccuracyPresentation();
            CompleteCheck();
            Assert.Equal(Visibility.Visible, window.AccuracySuggestion.Visibility);
            Assert.Equal(UiText.Get("Ocr_BundledDetector"), KoreanWordWrap.Strip(window.AccuracySuggestionText.Text));
            Assert.Equal(Visibility.Collapsed, window.AccuracyAction.Visibility);
            File.WriteAllBytes(fixture.Target, new byte[OcrModelCatalog.Detection.MinimumBytes]);
            window.RefreshAccuracy();
            CompleteCheck();
            Assert.Equal(Visibility.Collapsed, window.AccuracySuggestion.Visibility);
            Assert.Equal(0, fixture.Server.Calls);
            output.WriteLine("Model assertions completed.");
        }
        finally { window.CloseForExit(); }

        void CompleteCheck()
        {
            OcrTranslationWindowTests.PumpUntil(() => window.AccuracyModelCheckTask.IsCompleted);
            window.AccuracyModelCheckTask.GetAwaiter().GetResult();
        }
    });

    private static HttpResponseMessage Suffix(int offset)
    {
        var content = new ByteArrayContent(Payload[offset..]);
        content.Headers.ContentRange = new ContentRangeHeaderValue(offset, Payload.Length - 1, Payload.Length);
        return new(HttpStatusCode.PartialContent) { Content = content };
    }

    private sealed class InterruptedStream(CancellationTokenSource? stop) : MemoryStream(Payload[..3])
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < Length) return base.ReadAsync(buffer, cancellationToken);
            stop?.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException("Synthetic disconnect.");
        }
    }

    private sealed class DownloadEnvironment : IOcrDownloadEnvironment
    {
        internal bool Defer { get; set; }
        public bool ShouldDeferBackgroundDownload() => Defer;
    }

    private sealed class Handler : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        internal Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } =
            _ => throw new InvalidOperationException("No request expected.");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(Respond(request));
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = OwnedTestDirectory.Create("ocr-resume-");
        internal Handler Server { get; } = new();
        internal AppPaths Paths { get; }
        internal HttpClient Http { get; }
        internal OcrModelStore Store { get; }
        internal string Target => Store.PathFor(Detector);
        internal string Partial => Target + ".download";

        internal Fixture()
        {
            Paths = AppPaths.CreateForRoot(_root);
            Directory.CreateDirectory(Paths.OcrModelsRoot);
            Http = new HttpClient(Server);
            Store = new OcrModelStore(Paths, Http, NullLogger.Instance);
        }

        internal OcrModelStore WithRequiredModels()
        {
            foreach (OcrModelFile file in OcrModelCatalog.Required)
                File.WriteAllBytes(Store.PathFor(file), new byte[file.MinimumBytes]);
            return new OcrModelStore(Paths, Http, NullLogger.Instance, stream =>
                Convert.FromHexString(OcrModelCatalog.Required.Concat(OcrModelCatalog.Optional)
                    .Single(file => file.FileName == Path.GetFileName(((FileStream)stream).Name)).ExpectedSha256!));
        }

        public void Dispose()
        {
            Http.Dispose();
            OwnedTestDirectory.Delete(_root);
        }
    }
}
