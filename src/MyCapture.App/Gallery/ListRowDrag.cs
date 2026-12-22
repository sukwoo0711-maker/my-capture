using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MyCapture.App.Themes;

namespace MyCapture.App.Gallery;

/// <summary>
/// Dragging a row of an order list, the way Windows reorders a list: past the system drag distance the
/// row lifts and follows the pointer, its place stays open, the rows it passes slide aside to open the place
/// it would land in, and on release it settles there. Esc puts it back. While the row moves only render
/// transforms change; the list itself is reordered once, on release.
/// </summary>
internal sealed class ListRowDrag
{
    /// <summary>The band at the top and bottom of the list in which a dragged row scrolls the list.</summary>
    internal const double AutoScrollBand = 20;

    internal static readonly TimeSpan AutoScrollInterval = TimeSpan.FromMilliseconds(50);

    // The row a slide was last set for; a container recycled for another row starts in place instead of sliding.
    private static readonly DependencyProperty ShiftedRowProperty =
        DependencyProperty.RegisterAttached("ShiftedRow", typeof(object), typeof(ListRowDrag));

    private readonly ListBox _list;
    private readonly Func<int, int, bool> _move;
    private Window? _window;
    private object? _pressRow;
    private Point _pressPoint;
    private RowDrag? _drag;
    private DispatcherTimer? _autoScroll;
    private bool _releasingCapture;

    /// <param name="list">The list whose rows are dragged; it is reordered only through <paramref name="move"/>.</param>
    /// <param name="move">Moves the row at one place to another; false leaves the list as it was.</param>
    internal ListRowDrag(ListBox list, Func<int, int, bool> move)
    {
        _list = list;
        _move = move;
        list.PreviewMouseLeftButtonDown += OnMouseDown;
        list.PreviewMouseMove += OnMouseMove;
        list.PreviewMouseLeftButtonUp += OnMouseUp;
        list.LostMouseCapture += OnLostCapture;
    }

    /// <summary>False while the rows must stay where they are, such as during a save.</summary>
    internal Func<bool> CanDrag { get; init; } = static () => true;

    /// <summary>The dragged row now hovers at another place: where it started, where it was over and where it is over.</summary>
    internal Action<int, int, int>? TargetChanged { get; init; }

    /// <summary>The row went back to its place, so what <see cref="TargetChanged"/> showed no longer holds.</summary>
    internal Action? PutBack { get; init; }

    private sealed class RowDrag(object row, int from, double slot, double grab, Panel host, ScrollViewer? scroller)
    {
        internal object Row { get; } = row;
        internal int From { get; } = from;
        internal int Target { get; set; } = from;
        internal double Slot { get; } = slot;
        // Where in the row the pointer took hold of it.
        internal double Grab { get; } = grab;
        internal Panel Host { get; } = host;
        internal ScrollViewer? Scroller { get; } = scroller;
        internal Point Pointer { get; set; }
        internal double Top { get; set; }
        internal GalleryContactSheetDragAdorner? Lifted { get; set; }
        internal AdornerLayer? Layer { get; set; }
        // The shown rows' places as laid out, refreshed only when the list scrolls: position, top, height.
        internal List<(int Position, double Top, double Height)> Slots { get; } = new(32);
    }

    internal bool IsDragging => _drag is not null;

    /// <summary>The place the dragged row would drop into, or -1 when no row is dragged.</summary>
    internal int Target => _drag?.Target ?? -1;

    internal GalleryContactSheetDragAdorner? Lifted => _drag?.Lifted;

    internal bool AutoScrolling => _autoScroll?.IsEnabled == true;

    /// <summary>Whether a press has moved far enough to become a drag (the Windows drag distance).</summary>
    internal static bool PassesThreshold(Vector moved) =>
        Math.Abs(moved.X) >= SystemParameters.MinimumHorizontalDragDistance
        || Math.Abs(moved.Y) >= SystemParameters.MinimumVerticalDragDistance;

    /// <summary>How far the row at <paramref name="position"/> slides while the row from <paramref name="from"/> hovers at <paramref name="target"/>.</summary>
    internal static double ShiftFor(int position, int from, int target, double slot) =>
        from < target && position > from && position <= target ? -slot
        : target < from && position >= target && position < from ? slot
        : 0;

    /// <summary>-1 to scroll up, 1 to scroll down, 0 to stay, for a pointer at <paramref name="y"/> in a list <paramref name="height"/> tall.</summary>
    internal static int AutoScrollDirection(double y, double height) =>
        y < AutoScrollBand ? -1 : y > height - AutoScrollBand ? 1 : 0;

    /// <summary>The slide the row's container has (or is sliding to).</summary>
    internal double ShiftOf(object row) =>
        _list.ItemContainerGenerator.ContainerFromItem(row) is ListBoxItem { RenderTransform: TranslateTransform shift } ? shift.Y : 0;

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        _pressRow = null;
        if (_drag is not null || !CanDrag() || e.OriginalSource is not DependencyObject source) return;
        // A check box in the row keeps its own click; only the rest of the row picks the row up.
        for (DependencyObject? node = source; node is not null && node != _list; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ToggleButton) return;
            if (node is ListBoxItem { DataContext: { } row })
            {
                _pressRow = row;
                _pressPoint = e.GetPosition(_list);
                return;
            }
        }
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        Point point = e.GetPosition(_list);
        if (_drag is null)
        {
            if (_pressRow is null || !PassesThreshold(point - _pressPoint)) return;
            object row = _pressRow;
            _pressRow = null;
            if (!Begin(row, _pressPoint)) return;
            _list.CaptureMouse();
        }
        Update(point);
        e.Handled = true;
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        _pressRow = null;
        if (_drag is not null) End(commit: true);
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        // Esc puts the row back; it does not reach the window's Cancel button.
        if (e.Key != Key.Escape || _drag is null) return;
        End(commit: false);
        e.Handled = true;
    }

    private void OnLostCapture(object sender, MouseEventArgs e)
    {
        // Another window took the mouse (Alt+Tab, a dialog): the row goes back.
        if (!_releasingCapture && _drag is not null) End(commit: false);
    }

    /// <summary>Lifts <paramref name="row"/>, pressed at <paramref name="press"/> (list coordinates).</summary>
    internal bool Begin(object row, Point press)
    {
        if (_drag is not null || !CanDrag()) return false;
        int from = _list.Items.IndexOf(row);
        if (from < 0 || _list.ItemContainerGenerator.ContainerFromItem(row) is not ListBoxItem { IsVisible: true } container
            || FindItemsHost(_list) is not { } host)
            return false;
        // A row still settling from the last drop lands now, so the picture and the places are final.
        foreach (ListBoxItem shown in ShownContainers(host))
        {
            Slide(shown, 0, animate: false);
            shown.ClearValue(UIElement.OpacityProperty);
            shown.ClearValue(ShiftedRowProperty);
        }
        _list.UpdateLayout();
        double top = LayoutTop(container);
        var drag = new RowDrag(row, from, container.ActualHeight, press.Y - top, host, FindScrollViewer(_list))
        {
            Pointer = press, Top = top,
        };
        if (AdornerLayer.GetAdornerLayer(_list) is { } layer)
        {
            Point left = container.TranslatePoint(new Point(), _list);
            drag.Lifted = new GalleryContactSheetDragAdorner(_list, row,
                new Rect(left.X, top, container.ActualWidth, container.ActualHeight));
            drag.Layer = layer;
            layer.Add(drag.Lifted);
            drag.Lifted.Lift();
        }
        _drag = drag;
        RefreshSlots(drag);
        ApplyShifts(drag, animate: false);
        if (drag.Scroller is not null) drag.Scroller.ScrollChanged += OnDragScrollChanged;
        _window = Window.GetWindow(_list);
        if (_window is not null) _window.PreviewKeyDown += OnKeyDown;
        return true;
    }

    /// <summary>Moves the lifted row with a pointer at <paramref name="point"/> (list coordinates).</summary>
    internal void Update(Point point)
    {
        if (_drag is not { } drag) return;
        drag.Pointer = point;
        MoveLifted(drag);
        if (AutoScrollDirection(point.Y, _list.ActualHeight) == 0) _autoScroll?.Stop();
        else
        {
            _autoScroll ??= new DispatcherTimer(AutoScrollInterval, DispatcherPriority.Input, (_, _) => AutoScrollStep(), _list.Dispatcher);
            if (!_autoScroll.IsEnabled) _autoScroll.Start();
        }
    }

    /// <summary>One step of the scroll a row held near the top or bottom of the list keeps up.</summary>
    /// <returns>Whether the list scrolled.</returns>
    internal bool AutoScrollStep()
    {
        if (_drag is not { Scroller: { } scroller } drag) { _autoScroll?.Stop(); return false; }
        int direction = AutoScrollDirection(drag.Pointer.Y, _list.ActualHeight);
        if (direction == 0) { _autoScroll?.Stop(); return false; }
        double before = scroller.VerticalOffset;
        if (direction < 0) scroller.LineUp(); else scroller.LineDown();
        _list.UpdateLayout();
        // Rows came into view or left it: take their places again and keep the pointer's row under it.
        RefreshSlots(drag);
        ApplyShifts(drag, animate: true);
        MoveLifted(drag);
        return scroller.VerticalOffset != before;
    }

    private void OnDragScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_drag is not { } drag || e.VerticalChange == 0 && e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0) return;
        RefreshSlots(drag);
        ApplyShifts(drag, animate: true);
        MoveLifted(drag);
    }

    private void MoveLifted(RowDrag drag)
    {
        // The lifted row stays over the list: half of it may pass either edge, which is where the list scrolls.
        double low = -drag.Slot / 2, high = Math.Max(low, _list.ActualHeight - drag.Slot / 2);
        drag.Top = Math.Clamp(drag.Pointer.Y - drag.Grab, low, high);
        if (drag.Lifted is not null) drag.Lifted.Top = drag.Top;
        int target = SlotAt(drag, drag.Top + drag.Slot / 2);
        if (target < 0 || target == drag.Target) return;
        int previous = drag.Target;
        drag.Target = target;
        ApplyShifts(drag, animate: true);
        TargetChanged?.Invoke(drag.From, previous, target);
    }

    /// <summary>The place whose laid-out slot holds <paramref name="y"/>, or the nearest shown place.</summary>
    private static int SlotAt(RowDrag drag, double y)
    {
        int nearest = -1;
        double nearestDistance = double.PositiveInfinity;
        foreach ((int position, double top, double height) in drag.Slots)
        {
            if (y >= top && y < top + height) return position;
            double distance = y < top ? top - y : y - (top + height);
            if (distance < nearestDistance) { nearestDistance = distance; nearest = position; }
        }
        return nearest;
    }

    private void RefreshSlots(RowDrag drag)
    {
        drag.Slots.Clear();
        foreach (ListBoxItem container in ShownContainers(drag.Host))
        {
            int position = _list.ItemContainerGenerator.IndexFromContainer(container);
            if (position >= 0 && container.IsVisible) drag.Slots.Add((position, LayoutTop(container), container.ActualHeight));
        }
    }

    /// <summary>Slides every shown row to where it goes while the dragged row hovers at its target.</summary>
    private void ApplyShifts(RowDrag drag, bool animate)
    {
        foreach (ListBoxItem container in ShownContainers(drag.Host))
        {
            object? row = container.DataContext;
            if (ReferenceEquals(row, drag.Row))
            {
                // Its place stays open; the lifted copy is what moves.
                container.Opacity = 0;
                Slide(container, 0, animate: false);
                container.SetValue(ShiftedRowProperty, row);
                continue;
            }
            container.ClearValue(UIElement.OpacityProperty);
            bool sameRow = ReferenceEquals(container.GetValue(ShiftedRowProperty), row);
            container.SetValue(ShiftedRowProperty, row);
            int position = _list.ItemContainerGenerator.IndexFromContainer(container);
            Slide(container, position < 0 ? 0 : ShiftFor(position, drag.From, drag.Target, drag.Slot), animate && sameRow);
        }
    }

    /// <summary>Drops the dragged row at its target, or with <paramref name="commit"/> false puts it back.</summary>
    internal void End(bool commit)
    {
        if (_drag is not { } drag) return;
        double droppedTop = drag.Top;
        Drop();
        int target = commit ? drag.Target : drag.From;
        foreach (ListBoxItem container in ShownContainers(drag.Host))
        {
            container.ClearValue(UIElement.OpacityProperty);
            container.ClearValue(ShiftedRowProperty);
            if (ReferenceEquals(container.DataContext, drag.Row)) continue;
            // A drop reorders the list to what the slid rows already show; put back, they slide home.
            Slide(container, 0, animate: !commit);
        }
        if (target == drag.From || !_move(drag.From, target)) PutBack?.Invoke();
        _list.UpdateLayout();
        // The row settles from where it was let go into its place.
        if (_list.ItemContainerGenerator.ContainerFromItem(drag.Row) is ListBoxItem { IsVisible: true } settled)
        {
            Slide(settled, droppedTop - LayoutTop(settled), animate: false);
            Slide(settled, 0, animate: true);
        }
    }

    /// <summary>Ends the gesture's own state: the lifted copy, the mouse capture, the scroll timer.</summary>
    internal void Drop()
    {
        _pressRow = null;
        _autoScroll?.Stop();
        if (_drag is not { } drag) return;
        _drag = null;
        if (_window is not null) _window.PreviewKeyDown -= OnKeyDown;
        _window = null;
        if (drag.Scroller is not null) drag.Scroller.ScrollChanged -= OnDragScrollChanged;
        if (drag.Lifted is not null) drag.Layer?.Remove(drag.Lifted);
        if (_list.IsMouseCaptured)
        {
            _releasingCapture = true;
            try { _list.ReleaseMouseCapture(); }
            finally { _releasingCapture = false; }
        }
    }

    /// <summary>Slides a row container to <paramref name="y"/> over the Normal token, or puts it there.</summary>
    private static void Slide(ListBoxItem container, double y, bool animate)
    {
        if (container.RenderTransform is not TranslateTransform shift || shift.IsFrozen)
        {
            if (y == 0 && !animate) return;
            shift = new TranslateTransform();
            container.RenderTransform = shift;
        }
        FluidMotion.Animate(shift, TranslateTransform.YProperty, y, animate, FluidMotion.NormalDuration);
    }

    /// <summary>The top of a container's laid-out slot in list coordinates, leaving out its slide.</summary>
    private double LayoutTop(ListBoxItem container) =>
        container.TranslatePoint(new Point(), _list).Y - ((container.RenderTransform as TranslateTransform)?.Y ?? 0);

    private static IEnumerable<ListBoxItem> ShownContainers(Panel host)
    {
        UIElementCollection children = host.Children;
        for (int index = 0; index < children.Count; index++)
            if (children[index] is ListBoxItem container) yield return container;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject parent)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, index);
            if (child is ScrollViewer viewer) return viewer;
            if (FindScrollViewer(child) is { } nested) return nested;
        }
        return null;
    }

    private static Panel? FindItemsHost(DependencyObject parent)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, index);
            if (child is Panel { IsItemsHost: true } host) return host;
            if (FindItemsHost(child) is { } nested) return nested;
        }
        return null;
    }
}
