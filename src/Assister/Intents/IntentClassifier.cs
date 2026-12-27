using System.Text.RegularExpressions;
using Assister.Modules.HomeAssistant;
using Assister.Tools;

namespace Assister.Intents;

public enum DirectIntentKind
{
    TurnOn,
    TurnOff,
    SetBrightness,
    QueryState,
    QueryTemperature,
    SetFanSpeed,
    QueryTracker,
    RingPhone,
    SetColor
}

public sealed record IntentMatch(DirectIntentKind Kind, string Target, int? BrightnessPercent = null, string? ExplicitArea = null, string? TargetDomain = null, int? SpeedPercent = null, string? Color = null)
{
    public string MatchedRule => Kind switch
    {
        DirectIntentKind.TurnOn or DirectIntentKind.TurnOff => "TurnPower",
        DirectIntentKind.SetColor => "SetLightColor",
        DirectIntentKind.SetBrightness => "SetBrightnessPercent",
        DirectIntentKind.SetFanSpeed => "SetFanSpeedPercent",
        DirectIntentKind.QueryTemperature => "QueryTemperature",
        DirectIntentKind.QueryTracker => "QueryTracker",
        DirectIntentKind.RingPhone => "RingPhone",
        _ => "QueryState"
    };
}

public static class LanguageParser
{
    public static string Normalize(string Text) => Regex.Replace(Text.Trim().TrimEnd('.', '?', '!').ToLowerInvariant(), @"\s+", " ", RegexOptions.None, TimeSpan.FromMilliseconds(100));

    public static string Noun(string Text)
    {
        var Value = Normalize(Text);
        foreach (var Prefix in new[] { "the ", "my ", "our " })
            if (Value.StartsWith(Prefix, StringComparison.Ordinal)) { return Value[Prefix.Length..]; }
        return Value;
    }

    public static string WithoutGroupQuantifier(string Target) => Regex.Replace(Noun(Target),
        @"^(?:all|both)(?: of)? (?:the )?(?=.*\b(?:lights|switches|fans)$)", "",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
}

public sealed class IntentClassifier : IIntentEngine
{
    private static readonly Regex RevisedLevel = new(
        @"^(?<command>(?:set|turn) (?:.+? )?lights?(?: in [\w '’-]+)? (?:to|at) )\d{1,3}\s*(?:%|percent)(?:,? i mean,? (?<level>\d{1,3})\s*(?:%|percent))+$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public Task<IntentDecision> MatchAsync(string Text, CancellationToken Token) => Task.FromResult(IntentMatching.Match(Text, IntentCatalog.BuiltIns, this));
    public IntentMatch? Classify(string Message)
    {
        var Text = Normalize(Message);
        if (TryDirectionalLightLevel(Text, out var Level)) return Level;

        var Color = Pattern(Text, @"^(?:set|change|make|turn) (?:the colou?r of )?(?<target>.+?) to (?<color>[a-z]+(?: [a-z]+)?)$");
        if (!Color.Success)
            Color = Pattern(Text, @"^(?:make|turn|set) (?<target>it|them|those|both|(?:.+ )?(?:lights?|lamps?)|light\.[a-z0-9_]+) (?<color>[a-z]+(?: [a-z]+)?)$");
        if (Color.Success && LightColors.Supports(Color.Groups["color"].Value))
        {
            var Target = LanguageParser.Noun(Color.Groups["target"].Value);
            if (Target != "yes" && (ControlRequest.IsReference(Target) || Pattern(Target, @"\b(?:lights?|lamps?)\b|^light\.").Success)
                && !Pattern(Target, @"\b(?:or|then|not|never|if|unless|when|except|without|instead|don['\u2019]?t|set|change|turn|make|to|on|off)\b|[,;?!%]").Success)
                return Slots(DirectIntentKind.SetColor, Target) with { Color = Color.Groups["color"].Value };
        }

        // Keep the target fixed and use only the last explicit percentage correction.
        if (Text.Contains(" i mean", StringComparison.Ordinal) && RevisedLevel.Match(Text) is { Success: true } Revision)
            Text = Revision.Groups["command"].Value + Revision.Groups["level"].Value + "%";

        // Only collapse a power-on followed by a speed for that same fan.
        var Compound = Pattern(Text, @"^(?:set (?<target>.+?) to on|(?:turn|switch) (?:on (?<target>.+?)|(?<target>.+?) on)),? (?:and (?:then )?|then )set (?:it|its speed) to (?<percent>[1-9]\d{0,8})\s*(?:percent|%)(?: speed)?$");
        if (Compound.Success)
        {
            var Target = Compound.Groups["target"].Value;
            if (!Pattern(Target, @"\bfan\b").Success || Pattern(Target, @"\b(?:and|or|then|not|never|if|unless|when|lights?|lamps?)\b|[,;]").Success)
                return null;
            return Slots(DirectIntentKind.SetFanSpeed, Target) with { SpeedPercent = int.Parse(Compound.Groups["percent"].Value) };
        }
        // Don't let the generic power rule consume a second command as part of a device name.
        if (Pattern(Text, @"\bfan\b.*\b(?:and|then) set\b").Success) { return null; }

        var Ring = Pattern(Text, @"^(?:(?:ring|ping) (?<target>.+?)|make (?<target>.+?) ring)(?: (?:right now|now))?$");
        if (Ring.Success)
            return new(DirectIntentKind.RingPhone, LanguageParser.Noun(Ring.Groups["target"].Value));

        var Tracker = Pattern(Text, @"^(?:where (?:is|are|was|were)|where['’]s|find|locate) (?<target>.+?)(?: (?:right now|now|last seen))?$");
        if (Tracker.Success && Pattern(Tracker.Groups["target"].Value,
            @"\b(?:keys?|phones?|pixel (?:8|eight|fold)|trackers?|wallets?|watches?|tags?|tablets?|bags?|backpacks?|remotes?)\b|['’]s\b|^sensor\.").Success)
        { return new(DirectIntentKind.QueryTracker, LanguageParser.Noun(Tracker.Groups["target"].Value)); }

        var Fan = Pattern(Text, @"^(?:set|adjust|make|turn) (?:(?<target>.+?) (?:to|at)|on (?<target>.+?) (?:to|at)) (?<percent>-?\d{1,9})\s*(?:percent|%)?$");
        if (Fan.Success && Pattern(Fan.Groups["target"].Value, @"\bfans?\b").Success
            && !Pattern(Fan.Groups["target"].Value, @"\b(?:lights?|lamps?|brightness)\b|^light\.").Success)
        {
            var Target = Regex.Replace(Fan.Groups["target"].Value, @"\s+speed\b|\s+on$", "", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            var SlotsMatch = Slots(DirectIntentKind.SetFanSpeed, Target);
            return SlotsMatch with { SpeedPercent = int.Parse(Fan.Groups["percent"].Value) };
        }

        var Match = Pattern(Text, @"^(?:turn|switch) (?:(?<target>.+?) on|on (?<target>.+?)) (?:to |at )?(?<percent>-?\d{1,9})\s*(?:percent|%)?$");
        if (Match.Success)
        {
            var Target = Match.Groups["target"].Value;
            if (Pattern(Target, @"\bfans?\b|^fan\.").Success && !Pattern(Target, @"\b(?:lights?|lamps?)\b|^light\.").Success)
            {
                return Slots(DirectIntentKind.SetFanSpeed, Target) with { SpeedPercent = int.Parse(Match.Groups["percent"].Value) };
            }
            return Slots(DirectIntentKind.SetBrightness, Target, int.Parse(Match.Groups["percent"].Value));
        }

        // A repeated quantifier can emphasize a complete room command. Keep the
        // named group intact, and never consume another clause or a singular target.
        Match = Pattern(Text, @"^(?:turn (?<power>on|off) (?<target>[\p{L}\d'’-]+(?: [\p{L}\d'’-]+){0,4} lights)[.,] all of them|set (?<target>[\p{L}\d'’-]+(?: [\p{L}\d'’-]+){0,4} lights) to (?<power>on|off))$");
        if (Match.Success && Pattern(Match.Groups["target"].Value, @"\b(?:and|or|then|not|never|if|unless|when|except|without|instead|turn|set|switch|on|off|don't)\b").Success)
            return null;
        if (!Match.Success) { Match = Pattern(Text, @"^turn (?<target>.+) (?<power>on|off)$"); }
        if (!Match.Success) { Match = Pattern(Text, @"^turn (?<power>on|off) (?<target>.+)$"); }
        if (!Match.Success) { Match = Pattern(Text, @"^shut (?:(?<power>off) (?<target>.+)|(?<target>.+) (?<power>off))$"); }
        if (Match.Success)
        {
            return Slots(Match.Groups["power"].Value == "on" ? DirectIntentKind.TurnOn : DirectIntentKind.TurnOff, Match.Groups["target"].Value);
        }

        Match = Pattern(Text, @"^(?:set|turn) (?<target>.+) (?:to|at) (?<percent>-?\d{1,9})\s*(?:percent|%)?$");
        if (Match.Success)
        {
            var Target = Match.Groups["target"].Value;
            if (Pattern(Target, @"\bfans?\b|^fan\.").Success
                && !Pattern(Target, @"\b(?:lights?|lamps?|brightness)\b|^light\.").Success) { return null; }
            // A bare number is brightness only for a light target, not a thermostat or other device.
            if (Text.EndsWith("percent", StringComparison.Ordinal) || Text.EndsWith('%')
                || Pattern(Target, @"\b(?:light|lights|lamp|lamps)\b").Success || Target.StartsWith("light.", StringComparison.Ordinal))
            {
                return Slots(DirectIntentKind.SetBrightness, Target, int.Parse(Match.Groups["percent"].Value));
            }
        }

        Match = Pattern(Text, @"^(?:what is|what's) the temperature (?:in|of) (?<area>.+?)(?: (?:right )?now)?$");
        if (Match.Success) { return new(DirectIntentKind.QueryTemperature, "temperature", ExplicitArea: LanguageParser.Noun(Match.Groups["area"].Value)); }
        if (Text is "what is the temperature" or "what's the temperature") { return new(DirectIntentKind.QueryTemperature, "temperature"); }

        Match = Pattern(Text, @"^(?:what is|what's) the (?:state|status) of (?<target>.+)$");
        if (!Match.Success) { Match = Pattern(Text, @"^is (?<target>.+) (?:on|off)$"); }
        if (!Match.Success)
        {
            var FanState = Pattern(Text, @"^(?:what is|what's) (?:(?:the )?speed of )?(?<target>.+?)(?: set to)?$");
            if (FanState.Success && Pattern(FanState.Groups["target"].Value, @"\bfan\b|^fan\.").Success
                && (Text.EndsWith(" set to", StringComparison.Ordinal) || Text.Contains("speed of ", StringComparison.Ordinal))) { Match = FanState; }
        }
        if (!Match.Success) { return null; }
        var StateTarget = Match.Groups["target"].Value;
        // The native state handler reads exactly one entity. Group questions need
        // search/list reasoning; do not turn their scope into a device name or HA area.
        // Explicit IDs remain single-entity references even when their names are plural.
        if (!Pattern(StateTarget, @"^[a-z_]+\.[a-z0-9_]+$").Success
            && Pattern(StateTarget, @"\b(?:all|both|every|each|lights|lamps|switches|devices|sensors)\b|\band\b|\b(?:in|throughout|across) (?:the |my |our )?(?:(?:whole|entire) )?(?:house|home)\b").Success)
        {
            return null;
        }
        return Slots(DirectIntentKind.QueryState, StateTarget);
    }

    // A recognized but malformed form must not reach the generic power/percentage
    // rules. In particular, "down" isn't part of a light's name, and "by" is relative.
    internal static bool TryDirectionalLightLevel(string Text, out IntentMatch? Level)
    {
        Level = null;
        var Full = Pattern(Text, @"^(?:make|set|bring) (?<target>(?:[\p{L}'’-]+ ){0,6}(?:lights?|lamps?)) (?:to )?(?:fully bright|full brightness|maximum brightness)$");
        if (Full.Success)
        {
            var Name = Full.Groups["target"].Value;
            if (!Pattern(Name, @"\b(?:turn|set|dim|switch|and|or|then|not|never|if|unless|when|on|off|except|without|instead|don't|don’t)\b").Success)
                Level = Slots(DirectIntentKind.SetBrightness, Name, 100);
            return true;
        }
        if (Text.StartsWith("dim ", StringComparison.Ordinal))
        {
            // Keep free-form device names and multi-target lists on their existing path.
            if (!Pattern(Text, @"^dim (?:(?:the|my|our) )?(?:(?:[\p{L}'’-]+ ){1,4}room )?lights? (?:to\b|by\b|[0-9])|\blights? by\b").Success)
                return false;
        }
        else if (!Text.StartsWith("turn ", StringComparison.Ordinal) || !Pattern(Text, @"\blights? down\b").Success)
            return false;

        var Command = Pattern(Text, @"^(?:dim (?<target>(?:[\p{L}'’-]+ ){0,6}lights?)|turn (?<target>(?:[\p{L}'’-]+ ){0,6}lights?) down) to (?<percent>-?[0-9]{1,9})\s*(?:%|percent)$");
        if (!Command.Success) return true;
        var Target = Command.Groups["target"].Value;
        if (Pattern(Target, @"\b(?:turn|set|dim|switch|and|or|then|not|never|if|unless|when|on|off|down|up|by|to|except|without|instead)\b").Success)
            return true;
        Level = Slots(DirectIntentKind.SetBrightness, Target, int.Parse(Command.Groups["percent"].Value));
        return true;
    }

    public static string Normalize(string Message)
    {
        var Text = LanguageParser.Normalize(Message);
        Text = Regex.Replace(Text, @"^(?:(?:hey|okay|ok)\s+)?(?:jarvis|assister)[,\s]+", "", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        string Previous;
        do
        {
            Previous = Text;
            Text = Regex.Replace(Text, @"^(?:can you|could you|would you|will you|please)\s+", "", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        } while (Text != Previous);
        // A closing courtesy after an explicit level is not a second instruction.
        // Leave longer clauses intact for clarification and cancellation checks.
        Text = Regex.Replace(Text, @"(?<unit>%| percent)[.,!]?\s+(?:thanks|thank you)$", "${unit}",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        if (Text.EndsWith(" please", StringComparison.Ordinal)) { Text = Text[..^7].TrimEnd(','); }
        return Text;
    }

    private static Match Pattern(string Text, string Pattern) => Regex.Match(Text, Pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static IntentMatch Slots(DirectIntentKind Kind, string Target, int? Percent = null)
    {
        Target = LanguageParser.Noun(Target);
        if (Target.StartsWith("both ", StringComparison.Ordinal)) { Target = LanguageParser.Noun(Target[5..]); }
        var AreaMatch = Pattern(Target, @"^(?<target>.+) in (?<area>.+)$");
        return AreaMatch.Success
            ? new(Kind, LanguageParser.Noun(AreaMatch.Groups["target"].Value), Percent, LanguageParser.Noun(AreaMatch.Groups["area"].Value))
            : new(Kind, Target, Percent);
    }
}
