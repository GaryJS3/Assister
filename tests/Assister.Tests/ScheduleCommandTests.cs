using Assister.Contracts;
using Assister.Conversations;
using Assister.Intents;
using Assister.Modules.Reminders;
using Assister.Persistence;
using Assister.Satellites;
using Assister.Voice;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Assister.Tests;

public sealed class ScheduleCommandTests : IAsyncLifetime
{
    private readonly AssisterDbContext Database = new(new DbContextOptionsBuilder<AssisterDbContext>().UseSqlite("Data Source=:memory:").Options);
    private readonly LocalStore Store;
    private readonly ConversationCoordinator Coordinator;

    public ScheduleCommandTests()
    {
        Store = new(Database);
        var Config = new ConfigurationBuilder().Build();
        Coordinator = new(Database, new RequestCoordinator(new IntentClassifier(), null!, null!, null!,
            NullLogger<RequestCoordinator>.Instance, Timers: new(Store), Reminders: new(Store, Config)), new());
    }

    public async Task InitializeAsync()
    {
        await Database.Database.OpenConnectionAsync();
        await Database.Database.MigrateAsync();
    }
    public Task DisposeAsync() => Database.DisposeAsync().AsTask();

    private Task<RequestResult> Send(string Text, string Satellite = "office") =>
        Coordinator.ProcessAsync(new(Text, Satellite), default);

    [Theory]
    [InlineData("set a timer for 25 hours", "invalid-request")]
    [InlineData("cancel timer", "unavailable")]
    [InlineData("cancel reminder vitamins", "unavailable")]
    [InlineData("remind me to stretch every morning at 25", "invalid-request")]
    [InlineData("snooze that for 0 seconds", "invalid-request")]
    [InlineData("snooze that for ten minutes", "unavailable")]
    public async Task NonMutationsAreNotReportedAsSuccessfulCommands(string Text, string Outcome)
    {
        var Response = await Send(Text);
        Assert.Equal(Outcome, Response.Outcome);
        Assert.NotEqual(ReplyKind.Command, LiveFollowUp.From(Text, Response, false).Kind);
        Assert.Empty(await Store.QueryAsync("SELECT Id FROM Timers UNION SELECT Id FROM Reminders", default));
    }

    [Fact]
    public async Task AmbiguousCancellationBindsOnlyToThePreviousList()
    {
        await Send("set a tea timer for 10 minutes");
        await Send("set a pasta timer for 20 minutes");
        var Response = await Send("cancel timer");
        Assert.Equal("ambiguous", Response.Outcome);
        var Reply = LiveFollowUp.From("cancel timer", Response, false);
        Assert.Equal(ReplyKind.Clarification, Reply.Kind);
        Assert.Equal(15, Reply.Seconds);
        Assert.NotNull(Reply.Relevant("the second one"));
        Assert.Contains("pasta", Response.Response);
        await Store.ExecuteAsync("INSERT INTO Timers VALUES('new','toast','office',null,null,0,unixepoch()+30,'active')", default);
        var Changed = await Send("the second one");
        Assert.Equal("succeeded", Changed.Outcome);
        Assert.Equal("pasta", Assert.Single(await Store.QueryAsync("SELECT Name FROM Timers WHERE Status='cancelled'", default))[0]);
    }

    [Fact]
    public async Task NamedChoiceCompletesTheRequestedAdjustment()
    {
        await Send("set a 5 minute tea timer");
        await Send("set a 7 minute pasta timer");
        const string Command = "add two minutes to my timer";
        var Result = await Send(Command);
        Assert.Equal("ambiguous", Result.Outcome);
        Assert.NotNull(LiveFollowUp.From(Command, Result, false).Relevant("the tea timer"));
        Assert.Equal("succeeded", (await Send("the tea timer")).Outcome);
        var Times = await Store.QueryAsync("SELECT DueAt-CreatedAt FROM Timers", default);
        Assert.Equal(2, Times.Count);
        Assert.All(Times, Row => Assert.Equal("420", Row[0]));
    }

    [Fact]
    public async Task ListedTimerCannotBeRetargetedAfterChange()
    {
        await Send("set a 5 minute timer");
        await Send("set a 7 minute timer");
        var Response = await Send("what timers are running?");
        Assert.Equal("succeeded", Response.Outcome);
        Assert.NotNull(LiveFollowUp.From("what timers are running?", Response, false).Relevant("cancel the second one"));
        await Store.ExecuteAsync("UPDATE Timers SET DueAt=DueAt+10 WHERE DueAt-CreatedAt=420", default);
        Assert.Equal("unavailable", (await Send("cancel the second one")).Outcome);
        Assert.Equal(2, (await Store.QueryAsync("SELECT Id FROM Timers WHERE Status='active'", default)).Count);
        await Send("list timers");
        Assert.Equal("succeeded", (await Send("cancel the second one")).Outcome);
        Assert.Equal("430", Assert.Single(await Store.QueryAsync("SELECT DueAt-CreatedAt FROM Timers WHERE Status='cancelled'", default))[0]);
    }

    [Fact]
    public async Task AdjustmentsProtectExpiryDurationAndSatelliteOwnership()
    {
        await Send("set a five minute pasta timer");
        Assert.Equal("unavailable", (await Send("add five minutes to the pasta timer", "kitchen")).Outcome);
        Assert.Equal("succeeded", (await Send("add five minutes to the pasta timer")).Outcome);
        Assert.Equal("succeeded", (await Send("take 2 minutes off my pasta timer")).Outcome);
        Assert.Equal("invalid-request", (await Send("subtract ten minutes from the pasta timer")).Outcome);
        Assert.Equal("invalid-request", (await Send("add 24 hours to the pasta timer")).Outcome);
        Assert.Equal("480", Assert.Single(await Store.QueryAsync("SELECT DueAt-CreatedAt FROM Timers", default))[0]);
        await Store.ExecuteAsync("UPDATE Timers SET DueAt=0", default);
        Assert.Equal("unavailable", (await Send("add 5 minutes to my timer")).Outcome);
    }

    [Theory]
    [InlineData("remind me to take my medicine at eight", "PM", "20", "0", "take my medicine")]
    [InlineData("remind me to stretch daily at 8.", "A.M.", "8", "0", "stretch")]
    [InlineData("remind me to stretch daily at eight", "PM", "20", "0", "stretch")]
    [InlineData("set an alarm for 7:56 to leave", "p.m.", "19", "56", "leave")]
    public async Task ClockPeriodIsConsumedInTheSameConversation(string Request, string Answer, string Hour, string Minute, string Message)
    {
        var Response = await Send(Request);
        Assert.Equal("ambiguous", Response.Outcome);
        Assert.NotNull(LiveFollowUp.From(Request, Response, false).Relevant(Answer));
        Assert.Empty(await Store.QueryAsync("SELECT Id FROM Reminders", default));
        var Result = await Send(Answer);
        Assert.Equal("succeeded", Result.Outcome);
        Assert.Equal(Response.ConversationId, Result.ConversationId);
        Assert.Equal([Hour, Minute, Message], Assert.Single(await Store.QueryAsync("SELECT Hour,Minute,Message FROM Reminders", default)));
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("list timers")]
    public async Task UnansweredSelectionsExpireOnAnInterveningTurn(string Intervening)
    {
        var Response = await Send("remind me to call mom at 8");
        Assert.Equal("ambiguous", Response.Outcome);
        await Send(Intervening, "kitchen");
        var Conversation = await Database.Conversations.FindAsync(Response.ConversationId);
        Assert.NotNull(System.Text.Json.JsonSerializer.Deserialize<Assister.Tools.DeviceConversationContext>(Conversation!.DeviceContextJson)!.ReminderTime);
        await Send(Intervening);
        Assert.Null(System.Text.Json.JsonSerializer.Deserialize<Assister.Tools.DeviceConversationContext>(Conversation.DeviceContextJson)!.ReminderTime);
        Assert.Empty(await Store.QueryAsync("SELECT Id FROM Reminders", default));
    }

    [Theory]
    [InlineData("snooze that for ten minutes", 600, null, null)]
    [InlineData("snooze the pasta timer for 2 minutes", 120, "timer", "pasta")]
    [InlineData("snooze reminder to drink water for an hour", 3600, "reminder", "drink water")]
    [InlineData("snooze my timer for 30 seconds", 30, "timer", "")]
    public void SnoozingIsBoundedAndCanSpecifyAnAlert(string Request, int Seconds, string? Kind, string? Name)
    {
        Assert.True(SnoozeCommand.TryParse(Request, out var Duration, out var Target));
        Assert.Equal(TimeSpan.FromSeconds(Seconds), Duration);
        Assert.Equal(Kind, Target?.Kind);
        Assert.Equal(Name, Target?.Name);
    }

    [Fact]
    public async Task PauseFiltersBySpeakerAndLocalMorningAndSkipsMissedRecurrences()
    {
        await Send("remind me to stretch every morning at 8");
        await Send("remind me to read daily at 20:00");
        await Send("remind me to stretch every morning at 8", "kitchen");
        await Store.ExecuteAsync("UPDATE Reminders SET NextDueAt=0 WHERE Message='stretch'", default);
        Assert.Equal("succeeded", (await Send("pause my morning reminders until Monday")).Outcome);
        var Row = Assert.Single(await Store.QueryAsync("""
            SELECT r.Message,r.SatelliteId,p.ResumeAt FROM Reminders r JOIN ReminderPauses p ON p.ReminderId=r.Id
            """, default));
        Assert.Equal("stretch", Row[0]);
        Assert.Equal("office", Row[1]);
        var Deadline = DateTimeOffset.FromUnixTimeSeconds(long.Parse(Row[2]));
        var Zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        Assert.Equal(DayOfWeek.Monday, TimeZoneInfo.ConvertTime(Deadline, Zone).DayOfWeek);
        await ReminderPauses.ResumeDueAsync(Store, Deadline.AddSeconds(-1), default);
        Assert.Contains("paused", (await Send("list reminders")).Response);
        await ReminderPauses.ResumeDueAsync(Store, Deadline, default);
        Assert.Empty(await Store.QueryAsync("SELECT ReminderId FROM ReminderPauses", default));
        var Next = Assert.Single(await Store.QueryAsync("SELECT NextDueAt FROM Reminders WHERE SatelliteId='office' AND Message='stretch'", default));
        Assert.Equal(Deadline.AddHours(8).ToUnixTimeSeconds(), long.Parse(Next[0]));
    }

    [Fact]
    public async Task ManualResumeAndCancellationCleanUpPausedOneTimeReminders()
    {
        await Send("remind me in ten minutes to drink water");
        await Send("pause reminder to drink water");
        await Store.ExecuteAsync("UPDATE Reminders SET NextDueAt=0", default);
        Assert.Equal("unavailable", (await Send("resume reminders", "kitchen")).Outcome);
        Assert.Equal("succeeded", (await Send("resume my reminders")).Outcome);
        Assert.Empty(await Store.QueryAsync("SELECT ReminderId FROM ReminderPauses", default));
        Assert.Equal("0", Assert.Single(await Store.QueryAsync("SELECT NextDueAt FROM Reminders", default))[0]);
        await Send("pause reminders");
        Assert.Equal("succeeded", (await Send("cancel reminder drink water")).Outcome);
        Assert.Empty(await Store.QueryAsync("SELECT ReminderId FROM ReminderPauses", default));
    }
}
