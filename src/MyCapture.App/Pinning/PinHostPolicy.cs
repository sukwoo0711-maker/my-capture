using MyCapture.Core.Settings;

namespace MyCapture.App.Pinning;

/// <summary>Which host presents a pin when it opens.</summary>
internal enum PinHostKind
{
    /// <summary>The pin's own WPF window: every feature, today's behaviour.</summary>
    Wpf,

    /// <summary>A native layered window (<see cref="NativePinHost"/>) that keeps one picture and no WPF render target.</summary>
    Native,
}

/// <summary>
/// Passive pictures, tables and text can share the native host. Interactive Markdown, translations,
/// folded pins and screen-reader sessions keep the WPF view and its UI Automation support.
/// </summary>
internal static class PinHostPolicy
{
    internal static PinHostKind Choose(PinContent content, PinSettings settings, bool screenReader, bool collapsed)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(settings);
        return settings.LightweightImagePins
            && !screenReader
            && !collapsed
            && (content.Kind == PinContentKind.Image
                ? content.OriginalText is null && !content.UsesDeviceIndependentPixels
                : content.Kind == PinContentKind.Table || content.CanRerender && !content.IsMarkdown)
            && !content.HasOverlay
            && content.MermaidResults is not { Count: > 0 }
            ? PinHostKind.Native
            : PinHostKind.Wpf;
    }
}
