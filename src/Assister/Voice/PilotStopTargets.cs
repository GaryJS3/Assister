using System.Text.RegularExpressions;

namespace Assister.Voice;

// Isolated simulator inventory. Only these fixed labels can be logged or spoken.
public static class PilotStopTargets
{
    private static readonly string[] Labels =
    [
        "tea timer", "coffee timer", "pasta timer", "kitchen timer", "office timer",
        "kitchen fan", "office fan", "bedroom fan", "kitchen alert", "office alert"
    ];

    public static string? Resolve(string Text)
    {
        var Words = LiveSessionRules.Normalize(Text);
        var Match = Regex.Match(Words, @"^(?:please )?stop (?:(?:the|my) )?(.+?)(?: please)?$");
        if (!Match.Success) return null;
        var Name = Match.Groups[1].Value;
        if (Name == "t timer") Name = "tea timer";
        var Room = Regex.Match(Name, @"^(fan|alert|timer) in (?:the )?([a-z]+)$");
        if (Room.Success) Name = Room.Groups[2].Value + " " + Room.Groups[1].Value;
        return Array.Find(Labels, Label => Label == Name);
    }

    // A second pass can repair a missing verb or a misheard noun, but
    // cannot invent a room, switch targets or choose between two names.
    internal static bool Agrees(string First, string Target)
    {
        var Words = LiveSessionRules.Normalize(First);
        // Compare the entire remaining phrase. Scanning only known names
        // would silently drop "or garage" from "kitchen or garage fan".
        if (Words.StartsWith("stop ", StringComparison.Ordinal))
        {
            var Repaired = Regex.Replace(Words, @"\b(time|timber|fam)(?= please$|$)",
                M => M.Value == "fam" ? "fan" : "timer");
            return Resolve(Repaired) == Target;
        }
        var Tail = Regex.Replace(Words, @"^(?:so|shop|top|stock|stap) ", "");
        return Resolve("stop " + Tail) == Target;
    }
}
