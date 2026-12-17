using System.Windows;
using MyCapture.App.Editing;
using MyCapture.Core.Queue;

namespace MyCapture.App.Gallery;

/// <summary>Shared library re-edit checks, independent of a visible gallery or selected tile.</summary>
internal static class GalleryImageEdit
{
    internal static AnnotationEditorWindow? FindEditor(Guid id, long? revision = null) =>
        Application.Current is { } app && app.Dispatcher.CheckAccess()
        ? app.Windows.OfType<AnnotationEditorWindow>().FirstOrDefault(window =>
            window.IsVisible && window.DraftRecordSource?.Invoke() is { } draft
            && draft.Id == id && (revision is null || draft.ContentRevision == revision)) : null;

    internal static bool Matches(CaptureQueue queue, CaptureRecord record, long revision) =>
        record.IsImage && record.ContentRevision == revision && !queue.IsRemovalPending(record.Id)
        && ReferenceEquals(queue.Find(record.Id), record);

    internal static async Task<(GalleryReeditContext? Context, GalleryReeditLoader.LoadFailure Failure, bool Changed)>
        LoadAsync(CaptureQueue queue, CaptureCommitService commit, GalleryReeditLoader loader,
            CaptureRecord record, CaptureEditSession session)
    {
        var loaded = await Task.Run(() =>
        {
            var context = loader.TryLoad(record, out var failure);
            return (context, failure);
        });
        // A lease protects against eviction, not against another editor saving or explicit removal.
        bool changed = !Matches(queue, record, session.ExpectedContentRevision) || commit.IsRecordBeingWritten(record.Id);
        return (changed ? null : loaded.context, loaded.failure, changed);
    }
}
