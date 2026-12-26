using Assister.Contracts;
using Assister.Diagnostics;
using Assister.Voice;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net.Http.Json;
using System.Text.Json;

namespace Assister.Tests;

public sealed class LiveHistoryTests
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 6, 0, 0, TimeSpan.Zero);
    private const string Question = "What was the highest outdoor temperature yesterday?";

    [Fact]
    public async Task MissingEvidenceCannotLeaveAStageReportingSuccess()
    {
        using var Http = new HttpClient(new MissingEvidence()) { BaseAddress = new("https://example.invalid/") };
        var Coordinator = new LiveAssistantCoordinator(Http, NullLogger<LiveAssistantCoordinator>.Instance,
            new(Zone, "sensor.outdoor", null));
        var Answer = await Coordinator.ProcessAsync(new(Question, "office", "office"), default);
        Assert.Equal("unavailable", Answer.Outcome);
        Assert.Equal(Answer.Response, Answer.SpokenResponse);
        Assert.DoesNotContain("85", Answer.Response);
    }

    private sealed class MissingEvidence : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage Request, CancellationToken Token) =>
            Task.FromResult(Request.Method == HttpMethod.Get ? new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)
                : new HttpResponseMessage { Content = JsonContent.Create(new RequestResult("85 degrees.", Guid.NewGuid(),
                    "language-model", Guid.NewGuid(), "succeeded", [], null, 0)) });
    }

    [Theory]
    [InlineData("What's the temperature in the office right now?", "sensor.room")]
    [InlineData("What is the temperature here?", "sensor.room")]
    [InlineData("What is the temperature right now?", "sensor.room")]
    [InlineData("What's the office temperature?", "sensor.room")]
    [InlineData("What's the outdoor temperature?", "sensor.outside")]
    [InlineData("What is the temperature outside now?", "sensor.outside")]
    [InlineData("What is the temperature in the kitchen?", null)]
    [InlineData("What's the temperature in the office yesterday?", null)]
    [InlineData("What is the temperature and turn off the lights?", null)]
    [InlineData("What was the highest outdoor temperature yesterday?", null)]
    public void CurrentReadIsScopedToConfiguredSensor(string Question, string? Expected)
    {
        var Settings = new LiveHistorySettings(Zone, "sensor.outside", null, "sensor.room");
        Assert.Equal(Expected, Settings.CurrentTemperature(new(Question, Area: "office"))?.Sensor);
    }

    [Fact]
    public void FollowUpsOnlyExpandThePreviousMeasurement()
    {
        Assert.Equal("What was the lowest outdoor temperature yesterday?",
            LiveHistoryQuery.FollowUp(Question, "And what was the lowest?"));
        Assert.Null(LiveHistoryQuery.FollowUp("How much solar yesterday?", "And what was the lowest?"));
        Assert.Null(LiveHistoryQuery.FollowUp(Question, "What about the lowest and turn on the fan?"));
        Assert.Null(LiveHistoryQuery.Parse("How much solar energy will we produce tomorrow?", Zone, Now));
    }

    [Theory]
    [InlineData(3, 9, 23)]
    [InlineData(11, 2, 25)]
    public void LocalDayUsesBothMidnightOffsets(int Month, int Day, int Hours)
    {
        var Query = LiveHistoryQuery.Parse(Question, Zone, new(2026, Month, Day, 12, 0, 0, TimeSpan.Zero))!;
        Assert.Equal(TimeSpan.FromHours(Hours), Query.End - Query.Start);
    }

    [Fact]
    public void ReadsVerifiedExtremaInLocalTimeAndRejectsUnrelatedRuns()
    {
        var Query = LiveHistoryQuery.Parse(Question, Zone, Now)!;
        var Request = new UserRequest(Question, "office");
        var Result = new RequestResult("5:29 PM", Guid.NewGuid(), "language-model", Guid.NewGuid(), "succeeded", [], null, 1);
        var Run = History(Request, Result, new[] {
            new { entity_id = "sensor.station", start = Query.Start, end = Query.End.AddSeconds(-1), maximum = 81.5, unit = "°F", maximum_at = "2026-12-22T16:58:50Z" },
            new { entity_id = "sensor.hvac", start = Query.Start, end = Query.End.AddSeconds(-1), maximum = 82.4, unit = "°F", maximum_at = "2026-12-22T17:29:17Z" }
        });
        Assert.Equal("Yesterday's maximum outdoor temperature was 82.4 degrees Fahrenheit at 12:29 PM.",
            Query.Format(Run, Request, Result));
        Assert.Null(Query.Format(Run with { SatelliteId = "kitchen" }, Request, Result));
        Assert.Null(Query.Format(Run with { RunId = Guid.NewGuid() }, Request, Result));
        Assert.Null(Query.Format(Run with { ConversationId = Guid.NewGuid() }, Request, Result));
        Assert.Null((Query with { Start = Query.Start.AddDays(-1) }).Format(Run, Request, Result));
        var Weather = Query.WithSensors(new(Zone, "sensor.station", null));
        Assert.Contains("sensor.station", Weather.Metadata().Text);
        Assert.Equal("Yesterday's maximum outdoor temperature was 81.5 degrees Fahrenheit at 11:58 AM.",
            Weather.Format(Run, Request, Result));
        Assert.Null(Query.WithSensors(new(Zone, "sensor.missing", null)).Format(Run, Request, Result));
    }

    [Fact]
    public void SolarUsesCounterIncreaseOnly()
    {
        var Request = new UserRequest("How much solar energy did we produce yesterday?");
        var Query = LiveHistoryQuery.Parse(Request.Message, Zone, Now)!;
        Assert.Contains("2026-12-22T00:00:00-05:00", Query.Metadata().Text);
        var Result = new RequestResult("answer", Guid.NewGuid(), "language-model", Guid.NewGuid(), "succeeded", [], null, 1);
        var Row = new { start = Query.Start, end = Query.End, entity_id = "sensor.test_accumulated_solar_generation",
            unit = "kWh", sum = 9000, counter_increase = 12.3 };
        Assert.Equal("Yesterday you generated 12.3 kilowatt-hours of solar energy.",
            Query.Format(History(Request, Result, new[] { Row }), Request, Result));
        Assert.Null(Query.Format(History(Request, Result, new[] { Row with { entity_id = "sensor.load" } }), Request, Result));
        Assert.Null(Query.Format(History(Request, Result, new[] { Row with { unit = "W" } }), Request, Result));
        Assert.Null(Query.Format(History(Request, Result, new[] { Row, Row }), Request, Result));
    }

    private static DiagnosticRun History(UserRequest Request, RequestResult Result, object Output) =>
        new(Result.RunId, "debug", Now, Now, 1, "succeeded", Request.SatelliteId, null, null, Result.ConversationId,
            null, Request.Message, Result.Response, null, Result.HandledBy,
            [new(Guid.NewGuid(), null, 1, "ToolCall", "ha_get_history", "succeeded", Now, 1, "", null,
                JsonSerializer.SerializeToElement(Output), null, false, false)]);
}
