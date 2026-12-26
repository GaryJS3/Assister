using System.Text.Json;
using Assister.Modules.Briefings;
using Assister.Modules.HomeAssistant;
using Assister.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Assister.Tests;

public sealed class CurrentWeatherTests
{
    private static object Weather(string Condition = "cloudy", string Id = "weather.forecast_home") => new
    {
        entity_id = Id, state = Condition,
        attributes = new { temperature = 91, forecast = new[] { new { condition = "sunny", temperature = 98 } } }
    };

    private static object Station(string Reading = "32", string Unit = "°F", string Id = "sensor.weatherstation_temp",
        string DeviceClass = "temperature") => new
    {
        entity_id = Id, state = Reading,
        attributes = new { device_class = DeviceClass, unit_of_measurement = Unit }
    };

    private static HomeAssistantStateCache Cache(params object[] States)
    {
        var Result = new HomeAssistantStateCache();
        Result.Load(JsonSerializer.SerializeToElement(States), JsonSerializer.SerializeToElement(new { }), default, default, default);
        Result.SetStale(false);
        return Result;
    }

    private static Task<NativeModuleResult?> Ask(HomeAssistantStateCache State, string Question = "What's the weather?",
        IConfiguration? Config = null) =>
        new HouseholdMeasurements(State, null!, Config ?? new ConfigurationBuilder().Build())
            .TryHandleAsync(new(Question), DateTimeOffset.UtcNow, TimeZoneInfo.Utc, default);

    [Theory]
    [InlineData("What's the weather for today?")]
    [InlineData("What's the weather like today?")]
    [InlineData("What's the weather today?")]
    [InlineData("What's the weather?")]
    [InlineData("How’s the weather outside right now?")]
    public async Task CurrentWeatherUsesTheStationAndIgnoresForecastAttributes(string Text)
    {
        var Answer = await Ask(Cache(Weather(), Station(), Station("76", Id: "sensor.kitchen")), Text);
        Assert.Equal("succeeded", Answer!.Outcome);
        Assert.Equal("It's cloudy and 32 degrees Fahrenheit outside right now.", Answer.Response);
    }

    [Theory]
    [InlineData("What's the weather tomorrow?")]
    [InlineData("What's the weather forecast for today?")]
    [InlineData("What's the weather been like today?")]
    [InlineData("What's the weather in Chicago?")]
    [InlineData("What's the weather and turn on the lights?")]
    [InlineData("Is it raining?")]
    public async Task SpecificConditionsLocationsAndOtherTimeRangesStayOnTheirOwnRoutes(string Text) =>
        Assert.Null(await Ask(Cache(Weather(), Station()), Text));

    [Theory]
    [InlineData("unknown", "°F", "temperature")]
    [InlineData("unavailable", "°C", "temperature")]
    [InlineData("32", "%", "temperature")]
    [InlineData("32", "°F", "humidity")]
    [InlineData("NaN", "°F", "temperature")]
    public async Task MissingOutdoorReadingDoesNotUseIndoorOrForecastValues(string Reading, string Unit, string DeviceClass)
    {
        var Answer = await Ask(Cache(Weather(), Station(Reading, Unit, DeviceClass: DeviceClass), Station("76", Id: "sensor.kitchen")));
        Assert.Equal("unavailable", Answer!.Outcome);
        Assert.Contains("cloudy", Answer.Response);
        Assert.DoesNotContain("degrees", Answer.Response);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("unavailable")]
    [InlineData("unsupported condition")]
    public async Task TemperatureAloneDoesNotEstablishConditions(string Condition)
    {
        var Answer = await Ask(Cache(Weather(Condition), Station("0", "°C")));
        Assert.Equal("unavailable", Answer!.Outcome);
        Assert.Equal("It's 0 degrees Celsius outside. I couldn't verify current conditions.", Answer.Response);
    }

    [Fact]
    public async Task ExplicitMappingsTakePriorityAndNeverFallBackWhenMissingOrStale()
    {
        var State = Cache(Weather(), Weather("partlycloudy", "weather.local"), Station(), Station("4.5", "°C", "sensor.outdoor"));
        Assert.Equal("unavailable", (await Ask(State))!.Outcome);
        var Config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        Config["Weather:EntityId"] = "weather.local";
        Config["NativeEcho:OutdoorTemperature"] = "sensor.outdoor";
        var Answer = await Ask(State, Config: Config);
        Assert.Equal("succeeded", Answer!.Outcome);
        Assert.Contains("partly cloudy and 4.5 degrees Celsius", Answer.Response);
        Config["Weather:OutdoorTemperature"] = "sensor.missing";
        Assert.Equal("unavailable", (await Ask(State, Config: Config))!.Outcome);
        Config["Weather:OutdoorTemperature"] = "sensor.outdoor";
        Config["Weather:EntityId"] = "weather.missing";
        Assert.Equal("unavailable", (await Ask(State, Config: Config))!.Outcome);
        Config["Weather:EntityId"] = "weather.local";
        State.SetStale(true);
        var Stale = await Ask(State, Config: Config);
        Assert.Equal("unavailable", Stale!.Outcome);
        Assert.DoesNotContain("degrees", Stale.Response);
    }

    [Fact]
    public async Task CurrentWeatherHonorsTheRequestingSpeakersTemperatureUnit()
    {
        await using var Db = new AssisterDbContext(new DbContextOptionsBuilder<AssisterDbContext>().UseSqlite("Data Source=:memory:").Options);
        await Db.Database.OpenConnectionAsync();
        await Db.Database.MigrateAsync();
        var State = Cache(Weather(), Station());
        var Config = new ConfigurationBuilder().Build();
        var Module = new DailyBriefing(new LocalStore(Db), new(State, null!, Config), null!, State, null!, null!, null!,
            Config, NullLogger<DailyBriefing>.Instance);
        var Now = DateTimeOffset.UtcNow;
        await Module.TryHandleAsync(new("Use Celsius for temperatures", "room-one"), Now, default);
        Assert.Contains("0 degrees Celsius", (await Module.TryHandleAsync(new("What's the weather?", "room-one"), Now, default))!.Response);
        Assert.Contains("32 degrees Fahrenheit", (await Module.TryHandleAsync(new("What's the weather?", "room-two"), Now, default))!.Response);
    }
}
