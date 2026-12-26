using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Assister.Modules.Briefings;
using Assister.Modules.HomeAssistant;
using Assister.Tools;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;

namespace Assister.Tests;

public sealed class RoomTemperatureHistoryTests
{
    // Wednesday evening in New York, just after midnight UTC on Thursday.
    private static readonly DateTimeOffset Now = new(2025, 1, 16, 0, 40, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private const string Maximum = "What was the maximum office temperature in the last hour?";
    private const string Today = "How hot has it been in my office today?";
    private const string Hottest = "When was it the hottest in my office this week?";
    private const string Week = "How hot did the office get this week?";
    private const string Mapped = "sensor.desk_probe";

    [Theory]
    [InlineData("How hot did it get in my office?", "2025-01-15T05:00:00Z")]
    [InlineData(Maximum, "2025-01-15T23:40:00Z")]
    [InlineData(Today, "2025-01-15T05:00:00Z")]
    [InlineData(Hottest, "2025-01-13T05:00:00Z")]
    [InlineData(Week, "2025-01-13T05:00:00Z")]
    public async Task MaximumUsesMappedProbeAndLocalCalendarBoundaries(string Question, string Start)
    {
        using var App = new Fixture();
        var Result = await App.Ask(Question, Now);
        Assert.Equal("succeeded", Result!.Outcome);
        Assert.Contains("75 degrees Fahrenheit", Result.Response);
        if (Question == "How hot did it get in my office?") Assert.Contains("today", Result.Response);
        if (Question == Hottest) Assert.Contains("7:17 PM", Result.Response);
        Assert.Equal((Instant(Start), Now), Assert.Single(App.History.Reads));
    }

    [Theory]
    [InlineData(Maximum, "2025-03-09T03:20:00-04:00", "2025-03-09T01:20:00-05:00")]
    [InlineData(Maximum, "2025-11-02T01:20:00-05:00", "2025-11-02T01:20:00-04:00")]
    [InlineData(Today, "2025-03-09T03:20:00-04:00", "2025-03-09T00:00:00-05:00")]
    [InlineData(Today, "2025-11-02T01:20:00-05:00", "2025-11-02T00:00:00-04:00")]
    [InlineData(Week, "2025-03-09T03:20:00-04:00", "2025-03-03T00:00:00-05:00")]
    [InlineData(Week, "2025-11-02T01:20:00-05:00", "2025-10-27T00:00:00-04:00")]
    public async Task ClockChangesRespectElapsedHoursAndLocalMidnight(string Question, string End, string Start)
    {
        using var App = new Fixture();
        var Result = await App.Ask(Question, Instant(End));
        Assert.Equal("succeeded", Result!.Outcome);
        Assert.Equal((Instant(Start), Instant(End)), Assert.Single(App.History.Reads));
    }

    [Theory]
    [InlineData("F", "68 degrees Fahrenheit")]
    [InlineData("C", "20 degrees Celsius")]
    public async Task MinimumConvertsTheHistoricalValueToThePreferredUnit(string Preferred, string Expected)
    {
        using var App = new Fixture();
        var Result = await App.Ask("What was the minimum office temperature in the last hour?", Now, Preferred);
        Assert.Equal("succeeded", Result!.Outcome);
        Assert.Contains(Expected, Result.Response);
        Assert.Equal((Now.AddHours(-1), Now), Assert.Single(App.History.Reads));
    }

    [Fact]
    public async Task CarriedInPeakDoesNotInventATimeAtTheWindowBoundary()
    {
        using var App = new Fixture();
        App.History.Carried = true;
        var Result = await App.Ask(Hottest, Now);
        Assert.Equal("succeeded", Result!.Outcome);
        Assert.Contains("75 degrees Fahrenheit", Result.Response);
        Assert.DoesNotMatch(@"\b\d{1,2}:\d{2}\b", Result.Response);
        Assert.Single(App.History.Reads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CannotSubstituteCurrentStateOrADifferentSensorForMissingHistory(bool Stale)
    {
        using var App = new Fixture();
        App.Cache.SetStale(Stale);
        App.History.Missing = true;
        var Result = await App.Ask(Maximum, Now);
        Assert.Equal("unavailable", Result!.Outcome);
        if (Stale) Assert.Empty(App.History.Reads);
        else Assert.Single(App.History.Reads);
    }

    [Theory]
    [InlineData("How hot did it get in my office yesterday?")]
    [InlineData("How hot has it been in my kitchen today?")]
    [InlineData("What was the maximum bedroom temperature in the last hour?")]
    [InlineData("What was the average office temperature in the last hour?")]
    [InlineData("How hot has it been in my office today and turn off the lights?")]
    [InlineData("When was it the hottest in my office this week? Set a timer.")]
    [InlineData("How hot did the office get this week compared to last week?")]
    [InlineData("What's the temperature in the office?")]
    [InlineData("What is the time?")]
    public async Task OtherRequestsStayOnTheirOriginalRouteWithoutHistoryReads(string Question)
    {
        using var App = new Fixture();
        Assert.Null(await App.Ask(Question, Now));
        Assert.Empty(App.History.Reads);
    }

    private static DateTimeOffset Instant(string Value) => DateTimeOffset.Parse(Value, CultureInfo.InvariantCulture);

    private sealed class Fixture : IDisposable
    {
        public readonly HomeAssistantStateCache Cache = new();
        public readonly HistoryHandler History = new();
        private readonly HttpClient Http;
        private readonly HouseholdMeasurements Measurements;

        public Fixture()
        {
            var Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["HomeAssistant:Url"] = "https://example.invalid",
                ["Briefings:Rooms:Office"] = Mapped
            }).Build();
            Cache.Load(JsonSerializer.Deserialize<JsonElement>("""
                [
                  {"entity_id":"sensor.office_temperature","state":"98","attributes":{"friendly_name":"Office temperature","device_class":"temperature","unit_of_measurement":"°F"}},
                  {"entity_id":"sensor.desk_probe","state":"71","attributes":{"friendly_name":"Desk probe","device_class":"temperature","unit_of_measurement":"°F"}},
                  {"entity_id":"sensor.kitchen","state":"90","attributes":{"friendly_name":"Kitchen","device_class":"temperature","unit_of_measurement":"°F"}}
                ]
                """), JsonSerializer.SerializeToElement(new {}), default, default, default);
            Cache.SetStale(false);
            Http = new HttpClient(History);
            var Registry = new ToolRegistry(new[] { "ha_search", "ha_get_history" }
                .Select(Name => new HomeAssistantTool(Name, Cache, null!, Http, Config)));
            Measurements = new(Cache, new ToolBroker(Registry), Config);
        }

        public Task<NativeModuleResult?> Ask(string Question, DateTimeOffset At, string? Preferred = null) =>
            Measurements.TryHandleAsync(new(Question), At, Zone, default, Preferred);

        public void Dispose() => Http.Dispose();
    }

    private sealed class HistoryHandler : HttpMessageHandler
    {
        public readonly List<(DateTimeOffset Start, DateTimeOffset End)> Reads = [];
        public bool Carried, Missing;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage Request, CancellationToken Token)
        {
            var Uri = Request.RequestUri!;
            var Query = QueryHelpers.ParseQuery(Uri.Query);
            Assert.Equal(HttpMethod.Get, Request.Method);
            Assert.StartsWith("/api/history/period/", Uri.AbsolutePath);
            Assert.Equal(Mapped, Query["filter_entity_id"].ToString());
            var Start = Instant(System.Uri.UnescapeDataString(Uri.Segments.Last()));
            var End = Instant(Query["end_time"].ToString());
            Reads.Add((Start, End));
            var Peak = Carried ? Start.AddMinutes(-18) : End.AddMinutes(-23);
            var Series = new[]
            {
                new { entity_id = Mapped, state = "75", last_changed = Peak },
                new { entity_id = Mapped, state = "68", last_changed = End.AddMinutes(-5) },
                new { entity_id = Mapped, state = "91", last_changed = End.AddSeconds(1) }
            };
            var Other = new[] { new { entity_id = "sensor.office_temperature", state = "98", last_changed = End.AddMinutes(-6) } };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(Missing ? new[] { Other } : new[] { Other, Series })
            });
        }
    }
}
