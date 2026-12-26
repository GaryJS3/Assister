using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Assister.Satellites;

public sealed record AlertTarget(string Kind, string Name)
{
    [JsonInclude] internal string? ScheduleId { get; init; }
    [JsonInclude] internal long? DueAt { get; init; }
    [JsonInclude] internal long? NextDueAt { get; init; }
}

internal sealed record AlertDismissal(string? Kind = null, string? Name = null)
{
    public static string Normalize(string Text) =>
        Regex.Replace(Text.ToLowerInvariant(), @"[^\p{L}\p{N}]+", " ").Trim();

    public static bool IsExplicitDismissal(string Text) =>
        Regex.IsMatch(Normalize(Text), @"^(?:please )?(?:dismiss|acknowledge) .+") &&
        Parse(Text) is { Name: not null } or { Kind: not null };

    public static AlertDismissal? Parse(string Text)
    {
        var Words = Normalize(Text);
        if (Words.StartsWith("hey jarvis ")) Words = Words[11..];
        if (Words.Length is 0 or > 500) return null;
        if (Words.StartsWith("please ")) Words = Words[7..];
        if (Words.EndsWith(" please")) Words = Words[..^7];
        if (Words is "thank you" or "thanks" or "thank you jarvis" or "thanks jarvis" or "heard" or "heard you" or
            "i heard you" or "i heard it" or "got it" or "understood" or "dismissed" or "acknowledged" or "stop stop")
            return new();
        var Command = Regex.Match(Words, @"^(?:dismiss|acknowledge|stop|cancel)(?: (?:the |my |that |this )?(.+))?$");
        if (!Command.Success) return null;
        var Target = Command.Groups[1].Value;
        if (Target is "" or "alert" or "alarm" or "it" or "that" or "notification") return new();
        foreach (var Kind in new[] { "timer", "reminder" })
        {
            if (Target == Kind) return new(Kind);
            if (Target.EndsWith(" " + Kind)) return new(Kind, Target[..^(Kind.Length + 1)]);
            if (Target.StartsWith(Kind + " "))
            {
                var Name = Target[(Kind.Length + 1)..];
                return new(Kind, Regex.Replace(Name, @"^(?:called|named|for|to) ", ""));
            }
        }
        return Words.StartsWith("dismiss ") || Words.StartsWith("acknowledge ") ? new(null, Target) : null;
    }

    public bool Matches(AlertTarget? Target) =>
        (Kind == null || Target?.Kind == Kind) && (Name == null || Target != null && Normalize(Target.Name) == Name);
}
