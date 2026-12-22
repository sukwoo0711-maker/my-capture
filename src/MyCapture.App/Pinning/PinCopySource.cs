using System.IO;
using System.Text;
using MyCapture.Core.Capture;
using MyCapture.Core.Pin;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;

namespace MyCapture.App.Pinning;

/// <summary>
/// Where a pasted copy came from, for the pin's source button. The copy names its page or file itself, or the window it
/// was copied from does while that window still shows it (<see cref="CopiedSource"/>); any other pin has no source,
/// because a wrong one is worse than none. The pin opens as it always did: everything but a web address is read on
/// other threads and reaches the pin later (<see cref="PinContent.PendingProvenance"/>).
/// </summary>
internal sealed class PinCopySource
{
    // Nobody reads a longer text file next to a pin, and finding the copy in it costs as much as opening it.
    private const long MaxTextFileBytes = 4 * 1024 * 1024;

    private readonly Func<ClipboardCopyOrigin?> _find;
    private readonly Func<uint, SourceAppIdentity?> _readApp;
    private readonly Func<uint, Task<string>> _readLinkedWorkbook;
    private readonly Func<IntPtr, CopiedCells, Task<bool>> _isRangeSelected;
    private readonly Func<WindowCandidate, Task<string>> _readDocument;
    private readonly Func<string, string?> _readText;
    private readonly Func<string, bool> _fileExists;

    internal PinCopySource(Func<ClipboardCopyOrigin?>? find = null, Func<uint, SourceAppIdentity?>? readApp = null,
        Func<uint, Task<string>>? readLinkedWorkbook = null, Func<IntPtr, CopiedCells, Task<bool>>? isRangeSelected = null,
        Func<WindowCandidate, Task<string>>? readDocument = null, Func<string, string?>? readText = null,
        Func<string, bool>? fileExists = null)
    {
        _find = find ?? ClipboardCopyOrigin.Find;
        _readApp = readApp ?? new SourceAppResolver().Resolve;
        _readLinkedWorkbook = readLinkedWorkbook ?? ClipboardImageReader.ReadLinkedWorkbookAsync;
        _isRangeSelected = isRangeSelected ?? ExcelSelectionReader.IsCopiedRangeSelectedAsync;
        _readDocument = readDocument ?? ReadDocumentAsync;
        _readText = readText ?? ReadTextFile;
        _fileExists = fileExists ?? File.Exists;
    }

    /// <summary>
    /// Who wrote the clipboard, asked when the paste begins, before the user can switch windows. On the UI thread.
    /// </summary>
    internal ClipboardCopyOrigin? FindOrigin() => _find();

    /// <summary>
    /// The content to pin, with its source or the read that may find one. A copy of this application's own brings the
    /// source it was made with. On the UI thread, just before the pin opens.
    /// </summary>
    internal PinContent Attach(ClipboardImageReader.PinReadAttempt read, ClipboardCopyOrigin? origin)
    {
        PinContent content = read.Content!;
        if (content.Provenance.HasSource || content.PendingProvenance is not null) return content;
        // The owner and its window say nothing about a copy made after they were read.
        if (origin?.ClipboardVersion != read.ClipboardSequence) origin = _find();
        if (origin?.ClipboardVersion != read.ClipboardSequence) origin = null;

        CaptureProvenance page = CaptureProvenance.Create(url: read.HtmlSourceUrl);
        IReadOnlyList<string> files = page.HasSource ? [] : CopiedSource.LocalFiles(read.HtmlSourceUrl);
        string? text = content.OriginalText;
        if (page.HasSource) content = content.WithProvenance(page);
        if (origin is null && files.Count == 0) return content;
        return content with
        {
            PendingProvenance = Task.Run(() => page.HasSource
                ? Task.FromResult(NameBrowser(page, origin!))
                : FindFileAsync(files, text, origin)),
        };
    }

    // The page opens in the browser it was copied from. Another application may show pages without opening them.
    private CaptureProvenance NameBrowser(CaptureProvenance page, ClipboardCopyOrigin origin) =>
        _readApp(origin.ProcessId) is { } app && SourceAppLaunch.IsBrowser(app.Path) ? Name(app, url: page.Url) : page;

    private async Task<CaptureProvenance> FindFileAsync(IReadOnlyList<string> files, string? text, ClipboardCopyOrigin? origin)
    {
        SourceAppIdentity? app = origin is null ? null : _readApp(origin.ProcessId);
        string file = files.FirstOrDefault(Exists) ?? string.Empty;
        if (file.Length == 0 && origin is not null && app is not null && text is not null)
        {
            file = SourceDocument.AppId(app.Path) switch
            {
                "excel" => await FindWorkbookAsync(text, origin, app).ConfigureAwait(false),
                "notepad" or "notepad++" or "code" or "code - insiders" =>
                    await FindTextFileAsync(text, origin, app).ConfigureAwait(false),
                _ => string.Empty,
            };
        }
        return file.Length == 0 ? CaptureProvenance.None : Name(app, file: file);
    }

    private async Task<string> FindWorkbookAsync(string text, ClipboardCopyOrigin origin, SourceAppIdentity app)
    {
        string linked = await _readLinkedWorkbook(origin.ClipboardVersion).ConfigureAwait(false);
        if (Exists(linked)) return linked;
        // Without a file in the link, for example for a workbook kept online: the one in front, while the range is selected.
        if (origin.Window == IntPtr.Zero || CopiedCells.Read(text) is not { } cells
            || !await _isRangeSelected(origin.Window, cells).ConfigureAwait(false)) return string.Empty;
        string shown = await _readDocument(Candidate(origin, app)).ConfigureAwait(false);
        return Exists(shown) ? shown : string.Empty;
    }

    private async Task<string> FindTextFileAsync(string text, ClipboardCopyOrigin origin, SourceAppIdentity app)
    {
        if (origin.Window == IntPtr.Zero || !CopiedSource.IsIdentifying(text)) return string.Empty;
        string shown = await _readDocument(Candidate(origin, app)).ConfigureAwait(false);
        return Exists(shown) && _readText(shown) is { } document && CopiedSource.IsInText(document, text) ? shown : string.Empty;
    }

    private bool Exists(string path) => SourceDocument.FileExists(path, _fileExists);

    private static CaptureProvenance Name(SourceAppIdentity? app, string? url = null, string? file = null) =>
        CaptureProvenance.Create(url, file, app?.Name, app?.Path, appUserModelId: app?.AppUserModelId);

    private static WindowCandidate Candidate(ClipboardCopyOrigin origin, SourceAppIdentity app) =>
        new(origin.Window, RectD.Empty, origin.Title, ProcessId: origin.ProcessId, ClassName: origin.ClassName,
            Source: CaptureSourceDetails.Create(app.Name, app.Path, null, app.AppUserModelId));

    // The document a capture of the window would name, read with nothing on the screen waiting for it.
    private static async Task<string> ReadDocumentAsync(WindowCandidate window)
    {
        var sources = new WindowSourceService(waitForBusyProbe: true);
        IReadOnlyDictionary<IntPtr, WindowSourceSnapshot> shown = await sources.ReadAsync([window]).ConfigureAwait(false);
        if (shown.TryGetValue(window.Handle, out WindowSourceSnapshot? source) && source.DocumentPath.Length > 0)
            return source.DocumentPath;
        IReadOnlyDictionary<IntPtr, string> documents = await sources.ReadEditorDocumentsAsync([window]).ConfigureAwait(false);
        return documents.TryGetValue(window.Handle, out string? path) ? path : string.Empty;
    }

    // As an editor reads it: a byte order mark, else UTF-8, else the code page of Windows.
    internal static string? ReadTextFile(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length > MaxTextFileBytes) return null;
            using var bytes = new MemoryStream();
            file.CopyTo(bytes);
            try
            {
                bytes.Position = 0;
                using var reader = new StreamReader(bytes, new UTF8Encoding(false, throwOnInvalidBytes: true),
                    detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                return reader.ReadToEnd();
            }
            catch (DecoderFallbackException)
            {
                return CodePagesEncodingProvider.Instance.GetEncoding(0)?.GetString(bytes.ToArray());
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
