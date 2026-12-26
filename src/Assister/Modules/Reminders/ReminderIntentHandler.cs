using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json;
using Assister.Contracts;
using Assister.Persistence;
using Assister.Tools;

namespace Assister.Modules.Reminders;

public sealed record PendingReminderTime(string Request, int PeriodPosition, DateTimeOffset CreatedAt);

public sealed record ReminderSchedule(int Hour, int Minute, DayOfWeek? Weekday)
{
    public DateTimeOffset Next(DateTimeOffset After, TimeZoneInfo Zone)
    {
        var Date = TimeZoneInfo.ConvertTime(After, Zone).Date;
        for (var Index = 0; Index < 9; Index++, Date = Date.AddDays(1))
        {
            if (Weekday is { } Day && Date.DayOfWeek != Day) { continue; }
            var Local = Date.AddHours(Hour).AddMinutes(Minute);
            while (Zone.IsInvalidTime(Local)) { Local = Local.AddMinutes(1); }
            var Offset = Zone.IsAmbiguousTime(Local) ? Zone.GetAmbiguousTimeOffsets(Local).Min() : Zone.GetUtcOffset(Local);
            var Candidate = new DateTimeOffset(Local, Offset).ToUniversalTime();
            if (Candidate > After) { return Candidate; }
        }
        throw new InvalidOperationException("Unable to calculate next occurrence.");
    }
}

public sealed partial class ReminderIntentHandler(LocalStore Store, IConfiguration Configuration,
    Assister.Interactions.RichNotificationBridge? Rich = null)
{
    [GeneratedRegex(@"^remind me to (?<message>.+?) (?<schedule>every night|every evening|every morning|every day|daily|(?:every |on )?(?:sunday|monday|tuesday|wednesday|thursday|friday|saturday)(?: night| evening| morning)?) at (?<hour>" +
        SpokenNumber.Pattern + @")(?::(?<minute>[0-9]{2}))?\s*(?<period>am|pm)?[.!]?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex CreatePattern();

    public static bool Recognizes(string Text) => Text.Trim().StartsWith("remind me", StringComparison.OrdinalIgnoreCase) || ReminderPauses.Recognizes(Text.Trim())
        || Regex.IsMatch(Text.Trim(), @"^(?:(?:list|show)(?: me)?(?: my)? reminders|what are my reminders|cancel (?:my )?reminder .+)[.!?]?$", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));

    public async Task<string?> TryHandleAsync(UserRequest Request, CancellationToken Token, bool AllowModelFallback = false) =>
        (await TryHandleResultAsync(Request, null, Token, AllowModelFallback))?.Response;

    public async Task<NativeModuleResult?> TryHandleResultAsync(UserRequest Request, DeviceConversationContext? Context,
        CancellationToken Token, bool AllowModelFallback = false, PendingReminderTime? Previous = null)
    {
        var Text = Request.Message.Trim();
        if (Previous != null && DateTimeOffset.UtcNow - Previous.CreatedAt <= TimeSpan.FromMinutes(2) &&
            Regex.Match(Text, @"^(?<period>[ap])\.?\s*m\.?(?: please)?[.!]?$", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100)) is { Success: true } Answer)
            Text = Previous.Request.Insert(Previous.PeriodPosition, " " + Answer.Groups["period"].Value + "m");
        NativeModuleResult AskPeriod(int Position)
        {
            if (Context != null) Context.ReminderTime = new(Text, Position, DateTimeOffset.UtcNow);
            return new(Context == null ? "Please repeat the reminder with AM or PM, or use a 24-hour time." : "Do you mean AM or PM?", "ambiguous");
        }
        if (ReminderPauses.Recognizes(Text))
            return await ReminderPauses.HandleAsync(Store, Request.SatelliteId, Text,
                TimeZoneInfo.FindSystemTimeZoneById(Configuration["Assister:TimeZone"] ?? "America/New_York"), DateTimeOffset.UtcNow, Token);
        var Tail = Regex.Match(Text, @"^remind me to (?<message>.+?) (?<when>at " + SpokenNumber.Pattern + @"(?::[0-9]{2})?\s*(?:am|pm)?|in " +
            SpokenNumber.Duration + @")[.!]?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        if (Tail.Success && !CreatePattern().IsMatch(Text) && !ReminderRequestPolicy.Recurring(Text) &&
            !Regex.IsMatch(Tail.Groups["message"].Value, @"\b(?:sunday|monday|tuesday|wednesday|thursday|friday|saturday|next week|next month)\b", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100)))
            Text = $"remind me {Tail.Groups["when"].Value} to {Tail.Groups["message"].Value}";
        var Creation = Regex.Match(Text, @"^(?:remind me (?<when>(?:in|at) .+?)|(?:set|create|add|schedule) (?:an? )?(?:alarm reminder|alarm|reminder) (?<when>(?:for|at|in) .+?)) to (?<message>.+?)[.!]?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        if (Creation.Success && !ReminderRequestPolicy.Recurring(Text))
        {
            var When = Creation.Groups["when"];
            var Clock = Regex.Match(When.Value, @"^(?:at|for) (?<hour>" + SpokenNumber.Pattern + @")(?::(?<minute>[0-9]{2}))?\s*(?<period>am|pm)?$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            var Schedule = When.Value;
            if (Clock.Success)
            {
                var Hours = Clock.Groups["hour"];
                var Value = SpokenNumber.Parse(Hours.Value);
                Schedule = Schedule.Remove(Hours.Index, Hours.Length).Insert(Hours.Index, Value.ToString(CultureInfo.InvariantCulture));
                Text = Text.Remove(When.Index, When.Length).Insert(When.Index, Schedule);
                if (Value is >= 1 and <= 12 && !Clock.Groups["period"].Success &&
                    (!Clock.Groups["minute"].Success || int.Parse(Clock.Groups["minute"].Value, CultureInfo.InvariantCulture) < 60))
                    return AskPeriod(When.Index + Schedule.Length);
            }
            if (!Clock.Success && !Schedule.StartsWith("in ", StringComparison.OrdinalIgnoreCase))
                return AllowModelFallback ? null : new("Please give a single time with AM or PM, or use a 24-hour time.", "invalid-request");
            if (ReminderRequestPolicy.ValidateTime(Schedule) is { } TimeError) return new(TimeError, "invalid-request");
            Request = Request with { Message = Text };
            var Local = ReminderRequestPolicy.Clock(Schedule) ?? (0, 0);
            var Tool = new Assister.Tools.ReminderTool("reminder_create", Store, Configuration, Rich);
            using var Step = Assister.Diagnostics.RunTracing.Start("ToolCall", "reminder_create", "Create a one-time schedule from the current request without a model.");
            var Arguments = JsonSerializer.SerializeToElement(new { message = Creation.Groups["message"].Value, hour = Local.Item1, minute = Local.Item2, weekday = -1 });
            Step.Input(Arguments);
            var Result = await Tool.ExecuteAsync(Arguments, new(Request, []), Token);
            var Output = JsonSerializer.Deserialize<JsonElement>(Result);
            Step.Output(Output);
            if (Output.TryGetProperty("error", out var Error)) { Step.Complete("rejected"); return new(Error.GetString()!, "invalid-request"); }
            Step.Complete();
            return new(ReminderRequestPolicy.Confirmation(Output.GetProperty("reminder").Deserialize<ReminderItem>()!), "succeeded");
        }
        var RichClient = Rich?.Owner(Request.SatelliteId) is not null;
        var Broadcast = RichClient ? Request.SatelliteId : "all";
        if (!Recognizes(Text)) { return null; }
        if (!Text.StartsWith("remind me", StringComparison.OrdinalIgnoreCase))
        {
            var Rows = await Store.QueryAsync("SELECT Id,Message,NextDueAt,(SELECT ReminderId FROM ReminderPauses WHERE ReminderId=Reminders.Id) FROM Reminders WHERE (SatelliteId=$p0 OR SatelliteId=$p1) AND Status='active' ORDER BY NextDueAt LIMIT 100", Token, Request.SatelliteId, Broadcast);
            var Cancel = Regex.Match(Text, @"^cancel (?:my )?reminder (?:to )?(?<name>.+?)[.!]?$", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
            if (Cancel.Success)
            {
                var Name = Cancel.Groups["name"].Value;
                var Matches = Rows.Where(Row => Row[0].Equals(Name, StringComparison.OrdinalIgnoreCase) || Row[1].Equals(Name, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (Matches.Length == 0) return new("There is no matching reminder on this satellite.", "unavailable");
                if (Matches.Length > 1) return new("Several reminders have that name. Please cancel using its ID from the reminder list.", "ambiguous");
                var Changed = await Store.ExecuteAsync("UPDATE Reminders SET Status='cancelled' WHERE Id=$p0 AND Message=$p1 AND (SatelliteId=$p2 OR SatelliteId=$p3) AND Status='active'",
                    Token, Matches[0][0], Matches[0][1], Request.SatelliteId, Broadcast);
                return Changed == 1 ? new($"Cancelled your reminder to {Matches[0][1]}.", "succeeded") : new("That reminder changed. Please list your reminders again.", "unavailable");
            }
            return new(Rows.Count == 0 ? "There are no active reminders on this satellite." : string.Join(" ", Rows.Select(Row =>
                $"{Row[1]} (ID {Row[0]}), " + (Row[3] == "" ? $"next at {LocalTime(long.Parse(Row[2], CultureInfo.InvariantCulture))}." : "paused."))), "succeeded");
        }
        var Match = CreatePattern().Match(Text);
        if (!Match.Success && AllowModelFallback) { return null; }
        if (!Match.Success) return new("Please include a schedule, such as every night at 8 or every Sunday at 6 PM.", "invalid-request");
        var Hour = SpokenNumber.Parse(Match.Groups["hour"].Value);
        var Minute = Match.Groups["minute"].Success ? int.Parse(Match.Groups["minute"].Value, CultureInfo.InvariantCulture) : 0;
        var Period = Match.Groups["period"].Value.ToLowerInvariant();
        var ScheduleText = Match.Groups["schedule"].Value.ToLowerInvariant();
        if (Minute > 59 || Hour > 23 || (Period.Length > 0 && (Hour < 1 || Hour > 12))) return new("Please use a valid time, such as 8 PM or 20:00.", "invalid-request");
        if (Period.Length == 0 && Hour is >= 1 and <= 12)
        {
            Period = ScheduleText.Contains("night") || ScheduleText.Contains("evening") ? "pm" : ScheduleText.Contains("morning") ? "am" : "";
            if (Period.Length == 0) return AskPeriod(Text.TrimEnd('.', '!').Length);
        }
        if (Period.Length > 0) { Hour = Hour % 12 + (Period == "pm" ? 12 : 0); }
        DayOfWeek? Weekday = null;
        foreach (var Day in Enum.GetValues<DayOfWeek>())
        {
            if (ScheduleText.Contains(Day.ToString(), StringComparison.OrdinalIgnoreCase)) { Weekday = Day; break; }
        }
        var Zone = TimeZoneInfo.FindSystemTimeZoneById(Configuration["Assister:TimeZone"] ?? "America/New_York");
        var Message = Match.Groups["message"].Value.Trim();
        if (Message.Length > 500) return new("Please keep the reminder message under 500 characters.", "invalid-request");
        var Count = await Store.QueryAsync("SELECT Id FROM Reminders WHERE (SatelliteId=$p0 OR SatelliteId=$p1) AND Status='active' LIMIT 100", Token, Request.SatelliteId, Broadcast);
        if (Count.Count >= 100) return new("This satellite already has 100 reminders. Cancel one first.", "unavailable");
        var Next = new ReminderSchedule(Hour, Minute, Weekday).Next(DateTimeOffset.UtcNow, Zone);
        await Store.ExecuteAsync("INSERT INTO Reminders(Id,Message,SatelliteId,TimeZone,Hour,Minute,Weekday,NextDueAt) VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7)", Token,
            Guid.NewGuid().ToString(), Message, Request.SatelliteId, Zone.Id, Hour, Minute, Weekday is { } D ? (int)D : null, Next.ToUnixTimeSeconds());
        return new($"I'll remind you to {Message} {(Weekday is { } W ? "every " + W : "every day")} at {Hour:00}:{Minute:00} ({Zone.Id}), {(RichClient ? "by notification to your clients" : "by announcement on this satellite")}. Next: {TimeZoneInfo.ConvertTime(Next, Zone):ddd, MMM d HH:mm}.", "succeeded");
    }

    private string LocalTime(long Timestamp) => TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(Timestamp),
        TimeZoneInfo.FindSystemTimeZoneById(Configuration["Assister:TimeZone"] ?? "America/New_York")).ToString("ddd, MMM d HH:mm zzz", CultureInfo.InvariantCulture);
}
