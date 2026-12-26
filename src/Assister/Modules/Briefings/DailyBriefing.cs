using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Assister.Contracts;
using Assister.Diagnostics;
using Assister.Interactions;
using Assister.Modules.GoogleCalendar;
using Assister.Modules.HomeAssistant;
using Assister.Persistence;
using Assister.Tools;
using Assister.Voice;

namespace Assister.Modules.Briefings;

public sealed class DailyBriefing(LocalStore Store, HouseholdMeasurements Measurements, ToolBroker Broker,
    HomeAssistantStateCache Cache, CalendarStore Calendars, GoogleCalendarClient CalendarClient,
    CalendarRecipients Recipients, IConfiguration Config, ILogger<DailyBriefing> Logger, RichNotificationBridge? Rich = null)
{
    public TimeZoneInfo Zone { get; } = TimeZoneInfo.FindSystemTimeZoneById(Config["Assister:TimeZone"] ?? "America/New_York");

    private async Task<string?> PreferredUnitAsync(string Satellite, CancellationToken Token)
    {
        var Rows = await Store.QueryAsync("SELECT Unit FROM BriefingPreferences WHERE SatelliteId=$p0 AND Unit IS NOT NULL", Token, Satellite);
        return Rows.FirstOrDefault()?[0];
    }

    internal async Task<string> TemperatureAsync(string Satellite, HomeAssistantEntity Entity, string Response, CancellationToken Token)
    {
        if (!Entity.IsTemperature || !HouseholdMeasurements.TryTemperature(Entity, out var Value, out var Unit) ||
            await PreferredUnitAsync(Satellite, Token) is not { } Preferred || Preferred == Unit) return Response;
        var Converted = HouseholdMeasurements.ConvertTemperature(Value, Unit, Preferred);
        var Name = Preferred == "C" ? "Celsius" : "Fahrenheit";
        return FormattableString.Invariant($"{Entity.Name} is {Converted:0.#} degrees {Name}.");
    }

    public async Task<NativeModuleResult?> TryHandleAsync(UserRequest Request, DateTimeOffset Now, CancellationToken Token)
    {
        var Words = LiveSessionRules.Normalize(Request.Message);
        if (Words is "remember that i prefer temperatures in fahrenheit" or "remember that i prefer temperatures in celsius"
            or "use celsius for temperatures" or "use fahrenheit for temperatures" or "use default temperature units")
        {
            string? Unit = Words.Contains("fahrenheit") ? "F" : Words.Contains("celsius") ? "C" : null;
            await Store.ExecuteAsync("""
                INSERT INTO BriefingPreferences(SatelliteId,Unit) VALUES($p0,$p1)
                ON CONFLICT(SatelliteId) DO UPDATE SET Unit=excluded.Unit
                """, Token, Request.SatelliteId, Unit);
            var Label = Unit switch { "C" => "Celsius", "F" => "Fahrenheit", _ => "the default units" };
            return new($"I'll use {Label} for current temperatures and briefings here.", "succeeded");
        }
        if (Words is "keep my morning briefing short" or "keep my morning briefing detailed" or
            "keep my daily briefing short" or "keep my daily briefing detailed")
        {
            var Short = Words.EndsWith("short");
            await Store.ExecuteAsync("""
                INSERT INTO BriefingPreferences(SatelliteId,Short) VALUES($p0,$p1)
                ON CONFLICT(SatelliteId) DO UPDATE SET Short=excluded.Short
                """, Token, Request.SatelliteId, Short ? 1 : 0);
            return new(Short ? "I'll keep briefings short here." : "I'll give detailed briefings here.", "succeeded");
        }
        if (Words is "whats my day looking like" or "what is my day looking like" or "how does my day look" or
            "give me my daily briefing" or "give me my morning briefing" or "morning briefing" or "daily briefing")
            return await BuildAsync(Request, Now, Token);
        var UnitChoice = Words.StartsWith("which rooms ") || HouseholdMeasurements.IsRoomHistory(Words) || CurrentWeather.Matches(Words)
            ? await PreferredUnitAsync(Request.SatelliteId, Token) : null;
        return await Measurements.TryHandleAsync(Request, Now, Zone, Token, UnitChoice);
    }

    public async Task<NativeModuleResult> BuildAsync(UserRequest Request, DateTimeOffset Now, CancellationToken Token)
    {
        var Today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(Now, Zone).DateTime);
        var End = CalendarNotificationSettings.LocalTime(Today.AddDays(1), TimeOnly.MinValue, Zone);
        var Preference = (await Store.QueryAsync("SELECT Short,Unit FROM BriefingPreferences WHERE SatelliteId=$p0", Token, Request.SatelliteId)).FirstOrDefault();
        var Short = Preference?[0] switch { "1" => true, "0" => false, _ => Config.GetValue("Briefings:Short", false) };
        var Units = Preference?[1] is "C" or "F" ? Preference[1] : Config["Briefings:TemperatureUnit"];
        var Parts = new List<string> { $"Today is {CalendarSpeech.Date(Today)}." };
        var Missing = new HashSet<string>();
        var RichRoute = Request.SatelliteId.StartsWith("client-conversation-", StringComparison.Ordinal);
        var Reminders = await Store.QueryAsync("""
            SELECT Message, NextDueAt FROM Reminders
            WHERE Status='active' AND (SatelliteId=$p0 OR SatelliteId=$p1) AND NextDueAt >= $p2 AND NextDueAt < $p3
              AND NOT EXISTS(SELECT 1 FROM ReminderPauses WHERE ReminderId=Reminders.Id)
            ORDER BY NextDueAt, Id LIMIT 101
            """, Token, Request.SatelliteId, RichRoute ? Request.SatelliteId : "all", Now.ToUnixTimeSeconds(), End.ToUnixTimeSeconds());
        var Items = new List<(DateTimeOffset Time, string Text)>();
        foreach (var Row in Reminders)
        {
            var Due = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(long.Parse(Row[1], CultureInfo.InvariantCulture)), Zone);
            Items.Add((Due, $"At {CalendarSpeech.Time(Due)}, remember to {Title(Row[0])}."));
        }

        // Honor existing announcement destinations, including the rich client's owner binding.
        var Allowed = Calendars.Snapshot().SelectMany(Account => Account.Calendars
            .Where(C => C.Enabled && C.Announce && C.Notifications is not { DailyTimes.Length: 0, Before.Length: 0 } && (RichRoute
                ? Request.DeviceId != null && Recipients.ResolveClients(C).Any(R => R.ClientId == Request.DeviceId && R.Owner == Rich?.Owner(Request.SatelliteId))
                : C.AllSatellites || C.SatelliteTargets.Contains(Request.SatelliteId)))
            .Select(C => (Account.Id, Calendar: C))).ToArray();
        using var Budget = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Budget.CancelAfter(TimeSpan.FromSeconds(10));
        async Task Include(string Name, Func<CancellationToken, Task> Load)
        {
            try
            {
                Budget.Token.ThrowIfCancellationRequested();
                await Load(Budget.Token);
            }
            catch (Exception Error) when (!Token.IsCancellationRequested)
            {
                Missing.Add(Name);
                Logger.LogWarning("Briefing source {Name} unavailable ({Type}).", Name, Error.GetType().Name);
            }
        }
        foreach (var (Account, Calendar) in Allowed.Take(8))
        {
            await Include("calendar", async Ct =>
            {
                var Page = await CalendarClient.Events(Account, Calendar.Id, Now, End, null, Ct, 10);
                foreach (var Item in Page["items"]!.AsArray().OfType<JsonObject>().Take(10))
                {
                    if (Item["status"]?.GetValue<string>() == "cancelled" || CalendarScheduler.Start(Item, Zone.Id) is not { } Start) continue;
                    var When = Item["start"]?["date"] != null ? "All day" : Start < Now ? "In progress" :
                        "At " + CalendarSpeech.Time(TimeZoneInfo.ConvertTime(Start, Zone));
                    Items.Add((Start, $"{When}, {Title(Item["summary"]?.GetValue<string>() ?? "Untitled event")}."));
                }
            });
        }
        if (Allowed.Length > 8) Missing.Add("additional calendars");
        Parts.AddRange(Items.OrderBy(I => I.Time).Take(Short ? 1 : 4).Select(I => I.Text));
        if (Items.Count == 0 && Missing.Count == 0)
            Parts.Add(Allowed.Length == 0 ? "No upcoming reminders here today." : "No upcoming events or reminders here today.");

        var Snapshot = Cache.Snapshot();
        if (Config.GetValue("Briefings:Weather", true) && (Config["Weather:EntityId"] is { Length: > 0 } ||
            Snapshot.Entities.Any(E => E.Domain == "weather")))
        {
            await Include("weather", async Ct =>
            {
                var Context = new ToolExecutionContext(Request, [], RunTracing.RunId) { ForecastAllowed = true };
                var Forecast = await HouseholdMeasurements.ReadAsync(Broker, Context, "weather_forecast", new { type = "daily" }, Ct);
                if (ForecastLine(Forecast, Today, Zone, Units) is { } Weather) Parts.Add(Weather);
                else Missing.Add("weather");
            });
        }
        if (Config["Briefings:GarageEntity"] is { Length: > 0 })
        {
            var Door = Snapshot.Entities.SingleOrDefault(E => E.EntityId == Config["Briefings:GarageEntity"]);
            if (Snapshot.IsStale || Door is not { Domain: "cover" or "binary_sensor" } || Door.IsUnavailable)
                Missing.Add("the garage door");
            else if (Door.State.GetProperty("state").GetString() is "open" or "on")
                Parts.Add("The garage door is open.");
        }
        if (!Short)
        {
            var Celsius = Units == "C";
            var Rooms = Measurements.Temperatures(Snapshot, Celsius);
            if (Rooms.Count > 0)
                Parts.Add(string.Join(", ", Rooms.Take(3).Select(R => $"{R.Key} is {R.Value:0.#}")) +
                    (Celsius ? " degrees Celsius." : " degrees Fahrenheit."));
            else if (Config.GetSection("Briefings:Rooms").GetChildren().Any()) Missing.Add("room temperatures");
            if (Config["Briefings:SolarEntity"] is { Length: > 0 } ||
                Snapshot.Entities.Any(E => E.EntityId.Contains("accumulated_solar_generation")))
            {
                await Include("solar generation", async Ct =>
                {
                    var Solar = await Measurements.EnergyAsync(Request, true, "yesterday", false, Now, Zone, Ct);
                    if (Solar.Outcome == "succeeded") Parts.Add(Solar.Response);
                    else Missing.Add("solar generation");
                });
            }
        }
        Token.ThrowIfCancellationRequested();
        if (Missing.Count > 0) Parts.Add("I couldn't verify " + string.Join(" or ", Missing) + ".");
        return new(string.Join(" ", Parts), Parts.Count == 2 && Missing.Count > 0 ? "unavailable" : "succeeded");
    }

    private static string Title(string Value)
    {
        var Text = Value.Trim().TrimEnd('.', '!', '?');
        return Text.Length <= 72 ? Text : Text[..69] + "...";
    }

    internal static string? ForecastLine(JsonElement Forecast, DateOnly Today, TimeZoneInfo Zone, string? Units = null)
    {
        if (!Forecast.TryGetProperty("forecast", out var Days)) return null;
        foreach (var Day in Days.EnumerateArray())
        {
            if (!Day.TryGetProperty("datetime", out var At) || !At.TryGetDateTimeOffset(out var Time)
                || DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(Time, Zone).DateTime) != Today ||
                !Day.TryGetProperty("condition", out var Condition) || Condition.GetString() is not { Length: > 0 and <= 48 } Word) continue;
            var High = "";
            if (Day.TryGetProperty("temperature", out var Value) && Value.ValueKind == JsonValueKind.Number &&
                Value.TryGetDecimal(out var Degrees) && Degrees is >= -500 and <= 500 &&
                Forecast.TryGetProperty("temperature_unit", out var Unit) && Unit.GetString() is "°F" or "°C")
            {
                var From = Unit.GetString()![1..];
                var To = Units is "C" or "F" ? Units : From;
                High = $", with a high of {HouseholdMeasurements.ConvertTemperature(Degrees, From, To):0.#} degrees {(To == "F" ? "Fahrenheit" : "Celsius")}";
            }
            return $"Today's forecast is {Word.Replace('-', ' ')}{High}.";
        }
        return null;
    }
}
