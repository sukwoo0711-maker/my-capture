using System.Diagnostics;
using System.Windows.Input;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;

namespace MyCapture.App.Capture;

/// <summary>Optional editing state shared by the native and WPF selectors. No frozen desktop is retained.</summary>
internal sealed class FreeformEditSession
{
    private readonly List<FreeformMask?> _undo = [];
    private const int UndoBudget = 32 * 1024 * 1024;
    internal FreeformMask? Mask { get; private set; }
    internal bool Polygon { get; private set; }
    internal bool Subtract { get; private set; }
    internal bool Smooth { get; private set; }
    internal string Hint => UiText.Format("CaptureFreeform_EditGuide",
        UiText.Get(Polygon ? "CaptureFreeform_Polygon" : Smooth ? "CaptureFreeform_Smooth" : "CaptureFreeform_Pen"),
        UiText.Get(Subtract ? "CaptureFreeform_Subtract" : "CaptureFreeform_Add"));

    private long _lastTime;
    private PointD _direction;
    internal PointD? LastSample { get; private set; }

    internal void ResetFilter()
    {
        LastSample = null;
        _direction = default;
    }

    internal PointD Filter(PointD previous, PointD point) =>
        Filter(previous, point, Stopwatch.GetTimestamp(), out _);

    internal PointD Filter(PointD previous, PointD point, long timestamp, out PointD corner, bool finish = false)
    {
        corner = previous;
        if (!Smooth || Polygon) return point;
        PointD raw = LastSample ?? previous;
        double dx = point.X - raw.X, dy = point.Y - raw.Y;
        double travel = Math.Sqrt(dx * dx + dy * dy);
        if (travel == 0) return finish ? point : previous;
        // Restore the actual turn before starting a new edge. Filtering across a corner
        // would clip the preceding edge even when the next sample is exact.
        double dot = dx * _direction.X + dy * _direction.Y;
        double priorLength = Math.Sqrt(_direction.X * _direction.X + _direction.Y * _direction.Y);
        bool turn = travel >= 2 && priorLength >= 2 && dot <= .5 * priorLength * travel;
        if (turn) corner = raw;
        double speed = LastSample is null ? 0 :
            travel * Stopwatch.Frequency / Math.Max(1, timestamp - _lastTime);
        LastSample = point;
        _lastTime = timestamp;
        _direction = new(dx, dy);
        if (finish || turn) return point;
        double distance = previous.DistanceTo(point);
        if (distance < 2) return previous;
        // Damp deliberate slow work and follow quick movement without lag. Sparse reports
        // are kept exact regardless of how long the dispatcher took to deliver them.
        if (distance > 8 || speed >= 650) return point;
        double gain = .4 + .6 * Math.Clamp((speed - 60) / 590, 0, 1);
        return previous.Offset((point.X - previous.X) * gain, (point.Y - previous.Y) * gain);
    }

    internal bool Add(IReadOnlyList<PointD> points, RectD bounds)
    {
        if (FreeformMask.Create(points, bounds) is not { } stroke) return false;
        FreeformMask? result = Mask is null ? stroke : Mask.ApplyStroke(stroke, Subtract);
        if (!ReferenceEquals(Mask, result)) Replace(result);
        if (Mask is null) Subtract = false;
        return true;
    }

    private void Replace(FreeformMask? next)
    {
        _undo.Add(Mask);
        // Count full previous masks conservatively. Moved masks actually share their bytes.
        long retained = 0;
        for (int i = _undo.Count - 1; i >= 0; i--)
        {
            retained += _undo[i]?.Coverage.Length ?? 0;
            if (_undo.Count - i > 32 || retained > UndoBudget)
            {
                _undo.RemoveRange(0, i + 1);
                break;
            }
        }
        Mask = next;
    }

    internal static bool Handle(ref FreeformEditSession? edit, Key key, ModifierKeys modifiers,
        List<PointD> pending, RectD bounds)
    {
        if (modifiers == ModifierKeys.None && key is Key.E or Key.P or Key.G)
        {
            if (key == Key.E && edit is not null)
            {
                if (edit.Mask is null && pending.Count == 0) edit = null;
                return true;
            }
            edit ??= new FreeformEditSession();
            if (key == Key.P)
            {
                if (pending.Count > 0 && !edit.Add(pending, bounds)) return true;
                pending.Clear();
                edit.Polygon = !edit.Polygon;
            }
            if (key == Key.G) { edit.ResetFilter(); edit.Smooth = !edit.Smooth; }
            return true;
        }
        if (edit is null) return false;
        if ((key == Key.Z && modifiers == ModifierKeys.Control) || (key == Key.Back && modifiers == ModifierKeys.None))
        {
            if (pending.Count > 0) pending.RemoveAt(pending.Count - 1);
            else if (edit._undo.Count > 0)
            {
                edit.Mask = edit._undo[^1];
                edit._undo.RemoveAt(edit._undo.Count - 1);
                if (edit.Mask is null) edit.Subtract = false;
            }
            return true;
        }
        if (modifiers == ModifierKeys.None && key == Key.X)
        {
            if (pending.Count > 0 && !edit.Add(pending, bounds)) return true;
            pending.Clear();
            if (edit.Mask is not null) edit.Subtract = !edit.Subtract;
            return true;
        }
        if (modifiers is not (ModifierKeys.None or ModifierKeys.Control)
            || key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return false;
        if (edit.Mask is { } mask && pending.Count == 0)
        {
            int step = modifiers == ModifierKeys.Control ? 10 : 1;
            int dx = key switch { Key.Left => -step, Key.Right => step, _ => 0 };
            int dy = key switch { Key.Up => -step, Key.Down => step, _ => 0 };
            dx = Math.Clamp(dx, (int)(bounds.Left - mask.Bounds.Left), (int)(bounds.Right - mask.Bounds.Right));
            dy = Math.Clamp(dy, (int)(bounds.Top - mask.Bounds.Top), (int)(bounds.Bottom - mask.Bounds.Bottom));
            if (dx != 0 || dy != 0) edit.Replace(mask.Translate(dx, dy));
        }
        return true;
    }
}

/// <summary>
/// Keep the edited mask in the low bits of the existing winding buffer. The remaining bits
/// hold signed triangle counts for the active stroke. No extra screen-sized layer per stroke.
/// </summary>
internal static class FreeformWinding
{
    private const int Selected = 1;
    internal const int Edge = 2;
    internal const int Step = 4;
    internal static bool Inside(int value, bool subtract) =>
        subtract ? value == Selected || value == (Selected | Edge) : value != 0;

    internal static void Seed(int[] buffer, int stride, FreeformMask mask)
    {
        byte[] alpha = mask.Coverage;
        int width = mask.Width, height = mask.Height;
        for (int row = 0; row < height; row++)
        {
            int destination = ((int)mask.Bounds.Top + row) * stride + (int)mask.Bounds.Left;
            for (int x = 0; x < width; x++)
            {
                int i = row * width + x;
                if (alpha[i] < 128) continue;
                bool edge = x == 0 || x == width - 1 || row == 0 || row == height - 1 ||
                    alpha[i - 1] < 128 || alpha[i + 1] < 128 || alpha[i - width] < 128 || alpha[i + width] < 128;
                buffer[destination + x] = edge ? Selected | Edge : Selected;
            }
        }
    }
}
