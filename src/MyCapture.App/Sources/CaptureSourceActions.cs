using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using MyCapture.Core.Capture;
using MyCapture.Core.Localization;
using MyCapture.Platform.Capture;

namespace MyCapture.App.Sources;

/// <summary>Source actions shared by the library, editor and pins, with injectable desktop boundaries.</summary>
internal sealed class CaptureSourceActions
{
    private readonly Action<ProcessStartInfo> _launch;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, bool> _directoryExists;
    private readonly Action<string> _copy;
    private readonly string _explorerPath;
    private readonly string _textEditorPath;
    private readonly Func<CaptureProvenance, IReadOnlyList<SourceAppWindow>> _openWindows;
    private readonly Action<IntPtr> _bringForward;
    private readonly Action<string, string> _showPlace;

    internal static CaptureSourceActions Default { get; } = new();

    internal CaptureSourceActions(Action<ProcessStartInfo>? launch = null, Func<string, bool>? fileExists = null,
        Func<string, bool>? directoryExists = null, Action<string>? copy = null, string? windowsDirectory = null,
        Func<CaptureProvenance, IReadOnlyList<SourceAppWindow>>? openWindows = null, Action<IntPtr>? bringForward = null,
        Action<string, string>? showPlace = null)
    {
        // An injected launcher stands for the desktop, so the real windows stay untouched unless they are injected too.
        _openWindows = openWindows ?? (launch is null
            ? source => SourceAppWindows.Read(source.AppExecutablePath, source.AppUserModelId) : _ => []);
        _showPlace = showPlace ?? (launch is null
            ? static (path, place) => _ = ExcelDocumentPlace.ShowAsync(path, place) : static (_, _) => { });
        _bringForward = bringForward ?? SourceAppWindows.BringForward;
        _launch = launch ?? (start => Process.Start(start)?.Dispose());
        _fileExists = fileExists ?? File.Exists;
        _directoryExists = directoryExists ?? Directory.Exists;
        _copy = copy ?? ClipboardWriter.SetText;
        string windows = windowsDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        _explorerPath = Path.Combine(windows, "explorer.exe");
        _textEditorPath = Path.Combine(windows, "System32", "notepad.exe");
    }

    internal async Task<string> OpenAsync(CaptureProvenance source)
    {
        if (!source.HasSource) return string.Empty;
        if (source.Kind == CaptureProvenanceKind.Web)
        {
            // The browser the page was captured in, while it is installed; otherwise the default browser.
            ProcessStartInfo? page = source.AppExecutablePath.Length == 0
                ? SourceAppLaunch.CreateUrl(source.Url, null)
                : await Task.Run(() => SourceAppLaunch.CreateUrl(source.Url, source.AppExecutablePath, _fileExists));
            return Launch(page, "Library.SourcePage.OpenFailed");
        }
        if (source.Kind == CaptureProvenanceKind.App)
        {
            if (!source.CanOpen) return UiText.Get("Source.AppMissing");
            // The window the capture came from while it is open. Otherwise the executable, or a Store app by
            // its ID once an update has replaced the executable's folder.
            (bool shown, ProcessStartInfo? app) = await Task.Run(() => ShowOpenWindow(source) ? (true, null)
                : (false, SourceAppLaunch.CreateApp(source.AppExecutablePath, source.AppUserModelId, _explorerPath, _fileExists)));
            if (shown) return string.Empty;
            return app is null ? UiText.Get("Source.AppMissing") : Launch(app, "Source.AppOpenFailed");
        }

        return await Task.Run(() =>
        {
            string path = source.DocumentPath;
            if (!SourceDocument.IsFileSource(source.AppExecutablePath) && DirectoryExists(path))
                return Launch(SourceDocument.CreateOpenFolderStartInfo(path, _explorerPath, selectFile: false), "Library.Source.OpenFolderFailed");
            if (!FileExists(path)) return UiText.Get("Library.Source.FileMissing");
            // The captured application when it is a known document application; otherwise the safe plan.
            string failure = Launch(SourceDocument.CreateOpenStartInfo(path, _textEditorPath, _fileExists, source.AppExecutablePath),
                "Library.Source.OpenFileFailed");
            // On its own time once the workbook is there; the document is open either way.
            if (failure.Length == 0 && source.DocumentPlace.Length > 0) _showPlace(path, source.DocumentPlace);
            return failure;
        });
    }

    private bool ShowOpenWindow(CaptureProvenance source)
    {
        IntPtr window = SourceAppWindows.Choose(_openWindows(source), source.WindowTitle);
        if (window == IntPtr.Zero) return false;
        _bringForward(window);
        return true;
    }

    internal Task<string> OpenLocationAsync(CaptureProvenance source, bool allowMissingParent = false) => Task.Run(() =>
    {
        string path = source.DocumentPath;
        if (path.Length == 0) return string.Empty;
        bool document = SourceDocument.IsFileSource(source.AppExecutablePath);
        bool file = FileExists(path);
        bool directory = !document && !file && DirectoryExists(path);
        if (!file && !directory && allowMissingParent)
        {
            string parent = CaptureSourceText.NormalizeLocalPath(Path.GetDirectoryName(path));
            if (parent.Length > 0 && DirectoryExists(parent))
            {
                path = parent;
                directory = true;
            }
        }
        if (!file && !directory)
            return UiText.Get(document ? "Library.Source.FileMissing" : "Library.Source.FolderMissing");
        return Launch(SourceDocument.CreateOpenFolderStartInfo(path, _explorerPath, selectFile: file), "Library.Source.OpenFolderFailed");
    });

    internal enum SourceFolderTargetKind { Missing, Folder, File }
    internal readonly record struct SourceFolderTarget(SourceFolderTargetKind Kind, string Path);

    internal SourceFolderTarget ResolveFolderTarget(string path)
    {
        string normalized = CaptureSourceText.NormalizeLocalPath(path);
        if (normalized.Length == 0) return new(SourceFolderTargetKind.Missing, string.Empty);
        if (DirectoryExists(normalized)) return new(SourceFolderTargetKind.Folder, normalized);
        if (FileExists(normalized)) return new(SourceFolderTargetKind.File, normalized);
        return new(SourceFolderTargetKind.Missing, normalized);
    }

    internal string CopyUrl(string url) => Copy(SourcePageUrl.Normalize(url), "Library.SourcePage.Copied", "Library.SourcePage.CopyFailed");
    internal string CopyPath(string path) => Copy(CaptureSourceText.NormalizeLocalPath(path), "Library.Source.PathCopied", "Library.Source.CopyPathFailed");

    private string Copy(string value, string success, string failure)
    {
        if (value.Length == 0) return string.Empty;
        try { _copy(value); return UiText.Get(success); }
        catch (ExternalException) { return UiText.Get(failure); }
    }

    private string Launch(ProcessStartInfo? start, string failure)
    {
        if (start is null) return UiText.Get(failure);
        try { _launch(start); return string.Empty; }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        { return UiText.Get(failure); }
    }

    private bool FileExists(string path) => SourceDocument.FileExists(path, _fileExists);

    private bool DirectoryExists(string path)
    {
        try { return _directoryExists(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return false; }
    }
}
