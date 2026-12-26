using System.Text.RegularExpressions;
using Assister.Diagnostics;
using Assister.Modules.HomeAssistant;

namespace Assister.Modules.Briefings;

internal static class CurrentWeather
{
    // A plain "today" asks for an observation. Leave forecasts, history,
    // named locations and requests for specific measurements to their own routes.
    private static readonly Regex Question = new(
        @"^(?:(?:what is|whats|how is|hows|tell me) (?:the )?)?(?:current |todays )?weather(?: like)?(?: outside)?(?: for today| today| right now| now| currently)?(?: please)?$",
        RegexOptions.NonBacktracking);

    internal static bool Matches(string Words) => Question.IsMatch(Words);

    internal static NativeModuleResult Read(HomeAssistantSnapshot Snapshot, IConfiguration Config, string? Preferred)
    {
        if (Snapshot.IsStale) return new("I couldn't verify the current weather.", "unavailable");
        using var Step = RunTracing.Start("CurrentWeather", "Current outdoor conditions",
            "Read the weather entity state and the station temperature from the same Home Assistant snapshot.");
        var WeatherId = Config["Weather:EntityId"]?.Trim();
        var Sources = Snapshot.Entities.Where(Entity => Entity.Domain == "weather"
            && (string.IsNullOrEmpty(WeatherId) || Entity.EntityId == WeatherId)).Take(2).ToArray();
        var Weather = Sources.Length == 1 ? Sources[0] : null;
        // Only the current state describes conditions. Forecast rows and the
        // weather provider's temperature attribute are not station readings.
        var State = Weather?.State.GetProperty("state").GetString();
        var Condition = State switch
        {
            "clear-night" => "clear",
            "partlycloudy" => "partly cloudy",
            "windy-variant" => "windy",
            "fog" => "foggy",
            "hail" => "hailing",
            "lightning-rainy" => "rainy with lightning",
            "snowy-rainy" => "snowy and rainy",
            "lightning" => "lightning",
            "cloudy" or "pouring" or "rainy" or "snowy" or "sunny" or "windy" => State,
            _ => null
        };

        var SensorId = Config["Weather:OutdoorTemperature"]?.Trim();
        if (string.IsNullOrEmpty(SensorId)) SensorId = Config["NativeEcho:OutdoorTemperature"]?.Trim();
        if (string.IsNullOrEmpty(SensorId)) SensorId = "sensor.weatherstation_temp";
        var Sensor = Snapshot.Entities.FirstOrDefault(Entity => Entity.EntityId == SensorId && Entity.Domain == "sensor");
        string? Temperature = null;
        if (Sensor != null && HouseholdMeasurements.TryTemperature(Sensor, out var Value, out var Unit))
        {
            var To = Preferred is "C" or "F" ? Preferred : Unit;
            var Degrees = HouseholdMeasurements.ConvertTemperature(Value, Unit, To);
            Temperature = FormattableString.Invariant($"{Degrees:0.#} degrees {(To == "C" ? "Celsius" : "Fahrenheit")}");
        }
        NativeModuleResult Result = (Condition, Temperature) switch
        {
            (null, null) => new("I couldn't verify the current weather.", "unavailable"),
            (null, _) => new($"It's {Temperature} outside. I couldn't verify current conditions.", "unavailable"),
            (_, null) => new($"It's {Condition} right now. I couldn't verify the outdoor temperature.", "unavailable"),
            _ => new($"It's {Condition} and {Temperature} outside right now.", "succeeded")
        };
        Step.Output(new { weatherEntity = Weather?.EntityId, sensor = Sensor?.EntityId, Condition, Temperature });
        Step.Complete(Result.Outcome);
        return Result;
    }
}
