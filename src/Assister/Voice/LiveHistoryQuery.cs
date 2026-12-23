using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Assister.Contracts;
using Assister.Diagnostics;

namespace Assister.Voice;

public sealed record LiveHistorySettings(TimeZoneInfo Zone, string? OutdoorTemperature, string? SolarGeneration,
    string? RoomTemperature = null)
{
    // Only rewrite a complete present-tense measurement. Never strip a
    // qualifier, a different room, a date, or an appended device command.
    public (string Sensor, string Subject)? CurrentTemperature(UserRequest Request)
    {
        var Words = LiveSessionRules.Normalize(Request.Message);
        var Area = LiveSessionRules.Normalize(Request.Area ?? "");
        var Subject = Regex.Replace(Words, @"^(?:what is|whats|tell me) (?:the )?(?:current )?", "");
        if (Subject == Words) return null;
        Subject = Regex.Replace(Subject, @" (?:right now|now)(?: please)?$| please$", "");
        var Place = Subject switch
        {
            "temperature" => "",
            _ when Subject.EndsWith(" temperature", StringComparison.Ordinal) => Subject[..^12],
            _ when Subject.StartsWith("temperature ", StringComparison.Ordinal) =>
                Regex.Replace(Subject[12..], @"^(?:in |of )?(?:(?:the|our|my) )?", ""),
            _ => null
        };
        if (Place == null) return null;
        if (Place is "outside" or "outdoor" or "outdoors" && OutdoorTemperature != null)
            return (OutdoorTemperature, "Outdoor");
        if (RoomTemperature == null || Area.Length == 0 ||
            Place.Length != 0 && Place != Area && Place is not ("here" or "this room")) return null;
        return (RoomTemperature, CultureInfo.InvariantCulture.TextInfo.ToTitleCase(Area));
    }
}

// The model selects the sensors and calls the existing HA tools. For simple
// daily measurements, speak the figures from that run rather than asking a
// language model to do clock arithmetic on UTC sensor timestamps.
public sealed record LiveHistoryQuery(DateTimeOffset Start, DateTimeOffset End, TimeZoneInfo Zone,
    string Statistic, string Subject, string? Sensor = null)
{
    private static readonly Regex Temperature = new(
        @"^(?:what was|when was|tell me) (?:the )?(?<stat>highest|lowest|maximum|minimum|average) (?<subject>(?:[\p{L}\d]+ ){0,4}temperature) yesterday$",
        RegexOptions.NonBacktracking);
    private static readonly Regex Continuation = new(
        @"^(?:and )?(?:what was|what about|how about) (?:the )?(?<stat>highest|lowest|maximum|minimum|average)$",
        RegexOptions.NonBacktracking);

    public static string? FollowUp(string? Previous, string Question)
    {
        if (Previous == null) return null;
        var Last = Temperature.Match(LiveSessionRules.Normalize(Previous));
        var Next = Continuation.Match(LiveSessionRules.Normalize(Question));
        return Last.Success && Next.Success
            ? $"What was the {Next.Groups["stat"].Value} {Last.Groups["subject"].Value} yesterday?" : null;
    }

    private static readonly Regex Solar = new(
        @"^how much (?:solar|pv)(?: energy| power)? did (?:i|we|my system|our system) (?:produce|generate|collect) yesterday$",
        RegexOptions.NonBacktracking);

    public static LiveHistoryQuery? Parse(string Question, TimeZoneInfo Zone, DateTimeOffset Now)
    {
        var Words = LiveSessionRules.Normalize(Question);
        var Match = Temperature.Match(Words);
        if (!Match.Success && !Solar.IsMatch(Words)) return null;
        var Today = TimeZoneInfo.ConvertTime(Now, Zone).Date;
        DateTimeOffset Midnight(DateTime Date) => new(Date, Zone.GetUtcOffset(Date));
        var Statistic = Match.Groups["stat"].Value switch
        {
            "highest" or "maximum" => "maximum",
            "lowest" or "minimum" => "minimum",
            "average" => "sample_mean",
            _ => "counter_increase"
        };
        return new(Midnight(Today.AddDays(-1)), Midnight(Today), Zone, Statistic, Match.Groups["subject"].Value);
    }

    public LiveHistoryQuery WithSensors(LiveHistorySettings Settings, string? Area = null) => this with
    {
        Sensor = Statistic == "counter_increase" ? Settings.SolarGeneration :
            Subject is "outdoor temperature" or "outside temperature" ? Settings.OutdoorTemperature :
            Area != null && Subject == LiveSessionRules.Normalize(Area) + " temperature" ? Settings.RoomTemperature : null
    };

    public InputDocument Metadata() => new(Guid.NewGuid(), "Home Assistant sensor metadata",
        $"Yesterday in {Zone.Id} spans {Start:yyyy-MM-ddTHH:mm:sszzz} to {End:yyyy-MM-ddTHH:mm:sszzz}." +
        (Sensor == null ? "" : $" The configured Home Assistant entity and exact search term for this measurement is {Sensor}.") +
        (Statistic == "counter_increase" ? " The inverter's cumulative kWh sensor has the Home Assistant search term " +
            "'accumulated solar generation'. Its history field counter_increase measures production for that period." : ""));

    public string? Format(DiagnosticRun Run, UserRequest Request, RequestResult Result)
    {
        if (Run.RunId != Result.RunId || Run.SatelliteId != Request.SatelliteId ||
            Run.ConversationId != Result.ConversationId || Run.Steps == null) return null;
        var Points = new List<(decimal Value, DateTimeOffset? At, string Unit)>();
        foreach (var Step in Run.Steps)
        {
            if (Step is not { Kind: "ToolCall", Name: "ha_get_history", Status: "succeeded", OutputTruncated: false } ||
                Step.Output is not { ValueKind: JsonValueKind.Array } Rows) continue;
            foreach (var Row in Rows.EnumerateArray())
            {
                if (Row.ValueKind != JsonValueKind.Object ||
                    Sensor != null && (!Row.TryGetProperty("entity_id", out var Entity) || Entity.GetString() != Sensor) ||
                    !Row.TryGetProperty("start", out var From) || From.GetDateTimeOffset() != Start ||
                    !Row.TryGetProperty("end", out var To) || (To.GetDateTimeOffset() - End).Duration() > TimeSpan.FromSeconds(1) ||
                    !Row.TryGetProperty(Statistic, out var Reading) || Reading.ValueKind != JsonValueKind.Number ||
                    !Reading.TryGetDecimal(out var Value) || !Row.TryGetProperty("unit", out var Units)) continue;
                var Unit = Units.GetString();
                if (Statistic == "counter_increase")
                {
                    if (Unit != "kWh" || Value < 0 || Sensor == null && (!Row.TryGetProperty("entity_id", out var Id) ||
                        Id.GetString()?.Contains("accumulated_solar_generation", StringComparison.Ordinal) != true)) continue;
                }
                else if (Unit is not ("°F" or "°C")) continue;
                DateTimeOffset? At = Row.TryGetProperty(Statistic + "_at", out var Time) &&
                    Time.ValueKind == JsonValueKind.String && Time.TryGetDateTimeOffset(out var Stamp) &&
                    Stamp >= Start && Stamp < End ? Stamp : null;
                Points.Add((Value, At, Unit));
            }
        }
        if (Points.Count == 0 || Points.Any(P => P.Unit != Points[0].Unit)) return null;
        if (Statistic == "counter_increase")
            return Points.Count == 1 ? FormattableString.Invariant($"Yesterday you generated {Points[0].Value:0.###} kilowatt-hours of solar energy.") : null;
        if (Statistic == "sample_mean" && Points.Count != 1) return null;
        var Best = Statistic == "maximum" ? Points.MaxBy(P => P.Value) : Points.MinBy(P => P.Value);
        var When = Best.At is { } AtTime && AtTime > Start
            ? " at " + TimeZoneInfo.ConvertTime(AtTime, Zone).ToString("h:mm tt", CultureInfo.InvariantCulture) : "";
        var Label = Statistic == "sample_mean" ? "average" : Statistic;
        return FormattableString.Invariant($"Yesterday's {Label} {Subject} was {Best.Value:0.##} degrees {(Best.Unit == "°F" ? "Fahrenheit" : "Celsius")}{When}.");
    }
}
