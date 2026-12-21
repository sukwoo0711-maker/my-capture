using MyCapture.Core.Primitives;

namespace MyCapture.Core.Pin;

/// <summary>Drag-only snapping in physical virtual-desktop pixels, including mixed-DPI displays.</summary>
public static class PinSnap
{
    public const double DistanceDip = 8;
    public const double ReleaseDistanceDip = 14;
    public const double FastDipPerMillisecond = 1.8;
    public readonly record struct Target(RectD Bounds, bool IsHidden = false);

    public static RectD Calculate(RectD moving, IReadOnlyList<PinDisplayArea> displays,
        IReadOnlyList<Target> pins, bool shiftHeld = false) =>
        new Drag().Move(moving, displays, pins, shiftHeld, 0);

    /// <summary>One drag. Sample the unsnapped window so a held edge never masks the pointer's speed.</summary>
    public struct Drag
    {
        private double? _heldLeft, _heldTop;
        private double _x, _y, _time;
        private bool _sampled;

        public RectD Move(RectD moving, IReadOnlyList<PinDisplayArea> displays,
            IReadOnlyList<Target> pins, bool shiftHeld, double nowMs)
        {
            if (shiftHeld)
            {
                this = default;
                return moving;
            }
            int monitor = FindMonitor(moving, displays);
            double scale = monitor >= 0 ? displays[monitor].ScaleFactor : 1;
            if (!double.IsFinite(scale) || scale <= 0) scale = 1;
            double elapsed = nowMs - _time;
            double dx = moving.Left - _x, dy = moving.Top - _y;
            // At high polling rates a single pixel may arrive only microseconds later.
            // Accumulate short samples and ignore sub-6-DIP jitter.
            double limit = Math.Max(6, FastDipPerMillisecond * elapsed) * scale;
            bool fast = _sampled && elapsed is >= 0 and < 80 && dx * dx + dy * dy > limit * limit;
            if (!_sampled || elapsed >= 4 || elapsed < 0 || fast)
            {
                _x = moving.Left;
                _y = moving.Top;
                _time = nowMs;
                _sampled = true;
            }
            if (fast)
            {
                _heldLeft = _heldTop = null;
                return moving;
            }

            var x = new Axis(moving.Left, _heldLeft, scale);
            var y = new Axis(moving.Top, _heldTop, scale);
            if (monitor >= 0)
            {
                RectD work = displays[monitor].WorkArea;
                x.Consider(work.Left);
                x.Consider(work.Right - moving.Width);
                y.Consider(work.Top);
                y.Consider(work.Bottom - moving.Height);
            }
            for (int index = 0; index < pins.Count; index++)
            {
                Target pin = pins[index];
                if (pin.IsHidden || pin.Bounds.IsEmpty) continue;
                RectD other = pin.Bounds;
                double vertical = Gap(moving.Top, moving.Bottom, other.Top, other.Bottom);
                double horizontal = Gap(moving.Left, moving.Right, other.Left, other.Right);
                if (vertical <= ReleaseDistanceDip * scale)
                {
                    x.Consider(other.Left, vertical);
                    x.Consider(other.Right, vertical);
                    x.Consider(other.Left - moving.Width, vertical);
                    x.Consider(other.Right - moving.Width, vertical);
                }
                if (horizontal <= ReleaseDistanceDip * scale)
                {
                    y.Consider(other.Top, horizontal);
                    y.Consider(other.Bottom, horizontal);
                    y.Consider(other.Top - moving.Height, horizontal);
                    y.Consider(other.Bottom - moving.Height, horizontal);
                }
            }
            _heldLeft = x.Selected;
            _heldTop = y.Selected;
            return moving with { X = _heldLeft ?? moving.Left, Y = _heldTop ?? moving.Top };
        }
    }

    private struct Axis(double position, double? held, double scale)
    {
        private double _nearest = DistanceDip * scale;
        private readonly double _entry = DistanceDip * scale;
        private readonly double _release = ReleaseDistanceDip * scale;
        public double? Selected { get; private set; }

        public void Consider(double candidate, double gap = 0)
        {
            double distance = Math.Abs(candidate - position);
            if (held == candidate && distance <= _release)
            {
                Selected = candidate;
                _nearest = -1; // This edge remains eligible, even if another edge is now nearer.
            }
            else if (distance <= _nearest && gap <= _entry)
            {
                Selected = candidate;
                _nearest = distance;
            }
        }
    }

    private static int FindMonitor(RectD moving, IReadOnlyList<PinDisplayArea> displays)
    {
        int monitor = -1;
        double bestArea = -1, bestDistance = double.PositiveInfinity;
        for (int i = 0; i < displays.Count; i++)
        {
            RectD bounds = displays[i].Bounds;
            double area = Math.Max(0, Math.Min(moving.Right, bounds.Right) - Math.Max(moving.Left, bounds.Left))
                * Math.Max(0, Math.Min(moving.Bottom, bounds.Bottom) - Math.Max(moving.Top, bounds.Top));
            double x = Gap(moving.Left, moving.Right, bounds.Left, bounds.Right);
            double y = Gap(moving.Top, moving.Bottom, bounds.Top, bounds.Bottom);
            double distance = x * x + y * y;
            if (area > bestArea || area == bestArea && distance < bestDistance)
            {
                monitor = i;
                bestArea = area;
                bestDistance = distance;
            }
        }
        return monitor;
    }

    private static double Gap(double a, double b, double c, double d) => Math.Max(0, Math.Max(c - b, a - d));
}
