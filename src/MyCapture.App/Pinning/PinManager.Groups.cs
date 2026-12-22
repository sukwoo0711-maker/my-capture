using MyCapture.Core.Pin;
using MyCapture.Core.Primitives;

namespace MyCapture.App.Pinning;

internal enum PinGroupLayout { Row, Column, Grid, SpaceAcross, SpaceDown, SameWidth, SameHeight }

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
            (double x, double y) = KeepVisible(member.GroupScale, bounds, bounds.Left + dx, bounds.Top + dy, desktop);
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
                if (!pin.IsGroupDragging) member.PreferredPlacement = null;
                member.PlaceInGroup(bounds.Left + dx, bounds.Top + dy);
            }
        }
        // The ordinary gesture-end/key handler notifies the session once.
        return true;

        static double Limit(double requested, double allowed) => requested >= 0
            ? Math.Clamp(Math.Floor(allowed), 0, requested)
            : Math.Clamp(Math.Ceiling(allowed), requested, 0);
    }

    private static (double X, double Y) KeepVisible(double scale, RectD bounds, double x, double y, RectD desktop) =>
        PinGeometry.KeepGrabbable(x, y, bounds.Width, bounds.Height, desktop.Left, desktop.Top,
            desktop.Width, desktop.Height, PinWindow.GrabMarginDip * scale);

    // Crossing monitors changes the physical size when WM_DPICHANGED arrives during the move.
    private static RectD LayoutBounds(PinWindow member, double scale)
    {
        RectD current = member.GroupBounds;
        return new RectD(current.Left, current.Top, Math.Max(1, Math.Round(member.State.WidthDip * scale)),
            Math.Max(1, Math.Round(member.State.HeightDip * scale)));
    }

    internal void LayoutGroup(PinWindow pin, PinGroupLayout layout)
    {
        if (!Available(pin)) return;
        PinWindow[] members = GroupMembers(pin).Where(p => !p.State.IsHidden).ToArray();
        if (members.Length < 2) return;
        foreach (PinWindow member in members) member.FinishGroupMotion();
        RectD desktop = pin.GroupWorkArea;
        double scale = pin.GroupScale;
        if (layout == PinGroupLayout.Grid)
        {
            LayoutGrid(members, desktop, scale);
        }
        else if (layout is PinGroupLayout.SameWidth or PinGroupLayout.SameHeight)
        {
            if (members.Any(p => p.State.IsCollapsed)) return;
            bool width = layout == PinGroupLayout.SameWidth;
            double size = width ? pin.State.WidthDip : pin.State.HeightDip;
            foreach (PinWindow other in members)
            {
                if (other == pin) continue;
                double natural = width ? other.State.ImageWidthDip : other.State.ImageHeightDip;
                other.PreferredPlacement = null;
                other.ResizeInGroup(size / natural);
                // Only the size changes, so each pin stays on the monitor it is on.
                RectD bounds = LayoutBounds(other, other.GroupScale), work = other.GroupWorkArea;
                double x = Math.Clamp(bounds.Left, work.Left, Math.Max(work.Left, work.Right - bounds.Width));
                double y = Math.Clamp(bounds.Top, work.Top, Math.Max(work.Top, work.Bottom - bounds.Height));
                other.PlaceInGroup(x, y);
            }
        }
        else
        {
            bool across = layout is PinGroupLayout.Row or PinGroupLayout.SpaceAcross;
            bool spacing = layout is PinGroupLayout.SpaceAcross or PinGroupLayout.SpaceDown;
            if (spacing && members.Length < 3) return;
            var boxes = members.Select(p => (Pin: p, Bounds: LayoutBounds(p, scale)))
                .OrderBy(b => across ? b.Bounds.Left : b.Bounds.Top).ToArray();
            double extent = boxes.Sum(b => across ? b.Bounds.Width : b.Bounds.Height);
            double first = across ? boxes[0].Bounds.Left : boxes[0].Bounds.Top;
            double last = boxes.Max(b => across ? b.Bounds.Right : b.Bounds.Bottom);
            double edge = boxes.Min(b => across ? b.Bounds.Top : b.Bounds.Left);
            double crossSize = boxes.Max(b => across ? b.Bounds.Height : b.Bounds.Width);
            double crossStart = across ? desktop.Top : desktop.Left;
            double crossEnd = across ? desktop.Bottom : desktop.Right;
            edge = Math.Clamp(edge, crossStart, Math.Max(crossStart, crossEnd - crossSize));
            double gap = spacing && last - first >= extent
                ? (last - first - extent) / (boxes.Length - 1) : Math.Round(12 * scale);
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
                if (across) y = Math.Clamp(y, desktop.Top, Math.Max(desktop.Top, desktop.Bottom - bounds.Height));
                else x = Math.Clamp(x, desktop.Left, Math.Max(desktop.Left, desktop.Right - bounds.Width));
                (x, y) = KeepVisible(scale, bounds, x, y, desktop);
                member.PreferredPlacement = null;
                member.PlaceInGroup(x, y);
                cursor += extent > end - start ? overlapStep : (across ? bounds.Width : bounds.Height) + gap;
            }
        }
        NotifyOpenPinsChanged();
    }

    // Pack each row at the original sizes. If the rows overflow vertically, spread their
    // origins over the work area so the last rows do not all land at its bottom edge.
    private static void LayoutGrid(PinWindow[] members, RectD work, double scale)
    {
        double gap = Math.Round(12 * scale);
        var boxes = members.Select(p => (Pin: p, Bounds: LayoutBounds(p, scale)))
            .OrderBy(b => b.Bounds.Top).ThenBy(b => b.Bounds.Left).ToArray();
        var rows = new List<(int Start, double Top, double Height)>();
        double x = 0, y = 0, height = 0;
        int start = 0;
        for (int i = 0; i < boxes.Length; i++)
        {
            RectD bounds = boxes[i].Bounds;
            if (i > start && x + bounds.Width > work.Width)
            {
                rows.Add((start, y, height));
                y += height + gap;
                start = i;
                x = height = 0;
            }
            x += bounds.Width + gap;
            height = Math.Max(height, bounds.Height);
        }
        rows.Add((start, y, height));
        double available = Math.Max(work.Height / 2, work.Height - rows[^1].Height);
        for (int row = 0; row < rows.Count; row++)
        {
            double top = work.Top + (y + height <= work.Height || rows.Count == 1 ? rows[row].Top
                : Math.Round(available * row / (rows.Count - 1)));
            x = work.Left;
            int end = row + 1 == rows.Count ? boxes.Length : rows[row + 1].Start;
            for (int i = rows[row].Start; i < end; i++)
            {
                var (pin, bounds) = boxes[i];
                (double left, double visibleTop) = KeepVisible(scale, bounds, x, top, work);
                pin.PreferredPlacement = null;
                pin.PlaceInGroup(left, visibleTop);
                x += bounds.Width + gap;
            }
        }
    }
}
