using System.Buffers;

namespace Assister.Modules.HomeAssistant;

// Shared semantic matching for discovery and deterministic resolution. Generic device
// nouns describe a domain, rather than matching trackers/helpers with similar names.
public static class HomeAssistantEntitySearch
{
    private static readonly SearchValues<char> WordCharacters = SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789");

    // Search walks the entire household registry. Read each ASCII word once
    // without allocating regex matches or relying on a wall-clock timeout.
    public static string[] Words(string Text)
    {
        var Remaining = Text.ToLowerInvariant().AsSpan();
        var Result = new List<string>();
        var Seen = new HashSet<string>(StringComparer.Ordinal);
        while (!Remaining.IsEmpty)
        {
            var Start = Remaining.IndexOfAny(WordCharacters);
            if (Start < 0) break;
            Remaining = Remaining[Start..];
            var End = Remaining.IndexOfAnyExcept(WordCharacters);
            if (End < 0) End = Remaining.Length;
            var Word = Remaining[..End] switch
            {
                "lights" or "lamp" or "lamps" => "light",
                "switches" => "switch",
                "sensors" => "sensor",
                "fans" => "fan",
                "the" or "a" or "in" or "of" => null,
                _ => Remaining[..End].ToString()
            };
            if (Word != null && Seen.Add(Word)) Result.Add(Word);
            Remaining = Remaining[End..];
        }
        return Result.ToArray();
    }

    public static HomeAssistantEntity[] Find(IEnumerable<HomeAssistantEntity> Entities, string Query,
        string? Area = null, IReadOnlyList<string>? Domains = null)
    {
        var Terms = Words(Query);
        var Inferred = Terms.Where(Word => Word is "light" or "switch" or "sensor" or "fan").ToArray();
        var DomainFilter = Domains ?? (Inferred.Length == 1 ? Inferred : null);
        var Names = Terms.Where(Word => DomainFilter is null || !DomainFilter.Contains(Word)).ToArray();
        var Candidates = Entities.Where(Entity => DomainFilter is null || DomainFilter.Contains(Entity.Domain)).ToArray();
        bool Matches(HomeAssistantEntity Entity, string[]? RequiredRoom = null)
        {
            if (Names.Length == 0 && RequiredRoom == null) return true;
            var Tokens = Words(SearchText(Entity));
            return Names.All(Word => Tokens.Contains(Word) || Word == "temperature" && Entity.IsTemperature)
                && (RequiredRoom == null || RequiredRoom.All(Tokens.Contains));
        }
        bool InArea(HomeAssistantEntity Entity) => string.Equals(Area, Entity.AreaId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Area, Entity.AreaName, StringComparison.OrdinalIgnoreCase);
        var Found = Candidates.Where(Entity => (Area is null || InArea(Entity)) && Matches(Entity)).ToArray();
        if (Area is not null && Found.Length == 0)
        {
            // Never widen to another assigned area. Only discover unassigned devices whose
            // actual name, alias, ID or device name contains the requested room.
            var RoomWords = Words(Area);
            Found = Candidates.Where(Entity => string.IsNullOrWhiteSpace(Entity.AreaId) && Matches(Entity, RoomWords)).ToArray();
        }
        // A room-only entity ID (light.master_bedroom) must not hide sibling lights.
        // IDs remain exact matches when explicitly requested as IDs.
        var Exact = Found.Where(Entity => new[] { Entity.Name }.Concat(Entity.Aliases)
            .Any(Name => Words(Name).Order().SequenceEqual(Terms.Order()))).ToArray();
        var ExplicitId = Found.Where(Entity => string.Equals(Entity.EntityId, Query.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
        if (ExplicitId.Length > 0) { return ExplicitId; }
        return (Exact.Length > 0 ? Exact : Found).OrderBy(Entity => Entity.IsUnavailable)
            .ThenBy(Entity => Entity.EntityId, StringComparer.Ordinal).ToArray();
    }

    private static string SearchText(HomeAssistantEntity Entity) => string.Join(' ', Entity.EntityId,
        Entity.Name, Entity.DeviceName, Entity.AreaName, string.Join(' ', Entity.Aliases));
}
