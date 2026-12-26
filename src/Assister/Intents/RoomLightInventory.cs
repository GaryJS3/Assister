using System.Text.RegularExpressions;
using Assister.Modules.HomeAssistant;
using Assister.Tools;

namespace Assister.Intents;

internal sealed record RoomLightInventory(string Response, string Outcome, EntityResolutionResult? Resolution = null)
{
    private static readonly Regex Question = new(
        @"^(?:(?:can|could|would) you )?(?:please )?(?:(?:tell me )?(?:what|which|how many) lights (?:are|do (?:i|we) have)|list (?:the )?lights) in (?:the )?(?<room>[\p{L}\p{N}'’-]+(?: [\p{L}\p{N}'’-]+){0,4})$",
        RegexOptions.NonBacktracking);

    internal static RoomLightInventory? TryRead(string Message, HomeAssistantStateCache Cache, DeviceConversationContext? Context,
        DeviceConversationContext? Previous = null)
    {
        var Text = LanguageParser.Normalize(Message).Replace('’', '\'');
        var Match = Question.Match(Text);
        var Status = Text is "what are their status" or "what is their status" or "what's their status" or "are they on";
        if (!Match.Success && (!Status && Text is not ("what are they named" or "what are their names" or "what are they called")
            || Previous is not { SelectedLightRoom: not null, References.Length: > 0, Pending: null })) return null;
        var Room = Match.Success ? Match.Groups["room"].Value : Previous!.SelectedLightRoom!;
        var Snapshot = Cache.Snapshot();
        if (Snapshot.IsStale)
            return new("I couldn't check the lights right now. That does not mean the lights are missing.", "unavailable");

        // Use the same explicit area membership as room follow-ups. A name
        // containing the room is not evidence of where a device is installed.
        var Assigned = DeviceFollowUp.RoomLights(Snapshot, Room);
        if (!Match.Success && !Assigned.Select(Item => Item.EntityId).ToHashSet().SetEquals(Previous!.References.Select(Item => Item.EntityId)))
            return new("The light list changed. Which lights do you mean?", "ambiguous");
        if (Assigned.Length == 0)
            return new($"I couldn't verify which lights belong to {Room}.", "not-found");
        var Available = Assigned.Where(Entity => !Entity.IsUnavailable)
            .OrderBy(Entity => Entity.Name, StringComparer.OrdinalIgnoreCase).ThenBy(Entity => Entity.EntityId).ToArray();
        var Name = Assigned[0].AreaName ?? Room;
        if (Available.Length == 0) return new($"The lights in {Name} are unavailable.", "unavailable");

        // A read consumes any previous pending command. Never bind a follow-up
        // to a truncated list or to a subset of the assigned lights.
        if (Context != null && Available.Length == Assigned.Length && Available.Length <= 8)
        {
            Context.References = Available.Select(Entity => new DeviceReference(Entity.EntityId, Entity.Name)).ToArray();
            Context.SelectedLightRoom = Room;
            Context.UpdatedAt = DateTimeOffset.UtcNow;
        }
        var Labels = Available.Take(8).Select(Entity => Status ? $"{Entity.Name} is {Entity.State.GetProperty("state").GetString()}" : Entity.Name).ToArray();
        var List = Labels.Length == 1 ? Labels[0] : string.Join(", ", Labels[..^1]) + " and " + Labels[^1];
        var Answer = Status ? $"{List}." : Text.Contains("how many", StringComparison.Ordinal)
            ? $"I found {Available.Length} available {(Available.Length == 1 ? "light" : "lights")} in {Name}."
            : $"In {Name}, I found {List}.";
        if (Available.Length > Labels.Length && !Text.Contains("how many", StringComparison.Ordinal)) Answer += $" There are {Available.Length - Labels.Length} more available lights.";
        if (Available.Length < Assigned.Length) Answer += " Other lights in that room are unavailable.";
        return new(Answer, "succeeded", new(Available, 1, [], Name, "light"));
    }
}
