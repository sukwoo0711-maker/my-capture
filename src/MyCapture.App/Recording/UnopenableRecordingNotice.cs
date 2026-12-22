using System.Windows;
using MyCapture.App.Diagnostics;
using MyCapture.App.Themes;

namespace MyCapture.App.Recording;

/// <summary>
/// The next-launch notice for recordings a crash or a power failure cut off and that cannot be
/// opened. It appears once; the recordings stay where they are unless the user deletes them.
/// </summary>
internal static class UnopenableRecordingNotice
{
    /// <summary>
    /// Shows the notice when there is something to tell. It waits for <paramref name="ready"/> and
    /// while <paramref name="busy"/> holds, as the unexpected-exit notice does, and is left for the
    /// next launch when <paramref name="stop"/> holds.
    /// </summary>
    /// <param name="remove">Removes the recordings in these folders; it reports its own failures.</param>
    /// <returns>The notice on screen, or null.</returns>
    internal static async Task<ThemedDialog?> OfferAsync(
        VideoLibraryService library,
        Func<Task> ready,
        Func<bool> stop,
        Func<bool> busy,
        Action<ThemedDialog> show,
        Func<IReadOnlyList<string>, Task> remove,
        Func<Task>? waitForChange = null)
    {
        IReadOnlyList<UnopenableRecording> recordings = [.. library.UnopenableRecordings];
        if (recordings.Count == 0)
        {
            return null;
        }

        await ready();
        waitForChange ??= () => UnexpectedExitNotice.WindowChangeAsync(
            Application.Current?.Windows.OfType<Window>().ToArray() ?? [], UnexpectedExitNotice.BusyRecheck);
        while (busy())
        {
            if (stop())
            {
                return null;
            }

            await waitForChange();
        }

        if (stop())
        {
            return null;
        }

        ThemedDialog dialog = Create(recordings, () => _ = remove([.. recordings.Select(recording => recording.Directory)]));
        dialog.Closed += (_, _) =>
        {
            // An exit that closes the notice has not answered it.
            if (!stop())
            {
                _ = Task.Run(() => library.MarkUnopenableTold(recordings));
            }
        };
        show(dialog);
        return dialog;
    }

    internal static ThemedDialog Create(IReadOnlyList<UnopenableRecording> recordings, Action delete) =>
        new(
            UiText.Format("RecordingUnopenable_Body", string.Join("\n", recordings.Select(Describe))),
            UiText.Format("RecordingUnopenable_Title", recordings.Count),
            MessageBoxButton.OK,
            MessageBoxResult.OK,
            commands:
            [
                new(UiText.Get("Storage_OpenFolder"), () => OpenFolders(recordings)),
                new(UiText.Get("LibrarySelection_Delete"), () =>
                {
                    delete();
                    return null;
                }, Closes: true),
            ]);

    /// <summary>"12월 3일 14:32 · 467.2 MB", in local time.</summary>
    private static string Describe(UnopenableRecording recording) =>
        recording.RecordedAt.ToLocalTime().ToString(UiText.Get("EditRecovery_TimeFormat"), UiText.Culture)
        + " · " + VideoExportDialog.FormatSize(recording.Bytes);

    /// <summary>Every recording has a folder of its own, so each one opens.</summary>
    private static string? OpenFolders(IReadOnlyList<UnopenableRecording> recordings)
    {
        string? failure = null;
        foreach (UnopenableRecording recording in recordings)
        {
            failure = ThemedDialog.OpenSaveLocationCommand(recording.Directory).Run() ?? failure;
        }

        return failure;
    }
}
