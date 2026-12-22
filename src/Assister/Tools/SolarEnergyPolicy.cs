using System.Text.Json;
using System.Text.RegularExpressions;
using Assister.Modules.HomeAssistant;

namespace Assister.Tools;

public static class SolarEnergyPolicy
{
    public static bool ActualThisWeek(string Message) => Matches(Message.Trim(),
        @"^how much (?:solar|pv|photovoltaic)(?: energy| power)? (?:have (?:i|we) (?:collected|generated|produced)|(?:did|do) (?:i|we) (?:collect|generate|produce)|has (?:my|our) system generated) (?:so far )?this week(?: so far)?[?.!]*$");

    public static async Task<string> WeekToDateAsync(ToolBroker Broker, IReadOnlySet<string> Selected,
        ToolExecutionContext Context, DateTimeOffset Now, string Zone, CancellationToken Token)
    {
        const string Missing = "I couldn't verify solar production since Monday from the inverter history.";
        var TimeZone = TimeZoneInfo.FindSystemTimeZoneById(string.IsNullOrWhiteSpace(Zone) ? "America/New_York" : Zone);
        var Today = TimeZoneInfo.ConvertTime(Now, TimeZone).Date;
        var Monday = Today.AddDays(-(((int)Today.DayOfWeek + 6) % 7));
        var Start = new DateTimeOffset(Monday, TimeZone.GetUtcOffset(Monday));
        async Task<JsonElement> Call(string Name, object Arguments) =>
            JsonSerializer.Deserialize<JsonElement>(await Broker.ExecuteAsync(
                new(Guid.NewGuid().ToString("N"), new(Name, JsonSerializer.Serialize(Arguments))), Selected, Context, Token));

        var Sensors = await Call("ha_search", new { query = "accumulated solar generation", domains = new[] { "sensor" } });
        if (Sensors.ValueKind != JsonValueKind.Array || Sensors.GetArrayLength() != 1) return Missing;
        var Sensor = Sensors[0];
        var Id = Sensor.GetProperty("entity_id").GetString();
        if (Sensor.GetProperty("unit").GetString() != "kWh" || Id is null ||
            !Matches(Id.Replace('_', ' '), @"\baccumulated solar generation\b")) return Missing;
        var History = await Call("ha_get_history", new { entity_ids = new[] { Id }, start = Start, end = Now });
        if (History.ValueKind != JsonValueKind.Array || History.GetArrayLength() != 1 ||
            !History[0].TryGetProperty("counter_increase", out var Increase) || Increase.ValueKind != JsonValueKind.Number)
            return Missing;
        return FormattableString.Invariant($"You've collected {Increase.GetDecimal():0.###} kilowatt-hours of solar energy so far this week.");
    }

    private static bool Matches(string Text, string Pattern) => Regex.IsMatch(Text, Pattern,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static bool ActualToday(string Message) => Matches(Message, @"\b(?:solar|pv|photovoltaic)\b")
        && Matches(Message, @"\b(?:today|so far today)\b")
        && Matches(Message, @"\b(?:generated?|generating|generation|produced?|production|yield|energy|how much)\b")
        && !Matches(Message, @"\b(?:forecast|estimate[ds]?|expected|predict\w*|will|tomorrow|yesterday)\b");

    public static bool IsDailyGeneration(HomeAssistantEntity Entity)
    {
        if (Entity.Domain != "sensor") return false;
        var Attributes = Entity.State.GetProperty("attributes");
        var Unit = Attributes.TryGetProperty("unit_of_measurement", out var Value) && Value.ValueKind == JsonValueKind.String ? Value.GetString() : null;
        if (Unit is not ("Wh" or "kWh" or "MWh")) return false;
        var Text = string.Join(' ', Entity.EntityId.Replace('_', ' '), Entity.Name, Entity.DeviceName, string.Join(' ', Entity.Aliases));
        return Matches(Text, @"\b(?:solar|pv|photovoltaic|inverter\w*)\b")
            && Matches(Text, @"\b(?:generation|generated|production|produced|yield|energy)\b")
            && Matches(Text, @"\b(?:today|daily|of the day)\b")
            && !Matches(Text, @"\b(?:forecast|estimate[ds]?|prediction|expected|consumption|consumed|load|battery|yesterday|tomorrow|remaining|lifetime|accumulated)\b");
    }

    public static HomeAssistantEntity[] FindDailyGeneration(IEnumerable<HomeAssistantEntity> Entities, string Query, string? Area, IReadOnlyList<string>? Domains)
    {
        var Candidates = Entities.Where(IsDailyGeneration);
        // Solar and PV are common request terms absent from inverter daily-counter names.
        var Search = Query.Contains('.') ? Query : Regex.Replace(Query,
            @"\b(?:solar|pv|photovoltaic|inverter|generation|generated|production|produced|energy|yield|power|today|daily|of|the|day|sensor|sensors)\b", "",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        return HomeAssistantEntitySearch.Find(Candidates, Search, Area, Domains);
    }
}
