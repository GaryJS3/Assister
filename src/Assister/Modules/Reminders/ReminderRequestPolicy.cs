using System.Globalization;
using System.Text.RegularExpressions;

namespace Assister.Modules.Reminders;

public static class ReminderRequestPolicy
{
    private static Match Match(string Text, string Pattern) => Regex.Match(Text, Pattern,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static bool Recurring(string Text) => Match(Text,
        @"\b(?:every|each|daily|weekly|nightly|on (?:sunday|monday|tuesday|wednesday|thursday|friday|saturday))\b").Success;

    public static bool Alarm(string Text) => Match(Text, @"\balarm\b").Success;

    private static Match FindClock(string Text)
    {
        // A time after "to" is a replacement only in an explicit edit. A
        // reminder's message may itself contain a number after "to".
        var Found = Match(Text, @"(?:^(?:please )?(?:edit|change|move|update|reschedule|adjust) [^.!?]{1,160}\breminder to (?=\d{1,2}:\d{2}\b)|\b(?:at|for) )" +
            @"(?<hour>\d{1,2})(?::(?<minute>\d{2}))?(?:\s*(?<period>[ap])\.?\s*m)?\b(?!:\d)");
        return Found;
    }

    public static (int Hour, int Minute)? Clock(string Text)
    {
        var Found = FindClock(Text);
        if (!Found.Success) return null;
        var Hour = int.Parse(Found.Groups["hour"].Value, CultureInfo.InvariantCulture);
        var Minute = Found.Groups["minute"].Success ? int.Parse(Found.Groups["minute"].Value, CultureInfo.InvariantCulture) : 0;
        if (Found.Groups["period"].Success) Hour = Hour % 12 + (Found.Groups["period"].Value.Equals("p", StringComparison.OrdinalIgnoreCase) ? 12 : 0);
        return (Hour, Minute);
    }

    public static string Confirmation(ReminderItem Item) => $"I've set {(Item.OneTime ? "a one-time" : Item.Weekday is null ? "a daily" : "a weekly")} {(Item.Importance == "alarm" ? "alarm reminder" : "reminder")} for {TimeZoneInfo.ConvertTime(Item.NextDueAt, TimeZoneInfo.FindSystemTimeZoneById(Item.TimeZone)):MMM d, h:mm:ss tt} to {Item.Message}.";

    // A relative duration is computed from request arrival, never the model's rounded clock.
    public static DateTimeOffset? Relative(string Text, DateTimeOffset Now)
    {
        var Found = Match(Text, @"\bin (?<amount>" + SpokenNumber.Pattern + @") (?<unit>seconds?|minutes?|hours?|days?)(?=\s+to\b|[.!?]?$)");
        if (!Found.Success) return null;
        var Seconds = SpokenNumber.Seconds(Found.Groups["amount"].Value, Found.Groups["unit"].Value);
        if (Seconds is <= 0 or > 31536000) return null;
        return Now.AddSeconds(Seconds);
    }

    public static string? ValidateTime(string Text)
    {
        var Clock = FindClock(Text);
        if (!Clock.Success && Match(Text, @"\bin\b").Success)
            return Relative(Text, DateTimeOffset.UnixEpoch) is not null ? null : "Please give one relative duration between one second and 365 days, such as in 90 minutes.";
        if (!Clock.Success) return "What time should I remind you? Include AM or PM, or use a 24-hour time.";
        var Hour = int.Parse(Clock.Groups["hour"].Value, CultureInfo.InvariantCulture);
        var Minute = Clock.Groups["minute"].Success ? int.Parse(Clock.Groups["minute"].Value, CultureInfo.InvariantCulture) : 0;
        if (Hour > 23 || Minute > 59 || Clock.Groups["period"].Success && Hour is < 1 or > 12)
            return "Please give a valid reminder time.";
        return Hour is >= 1 and <= 12 && !Clock.Groups["period"].Success
            ? "Do you mean AM or PM? Please include it in the reminder request." : null;
    }
}
