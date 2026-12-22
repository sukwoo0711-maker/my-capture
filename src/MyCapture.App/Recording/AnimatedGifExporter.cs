using System.IO;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.Core.Recording;
using MyCapture.Platform.Recording;

namespace MyCapture.App.Recording;

internal sealed class GifExportLimitException : InvalidOperationException
{
    internal GifExportLimitException(string message) : base(message)
    {
    }
}

internal sealed record GifFrameSchedule(
    IReadOnlyList<double> SourceTimesMs,
    IReadOnlyList<int> FrameDelaysCentiseconds,
    IReadOnlyList<TimedTextOverlay> QuantizedTextOverlays,
    IReadOnlyList<FrameEditLayer> QuantizedFrameEditLayers)
{
    internal double SourceTimeAtOutput(double outputTimeMs)
    {
        double nextBoundary = 0;
        int index = 0;
        while (index + 1 < SourceTimesMs.Count)
        {
            nextBoundary += FrameDelaysCentiseconds[index] * 10.0;
            if (outputTimeMs < nextBoundary)
            {
                break;
            }

            index++;
        }

        return SourceTimesMs[index];
    }
}

/// <summary>
/// Streams a trimmed, text-composited recording to animated GIF using only Windows/WPF codecs.
/// There is no hard duration cap: a long GIF is the user's call. Processing cost grows linearly
/// with frame count, while file size follows how much of the picture changes, because
/// <see cref="AnimatedGifWriter"/> merges identical frames and repaints only what changed;
/// the quality presets keep CPU, file size and palette-quantization work predictable on modest PCs. Decoding prefers
/// D3D11 hardware decode and runs on its own thread; colour conversion, scaling and the GIF
/// encode of frames with nothing drawn over them run on a few worker threads; WPF composition,
/// frame differencing and writing stay on the calling STA thread (see
/// <see cref="GifExportEngine"/>); <see cref="GifExportSession"/> reuses frames across option
/// changes in one dialog.
/// </summary>
internal static class AnimatedGifExporter
{
    /// <summary>Long edge of the largest preset; see <see cref="GifExportQuality.LargerSizes"/> for the sizes above it.</summary>
    internal const int PresetLongEdge = 960;
    internal const int FramesPerSecond = 10;

    internal static int Export(
        RecordingResult recording,
        VideoEditDocument editDocument,
        string destinationPath,
        IProgress<VideoFrameRenderProgress>? progress = null,
        CancellationToken cancellationToken = default,
        double playbackSpeed = 1.0,
        GifExportQuality? quality = null) =>
        ExportCore(
            recording,
            editDocument,
            destinationPath,
            progress,
            cancellationToken,
            playbackSpeed,
            quality,
            cache: null,
            GifEngineOptions.Default,
            NullLogger.Instance,
            out _);

    /// <summary>
    /// Shared implementation of one-shot and <see cref="GifExportSession"/> exports. With a
    /// cache it also decodes the densest (10 fps) schedule so later preset and speed changes
    /// can reuse the frames. A hardware decode failure after open is retried once in software.
    /// </summary>
    internal static int ExportCore(
        RecordingResult recording,
        VideoEditDocument editDocument,
        string destinationPath,
        IProgress<VideoFrameRenderProgress>? progress,
        CancellationToken cancellationToken,
        double playbackSpeed,
        GifExportQuality? quality,
        GifFrameCache? cache,
        GifEngineOptions engineOptions,
        ILogger log,
        out GifRenderStatistics statistics)
    {
        ArgumentNullException.ThrowIfNull(recording);
        ArgumentNullException.ThrowIfNull(editDocument);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentNullException.ThrowIfNull(engineOptions);
        ArgumentNullException.ThrowIfNull(log);
        VideoLayerResourceBudget.Validate(editDocument.FrameEditLayers);
        quality ??= GifExportQuality.Standard;
        quality.Validate();

        // The editor stamps the document with the container duration it measured; the recording
        // metadata can differ (wall-clock recording time), and clamping to it would drop the
        // tail that the MP4 export of the same document keeps.
        double sourceDurationMs = editDocument.SourceDurationMs is > 0 and < double.PositiveInfinity
            ? editDocument.SourceDurationMs
            : recording.DurationMs;
        VideoEditDocument document = editDocument.NormalizeFor(
            recording.Width,
            recording.Height,
            sourceDurationMs);

        GifFrameSchedule schedule = BuildFrameSchedule(document, playbackSpeed, quality.FramesPerSecond, recording.Fps);
        // Keep the inexpensive legacy superset for 5/10 fps. Higher rates reuse only their
        // exact encoded sequence, subject to the unchanged encoded byte budget.
        IReadOnlyList<double>? decodeSuperset = cache is null || quality.FramesPerSecond > FramesPerSecond
            ? null
            : BuildFrameSchedule(document, 1.0, FramesPerSecond, recording.Fps).SourceTimesMs;

        (int width, int height) = FitWithin(recording.Width, recording.Height, quality.LongEdge);
        (int baseWidth, int baseHeight) = FitWithin(recording.Width, recording.Height, BaseLongEdge(quality.LongEdge));
        var plan = new GifRenderPlan(
            new VideoFrameRenderRequest(
                recording.OutputPath,
                document.TrimInMs,
                document.TrimOutMs,
                quality.FramesPerSecond,
                width,
                height,
                recording.Width,
                recording.Height,
                schedule.QuantizedTextOverlays,
                schedule.QuantizedFrameEditLayers,
                document.RemovedRanges),
            baseWidth,
            baseHeight,
            schedule.SourceTimesMs,
            schedule.FrameDelaysCentiseconds);

        string destination = Path.GetFullPath(destinationPath);
        string? destinationDirectory = Path.GetDirectoryName(destination);
        if (string.IsNullOrEmpty(destinationDirectory))
        {
            throw new ArgumentException("A destination directory is required.", nameof(destinationPath));
        }

        // The local user explicitly selected this destination through SaveFileDialog. Writing to
        // that exact unprivileged path is the purpose of the export operation.
        // codeql[cs/path-injection]
        Directory.CreateDirectory(destinationDirectory);
        GifEngineOptions attemptOptions = engineOptions;
        while (true)
        {
            string temporary = Path.Combine(
                destinationDirectory,
                $".{Path.GetFileName(destination)}.{Guid.NewGuid():N}.tmp");
            try
            {
                statistics = WriteAnimation(
                    temporary,
                    plan,
                    cache,
                    attemptOptions,
                    log,
                    progress,
                    cancellationToken,
                    decodeSuperset);

                cancellationToken.ThrowIfCancellationRequested();
                // The destination is the exact path confirmed by the local SaveFileDialog.
                // codeql[cs/path-injection]
                if (File.Exists(destination))
                {
                    try
                    {
                        File.Replace(temporary, destination, destinationBackupFileName: null, ignoreMetadataErrors: true);
                    }
                    catch (PlatformNotSupportedException)
                    {
                        File.Move(temporary, destination, overwrite: true);
                    }
                }
                else
                {
                    File.Move(temporary, destination);
                }

                return statistics.Frames;
            }
            catch (GifHardwareDecodeException failure) when (!cancellationToken.IsCancellationRequested)
            {
                log.LogWarning(
                    failure.InnerException,
                    "Hardware video decode failed during GIF export; retrying with the software decoder.");
                attemptOptions = attemptOptions with { PreferHardwareDecode = false };
            }
            finally
            {
                try
                {
                    // Only the exporter-created GUID temporary sibling can reach this cleanup path.
                    // codeql[cs/path-injection]
                    if (File.Exists(temporary))
                    {
                        // codeql[cs/path-injection]
                        global::MyCapture.Core.Storage.RecoverableFileRemoval.DeleteFile(temporary);
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private static GifRenderStatistics WriteAnimation(
        string temporary,
        GifRenderPlan plan,
        GifFrameCache? cache,
        GifEngineOptions engineOptions,
        ILogger log,
        IProgress<VideoFrameRenderProgress>? progress,
        CancellationToken cancellationToken,
        IReadOnlyList<double>? decodeSuperset)
    {
        using var output = new FileStream(
            // The temporary name is a new GUID plus Path.GetFileName(destination), and
            // therefore remains beside the explicitly selected output file.
            // codeql[cs/path-injection]
            temporary,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            64 * 1024,
            FileOptions.WriteThrough);
        using var writer = new AnimatedGifWriter(
            output,
            plan.Request.Width,
            plan.Request.Height,
            frameDelayCentiseconds: 10,
            loopCount: 0,
            leaveOpen: true,
            engineOptions.Differencing,
            engineOptions.Encoder);
        try
        {
            GifRenderStatistics statistics = GifExportEngine.Render(
                plan,
                writer,
                cache,
                engineOptions,
                log,
                progress,
                cancellationToken,
                decodeSuperset);
            writer.Complete();
            output.Flush(flushToDisk: true);
            return statistics;
        }
        catch
        {
            // Preserve cancellation/render failures as the primary exception; disposal
            // must not try to complete a deliberately abandoned partial animation.
            writer.Abort();
            throw;
        }
    }

    /// <summary>
    /// The size frames are decoded to before the chosen one is scaled from them. The presets share
    /// one, so a session reuses their frames and each file keeps the same bytes however it is made.
    /// A larger size needs larger frames: up to 1280 px they still fit the session's budget for a
    /// short clip, which fitting under a share limit uses, and beyond that they are the recording's.
    /// </summary>
    private static int BaseLongEdge(int longEdge) =>
        longEdge <= PresetLongEdge ? PresetLongEdge
        : longEdge <= GifExportQuality.LargeLongEdge ? GifExportQuality.LargeLongEdge
        : int.MaxValue;

    internal static (int Width, int Height) FitWithin(int width, int height, int longEdge)
    {
        int safeWidth = Math.Max(1, width);
        int safeHeight = Math.Max(1, height);
        int sourceLongEdge = Math.Max(safeWidth, safeHeight);
        if (sourceLongEdge <= longEdge)
        {
            return (safeWidth, safeHeight);
        }

        double scale = (double)longEdge / sourceLongEdge;
        return (
            Math.Max(1, (int)Math.Round(safeWidth * scale)),
            Math.Max(1, (int)Math.Round(safeHeight * scale)));
    }

    /// <summary>
    /// Quantizes cumulative boundaries, never individual delays: 30 fps therefore totals
    /// 100 cs/second rather than 90. Source sampling keeps its unrounded times so 30 fps input
    /// does not sample the same video frame twice at 0 and 30 ms. Boundaries closer than 2 cs
    /// are coalesced; total playback stays within 1 cs, including speed and cut changes.
    /// </summary>
    internal static GifFrameSchedule BuildFrameSchedule(
        VideoEditDocument document,
        double playbackSpeed = 1.0,
        int framesPerSecond = FramesPerSecond,
        double sourceFramesPerSecond = double.PositiveInfinity)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!GifExportQuality.FrameRates.Contains(framesPerSecond))
        {
            throw new ArgumentOutOfRangeException(nameof(framesPerSecond));
        }
        if (!double.IsFinite(playbackSpeed) || playbackSpeed is < 0.25 or > 4.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(playbackSpeed),
                "GIF playback speed must be between 0.25x and 4x.");
        }

        VideoCutTimeline timeline = document.CreateTimeline();
        double durationMs = timeline.OutputDurationMs;
        int totalCentiseconds = Math.Max(
            1,
            checked((int)Math.Round(
                durationMs / 10.0,
                MidpointRounding.AwayFromZero)));
        var boundaries = new SortedSet<int> { 0, totalCentiseconds };
        double effectiveRate = GifExportQuality.EffectiveFrameRate(framesPerSecond, sourceFramesPerSecond, playbackSpeed);
        var cadenceTimes = new Dictionary<int, double>();
        for (int index = 1; ; index++)
        {
            double timeMs = index * 1000.0 / effectiveRate;
            int boundary = checked((int)Math.Round(timeMs / 10, MidpointRounding.AwayFromZero));
            if (boundary >= totalCentiseconds) break;
            _ = boundaries.Add(boundary);
            cadenceTimes[boundary] = timeline.ToSourceTime(timeMs);
        }

        var seamSourceTimes = new Dictionary<int, double>();
        foreach (VideoTimeRange segment in timeline.KeptRanges)
        {
            int boundary = Math.Clamp(
                checked((int)Math.Round(timeline.ToOutputTime(segment.StartMs) / 10.0, MidpointRounding.AwayFromZero)),
                0,
                totalCentiseconds);
            _ = boundaries.Add(boundary);
            seamSourceTimes[boundary] = segment.StartMs;
        }

        // A retained cut boundary samples the exact next source segment even when its
        // output seam rounds down. Colliding boundaries may coalesce later within one frame.
        double SourceAtBoundary(int boundary) => seamSourceTimes.TryGetValue(boundary, out double sourceTime)
            ? sourceTime
            : cadenceTimes.TryGetValue(boundary, out double cadenceTime)
                ? cadenceTime
                : timeline.ToSourceTime(boundary * 10.0);

        var quantizedOverlays = new List<TimedTextOverlay>();
        foreach (TimedTextOverlay overlay in document.TextOverlays)
        {
            double start = Math.Max(document.TrimInMs, overlay.StartMs);
            double end = Math.Min(document.TrimOutMs, overlay.EndMs);
            if (end <= start || timeline.ToOutputTime(end) <= timeline.ToOutputTime(start))
            {
                continue;
            }

            int startCs = Math.Clamp(
                checked((int)Math.Round(
                    timeline.ToOutputTime(start) / 10.0,
                    MidpointRounding.AwayFromZero)),
                0,
                totalCentiseconds);
            int endCs = Math.Clamp(
                checked((int)Math.Round(
                    timeline.ToOutputTime(end) / 10.0,
                    MidpointRounding.AwayFromZero)),
                0,
                totalCentiseconds);
            if (endCs > startCs)
            {
                _ = boundaries.Add(startCs);
                _ = boundaries.Add(endCs);
            }
            // A valid sub-centisecond interval can round to one instant. Keep its
            // identity as an inactive half-open interval, without adding a frame.
            TimedTextOverlay adjusted = overlay.Clone();
            adjusted.StartMs = SourceAtBoundary(startCs);
            adjusted.EndMs = SourceAtBoundary(endCs);
            quantizedOverlays.Add(adjusted);
        }

        var quantizedFrameLayers = new List<FrameEditLayer>();
        foreach (FrameEditLayer layer in document.FrameEditLayers)
        {
            double start = Math.Max(document.TrimInMs, layer.StartMs);
            double end = Math.Min(document.TrimOutMs, layer.EndMs);
            if (end <= start || timeline.ToOutputTime(end) <= timeline.ToOutputTime(start))
            {
                continue;
            }

            int startCs = Math.Clamp(
                checked((int)Math.Round(
                    timeline.ToOutputTime(start) / 10.0,
                    MidpointRounding.AwayFromZero)),
                0,
                totalCentiseconds);
            int endCs = Math.Clamp(
                checked((int)Math.Round(
                    timeline.ToOutputTime(end) / 10.0,
                    MidpointRounding.AwayFromZero)),
                0,
                totalCentiseconds);
            if (endCs > startCs)
            {
                _ = boundaries.Add(startCs);
                _ = boundaries.Add(endCs);
            }
            // Match text: coincident quantized endpoints are an inactive layer.
            FrameEditLayer adjusted = layer.Clone();
            adjusted.StartMs = SourceAtBoundary(startCs);
            adjusted.EndMs = SourceAtBoundary(endCs);
            quantizedFrameLayers.Add(adjusted);
        }

        int outputTotal = Math.Max(2, checked((int)Math.Round(durationMs / playbackSpeed / 10, MidpointRounding.AwayFromZero)));
        // Each interior group represents nearby source events at one output instant. Its bounds
        // are the intersection of every member's +/- 1 cs window. Even a dense run can
        // therefore never push an earlier caption progressively further back. Including
        // source/output rounding, the error stays within one effective output frame.
        var points = new List<(int Boundary, int Output, int Lower, int Upper)> { (0, 0, 0, 0) };
        double maximumShiftCs = Math.Floor((1_000 / effectiveRate / playbackSpeed - 5 / playbackSpeed - 5) / 10);
        foreach (int boundary in boundaries.Where(value => value > 0 && value < totalCentiseconds))
        {
            int desired = checked((int)Math.Round(boundary / playbackSpeed, MidpointRounding.AwayFromZero));
            // A fractional tail may round to the playback endpoint. If giving it 2 cs
            // would show it too early, coalesce it with that endpoint (no final image).
            if (desired - (outputTotal - 2) > maximumShiftCs) continue;
            int lower = Math.Max(0, Math.Min(outputTotal - 2, desired - 1));
            int upper = Math.Min(outputTotal - 2, desired + 1);
            int position = Math.Clamp(desired, lower, upper);

            // Prefer the event's own instant (especially the first image after a cut).
            // Borrow only within the already established local bounds, never globally.
            bool added = false;
            for (; position <= upper; position++)
            {
                int next = position;
                int firstMoved = points.Count;
                bool fits = true;
                for (int index = points.Count - 1; index >= 0 && points[index].Output > next - 2; index--)
                {
                    next -= 2;
                    if (next < points[index].Lower) { fits = false; break; }
                    firstMoved = index;
                }
                if (!fits) continue;
                for (int index = firstMoved; index < points.Count; index++)
                    points[index] = points[index] with { Output = position - 2 * (points.Count - index) };
                points.Add((boundary, position, lower, upper));
                added = true;
                break;
            }
            if (!added)
            {
                // Apply all colliding changes together using the latest source state.
                // A sub-frame layer may disappear, but its neighbours keep their times.
                var previous = points[^1];
                lower = Math.Max(lower, previous.Lower);
                upper = Math.Min(upper, previous.Upper);
                if (lower > upper)
                {
                    // Away from the end, disjoint ordered +/- 1 cs windows always
                    // leave room to insert at 'desired'. Thus this can only be the
                    // clipped tail: its last allowed image is outputTotal - 2, one
                    // cs after the previous group. Coalesce with the endpoint instead
                    // of moving that group outside a member's window. The tail guard
                    // above guarantees this endpoint is within maximumShiftCs of
                    // desired (which is at least outputTotal - 1 here).
                    continue;
                }
                points[^1] = (boundary, Math.Clamp(previous.Output, lower, upper), lower, upper);
            }
        }
        int frameCount = points.Count;
        var sourceTimes = new double[frameCount];
        var delays = new int[frameCount];
        for (int index = 0; index < frameCount; index++)
        {
            sourceTimes[index] = SourceAtBoundary(points[index].Boundary);
            delays[index] = (index + 1 < frameCount ? points[index + 1].Output : outputTotal) - points[index].Output;
        }

        return new GifFrameSchedule(sourceTimes, delays, quantizedOverlays, quantizedFrameLayers);
    }
}
