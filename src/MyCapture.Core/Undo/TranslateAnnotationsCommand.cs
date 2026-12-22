using MyCapture.Core.Annotations;

namespace MyCapture.Core.Undo;

/// <summary>Translates a selection as one step without scaling its point geometry.</summary>
public sealed class TranslateAnnotationsCommand : IUndoableCommand
{
    private readonly AnnotationItem[] _items;
    private double _dx;
    private double _dy;
    private readonly bool _nudge;

    public TranslateAnnotationsCommand(IEnumerable<AnnotationItem> items, double dx, double dy, bool nudge = false)
    {
        _nudge = nudge;
        ArgumentNullException.ThrowIfNull(items);
        _items = items.Distinct().ToArray();
        _dx = dx;
        _dy = dy;
    }

    public string Description => UiText.Get("EditorSelection_Move");
    public IEnumerable<string> ReferencedImageAssets => _items.SelectMany(AnnotationCommandAssets.For);
    public void Execute() => Translate(_dx, _dy);
    public void Undo() => Translate(-_dx, -_dy);

    // UndoStack owns the merge window and resets it at save points and undo/redo.
    public bool TryMergeWith(IUndoableCommand next)
    {
        if (!_nudge || next is not TranslateAnnotationsCommand { _nudge: true } other
            || !_items.SequenceEqual(other._items)) return false;
        _dx += other._dx;
        _dy += other._dy;
        return true;
    }

    private void Translate(double dx, double dy)
    {
        foreach (AnnotationItem item in _items) item.Translate(dx, dy);
    }
}
