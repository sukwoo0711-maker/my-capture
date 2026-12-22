using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using MyCapture.App.Editing;
using MyCapture.Core.Queue;

namespace MyCapture.App.Gallery;

/// <summary>
/// The gallery's presentation state: grouped, filtered tiles plus the summary line.
/// </summary>
/// <remarks>
/// <para>
/// A thin adapter over <see cref="GalleryController"/>. It owns the observable collections
/// the WPF grid binds to and the derived text (count, storage, empty-state), but every
/// mutation (pin, delete, refresh) is delegated to the controller so the queue rules stay in
/// one testable place. The view model itself carries no WPF type, so its grouping/search
/// behaviour is unit-testable without a window.
/// </para>
/// <para>
/// Tiles are cached by id across a rebuild. Decoded thumbnails have a separate memory and
/// count budget, and are released when the gallery is hidden.
/// </para>
/// </remarks>
public sealed partial class GalleryViewModel : INotifyPropertyChanged
{
    private readonly GalleryController _controller;
    private readonly Func<CaptureRecord, string> _thumbnailPathResolver;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<int> _retentionHours;
    private readonly Func<int> _decodePixelWidth;
    private readonly Dictionary<Guid, GalleryItemViewModel> _tileCache = [];
    private readonly LinkedList<Guid> _thumbnailRecency = new();
    /// <summary>
    /// Captures whose deletion is under way. The view drops them at once, while their files are
    /// still moving to the Recycle Bin, so a large delete never leaves blank cards on screen.
    /// </summary>
    private readonly HashSet<Guid> _leaving = [];
    private bool _thumbnailLoadingEnabled = true;
    private GalleryThumbnailLoader? _thumbnailLoader;
    private Dispatcher? _thumbnailDispatcher;
    private Func<CaptureRecord, Func<string>>? _thumbnailPathRequestFactory;

    internal void ConfigureAsyncThumbnailPathRequests(Func<CaptureRecord, Func<string>> factory)
    {
        _thumbnailDispatcher?.VerifyAccess();
        _thumbnailPathRequestFactory = factory;
        if (_thumbnailLoader is { } loader && _thumbnailDispatcher is { } dispatcher)
            foreach (GalleryItemViewModel tile in _tileCache.Values)
                tile.ConfigureAsyncLoading(loader, dispatcher, factory);
    }

    internal void EnableAsyncThumbnailLoading(Dispatcher dispatcher, GalleryThumbnailLoader? loader = null)
    {
        dispatcher.VerifyAccess();
        _thumbnailDispatcher = dispatcher;
        _thumbnailLoader = loader ?? new GalleryThumbnailLoader();
        foreach (GalleryItemViewModel tile in _tileCache.Values)
            tile.ConfigureAsyncLoading(_thumbnailLoader, dispatcher, _thumbnailPathRequestFactory);
    }
    internal const long ThumbnailCacheBudgetBytes = 16L * 1024 * 1024;
    internal long CachedThumbnailBytes => _tileCache.Values.Sum(tile => tile.CachedThumbnailBytes);

    internal void SetThumbnailLoadingEnabled(bool enabled)
    {
        _thumbnailLoadingEnabled = enabled;
        if (!enabled) _thumbnailRecency.Clear();
        foreach (GalleryItemViewModel tile in _tileCache.Values)
            tile.SetThumbnailLoadingEnabled(enabled);
    }

    private void OnThumbnailAccessed(GalleryItemViewModel tile)
    {
        _thumbnailRecency.Remove(tile.Id);
        _thumbnailRecency.AddLast(tile.Id);
        // Only the bounded decoded LRU participates in this hot path, not every queue tile.
        long retained = _thumbnailRecency.Sum(id => _tileCache.TryGetValue(id, out var cached)
            ? cached.CachedThumbnailBytes : 0);
        while (_thumbnailRecency.First is { } oldest
            && (_thumbnailRecency.Count > 64 || retained > ThumbnailCacheBudgetBytes))
        {
            _thumbnailRecency.RemoveFirst();
            if (_tileCache.TryGetValue(oldest.Value, out GalleryItemViewModel? stale))
            {
                retained -= stale.CachedThumbnailBytes;
                // Realized images retain their own source until recycled. Avoid raising a
                // binding notification here, which would immediately decode an evicted tile.
                stale.ReleaseThumbnail();
            }
        }
    }

    private string _searchQuery = string.Empty;
    private int _columnCount = GalleryRowBuilder.MinColumns;
    private double _availableWidth = double.NaN;
    private bool _rowsCompact;
    private double _fullMetadataTrackWidth;
    private double _compactMetadataTrackWidth;
    private double _fullFolderReasonTrackWidth;
    private double _compactFolderReasonTrackWidth;
    private bool _hasFolderReason;
    private bool _publishedCanCompareSelected;
    private readonly Dictionary<string, object> _publishedValues = [];
    private IReadOnlyList<GalleryItemViewModel> _publishedSelection = [];
    private (string Text, bool Reduce, bool Gif, bool Pdf, bool Compare) _selectionState;

    public GallerySelection Selection { get; } = new();
    public IReadOnlyList<GalleryItemViewModel> SelectedTiles => Selection.SelectedIds
        .Select(FindTile).OfType<GalleryItemViewModel>().ToArray();
    public bool HasSelection => Selection.Count > 0;
    public string SelectionText => HasSelection ? UiText.Format("LibrarySelection_Count", Selection.Count) : UiText.Get("LibraryUx_NoSelection");
    public bool HasSingleSelection => Selection.Count == 1 && SingleSelectedTile is not null;
    public GalleryItemViewModel? SingleSelectedTile
    {
        get
        {
            if (Selection.SingleSelectedId is { } id) return FindTile(id);
            if (Selection.Count == 0) return null;

            // Preserve the projection's behavior if a selected id has no cached tile,
            // but stop once two tiles establish that this is not a single selection.
            GalleryItemViewModel? single = null;
            foreach (Guid selected in Selection.EnumerateSelectedIds())
            {
                if (FindTile(selected) is not { } tile) continue;
                if (single is not null) return null;
                single = tile;
            }
            return single;
        }
    }
    private GalleryFilter _filter;
    public GalleryFilter Filter
    {
        get => _filter;
        set => ChangeLocation(new(_scope, value, null));
    }

    public bool CanReduceSelected => SingleSelectedTile?.IsImage == true;
    public bool CanGifSelected => SingleSelectedTile?.IsVideo == true;
    public bool CanCreatePdfSelected => SelectedTiles.Any(tile => tile.IsImage);
    public bool CanCompareSelected => Selection.Count == 2 && SelectedTiles is { Count: 2 } tiles
        && tiles.All(tile => tile.IsImage);

    public void Select(Guid id, bool control = false, bool shift = false)
    {
        Selection.Select(id, control, shift);
        PublishSelection();
    }

    public void SelectDay(string heading, bool control)
    {
        Selection.SelectGroup(_groups.Where(g => g.Heading == heading).SelectMany(g => g.Items).Select(t => t.Id), control, toggle: true);
        PublishSelection();
    }

    /// <summary>Selects the displayed captures without rebuilding their unchanged library view.</summary>
    public void SelectAllVisible()
    {
        Selection.SelectGroup(_groups.SelectMany(g => g.Items).Select(t => t.Id), control: false);
        // Keep the visibility/anchor normalization formerly performed by Refresh,
        // including when a caller has changed the public Selection's visible list.
        Selection.SetVisible(_groups.SelectMany(g => g.Items).Select(t => t.Id));
        PublishSelection();
    }

    private void PublishSelection(bool refreshing = false)
    {
        foreach (GalleryItemViewModel tile in _tileCache.Values) tile.IsSelected = Selection.Contains(tile.Id);
        var selected = SelectedTiles;
        bool canCompare = CanCompareSelected;
        var state = (SelectionText, CanReduceSelected, CanGifSelected, selected.Any(tile => tile.IsImage), canCompare);
        if (refreshing && _selectionState == state && _publishedSelection.SequenceEqual(selected)) return;
        _selectionState = state;
        _publishedSelection = selected;
        Raise(nameof(SelectedTiles)); Raise(nameof(HasSelection)); Raise(nameof(SelectionText));
        Raise(nameof(SingleSelectedTile)); Raise(nameof(HasSingleSelection)); Raise(nameof(CanReduceSelected)); Raise(nameof(CanGifSelected));
        Raise(nameof(CanCreatePdfSelected));
        if (_publishedCanCompareSelected != canCompare)
        {
            _publishedCanCompareSelected = canCompare;
            Raise(nameof(CanCompareSelected));
        }
    }

    public GalleryViewModel(
        GalleryController controller,
        Func<CaptureRecord, string> thumbnailPathResolver,
        int decodePixelWidth,
        Func<DateTimeOffset>? clock = null,
        Func<int>? imageRetentionHours = null)
        : this(controller, thumbnailPathResolver, () => decodePixelWidth, clock, imageRetentionHours)
    {
    }

    /// <param name="decodePixelWidth">
    /// The size cards decode their pictures at, read for each picture: the app prepares the library long before
    /// it is first opened, and the setting can change in between.
    /// </param>
    public GalleryViewModel(
        GalleryController controller,
        Func<CaptureRecord, string> thumbnailPathResolver,
        Func<int> decodePixelWidth,
        Func<DateTimeOffset>? clock = null,
        Func<int>? imageRetentionHours = null)
        : this(controller, thumbnailPathResolver, decodePixelWidth, clock, imageRetentionHours, refreshImmediately: true)
    {
    }

    // Retained for explicit deferred-projection regression coverage. The App uses the eager constructor.
    // Keep the public constructor eager for callers that inspect or preselect tiles.
    internal static GalleryViewModel CreateForWindow(
        GalleryController controller,
        Func<CaptureRecord, string> thumbnailPathResolver,
        int decodePixelWidth,
        Func<DateTimeOffset>? clock = null,
        Func<int>? imageRetentionHours = null) =>
        new(controller, thumbnailPathResolver, () => decodePixelWidth, clock, imageRetentionHours, refreshImmediately: false);

    internal bool NeedsInitialRefresh { get; private set; } = true;

    private GalleryViewModel(
        GalleryController controller,
        Func<CaptureRecord, string> thumbnailPathResolver,
        Func<int> decodePixelWidth,
        Func<DateTimeOffset>? clock,
        Func<int>? imageRetentionHours,
        bool refreshImmediately)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _thumbnailPathResolver = thumbnailPathResolver ?? throw new ArgumentNullException(nameof(thumbnailPathResolver));
        _decodePixelWidth = decodePixelWidth ?? throw new ArgumentNullException(nameof(decodePixelWidth));
        _clock = clock ?? (() => DateTimeOffset.Now);
        _retentionHours = imageRetentionHours ?? (() => CaptureRetention.DefaultImageRetentionHours);

        Groups = new ReadOnlyObservableCollection<GalleryGroupViewModel>(_groups);
        Rows = new ReadOnlyObservableCollection<GalleryRow>(_rows);
        if (refreshImmediately) Refresh();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private readonly ObservableCollection<GalleryGroupViewModel> _groups = [];
    private readonly ObservableCollection<GalleryRow> _rows = [];

    /// <summary>Grouped tiles, newest day first, newest tile first within a day.</summary>
    public ReadOnlyObservableCollection<GalleryGroupViewModel> Groups { get; }

    /// <summary>
    /// The flattened header/tile-row sequence the outer virtualizing list binds to. Rebuilt
    /// whenever the groups change (search, pin, delete, re-edit) or the column count changes.
    /// </summary>
    public ReadOnlyObservableCollection<GalleryRow> Rows { get; }

    /// <summary>Tiles per row, as last resolved from the gallery width.</summary>
    public int ColumnCount => _columnCount;

    /// <summary>Live search text; setting it re-filters and re-groups.</summary>
    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            string next = value ?? string.Empty;
            if (_searchQuery == next && !IsSearchComposing)
            {
                return;
            }

            _searchQuery = next;
            PrepareSearch();
            Raise();
            Refresh();
        }
    }

    /// <summary>True when the filtered view has no tiles.</summary>
    public bool IsEmpty => _groups.Count == 0;

    /// <summary>True when the queue itself is empty (as opposed to a search with no hits).</summary>
    /// <remarks>Captures still leaving for the Recycle Bin already count as gone.</remarks>
    public bool QueueIsEmpty => PresentCount == 0;

    /// <summary>
    /// The library's captures as the view counts them. Captures still leaving for the Recycle Bin
    /// already count as gone, so every count drops together with their cards instead of when
    /// their files finish moving.
    /// </summary>
    private IEnumerable<CaptureRecord> PresentRecords => _leaving.Count == 0
        ? _controller.Records
        : _controller.Records.Where(record => !_leaving.Contains(record.Id));

    private int PresentCount => _leaving.Count == 0 ? _controller.Count : PresentRecords.Count();

    /// <summary>Hides these captures from the next refresh on, while their deletion runs.</summary>
    internal void SetLeaving(IEnumerable<Guid> ids) => _leaving.UnionWith(ids);

    /// <summary>Ends <see cref="SetLeaving"/>: a capture the deletion kept shows again at the next refresh.</summary>
    internal void ClearLeaving(IEnumerable<Guid> ids) => _leaving.ExceptWith(ids);

    public int VisibleCount => _groups.Sum(group => group.Items.Count);

    /// <summary>
    /// Captures this view gives access to: its tiles plus the captures inside the folder cards
    /// shown with them. Browsing the library root therefore reaches the whole library even though
    /// filed captures sit behind their folder cards.
    /// </summary>
    internal int ReachableCount => VisibleCount + _groups.Sum(group => group.Folders.Sum(card => card.CaptureCount));

    public string ResultCountText => UiText.Format("Library.Search.Count", ReachableCount, PresentCount);
    public string EmptyStateTitle => UiText.Get(IsBrowsingFolderWithoutQuery || _folderIsEmpty
        ? "Folder410.EmptyFolder" : QueueIsEmpty ? "Library.Empty.NoCaptures" : "Library.Empty.NoResults");

    /// <summary>The region capture shortcut as the empty library names it; empty while none is assigned.</summary>
    internal Func<string> CaptureShortcutText { get; set; } = static () => string.Empty;

    /// <summary>
    /// True when the empty state comes from a search or filter that resetting can clear; an
    /// empty folder viewed without either has nothing to reset.
    /// </summary>
    public bool CanResetEmptySearch => !QueueIsEmpty && !IsBrowsingFolderWithoutQuery && !_folderIsEmpty;

    private bool IsBrowsingFolderWithoutQuery =>
        HasFolderScope && string.IsNullOrWhiteSpace(SearchQuery) && Filter == GalleryFilter.All;

    /// <summary>Empty-state message, tailored to whether a search is active.</summary>
    public string EmptyStateText =>
        IsBrowsingFolderWithoutQuery || _folderIsEmpty
            ? UiText.Get(NewCaptureFolderId is { } destination && destination == _scope.FolderId
                ? "LibraryFolder_EmptyFolderSavesHere" : "Folder410.EmptyFolderHint")
            : QueueIsEmpty
            ? EmptyLibraryText()
            : HasSearchQuery && SearchHiddenCount > 0
            ? UiText.Format("Library.Search.HiddenCount", SearchHiddenCount)
            : UiText.Get("Text_58726BF27E70");

    /// <summary>"Ctrl+Shift+C로 캡처하면 여기에 표시됩니다." with the shortcut that is set now.</summary>
    private string EmptyLibraryText() => CaptureShortcutText() is { Length: > 0 } shortcut
        ? UiText.Format("Library.Empty.ShortcutHint", shortcut)
        : UiText.Get("Library.Empty.Hint");

    /// <summary>Count and storage summary, for example "캡처 12개 · 34.5 MB".</summary>
    public string SummaryText
    {
        get
        {
            string count = UiText.Format("Text_B6D9CAB382C8", PresentCount);
            long leavingBytes = _leaving.Count == 0 ? 0
                : _controller.Records.Where(record => _leaving.Contains(record.Id)).Sum(record => record.TotalBytes);
            string storage = FormatBytes(Math.Max(0, _controller.TotalBytes - leavingBytes));
            string pins = _controller.IsOverCapacityDueToPins
                ? UiText.Get("Text_F1A864DCBEC4")
                : string.Empty;
            return $"{count} · {storage}{pins}";
        }
    }

    internal bool IsRefreshingFolderTree { get; private set; }

    /// <summary>Rebuilds the grouped, filtered view from the current queue state.</summary>
    public void Refresh() => Refresh(null);

    private void Refresh(GalleryController.SearchResults? prepared)
    {
        if (IsRefreshingFolderTree) return;
        _projectionVersion++;
        // Moving a selected node can raise WPF selection events while it is
        // temporarily attached to both its old and new parent collections.
        IsRefreshingFolderTree = true;
        try { RefreshFolderTree(); }
        finally { IsRefreshingFolderTree = false; }
        CaptureRecord[] candidates = _controller.RecordsInView(_scope, browsing: false)
            .Where(record => !_leaving.Contains(record.Id)).ToArray();
        _folderIsEmpty = HasFolderScope && candidates.Length == 0;
        _searchCandidateCount = candidates.Count(record => MatchesMediaFilter(record) && MatchesTagFilter(record));
        // Browsing shows a location like File Explorer: its folder cards and only the captures
        // directly in it. A search or media filter cuts across folders instead and shows matching
        // captures only, each naming the folder it lives in (see GalleryController.RecordsInView).
        bool showFolders = string.IsNullOrWhiteSpace(_searchQuery) && _filter == GalleryFilter.All && _selectedTag is null;
        var searchMatchFields = prepared?.MatchFields ?? new Dictionary<Guid, CaptureMatchField>();
        DateTimeOffset now = _clock();
        IReadOnlyList<GalleryGroupedRecords> grouped = prepared?.Groups ?? _controller.BuildGroups(_preparedQuery, now, _scope, _sortOrder,
            showFolders, searchMatchFields);

        var seenTiles = new HashSet<Guid>();
        var seenFolders = new HashSet<Guid>();
        FolderCardIndex? folderIndex = null;
        var badges = new Dictionary<Guid, (string Name, string Path)?>();
        bool hasFolderReason = false;
        // An opened folder's or date's group is headed by the location, which the location header already names.
        string? locationHeading = LocationHeading();

        _groups.Clear();
        foreach (GalleryGroupedRecords group in grouped)
        {
            var tiles = new List<GalleryItemViewModel>(group.Records.Count);
            foreach (CaptureRecord record in group.Records)
            {
                if (_leaving.Contains(record.Id) || !MatchesMediaFilter(record) || !MatchesTagFilter(record)) continue;
                GalleryItemViewModel tile = GetOrCreateTile(record, now);
                tile.IsOnClipboard = MatchesClipboard(record);
                tile.SetSearchMatch(HasSearchQuery, searchMatchFields.GetValueOrDefault(record.Id));
                // Only a capture listed outside its own folder carries the badge; while browsing
                // every listed capture is in the location shown, so none does.
                tile.SetFolderBadge(record.FolderId is { } folderId && folderId != _scope.FolderId
                    ? FolderBadgeFor(folderId, badges) : null);
                hasFolderReason |= tile.HasFolderBadge && !string.IsNullOrEmpty(tile.MetadataCaption);
                tiles.Add(tile);
                seenTiles.Add(record.Id);
            }

            GalleryFolderCardViewModel[] cards = group.Folders.Count == 0 ? []
                : group.Folders.Select(folder => GetOrUpdateFolderCard(folder,
                    folderIndex ??= new FolderCardIndex(_controller.Queue, _leaving), seenFolders)).ToArray();
            if (tiles.Count > 0 || cards.Length > 0)
                _groups.Add(new GalleryGroupViewModel(group.Group.Heading, tiles, cards)
                    { ShowsHeading = !GalleryGroupViewModel.RepeatsLocation(group.Group.Heading, locationHeading) });
        }

        foreach (Guid stale in _folderCards.Keys.Where(id => !seenFolders.Contains(id)).ToList())
            _folderCards.Remove(stale);

        // Drop cached tiles for records that no longer exist so decoded bitmaps are released.
        HashSet<Guid>? retainedIds = null;
        foreach (Guid stale in _tileCache.Keys.Where(id => !seenTiles.Contains(id)).ToList())
        {
            // Keep a tile whose record still lives in the queue but is filtered out by search,
            // so restoring the search term does not re-decode it. Index membership once rather
            // than scanning the full queue for every hidden tile.
            retainedIds ??= _controller.Records.Select(record => record.Id).ToHashSet();
            if (!retainedIds.Contains(stale))
            {
                _tileCache[stale].SetThumbnailLoadingEnabled(false);
                _tileCache.Remove(stale);
                _thumbnailRecency.Remove(stale);
            }
        }

        // An opened folder lays out the smaller cards in more columns from the same width.
        bool compactChanged = IsCompactLayout != _rowsCompact;
        bool layoutChanged = compactChanged || hasFolderReason != _hasFolderReason;
        if (layoutChanged)
        {
            _rowsCompact = IsCompactLayout;
            _hasFolderReason = hasFolderReason;
            int columns = MetadataColumnCountForWidth(_availableWidth);
            if (columns != _columnCount) { _columnCount = columns; Raise(nameof(ColumnCount)); }
            if (compactChanged) Raise(nameof(IsCompactLayout));
        }
        RebuildRows(layoutChanged);

        Selection.SetVisible(_groups.SelectMany(g => g.Items).Select(t => t.Id));
        PublishSelection(refreshing: true);

        Raise(nameof(IsEmpty));
        Raise(nameof(QueueIsEmpty));
        Raise(nameof(EmptyStateText));
        Raise(nameof(EmptyStateTitle));
        Raise(nameof(CanResetEmptySearch));
        Raise(nameof(VisibleCount));
        Raise(nameof(ResultCountText));
        Raise(nameof(SearchHiddenCount));
        Raise(nameof(SummaryText));
        RefreshNavigation();
        RefreshTags();
        NeedsInitialRefresh = false;
    }

    internal void SetMetadataMinimumTrackWidths(double full, double compact, double fullFolderReason = 0, double compactFolderReason = 0)
    {
        if (_fullMetadataTrackWidth == full && _compactMetadataTrackWidth == compact
            && _fullFolderReasonTrackWidth == fullFolderReason && _compactFolderReasonTrackWidth == compactFolderReason) return;
        _fullMetadataTrackWidth = full;
        _compactMetadataTrackWidth = compact;
        _fullFolderReasonTrackWidth = fullFolderReason;
        _compactFolderReasonTrackWidth = compactFolderReason;
        SetColumnCountForWidth(_availableWidth);
    }

    /// <summary>
    /// The narrowest track of the current layout: the base minimum, raised for the text size and,
    /// while a filed capture shows a reason, for its folder name beside that reason.
    /// </summary>
    internal double MinimumTrackWidth
    {
        get
        {
            double minimum = _rowsCompact ? _compactMetadataTrackWidth : _fullMetadataTrackWidth;
            if (_hasFolderReason)
                minimum = Math.Max(minimum, _rowsCompact ? _compactFolderReasonTrackWidth : _fullFolderReasonTrackWidth);
            return Math.Max(_rowsCompact ? GalleryRowBuilder.MinCompactTileTrackWidth : GalleryRowBuilder.MinTileTrackWidth, minimum);
        }
    }

    private int MetadataColumnCountForWidth(double width) =>
        GalleryRowBuilder.ColumnCountForWidth(width, _rowsCompact, MinimumTrackWidth);

    /// <summary>
    /// Updates the tiles-per-row from the current gallery width and, only when that count
    /// actually changes, rebuilds the flat <see cref="Rows"/> list. Called on meaningful
    /// gallery width changes so a resize that does not cross a column breakpoint costs nothing.
    /// </summary>
    /// <param name="availableWidth">Content width available to the tile rows, in DIPs.</param>
    /// <returns><see langword="true"/> when the column count changed and rows were rebuilt.</returns>
    public bool SetColumnCountForWidth(double availableWidth)
    {
        _availableWidth = availableWidth;
        int next = MetadataColumnCountForWidth(availableWidth);
        if (next == _columnCount)
        {
            return false;
        }

        _columnCount = next;
        Raise(nameof(ColumnCount));
        RebuildRows(layoutChanged: true);
        return true;
    }

    /// <summary>
    /// True inside an opened folder, where captures and subfolders use the compact cards so more
    /// of the folder fits at once. The library root, dates and the media views keep full cards.
    /// </summary>
    public bool IsCompactLayout => _scope.FolderId is not null;

    /// <param name="layoutChanged">
    /// The column count or card size changed: every row is rebuilt and the list lays out anew.
    /// </param>
    private void RebuildRows(bool layoutChanged)
    {
        IReadOnlyList<GalleryRow> built = GalleryRowBuilder.Build(_groups, _columnCount, _rowsCompact);
        if (layoutChanged)
        {
            if (_rows.Count == built.Count && _rows.Zip(built).All(pair => SameRow(pair.First, pair.Second))) return;
            _rows.Clear();
            foreach (GalleryRow row in built)
            {
                _rows.Add(row);
            }

            return;
        }

        // Same layout: only the rows that changed are replaced. A capture saved or indexed changes
        // the rows of its own day, and every other day's rows (and the cards the list has realized
        // for them) stay as they are. The rows that remain are the sequence a full rebuild produces.
        int shared = Math.Min(_rows.Count, built.Count);
        int prefix = 0;
        while (prefix < shared && SameRow(_rows[prefix], built[prefix])) prefix++;
        if (prefix == _rows.Count && prefix == built.Count) return;
        int suffix = 0;
        while (suffix < shared - prefix && SameRow(_rows[_rows.Count - 1 - suffix], built[built.Count - 1 - suffix])) suffix++;

        int oldEnd = _rows.Count - suffix, newEnd = built.Count - suffix, index = prefix;
        for (; index < oldEnd && index < newEnd; index++) _rows[index] = built[index];
        while (oldEnd > index) _rows.RemoveAt(--oldEnd);
        for (; index < newEnd; index++) _rows.Insert(index, built[index]);
    }

    /// <summary>
    /// Whether a built row shows what an existing one shows. A row also keeps its column count:
    /// cells are a share of the row, so a short row built for another count would no longer line up
    /// with the rows around it.
    /// </summary>
    private static bool SameRow(GalleryRow existing, GalleryRow built) =>
        existing.IsCompact == built.IsCompact && existing.Columns == built.Columns
        && (existing, built) switch
        {
            (GalleryHeaderRow a, GalleryHeaderRow b) => a.Heading == b.Heading,
            (GalleryFolderRow a, GalleryFolderRow b) => a.Folders.SequenceEqual(b.Folders),
            (GalleryTileRow a, GalleryTileRow b) => a.Tiles.SequenceEqual(b.Tiles),
            _ => false,
        };

    private ClipboardCapture? _clipboard;

    private bool MatchesClipboard(CaptureRecord record) =>
        record.IsImage && _clipboard is { } image && record.Id == image.Id && record.ContentRevision == image.Revision;

    internal void SetClipboardCapture(ClipboardCapture? image)
    {
        ClipboardCapture? previous = _clipboard;
        _clipboard = image;
        if (previous is not null && previous.Id != image?.Id && FindTile(previous.Id) is { } old)
            old.IsOnClipboard = false;
        if (image is not null && FindTile(image.Id) is { } current)
            current.IsOnClipboard = MatchesClipboard(current.Record);
        Raise(nameof(CanLocateClipboard));
    }

    public GalleryItemViewModel? FindTile(Guid id) =>
        _tileCache.TryGetValue(id, out GalleryItemViewModel? tile) ? tile : null;

    /// <summary>A folder's name and display path, resolved once per refresh for every card it labels.</summary>
    private (string Name, string Path)? FolderBadgeFor(Guid folderId, Dictionary<Guid, (string Name, string Path)?> resolved)
    {
        if (!resolved.TryGetValue(folderId, out (string Name, string Path)? badge))
        {
            CaptureQueue queue = _controller.Queue;
            resolved[folderId] = badge = queue.FindFolder(folderId) is { } folder
                ? (folder.Name, queue.GetFolderDisplayPath(folderId)) : null;
        }
        return badge;
    }

    private GalleryItemViewModel GetOrCreateTile(CaptureRecord record, DateTimeOffset? now = null)
    {
        if (_tileCache.TryGetValue(record.Id, out GalleryItemViewModel? existing))
        {
            existing.PublishMetadata(now ?? _clock());
            return existing;
        }

        var tile = new GalleryItemViewModel(record, _thumbnailPathResolver, _decodePixelWidth, _clock,
            _retentionHours, _controller.Queue.GetExportFileName);
        if (_thumbnailLoader is not null && _thumbnailDispatcher is not null)
            tile.ConfigureAsyncLoading(_thumbnailLoader, _thumbnailDispatcher, _thumbnailPathRequestFactory);
        tile.SetThumbnailLoadingEnabled(_thumbnailLoadingEnabled);
        tile.ThumbnailAccessed = OnThumbnailAccessed;
        _tileCache[record.Id] = tile;
        return tile;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 MB";
        }

        double mb = bytes / 1024.0 / 1024.0;
        if (mb < 1024)
        {
            return $"{mb:0.0} MB";
        }

        double gb = mb / 1024.0;
        return $"{gb:0.00} GB";
    }

    private void Raise([CallerMemberName] string? name = null)
    {
        // These values can change even when row identities do not (for example after
        // a retention, capacity or shortcut change). Compare the displayed values.
        object? value = name switch
        {
            nameof(IsEmpty) => IsEmpty,
            nameof(QueueIsEmpty) => QueueIsEmpty,
            nameof(EmptyStateText) => EmptyStateText,
            nameof(EmptyStateTitle) => EmptyStateTitle,
            nameof(CanResetEmptySearch) => CanResetEmptySearch,
            nameof(VisibleCount) => VisibleCount,
            nameof(ResultCountText) => ResultCountText,
            nameof(SearchHiddenCount) => SearchHiddenCount,
            nameof(SummaryText) => SummaryText,
            _ => null,
        };
        if (value is not null && name is not null)
        {
            if (_publishedValues.TryGetValue(name, out object? prior) && value.Equals(prior)) return;
            _publishedValues[name] = value;
        }
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>A date group with its heading, folder cards and tiles, for the grouped item control.</summary>
public sealed class GalleryGroupViewModel
{
    public GalleryGroupViewModel(string heading, IReadOnlyList<GalleryItemViewModel> items)
        : this(heading, items, [])
    {
    }

    public GalleryGroupViewModel(string heading, IReadOnlyList<GalleryItemViewModel> items,
        IReadOnlyList<GalleryFolderCardViewModel> folders)
    {
        Heading = heading;
        Items = items;
        Folders = folders;
    }

    public string Heading { get; }

    /// <summary>
    /// False when <see cref="Heading"/> only repeats the location header above the list (an opened folder or
    /// date), which already names it; the rows then start with the group's folder cards and captures.
    /// </summary>
    public bool ShowsHeading { get; init; } = true;

    /// <summary>
    /// True when <paramref name="heading"/> is the same text as <paramref name="location"/>, what the location
    /// header names (null while none is shown). A group with any other heading, such as one day's group under a
    /// wider location, keeps its heading row.
    /// </summary>
    internal static bool RepeatsLocation(string heading, string? location) =>
        location is not null && string.Equals(heading, location, StringComparison.Ordinal);

    public IReadOnlyList<GalleryItemViewModel> Items { get; }

    /// <summary>Folders shown above <see cref="Items"/>, in name order.</summary>
    public IReadOnlyList<GalleryFolderCardViewModel> Folders { get; }
}

public enum GalleryFilter { All, Images, Videos, Pinned }
