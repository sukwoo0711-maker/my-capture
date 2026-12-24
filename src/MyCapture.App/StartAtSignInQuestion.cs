using Microsoft.Extensions.Logging;
using MyCapture.Core.Settings;

namespace MyCapture.App;

/// <summary>
/// The one-time question on the capture card: "start MyCapture with Windows?". It counts the days the
/// app is used, decides when the question is due (<see cref="StartAtSignInQuestionPolicy"/>) and records
/// that it was shown or answered. Writes go to the background saver, so the card path waits on nothing.
/// </summary>
/// <param name="mayAsk">Whether there is anything to ask on this PC (<see cref="CanBeAsked"/>). Otherwise nothing is counted either.</param>
internal sealed class StartAtSignInQuestion(bool mayAsk, Func<AppSettings> settings, Action<AppSettings> saveInBackground,
    Action<Action> deferWrite, ILogger log, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private bool _writeQueued;

    /// <summary>The question had its turn today, so the Store rating invitation waits for another day.</summary>
    internal bool ShownToday => settings().StartAtSignInQuestion.ShownUtc is { } shown && LocalDay(shown) == Today;

    private DateOnly Today => DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);

    /// <summary>
    /// Only the Store build starts out without sign-in start. Everywhere else it is on until someone turns it
    /// off, and that answer stands.
    /// </summary>
    internal static bool CanBeAsked(IStartupRegistration? registration) =>
        registration is PackagedStartupRegistration store && store.CanTurnOn();

    /// <summary>One successful use today. Nothing is counted during the first run.</summary>
    internal void RecordUse()
    {
        AppSettings current = settings();
        if (mayAsk && !current.General.IsFirstRun && StartAtSignInQuestionPolicy.RecordUse(current.StartAtSignInQuestion, Today))
            QueueWrite();
    }

    /// <summary>
    /// Takes the card's place for the question, counting today's use. Not while sign-in start is already
    /// on, nor on a day that already showed the rating invitation. The caller calls
    /// <see cref="NoteShown"/> once the card is on screen, or <see cref="Withdraw"/> if it never was.
    /// </summary>
    internal bool TryOffer()
    {
        RecordUse();
        AppSettings current = settings();
        if (!mayAsk || current.General.IsFirstRun
            || !StartAtSignInQuestionPolicy.ShouldAsk(current.StartAtSignInQuestion, current.General.LaunchAtLogin)
            || current.StoreRating.InvitationShownUtc is { } rated && LocalDay(rated) == Today) return false;
        current.StartAtSignInQuestion.ShownUtc = _clock.GetUtcNow();
        return true;
    }

    internal void NoteShown() => QueueWrite();

    /// <summary>The card never showed, or its capture failed: the question is still to be asked.</summary>
    internal void Withdraw()
    {
        settings().StartAtSignInQuestion.ShownUtc = null;
        QueueWrite();
    }

    /// <summary>The user pressed one of the question's buttons.</summary>
    internal void Answer()
    {
        settings().StartAtSignInQuestion.AnsweredUtc ??= _clock.GetUtcNow();
        Save();
    }

    /// <summary>Exit: hands a write still waiting for the idle UI to the background saver now.</summary>
    internal void Flush()
    {
        if (_writeQueued) Save();
    }

    private DateOnly LocalDay(DateTimeOffset instant) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, _clock.LocalTimeZone).DateTime);

    private void QueueWrite()
    {
        if (_writeQueued) return;
        _writeQueued = true;
        deferWrite(Flush);
    }

    private void Save()
    {
        _writeQueued = false;
        AppSettings current = settings();
        if (current.General.IsFirstRun) return;
        try { saveInBackground(current); }
        catch (Exception ex) { log.LogWarning(ex, "Could not save the start-at-sign-in question state"); }
    }
}
