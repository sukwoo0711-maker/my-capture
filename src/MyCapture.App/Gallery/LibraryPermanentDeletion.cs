using System.Windows;
using MyCapture.App.Themes;

namespace MyCapture.App.Gallery;

/// <summary>Library deletion prompts, with the permanent deletion offered only where the Recycle Bin refuses.</summary>
internal static class LibraryPermanentDeletion
{
    /// <summary>
    /// The library's delete confirmation: the action says where the items go
    /// ([Move to Recycle Bin]) in the shared danger style, and Enter keeps Cancel.
    /// </summary>
    /// <param name="entireLibrary">Empty the whole library rather than delete a selection.</param>
    internal static bool ConfirmRecycle(Window owner, int count, bool entireLibrary) =>
        ThemedDialog.Present(owner, CreateRecycleConfirmation(count, entireLibrary), MessageBoxImage.Warning) == MessageBoxResult.OK;

    /// <summary>
    /// The confirmation <see cref="ConfirmRecycle"/> shows, before it is placed or shown. The
    /// tutorial clip generator renders it offscreen.
    /// </summary>
    internal static ThemedDialog CreateRecycleConfirmation(int count, bool entireLibrary) =>
        new(RecyclePrompt(count, entireLibrary), UiText.Get("LibrarySelection_Delete"), MessageBoxButton.OKCancel,
            MessageBoxResult.Cancel, okLabel: UiText.Get("LibrarySelection_MoveToRecycleBin"), destructive: true);

    internal static string RecyclePrompt(int count, bool entireLibrary) =>
        UiText.Format(entireLibrary ? "LibrarySelection_ClearConfirm" : "LibrarySelection_DeleteConfirm", count);

    /// <summary>
    /// Asks once about the captures Windows would not move to the Recycle Bin and deletes them
    /// permanently only on that answer; null keeps every one of them.
    /// </summary>
    internal static async Task<T?> ResolveAsync<T>(IReadOnlyList<Guid> recycleUnavailable, Func<int, bool> confirm,
        Func<IReadOnlyList<Guid>, Task<T>> deletePermanently) where T : class
    {
        if (recycleUnavailable.Count == 0 || !confirm(recycleUnavailable.Count)) return null;
        return await deletePermanently(recycleUnavailable);
    }

    /// <summary>The danger button names the outcome, and Enter keeps the captures.</summary>
    internal static bool Confirm(Window owner, int count) =>
        ThemedDialog.Present(owner, CreatePermanentConfirmation(count), MessageBoxImage.Warning) == MessageBoxResult.OK;

    internal static ThemedDialog CreatePermanentConfirmation(int count) =>
        new(UiText.Format("LibrarySelection_RecycleUnavailableMessage", count),
            UiText.Get("LibrarySelection_RecycleUnavailableTitle"), MessageBoxButton.OKCancel,
            MessageBoxResult.Cancel, okLabel: UiText.Get("LibrarySelection_PermanentDelete"), destructive: true);

    internal static string KeptStatus(int count) => UiText.Format("LibrarySelection_RecycleUnavailableKept", count);
}
