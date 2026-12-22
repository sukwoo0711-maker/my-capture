using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using MyCapture.Core.Pin;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Display;

namespace MyCapture.App.Pinning;

// Keep the original physical rectangle separate from the drag anchor, which
// can be rebased as Windows changes the monitor DPI during the gesture.
internal readonly record struct PinDragOrigin(RectD Bounds, double Zoom, double Dpi);

internal sealed partial class PinWindow
{
    private (PinWindow Pin, PinDragOrigin Origin)[]? _dragFollowers;
    internal PinManager? GroupManager { get; set; }
    internal Guid? GroupId { get; set; }
    internal RectD GroupDesktop => _dragDesktop ?? DragDesktopForTest?.Invoke() ?? MonitorEnumerator.GetVirtualDesktopBounds();
    internal bool IsGroupDragging => _dragging || _native?.Window.IsDragging == true;
    internal RectD GroupWorkArea => ReadWorkArea(Handle);
    internal double GroupScale => _native?.Window.DpiScale ??
        (_handle == IntPtr.Zero ? _mermaidMonitorScale : VisualTreeHelper.GetDpi(this).DpiScaleX);

    internal RectD GroupBounds
    {
        get
        {
            if (_native is { } host) return host.Window.Bounds;
            if (_handle == IntPtr.Zero) return new RectD(Left, Top, Width, Height);
            (int left, int top, int right, int bottom) = PhysicalBounds;
            return new RectD(left, top, right - left, bottom - top);
        }
    }

    internal bool TryMoveGroup(double left, double top)
    {
        if (GroupId is null || GroupManager is not { } manager) return false;
        if (_dragFollowers is null && IsGroupDragging)
        {
            _dragFollowers = manager.GroupMembers(this)
                .Where(pin => pin != this && !pin.State.IsHidden)
                .Select(pin => (pin, new PinDragOrigin(pin.GroupBounds, pin.State.Zoom, pin.GroupScale)))
                .ToArray();
        }
        return manager.MoveGroup(this, left, top);
    }

    private void FinishGroupDrag(bool cancelled)
    {
        var followers = _dragFollowers;
        _dragFollowers = null;
        if (followers is null) return;
        if (!cancelled)
        {
            foreach (var (pin, origin) in followers)
                if (!pin.IsClosed && pin.GroupBounds != origin.Bounds) pin.PreferredPlacement = null;
            return;
        }
        // Reversing a clamped or snapped displacement can lose pixels, especially
        // after crossing monitors. Restore each member without snapping again.
        foreach (var (pin, origin) in followers)
        {
            if (!pin.IsClosed && !pin.State.IsHidden) pin.RestoreDragOrigin(origin);
        }
    }

    private void RestoreDragOrigin(PinDragOrigin origin)
    {
        if (_native is { } host)
        {
            host.Window.RestoreDragOrigin(origin);
            return;
        }
        bool zoomChanged = _state.Zoom != origin.Zoom || IsZoomMoving;
        if (zoomChanged)
        {
            StopZoomMotion();
            _state.SetZoom(origin.Zoom);
            Width = _state.WidthDip;
            Height = _state.HeightDip;
            BeginLiveZoom();
        }
        if (_handle != IntPtr.Zero) PhysicalWindowPositioner.MoveAndResize(_handle, origin.Bounds);
        else (Left, Top) = (origin.Bounds.Left, origin.Bounds.Top);
        if (zoomChanged) ShowZoomReadout(origin.Zoom);
    }

    internal void FinishGroupMotion()
    {
        if (_native is { } host) host.Window.FinishZoomMotion();
        else FinishZoomMotion();
    }

    // Deliberately bypass the user's drag handler. Followers neither snap nor
    // start another group drag, and never take activation from the leader.
    internal void PlaceInGroup(double x, double y)
    {
        if (_isClosed || _state.IsHidden) return;
        if (_native is { } host) host.Window.MoveInGroup(x, y);
        else if (_handle != IntPtr.Zero)
            PhysicalWindowPositioner.Move(_handle, new RectD(Math.Round(x), Math.Round(y), Width, Height));
        else (Left, Top) = (x, y);
    }

    internal void ResizeInGroup(double zoom)
    {
        if (_isClosed || _state.IsCollapsed || _state.IsHidden) return;
        zoom = Math.Clamp(zoom, _state.UserMinimumZoom, PinGeometry.MaxZoom);
        if (_native is { } host) host.Window.SetZoom(zoom);
        else
        {
            _state.SetZoom(zoom);
            Width = _state.WidthDip;
            Height = _state.HeightDip;
            if (_handle != IntPtr.Zero) BeginLiveZoom();
        }
    }

    private void RefreshGroupMenu(MenuItem menu)
    {
        menu.Items.Clear();
        menu.Visibility = Visibility.Collapsed;
        if (GroupManager is not { } manager || _isClosed) return;
        IReadOnlyList<PinWindow> members = manager.GroupMembers(this);
        PinWindow[] visible = members.Where(p => !p.State.IsHidden).ToArray();
        bool grouped = members.Count > 1;
        var candidates = manager.SnapshotOpenPinWindows()
            .Where(p => p != this && !p.State.IsHidden && !members.Contains(p))
            .Select(p => (Window: p, Grouped: manager.HasGroup(p)))
            .Where(p => !grouped || !p.Grouped).ToArray();
        if (!grouped && candidates.Length == 0) return;
        menu.Visibility = Visibility.Visible;
        menu.Header = grouped ? UiText.Format("Pin.Group.Count", members.Count) : UiText.Get("Pin.Group.Create");
        AutomationProperties.SetName(menu, (string)menu.Header);
        AutomationProperties.SetHelpText(menu, UiText.Get("Pin.Group.Help"));

        if (candidates.Length > 0)
        {
            var target = menu;
            if (grouped)
            {
                target = new MenuItem { Header = UiText.Get("Pin.Group.Add") };
                menu.Items.Add(target);
            }
            if (candidates.Count(other => !other.Grouped) > 1)
            {
                target.Items.Add(MenuItemFor(UiText.Get("Pin.Group.All"), (_, _) => manager.GroupVisiblePins(this)));
                target.Items.Add(new Separator());
            }
            int ordinal = 0;
            foreach ((PinWindow other, bool inGroup) in candidates)
            {
                Guid window = other.PracticeId;
                PinContent content = other.PinnedContent;
                string label = UiText.Format(inGroup ? "Pin.Group.Join" : "Pin.Group.Candidate",
                    ++ordinal, TrayMenuLayout.OpenPinLabel(content).Replace("_", "__", StringComparison.Ordinal));
                MenuItem choice = MenuItemFor(label, (_, _) => manager.GroupWith(this, window));
                // Use the same cue as the tray to disambiguate pins of the same dimensions.
                // Retaining an open menu must not keep a closed pin's bitmap alive.
                var weak = new WeakReference<PinWindow>(other);
                choice.MouseEnter += (_, _) =>
                {
                    if (weak.TryGetTarget(out PinWindow? found) && !found.IsClosed && found.IsShown)
                        found.PlayFindCue();
                };
                target.Items.Add(choice);
            }
        }
        if (!grouped) return;
        if (visible.Length > 1)
        {
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            AddLayout(PinGroupLayout.Row);
            AddLayout(PinGroupLayout.Column);
            AddLayout(PinGroupLayout.Grid);
            AddLayout(PinGroupLayout.SpaceAcross, visible.Length >= 3);
            AddLayout(PinGroupLayout.SpaceDown, visible.Length >= 3);
            menu.Items.Add(new Separator());
            bool canResize = !visible.Any(member => member.State.IsCollapsed);
            AddLayout(PinGroupLayout.SameWidth, canResize);
            AddLayout(PinGroupLayout.SameHeight, canResize);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        if (members.Count > 2)
            menu.Items.Add(MenuItemFor(UiText.Get("Pin.Group.Leave"), (_, _) => manager.Ungroup(this, all: false)));
        menu.Items.Add(MenuItemFor(UiText.Get("Pin.Group.Ungroup"), (_, _) => manager.Ungroup(this, all: true)));

        void AddLayout(PinGroupLayout layout, bool enabled = true)
        {
            MenuItem item = MenuItemFor(layout switch
            {
                PinGroupLayout.Row => UiText.Get("Pin.Group.Row"),
                PinGroupLayout.Column => UiText.Get("Pin.Group.Column"),
                PinGroupLayout.Grid => UiText.Get("Pin.Group.Grid"),
                PinGroupLayout.SpaceAcross => UiText.Get("Pin.Group.SpaceAcross"),
                PinGroupLayout.SpaceDown => UiText.Get("Pin.Group.SpaceDown"),
                PinGroupLayout.SameWidth => UiText.Get("Pin.Group.SameWidth"),
                PinGroupLayout.SameHeight => UiText.Get("Pin.Group.SameHeight"),
                _ => throw new ArgumentOutOfRangeException(nameof(layout))
            }, (_, _) => manager.LayoutGroup(this, layout));
            item.IsEnabled = enabled;
            menu.Items.Add(item);
        }
    }
}
