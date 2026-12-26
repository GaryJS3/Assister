using System.Globalization;
using System.Text.RegularExpressions;
using Assister.Contracts;
using Assister.Persistence;
using Assister.Tools;

namespace Assister.Modules.Timers;

// A position refers to the exact list the user heard, even if a new timer starts.
public sealed record TimerOption(string Id, string Name, long DueAt);
public sealed record TimerChoices(TimerOption[] Options, long? ChangeSeconds, DateTimeOffset CreatedAt);

public sealed partial class TimerIntentHandler(LocalStore Store, Assister.Interactions.RichNotificationBridge? Rich = null)
{
    public static bool Recognizes(string Text) => StartPattern().IsMatch(GroupTarget().Replace(Text.Trim(), "")) ||
        CancelPattern().IsMatch(Text.Trim()) || RemainingPattern().IsMatch(Text.Trim()) || ListPattern().IsMatch(Text.Trim()) ||
        AdjustmentPattern().IsMatch(Text.Trim());
    [GeneratedRegex(@"^(?:(?:list|show)(?: me)?(?: my| the)?(?: active| running)? timers|what timers (?:are (?:running|active|set)|do I have)|what are my timers)[.!?]?$", RegexOptions.IgnoreCase)]
    private static partial Regex ListPattern();
    [GeneratedRegex(@"\s+(?:on|to) group (?<group>[^.!?]{1,64})[.!?]?$", RegexOptions.IgnoreCase)]
    private static partial Regex GroupTarget();
    [GeneratedRegex(@"^(?:(?:how (?:much|long)(?: time)?|what(?:'s| is) the time) (?:is )?(?:left|remaining) (?:on|for)|how long (?:does|has)) (?:the |my |a )?(?:(?<name>[a-z ]{1,40}) )?timer(?: have(?: left)?)?[.!?]?$", RegexOptions.IgnoreCase)]
    private static partial Regex RemainingPattern();

    private static string Remaining(long Seconds)
    {
        if (Seconds <= 0) { return "has finished and is waiting to be announced"; }
        var Parts = new List<string>();
        foreach (var (Size, Unit) in new[] { (3600L, "hour"), (60L, "minute"), (1L, "second") })
        {
            var Amount = Seconds / Size;
            Seconds %= Size;
            if (Amount > 0) { Parts.Add($"{Amount} {Unit}{(Amount == 1 ? "" : "s")}"); }
        }
        return "has " + string.Join(" and ", Parts) + " left";
    }
    [GeneratedRegex(@"^(?:set|start) (?:a |an )?(?:(?:(?<name>[a-z ]{1,40}) )?timer for " + SpokenNumber.Duration + "|" +
        SpokenNumber.Duration + @" (?:(?<name>[a-z ]{1,40}) )?timer)[.!]?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex StartPattern();
    [GeneratedRegex(@"^(?:cancel|stop) (?:the |my |a )?(?:(?<name>[a-z ]{1,40}) )?timer[.!]?$", RegexOptions.IgnoreCase)]
    private static partial Regex CancelPattern();
    [GeneratedRegex(@"^(?:add " + SpokenNumber.Duration + @" to|(?<minus>subtract|remove|take) " +
        SpokenNumber.Duration + @" (?:from|off)) (?:the |my )?(?:(?<name>[a-z ]{1,40}) )?timer[.!]?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex AdjustmentPattern();

    [GeneratedRegex(@"^(?:(?<cancel>cancel|stop) )?(?:the )?(?:number )?(?<choice>\d{1,2}|first|second|third|fourth|fifth|sixth|seventh|eighth|ninth|tenth)(?: one| timer)?(?: please)?[.!]?$", RegexOptions.IgnoreCase)]
    private static partial Regex ChoicePattern();

    private static readonly string[] Ordinals = ["first", "second", "third", "fourth", "fifth", "sixth", "seventh", "eighth", "ninth", "tenth"];

    public async Task<string?> TryHandleAsync(UserRequest Request, CancellationToken Token) =>
        (await TryHandleResultAsync(Request, null, Token))?.Response;

    public async Task<NativeModuleResult?> TryHandleResultAsync(UserRequest Request, DeviceConversationContext? Context,
        CancellationToken Token, TimerChoices? Previous = null)
    {
        var Text = Request.Message.Trim();
        var Choice = ChoicePattern().Match(Text);
        if (Previous is not null && DateTimeOffset.UtcNow - Previous.CreatedAt <= TimeSpan.FromMinutes(2))
        {
            if (Choice.Success && (Choice.Groups["cancel"].Success || Previous.ChangeSeconds != null))
            {
                var Word = Choice.Groups["choice"].Value.ToLowerInvariant();
                var Index = int.TryParse(Word, out var Number) ? Number - 1 : Array.IndexOf(Ordinals, Word);
                if (Index < 0 || Index >= Previous.Options.Length)
                    return new("That timer was not on the list. Please list your timers again.", "invalid-request");
                return await ChangeAsync(Previous.Options[Index], Choice.Groups["cancel"].Success ? 0 : Previous.ChangeSeconds!.Value,
                    Request.SatelliteId, Token);
            }
            if (Previous.ChangeSeconds is { } Change)
            {
                var Candidate = Regex.Replace(Text.TrimEnd('.', '!'), @"^(?:the |my )| timer$",
                    "", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
                var Named = Previous.Options.Where(Option => Candidate.Equals(Option.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (Named.Length == 1) return await ChangeAsync(Named[0], Change, Request.SatelliteId, Token);
                if (Named.Length > 1) return new("Those timers share a name. Please list them and use the number.", "ambiguous");
            }
        }
        var GroupMatch = GroupTarget().Match(Text);
        var Group = GroupMatch.Success ? GroupMatch.Groups["group"].Value.Trim() : null;
        var Match = StartPattern().Match(GroupTarget().Replace(Text, ""));
        if (Match.Success)
        {
            var Amount = Match.Groups["amount"].Value;
            var Seconds = SpokenNumber.Seconds(Amount, Match.Groups["unit"].Value);
            if (Seconds is < 1 or > 86400) return new("Timers must be between one second and 24 hours.", "invalid-request");
            var GroupOwner = Group is null ? null : Rich?.GroupOwner(Request.SatelliteId, Group);
            if (Group is not null && GroupOwner is null) return new("That device group is unavailable from this device or conversation.", "unavailable");
            var Name = Match.Groups["name"].Success ? Match.Groups["name"].Value.Trim().ToLowerInvariant() : "timer";
            var Existing = await Store.QueryAsync("SELECT Id FROM Timers WHERE SatelliteId=$p0 AND Status IN ('active','notification-pending') LIMIT 20", Token, Request.SatelliteId);
            if (Existing.Count >= 20) return new("This satellite already has 20 timers. Please cancel one first.", "unavailable");
            var Now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var Id = Guid.NewGuid().ToString();
            const string Insert = "INSERT INTO Timers VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,'active')";
            if (Group is not null)
                await Store.ExecuteTransactionAsync("INSERT INTO TimerDeviceGroups VALUES($p0,$p7,$p8);" + Insert, Token,
                    Id, Name, Request.SatelliteId, Request.Area, Request.ConversationId?.ToString(), Now, Now + Seconds, GroupOwner, Group);
            else await Store.ExecuteAsync(Insert, Token, Id, Name, Request.SatelliteId, Request.Area, Request.ConversationId?.ToString(), Now, Now + Seconds);
            return new($"Started your {Name} for {Amount} {Match.Groups["unit"].Value.ToLowerInvariant()}" + (Group is null ? "." : " on device group " + Group + "."), "succeeded");
        }
        var Cancel = CancelPattern().Match(Text);
        var Adjust = AdjustmentPattern().Match(Text);
        var Query = RemainingPattern().Match(Text);
        var List = ListPattern().IsMatch(Text);
        if (!Cancel.Success && !Adjust.Success && !Query.Success && !List) return null;
        // null is read-only, zero cancels, signed values adjust the deadline.
        long? Delta = Cancel.Success ? 0 : null;
        if (Adjust.Success)
        {
            Delta = SpokenNumber.Seconds(Adjust.Groups["amount"].Value, Adjust.Groups["unit"].Value);
            if (Delta is < 1 or > 86400) return new("Use a duration between one second and 24 hours.", "invalid-request");
            if (Adjust.Groups["minus"].Success) Delta = -Delta;
        }
        var NameGroup = (Cancel.Success ? Cancel : Adjust.Success ? Adjust : Query).Groups["name"];
        var TimerName = NameGroup.Success ? NameGroup.Value.Trim().ToLowerInvariant() : null;
        var Rows = await Store.QueryAsync("""
            SELECT Id,Name,DueAt FROM Timers WHERE SatelliteId=$p0 AND Status IN ('active','notification-pending')
            AND ($p1 IS NULL OR Name=$p1) ORDER BY DueAt,Id LIMIT 20
            """, Token, Request.SatelliteId, TimerName);
        if (Rows.Count == 0) return List ? new("There are no active timers.", "succeeded") : new("There is no matching active timer.", "unavailable");
        var Options = Rows.Select(Row => new TimerOption(Row[0], Row[1], long.Parse(Row[2], CultureInfo.InvariantCulture))).ToArray();
        if (Delta.HasValue && Options.Length == 1) return await ChangeAsync(Options[0], Delta.Value, Request.SatelliteId, Token);
        var At = DateTimeOffset.UtcNow;
        if (Context != null) Context.TimerChoices = new(Options, Delta, At);
        var Summary = string.Join(" ", Options.Select((Option, Index) =>
            $"Your {Option.Name}{(Option.Name == "timer" ? "" : " timer")}{(Options.Length > 1 ? " (" + (Index + 1) + ")" : "")} {Remaining(Option.DueAt - At.ToUnixTimeSeconds())}."));
        return Delta == null ? new(Summary, "succeeded")
            : new($"{Summary} Which timer should I {(Delta == 0 ? "cancel" : "adjust")}? Please use its name or number.", "ambiguous");
    }

    private async Task<NativeModuleResult> ChangeAsync(TimerOption Timer, long Delta, string Satellite, CancellationToken Token)
    {
        var Now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var Left = Timer.DueAt + Delta - Now;
        if (Delta != 0 && Timer.DueAt <= Now) return new("That timer has already finished.", "unavailable");
        if (Delta != 0 && Left is < 1 or > 86400) return new("Leave between one second and 24 hours on the timer.", "invalid-request");
        var Changed = Delta == 0
            ? await Store.ExecuteAsync("UPDATE Timers SET Status='cancelled' WHERE Id=$p0 AND SatelliteId=$p1 AND DueAt=$p2 AND Status IN ('active','notification-pending')",
                Token, Timer.Id, Satellite, Timer.DueAt)
            : await Store.ExecuteAsync("UPDATE Timers SET DueAt=DueAt+$p3 WHERE Id=$p0 AND SatelliteId=$p1 AND DueAt=$p2 AND Status='active' AND DueAt>unixepoch()",
                Token, Timer.Id, Satellite, Timer.DueAt, Delta);
        if (Changed == 0) return new("That timer changed or finished. Please list your timers again.", "unavailable");
        return new(Delta == 0 ? $"Cancelled your {Timer.Name}." : $"Your {Timer.Name} {Remaining(Left)}.", "succeeded");
    }
}
