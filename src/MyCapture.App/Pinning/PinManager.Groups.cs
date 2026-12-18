using MyCapture.Core.Pin;
using MyCapture.Core.Primitives;

namespace MyCapture.App.Pinning;

internal enum PinGroupLayout { Row, Column, SpaceAcross, SpaceDown, SameWidth, SameHeight }

internal sealed partial class PinManager
{
    private bool Available(PinWindow pin) => !pin.IsClosed && !pin.State.IsHidden && _pins.Contains(pin);

    internal IReadOnlyList<PinWindow> GroupMembers(PinWindow pin) =>
        pin.GroupId is Guid id ? _pins.Where(p => !p.IsClosed && p.GroupId == id).ToArray() : [];

    internal bool HasGroup(PinWindow pin) => pin.GroupId is Guid id &&
        _pins.Any(p => p != pin && !p.IsClosed && p.GroupId == id);

    // A single pin can join an existing group. Two established groups are never
    // combined as a side effect of picking one of their members.
    internal void GroupWith(PinWindow pin, Guid otherWindowId)
    {
        PinWindow? other = _pins.Find(p => p.PracticeId == otherWindowId);
        if (!Available(pin) || other is null || !Available(other) || pin == other) return;
        bool currentGroup = HasGroup(pin), otherGroup = HasGroup(other);
        if (currentGroup && otherGroup) return;
        // Do not revive a former two-pin group when its remaining member joins a new one.
        Guid group = currentGroup ? pin.GroupId!.Value : otherGroup ? other.GroupId!.Value : Guid.NewGuid();
        pin.GroupId = other.GroupId = group;
        if (other.IsShown) other.PlayFindCue();
        NotifyOpenPinsChanged();
    }

    internal void GroupVisiblePins(PinWindow pin)
    {
        if (!Available(pin)) return;
        PinWindow[] others = _pins.Where(p => !p.IsClosed && !p.State.IsHidden && p != pin
            && !HasGroup(p)).ToArray();
        if (others.Length == 0) return;
        Guid id = HasGroup(pin) ? pin.GroupId!.Value : Guid.NewGuid();
        pin.GroupId = id;
        foreach (PinWindow other in others) other.GroupId = id;
        NotifyOpenPinsChanged();
    }

    internal void Ungroup(PinWindow pin, bool all)
    {
        if (!Available(pin) || pin.GroupId is null) return;
        IReadOnlyList<PinWindow> members = GroupMembers(pin);
        if (all || members.Count <= 2)
            foreach (PinWindow member in members) member.GroupId = null;
        else pin.GroupId = null;
        NotifyOpenPinsChanged();
    }

    // Both hosts supply the proposed physical origin after snapping. Constrain
    // one shared displacement so a member hitting an edge cannot stretch the group.
    internal bool MoveGroup(PinWindow pin, double left, double top)
    {
        if (pin.GroupId is not Guid id || !Available(pin)) return false;
        RectD start = pin.GroupBounds, desktop = pin.GroupDesktop;
        double dx = Math.Round(left - start.Left), dy = Math.Round(top - start.Top);
        int count = 0;
        foreach (PinWindow member in _pins)
        {
            if (member.GroupId != id || member.IsClosed || member.State.IsHidden) continue;
            RectD bounds = member.GroupBounds;
            (double x, double y) = KeepVisible(member, bounds, bounds.Left + dx, bounds.Top + dy, desktop);
            dx = Limit(dx, x - bounds.Left);
            dy = Limit(dy, y - bounds.Top);
            count++;
        }
        if (count < 2) return false;
        if (dx != 0 || dy != 0)
        {
            foreach (PinWindow member in _pins)
            {
                if (member.GroupId != id || member.IsClosed || member.State.IsHidden) continue;
                RectD bounds = member.GroupBounds;
                member.PlaceInGroup(bounds.Left + dx, bounds.Top + dy);
            }
        }
        // The ordinary gesture-end/key handler notifies the session once.
        return true;

        static double Limit(double requested, double allowed) => requested >= 0
            ? Math.Clamp(Math.Floor(allowed), 0, requested)
            : Math.Clamp(Math.Ceiling(allowed), requested, 0);
    }

    private static (double X, double Y) KeepVisible(PinWindow member, RectD bounds, double x, double y, RectD desktop) =>
        PinGeometry.KeepGrabbable(x, y, bounds.Width, bounds.Height, desktop.Left, desktop.Top,
            desktop.Width, desktop.Height, PinWindow.GrabMarginDip * member.GroupScale);

    internal void LayoutGroup(PinWindow pin, PinGroupLayout layout)
    {
        if (!Available(pin)) return;
        PinWindow[] members = GroupMembers(pin).Where(p => !p.State.IsHidden).ToArray();
        if (members.Length < 2) return;
        foreach (PinWindow member in members) member.FinishGroupMotion();
        RectD desktop = pin.GroupDesktop;
        if (layout is PinGroupLayout.SameWidth or PinGroupLayout.SameHeight)
        {
            if (members.Any(p => p.State.IsCollapsed)) return;
            bool width = layout == PinGroupLayout.SameWidth;
            double size = width ? pin.GroupBounds.Width : pin.GroupBounds.Height;
            foreach (PinWindow other in members)
            {
                if (other == pin) continue;
                double natural = width ? other.State.ImageWidthDip : other.State.ImageHeightDip;
                other.ResizeInGroup(size / (natural * other.GroupScale));
                RectD bounds = other.GroupBounds;
                (double x, double y) = KeepVisible(other, bounds, bounds.Left, bounds.Top, desktop);
                other.PlaceInGroup(x, y);
            }
        }
        else
        {
            bool across = layout is PinGroupLayout.Row or PinGroupLayout.SpaceAcross;
            bool spacing = layout is PinGroupLayout.SpaceAcross or PinGroupLayout.SpaceDown;
            if (spacing && members.Length < 3) return;
            var boxes = members.Select(p => (Pin: p, Bounds: p.GroupBounds))
                .OrderBy(b => across ? b.Bounds.Left : b.Bounds.Top).ToArray();
            double extent = boxes.Sum(b => across ? b.Bounds.Width : b.Bounds.Height);
            double first = across ? boxes[0].Bounds.Left : boxes[0].Bounds.Top;
            double last = boxes.Max(b => across ? b.Bounds.Right : b.Bounds.Bottom);
            double edge = boxes.Min(b => across ? b.Bounds.Top : b.Bounds.Left);
            double gap = spacing && last - first >= extent
                ? (last - first - extent) / (boxes.Length - 1) : Math.Round(12 * pin.GroupScale);
            // Prefer to fit the complete row or column before resorting to the regular grab margin.
            double end = across ? desktop.Right : desktop.Bottom;
            double start = across ? desktop.Left : desktop.Top;
            int intervals = boxes.Length - 1;
            gap = Math.Min(gap, Math.Max(0, (end - start - extent) / intervals));
            double length = extent + gap * intervals;
            double cursor = Math.Clamp(first, start, Math.Max(start, end - length));
            // When even a zero gap will not fit, fan out the origins rather than
            // stacking every remaining pin at the same screen edge.
            double lastSize = across ? boxes[^1].Bounds.Width : boxes[^1].Bounds.Height;
            double overlapStep = Math.Max((end - start) / 2, end - start - lastSize) / intervals;
            foreach ((PinWindow member, RectD bounds) in boxes)
            {
                double x = across ? Math.Round(cursor) : spacing ? bounds.Left : edge;
                double y = across ? spacing ? bounds.Top : edge : Math.Round(cursor);
                (x, y) = KeepVisible(member, bounds, x, y, desktop);
                member.PlaceInGroup(x, y);
                cursor += extent > end - start ? overlapStep : (across ? bounds.Width : bounds.Height) + gap;
            }
        }
        NotifyOpenPinsChanged();
    }
}
