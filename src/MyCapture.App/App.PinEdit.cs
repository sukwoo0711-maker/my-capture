using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using MyCapture.App.Themes;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.App.Pinning;
using MyCapture.Core.Queue;
using MyCapture.Platform.Shell;

namespace MyCapture.App;

public partial class App
{
    private readonly HashSet<PinWindow> _openingPinEditors = [];

    private PinCaptureLink CurrentPinLink(CaptureRecord record) => PinCaptureLink.From(record,
        ReferenceEquals(_currentRecord, record) ? _overlay?.CurrentEditor : null);

    private async void EditPin(PinWindow pin)
    {
        if (_preparingExit || _storeInstallationPending || pin.IsClosed || _queue is null || _commit is null
            || _pins is null || _persistence is null || _reeditLoader is null || !_openingPinEditors.Add(pin)) return;
        PinImageEdit? edit = null;
        try
        {
            if (_pins.EditorFor(pin) is { } existing)
            {
                WindowForeground.BringForward(existing);
                return;
            }
            PinContent source = pin.PinnedContent;
            if (source.CaptureLink is { } link)
            {
                CaptureRecord? record = _queue.Find(link.Id);
                bool current = record is not null && GalleryImageEdit.Matches(_queue, record, link.Revision);
                if (current && GalleryImageEdit.FindEditor(link.Id, link.Revision) is { } open && link.CanResume(open.Editor))
                {
                    _pins.BindEditor(open, pin);
                    WindowForeground.BringForward(open);
                    return;
                }
                // A pin can open before its capture is in the library: an editor opened then would save a
                // second item. A capture whose save failed opens as a picture of its own instead.
                bool saving = (current || record is null) && _commit.IsRecordSaving(link.Id);
                if (link.Draft is null && (saving || current && _commit.IsRecordInEditor(link.Id)))
                {
                    ShowCommandNotice(UiText.Get("QuickAccess.Edit"), UiText.Get(
                        saving ? "Text_E20E28D53DCE" : "Text_63F240FA482C"));
                    return;
                }
            }
            edit = await PinImageEdit.OpenAsync(source, _queue, _commit, _persistence, _reeditLoader);
            if (pin.IsClosed || !ReferenceEquals(pin.PinnedContent.Picture, source.Picture)
                || _preparingExit || Dispatcher.HasShutdownStarted) return;

            var session = edit;
            var editor = session.CreateEditor(_privacyRedactionService, () => _settings!.Queue.ImageRetentionHours);
            editor.DraftRecordSource = () => session.DraftRecord;
            editor.CommitRequested = async result =>
            {
                try { return await session.CommitAsync(result); }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    _log?.LogError(error, "Could not save a pin edit");
                    ShowCommandNotice(UiText.Get("QuickAccess.Edit"), UiText.Get("Text_5F310F33AB12"), TrayBalloonKind.Error);
                    return false;
                }
            };
            editor.Closed += (_, _) =>
            {
                session.Dispose();
                RequestLibraryMaintenance();
                ScheduleIdleMemoryReclamation();
            };
            _pins.BindEditor(editor, pin);
            editor.ImageSaved += OnPinEditorCommitted;
            try { editor.Show(); }
            catch { editor.Close(); throw; }
            edit = null; // the editor now owns the lease
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _log?.LogWarning(error, "Could not open a pin editor");
            ShowCommandNotice(UiText.Get("QuickAccess.Edit"), UiText.Get("Text_BCA2A41F7456"), TrayBalloonKind.Error);
        }
        finally
        {
            edit?.Dispose();
            _openingPinEditors.Remove(pin);
        }
    }

    // The save is already durable. Let the editor finish closing before offering
    // a new pin. An ordinary dismissal must leave the old pin closed.
    private void OfferSavedPin(BitmapSource image, PinCaptureLink link)
    {
        if (_preparingExit || _storeInstallationPending || Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_preparingExit || _storeInstallationPending || _pins is null) return;
            try
            {
                if (ThemedDialog.Present(null, CreateSavedPinPrompt(), MessageBoxImage.Information) != MessageBoxResult.OK
                    || _preparingExit || _storeInstallationPending || Dispatcher.HasShutdownStarted) return;
                // Another edit may have won while the prompt was open. Never attach
                // the saved pixels to a different revision of the library entry.
                if (_queue?.Find(link.Id) is { } record && record.ContentRevision == link.Revision)
                    _pins.PinImage(image, Core.Capture.CaptureProvenance.FromRecord(record), link);
                else
                    _pins.PinImage(image);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                _log?.LogWarning(error, "Could not open the saved edit as a new pin");
                ShowCommandNotice(UiText.Get("Pin_EditSaved"), UiText.Get("Pin_EditReopenFailed"), TrayBalloonKind.Warning);
            }
        }, DispatcherPriority.Background);
    }

    internal static ThemedDialog CreateSavedPinPrompt() => new(
        UiText.Get("Pin_EditUnapplied"), UiText.Get("Pin_EditSaved"),
        MessageBoxButton.OKCancel, MessageBoxResult.Cancel,
        okLabel: UiText.Get("Pin_EditReopen"), cancelLabel: UiText.Get("Dialog.Close"));

    private void OnPinEditorCommitted(object? sender, AnnotationEditingResult result)
    {
        if (result.SavedImage is not { } saved) return;
        try
        {
            _galleryWindow?.RefreshFromQueue(saved.Id);
            _tray?.SetCaptureCount(_queue?.Count ?? 0);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { _log?.LogWarning(error, "Could not refresh the gallery after a pin edit"); }
    }
}
