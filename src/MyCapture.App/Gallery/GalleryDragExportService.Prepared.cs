using System.Windows;

namespace MyCapture.App.Gallery;

internal sealed partial class GalleryDragExportService
{
    /// <summary>
    /// The files of one drag. Its captures are protected from the start and the copies are written in the
    /// background, so only a target that asks for the files waits for the disk. Files a target was given
    /// stay for the two-day cleanup: browsers and messengers open them after the drop has returned.
    /// </summary>
    internal sealed class PreparedDrag(Func<CancellationToken, string[]> copy, Action discard,
        Func<bool> isCurrent, List<IDisposable> leases) : IDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();
        private Task<string[]>? _copying;
        private bool _published;
        private bool _dropped;
        private bool _takenAfterDrop;
        private bool _closed;

        internal IReadOnlyList<string> Paths => _copying is { IsCompletedSuccessfully: true } done ? done.Result : [];

        /// <summary>Why a target did not get the files it asked for.</summary>
        internal Exception? Failure { get; private set; }

        // The worker never needs the owner thread, so the owner can wait for it inside a drop.
        internal Task<string[]> StartCopying() => _copying ??= Task.Run(() => copy(_cancellation.Token));

        /// <summary>Keeps the files although the gesture is over.</summary>
        internal void MarkPublished() => _published = true;

        /// <summary>The button was released over a target, which asks for the files from now on to take them.</summary>
        internal void MarkDropped() => _dropped = true;

        /// <summary>
        /// The target answered that it took nothing. Browsers read the files while the pointer only passes over
        /// them, so a request before the drop does not mean more. One at the drop does: some programs take the
        /// files and answer this all the same.
        /// </summary>
        internal void MarkUnused() => _published = _takenAfterDrop;

        /// <summary>Hands the files to the target that asked for them, or null when they cannot be written.</summary>
        internal string[]? Deliver()
        {
            if (_closed && !_published) return null;
            try
            {
                string[] files = StartCopying().GetAwaiter().GetResult();
                if (!_closed && !isCurrent()) throw new InvalidOperationException("A capture changed during export.");
                _published = true;
                _takenAfterDrop |= _dropped;
                return files;
            }
            catch (Exception ex)
            {
                Failure ??= ex;
                return null;
            }
        }

        /// <summary>
        /// Ends the drag. Copies that nobody took are removed off this thread; the captures are released on
        /// the calling thread, which owns them, once nothing reads them any more.
        /// </summary>
        internal async Task CloseAsync()
        {
            if (!BeginClosing()) return;
            if (_copying is not null) await Task.Run(FinishFiles);
            ReleaseCaptures();
        }

        public void Dispose()
        {
            if (!BeginClosing()) return;
            if (_copying is not null) FinishFiles();
            ReleaseCaptures();
        }

        private bool BeginClosing()
        {
            if (_closed) return false;
            _closed = true;
            if (_published) _ = StartCopying();
            else _cancellation.Cancel();
            return true;
        }

        private void FinishFiles()
        {
            try { _copying!.GetAwaiter().GetResult(); }
            catch (Exception ex)
            {
                if (_published) Failure ??= ex;
                _published = false;
            }
            if (!_published) discard();
        }

        private void ReleaseCaptures()
        {
            foreach (IDisposable lease in leases) lease.Dispose();
            leases.Clear();
        }
    }

    /// <summary>
    /// The data of a running drag. <paramref name="offered"/> already names every format; the paths are
    /// filled in when a target asks for them.
    /// </summary>
    internal static DataObject DeferFiles(DataObject offered, PreparedDrag drag) => new(new DeferredFiles(offered, drag));

    private sealed class DeferredFiles(DataObject offered, PreparedDrag drag) : IDataObject
    {
        public object? GetData(string format, bool autoConvert)
        {
            // FileName and FileNameW are the older names for the same list.
            if (format == DataFormats.FileDrop || format is "FileName" or "FileNameW")
            {
                if (drag.Deliver() is not { } files) return null;
                offered.SetData(DataFormats.FileDrop, files);
            }
            return offered.GetData(format, autoConvert);
        }

        public object? GetData(string format) => GetData(format, autoConvert: true);
        public object? GetData(Type format) => GetData(format.FullName!, autoConvert: true);
        public bool GetDataPresent(string format, bool autoConvert) => offered.GetDataPresent(format, autoConvert);
        public bool GetDataPresent(string format) => offered.GetDataPresent(format);
        public bool GetDataPresent(Type format) => offered.GetDataPresent(format);
        public string[] GetFormats(bool autoConvert) => offered.GetFormats(autoConvert);
        public string[] GetFormats() => offered.GetFormats();
        public void SetData(object data) => offered.SetData(data);
        public void SetData(string format, object data) => offered.SetData(format, data);
        public void SetData(Type format, object data) => offered.SetData(format, data);
        public void SetData(string format, object data, bool autoConvert) => offered.SetData(format, data, autoConvert);
    }
}
