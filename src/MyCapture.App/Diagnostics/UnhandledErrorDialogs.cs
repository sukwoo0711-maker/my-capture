using Microsoft.Extensions.Logging;
using MyCapture.App.Themes;

namespace MyCapture.App.Diagnostics;

/// <summary>
/// Shows unexpected errors one dialog at a time. A timer or a redraw that keeps failing raises the same error
/// many times a second: the open dialog counts it, and once that dialog is closed the error stays in the log
/// for as long as it keeps coming back.
/// </summary>
/// <remarks>Dispatcher thread only. The caller logs every error first, whatever this type does with it.</remarks>
internal sealed class UnhandledErrorDialogs(TimeProvider? time = null)
{
    /// <summary>An error that kept coming back may be shown again after this long without it.</summary>
    internal static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(10);

    /// <summary>Other errors that wait for the open dialog. Any beyond these are only logged.</summary>
    internal const int WaitingLimit = 3;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly List<Entry> _waiting = [];
    private readonly Dictionary<ErrorKey, (long Last, bool KeepsComing)> _shown = [];
    private Entry? _open;

    /// <summary>Shows one error and returns when the person closed it.</summary>
    internal Action<Entry> Show { get; init; } = static entry => ThemedDialog.ShowUnhandled(entry.Error, opening: dialog =>
    {
        if (entry.Repeats > 0) dialog.ShowRepeats(entry.Repeats);
        entry.Repeated += dialog.ShowRepeats;
    });

    internal void Report(Exception error)
    {
        SafeErrorRecord record = SafeErrorRecord.From(default, LogLevel.Error, 0, null, null, error);
        var key = new ErrorKey(record.ExceptionType, record.HResult,
            record.AppFrame == SafeLogLine.Unknown ? record.StackSignature : record.AppFrame);
        if (_open?.Key == key) _open.Repeat();
        else if (_waiting.Find(entry => entry.Key == key) is { } waiting) waiting.Repeat();
        else if (IsOldNews(key)) return;
        else if (_open is null) ShowInTurn(new Entry(key, error));
        else if (_waiting.Count < WaitingLimit) _waiting.Add(new Entry(key, error));
    }

    private void ShowInTurn(Entry entry)
    {
        while (true)
        {
            _open = entry;
            try { Show(entry); }
            finally { _open = null; }
            // The dialog is modal, so an error that came back while it was open did not wait for the person.
            bool again = entry.Repeats > 0 || _shown.TryGetValue(entry.Key, out var earlier) && earlier.KeepsComing;
            _shown[entry.Key] = (_time.GetTimestamp(), again);
            if (_waiting.Count == 0) return;
            entry = _waiting[0];
            _waiting.RemoveAt(0);
        }
    }

    /// <summary>
    /// The first return after a closed dialog is shown: the person may have tried the same thing again.
    /// From the second one on it is an error that comes back whenever its dialog is closed.
    /// </summary>
    private bool IsOldNews(ErrorKey key)
    {
        if (!_shown.TryGetValue(key, out var seen)) return false;
        if (_time.GetElapsedTime(seen.Last) >= QuietPeriod)
        {
            _shown.Remove(key);
            return false;
        }
        _shown[key] = (_time.GetTimestamp(), true);
        return seen.KeepsComing;
    }

    /// <summary>
    /// Same type, code and place. The message is left out: it can hold a number that changes each time. The place
    /// is the first frame of the app; the whole stack changes when the runtime compiles a busy path again and
    /// inlines framework frames, so it only stands in for an error without a frame of the app.
    /// </summary>
    internal readonly record struct ErrorKey(string Type, int? HResult, string Place);

    /// <summary>An error on its way to the person, and how often it came back since.</summary>
    internal sealed class Entry(ErrorKey key, Exception error)
    {
        internal ErrorKey Key { get; } = key;
        internal Exception Error { get; } = error;
        internal int Repeats { get; private set; }
        internal event Action<int>? Repeated;

        internal void Repeat()
        {
            Repeats++;
            Repeated?.Invoke(Repeats);
        }
    }
}
