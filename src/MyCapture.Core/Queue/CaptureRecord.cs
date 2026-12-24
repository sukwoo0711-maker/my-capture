using System.Text.Json.Serialization;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;

namespace MyCapture.Core.Queue;

/// <summary>The durable media carried by a gallery record.</summary>
public enum CaptureMediaKind
{
    /// <summary>A still image with an editable annotation document.</summary>
    Image = 0,

    /// <summary>An MP4 screen recording with an optional generated preview image.</summary>
    Video = 1,
}

/// <summary>
/// Metadata for one retained capture.
/// </summary>
/// <remarks>
/// <para>
/// Held in memory for the whole session and persisted as one entry in
/// <c>index.json</c>. Pixels live in files next to it; this record only describes
/// them.
/// </para>
/// <para>
/// <see cref="TotalBytes"/> is stored rather than computed from the filesystem on
/// demand. Totalling the library size by stat-ing several hundred files on every capture
/// would put disk latency directly in the path of the capture hotkey, which is the
/// one operation that has to feel instant.
/// </para>
/// </remarks>
public sealed class CaptureRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>Restarted when a capture leaves a folder; absent in legacy indexes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? RetentionStartedAt { get; set; }

    [JsonIgnore]
    public DateTimeOffset RetentionReference => RetentionStartedAt ?? CreatedAt;

    [JsonIgnore]
    public DateTimeOffset EvictionReference => RetentionStartedAt is { } restarted && restarted > UpdatedAt
        ? restarted : UpdatedAt;

    /// <summary>
    /// Media stored by this record. The zero value deliberately remains <see cref="CaptureMediaKind.Image"/>
    /// so indexes written before video-gallery support deserialize without migration.
    /// </summary>
    public CaptureMediaKind MediaKind { get; set; } = CaptureMediaKind.Image;

    /// <summary>
    /// Monotonic revision of rendered pixels/layers/assets. Metadata-only changes such as pin,
    /// title, or cached OCR deliberately do not advance it, so they cannot invalidate an editor.
    /// </summary>
    public long ContentRevision { get; set; }

    /// <summary>Pixel width of the captured image.</summary>
    public int Width { get; set; }

    /// <summary>Pixel height of the captured image.</summary>
    public int Height { get; set; }

    /// <summary>Duration of a video record in milliseconds; zero for still images.</summary>
    public double DurationMs { get; set; }

    /// <summary>Encoded video frame rate; zero for still images.</summary>
    public int FrameRate { get; set; }

    /// <summary>Number of video frames written; zero for still images.</summary>
    public long FrameCount { get; set; }

    /// <summary>Expected recorded AAC stream; absent on older sidecars, which probe the source.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ExpectedAudio { get; set; }

    /// <summary>
    /// DPI scale of the monitor the capture came from, for example 1.5 at 150%.
    /// </summary>
    /// <remarks>
    /// Recorded so the editor can size annotation handles and default stroke widths
    /// in a way that looks the same to the user regardless of the source monitor's
    /// scaling. Without it, a 3px stroke drawn on a 200% display looks half as thick
    /// as the same stroke drawn on a 100% display.
    /// </remarks>
    public double DpiScale { get; set; } = 1.0;

    /// <summary>
    /// Set when <see cref="DpiScale"/> was read from the display. Up to 7.0.0 a capture that could span
    /// displays was recorded as 1, which is also what a picture from elsewhere has.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DpiScaleKnown { get; set; }

    /// <summary><see cref="DpiScale"/>, or null when the display is not known.</summary>
    [JsonIgnore]
    public double? KnownDpiScale => DpiScaleKnown || DpiScale != 1 || SourceMonitor.Length > 0 ? DpiScale : null;

    /// <summary>
    /// Device name of the source monitor, for diagnostics.
    /// </summary>
    public string SourceMonitor { get; set; } = string.Empty;

    /// <summary>
    /// Excluded from eviction regardless of age.
    /// </summary>
    public bool IsPinned { get; set; }

    /// <summary>
    /// Total bytes of every file belonging to this capture.
    /// </summary>
    public long TotalBytes { get; set; }

    /// <summary>
    /// Set when the annotation layer file exists and is non-empty.
    /// </summary>
    public bool HasAnnotations { get; set; }

    /// <summary>
    /// Cached OCR result, populated on first request.
    /// </summary>
    public string? OcrText
    {
        get;
        set
        {
            // Loading a record with no text is not an OCR write. An actual
            // no-text recognition publishes an empty string, not null.
            if (field is null && value is null) return;
            field = value;
            unchecked { OcrWriteStamp++; }
        }
    }

    // In-memory only. A later manual write of identical text must survive a failed batch.
    internal long OcrWriteStamp { get; private set; }

    /// <summary>
    /// Language actually used to produce <see cref="OcrText"/>.
    /// </summary>
    public string? OcrLanguage { get; set; }

    /// <summary>The quality used for cached text; absent in older records.</summary>
    public MyCapture.Core.Settings.OcrQuality? OcrQuality { get; set; }

    /// <summary>
    /// Content generation for which OCR completed, including a successful "no text" result.
    /// This prevents text-free captures from being reprocessed forever and makes the marker
    /// invalid automatically when rendered pixels advance to another generation.
    /// </summary>
    public long? OcrContentRevision { get; set; }

    /// <summary>
    /// Free-form user label, searchable in the gallery.
    /// </summary>
    /// <remarks>This and the other names below can be those of files from a Mac, see <see cref="HangulText"/>.</remarks>
    public string Title { get; set => field = HangulText.Compose(value ?? string.Empty); } = string.Empty;

    /// <summary>SHA-256 of the immutable original bytes; filled lazily for older captures.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginalContentHash { get; set; }

    /// <summary>Imported basename only, never the external source directory.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ImportedFileName { get; set => field = value is null ? null : HangulText.Compose(value); }

    /// <summary>The video identity and generation from which this independent still was decoded.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SourceVideoId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceVideoName { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SourceVideoContentRevision { get; set; }

    /// <summary>source or rendered; the time below is on this asset's timeline.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceAssetKind { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? SourceAssetTimeMs { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? SourceAssetRequestedTimeMs { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? SourceFrameRequestedAt { get; set; }

    /// <summary>User-managed, comma-separated local search tags; empty for legacy indexes.</summary>
    public string Tags { get; set; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? FolderId { get; set; }

    public long FolderSequence { get; set; }

    /// <summary>Restores the user's pin after leaving a folder; IsPinned protects older apps.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? FolderPinBeforeAssignment { get; set; }

    [JsonIgnore]
    public bool IsManuallyPinned => FolderId is not null ? FolderPinBeforeAssignment ?? IsPinned : IsPinned;

    [JsonIgnore]
    internal bool FolderDestinationResolved { get; set; }

    /// <summary>
    /// Title of the foreground window at capture time.
    /// </summary>
    /// <remarks>
    /// Captured automatically because it is the single most useful thing for finding
    /// a screenshot later: users remember which app they were in, not the timestamp.
    /// </remarks>
    public string SourceWindowTitle { get; set => field = HangulText.Compose(value ?? string.Empty); } = string.Empty;

    /// <summary>Actual browser document URL observed around the captured frame; empty when unavailable.</summary>
    public string SourcePageUrl { get; set; } = string.Empty;

    /// <summary>
    /// Friendly name of the application that owned the source window, from its executable's file
    /// description or, failing that, its file name. Absent for older records and unattributed captures.
    /// </summary>
    /// <remarks>
    /// The three source fields are optional and omitted while null, so an older build loads a new
    /// index (System.Text.Json skips unknown members) and a new build loads an older one unchanged.
    /// They describe the user's desktop and stay in the local record only.
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceAppName { get; set; }

    /// <summary>Full path of the source application's executable; null when unknown.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceAppPath { get; set; }

    /// <summary>
    /// Folder or file the source window showed, observed around the captured frame (for example the
    /// current folder of a File Explorer window); null when unknown.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceDocumentPath { get; set; }

    /// <summary>
    /// Application user model ID of a packaged source application; null for desktop applications and
    /// older records. Optional like the other source fields, so older builds skip it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceAppUserModelId { get; set; }

    /// <summary>How <see cref="SourceDocumentPath"/> was found (CaptureDocumentOrigin); null when unknown.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceDocumentOrigin { get; set; }

    /// <summary>Sheet and cells an Excel <see cref="SourceDocumentPath"/> showed (CaptureDocumentPlace); null when unknown.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceDocumentPlace { get; set; }

    /// <summary>The validated source fields; unsafe stored values read as empty.</summary>
    [JsonIgnore]
    public CaptureSourceDetails SourceDetails =>
        CaptureSourceDetails.Create(SourceAppName, SourceAppPath, SourceDocumentPath, SourceAppUserModelId,
            SourceDocumentOrigin, SourceDocumentPlace);

    /// <summary>Stores validated source fields, leaving absent ones null so they are not written.</summary>
    public void SetSourceDetails(CaptureSourceDetails? details)
    {
        CaptureSourceDetails source = details is null
            ? CaptureSourceDetails.Empty
            : CaptureSourceDetails.Create(details.AppName, details.AppPath, details.DocumentPath,
                details.AppUserModelId, details.DocumentOrigin, details.DocumentPlace);
        SourceAppName = NullIfEmpty(source.AppName);
        SourceAppPath = NullIfEmpty(source.AppPath);
        SourceDocumentPath = NullIfEmpty(source.DocumentPath);
        SourceAppUserModelId = NullIfEmpty(source.AppUserModelId);
        SourceDocumentOrigin = NullIfEmpty(source.DocumentOrigin);
        SourceDocumentPlace = NullIfEmpty(source.DocumentPlace);
    }

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    /// <summary>
    /// Capture-time title option used to reconstruct an interrupted initial render.
    /// Later editor saves choose their own displayed option; null means a legacy record
    /// did not persist this preference, while new captures explicitly record true or false.
    /// </summary>
    public bool? InitialRenderShowsSourceWindowTitle { get; set; }

    /// <summary>
    /// Directory holding this capture's files, relative to the captures root.
    /// </summary>
    /// <remarks>
    /// Relative so the captures root can be relocated without rewriting the index.
    /// </remarks>
    public string RelativeDirectory { get; set; } = string.Empty;

    [JsonIgnore]
    public double AspectRatio => Height > 0 ? (double)Width / Height : 1.0;

    [JsonIgnore]
    public bool IsVideo => MediaKind == CaptureMediaKind.Video;

    [JsonIgnore]
    public bool IsImage => MediaKind == CaptureMediaKind.Image;

    [JsonIgnore]
    public bool HasOcrText => !string.IsNullOrWhiteSpace(OcrText);

    /// <summary>
    /// Whether OCR has completed for the current pixels. Legacy records that already carry
    /// text predate <see cref="OcrContentRevision"/> and are treated as indexed until edited.
    /// </summary>
    [JsonIgnore]
    public bool HasCurrentOcrIndex =>
        OcrContentRevision == ContentRevision || (OcrContentRevision is null && HasOcrText);

    /// <summary>
    /// Text used by gallery search.
    /// </summary>
    [JsonIgnore]
    public string SearchHaystack =>
        string.Join(
            ' ',
            Title,
            Tags,
            SourceWindowTitle,
            SourcePageUrl,
            CaptureTextSearch.SourceAppText(this),
            SourceDocumentPath ?? string.Empty,
            OcrText ?? string.Empty,
            IsVideo ? "동영상 비디오 video recording" : "이미지 스크린샷 image screenshot");

    /// <summary>
    /// A detached copy for a queued publication. Every field is a value or an immutable string, so
    /// the copy keeps the state at enqueue time while the owner thread goes on changing the record.
    /// CaptureRecordPublicationSnapshotTests fails if a field ever stops being safe to copy this way.
    /// </summary>
    internal CaptureRecord CloneForPublication() => (CaptureRecord)MemberwiseClone();

    /// <summary>Freeze the search fields at request time without copying OCR string storage.</summary>
    public CaptureRecord CreateSearchSnapshot() => CloneForPublication();

    /// <summary>
    /// Whether <paramref name="copy"/> holds exactly this record's values, so a publication can reuse
    /// it instead of copying again (#221). Exact is what the serializer sees: strings by ordinal
    /// value, numbers by bits (negative zero is not zero), times by instant and offset. Every field
    /// is compared; CaptureRecordPublicationSnapshotTests fails when a field is left out.
    /// </summary>
    internal bool HasSameValuesAs(CaptureRecord copy) =>
        Id == copy.Id
        && CreatedAt.EqualsExact(copy.CreatedAt)
        && UpdatedAt.EqualsExact(copy.UpdatedAt)
        && SameTime(RetentionStartedAt, copy.RetentionStartedAt)
        && MediaKind == copy.MediaKind
        && ContentRevision == copy.ContentRevision
        && Width == copy.Width
        && Height == copy.Height
        && SameNumber(DurationMs, copy.DurationMs)
        && FrameRate == copy.FrameRate
        && FrameCount == copy.FrameCount
        && ExpectedAudio == copy.ExpectedAudio
        && SameNumber(DpiScale, copy.DpiScale)
        && DpiScaleKnown == copy.DpiScaleKnown
        && SourceMonitor == copy.SourceMonitor
        && IsPinned == copy.IsPinned
        && TotalBytes == copy.TotalBytes
        && HasAnnotations == copy.HasAnnotations
        && OcrWriteStamp == copy.OcrWriteStamp
        && OcrText == copy.OcrText
        && OcrLanguage == copy.OcrLanguage
        && OcrQuality == copy.OcrQuality
        && OcrContentRevision == copy.OcrContentRevision
        && Title == copy.Title
        && OriginalContentHash == copy.OriginalContentHash
        && ImportedFileName == copy.ImportedFileName
        && SourceVideoId == copy.SourceVideoId
        && SourceVideoName == copy.SourceVideoName
        && SourceVideoContentRevision == copy.SourceVideoContentRevision
        && SourceAssetKind == copy.SourceAssetKind
        && SameNumber(SourceAssetTimeMs, copy.SourceAssetTimeMs)
        && SameNumber(SourceAssetRequestedTimeMs, copy.SourceAssetRequestedTimeMs)
        && SameTime(SourceFrameRequestedAt, copy.SourceFrameRequestedAt)
        && Tags == copy.Tags
        && FolderId == copy.FolderId
        && FolderSequence == copy.FolderSequence
        && FolderPinBeforeAssignment == copy.FolderPinBeforeAssignment
        && FolderDestinationResolved == copy.FolderDestinationResolved
        && SourceWindowTitle == copy.SourceWindowTitle
        && SourcePageUrl == copy.SourcePageUrl
        && SourceAppName == copy.SourceAppName
        && SourceAppPath == copy.SourceAppPath
        && SourceDocumentPath == copy.SourceDocumentPath
        && SourceAppUserModelId == copy.SourceAppUserModelId
        && SourceDocumentOrigin == copy.SourceDocumentOrigin
        && SourceDocumentPlace == copy.SourceDocumentPlace
        && InitialRenderShowsSourceWindowTitle == copy.InitialRenderShowsSourceWindowTitle
        && RelativeDirectory == copy.RelativeDirectory;

    private static bool SameTime(DateTimeOffset? value, DateTimeOffset? other) =>
        value is { } time ? other is { } otherTime && time.EqualsExact(otherTime) : other is null;

    private static bool SameNumber(double value, double other) =>
        BitConverter.DoubleToInt64Bits(value) == BitConverter.DoubleToInt64Bits(other);

    private static bool SameNumber(double? value, double? other) =>
        value is { } number ? other is { } otherNumber && SameNumber(number, otherNumber) : other is null;
}

/// <summary>
/// Standard file names inside a capture directory.
/// </summary>
/// <remarks>
/// Fixed names rather than names stored per record: it keeps the index small, makes
/// a capture directory self-describing during manual inspection, and means a lost
/// index can be rebuilt by walking the tree.
/// </remarks>
public static class CaptureFileNames
{
    /// <summary>The unmodified capture.</summary>
    public const string Original = "original.png";

    /// <summary>Byte-exact imported JPEG, alongside its editable PNG working image.</summary>
    public const string ImportedJpeg = "imported-source.jpg";

    /// <summary>
    /// The capture with annotations flattened onto it. Until the first edit it is a second name of the
    /// file under <see cref="Original"/> (SharedFile): replace it, never write into it.
    /// </summary>
    public const string Rendered = "rendered.png";

    /// <summary>Editable annotation layer document.</summary>
    public const string Layers = "layers.json";

    /// <summary>Gallery thumbnail.</summary>
    public const string Thumbnail = "thumb.jpg";

    /// <summary>Per-capture metadata copy used to rebuild a lost index.</summary>
    public const string Meta = "meta.json";

    /// <summary>Immutable original MP4 payload for a video gallery record.</summary>
    public const string VideoSource = "source.mp4";

    /// <summary>Current trim/text render. Falls back to <see cref="VideoSource"/> when absent.</summary>
    public const string VideoRendered = "rendered.mp4";

    /// <summary>Non-destructive trim and timed-text document.</summary>
    public const string VideoEdits = "video-edits.json";

    /// <summary>Durable marker written before a recording begins.</summary>
    public const string VideoPending = ".video-pending.json";

    /// <summary>Encoder output kept private until the MP4 is complete.</summary>
    public const string VideoWriting = ".source-writing.mp4";

    /// <summary>
    /// Durable provisional record written before original pixels. It lets startup merge a
    /// capture that reached disk but was interrupted before the main queue index was updated.
    /// </summary>
    public const string OriginalPending = ".original-pending.json";

    /// <summary>Prefix for image-annotation assets.</summary>
    public const string AssetPrefix = "asset-";

    /// <summary>
    /// Returns whether a persisted image sidecar is one of MyCapture's canonical
    /// <c>asset-NN.png</c> names, never a rooted or traversing path.
    /// </summary>
    public static bool IsSafeAssetFileName(string? fileName)
    {
        const string extension = ".png";
        if (string.IsNullOrWhiteSpace(fileName)
            || !fileName.StartsWith(AssetPrefix, StringComparison.Ordinal)
            || !fileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string token = fileName.Substring(
            AssetPrefix.Length,
            fileName.Length - AssetPrefix.Length - extension.Length);
        return token.Length > 0 && token.All(char.IsAsciiDigit);
    }
}
