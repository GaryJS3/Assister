using System.Text.Json;
using System.Text.RegularExpressions;
using Assister.Intents;

namespace Assister.Modules.HomeAssistant;

// Only configured phones may receive locator alerts. A Bermuda name, a notify
// entity or an advertised mobile_app service alone doesn't grant that capability.
internal sealed record LocatorPhone(string App, string Name, string? Tracker, string[] Aliases)
{
    public string EntityId => "notify." + App;
    public string Service => "mobile_app_" + App;
    public string RingCommand => $"Ring {Name}";

    public static LocatorPhone[] Load(IConfiguration? Configuration) =>
        Configuration?.GetSection("HomeAssistant:Phones").GetChildren()
            .Where(Entry => Regex.IsMatch(Entry.Key, @"\A[a-z0-9_]+\z") && !string.IsNullOrWhiteSpace(Entry["Name"]))
            .Select(Entry => new LocatorPhone(Entry.Key, Entry["Name"]!, Entry["Tracker"], Entry.GetSection("Aliases").Get<string[]>() ?? []))
            .ToArray() ?? [];

    private static string Key(string Text) => LanguageParser.Noun(Text)
        .Replace("’", "").Replace("'", "").Replace(" ", "").Replace("-", "");

    public bool Matches(string Query)
    {
        var Target = Key(Query);
        return Target == Key(Name) || Target == App || Target == EntityId || Aliases.Any(Alias => Key(Alias) == Target);
    }

    public static bool IsGeneric(string Target) => LanguageParser.Noun(Target) is "phone" or "phones" or "it";

    public static EntityResolutionResult Resolve(HomeAssistantSnapshot Snapshot, string Target)
    {
        var Generic = IsGeneric(Target);
        var Phones = Snapshot.Phones.Where(Phone => Generic || Phone.Matches(Target)).ToArray();
        var Candidates = (from Entity in Snapshot.Entities
                          join Phone in Phones on Entity.EntityId equals Phone.EntityId
                          where Entity.Platform == "mobile_app"
                          orderby Phone.Name
                          select Entity with { Name = Phone.Name }).ToArray();
        return !Generic && Phones.Length == 1 && Candidates.Length == 1
            ? new(Candidates, 1, []) : new([], 0, Candidates);
    }

    public static string? AvailableService(HomeAssistantSnapshot Snapshot, HomeAssistantEntity Entity)
    {
        var Phone = Snapshot.Phones.SingleOrDefault(Item => Item.EntityId == Entity.EntityId);
        // The notify state is a last-send timestamp. "unknown" is normal before the first send.
        return Phone is not null && Entity.Platform == "mobile_app" && Entity.State.GetProperty("state").GetString() != "unavailable"
            && Snapshot.Services.ValueKind == JsonValueKind.Object && Snapshot.Services.TryGetProperty("notify", out var Services)
            && Services.ValueKind == JsonValueKind.Object && Services.TryGetProperty(Phone.Service, out _)
            ? Phone.Service : null;
    }
}
