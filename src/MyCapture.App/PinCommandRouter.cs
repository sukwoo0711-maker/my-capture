using System.Windows;
using System.Windows.Interop;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;

namespace MyCapture.App;

/// <summary>Resolves the global pin command before any clipboard operation starts.</summary>
internal static class PinCommandRouter
{
    internal static AnnotationEditorWindow? FindForegroundEditor(IEnumerable<Window> windows, nint foreground) =>
        foreground == 0 ? null : windows.OfType<AnnotationEditorWindow>().FirstOrDefault(window =>
            new WindowInteropHelper(window).Handle == foreground && window.FrameStillImage is null);

    /// <summary>The library's image preview, when it is the window in front: its hint names the pin key for the shown capture.</summary>
    internal static GalleryImagePreviewWindow? FindForegroundPreview(IEnumerable<Window> windows, nint foreground) =>
        foreground == 0 ? null : windows.OfType<GalleryImagePreviewWindow>().FirstOrDefault(window =>
            new WindowInteropHelper(window).Handle == foreground && window.PreviewCommand is not null);

    internal static void Execute(Func<Action?> foregroundEditor, Func<bool> selectorOpen,
        Action confirmSelector, Func<Action?> foregroundPreview, Action pinClipboard)
    {
        if (foregroundEditor() is { } pinEditor) pinEditor();
        else if (selectorOpen()) confirmSelector();
        else if (foregroundPreview() is { } pinPreview) pinPreview();
        else pinClipboard();
    }
}
