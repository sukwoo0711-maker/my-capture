namespace MyCapture.Core.Pin;

/// <summary>
/// The mutable presentation state of a single pinned window — zoom, opacity, and
/// click-through — kept independent of WPF so the interaction rules are testable.
/// </summary>
/// <remarks>
/// The WPF <c>PinWindow</c> owns one of these and mirrors its values onto the live
/// window (size, <c>Opacity</c>, extended window styles). Keeping the arithmetic here
/// means "wheel zooms 10% and clamps", "Ctrl+wheel dims within bounds", and "0 resets
/// to 100%" are all verified without a message pump.
/// </remarks>
public sealed class PinViewState
{
    private readonly double _zoomStep;

    /// <summary>
    /// Creates state for an image of the given natural DIP size.
    /// </summary>
    /// <param name="imageWidthDip">1:1 image width in DIP.</param>
    /// <param name="imageHeightDip">1:1 image height in DIP.</param>
    /// <param name="initialZoom">Fitted initial zoom (see <see cref="PinGeometry.InitialZoom"/>).</param>
    /// <param name="initialOpacity">Initial opacity, clamped into the supported range.</param>
    /// <param name="zoomStep">Per-notch/keystroke zoom fraction, for example 0.1.</param>
    public PinViewState(
        double imageWidthDip,
        double imageHeightDip,
        double initialZoom,
        double initialOpacity,
        double zoomStep)
    {
        ImageWidthDip = Math.Max(1.0, imageWidthDip);
        ImageHeightDip = Math.Max(1.0, imageHeightDip);
        // The initial fit may go below the user's floor (a long strip fitted to the work area).
        Zoom = PinGeometry.ClampZoom(initialZoom);
        _fittedZoom = Zoom;
        Opacity = PinGeometry.ClampOpacity(initialOpacity);
        _zoomStep = zoomStep <= 0 ? 0.1 : zoomStep;
    }

    public double ImageWidthDip { get; private set; }

    public double ImageHeightDip { get; private set; }

    /// <summary>Replaces an asynchronous preview's natural size, preserving user zoom and opacity.</summary>
    public void ReplaceImageSize(double widthDip, double heightDip)
    {
        if (!double.IsFinite(widthDip) || !double.IsFinite(heightDip) || widthDip <= 0 || heightDip <= 0)
            throw new ArgumentOutOfRangeException(nameof(widthDip));
        ImageWidthDip = widthDip;
        ImageHeightDip = heightDip;
    }

    public double Zoom { get; private set; }

    /// <summary>The smallest zoom this pin's image allows (<see cref="PinGeometry.MinimumZoom"/>).</summary>
    public double MinimumZoom => PinGeometry.MinimumZoom(ImageWidthDip, ImageHeightDip);

    // The lowest zoom the pin itself chose: the initial fit and any later fit to the work area.
    private double _fittedZoom;

    /// <summary>
    /// Where a user zoom-out or edge drag stops: <see cref="MinimumZoom"/>, or the pin's own fit when that
    /// went lower, so zooming in from such a fit works and zooming out never shrinks the pin past it.
    /// </summary>
    public double UserMinimumZoom => Math.Min(MinimumZoom, _fittedZoom);

    public double Opacity { get; private set; }

    /// <summary>Whether the pin currently passes mouse input through to windows below.</summary>
    public bool IsClickThrough { get; private set; }

    /// <summary>Whether the pin is currently hidden by a global hide-all toggle.</summary>
    public bool IsHidden { get; set; }

    public bool IsCollapsed { get; private set; }
    private double _expandedOpacity;
    public double ExpandedOpacity => IsCollapsed ? _expandedOpacity : Opacity;

    /// <summary>Collapse changes only the viewport. Expansion restores its original presentation.</summary>
    public void SetCollapsed(bool collapsed)
    {
        if (IsCollapsed == collapsed) return;
        if (collapsed) _expandedOpacity = Opacity;
        else Opacity = _expandedOpacity;
        IsCollapsed = collapsed;
    }

    public (double Width, double Height) ThumbnailSize
    {
        get
        {
            double scale = Math.Max(96 / Math.Max(ImageWidthDip, ImageHeightDip),
                32 / Math.Min(ImageWidthDip, ImageHeightDip));
            return (Math.Min(160, ImageWidthDip * scale), Math.Min(160, ImageHeightDip * scale));
        }
    }

    /// <summary>Current window width in DIP at the active zoom.</summary>
    public double WidthDip => IsCollapsed ? ThumbnailSize.Width : Math.Max(1.0, ImageWidthDip * Zoom);

    /// <summary>Current window height in DIP at the active zoom.</summary>
    public double HeightDip => IsCollapsed ? ThumbnailSize.Height : Math.Max(1.0, ImageHeightDip * Zoom);

    /// <summary>Applies a wheel/keyboard zoom step and returns the resulting zoom.</summary>
    public double ApplyZoomStep(int notches) => ApplyZoomStep(notches, Zoom);

    /// <summary>On reversal discard queued travel beyond the step the user can see.</summary>
    public double ApplyZoomStep(int notches, double shown)
    {
        if (IsCollapsed || notches == 0) return Zoom;
        double next = PinGeometry.StepZoom(Zoom, notches, _zoomStep);
        if (shown != Zoom && (next - shown) * notches <= 0)
            next = PinGeometry.StepZoom(shown, notches, _zoomStep);
        Zoom = Math.Clamp(next, UserMinimumZoom, PinGeometry.MaxZoom);
        return Zoom;
    }

    /// <summary>
    /// Sets an absolute zoom, clamped to the supported range only: a fit to the work area may go below
    /// <see cref="MinimumZoom"/>. User edge drags reach it already held to <see cref="UserMinimumZoom"/>.
    /// </summary>
    public double SetZoom(double zoom)
    {
        if (IsCollapsed) return Zoom;
        Zoom = PinGeometry.ClampZoom(zoom);
        _fittedZoom = Math.Min(_fittedZoom, Zoom);
        return Zoom;
    }

    /// <summary>Resets to 1:1 (100%).</summary>
    public double ResetZoom()
    {
        if (IsCollapsed) return Zoom;
        Zoom = 1.0;
        return Zoom;
    }

    /// <summary>Adjusts opacity by a delta, clamped to the supported range.</summary>
    public double AdjustOpacity(double delta)
    {
        Opacity = PinGeometry.ClampOpacity(Opacity + delta);
        return Opacity;
    }

    /// <summary>Sets an absolute opacity, clamped.</summary>
    public double SetOpacity(double opacity)
    {
        Opacity = PinGeometry.ClampOpacity(opacity);
        return Opacity;
    }

    /// <summary>Toggles click-through and returns the new state.</summary>
    public bool ToggleClickThrough()
    {
        IsClickThrough = !IsClickThrough;
        return IsClickThrough;
    }

    /// <summary>Sets click-through to an explicit value.</summary>
    public void SetClickThrough(bool value) => IsClickThrough = value;
}
