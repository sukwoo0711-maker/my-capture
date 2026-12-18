namespace MyCapture.App.Gallery;

/// <summary>Selection follows the filtered display order, independently of realized rows.</summary>
public sealed class GallerySelection
{
    private readonly HashSet<Guid> _selected = [];
    private readonly HashSet<Guid> _visibleIds = [];
    private Guid? _anchor;
    private IReadOnlyList<Guid> _visible = [];
    private bool _hasDuplicateVisibleIds;
    public IReadOnlyList<Guid> SelectedIds => EnumerateSelectedIds().ToArray();
    // All mutation paths keep _selected within _visibleIds. Normal gallery rows have
    // unique ids; retain the old display-list count even for a duplicate input list.
    internal int Count => _hasDuplicateVisibleIds ? _visible.Count(_selected.Contains) : _selected.Count;
    internal Guid? SingleSelectedId
    {
        get
        {
            if (Count != 1) return null;
            foreach (Guid id in _selected) return id;
            return null;
        }
    }
    internal IEnumerable<Guid> EnumerateSelectedIds() => _visible.Where(_selected.Contains);
    public Guid? Anchor => _anchor;
    public bool Contains(Guid id) => _selected.Contains(id);
    internal bool IsVisible(Guid id) => _visibleIds.Contains(id);

    internal void Restore(IReadOnlyList<Guid> ids, Guid? anchor)
    {
        _selected.Clear();
        _selected.UnionWith(ids.Where(_visibleIds.Contains));
        _anchor = anchor is Guid id && _visibleIds.Contains(id) ? id : null;
    }

    public void SetVisible(IEnumerable<Guid> ids)
    {
        _visible = ids.ToArray();
        _visibleIds.Clear();
        _visibleIds.UnionWith(_visible);
        _hasDuplicateVisibleIds = _visibleIds.Count != _visible.Count;
        _selected.IntersectWith(_visibleIds);
        if (_anchor is Guid anchor && !_visibleIds.Contains(anchor)) _anchor = null;
    }

    public void Select(Guid id, bool control = false, bool shift = false)
    {
        int end = IndexOf(id);
        if (end < 0) return;
        int start = _anchor is Guid anchor ? IndexOf(anchor) : -1;
        if (shift && start >= 0)
        {
            if (!control) _selected.Clear();
            for (int i = Math.Min(start, end); i <= Math.Max(start, end); i++) _selected.Add(_visible[i]);
            return;
        }
        if (!control) _selected.Clear();
        if (!control || !_selected.Remove(id)) _selected.Add(id);
        _anchor = id;
    }

    public void Clear()
    {
        _selected.Clear();
        _anchor = null;
    }

    public void SelectGroup(IEnumerable<Guid> ids, bool control, bool toggle = false)
    {
        Guid[] group = ids.Where(_visibleIds.Contains).Distinct().ToArray();
        if (group.Length == 0) return;
        bool remove = (control || toggle) && group.All(_selected.Contains);
        if (!control && !toggle) _selected.Clear();
        foreach (Guid id in group) { if (remove) _selected.Remove(id); else _selected.Add(id); }
        _anchor = group[0];
    }

    private int IndexOf(Guid id)
    {
        for (int i = 0; i < _visible.Count; i++) if (_visible[i] == id) return i;
        return -1;
    }
}
