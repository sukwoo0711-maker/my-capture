using MyCapture.Core.Primitives;

namespace MyCapture.App.Capture;

/// <summary>All edges are physical pixels in the virtual desktop. Display scaling only affects hit testing.</summary>
internal sealed class BatchRegions(RectD desktop, bool single)
{
    private readonly List<RectD> _areas = [];
    private readonly List<RectD[]> _history = new();
    private PointD _origin;
    private int _hit = -1;
    private RectD _base;
    private bool _resize;

    internal IReadOnlyList<RectD> Areas => _areas;
    internal RectD? Preview { get; private set; }
    internal int Selected { get; private set; } = -1;
    internal int DragIndex => _hit;
    internal long Pixels => _areas.Sum(r => (long)r.Width * (long)r.Height);

    internal void Begin(PointD p, double grip, bool createInside)
    {
        _origin = p;
        _hit = createInside ? -1 : _areas.FindLastIndex(r => r.Inflate(grip).Contains(p));
        if (_hit >= 0)
        {
            Selected = _hit;
            _base = _areas[_hit];
            _resize = Math.Abs(_base.Right - p.X) <= grip && Math.Abs(_base.Bottom - p.Y) <= grip;
        }
        Update(p);
    }

    internal void Update(PointD p)
    {
        if (_hit < 0 || _resize)
            Preview = RectD.FromCorners(_hit < 0 ? _origin : _base.TopLeft, p).Normalized().ToPixelBounds().ClampTo(desktop);
        else
            Preview = _base with
            {
                X = Math.Clamp(_base.X + Math.Round(p.X - _origin.X), desktop.Left, desktop.Right - _base.Width),
                Y = Math.Clamp(_base.Y + Math.Round(p.Y - _origin.Y), desktop.Top, desktop.Bottom - _base.Height)
            };
    }

    internal void End(bool cancel = false)
    {
        var rect = Preview;
        int hit = _hit;
        _hit = -1;
        Preview = null;
        if (cancel || rect is not { Width: >= 3, Height: >= 3 } r || hit >= 0 && r == _base) return;
        if (hit < 0 && !single && _areas.Count >= 50) return;
        Remember();
        if (hit >= 0) _areas[hit] = r;
        else
        {
            if (single) _areas.Clear();
            _areas.Add(r);
            Selected = _areas.Count - 1;
        }
    }

    internal void Deselect() => Selected = -1;

    internal void Delete()
    {
        if (Selected < 0) return;
        Remember();
        _areas.RemoveAt(Selected);
        Selected = Math.Min(Selected, _areas.Count - 1);
    }

    internal void Undo()
    {
        if (_history.Count == 0) return;
        _areas.Clear();
        _areas.AddRange(_history[^1]);
        _history.RemoveAt(_history.Count - 1);
        Selected = _areas.Count - 1;
    }

    private void Remember()
    {
        if (_history.Count == 64) _history.RemoveAt(0);
        _history.Add(_areas.ToArray());
    }
}
