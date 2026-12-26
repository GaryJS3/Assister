using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Assister.Contracts;
using Assister.Diagnostics;
using Assister.Intents;
using Assister.Modules.GoogleCalendar;
using Assister.Modules.HomeAssistant;
using Assister.Tools;

namespace Assister.Modules.Briefings;

public sealed class HouseholdMeasurements(HomeAssistantStateCache Cache, ToolBroker Broker, IConfiguration Configuration)
{
    private static readonly Regex Energy = new(
        @"^(?:(?:how much|how much more|how much less) (?<kind>solar(?: energy| power)?|power|electricity|energy) (?:did (?:i|we) (?:use|consume|produce|generate|collect)|have (?:i|we) (?:used|consumed|produced|generated|collected)) |compare (?<kind>solar(?: generation| production)?|electricity usage|energy usage) )(?<period>yesterday|today|this week)(?: (?:with|versus|to|than|compared to) (?<prior>last week|yesterday|the day before))?$",
        RegexOptions.NonBacktracking);
    private static readonly Regex Warmer = new(
        @"^which rooms are (?:warmer|hotter) than (?<limit>-?\d{1,3}(?:\.\d+)?)(?: degrees?)?(?: (?<unit>fahrenheit|celsius))?$", RegexOptions.NonBacktracking);
    private static readonly Regex Garage = new(
        @"^has the garage door been open for (?:more than |over )?(?<minutes>\d{1,3}|ten|five|fifteen|thirty) minutes$", RegexOptions.NonBacktracking);
    private const string Room = @"(?:(?:the|my|our) )?(?<room>[\p{L}\d]+(?: [\p{L}\d]+){0,3})";
    private static readonly Regex TemperatureExtreme = new(
        @"^(?:(?:what was|what is|whats|when was|what has been) (?:the )?(?<stat>highest|lowest|maximum|minimum|hottest|coldest) " +
        @"(?:" + Room + @" temperature|(?:temperature |its been )?in " + Room + @")" +
        @"|when was it (?:the )?(?<stat>hottest|coldest) in " + Room +
        @"|how (?<stat>hot|cold) (?:(?:did it get|has it been) in " + Room + @"|did " + Room + @" get|has " + Room + @" been)) " +
        @"(?<period>today|this week|(?:in |over )?the (?:last|past) hour)$", RegexOptions.NonBacktracking);
    private static NativeModuleResult Missing(string Source) => new($"I couldn't verify {Source}.", "unavailable");

    private static bool Comparable(string Period, string Prior) => (Period, Prior) is
        ("this week", "last week") or ("today", "yesterday") or ("yesterday", "the day before");

    internal static bool RelatedComparison(string Words, string Prior)
    {
        if (!Words.StartsWith("compare ", StringComparison.Ordinal)) return false;
        var Match = Energy.Match(Words);
        if (!Match.Success || !Comparable(Match.Groups["period"].Value, Match.Groups["prior"].Value)) return false;
        return Match.Groups["kind"].Value.StartsWith("solar", StringComparison.Ordinal)
            ? Regex.IsMatch(Prior, @"\bsolar\b")
            : Regex.IsMatch(Prior, @"\b(electricity|energy use|energy usage|power did (i|we) (use|consume))\b");
    }

    internal static (DateTimeOffset Start, DateTimeOffset End) Range(string Period, DateTimeOffset Now, TimeZoneInfo Zone, bool Prior)
    {
        var Local = TimeZoneInfo.ConvertTime(Now, Zone);
        var Today = DateOnly.FromDateTime(Local.DateTime);
        var Day = Period switch
        {
            "yesterday" => Today.AddDays(-1),
            "this week" => Today.AddDays(-(((int)Today.DayOfWeek + 6) % 7)),
            _ => Today
        };
        var Shift = Prior ? Period == "this week" ? -7 : -1 : 0;
        var Start = CalendarNotificationSettings.LocalTime(Day.AddDays(Shift), TimeOnly.MinValue, Zone);
        var End = Period == "yesterday" ? CalendarNotificationSettings.LocalTime(Today.AddDays(Shift), TimeOnly.MinValue, Zone)
            : Prior ? CalendarNotificationSettings.LocalTime(Today.AddDays(Shift), TimeOnly.FromDateTime(Local.DateTime), Zone) : Now;
        return (Start, End);
    }

    internal static async Task<JsonElement> ReadAsync(ToolBroker Broker, ToolExecutionContext Context, string Name, object Arguments, CancellationToken Token)
    {
        if (Name is not ("weather_forecast" or "ha_search" or "ha_get_history")) throw new InvalidOperationException();
        return JsonSerializer.Deserialize<JsonElement>(await Broker.ExecuteAsync(
            new(Guid.NewGuid().ToString("N"), new(Name, JsonSerializer.Serialize(Arguments))),
            new HashSet<string> { Name }, Context, Token));
    }

    internal async Task<NativeModuleResult> EnergyAsync(UserRequest Request, bool Solar, string Period, bool Compare,
        DateTimeOffset Now, TimeZoneInfo Zone, CancellationToken Token)
    {
        var Topic = Solar ? "solar generation" : "electricity use";
        var Query = Configuration[Solar ? "Briefings:SolarEntity" : "Briefings:ConsumptionEntity"]?.Trim();
        var Configured = !string.IsNullOrEmpty(Query);
        if (!Configured && !Solar) return Missing(Topic + " without a configured consumption meter");
        var Context = new ToolExecutionContext(Request, [], RunTracing.RunId);
        var Sensors = await ReadAsync(Broker, Context, "ha_search",
            new { query = Configured ? Query : "accumulated solar generation", domains = new[] { "sensor" } }, Token);
        if (Sensors.ValueKind != JsonValueKind.Array || Sensors.GetArrayLength() != 1) return Missing(Topic);
        var Id = Sensors[0].GetProperty("entity_id").GetString();
        if (Id == null || (Configured ? Id != Query : !Id.Contains("accumulated_solar_generation", StringComparison.Ordinal)))
            return Missing(Topic);
        var Unit = Sensors[0].GetProperty("unit").GetString();
        if (Unit is not ("Wh" or "kWh" or "MWh")) return Missing(Topic);

        async Task<decimal?> Increase(bool Prior)
        {
            var (Start, End) = Range(Period, Now, Zone, Prior);
            if (End <= Start || End - Start > TimeSpan.FromDays(7)) return null;
            var History = await ReadAsync(Broker, Context, "ha_get_history", new { entity_ids = new[] { Id }, start = Start, end = End }, Token);
            if (History.ValueKind != JsonValueKind.Array || History.GetArrayLength() != 1 ||
                History[0].GetProperty("entity_id").GetString() != Id || History[0].GetProperty("unit").GetString() != Unit ||
                !History[0].TryGetProperty("counter_increase", out var Increase) || !Increase.TryGetDecimal(out var Value) ||
                Value is < 0 or > 1_000_000_000_000m) return null;
            return Unit switch { "Wh" => Value / 1000, "MWh" => Value * 1000, _ => Value };
        }

        if (await Increase(false) is not { } Current) return Missing(Topic + " " + Period);
        var Subject = Solar ? "Solar generation" : "Electricity use";
        var Label = Period == "yesterday" ? Period : Period + " so far";
        var Answer = FormattableString.Invariant($"{Subject} {Label} was {Current:0.###} kilowatt-hours.");
        if (!Compare) return new(Answer, "succeeded");
        if (await Increase(true) is not { } Previous)
            return new(Answer + " I couldn't verify the comparison period.", "unavailable");
        var PreviousLabel = Period switch { "this week" => "the same period last week", "today" => "the same period yesterday", _ => "the day before" };
        var Direction = Current >= Previous ? "more" : "less";
        return new(Answer + (Current == Previous ? $" That's the same as {PreviousLabel}." :
            FormattableString.Invariant($" That's {Math.Abs(Current - Previous):0.###} kilowatt-hours {Direction} than {PreviousLabel}.")), "succeeded");
    }

    // For an unqualified "how hot did it get", report today's local window
    // explicitly. Match the original first so a stated period always wins.
    private static Match RoomHistory(string Words)
    {
        var Explicit = TemperatureExtreme.Match(Words);
        return !Explicit.Success && (Words.StartsWith("how hot ") || Words.StartsWith("how cold "))
            ? TemperatureExtreme.Match(Words + " today") : Explicit;
    }

    internal static bool IsRoomHistory(string Words) => RoomHistory(Words).Success;

    private async Task<NativeModuleResult?> RoomHistoryAsync(UserRequest Request, Match Match, DateTimeOffset Now,
        TimeZoneInfo Zone, string? Preferred, CancellationToken Token)
    {
        var RoomName = Match.Groups["room"].Value;
        var Id = Configuration["Briefings:Rooms:" + RoomName]?.Trim();
        if (string.IsNullOrEmpty(Id)) return null;
        var Snapshot = Cache.Snapshot();
        var Sensor = Snapshot.Entities.FirstOrDefault(E => E.EntityId == Id);
        var Period = Match.Groups["period"].Value;
        var Hour = Period.EndsWith("hour", StringComparison.Ordinal);
        var Label = Hour ? "in the last hour" : Period;
        var MissingReading = Missing($"the {RoomName} temperature {Label}");
        if (Snapshot.IsStale || Sensor is not { Domain: "sensor", IsTemperature: true }) return MissingReading;

        // A rolling hour is elapsed time, even over a clock change. Calendar periods start at local midnight.
        var Start = Hour ? Now.AddHours(-1) : Range(Period, Now, Zone, false).Start;
        if (Start >= Now) return MissingReading;
        var Context = new ToolExecutionContext(Request, [], RunTracing.RunId);
        var Found = await ReadAsync(Broker, Context, "ha_search", new { query = Id, domains = new[] { "sensor" } }, Token);
        if (Found.ValueKind != JsonValueKind.Array || !Found.EnumerateArray().Any(E => E.GetProperty("entity_id").GetString() == Id))
            return MissingReading;
        var Rows = await ReadAsync(Broker, Context, "ha_get_history", new { entity_ids = new[] { Id }, start = Start, end = Now }, Token);
        if (Rows.ValueKind != JsonValueKind.Array || Rows.GetArrayLength() != 1) return MissingReading;
        var Row = Rows[0];
        var Stat = Match.Groups["stat"].Value is "lowest" or "minimum" or "coldest" or "cold" ? "minimum" : "maximum";
        if (Row.GetProperty("entity_id").GetString() != Id || Row.GetProperty("start").GetDateTimeOffset() != Start ||
            Row.GetProperty("end").GetDateTimeOffset() != Now || Row.GetProperty("unit").GetString() is not ("°C" or "°F") ||
            !Row.TryGetProperty(Stat, out var Reading) || Reading.ValueKind != JsonValueKind.Number ||
            !Reading.TryGetDecimal(out var Value) || Value is < -500 or > 500) return MissingReading;
        var From = Row.GetProperty("unit").GetString()![1..];
        var To = Preferred is "C" or "F" ? Preferred : From;
        var When = "";
        // HA includes the initial state at the boundary. It does not say when that value was reached.
        if (Row.TryGetProperty(Stat + "_at", out var Peak) && Peak.ValueKind == JsonValueKind.String &&
            Peak.TryGetDateTimeOffset(out var Stamp) && Stamp > Start && Stamp <= Now)
            When = " at " + TimeZoneInfo.ConvertTime(Stamp, Zone).ToString(
                Period == "this week" ? "h:mm tt 'on' dddd" : "h:mm tt", CultureInfo.InvariantCulture);
        else if (Match.Value.StartsWith("when ", StringComparison.Ordinal)) When = ". I couldn't verify the exact time";
        return new(FormattableString.Invariant($"The {Stat} {RoomName} temperature {Label} was {ConvertTemperature(Value, From, To):0.#} degrees {(To == "F" ? "Fahrenheit" : "Celsius")}{When}."), "succeeded");
    }

    public async Task<NativeModuleResult?> TryHandleAsync(UserRequest Request, DateTimeOffset Now, TimeZoneInfo Zone, CancellationToken Token, string? Preferred = null)
    {
        var Text = LanguageParser.Normalize(Request.Message);
        var Words = Text.Replace("'", "").Replace("’", "");
        if (CurrentWeather.Matches(Words))
            return CurrentWeather.Read(Cache.Snapshot(), Configuration, Preferred);
        var Extreme = RoomHistory(Words);
        if (Extreme.Success) return await RoomHistoryAsync(Request, Extreme, Now, Zone, Preferred, Token);
        var Match = Energy.Match(Text);
        if (Match.Success)
        {
            var Period = Match.Groups["period"].Value;
            var Prior = Match.Groups["prior"].Value;
            var Solar = Match.Groups["kind"].Value.StartsWith("solar");
            var Comparing = Prior.Length > 0;
            if (Solar && Regex.IsMatch(Text, @"\b(use|used|consume|consumed)\b") ||
                !Solar && Regex.IsMatch(Text, @"\b(produce|produced|generate|generated|collect|collected)\b") ||
                !Comparing && (Text.StartsWith("compare ") || Text.Contains(" more ") || Text.Contains(" less "))) return null;
            // Keep established solar routes for the daily sensor and the Office history formatter.
            if (Solar && !Comparing && (Period != "yesterday" || Request.Documents != null)) return null;
            if (Comparing && !Comparable(Period, Prior)) return null;
            return await EnergyAsync(Request, Solar, Period, Comparing, Now, Zone, Token);
        }
        var Lights = Text is "what lights are on" or "what lights are still on" or "which lights are on" or "which lights are still on";
        var Threshold = Warmer.Match(Text);
        var Door = Garage.Match(Text);
        if (!Lights && !Threshold.Success && !Door.Success) return null;
        var Snapshot = Cache.Snapshot();
        if (Snapshot.IsStale) return Missing("the current Home Assistant state");
        if (Lights)
        {
            var Known = Snapshot.Entities.Where(E => E.Domain == "light").ToArray();
            var Available = Known.Where(E => E.State.GetProperty("state").GetString() is "on" or "off").ToArray();
            if (Available.Length == 0) return Missing("which lights are on");
            var On = Available.Where(E => E.State.GetProperty("state").GetString() == "on").Select(E => E.Name).ToArray();
            var Answer = On.Length == 0 ? "All reporting lights are off." : "Lights on include " + Names(On) + ".";
            return new(Answer + (Known.Length > Available.Length ? " Some lights aren't reporting." : ""), "succeeded");
        }
        if (Threshold.Success)
        {
            var Limit = decimal.Parse(Threshold.Groups["limit"].Value, CultureInfo.InvariantCulture);
            var Celsius = Threshold.Groups["unit"].Success ? Threshold.Groups["unit"].Value == "celsius" : (Preferred ?? Configuration["Briefings:TemperatureUnit"]) == "C";
            var Values = Temperatures(Snapshot, Celsius);
            if (Values.Count == 0) return Missing("room temperatures");
            var Rooms = Values.Where(V => V.Value > Limit).Select(V => V.Key).ToArray();
            var Unit = Celsius ? "Celsius" : "Fahrenheit";
            return new(Rooms.Length == 0 ? $"No reporting rooms are above {Limit} degrees {Unit}." :
                $"Rooms above {Limit} degrees {Unit} include {Names(Rooms)}.", "succeeded");
        }
        var Entity = Snapshot.Entities.SingleOrDefault(E => E.EntityId == Configuration["Briefings:GarageEntity"]);
        if (Entity == null || Entity.Domain is not ("cover" or "binary_sensor")) return Missing("the garage door");
        var State = Entity.State.GetProperty("state").GetString();
        if (State is "closed" or "off") return new("No, the garage door is closed.", "succeeded");
        if (State is not ("open" or "on") || !Entity.State.TryGetProperty("last_changed", out var Changed) ||
            !Changed.TryGetDateTimeOffset(out var Since) || Since > Now) return Missing("how long the garage door has been open");
        var Minutes = Door.Groups["minutes"].Value switch { "ten" => 10, "five" => 5, "fifteen" => 15, "thirty" => 30, var N => int.Parse(N) };
        return new((Now - Since > TimeSpan.FromMinutes(Minutes) ? "Yes" : "No") +
            $", it has been open for about {Math.Round((Now - Since).TotalMinutes)} minutes.", "succeeded");
    }

    private static string Names(string[] Items) => string.Join(", ", Items.Take(8).Select(S => S[..Math.Min(64, S.Length)])) +
        (Items.Length > 8 ? $" and {Items.Length - 8} more" : "");

    internal static decimal ConvertTemperature(decimal Value, string From, string To) =>
        From == To ? Value : From == "F" ? (Value - 32) * 5 / 9 : Value * 9 / 5 + 32;

    internal static bool TryTemperature(HomeAssistantEntity Entity, out decimal Value, out string Unit)
    {
        Unit = "";
        Value = 0;
        if (!Entity.IsTemperature || !decimal.TryParse(Entity.State.GetProperty("state").GetString(),
            NumberStyles.Float, CultureInfo.InvariantCulture, out Value) || Value is < -500 or > 500 ||
            !Entity.State.GetProperty("attributes").TryGetProperty("unit_of_measurement", out var Source) ||
            Source.ValueKind != JsonValueKind.String) return false;
        Unit = Source.GetString()!.TrimStart('°');
        return Unit is "F" or "C";
    }

    internal Dictionary<string, decimal> Temperatures(HomeAssistantSnapshot Snapshot, bool Celsius)
    {
        var Values = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        if (Snapshot.IsStale) return Values;
        foreach (var Source in Configuration.GetSection("Briefings:Rooms").GetChildren())
        {
            var Entity = Snapshot.Entities.SingleOrDefault(E => E.EntityId == Source.Value);
            if (Entity != null && TryTemperature(Entity, out var Value, out var Unit))
                Values[Source.Key] = ConvertTemperature(Value, Unit, Celsius ? "C" : "F");
        }
        return Values;
    }
}
