using System.IO;
using Microsoft.Extensions.Logging;
using MyCapture.Core.Recording;

namespace MyCapture.App.Recording;

/// <summary>
/// Exports a recording nobody edited as the file it already is. Encoding it again took about a
/// tenth of its length, compressed the same picture a second time and made nothing smaller.
/// </summary>
internal static class SourceVideoCopy
{
    private const int ChunkBytes = 1 << 20;

    /// <summary>
    /// Whether the export is the recording itself. The one place that decides it, because a copy
    /// leaves out everything the document or a smaller size would change.
    /// </summary>
    internal static bool Applies(VideoEditDocument document, int reductionPercent) =>
        reductionPercent <= 0 && !document.HasEdits;

    /// <summary>Copies the recording to a new file; progress counts <paramref name="frames"/> as an encode would.</summary>
    internal static void Copy(string source, string destination, int frames, double durationMs,
        ILogger log, IProgress<VideoFrameRenderProgress>? progress, CancellationToken cancellationToken)
    {
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.SequentialScan))
        using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1))
        {
            long length = input.Length;
            // A disk without room for it refuses here instead of near the end.
            output.SetLength(length);
            byte[] chunk = new byte[ChunkBytes];
            long copied = 0;
            for (int read = input.Read(chunk); read > 0; read = input.Read(chunk))
            {
                cancellationToken.ThrowIfCancellationRequested();
                output.Write(chunk, 0, read);
                copied += read;
                double done = Math.Min(1, (double)copied / length);
                progress?.Report(new VideoFrameRenderProgress((int)(frames * done), frames, durationMs * done));
            }
        }

        try
        {
            // A recording that could not be given one index when it ended plays here as it is, but
            // other programs open an ordinary MP4 best. Nothing changes in a file that is one.
            FragmentedMp4.MakeOrdinary(destination);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            log.LogWarning(error, "The exported copy keeps the fragments of its recording");
        }
    }
}
