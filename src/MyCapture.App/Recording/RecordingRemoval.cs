using System.IO;
using System.Windows;
using MyCapture.App.Themes;
using MyCapture.Core.Storage;
using MyCapture.Platform.Shell;

namespace MyCapture.App.Recording;

/// <summary>
/// Removes recordings that never reached the library, with everything kept beside them. They are the
/// user's own recordings, so they go to the Recycle Bin, as library items do.
/// </summary>
internal static class RecordingRemoval
{
    /// <summary>
    /// Moves the recording folders to the Recycle Bin off the calling thread. Where Windows has no
    /// Recycle Bin for them, <paramref name="confirmPermanent"/> is asked once, on the calling
    /// thread, before they are deleted for good.
    /// </summary>
    /// <returns>False when the user kept the recordings that could not be recycled.</returns>
    /// <exception cref="IOException">A recording could not be removed; it is still there.</exception>
    internal static async Task<bool> RemoveAsync(
        IReadOnlyList<string> directories,
        IRecoverableTrash trash,
        Func<int, bool> confirmPermanent)
    {
        IReadOnlyList<RecycleOutcome> outcomes = await Task.Run(() => trash.RecycleDirectories(directories));
        string[] refused = [.. outcomes
            .Where(outcome => outcome.Failure is RecycleBinUnavailableException)
            .Select(outcome => outcome.Path)];
        if (refused.Length > 0)
        {
            if (!confirmPermanent(refused.Length))
            {
                return false;
            }

            await Task.Run(() =>
            {
                foreach (string directory in refused)
                {
                    Directory.Delete(directory, recursive: true);
                }
            });
        }

        if (outcomes.FirstOrDefault(outcome => outcome.Failure is not (null or RecycleBinUnavailableException))
            is { Failure: { } failure })
        {
            throw failure as IOException ?? new IOException("A recording could not be removed.", failure);
        }

        return true;
    }

    /// <summary>The question the library asks for items that cannot be recycled.</summary>
    internal static bool ConfirmPermanent(Window? owner, int count) =>
        ThemedDialog.Show(
            owner,
            UiText.Format("LibrarySelection_RecycleUnavailableMessage", count),
            UiText.Get("LibrarySelection_RecycleUnavailableTitle"),
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning,
            MessageBoxResult.Cancel,
            okLabel: UiText.Get("LibrarySelection_PermanentDelete"),
            destructive: true) == MessageBoxResult.OK;
}
