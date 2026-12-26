using System.Text.Json;
using Assister.Contracts;
using Assister.Modules.HomeAssistant;
using Assister.Tools;
using Microsoft.Extensions.Configuration;

namespace Assister.Tests;

public sealed class HomeAssistantToolTests
{
    [Theory]
    [InlineData("turn off the MDF switches", "switch.rack", "turn_off")]
    [InlineData("turn on the chassis power", "switch.ipmi_server_2_chassis", "turn_on")]
    [InlineData("turn off the office monitor and rack outlet", "switch.monitor", "turn_off")]
    public async Task ModelCannotControlReadOnlySwitchesOrSplitAMixedRequest(string Message, string Selected, string Action)
    {
        var (Cache, Config) = SwitchTestHome.Create();
        var Actions = new RecordingActions();
        using var Http = new HttpClient();
        var Context = new ToolExecutionContext(new(Message), [Selected]);
        var Tool = new HomeAssistantTool("ha_control", Cache, Actions, Http, Config);
        var Result = Json(await Tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { entity_id = Selected, action = Action }), Context, default));

        Assert.Equal("control_blocked", Result.GetProperty("code").GetString());
        Assert.Empty(Actions.Calls);
        Assert.Empty(Context.AttemptedControls);
        Assert.Empty(Context.CompletedControls);
    }

    [Fact]
    public async Task ReadOnlyAreaStillSupportsDiscoveryStateAndPowerStatistics()
    {
        var (Cache, Config) = SwitchTestHome.Create();
        var Actions = new RecordingActions();
        using var Http = new HttpClient(new HistoryHandler("""
            [[{"entity_id":"sensor.rack_power","state":"100","last_changed":"2026-01-01T01:00:00Z"},
              {"state":"200","last_changed":"2026-01-01T02:00:00Z"}]]
            """));
        var Context = new ToolExecutionContext(new("Is the rack outlet on and how much power did it use?"), []);
        HomeAssistantTool Tool(string Name) => new(Name, Cache, Actions, Http, Config);
        var Found = Json(await Tool("ha_search").ExecuteAsync(Json("""{"query":"rack","area":"mdf"}"""), Context, default));
        Assert.Equal(2, Found.GetArrayLength());
        var State = Json(await Tool("ha_get_state").ExecuteAsync(Json("""{"entity_ids":["switch.rack"]}"""), Context, default));
        Assert.Equal("on", State[0].GetProperty("state").GetString());
        var History = Json(await Tool("ha_get_history").ExecuteAsync(Json("""
            {"entity_ids":["sensor.rack_power"],"start":"2026-01-01T00:00:00Z","end":"2026-01-02T00:00:00Z"}
            """), Context, default));
        Assert.Equal(150, History[0].GetProperty("sample_mean").GetDouble());
        Assert.Empty(Actions.Calls);
    }

    private static HomeAssistantStateCache SolarCache(string DailyState = "27.6")
    {
        var States = Enumerable.Range(0, 12).Select(Index => new
        {
            entity_id = "sensor.energy_forecast_" + Index, state = "0",
            attributes = new { friendly_name = "Solar production forecast Estimated energy production today " + Index, unit_of_measurement = "kWh" }
        }).Cast<object>().Append(new
        {
            entity_id = "sensor.invertermonitor_power_generation_of_the_day", state = DailyState,
            attributes = new { friendly_name = "InverterMonitor Power Generation Of The Day", unit_of_measurement = "kWh", device_class = "energy" }
        }).Append(new
        {
            entity_id = "sensor.invertermonitor_accumulated_solar_generation", state = "3002",
            attributes = new { friendly_name = "InverterMonitor Accumulated Solar Generation", unit_of_measurement = "kWh", state_class = "total_increasing" }
        }).Append(new
        {
            entity_id = "sensor.invertermonitor_pv_power", state = "0",
            attributes = new { friendly_name = "InverterMonitor PV Power", unit_of_measurement = "W" }
        });
        var Cache = new HomeAssistantStateCache();
        Cache.Load(Json(JsonSerializer.Serialize(States)), Json("{}"), Json("[]"), Json("[]"), Json("[]"));
        Cache.SetStale(false);
        return Cache;
    }

    [Theory]
    [InlineData("solar missing system")]
    [InlineData("sensor.energy_forecast_0")]
    public async Task ActualSolarSearchPreservesSpecificTargets(string Query)
    {
        using var Http = new HttpClient();
        var Tool = new HomeAssistantTool("ha_search", SolarCache(), new RecordingActions(), Http, new ConfigurationBuilder().Build());
        var Result = Json(await Tool.ExecuteAsync(Json(JsonSerializer.Serialize(new { query = Query })),
            new(new("How much solar did I generate today?"), []), default));
        Assert.Empty(Result.EnumerateArray());
    }

    [Fact]
    public async Task ActualSolarSearchFindsMeasuredDailyCounterBeforeForecastResultLimit()
    {
        var Cache = SolarCache();
        using var Http = new HttpClient();
        var Config = new ConfigurationBuilder().Build();
        var Context = new ToolExecutionContext(new("How much solar did I generate today?"), []);
        var Search = new HomeAssistantTool("ha_search", Cache, new RecordingActions(), Http, Config);
        var Result = Json(await Search.ExecuteAsync(Json("""{"query":"solar"}"""), Context, default));
        var Entity = Assert.Single(Result.EnumerateArray());
        Assert.Equal("sensor.invertermonitor_power_generation_of_the_day", Entity.GetProperty("entity_id").GetString());
        var State = new HomeAssistantTool("ha_get_state", Cache, new RecordingActions(), Http, Config);
        var Reading = Json(await State.ExecuteAsync(Json("""{"entity_ids":["sensor.invertermonitor_power_generation_of_the_day"]}"""), Context, default));
        Assert.Equal("27.6", Reading[0].GetProperty("state").GetString());
        Assert.Equal("kWh", Reading[0].GetProperty("unit").GetString());
    }

    [Theory]
    [InlineData("sensor.energy_forecast_0")]
    [InlineData("sensor.invertermonitor_accumulated_solar_generation")]
    [InlineData("sensor.invertermonitor_pv_power")]
    public async Task ActualSolarReadRejectsForecastLifetimeAndInstantaneousPower(string Id)
    {
        using var Http = new HttpClient();
        var Tool = new HomeAssistantTool("ha_get_state", SolarCache(), new RecordingActions(), Http, new ConfigurationBuilder().Build());
        var Result = Json(await Tool.ExecuteAsync(Json(JsonSerializer.Serialize(new { entity_ids = new[] { Id } })),
            new(new("How much solar did I generate today?"), [Id]), default));
        Assert.Equal("actual_solar_energy_required", Result.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("unknown")]
    [InlineData("NaN")]
    [InlineData("-1")]
    public async Task MissingActualSolarReadingDoesNotBecomeZero(string State)
    {
        using var Http = new HttpClient();
        var Tool = new HomeAssistantTool("ha_get_state", SolarCache(State), new RecordingActions(), Http, new ConfigurationBuilder().Build());
        var Id = "sensor.invertermonitor_power_generation_of_the_day";
        var Result = Json(await Tool.ExecuteAsync(Json(JsonSerializer.Serialize(new { entity_ids = new[] { Id } })),
            new(new("How much solar did I generate today?"), [Id]), default));
        Assert.True(Result.TryGetProperty("error", out _));
    }

    [Theory]
    [InlineData("How much solar is forecast today?")]
    [InlineData("How much solar will I generate today?")]
    [InlineData("How much solar did I generate yesterday?")]
    public async Task OtherSolarPeriodsAndForecastRequestsKeepNormalDiscovery(string Message)
    {
        using var Http = new HttpClient();
        var Tool = new HomeAssistantTool("ha_search", SolarCache(), new RecordingActions(), Http, new ConfigurationBuilder().Build());
        var Result = Json(await Tool.ExecuteAsync(Json("""{"query":"solar"}"""), new(new(Message), []), default));
        Assert.Contains(Result.EnumerateArray(), Entity => Entity.GetProperty("entity_id").GetString()!.StartsWith("sensor.energy_forecast_"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HistoryStatisticsAndPagesCoverFullRange(bool Timestamps)
    {
        var Body = """[[{"entity_id":"sensor.temp","state":"unavailable","last_changed":"2026-01-01T01:00:00Z"},{"state":"10","last_changed":"2026-01-01T02:00:00Z"},{"state":"30","last_changed":"2026-01-01T03:00:00Z"},{"state":"30","last_changed":"2026-01-01T04:00:00Z"},{"state":"20","last_changed":"2026-01-01T05:00:00Z"}]]""";
        var Result = await History(Body, new { entity_ids = new[] { "sensor.temp" }, start = "2026-01-01T00:00:00Z", end = "2026-01-02T00:00:00Z",
            include_timestamps = Timestamps, top_count = 2, bottom_count = 1, include_samples = true, sample_offset = 1, sample_limit = 2 });
        var Stats = Result[0];
        Assert.Equal(4, Stats.GetProperty("numeric_samples").GetInt32());
        Assert.Equal(90, Stats.GetProperty("sum").GetDouble());
        Assert.Equal(22.5, Stats.GetProperty("sample_mean").GetDouble());
        Assert.Equal(25, Stats.GetProperty("median").GetDouble());
        Assert.Equal(10, Stats.GetProperty("minimum").GetDouble());
        Assert.Equal(30, Stats.GetProperty("maximum").GetDouble());
        Assert.Equal(3, Stats.GetProperty("next_sample_offset").GetInt32());
        Assert.Equal(2, Stats.GetProperty("samples").GetArrayLength());
        Assert.Equal(Timestamps, Stats.TryGetProperty("maximum_at", out var Peak));
        if (Timestamps) { Assert.Equal(DateTimeOffset.Parse("2026-01-01T03:00:00Z"), Peak.GetDateTimeOffset()); }
        else { Assert.Equal(30, Stats.GetProperty("top")[0].GetDouble()); }
    }

    [Fact]
    public async Task HistoryAcceptsMoreThanOneMiBAndReportsConfiguredLimit()
    {
        var Body = "[[{\"entity_id\":\"sensor.temp\",\"state\":\"10\",\"padding\":\"" + new string('x', 1100000) + "\"}]]";
        var Arguments = new { entity_ids = new[] { "sensor.temp" }, start = "2026-01-01T00:00:00Z", end = "2026-01-02T00:00:00Z" };
        Assert.Equal(1, (await History(Body, Arguments))[0].GetProperty("numeric_samples").GetInt32());
        Assert.Equal("history_response_too_large", (await History(Body, Arguments, 1)).GetProperty("code").GetString());
        var Empty = (await History("[]", Arguments))[0];
        Assert.Equal(0, Empty.GetProperty("numeric_samples").GetInt32());
        Assert.Equal(JsonValueKind.Null, Empty.GetProperty("maximum").ValueKind);
    }

    private static async Task<JsonElement> History(string Body, object Arguments, int MiB = 16)
    {
        var Cache = new HomeAssistantStateCache();
        Cache.Load(Json("""[{"entity_id":"sensor.temp","state":"74","attributes":{"unit_of_measurement":"°F"}}]"""), Json("{}"), Json("[]"), Json("[]"), Json("[]"));
        Cache.SetStale(false);
        using var Http = new HttpClient(new HistoryHandler(Body));
        var Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["HomeAssistant:Url"] = "http://ha/", ["HomeAssistant:HistoryMaxResponseMiB"] = MiB.ToString() }).Build();
        var Tool = new HomeAssistantTool("ha_get_history", Cache, new RecordingActions(), Http, Configuration);
        var Registry = new ToolRegistry([Tool]);
        return Json(await new ToolBroker(Registry).ExecuteAsync(new("history", new("ha_get_history", JsonSerializer.Serialize(Arguments))),
            Registry.All.Keys.ToHashSet(), new(new("office history"), ["sensor.temp"]), CancellationToken.None));
    }

    [Theory]
    [InlineData("16985.2", "16988.6", "3.4 kilowatt-hours")]
    [InlineData("16985.2", "0.1", "couldn't verify")]
    [InlineData("unknown", "16988.6", "couldn't verify")]
    public async Task WeeklySolarUsesMeasuredIncrease(string First, string Last, string Expected)
    {
        var Body = JsonSerializer.Serialize(new[] { new object[] {
            new { entity_id = "sensor.invertermonitor_accumulated_solar_generation", state = First, last_changed = "2026-12-21T05:00:00Z" },
            new { state = Last, last_changed = "2026-12-21T21:00:00Z" } } });
        using var Http = new HttpClient(new HistoryHandler(Body));
        var Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["HomeAssistant:Url"] = "http://ha/" }).Build();
        var Cache = SolarCache();
        var Registry = new ToolRegistry(new[] { "ha_search", "ha_get_history" }
            .Select(Name => new HomeAssistantTool(Name, Cache, new RecordingActions(), Http, Config)));
        const string Question = " How much solar have I collected this week?";
        Assert.True(SolarEnergyPolicy.ActualThisWeek(Question));
        Assert.False(SolarEnergyPolicy.ActualThisWeek("How much solar will I collect this week?"));
        var Answer = await SolarEnergyPolicy.WeekToDateAsync(new(Registry), Registry.All.Keys.ToHashSet(),
            new(new(Question), []), DateTimeOffset.Parse("2026-12-22T00:00:00Z"), "America/New_York", default);
        Assert.Contains(Expected, Answer);
    }

    private sealed class HistoryHandler(string Body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage Request, CancellationToken CancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(Body) });
    }

    [Fact]
    public async Task FutureHistoryRangeReturnsCorrectableErrorWithoutContactingHa()
    {
        var Cache = new HomeAssistantStateCache();
        Cache.Load(Json("""[{"entity_id":"sensor.temp","state":"74","attributes":{"friendly_name":"Temp","device_class":"temperature"}}]"""), Json("{}"), Json("[]"), Json("[]"), Json("[]"));
        Cache.SetStale(false);
        using var Http = new HttpClient();
        var Tool = new HomeAssistantTool("ha_get_history", Cache, new RecordingActions(), Http, new ConfigurationBuilder().Build());
        var Context = new ToolExecutionContext(new("office temperature history"), new HashSet<string> { "sensor.temp" });
        var Registry = new ToolRegistry([Tool]);
        var Result = Json(await new ToolBroker(Registry).ExecuteAsync(new("history", new("ha_get_history", JsonSerializer.Serialize(new
            { entity_ids = new[] { "sensor.temp" }, start = DateTimeOffset.UtcNow.AddHours(-1).ToString("O"), end = DateTimeOffset.UtcNow.AddHours(4).ToString("O") }))),
            Registry.All.Keys.ToHashSet(), Context, CancellationToken.None));
        Assert.Contains("future", Result.GetProperty("error").GetString());
        Assert.True(Result.TryGetProperty("current_utc", out _));
    }
    [Fact]
    public async Task TemperatureSearchUsesDeviceClassForAbbreviatedSensorNames()
    {
        var Cache = new HomeAssistantStateCache();
        Cache.Load(Json("""[{"entity_id":"sensor.office_tempc","state":"74","attributes":{"friendly_name":"OfficeTemp-tempc","device_class":"temperature","unit_of_measurement":"°F"}}]"""),
            Json("{}"), Json("""[{"entity_id":"sensor.office_tempc","area_id":"office"}]"""), Json("[]"), Json("""[{"area_id":"office","name":"Office"}]"""));
        Cache.SetStale(false);
        using var Http = new HttpClient();
        var Context = new ToolExecutionContext(new("Was the office warmer?"), []);
        var Search = new HomeAssistantTool("ha_search", Cache, new RecordingActions(), Http, new ConfigurationBuilder().Build());
        var Result = Json(await Search.ExecuteAsync(Json("""{"query":"temperature","area":"office","domains":["sensor"]}"""), Context, CancellationToken.None));
        Assert.Equal("sensor.office_tempc", Assert.Single(Result.EnumerateArray()).GetProperty("entity_id").GetString());
        Assert.True(Result[0].GetProperty("is_temperature").GetBoolean());
        Assert.Contains("sensor.office_tempc", Context.ObservedEntities);
    }
    [Fact]
    public async Task FullNameSearchExcludesIncidentalLightMatchesAndAllowsSingularControl()
    {
        var Cache = new HomeAssistantStateCache();
        Cache.Load(Json("""
            [
            {"entity_id":"light.living_room_lights","state":"off","attributes":{"friendly_name":"Living Room Lights","supported_color_modes":["brightness"]}},
            {"entity_id":"light.bedroom","state":"on","attributes":{"friendly_name":"Bedroom Light","supported_color_modes":["brightness"]}}
            ]
            """), Json("{}"), Json("[]"), Json("[]"), Json("[]"));
        Cache.SetStale(false);
        var Actions = new RecordingActions();
        using var Http = new HttpClient();
        var Config = new ConfigurationBuilder().Build();
        var Context = new ToolExecutionContext(new("Dim living room light to 40 percent"), []);
        var Search = new HomeAssistantTool("ha_search", Cache, Actions, Http, Config);
        var Result = Json(await Search.ExecuteAsync(Json("""{"query":"living room light","domains":["light"]}"""), Context, CancellationToken.None));
        Assert.Equal("light.living_room_lights", Assert.Single(Result.EnumerateArray()).GetProperty("entity_id").GetString());
        Assert.True(Result[0].GetProperty("supports_brightness").GetBoolean());
        var Control = new HomeAssistantTool("ha_control", Cache, Actions, Http, Config);
        Assert.Contains("completed", await Control.ExecuteAsync(Json("""{"entity_id":"light.living_room_lights","action":"set_brightness","brightness_pct":40}"""), Context, CancellationToken.None));
        Assert.Equal(40, Assert.Single(Actions.Calls).BrightnessPercent);

        Context = new(new("Dim the light"), []);
        Result = Json(await Search.ExecuteAsync(Json("""{"query":"light","domains":["light"]}"""), Context, CancellationToken.None));
        Assert.Equal(2, Result.GetArrayLength());
        Assert.Contains("ambiguous_targets", await Control.ExecuteAsync(
            Json("""{"entity_id":"light.living_room_lights","action":"set_brightness","brightness_pct":40}"""), Context, CancellationToken.None));
        Assert.Single(Actions.Calls);
        Assert.Empty(Json(await Search.ExecuteAsync(Json("""{"query":"missing"}"""), Context, CancellationToken.None)).EnumerateArray());
    }

    private static JsonElement Json(string Text) => JsonSerializer.Deserialize<JsonElement>(Text);
    private sealed class RecordingActions : IHomeAssistantClient
    {
        public List<HomeAssistantControl> Calls { get; } = [];
        public Task ControlAsync(HomeAssistantControl Control, CancellationToken CancellationToken)
        {
            Calls.Add(Control);
            return Task.CompletedTask;
        }
    }
}

internal static class SwitchTestHome
{
    public static (HomeAssistantStateCache Cache, IConfiguration Configuration) Create()
    {
        var Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["HomeAssistant:Url"] = "http://ha/",
            ["HomeAssistant:ReadOnlyAreas:0"] = "mdf",
            ["HomeAssistant:ReadOnlyEntities:0"] = "switch.ipmi_server_2_chassis"
        }).Build();
        var Cache = new HomeAssistantStateCache(Config);
        static JsonElement Json(string Text) => JsonSerializer.Deserialize<JsonElement>(Text);
        Cache.Load(Json("""
            [
              {"entity_id":"switch.rack","state":"on","attributes":{"friendly_name":"Rack Outlet"}},
              {"entity_id":"sensor.rack_power","state":"100","attributes":{"friendly_name":"Rack Power","unit_of_measurement":"W"}},
              {"entity_id":"switch.network","state":"on","attributes":{"friendly_name":"Network Outlet"}},
              {"entity_id":"switch.ipmi_server_2_chassis","state":"off","attributes":{"friendly_name":"Chassis Power"}},
              {"entity_id":"switch.monitor","state":"on","attributes":{"friendly_name":"Office Monitor"}}
            ]
            """), Json("{}"), Json("""
            [
              {"entity_id":"switch.rack","device_id":"strip","aliases":["Server Plug"]},
              {"entity_id":"sensor.rack_power","device_id":"strip"},
              {"entity_id":"switch.network","area_id":"mdf"},
              {"entity_id":"switch.ipmi_server_2_chassis"},
              {"entity_id":"switch.monitor","area_id":"office"}
            ]
            """), Json("""[{"id":"strip","area_id":"mdf"}]"""),
            Json("""[{"area_id":"mdf","name":"MDF"},{"area_id":"office","name":"Office"}]"""));
        Cache.SetStale(false);
        return (Cache, Config);
    }
}
