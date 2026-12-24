using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Platform.Imaging;

namespace MyCapture.App.Gallery;

/// <summary>
/// One gallery tile: a capture record plus the lazily-decoded thumbnail bound to its image.
/// </summary>
/// <remarks>
/// <para>
/// The thumbnail is decoded on demand (when the tile is realised by the virtualizing panel)
/// rather than eagerly for every record, and at a bounded pixel width via
/// <see cref="ImageCodec.TryLoadScaled"/>, so scrolling a 300-item queue never materialises
/// 300 full-resolution frames. The decoded bitmap is frozen so it is safe to reuse and cheap
/// to hand around.
/// </para>
/// <para>
/// A missing or corrupt <c>thumb.jpg</c> sets <see cref="IsBroken"/> instead of throwing, so
/// the tile shows a "손상됨" placeholder rather than crashing the gallery — the queue can
/// outlive hand-editing of its folder.
/// </para>
/// </remarks>
public sealed class GalleryItemViewModel : INotifyPropertyChanged
{
    private readonly Func<CaptureRecord, string> _thumbnailPathResolver;
    private readonly Func<int> _decodePixelWidth;

    private BitmapSource? _thumbnail;
    private bool _isBroken;
    private bool _thumbnailRequested;
    private bool _thumbnailLoadingEnabled = true;
    private GalleryThumbnailLoader? _loader;
    private Dispatcher? _dispatcher;
    private Func<CaptureRecord, Func<string>>? _pathRequestFactory;
    private CancellationTokenSource? _loadCancellation;
    private int _generation;
    private readonly GalleryThumbnailLoader.Priority _priority = new();
    private int _visiblePresenters;
    private bool _tracksViewport;
    private (bool IsFile, bool IsUnsaved, string Action) _publishedSourceLocation;
    private readonly record struct SourceFields(string? Url, string? Title, string? AppName, string? AppPath,
        string? AppId, string? Document, string? Place, string? Origin, string? Imported, CaptureMediaKind Kind);
    private readonly record struct CardFields(SourceFields Source, string Culture, string Caption, string Tags,
        bool Pinned, bool Annotated, int Width, int Height, DateTime Created, string Duration,
        bool Expiring, string Retention);
    private CardFields _published;
    internal Task PendingThumbnailLoad { get; private set; } = Task.CompletedTask;

    internal void ConfigureAsyncLoading(GalleryThumbnailLoader loader, Dispatcher dispatcher,
        Func<CaptureRecord, Func<string>>? pathRequestFactory = null)
    {
        ReleaseThumbnail();
        _loader = loader;
        _dispatcher = dispatcher;
        _pathRequestFactory = pathRequestFactory;
    }
    internal Action<GalleryItemViewModel>? ThumbnailAccessed { get; set; }

    internal void ChangeVisiblePresenters(int delta)
    {
        _tracksViewport = true;
        _visiblePresenters += delta;
        _priority.InViewport = _visiblePresenters > 0;
        if (!_priority.InViewport)
        {
            if (_loadCancellation is not null && _thumbnail is null && !_isBroken) ReleaseThumbnail();
        }
        else if (!_thumbnailRequested && _loader is not null)
        {
            EnsureThumbnail();
        }
    }
    internal long CachedThumbnailBytes => _thumbnail is null ? 0
        : (long)_thumbnail.PixelWidth * _thumbnail.PixelHeight * ((_thumbnail.Format.BitsPerPixel + 7) / 8);

    internal void ReleaseThumbnail()
    {
        _generation++;
        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        _loadCancellation = null;
        _thumbnail = null;
        _thumbnailRequested = false;
        _isBroken = false;
    }

    internal void SetThumbnailLoadingEnabled(bool enabled)
    {
        _thumbnailLoadingEnabled = enabled;
        if (!enabled) ReleaseThumbnail();
        Raise(nameof(Thumbnail));
        Raise(nameof(IsBroken));
    }

    public GalleryItemViewModel(
        CaptureRecord record,
        Func<CaptureRecord, string> thumbnailPathResolver,
        int decodePixelWidth) : this(record, thumbnailPathResolver, () => decodePixelWidth, null, null, null)
    {
    }

    internal GalleryItemViewModel(CaptureRecord record, Func<CaptureRecord, string> thumbnailPathResolver,
        Func<int> decodePixelWidth, Func<DateTimeOffset>? clock, Func<int>? retentionHours, Func<CaptureRecord, string>? folderFileName)
    {
        Record = record ?? throw new ArgumentNullException(nameof(record));
        _thumbnailPathResolver = thumbnailPathResolver ?? throw new ArgumentNullException(nameof(thumbnailPathResolver));
        _decodePixelWidth = decodePixelWidth ?? throw new ArgumentNullException(nameof(decodePixelWidth));
        if (clock is not null) Clock = clock;
        if (retentionHours is not null) RetentionHours = retentionHours;
        FolderFileName = folderFileName;
        SourceProvenance = CaptureProvenance.FromRecord(record);
        SourcePageDisplayText = PageDisplayText(SourceProvenance.Url);
        _publishedSourceLocation = (IsSourceDocumentFile, HasUnsavedSourceDocument, SourceLocationAction);
        _published = ReadCard(Clock());
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public CaptureRecord Record { get; }

    public Guid Id => Record.Id;

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        internal set { if (_isSelected != value) { _isSelected = value; Raise(); } }
    }

    private bool _isOnClipboard;
    public bool IsOnClipboard
    {
        get => _isOnClipboard;
        internal set
        {
            if (_isOnClipboard == value) return;
            _isOnClipboard = value;
            Raise();
            Raise(nameof(AccessibleName));
        }
    }

    public bool IsPinned => Record.IsManuallyPinned;

    private bool _isRenaming;
    private bool _isRenameSaving;
    private string _renameDraft = string.Empty;
    public bool IsRenaming { get => _isRenaming; internal set { _isRenaming = value; Raise(); } }
    public bool IsRenameSaving { get => _isRenameSaving; internal set { _isRenameSaving = value; Raise(); } }
    public string RenameDraft { get => _renameDraft; set { _renameDraft = value; Raise(); } }

    /// <summary>
    /// What the card's second line says besides its badges: why a search found it, or that it will soon be
    /// deleted. Empty otherwise. The time is never part of it (it is always shown at the title's right).
    /// </summary>
    public string MetadataCaption => HasSearchMatch ? SearchMatchText : IsExpiringSoon ? RetentionCaption : string.Empty;
    public string SearchMatchText { get; private set; } = string.Empty;
    public bool HasSearchMatch => SearchMatchText.Length > 0;

    internal void SetSearchMatch(bool active, CaptureMatchField fields)
    {
        string text = active ? GallerySearchMatchText.Describe(fields) : string.Empty;
        if (SearchMatchText == text) return;
        SearchMatchText = text;
        Raise(nameof(SearchMatchText));
        Raise(nameof(HasSearchMatch));
        Raise(nameof(MetadataCaption));
    }

    internal Func<CaptureRecord, string>? FolderFileName { get; set; }

    private string _folderBadge = string.Empty;
    private string _folderPath = string.Empty;

    /// <summary>
    /// The folder this capture lives in, shown on its card only where a view lists it outside
    /// that folder: a search or the image, video and kept views. Empty while browsing.
    /// </summary>
    public string FolderBadge => _folderBadge;

    public bool HasFolderBadge => _folderBadge.Length > 0;

    /// <summary>Sets or clears the folder badge for the view being shown.</summary>
    internal void SetFolderBadge((string Name, string Path)? folder)
    {
        string name = folder?.Name ?? string.Empty;
        string path = folder?.Path ?? string.Empty;
        if (_folderBadge == name && _folderPath == path) return;
        _folderBadge = name;
        _folderPath = path;
        Raise(nameof(FolderBadge));
        Raise(nameof(HasFolderBadge));
        Raise(nameof(AccessibleName));
    }

    public bool HasAnnotations => Record.HasAnnotations;

    public bool IsVideo => Record.IsVideo;

    public bool IsImage => Record.IsImage;

    public string ActionLabel => IsVideo ? UiText.Get("Text_35383149904D") : UiText.Get("Text_87B0ACEF85A7");

    // Enter opens the image editor, but plays videos; video editing has no tile shortcut.
    public string EditToolTip => UiText.Get(IsVideo ? "Gallery.EditVideoHint" : "Text_0400CF56D074");

    public string EditGestureText => IsVideo ? string.Empty : "Enter";

    /// <summary>Dragging moves the capture onto a library folder, or exports a file outside the app.</summary>
    public string ExportToolTip => IsVideo
        ? UiText.Get("LibraryUx_TileDragVideo")
        : UiText.Get("LibraryUx_TileDragImage");

    public string PreviewUnavailableText => IsVideo
        ? UiText.Get("Text_FACB0016A977")
        : UiText.Get("Text_0D3A337CA053");

    public string DurationCaption => IsVideo ? FormatDuration(Record.DurationMs) : string.Empty;

    /// <summary>Primary caption line. Blank captures intentionally have no visible title.</summary>
    public string Caption =>
        !string.IsNullOrWhiteSpace(Record.Title) ? Record.Title
        : Record.FolderId is not null ? Path.GetFileNameWithoutExtension(FolderFileName?.Invoke(Record)
            ?? CaptureFolderNaming.SequenceName(CaptureFolderNaming.DefaultPrefix, Record.FolderSequence) + (IsVideo ? ".mp4" : ".png"))
        : !string.IsNullOrWhiteSpace(Record.SourceWindowTitle) ? Record.SourceWindowTitle
        : Record.SourceDetails.AppName;

    public string DetailDimensions => $"{Record.Width} \u00d7 {Record.Height}";

    public string TagsCaption => Record.Tags ?? string.Empty;

    public bool HasTags => !string.IsNullOrWhiteSpace(Record.Tags);

    public string SourcePageUrl => MyCapture.Core.Capture.SourcePageUrl.Normalize(Record.SourcePageUrl);

    /// <summary>One immutable, text-only projection per metadata update; scrolling never resolves a source.</summary>
    public CaptureProvenance SourceProvenance { get; private set; }

    public bool HasSourceBadge => SourceProvenance.HasSource;

    public string SourceBadgeText => SourceProvenance.BadgeText;

    public string SourceBadgeToolTip => SourceProvenance.Tooltip;

    public string SourceSearchQuery => SourceProvenance.SearchQuery;

    /// <summary>Query parameters and fragments remain available only through explicit open and copy actions.</summary>
    public string SourcePageDisplayText { get; private set; }

    public bool HasSourcePageUrl => SourcePageUrl.Length > 0;

    /// <summary>The page address without query or fragment, read by screen readers regardless of trimming.</summary>
    public string SourcePageUrlAutomationName =>
        HasSourcePageUrl ? UiText.Format("Library.SourcePage.Accessible", SourcePageDisplayText) : string.Empty;

    /// <summary>
    /// Whether the details panel shows a source section. Videos have no capture-time source; their
    /// stored window title is the generic recording label, not a window.
    /// </summary>
    public bool HasSource => Record.ImportedFileName is not null
        || IsImage && (HasSourceApp || HasSourceWindowTitle || HasSourcePageUrl || HasSourceDocumentPath);

    public string SourceAppName => Record.ImportedFileName is not null ? UiText.Get("Library.Import.Source")
        : IsImage ? Record.SourceDetails.AppName : string.Empty;

    public bool HasSourceApp => SourceAppName.Length > 0;

    /// <summary>Executable path, offered as the application line's tooltip.</summary>
    public string SourceAppPath => IsImage ? Record.SourceDetails.AppPath : string.Empty;

    /// <summary>Null rather than empty, so a record without a path shows no empty tooltip.</summary>
    public string? SourceAppToolTip => SourceAppPath.Length > 0 ? SourceAppPath : null;

    public string SourceAppAutomationName => HasSourceApp ? UiText.Format("Library.Source.AppAccessible", SourceAppName) : string.Empty;

    public string SourceWindowTitle => Record.ImportedFileName
        ?? (IsImage ? (Record.SourceWindowTitle ?? string.Empty).Trim() : string.Empty);

    public bool HasSourceWindowTitle => SourceWindowTitle.Length > 0;

    public string SourceWindowTitleAutomationName =>
        HasSourceWindowTitle ? UiText.Format("Library.Source.WindowAccessible", SourceWindowTitle) : string.Empty;

    /// <summary>
    /// The folder or file the window showed, for reading: its real name can have the letters of <see cref="HangulText"/>.
    /// A page link, when present, is the location shown instead.
    /// </summary>
    public string SourceDocumentPath => HangulText.Compose(SourceDocumentFullName);

    /// <summary>The same path as the file system has it.</summary>
    internal string SourceDocumentFullName => IsImage && !HasSourcePageUrl ? Record.SourceDetails.DocumentPath : string.Empty;

    public bool HasSourceDocumentPath => SourceDocumentFullName.Length > 0;

    public bool IsSourceDocumentFile => HasSourceDocumentPath
        && MyCapture.Core.Capture.SourceDocument.IsFileSource(SourceAppPath);

    public bool HasUnsavedSourceDocument => IsImage && !HasSourceDocumentPath && !HasSourcePageUrl
        && MyCapture.Core.Capture.SourceDocument.IsUnsaved(SourceAppPath, SourceWindowTitle);

    /// <summary>
    /// Only the application is known: opening the source starts the application, not a page or file.
    /// The details say so, so the result of Open source is not a surprise.
    /// </summary>
    public bool IsSourceAppOnly => Record.ImportedFileName is null && IsImage && SourceProvenance.IsAppOnly
        && !HasUnsavedSourceDocument;

    public string SourceLocationAction => UiText.Get(IsSourceDocumentFile
        ? "Library.Source.OpenFileLocation" : "Library.Source.OpenFolder");

    /// <summary>The whole path with its label, read by screen readers whatever the summary shows.</summary>
    public string SourceDocumentPathAutomationName =>
        HasSourceDocumentPath ? UiText.Format("Library.Source.LocationAccessible", SourceDocumentPath) : string.Empty;

    public bool HasCaption => !string.IsNullOrWhiteSpace(Caption);

    /// <summary>The single line under a compact card: its caption, else the capture time.</summary>
    public string CompactCaption => HasCaption ? Caption : TimeCaption;

    /// <summary>Non-empty label for confirmations, OCR windows and other contextual UI.</summary>
    public string ContextLabel => HasCaption
        ? Caption
        : IsVideo ? UiText.Format("Text_32512F9EA32E", TimeCaption) : UiText.Format("Text_16DBAB47AC29", TimeCaption);

    /// <summary>Accessible, human-readable label for the tile without an “untitled” phrase.</summary>
    public string AccessibleName
    {
        get
        {
            string time = Record.CreatedAt.DateTime.ToString("d", UiText.Culture) + ", "
                + UiText.Format("Library453.CapturedAt", TimeCaption);
            string pin = IsPinned ? UiText.Get("LibraryUx_KeptAccessible") : string.Empty;
            string media = IsVideo ? UiText.Format("Text_DFB3664A9A08", DurationCaption) : UiText.Get("Text_AA3D7105289A");
            string folder = HasFolderBadge ? UiText.Format("LibraryUx_InFolderAccessible", _folderPath) : string.Empty;
            string clipboard = IsOnClipboard ? ", " + UiText.Get("Library.ClipboardCurrent") : string.Empty;
            return $"{ContextLabel}{media}, {Record.Width}×{Record.Height}, {time}{pin}{folder}{clipboard}";
        }
    }

    internal Func<int> RetentionHours { get; set; } = static () => CaptureRetention.DefaultImageRetentionHours;

    internal Func<DateTimeOffset> Clock { get; set; } = static () => DateTimeOffset.Now;

    private int? _retentionHours;
    private TimeSpan _ttl;
    private TimeSpan TimeToLive()
    {
        int hours = RetentionHours();
        if (_retentionHours != hours)
        {
            _ttl = CaptureRetention.TimeToLive(new QueueSettings { ImageRetentionHours = hours });
            _retentionHours = hours;
        }
        return _ttl;
    }

    public bool IsExpiringSoon => IsImage && !IsPinned && Record.FolderId is null && CaptureRetention.Remaining(
        Record.RetentionReference, TimeToLive(),
        Clock()) < TimeSpan.FromHours(24);

    /// <summary>TTL countdown matching the configured gallery retention.</summary>
    public string RetentionCaption => CaptureRetention.FormatCountdown(
        Record.RetentionReference,
        TimeToLive(),
        Clock(),
        IsImage,
        IsPinned,
        Record.FolderId is not null);

    /// <summary>Secondary caption line: capture time.</summary>
    // Keep the wall-clock time captured with the record's stored offset. LocalDateTime
    // would reinterpret it through the current machine time zone and could change the
    // label after travel, restore, or execution on a UTC host.
    public string TimeCaption => Record.CreatedAt.DateTime.ToString("t", UiText.Culture);

    /// <summary>The decoded thumbnail, or <see langword="null"/> until requested / when broken.</summary>
    public BitmapSource? Thumbnail
    {
        get
        {
            bool wasCached = _thumbnail is not null;
            EnsureThumbnail();
            if (wasCached && _thumbnail is not null) ThumbnailAccessed?.Invoke(this);
            return _thumbnail;
        }
    }

    public bool IsBroken
    {
        get
        {
            EnsureThumbnail();
            return _isBroken;
        }
    }

    /// <summary>
    /// Re-decodes the thumbnail from disk, used after a re-edit commit regenerates it.
    /// </summary>
    public void RefreshThumbnail()
    {
        ReleaseThumbnail();
        EnsureThumbnail();
        Raise(nameof(Thumbnail));
        Raise(nameof(IsBroken));
        RaiseMetaChanged();
    }

    private CardFields ReadCard(DateTimeOffset now)
    {
        TimeSpan ttl = TimeToLive();
        bool expiring = IsImage && !IsPinned && Record.FolderId is null
            && CaptureRetention.Remaining(Record.RetentionReference, ttl, now) < TimeSpan.FromHours(24);
        return new CardFields(
            new SourceFields(Record.SourcePageUrl, Record.SourceWindowTitle, Record.SourceAppName, Record.SourceAppPath,
                Record.SourceAppUserModelId, Record.SourceDocumentPath, Record.SourceDocumentPlace, Record.SourceDocumentOrigin,
                Record.ImportedFileName, Record.MediaKind),
            UiText.Culture.Name, Caption, TagsCaption, IsPinned, HasAnnotations, Record.Width, Record.Height,
            Record.CreatedAt.DateTime, DurationCaption, expiring,
            CaptureRetention.FormatCountdown(Record.RetentionReference, ttl, now, IsImage, IsPinned, Record.FolderId is not null));
    }

    /// <summary>Notify only the bindings affected by a change to this mutable capture record.</summary>
    public void RaiseMetaChanged() => PublishMetadata(Clock());

    internal void PublishMetadata(DateTimeOffset now)
    {
        CardFields previous = _published;
        CardFields current = ReadCard(now);
        if (previous == current) return;
        _published = current;
        bool language = current.Culture != previous.Culture;
        bool media = current.Source.Kind != previous.Source.Kind;
        bool time = previous.Created != current.Created || language;
        bool caption = previous.Caption != current.Caption;
        bool dimensions = previous.Width != current.Width || previous.Height != current.Height;
        bool retention = previous.Retention != current.Retention;

        if (previous.Source != current.Source || language) RefreshSource(current, previous);
        if (previous.Pinned != current.Pinned) Raise(nameof(IsPinned));
        if (previous.Annotated != current.Annotated) Raise(nameof(HasAnnotations));
        if (media)
        {
            Raise(nameof(IsVideo));
            Raise(nameof(IsImage));
            Raise(nameof(EditGestureText));
        }
        if (media || language)
        {
            Raise(nameof(ActionLabel));
            Raise(nameof(EditToolTip));
            Raise(nameof(ExportToolTip));
            Raise(nameof(PreviewUnavailableText));
        }
        if (dimensions) Raise(nameof(DetailDimensions));
        if (previous.Duration != current.Duration) Raise(nameof(DurationCaption));
        if (time) Raise(nameof(TimeCaption));
        if (caption) Raise(nameof(Caption));
        if (string.IsNullOrWhiteSpace(previous.Caption) != string.IsNullOrWhiteSpace(current.Caption)) Raise(nameof(HasCaption));
        if (caption || (time && !HasCaption)) Raise(nameof(CompactCaption));
        if (caption || ((time || media) && !HasCaption)) Raise(nameof(ContextLabel));
        if (previous.Tags != current.Tags) Raise(nameof(TagsCaption));
        if (string.IsNullOrWhiteSpace(previous.Tags) != string.IsNullOrWhiteSpace(current.Tags)) Raise(nameof(HasTags));
        if (caption || time || media || dimensions || previous.Duration != current.Duration || previous.Pinned != current.Pinned)
            Raise(nameof(AccessibleName));
        if (retention) Raise(nameof(RetentionCaption));
        if (previous.Expiring != current.Expiring) Raise(nameof(IsExpiringSoon));
        if (!HasSearchMatch && (previous.Expiring != current.Expiring || (current.Expiring && retention)))
            Raise(nameof(MetadataCaption));
    }

    private void RefreshSource(CardFields current, CardFields previous)
    {
        var before = SourceProvenance;
        var after = CaptureProvenance.FromRecord(Record);
        SourceProvenance = after;
        string oldDisplay = SourcePageDisplayText;
        SourcePageDisplayText = PageDisplayText(after.Url);
        if (before != after) Raise(nameof(SourceProvenance));
        if (before.HasSource != after.HasSource) Raise(nameof(HasSourceBadge));
        if (before.BadgeText != after.BadgeText) Raise(nameof(SourceBadgeText));
        if (before.Tooltip != after.Tooltip) Raise(nameof(SourceBadgeToolTip));
        if (before.SearchQuery != after.SearchQuery) Raise(nameof(SourceSearchQuery));
        if (current.Source.Url != previous.Source.Url) Raise(nameof(SourcePageUrl));
        if (oldDisplay != SourcePageDisplayText) Raise(nameof(SourcePageDisplayText));
        if ((before.Url.Length > 0) != HasSourcePageUrl) Raise(nameof(HasSourcePageUrl));
        if (oldDisplay != SourcePageDisplayText || current.Culture != previous.Culture)
            Raise(nameof(SourcePageUrlAutomationName));
        bool imported = current.Source.Imported != previous.Source.Imported;
        bool media = current.Source.Kind != previous.Source.Kind;
        bool language = current.Culture != previous.Culture;
        if (before.HasSource != after.HasSource || imported || media || before.WindowTitle != after.WindowTitle)
            Raise(nameof(HasSource));
        if (before.AppName != after.AppName || imported || language || media)
        {
            Raise(nameof(SourceAppName));
            Raise(nameof(HasSourceApp));
            Raise(nameof(SourceAppAutomationName));
        }
        if (before.AppExecutablePath != after.AppExecutablePath || media)
        {
            Raise(nameof(SourceAppPath));
            Raise(nameof(SourceAppToolTip));
        }
        if (current.Source.Title != previous.Source.Title || imported || language || media)
        {
            Raise(nameof(SourceWindowTitle));
            Raise(nameof(HasSourceWindowTitle));
            Raise(nameof(SourceWindowTitleAutomationName));
        }
        if (current.Source.Document != previous.Source.Document || current.Source.Url != previous.Source.Url || language || media)
        {
            Raise(nameof(SourceDocumentPath));
            Raise(nameof(HasSourceDocumentPath));
            Raise(nameof(SourceDocumentPathAutomationName));
        }
        var sourceLocation = (IsFile: IsSourceDocumentFile, IsUnsaved: HasUnsavedSourceDocument, Action: SourceLocationAction);
        if (_publishedSourceLocation.IsFile != sourceLocation.IsFile) Raise(nameof(IsSourceDocumentFile));
        if (_publishedSourceLocation.IsUnsaved != sourceLocation.IsUnsaved) Raise(nameof(HasUnsavedSourceDocument));
        if (_publishedSourceLocation.Action != sourceLocation.Action) Raise(nameof(SourceLocationAction));
        if (before.IsAppOnly != after.IsAppOnly || imported || media || _publishedSourceLocation.IsUnsaved != sourceLocation.IsUnsaved)
            Raise(nameof(IsSourceAppOnly));
        _publishedSourceLocation = sourceLocation;
    }

    private void EnsureThumbnail()
    {
        if (!_thumbnailLoadingEnabled || _thumbnailRequested || (_tracksViewport && !_priority.InViewport && _loader is not null))
        {
            return;
        }

        _thumbnailRequested = true;

        if (_loader is { } loader && _dispatcher is { } dispatcher)
        {
            Func<string> request;
            if (_pathRequestFactory is { } factory)
                request = factory(Record);
            else
            {
                // Existing callers may have thread-affine resolvers; only opt-in requests move I/O.
                string resolvedPath = _thumbnailPathResolver(Record);
                request = () => resolvedPath;
            }
            var cancellation = new CancellationTokenSource();
            _loadCancellation = cancellation;
            PendingThumbnailLoad = LoadAndPublishAsync(loader, dispatcher, request, _generation, cancellation.Token);
            return;
        }
        string path = _thumbnailPathResolver(Record);
        BitmapSource? decoded = SafeLoad(path);
        if (decoded is null)
        {
            _isBroken = true;
            return;
        }

        _thumbnail = decoded;
        ThumbnailAccessed?.Invoke(this);
    }

    private async Task LoadAndPublishAsync(GalleryThumbnailLoader loader, Dispatcher dispatcher,
        Func<string> request, int generation, CancellationToken cancellationToken)
    {
        BitmapSource? decoded;
        try
        {
            decoded = await loader.LoadAsync(request, Math.Max(1, _decodePixelWidth()), cancellationToken, _priority).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            decoded = null;
        }
        if (dispatcher.HasShutdownStarted || cancellationToken.IsCancellationRequested) return;
        try
        {
            await dispatcher.InvokeAsync(() =>
            {
                if (generation != _generation || !_thumbnailLoadingEnabled || cancellationToken.IsCancellationRequested) return;
                _loadCancellation?.Dispose();
                _loadCancellation = null;
                _thumbnail = decoded;
                _isBroken = decoded is null;
                if (decoded is not null) ThumbnailAccessed?.Invoke(this);
                Raise(nameof(Thumbnail));
                Raise(nameof(IsBroken));
            }, DispatcherPriority.Background);
        }
        catch (TaskCanceledException) { }
    }

    private BitmapSource? SafeLoad(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return null;
            }

            // OnLoad + DecodePixelWidth via ImageCodec: the file is never left locked and the
            // full frame is never materialised for a tile.
            return ImageCodec.TryLoadScaled(path, Math.Max(1, _decodePixelWidth()));
        }
        catch (IOException)
        {
            return null;
        }
    }

    private void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static string PageDisplayText(string url) => Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
        ? uri.GetLeftPart(UriPartial.Path) : string.Empty;

    private static string FormatDuration(double durationMs)
    {
        TimeSpan duration = TimeSpan.FromMilliseconds(Math.Max(0, durationMs));
        return duration.TotalHours >= 1
            ? duration.ToString(@"h\:mm\:ss")
            : duration.ToString(@"m\:ss");
    }
}
