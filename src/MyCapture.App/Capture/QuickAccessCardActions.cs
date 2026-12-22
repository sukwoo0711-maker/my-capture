namespace MyCapture.App.Capture;

/// <summary>
/// What the quick access card's actions do with its saved capture: copy again, edit, pin, save,
/// open in the library, prepare a file to drag, and copy its text (null when recognition is
/// unavailable). A card shown before its capture is saved receives them once the save succeeds
/// (<see cref="QuickAccessWindow.BindCapture"/>).
/// </summary>
internal sealed record QuickAccessCardActions(
    Func<Task<bool>> Copy,
    Action Edit,
    Func<Task> Pin,
    Func<Task<bool>> Save,
    Action Library,
    Func<Task<string>> Export,
    Func<Task<TextCaptureOutcome>>? CopyText,
    Func<Func<string, bool>, Task<bool>>? Drag = null,
    Func<Task<CaptureDeletionResult>>? Delete = null)
{
    /// <summary>
    /// Makes the file a preview drag carries and starts the drag with it. False when
    /// <paramref name="start"/> could not: the button was released first.
    /// </summary>
    internal async Task<bool> DragFileAsync(Func<string, bool> start) =>
        Drag is null ? start(await Export()) : await Drag(start);
}

/// <summary>What deleting a capture from its card came to.</summary>
internal enum CaptureDeletionResult
{
    Deleted,

    /// <summary>Kept: it is open in the editor, or still being written.</summary>
    InUse,

    /// <summary>Kept: Windows could not move it to the Recycle Bin.</summary>
    RecycleBinUnavailable,
}
