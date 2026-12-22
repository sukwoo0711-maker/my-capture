using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using MyCapture.App.Threading;
using MyCapture.Core.Localization;
using MyCapture.Ocr;
using MyCapture.Ocr.Translation;

namespace MyCapture.App.Pinning;

internal sealed partial class PinManager
{
    private Func<PinTranslationDirection, ITextTranslator?>? _translators;
    private Func<BitmapSource, CancellationToken, Task<string?>>? _recognizeText;
    private Func<BitmapSource, Action<OcrResult>?, CancellationToken, Task<OcrResult>>? _recognizeImage;
    private readonly Dictionary<PinWindow, CancellationTokenSource> _translationOperations = [];
    // Translators whose verified model failed to open; their next run offers to install the model again.
    private readonly HashSet<ITextTranslator> _unopenedModels = new(ReferenceEqualityComparer.Instance);

    /// <summary>One translator for both directions; tests and single-model hosts.</summary>
    internal void ConfigureTranslation(ITextTranslator translator)
    {
        ArgumentNullException.ThrowIfNull(translator);
        ConfigureTranslation(_ => translator);
    }

    /// <summary>
    /// The translator of each direction, or null while that direction's model is not offered. The target
    /// language is the application display language; the direction follows from it.
    /// </summary>
    internal void ConfigureTranslation(Func<PinTranslationDirection, ITextTranslator?> translators) =>
        _translators = translators ?? throw new ArgumentNullException(nameof(translators));

    /// <summary>Recognizes the text of a picture pin on this PC; the pin then translates the recognized lines.</summary>
    internal void ConfigureImageTranslation(Func<BitmapSource, CancellationToken, Task<string?>> recognizeText) =>
        _recognizeText = recognizeText ?? throw new ArgumentNullException(nameof(recognizeText));

    internal void ConfigureImageTranslation(Func<BitmapSource, CancellationToken, Task<OcrResult>> recognizeImage)
    {
        ArgumentNullException.ThrowIfNull(recognizeImage);
        _recognizeImage = (image, _, token) => recognizeImage(image, token);
    }

    /// <summary>A recognizer that hands over its first reading when a slower second reading of some rows follows.</summary>
    internal void ConfigureImageTranslation(Func<BitmapSource, Action<OcrResult>?, CancellationToken, Task<OcrResult>> recognizeImage) =>
        _recognizeImage = recognizeImage ?? throw new ArgumentNullException(nameof(recognizeImage));

    private static bool TargetIsKorean => UiText.Culture.TwoLetterISOLanguageName.Equals("ko", StringComparison.OrdinalIgnoreCase);

    private static PinTranslationDirection DirectionFor(bool targetIsKorean) =>
        targetIsKorean ? PinTranslationDirection.EnglishToKorean : PinTranslationDirection.KoreanToEnglish;

    private void AttachTranslation(PinWindow pin)
    {
        pin.TranslationRequested += download => StartPinTranslation(pin, download);
        pin.CloseStarted += (_, _) => CancelPinTranslation(pin);
        pin.TranslationCancelRequested += () => CancelPinTranslationByUser(pin);
        if (_translators is null) return;
        // Offering the command is a decision about the text alone. No model check, download or
        // inference runs because a pin opens or a saved pin is restored; the language of the
        // pin decides only whether the command is on, off with a reason, or absent.
        bool korean = TargetIsKorean;
        pin.SetTranslationDirection(korean);
        PinContent source = pin.TranslationSourceContent;
        if (source.Kind == PinContentKind.Image)
        {
            // The language of a picture is known only after its text is read, when the command runs.
            if (_recognizeText is not null || _recognizeImage is not null) pin.SetTranslationState(PinTranslationState.Available);
            return;
        }
        if (source.OriginalText is { Length: > 4096 } || source.CodeDocument?.DisplayText.Length > 4096)
        {
            // Keep the full document (including a translatable tail) off the opening turn.
            pin.TranslationOffer = EvaluateOfferAsync(pin, source, korean);
            return;
        }
        ApplyOffer(pin, PinTranslationService.Evaluate(source, korean), korean);
    }

    private async Task EvaluateOfferAsync(PinWindow pin, PinContent source, bool korean)
    {
        try
        {
            PinTranslationDecision decision = await Task.Run(() => PinTranslationService.Evaluate(source, korean))
                .ConfigureAwait(false);
            await pin.Dispatcher.InvokeAsync(() =>
            {
                if (!pin.IsClosed && pin.TranslationState == PinTranslationState.Unavailable
                    && pin.OriginalText == source.OriginalText && TargetIsKorean == korean)
                    ApplyOffer(pin, decision, korean);
            });
        }
        catch (OperationCanceledException) when (pin.Dispatcher.HasShutdownStarted) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _log.LogWarning("Could not check pin translation availability ({ErrorType})", error.GetType().Name);
        }
    }

    private void ApplyOffer(PinWindow pin, PinTranslationDecision decision, bool korean)
    {
        if (_translators is null) return;
        switch (decision.Availability)
        {
            case PinTranslationAvailability.Translatable:
                if (_translators(decision.Direction) is null)
                    pin.SetTranslationDisabled(UiText.Get("Pin_TranslationModelPreparing"));
                else pin.SetTranslationState(PinTranslationState.Available);
                break;
            case PinTranslationAvailability.AlreadyTargetLanguage:
                pin.SetTranslationDisabled(UiText.Get(korean ? "Pin_AlreadyKorean" : "Pin_AlreadyEnglish"));
                break;
            case PinTranslationAvailability.UnsupportedLanguage:
                pin.SetTranslationDisabled(UiText.Get("Pin_TranslationUnsupportedLanguage"));
                break;
        }
    }

    private void CancelPinTranslation(PinWindow pin)
    {
        if (_translationOperations.Remove(pin, out CancellationTokenSource? operation)) operation.Cancel();
    }

    internal void StartPinTranslation(PinWindow pin, bool download)
    {
        if (_translators is null || pin.IsClosed) return;
        PinContent source = pin.TranslationSourceContent;
        bool korean = TargetIsKorean;
        PinTranslationDirection direction = DirectionFor(korean);
        bool picture = source.Kind == PinContentKind.Image;
        if (picture ? _recognizeText is null && _recognizeImage is null
            : pin.TranslationState is PinTranslationState.Unavailable or PinTranslationState.Disabled) return;
        ITextTranslator? translator = _translators(direction);
        if (translator is null)
        {
            pin.SetTranslationDisabled(UiText.Get("Pin_TranslationModelPreparing"));
            return;
        }
        CancelPinTranslation(pin);
        var operation = new CancellationTokenSource();
        _translationOperations[pin] = operation;
        // The sentences done reach the pin from the translator's threads until this operation ends or is replaced.
        var progress = new PinTranslationProgress(pin, operation.Token);
        // Where the work is; a failure names this step in the log and in what the pin says.
        var step = new PinTranslationStep(picture ? PinTranslationStage.Reading : PinTranslationStage.CheckingModel)
        {
            Reinstall = _unopenedModels.Contains(translator),
        };
        // The change starts in this turn; a picture's blocks reach it as they are known and placed.
        pin.BeginTranslationReveal();
        PinTranslationRevealSink? reveal = picture && pin.IsTranslationRevealActive ? new PinTranslationRevealSink(pin, operation.Token) : null;
        // A frozen picture starts its reading before the pin redraws its command, which takes the UI thread a moment.
        Task<PictureReading>? reading = picture && source.Image.IsFrozen
            ? StartPictureReading(source, source.Image, translator, direction, korean, progress, operation.Token, step, reveal) : null;
        pin.SetTranslationDirection(korean);
        // A picture is read first, which already takes a moment: it shows "translating" from the command on.
        pin.SetTranslationState(picture ? PinTranslationState.Translating : PinTranslationState.Checking);
        if (picture) pin.BeginTranslationReading();
        // Dispatcher scheduling makes every UI continuation stay on the owning thread,
        // including test hosts without an ambient synchronization context.
        pin.TranslationWork = pin.Dispatcher.InvokeAsync(() => RunPinTranslationAsync(
            pin, source, translator, direction, korean, operation, progress, reading, step, reveal)).Task.Unwrap();
    }

    /// <summary>
    /// What the thread pool learned from a picture: its recognition (when the overlay can use it), its text,
    /// whether that text translates toward the target language and, only for a picture to translate, whether the
    /// model is installed. With an installed model the overlay translation has run there too.
    /// </summary>
    private sealed record PictureReading(OcrResult? Recognition, string? Text, PinTranslationDecision? Decision,
        bool? Installed, bool Translated, PinTranslationResult? Result);

    /// <summary>
    /// Reads a frozen picture on the thread pool and, when nothing needs the user, translates it there as well,
    /// so the UI thread shows only the states and the result. An installed model loads once the text needs it.
    /// </summary>
    private Task<PictureReading> StartPictureReading(PinContent source, BitmapSource picture, ITextTranslator translator,
        PinTranslationDirection direction, bool korean, IProgress<TranslationProgress> progress, CancellationToken token,
        PinTranslationStep step, IPinTranslationRevealSink? reveal = null)
    {
        return Task.Run(async () =>
        {
            step.Stage = PinTranslationStage.Reading;
            // The overlay samples the picture as Bgra32 rows; the copy is made while the text is read.
            Task<byte[]>? pixels = _recognizeImage is not null && ReferenceEquals(picture, source.Image)
                ? Observed(StaThreadTask.RunAsync(() => PinTranslationOverlay.Bgra32Pixels(picture), "MyCapture picture pixels"))
                : null;
            OcrResult? recognition = null;
            string? text;
            bool warming = false;
            if (_recognizeImage is not null)
            {
                // A first reading that already translates starts the model's load while its suspect rows are read
                // again. That second reading only turns Hangul misreadings into Latin words, which changes the
                // language it settles on only for a mostly English picture misread as Korean.
                recognition = await _recognizeImage(picture, first =>
                {
                    if (step.Reinstall || !Translatable(first, korean)) return;
                    warming = true;
                    _ = translator.WarmUpAsync(token);
                }, token).ConfigureAwait(false);
                text = recognition.HasText ? OcrExtractionAnalyzer.Analyze(recognition).Text(joinLines: false) : null;
            }
            else text = await _recognizeText!(picture, token).ConfigureAwait(false);
            // A cancelled reading stops between its stages: a recognizer call may not observe the token itself.
            token.ThrowIfCancellationRequested();
            (progress as PinTranslationProgress)?.ReadingEnded();
            PinTranslationDecision? decision = string.IsNullOrWhiteSpace(text) ? null : PinTranslationService.Evaluate(text, korean);
            if (decision?.Availability != PinTranslationAvailability.Translatable)
                return new PictureReading(recognition, text, decision, null, false, null);
            // Only a picture to translate checks or loads the model. The load overlaps the
            // installation check and the overlay's block scan and layout.
            // A model that did not open last time is neither loaded nor used until it is installed again.
            if (step.Reinstall) return new PictureReading(recognition, text, decision, false, false, null);
            if (!warming) _ = translator.WarmUpAsync(token);
            step.Stage = PinTranslationStage.CheckingModel;
            bool installed = await translator.IsModelInstalledAsync(token).ConfigureAwait(false);
            if (!installed || recognition is null) return new PictureReading(recognition, text, decision, installed, false, null);
            step.Stage = PinTranslationStage.Translating;
            PinTranslationResult? result = await new PinTranslationService(translator, direction) { Progress = progress, Reveal = reveal }
                .TranslateRecognizedAsync(recognition, source, token, sourcePixels: pixels).ConfigureAwait(false);
            return new PictureReading(recognition, text, decision, installed, true, result);
        }, token);
    }

    private static bool Translatable(OcrResult reading, bool korean) => reading.HasText
        && OcrExtractionAnalyzer.Analyze(reading).Text(joinLines: false) is { } text && !string.IsNullOrWhiteSpace(text)
        && PinTranslationService.Evaluate(text, korean).Availability == PinTranslationAvailability.Translatable;

    /// <summary>A copy nobody may end up waiting for still has its failure observed.</summary>
    private static Task<T> Observed<T>(Task<T> task)
    {
        _ = task.ContinueWith(static failed => _ = failed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    private async Task RunPinTranslationAsync(PinWindow pin, PinContent source, ITextTranslator translator,
        PinTranslationDirection direction, bool korean, CancellationTokenSource operation,
        IProgress<TranslationProgress> progress, Task<PictureReading>? reading, PinTranslationStep step,
        IPinTranslationRevealSink? reveal = null)
    {
        CancellationToken token = operation.Token;
        bool Current() => !pin.IsClosed && !token.IsCancellationRequested
            && _translationOperations.TryGetValue(pin, out CancellationTokenSource? active) && ReferenceEquals(active, operation);
        try
        {
            token.ThrowIfCancellationRequested();
            string? recognized = null;
            OcrResult? recognition = null;
            PictureReading? read = null;
            if (source.Kind == PinContentKind.Image)
            {
                // Read the picture first: a picture that is already in the target language
                // must not ask for a model it will never use. A picture to translate checks the
                // installation right after the reading, on the same worker, so an installed model
                // leaves the pin "translating" from the command to the result.
                // A reading that started with the command keeps the stage its worker has reached by now.
                if (reading is null)
                {
                    step.Stage = PinTranslationStage.Reading;
                    reading = StartPictureReading(source, await PinTranslationService.FreezeOverlaySourceAsync(source.Image, token),
                        translator, direction, korean, progress, token, step, reveal);
                }
                // The pin stops waiting at once on a cancel; the reading ends on its own (see the finally block).
                read = await reading.WaitAsync(token);
                if (!Current()) return;
                (recognition, recognized) = (read.Recognition, read.Text);
                if (string.IsNullOrWhiteSpace(recognized) || read.Decision is not { } decision)
                {
                    pin.SetTranslationState(PinTranslationState.Available);
                    pin.ReportTranslationNote(UiText.Get("Pin_TranslationNoText"));
                    return;
                }
                if (decision.Availability != PinTranslationAvailability.Translatable)
                {
                    pin.SetTranslationDisabled(NotTranslatableReason(decision.Availability, korean));
                    pin.ReportTranslationNote(pin.TranslationDisabledHelp ?? string.Empty);
                    return;
                }
            }

            PinTranslationResult? result;
            if (read is { Translated: true }) result = read.Result;
            else
            {
                step.Stage = PinTranslationStage.CheckingModel;
                bool installed = !step.Reinstall && (read?.Installed ?? await translator.IsModelInstalledAsync(token));
                if (!Current()) return;
                if (!installed)
                {
                    pin.SetTranslationState(PinTranslationState.ModelNeeded, translator.ModelDownloadBytes);
                    // Only the user's explicit installation response starts a download, including
                    // a retry after cancellation/failure. A pin's initial creation never reaches here.
                    bool confirmed = pin.ConfirmTranslationModelInstallation(translator.ModelDownloadBytes);
                    if (!Current() || !confirmed) return;
                    step.Stage = PinTranslationStage.Installing;
                    // Files that pass their check yet do not open are replaced as a whole, not kept as "already there".
                    if (step.Reinstall) await translator.DeleteModelAsync(token);
                    await DownloadTranslationModelAsync(pin, translator, token);
                    if (!Current()) return;
                    if (!await translator.IsModelInstalledAsync(token))
                        throw ModelVerificationFailed();
                    _unopenedModels.Remove(translator);
                    if (!Current()) return;
                }
                step.Stage = PinTranslationStage.Translating;
                if (pin.TranslationState != PinTranslationState.Translating) pin.SetTranslationState(PinTranslationState.Translating);
                var service = new PinTranslationService(translator, direction) { Progress = progress, Reveal = reveal };
                // The overlay steps run on worker threads; starting them from the pool keeps their set-up there too.
                result = recognition is not null
                    ? await Task.Run(() => service.TranslateRecognizedAsync(recognition, source, token), token)
                    : recognized is null
                    ? await Task.Run(() => service.TranslateAsync(source, token), token)
                    : await service.TranslateRecognizedAsync(recognized, source, token);
                if (!Current()) return;
            }
            step.Stage = PinTranslationStage.Showing;
            if (result is { KeptOriginal: true })
            {
                // Every sentence failed the value checks, so the "translation" is the source itself: that is a
                // result, not a failure, and the pin keeps showing its original with the reason.
                pin.SetTranslationState(PinTranslationState.Available);
                pin.ReportTranslationNote(UiText.Get("Pin_TranslationKeptOriginal"));
            }
            else if (result is not null)
            {
                pin.PrepareTranslationReveal(result.BlockLayers);
                pin.ApplyTranslation(result.Content, result.NeedsReview, korean, result.DocumentView);
            }
            else ReportNothingTranslated(pin, source, korean);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            PinTranslationStage stage = FailedStage(step.Stage, translator);
            LogTranslationFailure(stage, ex);
            // The pin's retry then offers to install the model again instead of opening the same files.
            if (stage == PinTranslationStage.LoadingModel) _unopenedModels.Add(translator);
            if (Current()) pin.SetTranslationFailed(TranslationFailureMessage(ex, translator.ModelDownloadBytes, stage));
        }
        finally
        {
            if (_translationOperations.TryGetValue(pin, out CancellationTokenSource? active) && ReferenceEquals(active, operation))
                _translationOperations.Remove(pin);
            // A reading the translation stopped waiting for keeps its token until it ends, and its failure is observed.
            if (reading is null) operation.Dispose();
            else _ = reading.ContinueWith(task => { _ = task.Exception; operation.Dispose(); }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}
