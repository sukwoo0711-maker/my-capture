using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;

namespace MyCapture.App.Capture;

/// <summary>Keep the frozen window identity, capture rectangle and wheel destination together.</summary>
internal sealed record ScrollCaptureTarget(IntPtr Handle, uint ProcessId, RectD Region, PointD InputPoint)
{
    internal static string SelectionHint(RectD? client) =>
        UiText.Get(client.HasValue ? "ScrollCapture_TooSmall" : "Text_A57954F341E2");

    internal static RectD DragRegion(RectD client, PointD press, PointD end)
    {
        if (!Inside(client, press)) return RectD.Empty;
        return RectD.FromCorners(press, new PointD(Math.Clamp(end.X, client.Left, client.Right),
            Math.Clamp(end.Y, client.Top, client.Bottom))).ToPixelBounds();
    }

    internal static CaptureSelectorRequest? Request(WindowCandidate? window, RectD? clientRegion,
        RectD desktop, PointD press, PointD? dragEnd)
    {
        if (window is null || window.Handle == IntPtr.Zero || clientRegion is not { } client) return null;
        RectD local = dragEnd is { } end ? DragRegion(client, press, end) : client;
        if (local.Width < 2 || local.Height <= ScrollStitchOptions.Default.MinOverlapRows) return null;
        var region = new RectD(desktop.Left + local.Left, desktop.Top + local.Top, local.Width, local.Height);
        // A click identifies a particular child pane even when the whole client is captured.
        // For a dragged pane, avoid posting to a splitter or scroll bar along its outer edge.
        PointD pixel = dragEnd is null && Inside(local, press) ? press : local.Center;
        var point = new PointD(desktop.Left + Math.Floor(pixel.X), desktop.Top + Math.Floor(pixel.Y));
        return new CaptureSelectorRequest(CaptureSelectorAction.ScrollingCapture, point)
        {
            ScrollTarget = new ScrollCaptureTarget(window.Handle, window.ProcessId, region, point),
        };
    }

    /// <summary>
    /// The same for a region that is already on the screen. Unless nearly all of it is in this window, nobody
    /// has said yet what to scroll.
    /// </summary>
    internal static CaptureSelectorRequest? RequestPlaced(WindowCandidate window, RectD client, RectD desktop, RectD region)
    {
        double left = Math.Max(region.Left, client.Left), right = Math.Min(region.Right, client.Right);
        double top = Math.Max(region.Top, client.Top), bottom = Math.Min(region.Bottom, client.Bottom);
        return left < right && top < bottom && (right - left) * (bottom - top) >= region.Width * region.Height * 0.75
            ? Request(window, client, desktop, new PointD(left, top), new PointD(right, bottom)) : null;
    }

    internal bool Matches(WindowUnderCursor? current) => current is not null && current.Handle == Handle
        && (ProcessId == 0 || current.ProcessId == ProcessId)
        && current.ScrollBounds.Contains(Region.TopLeft) && current.ScrollBounds.Contains(Region.BottomRight)
        && Inside(Region, InputPoint);

    private static bool Inside(RectD region, PointD point) => point.X >= region.Left && point.X < region.Right
        && point.Y >= region.Top && point.Y < region.Bottom;
}
