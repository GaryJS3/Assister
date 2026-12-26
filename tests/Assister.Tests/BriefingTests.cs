using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Assister.Contracts;
using Assister.Intents;
using Assister.Modules.Briefings;
using Assister.Modules.GoogleCalendar;
using Assister.Modules.HomeAssistant;
using Assister.Persistence;
using Assister.Satellites;
using Assister.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Assister.Tests;

public sealed class BriefingTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-03-09T08:00:00-04:00");
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    [Theory]
    [InlineData("sensor.office", true)]
    [InlineData("sensor.kitchen", false)]
    [InlineData("sensor.missing", false)]
    [InlineData(null, false)]
    public void OnlyAnAssignedRoomSensorCanResolveATemperatureTie(string? Preferred, bool Resolved)
    {
        var Config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Briefings:Rooms:Office"] = Preferred }).Build();
        var State = JsonSerializer.SerializeToElement(new { state = "21", attributes = new { device_class = "temperature" } });
        HomeAssistantEntity[] Sources =
        [
            new("sensor.thermostat", "Thermostat", "office", "Office", State),
            new("sensor.office", "Desk", "office", "Office", State),
            new("sensor.kitchen", "Counter", "kitchen", "Kitchen", State)
        ];
        var Resolver = new HomeAssistantEntityResolver(Config);
        var Result = Resolver.Resolve(new(DirectIntentKind.QueryTemperature, "temperature", ExplicitArea: "office"),
            "kitchen", new(false, Sources, default));
        if (Resolved) Assert.Equal("sensor.office", Assert.Single(Result.Entities).EntityId);
        else
        {
            Assert.Empty(Result.Entities);
            Assert.Equal(2, Result.Alternatives.Count);
        }
    }

    [Theory]
    [InlineData("2026-03-09T08:00:00-04:00", 23)]
    [InlineData("2026-11-02T08:00:00-05:00", 25)]
    public void HistoricalRangesUseLocalCalendarDays(string At, int Hours)
    {
        var Current = HouseholdMeasurements.Range("yesterday", DateTimeOffset.Parse(At), Zone, false);
        var Prior = HouseholdMeasurements.Range("yesterday", DateTimeOffset.Parse(At), Zone, true);
        Assert.Equal(Hours, (Current.End - Current.Start).TotalHours);
        Assert.Equal(Prior.End, Current.Start);
    }

    [Fact]
    public void ForecastMustBeLocalToday()
    {
        var Data = JsonSerializer.SerializeToElement(new { temperature_unit = "°F", forecast = new[]
        {
            new { datetime = "2026-03-09T01:00:00Z", condition = "yesterday", temperature = 100 },
            new { datetime = "2026-03-09T12:00:00Z", condition = "sunny", temperature = 65 }
        }});
        Assert.Equal("Today's forecast is sunny, with a high of 65 degrees Fahrenheit.",
            DailyBriefing.ForecastLine(Data, new(2026,3,9), Zone));
        Assert.Null(DailyBriefing.ForecastLine(Data, new(2026,3,10), Zone));
    }

    private sealed class History : HttpMessageHandler
    {
        public bool Reset;
        public int Reads;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage Request, CancellationToken Token)
        {
            var Start = DateTimeOffset.Parse(Uri.UnescapeDataString(Request.RequestUri!.Segments.Last()));
            Reads++;
            Assert.Equal(HttpMethod.Get, Request.Method);
            var Value = Reset ? 100 : Start.Day == 9 ? 6000 : 3000;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new[] { new[]
                {
                    new { entity_id = "sensor.meter", state = "1000", last_changed = Start },
                    new { entity_id = "sensor.meter", state = Value.ToString(), last_changed = Start.AddHours(1) }
                } })
            });
        }
    }

    [Fact]
    public async Task ComparisonUsesMatchedPeriodsAndMeterUnitsRejectsResetsAndNeverControls()
    {
        var Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["HomeAssistant:Url"] = "https://example.invalid", ["Briefings:SolarEntity"] = "sensor.meter"
        }).Build();
        var Cache = new HomeAssistantStateCache();
        Cache.Load(JsonSerializer.SerializeToElement(new[] { new { entity_id = "sensor.meter", state = "6000",
            attributes = new { state_class = "total_increasing", unit_of_measurement = "Wh" } } }), JsonSerializer.SerializeToElement(new {}), default, default, default);
        Cache.SetStale(false);
        var Handler = new History();
        using var Http = new HttpClient(Handler);
        var Broker = new ToolBroker(new ToolRegistry(new[] { "ha_search", "ha_get_history" }.Select(Name =>
            new HomeAssistantTool(Name, Cache, null!, Http, Config))));
        var Service = new HouseholdMeasurements(Cache, Broker, Config);
        var Question = new UserRequest("How much more solar did we generate this week than last week?");
        var Result = await Service.TryHandleAsync(Question, Now, Zone, default);
        Assert.Equal("succeeded", Result!.Outcome);
        Assert.Contains("5 kilowatt-hours", Result.Response);
        Assert.Contains("3 kilowatt-hours more", Result.Response);
        Assert.Equal(2, Handler.Reads);
        Handler.Reset = true;
        Assert.Equal("unavailable", (await Service.TryHandleAsync(Question, Now, Zone, default))!.Outcome);
        Assert.Null(await Service.TryHandleAsync(new("How much solar did we generate yesterday and turn on lights"), Now, Zone, default));
        Assert.Equal("unavailable", (await Service.TryHandleAsync(new("How much power did we use yesterday?"), Now, Zone, default))!.Outcome);
        Assert.Equal(3, Handler.Reads);
    }

    [Fact]
    public async Task HouseholdReadsRequireFreshDataAndConfiguredSources()
    {
        var Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Briefings:Rooms:Office"] = "sensor.office", ["Briefings:GarageEntity"] = "cover.garage"
        }).Build();
        var Cache = new HomeAssistantStateCache();
        Cache.Load(JsonSerializer.Deserialize<JsonElement>("""
            [
              {"entity_id":"light.desk","state":"on","attributes":{"friendly_name":"Desk"}},
              {"entity_id":"light.broken","state":"unavailable","attributes":{}},
              {"entity_id":"cover.garage","state":"open","last_changed":"2026-03-09T07:42:00-04:00","attributes":{}},
              {"entity_id":"sensor.office","state":"25","attributes":{"unit_of_measurement":"°C","device_class":"temperature"}}
            ]
            """), JsonSerializer.SerializeToElement(new {}), default, default, default);
        var Service = new HouseholdMeasurements(Cache, null!, Config);
        Task<NativeModuleResult?> Ask(string Words) => Service.TryHandleAsync(new(Words), Now, Zone, default);
        Assert.Equal("unavailable", (await Ask("Which lights are on?"))!.Outcome);
        Cache.SetStale(false);
        var Lights = (await Ask("What lights are still on?"))!.Response;
        Assert.Contains("Desk", Lights);
        Assert.Contains("aren't reporting", Lights);
        Assert.Contains("Office", (await Ask("Which rooms are warmer than 75 degrees?"))!.Response);
        Assert.DoesNotContain("Office", (await Ask("Which rooms are warmer than 25 degrees Celsius?"))!.Response);
        Assert.Contains("18 minutes", (await Ask("Has the garage door been open for more than ten minutes?"))!.Response);
    }

    [Fact]
    public async Task OnlyEnabledDestinationsReceiveOneBriefingPerDayWithScopedActiveReminders()
    {
        var Folder = Directory.CreateTempSubdirectory("briefings-");
        try
        {
            var Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Assister:DataPath"] = Folder.FullName, ["Briefings:Schedules:kitchen"] = "08:00",
                ["Briefings:Weather"] = "false"
            }).Build();
            await using var Db = new AssisterDbContext(new DbContextOptionsBuilder<AssisterDbContext>().UseSqlite("Data Source=:memory:").Options);
            await Db.Database.OpenConnectionAsync();
            await Db.Database.MigrateAsync();
            var Store = new LocalStore(Db);
            foreach (var (Name, Id) in new[] { ("Eat", "kitchen"), ("Exercise", "all"), ("Secret", "office"), ("Paused", "kitchen") })
                await Store.ExecuteAsync("INSERT INTO Reminders VALUES($p0,$p0,$p1,'America/New_York',10,0,NULL,$p2,'active')",
                    default, Name, Id, Now.AddHours(Name == "Eat" ? 1 : 2).ToUnixTimeSeconds());
            await Store.ExecuteAsync("INSERT INTO ReminderPauses VALUES('Paused',NULL)", default);
            var Cache = new HomeAssistantStateCache();
            var Module = new DailyBriefing(Store, new(Cache, null!, Config), null!, Cache, new CalendarStore(Config), null!,
                new(Config), Config, NullLogger<DailyBriefing>.Instance);
            var Long = (await Module.TryHandleAsync(new("What's my day looking like?", "kitchen"), Now, default))!.Response;
            Assert.Contains("Eat", Long);
            Assert.Contains("Exercise", Long);
            Assert.DoesNotContain("Secret", Long);
            Assert.DoesNotContain("Paused", Long);
            await Module.TryHandleAsync(new("keep my morning briefing short", "kitchen"), Now, default);
            var Manager = new SatelliteManager();
            var Speaker = new Speaker();
            Manager.Register(Speaker);
            Manager.Update("kitchen", S => S with { Capabilities = new() { AnnouncementPlayback = true } });
            await using var Services = new ServiceCollection().AddSingleton(Module).AddSingleton(Store)
                .AddSingleton<ITextToSpeechProvider>(Speaker).BuildServiceProvider();
            BriefingScheduler Scheduler() => new(Services.GetRequiredService<IServiceScopeFactory>(), Manager, Config, NullLogger<BriefingScheduler>.Instance);
            await Scheduler().TickAsync(Now, default);
            Assert.Empty(Speaker.Spoken);
            Config["Briefings:Enabled"] = "true";
            await Scheduler().TickAsync(Now.AddMinutes(5), default);
            Assert.Empty(Speaker.Spoken);
            await Scheduler().TickAsync(Now, default);
            await Scheduler().TickAsync(Now.AddSeconds(30), default);
            var Answer = Assert.Single(Speaker.Spoken);
            Assert.Contains("Eat", Answer);
            Assert.DoesNotContain("Exercise", Answer);
        }
        finally { Folder.Delete(true); }
    }

    private sealed class Speaker : ISatelliteConnection, ITextToSpeechProvider
    {
        public string SatelliteId => "kitchen";
        public string Name => "Kitchen";
        public string? Area => "kitchen";
        public List<string> Spoken { get; } = [];
        public IAsyncEnumerable<AudioChunk> ReceiveAudioAsync(CancellationToken Token) => throw new NotSupportedException();
        public Task SendEventAsync(SatelliteEvent Event, CancellationToken Token) => Task.CompletedTask;
        public async Task SendAudioAsync(IAsyncEnumerable<AudioChunk> Audio, CancellationToken Token)
        {
            await foreach (var _ in Audio.WithCancellation(Token)) { }
        }
        public async IAsyncEnumerable<AudioChunk> SynthesizeAsync(string Text, TextToSpeechOptions Options,
            [EnumeratorCancellation] CancellationToken Token)
        {
            await Task.CompletedTask;
            Spoken.Add(Text);
            yield return new(new byte[2], 16000, 2, 1);
        }
    }
}
