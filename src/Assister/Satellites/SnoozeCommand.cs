using Assister.Modules;
using System.Text.RegularExpressions;

namespace Assister.Satellites;

internal static partial class SnoozeCommand
{
    [GeneratedRegex(@"^(?:please )?snooze(?: (?:that|it|(?:the |my )?(?:(?<name>.+?) )?(?<kind>timer|reminder)|(?:the |my )?reminder to (?<name>.+?)))?(?: for)? " +
        SpokenNumber.Duration + @"(?: please)?[.!]?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex Command();

    public static bool TryParse(string Text, out TimeSpan Duration, out AlertTarget? Target)
    {
        Duration = default;
        Target = null;
        var Match = Command().Match(Text.Trim());
        if (!Match.Success) return false;
        var Seconds = SpokenNumber.Seconds(Match.Groups["amount"].Value, Match.Groups["unit"].Value);
        if (Seconds is < 1 or > 86400) return false;
        Duration = TimeSpan.FromSeconds(Seconds);
        if (Match.Groups["kind"].Success || Match.Groups["name"].Success)
            Target = new(Match.Groups["kind"].Success ? Match.Groups["kind"].Value.ToLowerInvariant() : "reminder",
                AlertDismissal.Normalize(Match.Groups["name"].Value));
        return true;
    }
}
