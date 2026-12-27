using System.Text.Json;
using Assister.Contracts;
using Assister.Modules.HomeAssistant;

namespace Assister.Tools;

public sealed class BermudaTrackerTool(HomeAssistantStateCache Cache) : IAssisterTool
{
    public bool StateChanging => false;
    public LlmTool Definition => new(new("ha_locate_tracker",
        "Locate a Bermuda Bluetooth tracker by device name, alias or exact area sensor entity ID (for example Gary's keys or Meg's phone). Read only. If RingCommand is present, suggest that exact voice command to the user. Never claim to have rung a device. Mention last seen location only when there is no current location. Report LastUpdatedAt and LastUpdatedSecondsAgo as last updated, using the location sensor update time; never describe it as last detected. Never use a device's assigned HA area as its tracked location. If ambiguous, ask which listed tracker; if no match, say so.",
        JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"query":{"type":"string"}},"required":["query"],"additionalProperties":false}""")));
    public Task<string> ExecuteAsync(JsonElement Arguments, ToolExecutionContext Context, CancellationToken CancellationToken)
    {
        var Snapshot = Cache.Snapshot();
        if (Snapshot.IsStale) { throw new InvalidOperationException("Home Assistant is unavailable."); }
        var Matches = BermudaTracker.Find(Snapshot, Arguments.GetProperty("query").GetString()!);
        return Task.FromResult(Matches.Length switch
        {
            0 => JsonSerializer.Serialize(new { error = "No matching Bermuda tracker found.", code = "not_found" }),
            1 => JsonSerializer.Serialize(BermudaTracker.Read(Snapshot, Matches[0])),
            _ => JsonSerializer.Serialize(new { error = "Which tracker do you mean?", code = "ambiguous",
                candidates = Matches.Take(10).Select(Item => new { Item.EntityId, Item.Name, Item.DeviceName }) })
        });
    }
}
