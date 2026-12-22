using MyCapture.Core.Platform;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using MyCapture.Platform.Imaging;
using RapidOcrNet;
using SkiaSharp;

namespace MyCapture.Ocr;

/// <summary>
/// PP-OCRv5 text recognizer for captures and imported images. Detection uses the RapidAI
/// server detector; the Korean mobile recognizer also covers digits and Latin text.
/// </summary>
internal sealed class NeuralOcrEngine : IDisposable
{
    // Opt-in diagnostic boundaries only; the null production path does not read the clock.
    internal enum WholeObservationStage { BeforeTaskRun, WorkerEntered, BeforeDetect, AfterDetect }
    /// <summary>
    /// The row recognizer leaves after this quiet spell. Pictures translated one after another
    /// share it, and it is gone well before a closed translation pin's memory settles.
    /// </summary>
    internal static readonly TimeSpan RowReaderIdleRelease = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The whole-image sessions (detector, angle classifier and recognizer) leave after this quiet
    /// spell. Library indexing reads new captures one after another on them; before, the first
    /// Accurate reading kept them, and everything they had allocated, until the app exited.
    /// </summary>
    internal static readonly TimeSpan EngineIdleRelease = TimeSpan.FromSeconds(20);

    private readonly OcrModelStore _store;
    private readonly ILogger _log;
    private readonly OnnxRuntimeInitialization _runtime;
    private readonly TimeSpan _engineIdleRelease;
    private readonly IReadOnlyList<KeyValuePair<string, string>> _wholeSessionConfigEntries;
    private readonly Action<SessionOptions, string, string, string, string>? _wholeSessionInitializing;
    private readonly Action<RapidOcrNet.OcrResult>? _wholeResultObserved;
    private readonly IProgress<(int Completed, int Total)>? _wholeProgressObserved;
    private readonly Action<WholeObservationStage, long>? _wholeStageObserved;
    private readonly object _sync = new();
    private readonly object _rowSync = new();
    private readonly Timer _engineIdle;
    private readonly Timer _rowIdle;
    private RapidOcr? _engine;
    private bool _usingBundledDetector;
    private TextRecognizer? _rowReader;
    private long _retryInitializationAt;
    internal Func<long> InitializationClock { get; init; } = static () => Environment.TickCount64;
    private bool _disposed;

    internal NeuralOcrEngine(
        OcrModelStore store,
        ILogger<NeuralOcrEngine> log,
        OnnxRuntimeInitialization? runtime = null,
        TimeSpan? engineIdleRelease = null,
        bool disableWholeSessionSpinning = false,
        Action<SessionOptions, string, string, string, string>? wholeSessionInitializing = null,
        Action<RapidOcrNet.OcrResult>? wholeResultObserved = null,
        IProgress<(int Completed, int Total)>? wholeProgressObserved = null)
        : this(store, log, runtime, engineIdleRelease, disableWholeSessionSpinning,
            wholeSessionInitializing, wholeResultObserved, wholeProgressObserved, wholeStageObserved: null)
    {
    }

    // Preserve the original constructor signature; only a diagnostic caller selects this overload.
    // runtimeWholeSessionSpinning restores ONNX Runtime's own spin for a comparison run.
    internal NeuralOcrEngine(
        OcrModelStore store,
        ILogger<NeuralOcrEngine> log,
        OnnxRuntimeInitialization? runtime,
        TimeSpan? engineIdleRelease,
        bool disableWholeSessionSpinning,
        Action<SessionOptions, string, string, string, string>? wholeSessionInitializing,
        Action<RapidOcrNet.OcrResult>? wholeResultObserved,
        IProgress<(int Completed, int Total)>? wholeProgressObserved,
        Action<WholeObservationStage, long>? wholeStageObserved,
        bool runtimeWholeSessionSpinning = false)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _runtime = runtime ?? OnnxRuntimeInitialization.Shared;
        _engineIdleRelease = engineIdleRelease ?? EngineIdleRelease;
        _wholeSessionConfigEntries = WholeSessionConfigEntries(disableWholeSessionSpinning, runtimeWholeSessionSpinning);
        _wholeSessionInitializing = wholeSessionInitializing;
        _wholeResultObserved = wholeResultObserved;
        _wholeProgressObserved = wholeProgressObserved;
        _wholeStageObserved = wholeStageObserved;
        _engineIdle = new Timer(_ => ReleaseEngineIfIdle(), null, Timeout.Infinite, Timeout.Infinite);
        _rowIdle = new Timer(_ => ReleaseRowReaderIfIdle(), null, Timeout.Infinite, Timeout.Infinite);
        ModelVerificationTask = _store.PreVerifyInstalledModelsAsync();
    }

    /// <summary>
    /// Installed-model verification runs independently of construction and never downloads weights.
    /// </summary>
    internal Task ModelVerificationTask { get; }

    /// <summary>Raised on the releasing thread after the whole-image sessions have left.</summary>
    internal event Action? EngineReleased;

    /// <summary>Raised on the releasing thread after the row recognizer has left.</summary>
    internal event Action? RowReaderReleased;

    internal bool CanRun => AppArchitecture.SupportsNeuralOcr && _store.HasRequiredModels;

    /// <summary>Whether the whole-image sessions are loaded now; they leave after <see cref="EngineIdleRelease"/>.</summary>
    /// <remarks>Read without the lock, so a question never makes the idle timer miss its turn.</remarks>
    internal bool IsReady => Volatile.Read(ref _engine) is not null;

    internal async Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!AppArchitecture.SupportsNeuralOcr) return OcrResult.Unavailable(UiText.Get("Text_D6580A6EEFB2"));
        if (!await _store.EnsureRequiredAsync(cancellationToken).ConfigureAwait(false))
        {
            return OcrResult.Unavailable(UiText.Get("Text_D6580A6EEFB2"));
        }

        // ONNX init + detect must not run on the WPF dispatcher. A large receipt otherwise
        // freezes the shell long enough to look like a hang or failed launch.
        _wholeStageObserved?.Invoke(WholeObservationStage.BeforeTaskRun, Stopwatch.GetTimestamp());
        return await Task.Run(() => RecognizeOnWorker(request, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    private OcrResult RecognizeOnWorker(OcrRequest request, CancellationToken cancellationToken)
    {
        _wholeStageObserved?.Invoke(WholeObservationStage.WorkerEntered, Stopwatch.GetTimestamp());
        if (!TryInitialize())
        {
            return OcrResult.Unavailable(UiText.Get("Text_D6580A6EEFB2"));
        }

        BitmapSource? source = Decode(request);
        if (source is null)
        {
            return OcrResult.Failed(UiText.Get("Text_475D185DC33B"), TimeSpan.Zero);
        }

        try
        {
            lock (_sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // The idle timer may have taken the sessions since the check above; they load again.
                if (!TryInitializeLocked()) return OcrResult.Unavailable(UiText.Get("Text_D6580A6EEFB2"));
                RapidOcr engine = _engine ?? throw new InvalidOperationException("PP-OCR session was not initialized.");
                SetEngineIdle(Timeout.InfiniteTimeSpan);
                try
                {
                    return DetectRegions(engine, source, request.EnhanceContrast, cancellationToken);
                }
                finally
                {
                    if (!SetEngineIdle(_engineIdleRelease)) ReleaseEngine();
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "PP-OCR detect failed");
            return OcrResult.Failed(UiText.Get("Text_AA254F35F02E"), TimeSpan.Zero);
        }
    }

    /// <summary>
    /// RapidOCR shrinks the longest edge to 1024 pixels before it looks for text, which loses the small text of
    /// a large capture. Up to this size a capture is read at once.
    /// </summary>
    private const int WholeCaptureLimit = 1536;

    /// <summary>Reduced from this size, 13-pixel text is still found, light on a dark window included.</summary>
    private const int BandSide = 1280;

    /// <summary>
    /// The bands of a larger capture that are read one after another, each with the scale and about the pixels of a
    /// <see cref="BandSide"/> square. They span its full width, so that no row of text is cut in two.
    /// </summary>
    internal static IEnumerable<OcrTile> Bands(int width, int height, IReadOnlyList<(int Top, int Bottom)>? tallRows = null) =>
        OcrTile.Split(width, height, width, Math.Max(384, BandSide * BandSide / width), tallRows);

    private OcrResult DetectRegions(RapidOcr engine, BitmapSource source, bool enhanceContrast,
        CancellationToken cancellationToken)
    {
        RapidOcrOptions options = CreateOptions();
        if (Math.Max(source.PixelWidth, source.PixelHeight) <= WholeCaptureLimit)
        {
            using SKBitmap whole = PrepareRegion(source, enhanceContrast);
            return Detect(whole, options);
        }

        var watch = Stopwatch.StartNew();
        OcrTile[] bands = [.. Bands(source.PixelWidth, source.PixelHeight)];
        if (bands.Length > 1)
        {
            int shared = bands[0].Crop.Y + bands[0].Crop.Height - bands[1].Crop.Y;
            bands = [.. Bands(source.PixelWidth, source.PixelHeight, TallRows(engine, source, shared, enhanceContrast, cancellationToken))];
        }
        var combined = new OcrTileResults();
        var angles = new List<double?>();
        foreach (OcrTile tile in bands)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using SKBitmap bitmap = PrepareRegion(tile.Read(source), enhanceContrast);
            SKRectI area = ContentArea(bitmap);
            if (area.IsEmpty) continue;
            using var subset = new SKBitmap();
            if (!bitmap.ExtractSubset(subset, area))
                throw new InvalidOperationException("The OCR region could not be extracted.");
            int size = Math.Max(area.Width, area.Height) * options.ImgResize / BandSide;
            OcrResult reading = Detect(subset, options with { ImgResize = Math.Max(options.ImgResize, size) });
            angles.Add(reading.TextAngle);
            combined.Add(tile, reading.Lines, area.Left, area.Top);
        }
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<OcrLine> lines = combined.Finish();
        return lines.Count == 0 ? OcrResult.NoText("ko-KR", watch.Elapsed)
            : OcrResult.Success(OcrPlanner.BuildBlockText(lines.Select(line => line.Text)),
                "ko-KR", lines, watch.Elapsed, OcrResult.MostTilted(angles));

        OcrResult Detect(SKBitmap bitmap, RapidOcrOptions options)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _wholeStageObserved?.Invoke(WholeObservationStage.BeforeDetect, Stopwatch.GetTimestamp());
            // Rows below the pipeline's text score come along: one may only have been read upside down.
            float textScore = options.TextScore;
            options = options with { TextScore = 0 };
            RapidOcrNet.OcrResult raw = _wholeProgressObserved is { } progress
                ? engine.Detect(bitmap, options, progress, cancellationToken)
                : engine.Detect(bitmap, options, cancellationToken);
            _wholeStageObserved?.Invoke(WholeObservationStage.AfterDetect, Stopwatch.GetTimestamp());
            _wholeResultObserved?.Invoke(raw);
            var blocks = new List<TextBlock>(raw.TextBlocks?.Length ?? 0);
            foreach (TextBlock block in raw.TextBlocks ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                TextBlock[] kept = Certainty(block) < SureText && block.AngleIndex == 1 && block.AngleScore >= options.ClsThresh
                    && ReadAsItStands(engine, bitmap, block, options, cancellationToken) is { Length: > 0 } standing
                    && standing.Average(Certainty) > Certainty(block) ? standing : [block];
                blocks.AddRange(kept.Where(row => Certainty(row) >= textScore));
            }
            return ToResult([.. blocks], raw.DetectTime);
        }
    }

    /// <summary>
    /// Rows of text taller than the part two bands share, such as the title of a slide. A cut there would leave each
    /// band with half of the row. A copy small enough to cost little next to the bands still shows these rows.
    /// </summary>
    private static (int Top, int Bottom)[] TallRows(RapidOcr engine, BitmapSource source, int shared, bool enhanceContrast,
        CancellationToken cancellationToken)
    {
        double scale = 24.0 / shared;
        var copy = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        copy.Freeze();
        using SKBitmap bitmap = PrepareRegion(copy, enhanceContrast);
        return
        [
            .. engine.DetectBoxes(bitmap, CreateOptions() with { ImgResize = Math.Max(bitmap.Width, bitmap.Height) }, cancellationToken)
                .Select(box => (Top: (int)(box.BoxPoints.Min(point => point.Y) / scale), Bottom: (int)(box.BoxPoints.Max(point => point.Y) / scale)))
                .Where(row => row.Bottom - row.Top > shared),
        ];
    }

    /// <summary>A row that was really upside down reads this well once it is turned.</summary>
    private const float SureText = 0.9f;

    private static float Certainty(TextBlock block) => block.CharScores is { Length: > 0 } scores ? scores.Average() : 0;

    /// <summary>
    /// The angle model takes some long upright rows for upside-down ones, with a score above any useful limit.
    /// Turned by mistake, such a row reads as noise and is dropped, so it is read once more without that model.
    /// </summary>
    private static TextBlock[] ReadAsItStands(RapidOcr engine, SKBitmap bitmap, TextBlock block, RapidOcrOptions options,
        CancellationToken cancellationToken)
    {
        const int margin = 4;
        var area = new SKRectI(Math.Max(0, block.BoxPoints.Min(point => point.X) - margin),
            Math.Max(0, block.BoxPoints.Min(point => point.Y) - margin),
            Math.Min(bitmap.Width, block.BoxPoints.Max(point => point.X) + margin),
            Math.Min(bitmap.Height, block.BoxPoints.Max(point => point.Y) + margin));
        using var row = new SKBitmap();
        if (area.IsEmpty || !bitmap.ExtractSubset(row, area)) return [];
        TextBlock[] blocks = engine.Detect(row, options with { DoAngle = false }, cancellationToken).TextBlocks ?? [];
        foreach (SKPointI[] points in blocks.SelectMany(found => (found.WordResults ?? []).Select(word => word.BoxPoints)
            .Append(found.BoxPoints)).Where(points => points is not null))
        {
            for (int index = 0; index < points.Length; index++) points[index].Offset(area.Left, area.Top);
        }
        return blocks;
    }

    private static SKBitmap PrepareRegion(BitmapSource source, bool enhanceContrast)
    {
        if (enhanceContrast) source = ImageCodec.StretchContrastForRecognition(source);
        (BitmapSource pixels, SKAlphaType alpha) = ForSkia(source);
        return CopyToSkia(pixels, alpha, new Int32Rect(0, 0, pixels.PixelWidth, pixels.PixelHeight));
    }

    // Uniform margins would consume the detector's pixel budget. Keep padding around ink
    // and use only exact BGRA matches so even faint text stays in the input.
    private static SKRectI ContentArea(SKBitmap bitmap)
    {
        const int padding = 24;
        ReadOnlySpan<int> pixels = MemoryMarshal.Cast<byte, int>(bitmap.GetPixelSpan());
        int left = bitmap.Width, top = bitmap.Height, right = 0, bottom = 0;
        for (int y = 0; y < bitmap.Height; y++)
        {
            ReadOnlySpan<int> row = pixels.Slice(y * (bitmap.RowBytes / 4), bitmap.Width);
            int first = row.IndexOfAnyExcept(pixels[0]);
            if (first < 0) continue;
            left = Math.Min(left, first);
            right = Math.Max(right, row.LastIndexOfAnyExcept(pixels[0]) + 1);
            top = Math.Min(top, y);
            bottom = y + 1;
        }
        return bottom == 0 ? SKRectI.Empty : new SKRectI(Math.Max(0, left - padding), Math.Max(0, top - padding),
            Math.Min(bitmap.Width, right + padding), Math.Min(bitmap.Height, bottom + padding));
    }

    internal static RapidOcrOptions CreateOptions() => RapidOcrOptions.Default with
    {
        ReturnWordBox = true,
        // Most capture text is upright. Requiring stronger evidence avoids flipping short
        // Korean UI lines, while retaining angle correction for imported/edited images and
        // pins. SearchRotatedOrientations controls Windows whole-image search; it does not
        // establish that an input is upright (background indexing disables that search).
        DoAngle = true,
        ClsThresh = 0.99f,
        RecMaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8),
    };

    private static readonly KeyValuePair<string, string>[] ShortWholeSessionSpin =
    [
        KeyValuePair.Create("session.intra_op.spin_duration_us", "1000"),
        KeyValuePair.Create("session.inter_op.spin_duration_us", "1000"),
        KeyValuePair.Create("session.intra_op.spin_backoff_max", "4"),
        KeyValuePair.Create("session.inter_op.spin_backoff_max", "4"),
    ];

    private static readonly KeyValuePair<string, string>[] NoWholeSessionSpin =
    [
        KeyValuePair.Create("session.intra_op.allow_spinning", "0"),
        KeyValuePair.Create("session.inter_op.allow_spinning", "0"),
    ];

    /// <summary>
    /// With the duration unset, the ONNX Runtime package lets an idle pool thread spin through 2^20
    /// turns, each checking for work and pausing once, before it blocks. The whole-image sessions bound
    /// that spin to about 1 ms, with up to four pauses per turn. On the Windows 10 reference PC that
    /// returned the same results over 1,000 readings and used 21.5 % less processor time (#223).
    /// No spin and the runtime's own spin stay for comparison runs.
    /// </summary>
    internal static IReadOnlyList<KeyValuePair<string, string>> WholeSessionConfigEntries(bool disableSpinning, bool runtimeSpinning)
    {
        if (disableSpinning && runtimeSpinning)
        {
            throw new ArgumentException("Choose no spin or the runtime's own spin, not both.", nameof(runtimeSpinning));
        }

        if (disableSpinning) return NoWholeSessionSpin;
        if (runtimeSpinning) return Array.Empty<KeyValuePair<string, string>>();
        return ShortWholeSessionSpin;
    }

    internal bool TryInitialize()
    {
        if (!AppArchitecture.SupportsNeuralOcr) return false;
        lock (_sync)
        {
            return TryInitializeLocked();
        }
    }

    private bool TryInitializeLocked()
    {
        if (_engine is not null)
        {
            // An idle timer that found the lock taken gave up its turn; the quiet spell starts again.
            SetEngineIdle(_engineIdleRelease);
            if (!_usingBundledDetector || InitializationClock() < _retryInitializationAt || !_store.HasDetector)
                return true;
        }

        if (_disposed || _engine is null && (InitializationClock() < _retryInitializationAt || !_store.HasRequiredModels))
        {
            return false;
        }

        string? cls = Bundled(RapidOcr.DefaultClsModelPath);
        string? bundledDet = Bundled(RapidOcr.DefaultDetModelPath);
        bool downloaded = _engine is not null || _store.HasDetector;
        string det = downloaded
            ? _store.PathFor(OcrModelCatalog.Detection)
            : bundledDet ?? string.Empty;
        string rec = _store.PathFor(OcrModelCatalog.Recognition);
        string keys = _store.PathFor(OcrModelCatalog.Dictionary);
        if (cls is null || string.IsNullOrEmpty(det))
        {
            _log.LogWarning(
                "Bundled PP-OCR detector or classifier was not found. BaseDirectory={BaseDirectory}; Process={Process}",
                AppContext.BaseDirectory,
                Environment.ProcessPath);
            _retryInitializationAt = InitializationClock() + 30_000;
            return _engine is not null;
        }

        RapidOcr? engine = null;
        try
        {
            _runtime.EnsureInitialized();
            engine = new RapidOcr();
            using SessionOptions options = RapidOcr.GetDefaultSessionOptions();
            // Every capture has its own size, and the arena kept what the largest reading had needed,
            // grown in powers of two, for as long as the session lived: 2.7 GB after six screen
            // captures. Without it each reading gives its memory back. The memory pattern stays on
            // and packs a reading's tensors into one block; with the pixels no longer passed through
            // a PNG (ForSkia), a size read before takes about 2 % longer than in 5.0.0, a new one 12 %.
            options.EnableCpuMemArena = false;
            foreach ((string key, string value) in _wholeSessionConfigEntries)
            {
                options.AddSessionConfigEntry(key, value);
            }
            _wholeSessionInitializing?.Invoke(options, det, cls, rec, keys);
            engine.InitModels(det, cls, rec, keys, options);
            // A download can finish during continuous indexing. Keep the working bundled
            // session until its replacement initializes, then swap between readings under _sync.
            RapidOcr? previous = _engine;
            Volatile.Write(ref _engine, engine);
            _usingBundledDetector = !downloaded;
            previous?.Dispose();
            // An engine loaded and then not used, e.g. by an image that fails to decode, still leaves.
            SetEngineIdle(_engineIdleRelease);
            _log.LogInformation("PP-OCR session ready det={Det} rec={Rec}", det, rec);
            return true;
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(_engine, engine)) engine?.Dispose();
            _log.LogWarning(ex, "PP-OCR session could not be created det={Det} rec={Rec} keys={Keys}", det, rec, keys);
            _retryInitializationAt = InitializationClock() + 30_000;
            return _engine is not null;
        }
    }

    /// <summary>
    /// Reads rows that Windows OCR has already located with the recognizer alone. Image
    /// translation re-reads only a few short rows, so it needs neither the detector nor the
    /// angle classifier, nor the memory a whole-image pass leaves in ONNX Runtime. Each row's
    /// Windows words also mark where its reading splits into words.
    /// </summary>
    internal async Task<OcrResult> ReadRowsAsync(OcrRequest request, IReadOnlyList<OcrLine> rows,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(rows);
        if (!CanRun) return OcrResult.Unavailable(UiText.Get("Text_D6580A6EEFB2"));
        return await Task.Run(() => ReadRowsOnWorker(request, rows, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    private OcrResult ReadRowsOnWorker(OcrRequest request, IReadOnlyList<OcrLine> rows, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        BitmapSource? source = Decode(request);
        if (source is null) return OcrResult.Failed(UiText.Get("Text_475D185DC33B"), TimeSpan.Zero);
        if (request.EnhanceContrast) source = ImageCodec.StretchContrastForRecognition(source);
        (BitmapSource pixels, SKAlphaType alpha) = ForSkia(source);

        var lines = new List<OcrLine>(rows.Count);
        lock (_rowSync)
        {
            if (_disposed) return OcrResult.Unavailable(UiText.Get("Text_D6580A6EEFB2"));
            SetRowIdle(Timeout.InfiniteTimeSpan);
            try
            {
                TextRecognizer? reader = _rowReader ??= LoadRowReader();
                if (reader is null) return OcrResult.Unavailable(UiText.Get("Text_D6580A6EEFB2"));
                foreach (OcrLine row in rows)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Int32Rect crop = RowCrop(row.Bounds, pixels.PixelWidth, pixels.PixelHeight);
                    if (crop.IsEmpty) continue;
                    using SKBitmap strip = CopyToSkia(pixels, alpha, crop);
                    TextLine read = reader.GetTextLine(strip, cancellationToken);
                    if (RowLine(read.Chars, read.CharScores, read.CharCols, read.ColCount, crop,
                            [.. row.Words.Select(word => word.Bounds)]) is { } line)
                        lines.Add(line);
                }
            }
            finally
            {
                if (!SetRowIdle(RowReaderIdleRelease)) ReleaseRowReader();
            }
        }

        return lines.Count == 0
            ? OcrResult.NoText("ko-KR", watch.Elapsed)
            : OcrResult.Success(OcrPlanner.BuildBlockText(lines.Select(line => line.Text)), "ko-KR", lines, watch.Elapsed);
    }

    /// <summary>
    /// The pixels as PP-OCR's Skia steps should see them: premultiplied when the image has alpha,
    /// and opaque with alpha 255 when it has none. These are the bitmaps a PNG of the image decodes
    /// to; writing and reading that PNG took 15 to 74 ms per screen capture.
    /// </summary>
    /// <remarks>
    /// A capture's Bgr32 fourth byte is undefined, and Skia takes it as alpha even in a bitmap
    /// called opaque: with zeros there, a whole capture gave no line and rows read empty. The
    /// conversion writes 255. Left unfrozen: freezing a conversion can walk a decoder that belongs
    /// to another thread.
    /// </remarks>
    internal static (BitmapSource Pixels, SKAlphaType Alpha) ForSkia(BitmapSource source)
    {
        if (!ImageCodec.HasAlpha(source))
            return (new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0), SKAlphaType.Opaque);
        return source.Format == PixelFormats.Pbgra32
            ? (source, SKAlphaType.Premul)
            : (new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0), SKAlphaType.Premul);
    }

    internal static SKBitmap CopyToSkia(BitmapSource pixels, SKAlphaType alpha, Int32Rect crop)
    {
        var bitmap = new SKBitmap(new SKImageInfo(crop.Width, crop.Height, SKColorType.Bgra8888, alpha));
        try
        {
            pixels.CopyPixels(crop, bitmap.GetPixels(), bitmap.ByteCount, bitmap.RowBytes);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private TextRecognizer? LoadRowReader()
    {
        string rec = _store.PathFor(OcrModelCatalog.Recognition);
        if (!_store.HasRequiredModels) return null;
        var reader = new TextRecognizer();
        try
        {
            _runtime.EnsureInitialized();
            using var options = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_EXTENDED,
                IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
                InterOpNumThreads = 1,
                // A row needs a few megabytes; an arena would keep the largest row's for the session.
                EnableCpuMemArena = false,
                EnableMemoryPattern = false,
            };
            reader.InitModel(rec, _store.PathFor(OcrModelCatalog.Dictionary), options);
            _log.LogInformation("PP-OCR row recognizer ready rec={Rec}", rec);
            return reader;
        }
        catch (Exception ex)
        {
            reader.Dispose();
            _log.LogWarning(ex, "PP-OCR row recognizer could not be created rec={Rec}", rec);
            return null;
        }
    }

    /// <summary>
    /// Windows word boxes hug the ink, while the recognizer learned from detector boxes that
    /// keep a margin around the text: pad by a quarter of the row height inside the image.
    /// </summary>
    internal static Int32Rect RowCrop(OcrRect row, int width, int height)
    {
        if (!OcrGeometry.IsValid(row)) return Int32Rect.Empty;
        double pad = Math.Max(2, row.Height * 0.25);
        int left = Math.Max(0, (int)Math.Floor(row.X - pad)), top = Math.Max(0, (int)Math.Floor(row.Y - pad));
        int right = Math.Min(width, (int)Math.Ceiling(row.Right + pad)), bottom = Math.Min(height, (int)Math.Ceiling(row.Bottom + pad));
        return right > left && bottom > top ? new Int32Rect(left, top, right - left, bottom - top) : Int32Rect.Empty;
    }

    /// <summary>
    /// One recognized row crop as a line in source coordinates, with the words and boxes that
    /// RapidOcrNet's CalRecBoxes (Apache-2.0) gives detected lines: a word ends at a space, at a
    /// switch between CJK and other characters, or after a gap of more than five CTC columns;
    /// each character is a cell of the average character width centred on its column, and
    /// neighbouring cells split any overlap. Small text often loses its spaces, so a word also
    /// ends where its characters pass from one Windows word box (<paramref name="guides"/>) to the
    /// next. Rows below the pipeline's text score are dropped.
    /// </summary>
    internal static OcrLine? RowLine(string[]? chars, float[]? scores, int[]? cols, int colCount, Int32Rect crop,
        IReadOnlyList<OcrRect> guides)
    {
        if (chars is not { Length: > 0 } || cols is null || scores is null || cols.Length != chars.Length
            || scores.Length != chars.Length || colCount <= 0 || scores.Average() < RapidOcrOptions.Default.TextScore)
            return null;

        float width = crop.Width, columnWidth = width / colCount;
        // The Windows word whose box holds the character's column, or one within a column of it.
        int Guide(int index)
        {
            double centre = crop.X + (cols[index] + 0.5) * columnWidth;
            int best = -1;
            double nearest = columnWidth;
            for (int guide = 0; guide < guides.Count; guide++)
            {
                double distance = Math.Max(0, Math.Max(guides[guide].X - centre, centre - guides[guide].Right));
                if (distance > nearest || distance == nearest && best >= 0) continue;
                (best, nearest) = (guide, distance);
            }
            return best;
        }

        var words = new List<(int First, int Count, bool Cjk)>();
        int first = 0, count = 0, owner = -1;
        bool? cjkState = null;
        for (int index = 0; index < chars.Length; index++)
        {
            string character = chars[index];
            if (character.Length == 0 || character.Length == 1 && char.IsWhiteSpace(character[0]))
            {
                if (count > 0) words.Add((first, count, cjkState ?? false));
                count = 0;
                continue;
            }
            bool cjk = character.Any(IsCjk);
            cjkState ??= cjk;
            int gap = index == 0 ? Math.Min(cjk ? 3 : 2, cols[0]) : cols[index] - cols[index - 1];
            int guide = Guide(index);
            if (cjkState != cjk || gap > 5 || count > 0 && guide != owner)
            {
                if (count > 0) words.Add((first, count, cjkState.Value));
                count = 0;
                cjkState = cjk;
            }
            owner = guide;
            if (count++ == 0) first = index;
        }
        if (count > 0) words.Add((first, count, cjkState ?? false));
        if (words.Count == 0) return null;

        float[] spans = [.. words.Where(word => word.Count > 1)
            .Select(word => (cols[word.First + word.Count - 1] - cols[word.First]) * columnWidth / (word.Count - 1))];
        float charWidth = spans.Length > 0 ? spans.Average() : width / string.Concat(chars).Length;
        (float Left, float Right) Cell(int index)
        {
            float centre = (cols[index] + 0.5f) * columnWidth;
            float left = MathF.Max(centre - charWidth / 2, 0), right = MathF.Min(centre + charWidth / 2, width);
            return (left, right > left ? right : MathF.Min(left + 1, width));
        }

        var cells = new List<(string Text, float Left, float Right)>();
        bool perWord = words.All(word => !word.Cjk);
        foreach ((int start, int length, _) in words)
        {
            if (perWord)
            {
                (float Left, float Right)[] range = [.. Enumerable.Range(start, length).Select(Cell)];
                cells.Add((string.Concat(chars[start..(start + length)]), range.Min(cell => cell.Left), range.Max(cell => cell.Right)));
            }
            else
            {
                cells.AddRange(Enumerable.Range(start, length).Select(index => (chars[index], Cell(index).Left, Cell(index).Right)));
            }
        }
        cells.Sort((a, b) => a.Left.CompareTo(b.Left));
        for (int index = 0; index + 1 < cells.Count; index++)
        {
            float overlap = cells[index].Right - cells[index + 1].Left;
            if (overlap <= 0) continue;
            cells[index] = cells[index] with { Right = cells[index].Right - overlap / 2 };
            cells[index + 1] = cells[index + 1] with { Left = cells[index + 1].Left + (overlap - overlap / 2) };
        }

        int top = crop.Y, height = crop.Height;
        OcrWord[] boxes = [.. cells.Where(cell => !string.IsNullOrWhiteSpace(cell.Text)).Select(cell =>
        {
            int left = (int)MathF.Round(crop.X + cell.Left), right = (int)MathF.Round(crop.X + cell.Right);
            return new OcrWord(cell.Text.Trim(), new OcrRect(left, top, Math.Max(1, right - left), height));
        })];
        string text = string.Concat(chars).Trim();
        return boxes.Length == 0 || text.Length == 0
            ? null
            : new OcrLine(text, new OcrRect(crop.X, crop.Y, crop.Width, crop.Height), boxes);
    }

    private static bool IsCjk(char value) => value is >= '一' and <= '鿿' or >= '　' and <= '〿'
        or >= '＀' and <= '￯';

    private bool SetEngineIdle(TimeSpan dueTime)
    {
        try
        {
            return _engineIdle.Change(dueTime, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>Whoever holds the lock starts the timer again: a reading when it ends, a load check at once.</summary>
    private void ReleaseEngineIfIdle()
    {
        if (!Monitor.TryEnter(_sync)) return;
        try
        {
            ReleaseEngine();
        }
        finally
        {
            Monitor.Exit(_sync);
        }
    }

    private void ReleaseEngine()
    {
        if (_engine is not { } engine) return;
        Volatile.Write(ref _engine, null);
        engine.Dispose();
        EngineReleased?.Invoke();
    }

    private bool SetRowIdle(TimeSpan dueTime)
    {
        try
        {
            return _rowIdle.Change(dueTime, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private void ReleaseRowReaderIfIdle()
    {
        if (!Monitor.TryEnter(_rowSync)) return;
        try
        {
            ReleaseRowReader();
        }
        finally
        {
            Monitor.Exit(_rowSync);
        }
    }

    private void ReleaseRowReader()
    {
        if (_rowReader is null) return;
        _rowReader.Dispose();
        _rowReader = null;
        RowReaderReleased?.Invoke();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            _engineIdle.Dispose();
            ReleaseEngine();
        }

        lock (_rowSync)
        {
            _rowIdle.Dispose();
            ReleaseRowReader();
        }
    }

    private static string? Bundled(string fileName)
    {
        foreach (string root in CandidateRoots())
        {
            string path = Path.Combine(root, RapidOcr.ModelsFolderName, RapidOcr.ModelsVersion, fileName);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    private static IEnumerable<string> CandidateRoots()
    {
        yield return AppContext.BaseDirectory;
        string? process = Path.GetDirectoryName(Environment.ProcessPath);
        if (!string.IsNullOrWhiteSpace(process))
        {
            yield return process;
        }

        string? assembly = Path.GetDirectoryName(typeof(NeuralOcrEngine).Assembly.Location);
        if (!string.IsNullOrWhiteSpace(assembly))
        {
            yield return assembly;
        }
    }

    private static BitmapSource? Decode(OcrRequest request)
    {
        if (request.Bitmap is not null)
        {
            return request.Bitmap;
        }

        if (request.EncodedImage is not null)
        {
            try
            {
                using var stream = new MemoryStream(request.EncodedImage, writable: false);
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = stream;
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch (NotSupportedException)
            {
                return null;
            }
            catch (IOException)
            {
                return null;
            }
        }

        if (!string.IsNullOrWhiteSpace(request.FilePath))
        {
            return ImageCodec.TryLoad(request.FilePath);
        }

        return null;
    }

    private static OcrResult ToResult(TextBlock[] blocks, float detectTime, double scale = 1.0)
    {
        var lines = new List<OcrLine>(blocks.Length);
        var angles = new List<double?>();
        foreach (TextBlock block in blocks)
        {
            if (string.IsNullOrWhiteSpace(block.Text))
            {
                continue;
            }

            OcrRect lineBox = ToRect(block.BoxPoints, scale);
            IReadOnlyList<OcrWord> words;
            if (block.WordResults is { Length: > 0 })
            {
                words = block.WordResults
                    .Where(word => !string.IsNullOrWhiteSpace(word.Text))
                    .Select(word => new OcrWord(word.Text.Trim(), ToRect(word.BoxPoints, scale)))
                    .ToArray();
            }
            else
            {
                words = [new OcrWord(block.Text.Trim(), lineBox)];
            }

            if (words.Count == 0)
            {
                continue;
            }

            lines.Add(new OcrLine(block.Text.Trim(), lineBox, words));
            angles.Add(TextAngle(block.BoxPoints, block.AngleIndex));
        }

        if (lines.Count == 0)
        {
            return OcrResult.NoText("ko-KR", TimeSpan.FromMilliseconds(detectTime));
        }

        string text = OcrPlanner.BuildBlockText(lines.Select(line => line.Text));
        return OcrResult.Success(text, "ko-KR", lines, TimeSpan.FromMilliseconds(detectTime), OcrResult.MostTilted(angles));
    }

    /// <summary>PP-OCR quadrilaterals run top-left to top-right in the source image.</summary>
    internal static double? TextAngle(SKPointI[]? points, int angleIndex = 0)
    {
        if (points is null || points.Length < 2) return null;
        double x = points[1].X - points[0].X, y = points[1].Y - points[0].Y;
        return x * x + y * y < 4 ? null : Math.Atan2(y, x) * 180 / Math.PI + (angleIndex == 1 ? 180 : 0);
    }

    private static OcrRect ToRect(SKPointI[]? points, double scale = 1.0)
    {
        if (points is null || points.Length == 0)
        {
            return new OcrRect(0, 0, 1, 1);
        }

        int minX = points[0].X;
        int minY = points[0].Y;
        int maxX = points[0].X;
        int maxY = points[0].Y;
        for (int i = 1; i < points.Length; i++)
        {
            minX = Math.Min(minX, points[i].X);
            minY = Math.Min(minY, points[i].Y);
            maxX = Math.Max(maxX, points[i].X);
            maxY = Math.Max(maxY, points[i].Y);
        }

        if (scale > 1.0)
        {
            int unscaledX = (int)Math.Round(minX / scale);
            int unscaledY = (int)Math.Round(minY / scale);
            int unscaledWidth = Math.Max(1, (int)Math.Round((maxX - minX) / scale));
            int unscaledHeight = Math.Max(1, (int)Math.Round((maxY - minY) / scale));
            return new OcrRect(unscaledX, unscaledY, unscaledWidth, unscaledHeight);
        }

        return new OcrRect(minX, minY, Math.Max(1, maxX - minX), Math.Max(1, maxY - minY));
    }
}
