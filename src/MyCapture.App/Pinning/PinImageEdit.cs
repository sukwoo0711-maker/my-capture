using System.IO;
using System.Windows.Media.Imaging;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.App.Ocr;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Core.Queue;
using MyCapture.Platform.Capture;

namespace MyCapture.App.Pinning;

/// <summary>
/// Holds the eviction lease for one editor. An unlinked picture starts with no library entry.
/// Its first finishing save publishes the original, and retries reuse that same entry.
/// </summary>
internal sealed class PinImageEdit : IDisposable
{
    private readonly CaptureQueue _queue;
    private readonly CaptureCommitService _commit;
    private readonly CapturePersistenceService _persistence;
    private readonly CaptureProvenance _source;
    private readonly string _sourcePageUrl;
    private readonly BitmapSource _original;
    private CaptureRecord? _pending;
    private CaptureEditSession? _session;

    private PinImageEdit(CaptureQueue queue, CaptureCommitService commit, CapturePersistenceService persistence,
        PinContent content, GalleryReeditContext? context, CaptureEditSession? session)
    {
        _queue = queue;
        _commit = commit;
        _persistence = persistence;
        _source = context is null ? content.Provenance : CaptureProvenance.FromRecord(context.Record);
        _sourcePageUrl = content.SourcePageUrl;
        // A linked pin uses the original and editable layers. Never read a thumbnail, a display DIB,
        // or the translated view when falling back to the picture itself.
        _original = context?.OriginalBitmap ?? content.Image;
        Context = context;
        Record = context?.Record;
        _session = session;
    }

    internal GalleryReeditContext? Context { get; }
    internal CaptureRecord? Record { get; private set; }
    internal (Guid Id, long ContentRevision)? DraftRecord => Record is { } record && _session is { } session
        ? (record.Id, session.ExpectedContentRevision) : null;

    internal static async Task<PinImageEdit> OpenAsync(PinContent source, CaptureQueue queue,
        CaptureCommitService commit, CapturePersistenceService persistence, GalleryReeditLoader loader)
    {
        if (source.CaptureLink is { Draft: null } link && queue.Find(link.Id) is { } record
            && GalleryImageEdit.Matches(queue, record, link.Revision) && !commit.IsRecordBeingWritten(record.Id))
        {
            CaptureEditSession? lease = commit.BeginEditSession(record);
            try
            {
                var loaded = await GalleryImageEdit.LoadAsync(queue, commit, loader, record, lease);
                // The gallery tolerates missing sidecars by dropping those layers. A pin
                // still has the full picture, so fork it instead of overwriting good pixels.
                if (loaded.Context is { IsPartialRecovery: false } context
                    && context.Document.CanvasWidth == source.PixelWidth
                    && context.Document.CanvasHeight == source.PixelHeight)
                {
                    var edit = new PinImageEdit(queue, commit, persistence, source, context, lease);
                    lease = null;
                    return edit;
                }
            }
            finally { lease?.Dispose(); }
        }
        return new PinImageEdit(queue, commit, persistence, source, null, null);
    }

    internal AnnotationEditorWindow CreateEditor(IPrivacyRedactionService? privacy, Func<int> retentionHours)
    {
        if (Context is { } context)
        {
            var editor = new GalleryEditorWindow(context, privacy, context.Record, retentionHours);
            editor.Editor.SourceFilePath = _queue.GetFilePath(context.Record, CaptureFileNames.Original);
            return editor;
        }
        var region = new RectD(0, 0, _original.PixelWidth, _original.PixelHeight);
        return new AnnotationEditorWindow(new FrozenFrame(_original, region, null, 0), region, _original,
            privacyRedactionService: privacy, provenance: _source);
    }

    internal Task<bool> CommitAsync(AnnotationEditingResult result)
    {
        if (_session is { } session && Record is { } record
            && (!GalleryImageEdit.Matches(_queue, record, session.ExpectedContentRevision)
                || !File.Exists(_queue.GetFilePath(record, CaptureFileNames.Original))))
        {
            // A newer edit won while this editor was open. Save the current draft as its own item.
            session.Dispose();
            _session = null;
            Record = null;
            _pending = null;
        }
        // Prepare only the metadata so the first export and clipboard copy have the correct source.
        // The callback is not invoked on Copy or when a Save As dialog is cancelled.
        if (Record is null)
            _pending ??= CapturePersistenceService.CreatePendingRecord(_original, dpiScale: null,
                Context?.Record.SourceWindowTitle ?? string.Empty, string.Empty,
                sourcePageUrl: string.IsNullOrEmpty(_sourcePageUrl) ? _source.Url : _sourcePageUrl,
                sourceDetails: CaptureSourceDetails.Create(_source.AppName, _source.AppExecutablePath,
                    _source.DocumentPath, _source.AppUserModelId, documentPlace: _source.DocumentPlace));
        return _commit.CommitAsync(Record, result, _session, PublishCopyAsync, namingRecord: _pending);
    }

    private async Task<(CaptureRecord Record, CaptureEditSession? Session)> PublishCopyAsync()
    {
        var pending = _pending ?? throw new InvalidOperationException("The pin has no pending copy.");
        _session ??= _commit.BeginEditSession(pending);
        Record = await _persistence.PersistPendingOriginalAsync(pending, _original);
        return (Record, _session);
    }

    public void Dispose() => _session?.Dispose();
}
