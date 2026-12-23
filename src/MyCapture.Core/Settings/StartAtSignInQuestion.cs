namespace MyCapture.Core.Settings;

/// <summary>
/// Local bookkeeping for the one-time "start MyCapture with Windows?" question on the capture card,
/// persisted in <c>settings.json</c>. Older builds ignore it.
/// </summary>
public sealed class StartAtSignInQuestionState
{
    /// <summary>The last local calendar day the app was used.</summary>
    public DateOnly? LastUseDay { get; set; }

    /// <summary>Distinct days of use, counted up to <see cref="StartAtSignInQuestionPolicy.RequiredUseDays"/>.</summary>
    public int UseDays { get; set; }

    /// <summary>When the question was put on screen. It is asked once, answered or not.</summary>
    public DateTimeOffset? ShownUtc { get; set; }

    /// <summary>
    /// When the user chose for themselves: on the question, in Settings or on the first-run welcome.
    /// </summary>
    public DateTimeOffset? AnsweredUtc { get; set; }

    public StartAtSignInQuestionState Clone() => (StartAtSignInQuestionState)MemberwiseClone();
}

/// <summary>Pure eligibility rules for the question; callers supply the day.</summary>
public static class StartAtSignInQuestionPolicy
{
    public const int RequiredUseDays = 3;

    /// <summary>Counts <paramref name="today"/> once. Returns whether the state changed.</summary>
    public static bool RecordUse(StartAtSignInQuestionState state, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(state);
        // Nothing reads past the threshold or an already settled question, so both stop writing.
        if (state.LastUseDay == today || state.UseDays >= RequiredUseDays
            || state.ShownUtc is not null || state.AnsweredUtc is not null) return false;
        state.LastUseDay = today;
        state.UseDays = Math.Max(state.UseDays, 0) + 1;
        return true;
    }

    public static bool ShouldAsk(StartAtSignInQuestionState state, bool launchAtLogin)
    {
        ArgumentNullException.ThrowIfNull(state);
        return !launchAtLogin && state.ShownUtc is null && state.AnsweredUtc is null
            && state.UseDays >= RequiredUseDays;
    }
}
