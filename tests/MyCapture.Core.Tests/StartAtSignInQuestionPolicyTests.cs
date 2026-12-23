using System.Text.Json;
using MyCapture.Core.Settings;
using MyCapture.Core.Serialization;
using Xunit;

namespace MyCapture.Core.Tests;

public sealed class StartAtSignInQuestionPolicyTests
{
    private static readonly DateOnly Day = new(2026, 12, 24);

    [Fact]
    public void TheQuestionIsDueOnTheThirdDistinctDayOfUse()
    {
        var state = new StartAtSignInQuestionState();
        Assert.True(StartAtSignInQuestionPolicy.RecordUse(state, Day));
        Assert.False(StartAtSignInQuestionPolicy.RecordUse(state, Day));
        Assert.True(StartAtSignInQuestionPolicy.RecordUse(state, Day.AddDays(5)));
        Assert.False(StartAtSignInQuestionPolicy.ShouldAsk(state, launchAtLogin: false));
        Assert.True(StartAtSignInQuestionPolicy.RecordUse(state, Day.AddDays(9)));
        Assert.True(StartAtSignInQuestionPolicy.ShouldAsk(state, launchAtLogin: false));
        Assert.False(StartAtSignInQuestionPolicy.ShouldAsk(state, launchAtLogin: true));
        Assert.False(StartAtSignInQuestionPolicy.RecordUse(state, Day.AddDays(10)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AShownOrAnsweredQuestionIsNeverDueAgain(bool answered)
    {
        var state = new StartAtSignInQuestionState { UseDays = 3, LastUseDay = Day };
        if (answered) state.AnsweredUtc = DateTimeOffset.UnixEpoch;
        else state.ShownUtc = DateTimeOffset.UnixEpoch;
        Assert.False(StartAtSignInQuestionPolicy.ShouldAsk(state, launchAtLogin: false));
    }

    [Fact]
    public void TheStateSurvivesACloneAndASettingsRoundTripAndAnOlderFileStartsEmpty()
    {
        var settings = new AppSettings();
        settings.StartAtSignInQuestion.LastUseDay = Day;
        settings.StartAtSignInQuestion.UseDays = 2;
        settings.StartAtSignInQuestion.ShownUtc = DateTimeOffset.UnixEpoch;
        settings.StartAtSignInQuestion.AnsweredUtc = DateTimeOffset.UnixEpoch;

        AppSettings clone = settings.DeepClone();
        Assert.NotSame(settings.StartAtSignInQuestion, clone.StartAtSignInQuestion);
        AppSettings read = JsonSerializer.Deserialize<AppSettings>(
            JsonSerializer.Serialize(clone, JsonDefaults.Readable), JsonDefaults.Readable)!;

        Assert.Equal(Day, read.StartAtSignInQuestion.LastUseDay);
        Assert.Equal(2, read.StartAtSignInQuestion.UseDays);
        Assert.Equal(DateTimeOffset.UnixEpoch, read.StartAtSignInQuestion.ShownUtc);
        Assert.Equal(DateTimeOffset.UnixEpoch, read.StartAtSignInQuestion.AnsweredUtc);
        Assert.Equal(0, JsonSerializer.Deserialize<AppSettings>("{}", JsonDefaults.Readable)!.StartAtSignInQuestion.UseDays);
        Assert.NotNull(JsonSerializer.Deserialize<AppSettings>("{\"startAtSignInQuestion\":null}", JsonDefaults.Readable)!.StartAtSignInQuestion);
    }
}
