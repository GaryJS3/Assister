using System.Text.Json;

namespace Assister.Modules.HomeAssistant;

internal sealed class HomeAssistantControlBlockedException(string Reason) : InvalidOperationException(Reason);

// Evaluate resolved targets, never the speaker's location or the words in a command.
// Group expansion is shared with service confirmation so a group cannot hide a protected member.
internal sealed class HomeAssistantControlPolicy(IConfiguration? Configuration)
{
    private static readonly string[] MemberKeys = ["entity_id", "group_entities"];
    private readonly HashSet<string> Areas = Entries(Configuration, "ReadOnlyAreas");
    private readonly HashSet<string> Entities = Entries(Configuration, "ReadOnlyEntities");

    private static HashSet<string> Entries(IConfiguration? Config, string Key) =>
        new(Config?.GetSection($"HomeAssistant:{Key}").Get<string[]>() ?? [], StringComparer.OrdinalIgnoreCase);

    public (HashSet<string> Ids, string? BlockReason) Inspect(HomeAssistantSnapshot Snapshot,
        IReadOnlyList<HomeAssistantEntity> Targets)
    {
        var Ids = new HashSet<string>(StringComparer.Ordinal);
        const string Unverified = "I couldn't verify every device in that group, so I blocked the command.";
        string? Visit(HomeAssistantEntity Entity)
        {
            if (!Ids.Add(Entity.EntityId)) return null;
            if (Ids.Count > 64) return Unverified;
            if ((Entity.AreaId is { } Id && Areas.Contains(Id)) || (Entity.AreaName is { } Name && Areas.Contains(Name)))
                return $"{Entity.AreaName ?? Entity.AreaId} is read-only in Assister. I blocked the command.";
            if (Entities.Contains(Entity.EntityId))
                return $"{Entity.Name} is read-only in Assister. I blocked the command.";

            var Attributes = Entity.State.GetProperty("attributes");
            var HasMembers = false;
            foreach (var Key in MemberKeys)
            {
                if (!Attributes.TryGetProperty(Key, out var Members)) continue;
                if (Members.ValueKind != JsonValueKind.Array) return Unverified;
                foreach (var Member in Members.EnumerateArray())
                {
                    HasMembers = true;
                    if (Member.ValueKind != JsonValueKind.String) return Unverified;
                    var MemberId = Member.GetString();
                    var Child = Snapshot.Entities.FirstOrDefault(Item => Item.EntityId == MemberId);
                    if (Child is null || Child.Domain != Entity.Domain) return Unverified;
                    if (Visit(Child) is { } Reason) return Reason;
                }
            }
            return Entity.Platform == "group" && !HasMembers ? Unverified : null;
        }

        foreach (var Target in Targets)
            if (Visit(Target) is { } Reason) return (Ids, Reason);
        return (Ids, null);
    }
}
