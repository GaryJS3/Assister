using System.Globalization;
using System.Text.RegularExpressions;
using Assister.Persistence;

namespace Assister.Modules.Reminders;

// Pausing hides future occurrences from the scheduler while retaining ownership, quotas and editability.
internal static partial class ReminderPauses
{
    [GeneratedRegex(@"^(?<action>pause|resume) (?:(?:my |the )?(?:(?<morning>morning) )?reminders|(?:my |the )?reminder (?:to )?(?<name>.+?))(?: until (?<until>[a-z]+))?[.!]?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex Command();

    public static bool Recognizes(string Text) => Command().IsMatch(Text);

    public static async Task<NativeModuleResult> HandleAsync(LocalStore Store, string SatelliteId, string Text,
        TimeZoneInfo Zone, DateTimeOffset Now, CancellationToken Token)
    {
        var Match = Command().Match(Text);
        var Pause = Match.Groups["action"].Value.Equals("pause", StringComparison.OrdinalIgnoreCase);
        var Name = Match.Groups["name"].Value;
        var Morning = Match.Groups["morning"].Success;
        var Until = Match.Groups["until"].Value.ToLowerInvariant();
        DateTimeOffset? ResumeAt = null;
        if (Until.Length != 0)
        {
            if (!Pause) return new("To resume now, leave out the date.", "invalid-request");
            if (Until == "tomorrow") ResumeAt = new ReminderSchedule(0, 0, null).Next(Now, Zone);
            else if (Enum.TryParse<DayOfWeek>(Until, true, out var Day))
                ResumeAt = new ReminderSchedule(0, 0, Day).Next(Now, Zone);
            else return new("Choose tomorrow or a day of the week.", "invalid-request");
        }
        var Changed = await SetAsync(Store, Pause, Now, Token, SatelliteId: SatelliteId, Name: Name, Morning: Morning, ResumeAt: ResumeAt);
        if (Changed < 0) return new("Several reminders have that name. Use the reminder ID from the list.", "ambiguous");
        if (Changed == 0) return new("There are no matching reminders to " + (Pause ? "pause." : "resume."), "unavailable");
        var End = ResumeAt != null ? $" until {TimeZoneInfo.ConvertTime(ResumeAt.Value, Zone):dddd, MMM d}" : "";
        return new($"{(Pause ? "Paused" : "Resumed")} {Changed} reminder{(Changed == 1 ? "" : "s")}{End}.", "succeeded");
    }

    public static async Task<int> SetAsync(LocalStore Store, bool Pause, DateTimeOffset Now, CancellationToken Token,
        Guid? DashboardId = null, string? SatelliteId = null, string Name = "", bool Morning = false, DateTimeOffset? ResumeAt = null)
    {
        await using var Transaction = await Store.BeginTransactionAsync(Token);
        var Rows = await Store.QueryAsync("""
            SELECT r.Id,r.Message,r.TimeZone,r.Hour,r.Minute,r.Weekday,r.NextDueAt,COALESCE(p.OneTime,0),s.ReminderId
            FROM Reminders r LEFT JOIN ReminderPolicies p ON p.ReminderId=r.Id
            LEFT JOIN ReminderPauses s ON s.ReminderId=r.Id
            WHERE r.Status='active' AND (r.SatelliteId=$p0 OR r.Id=$p1) LIMIT 100
            """, Token, SatelliteId, DashboardId?.ToString());
        var Selected = Rows.Where(Row => Name.Length == 0 || Row[0].Equals(Name, StringComparison.OrdinalIgnoreCase) ||
            Row[1].Equals(Name, StringComparison.OrdinalIgnoreCase)).Where(Row => !Morning || IsMorning(Row)).ToArray();
        if (Name.Length > 0 && Selected.Length > 1) return -1;
        var Changed = 0;
        foreach (var Row in Selected)
        {
            if (Pause)
                Changed += await Store.ExecuteAsync("""
                    INSERT INTO ReminderPauses(ReminderId,ResumeAt) VALUES($p0,$p1)
                    ON CONFLICT(ReminderId) DO UPDATE SET ResumeAt=excluded.ResumeAt
                    """, Token, Row[0], ResumeAt?.ToUnixTimeSeconds());
            else if (Row[8].Length > 0) Changed += await ResumeAsync(Store, Row, Now, Token);
        }
        await Transaction.CommitAsync(Token);
        return Changed;
    }

    private static bool IsMorning(string[] Row)
    {
        var Hour = Row[7] == "1"
            ? TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(long.Parse(Row[6], CultureInfo.InvariantCulture)),
                TimeZoneInfo.FindSystemTimeZoneById(Row[2])).Hour
            : int.Parse(Row[3], CultureInfo.InvariantCulture);
        return Hour is >= 5 and < 12;
    }

    public static async Task ResumeDueAsync(LocalStore Store, DateTimeOffset Now, CancellationToken Token)
    {
        var Due = await Store.QueryAsync("SELECT ReminderId,ResumeAt FROM ReminderPauses WHERE ResumeAt<=$p0 ORDER BY ResumeAt LIMIT 100",
            Token, Now.ToUnixTimeSeconds());
        if (Due.Count == 0) return;
        await using var Transaction = await Store.BeginTransactionAsync(Token);
        foreach (var Entry in Due)
        {
            var At = long.Parse(Entry[1], CultureInfo.InvariantCulture);
            var Rows = await Store.QueryAsync("""
                SELECT r.Id,r.Message,r.TimeZone,r.Hour,r.Minute,r.Weekday,r.NextDueAt,COALESCE(p.OneTime,0)
                FROM Reminders r LEFT JOIN ReminderPolicies p ON p.ReminderId=r.Id
                JOIN ReminderPauses s ON s.ReminderId=r.Id
                WHERE r.Status='active' AND r.Id=$p0 AND s.ResumeAt=$p1
                """, Token, Entry[0], At);
            if (Rows.Count == 1) await ResumeAsync(Store, Rows[0], DateTimeOffset.FromUnixTimeSeconds(At), Token);
        }
        await Transaction.CommitAsync(Token);
    }

    private static async Task<int> ResumeAsync(LocalStore Store, string[] Row, DateTimeOffset At, CancellationToken Token)
    {
        // Skip recurring occurrences before the resume boundary. One-time reminders stay due.
        if (Row[7] == "0" && long.Parse(Row[6], CultureInfo.InvariantCulture) < At.ToUnixTimeSeconds())
        {
            var Schedule = new ReminderSchedule(int.Parse(Row[3], CultureInfo.InvariantCulture),
                int.Parse(Row[4], CultureInfo.InvariantCulture), Row[5] == "" ? null : (DayOfWeek)int.Parse(Row[5], CultureInfo.InvariantCulture));
            var Next = Schedule.Next(At.AddSeconds(-1), TimeZoneInfo.FindSystemTimeZoneById(Row[2]));
            await Store.ExecuteAsync("UPDATE Reminders SET NextDueAt=$p0 WHERE Id=$p1", Token, Next.ToUnixTimeSeconds(), Row[0]);
        }
        return await Store.ExecuteAsync("DELETE FROM ReminderPauses WHERE ReminderId=$p0", Token, Row[0]);
    }
}
