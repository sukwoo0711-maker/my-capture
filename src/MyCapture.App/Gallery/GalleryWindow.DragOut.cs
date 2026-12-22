using System.Windows;
using System.Windows.Input;
using Microsoft.Extensions.Logging;
using MyCapture.App.Themes;
using MyCapture.Core.Queue;
using MyCapture.Platform.Display;

namespace MyCapture.App.Gallery;

/// <summary>Drags that may leave the library: selected captures and whole folders.</summary>
internal sealed partial class GalleryWindow
{
    private bool _droppedInLibrary;

    /// <summary>Stands in for the system drag loop, which needs a real pointer.</summary>
    internal Func<DataObject, DragDropEffects>? DragLoopForTest { get; set; }
    internal Func<Point>? DragPointerForTest { get; set; }
    internal GalleryDragExportService DragExport => _dragExport;

    internal void DragSelectedCaptures()
    {
        CaptureRecord[] records = _viewModel.SelectedTiles.Select(tile => tile.Record).ToArray();
        if (records.Length == 0 || records.Any(record => !EnsureRecordReady(record.Id))) return;
        try
        {
            GalleryFolderDragPayload payload = CreateCaptureDragPayload(records.Select(record => record.Id));
            GalleryDragExportService.PreparedDrag drag = _dragExport.BeginBatch(records);
            // Folders that can take the captures stand out for the whole drag.
            _viewModel.BeginCaptureDrag(payload.Captures);
            RunDragOut(drag, CreateCaptureDragData([], payload));
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not drag the selected captures out of the library");
            KoreanWordWrap.Show(LibraryActionStatus, ExportFailureMessage(ex));
        }
        finally { ClearDropFeedback(); }
    }

    internal void DragFolderOut(GalleryFolderNode node)
    {
        try
        {
            GalleryFolderExportService exporter = _dragExport.CreateFolderExporter();
            GalleryFolderExportPlan plan = exporter.BuildPlan(node.Scope);
            if (plan.Entries.Any(entry => !EnsureRecordReady(entry.Record.Id))) return;
            RunDragOut(exporter.BeginDrag(plan), node.FolderId is { } id
                ? CreateCaptureDragData([], new GalleryFolderDragPayload(_folderDragOwner, [], id))
                : GalleryDragExportService.CreateFileDropData([]));
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not drag a folder out of the library");
            KoreanWordWrap.Show(LibraryActionStatus, ExportFailureMessage(ex));
        }
        finally { ClearDropFeedback(); }
    }

    /// <summary>
    /// Starts the drag at once. The copies are written only when the pointer leaves the library or a target
    /// asks for them, so moving captures between folders touches no file.
    /// </summary>
    private void RunDragOut(GalleryDragExportService.PreparedDrag drag, DataObject offered)
    {
        void OnDragStep(object sender, QueryContinueDragEventArgs e)
        {
            if (!e.EscapePressed && !e.KeyStates.HasFlag(DragDropKeyStates.LeftMouseButton)) drag.MarkDropped();
            else if (!IsInsideFolderDragWindow(DragPointer())) _ = drag.StartCopying();
        }

        _droppedInLibrary = false;
        DragDrop.AddQueryContinueDragHandler(this, OnDragStep);
        try
        {
            DataObject data = GalleryDragExportService.DeferFiles(offered, drag);
            DragDropEffects taken = DragLoopForTest is { } loop
                ? loop(data) : DragDrop.DoDragDrop(this, data, DragDropEffects.Copy);
            // The result decides: some targets take the drop first and ask for the files afterwards, others
            // read them without a drop.
            if (taken != DragDropEffects.None && !_droppedInLibrary) drag.MarkPublished();
            else drag.MarkUnused();
        }
        finally
        {
            DragDrop.RemoveQueryContinueDragHandler(this, OnDragStep);
            _ = EndDragOutAsync(drag);
        }
    }

    private async Task EndDragOutAsync(GalleryDragExportService.PreparedDrag drag)
    {
        try
        {
            await _dragExport.EndDragAsync(drag);
            if (drag.Failure is not { } failure) return;
            _log.LogWarning(failure, "Could not copy the captures a drop target asked for");
            KoreanWordWrap.Show(LibraryActionStatus, ExportFailureMessage(failure));
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not clean up after a drag out of the library");
        }
    }

    private Point DragPointer()
    {
        if (DragPointerForTest is { } pointer) return pointer();
        (int x, int y) = WindowStyleFacade.GetCursorPosition();
        return PointFromScreen(new Point(x, y));
    }
}
