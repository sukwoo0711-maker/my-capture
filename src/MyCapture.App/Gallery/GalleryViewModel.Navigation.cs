using System.Collections.ObjectModel;
using MyCapture.Core.Queue;

namespace MyCapture.App.Gallery;

/// <summary>One step of the location shown above an opened folder or date, for example "라이브러리 › 제품리뷰".</summary>
public sealed record GalleryBreadcrumb(string Name, CaptureFolderScope Scope, bool IsCurrent)
{
    /// <summary>Every step except the current one opens its scope.</summary>
    public bool IsLink => !IsCurrent;
}

/// <summary>
/// Navigation pane, location header, status line and drag state of the library. Like a Windows
/// navigation view, the library root ("라이브러리"), the views (images, videos, kept), folders and
/// dates share one selection. The root, a folder or a date is a location: it shows its folders and
/// the captures filed directly in it. The image, video and kept views cover the whole library.
/// </summary>
public sealed partial class GalleryViewModel
{
    private IReadOnlyList<GalleryBreadcrumb> _breadcrumb = [];
    private bool _isAllItemsDropTarget;
    // Ordinary folder navigation keeps the current search. A jump to the clipboard
    // can cross both the search and the folder, so keep a reversible visit by ID.
    private sealed record ClipboardVisit(string Query, IReadOnlyList<Guid> Selection, Guid? Anchor, double Offset, bool Return);
    private sealed record NavigationLocation(CaptureFolderScope Scope, GalleryFilter Filter, string? Tag,
        ClipboardVisit? Visit = null);
    private readonly Stack<NavigationLocation> _backHistory = new();
    private readonly Stack<NavigationLocation> _forwardHistory = new();
    private NavigationLocation CurrentLocation => new(_scope, _filter, _selectedTag);

    public bool CanNavigateBack => _backHistory.Any(IsValidLocation);
    public bool CanNavigateForward => _forwardHistory.Any(IsValidLocation);
    public bool CanNavigateParent => !_scope.IsAll;

    private bool IsValidLocation(NavigationLocation location) =>
        location.Scope.FolderId is not { } id || _controller.Queue.FindFolder(id) is not null;

    private void ChangeLocation(NavigationLocation location, bool remember = true, bool force = false)
    {
        if (IsRefreshingFolderTree || !IsValidLocation(location)) return;
        if (!force && location == CurrentLocation && _revealedFolderId is null) return;
        if (remember && location != CurrentLocation)
        {
            _backHistory.Push(CurrentLocation);
            _forwardHistory.Clear();
        }
        _revealedFolderId = null;
        _scope = location.Scope;
        _filter = location.Filter;
        _selectedTag = location.Tag;
        if (location.Visit is { } visit && _searchQuery != visit.Query)
        {
            _searchQuery = visit.Query;
            PrepareSearch();
            Raise(nameof(SearchQuery));
        }
        Raise(nameof(Filter));
        Refresh();
        if (location.Visit is { } snapshot)
        {
            Selection.Restore(snapshot.Selection, snapshot.Anchor);
            PublishSelection();
        }
    }

    public bool NavigateBack() => NavigateBack(0);
    public bool NavigateForward() => NavigateForward(0);
    internal bool NavigateBack(double offset) => NavigateHistory(_backHistory, _forwardHistory, offset);
    internal bool NavigateForward(double offset) => NavigateHistory(_forwardHistory, _backHistory, offset);
    internal double? RestoredClipboardOffset { get; private set; }

    private NavigationLocation SnapshotVisit(double offset, bool returning) => CurrentLocation with
    {
        Visit = new(SearchQuery, Selection.SelectedIds, Selection.Anchor, offset, returning),
    };

    public bool CanReturnFromClipboard => _backHistory.TryPeek(out var entry)
        && entry.Visit is { Return: true } && IsValidLocation(entry);

    public bool CanLocateClipboard => !CanReturnFromClipboard && ClipboardRecord is not null;

    private CaptureRecord? ClipboardRecord => _clipboard is { } image && !_leaving.Contains(image.Id)
        && _controller.Find(image.Id) is { } record && MatchesClipboard(record) ? record : null;

    internal Guid? LocateClipboard(double offset)
    {
        if (IsRefreshingFolderTree || ClipboardRecord is not { } record) return null;
        _backHistory.Push(SnapshotVisit(offset, returning: true));
        _forwardHistory.Clear();
        if (Selection.IsVisible(record.Id))
            RefreshNavigation();
        else
        {
            var scope = record.FolderId is Guid id ? CaptureFolderScope.ForFolder(id) : CaptureFolderScope.All;
            _searchQuery = string.Empty;
            PrepareSearch();
            Raise(nameof(SearchQuery));
            // Even if this is already the right folder, removing a filter or a
            // search must rebuild the projection. Keep still-visible selections.
            ChangeLocation(new(scope, GalleryFilter.All, null), remember: false, force: true);
        }
        return record.Id;
    }

    /// <summary>
    /// Moves to where <paramref name="record"/> is listed. A search that hides it there is cleared, and the view left
    /// behind stays one step back with its search and position. False when the current view already lists it.
    /// </summary>
    internal bool Reveal(CaptureRecord record, double offset)
    {
        bool listed = ListsLocation(record);
        bool hidden = HasSearchQuery && !_controller.MatchesSearch(record, _preparedQuery);
        if (IsRefreshingFolderTree || (listed && !hidden)) return false;
        NavigationLocation target = listed ? CurrentLocation
            : new(record.FolderId is Guid id ? CaptureFolderScope.ForFolder(id) : CaptureFolderScope.All,
                GalleryFilter.All, null);
        if (!hidden)
        {
            ChangeLocation(target);
            return true;
        }
        _backHistory.Push(SnapshotVisit(offset, returning: false));
        _forwardHistory.Clear();
        _searchQuery = string.Empty;
        PrepareSearch();
        Raise(nameof(SearchQuery));
        ChangeLocation(target, remember: false, force: true);
        return true;
    }

    private bool NavigateHistory(Stack<NavigationLocation> source, Stack<NavigationLocation> destination, double offset)
    {
        RestoredClipboardOffset = null;
        if (IsRefreshingFolderTree) return false;
        while (source.TryPop(out NavigationLocation? location))
        {
            if (!IsValidLocation(location) || location == CurrentLocation) continue;
            RestoredClipboardOffset = location.Visit?.Offset;
            destination.Push(location.Visit is { } visit ? SnapshotVisit(offset, !visit.Return) : CurrentLocation);
            ChangeLocation(location, remember: false);
            return true;
        }
        RefreshNavigation();
        return false;
    }

    /// <summary>Alt+Up opens the parent as a new location; Back can return to the child.</summary>
    public bool NavigateParent()
    {
        if (IsRefreshingFolderTree || !CanNavigateParent) return false;
        CaptureFolderScope parent = _scope.FolderId is { } id
            && _controller.Queue.FindFolder(id)?.ParentId is { } parentId
            ? CaptureFolderScope.ForFolder(parentId) : CaptureFolderScope.All;
        var destination = new NavigationLocation(parent, GalleryFilter.All, null);
        ChangeLocation(destination);
        return true;
    }

    /// <summary>Root folders of every date, in the tree's name order. Subfolders hang off each node.</summary>
    public ObservableCollection<GalleryFolderNode> FolderRoots { get; } = [];

    /// <summary>
    /// Every capture in the library, like the other view counts. The root lists the captures
    /// outside folders and reaches the rest through its folder cards, so this is what it holds.
    /// Captures still leaving for the Recycle Bin no longer count.
    /// </summary>
    public int AllItemsCount => PresentCount;
    public int ImageCount => PresentRecords.Count(record => record.IsImage);
    public int VideoCount => PresentRecords.Count(record => record.IsVideo);
    public int KeptCount => PresentRecords.Count(record => record.IsManuallyPinned);

    public bool IsAllItemsView => _scope.IsAll && _filter == GalleryFilter.All && _selectedTag is null;
    public bool IsImagesView => _scope.IsAll && _filter == GalleryFilter.Images;
    public bool IsVideosView => _scope.IsAll && _filter == GalleryFilter.Videos;
    public bool IsKeptView => _scope.IsAll && _filter == GalleryFilter.Pinned;

    /// <summary>The current browsing scope, independent of selection and search results.</summary>
    public string BrowseScopeText => LocationHeading() ?? _selectedTag ?? UiText.Get(_filter switch
    {
        GalleryFilter.Images => "LibraryUx_NavImages",
        GalleryFilter.Videos => "LibraryUx_NavVideos",
        GalleryFilter.Pinned => "LibraryUx_NavKept",
        _ => "LibraryUx_NavAll",
    });

    public string AllItemsAccessibleName => NavName("LibraryUx_NavAll", AllItemsCount);
    public string ImagesAccessibleName => NavName("LibraryUx_NavImages", ImageCount);
    public string VideosAccessibleName => NavName("LibraryUx_NavVideos", VideoCount);
    public string KeptAccessibleName => NavName("LibraryUx_NavKept", KeptCount);

    /// <summary>Retention rule and folder storage, shown as the folder section's tooltip instead of body text.</summary>
    public string FolderSectionToolTip => UiText.Get("LibraryUx_FoldersHint") + Environment.NewLine + FolderStorageText;

    /// <summary>The location header is shown inside a folder or a date and offers the way back.</summary>
    public bool ShowLocationHeader => !_scope.IsAll;

    public IReadOnlyList<GalleryBreadcrumb> Breadcrumb => _breadcrumb;

    /// <summary>The save-here chip belongs to an opened folder only.</summary>
    public bool ShowSaveHere => HasFolderScope;

    /// <summary>True while new captures join the folder that is open.</summary>
    public bool SavesNewCapturesHere => _scope.FolderId is { } id && NewCaptureFolderId == id;

    public string SaveHereToolTip => _scope.FolderId is { } id && _controller.Queue.FindFolder(id) is not null
        ? UiText.Format(SavesNewCapturesHere ? "LibraryUx_SaveHereOn" : "LibraryUx_SaveHereOff",
            _controller.Queue.GetFolderDisplayPath(id))
        : string.Empty;

    /// <summary>
    /// A saved "keep after closing" folder still receives captures while another view is open;
    /// the status line names it because no folder header shows it then.
    /// </summary>
    public bool ShowNewCaptureDestination => NewCaptureFolderId is { } id && id != _scope.FolderId;

    /// <summary>
    /// "전체 71개 중 12개" only when a search, view or location hides part of the library. Captures
    /// inside the folder cards shown count as reachable, so the library root never reports one.
    /// </summary>
    public bool ShowResultCount => ReachableCount != PresentCount;

    /// <summary>
    /// True when the view would list <paramref name="record"/> without a search term: browsing,
    /// only where it is filed; a media or kept view, anywhere under the location.
    /// </summary>
    internal bool ListsLocation(CaptureRecord record)
    {
        if (_selectedTag is not null && !CaptureOrganization.SplitTags(record.Tags)
            .Contains(_selectedTag, StringComparer.OrdinalIgnoreCase)) return false;
        return _filter == GalleryFilter.All && _selectedTag is null
            ? GalleryController.IsDirectlyIn(record, _scope)
            : MatchesMediaFilter(record) && _controller.RecordsInView(_scope, browsing: false).Contains(record);
    }

    /// <summary>Highlights the library root while captures dragged over it would leave their folder.</summary>
    public bool IsAllItemsDropTarget
    {
        get => _isAllItemsDropTarget;
        internal set { if (_isAllItemsDropTarget != value) { _isAllItemsDropTarget = value; Raise(); } }
    }

    /// <summary>Shows the library root, or one of the image, video and kept views over the whole library.</summary>
    public void ShowView(GalleryFilter filter)
    {
        ChangeLocation(new(CaptureFolderScope.All, filter, null));
    }

    /// <summary>Opens a folder or date as a location, without a media view; those apply to the whole library.</summary>
    public void NavigateTo(CaptureFolderScope scope)
    {
        ChangeLocation(new(scope, GalleryFilter.All, null));
    }

    public void ClearSelection()
    {
        if (Selection.SelectedIds.Count == 0) return;
        Selection.Clear();
        PublishSelection();
    }

    /// <summary>Marks the folder cards a capture drag could move into, so they stand out while dragging.</summary>
    internal void BeginCaptureDrag(IReadOnlyCollection<Guid> captureIds)
    {
        CaptureQueue queue = _controller.Queue;
        Guid?[] sources = captureIds.Select(id => queue.Find(id)?.FolderId).ToArray();
        foreach (GalleryFolderCardViewModel card in _folderCards.Values)
            card.IsDropAvailable = sources.Any(source => source != card.FolderId);
    }

    internal void EndCaptureDrag()
    {
        foreach (GalleryFolderCardViewModel card in _folderCards.Values)
        {
            card.IsDropAvailable = false;
            card.IsDropTarget = false;
        }
        foreach (GalleryFolderNode node in Flatten(FolderNodes)) node.IsDropTarget = false;
        IsAllItemsDropTarget = false;
    }

    private static string NavName(string labelKey, int count) =>
        UiText.Format("LibraryUx_NavItemName", UiText.Get(labelKey), count);

    private IReadOnlyList<GalleryBreadcrumb> BuildBreadcrumb()
    {
        if (_scope.IsAll) return [];
        var steps = new List<GalleryBreadcrumb> { new(UiText.Get("LibraryUx_NavAll"), CaptureFolderScope.All, false) };
        if (_scope.FolderId is { } id)
        {
            IReadOnlyList<CaptureFolder> path = _controller.Queue.GetFolderPath(id);
            steps.AddRange(path.Select(folder => new GalleryBreadcrumb(folder.Name, CaptureFolderScope.ForFolder(folder.Id),
                folder.Id == id)));
        }
        else if (_scope.Date is { } date)
        {
            steps.Add(new GalleryBreadcrumb(date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                _scope, true));
        }
        return steps;
    }

    /// <summary>
    /// What the location header names, written the way a group heading writes a location: the steps after the
    /// library root joined like a folder path ("Root / Nested", or an opened date "2026-10-11"). Null while no
    /// location header is shown.
    /// </summary>
    private string? LocationHeading() =>
        ShowLocationHeader ? string.Join(" / ", BuildBreadcrumb().Skip(1).Select(step => step.Name)) : null;

    private void RefreshNavigation()
    {
        IReadOnlyList<GalleryBreadcrumb> breadcrumb = BuildBreadcrumb();
        if (!breadcrumb.SequenceEqual(_breadcrumb))
        {
            _breadcrumb = breadcrumb;
            Raise(nameof(Breadcrumb));
        }
        foreach (string name in NavigationProperties) Raise(name);
    }

    private static readonly string[] NavigationProperties =
    [
        nameof(AllItemsCount), nameof(ImageCount), nameof(VideoCount), nameof(KeptCount), nameof(BrowseScopeText),
        nameof(IsAllItemsView), nameof(IsImagesView), nameof(IsVideosView), nameof(IsKeptView),
        nameof(AllItemsAccessibleName), nameof(ImagesAccessibleName), nameof(VideosAccessibleName),
        nameof(KeptAccessibleName), nameof(FolderSectionToolTip), nameof(ShowLocationHeader), nameof(ShowSaveHere),
        nameof(SavesNewCapturesHere), nameof(SaveHereToolTip), nameof(ShowNewCaptureDestination), nameof(ShowResultCount),
        nameof(CanNavigateBack), nameof(CanNavigateForward), nameof(CanNavigateParent),
        nameof(CanLocateClipboard), nameof(CanReturnFromClipboard),
    ];
}
