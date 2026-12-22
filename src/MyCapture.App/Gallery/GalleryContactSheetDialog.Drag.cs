using System.Windows;

namespace MyCapture.App.Gallery;

/// <summary>Dragging a row of the PDF order list (<see cref="ListRowDrag"/>); its number follows the place it hovers at.</summary>
internal sealed partial class GalleryContactSheetDialog
{
    internal const double AutoScrollBand = ListRowDrag.AutoScrollBand;

    private readonly ListRowDrag _rowDrag;

    internal bool IsDraggingRow => _rowDrag.IsDragging;

    internal int DragTarget => _rowDrag.Target;

    internal GalleryContactSheetDragAdorner? LiftedRow => _rowDrag.Lifted;

    internal bool AutoScrolling => _rowDrag.AutoScrolling;

    internal static bool PassesDragThreshold(Vector moved) => ListRowDrag.PassesThreshold(moved);

    internal static double ShiftFor(int position, int from, int target, double slot) => ListRowDrag.ShiftFor(position, from, target, slot);

    internal static int AutoScrollDirection(double y, double height) => ListRowDrag.AutoScrollDirection(y, height);

    internal double RowShift(GalleryContactSheetOrderRow row) => _rowDrag.ShiftOf(row);

    internal bool BeginRowDrag(GalleryContactSheetOrderRow row, Point press) => _rowDrag.Begin(row, press);

    internal void UpdateRowDrag(Point point) => _rowDrag.Update(point);

    internal bool AutoScrollStep() => _rowDrag.AutoScrollStep();

    internal void EndRowDrag(bool commit) => _rowDrag.End(commit);

    /// <summary>Numbers the rows between the old and new targets as they would be after the drop.</summary>
    private void RenumberDrag(int from, int previous, int target)
    {
        int low = Math.Min(from, Math.Min(previous, target));
        int high = Math.Max(from, Math.Max(previous, target));
        int number = 0;
        for (int position = 0; position < low; position++)
            if (_rows[position].IsIncluded) number++;
        for (int position = low; position <= high; position++)
        {
            GalleryContactSheetOrderRow row = RowAt(position, from, target);
            row.SetPlace(position + 1, row.IsIncluded ? ++number : 0);
        }
    }

    /// <summary>The row at <paramref name="position"/> once the row from <paramref name="from"/> is placed at <paramref name="target"/>.</summary>
    private GalleryContactSheetOrderRow RowAt(int position, int from, int target)
    {
        if (position == target) return _rows[from];
        if (from < target && position >= from && position < target) return _rows[position + 1];
        if (target < from && position > target && position <= from) return _rows[position - 1];
        return _rows[position];
    }
}
