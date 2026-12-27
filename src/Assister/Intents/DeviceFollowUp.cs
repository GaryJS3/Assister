using System.Text.RegularExpressions;
using Assister.Modules.HomeAssistant;
using Assister.Tools;

namespace Assister.Intents;

// Null means this is not a supported follow-up. An empty target set means
// the phrasing was recognized but the scope could not be verified.
internal sealed record DeviceFollowUp(HomeAssistantEntity[] Targets, ControlRequest? Command = null, string? Room = null)
{
    private const string RoomName = @"(?<room>[\p{L}\p{N}'’-]+(?: [\p{L}\p{N}'’-]+){0,4})";
    private static readonly Regex RoomSelection = new(
        @"^(?:(?<both>both(?: of)? )?(?:the )?" + RoomName + @" lights|(?<single>the light in (?:the )?)" + RoomName + @")$", RegexOptions.NonBacktracking);
    private static readonly Regex Reversal = new(
        @"^you just turned (?:the )?lights (?<previous>on|off) in (?:the )?" + RoomName +
        @"[.,] (?:(?:can|could|would) you )?turn them back (?<power>on|off)$", RegexOptions.NonBacktracking);
    private static readonly Regex LevelWithTail = new(
        @"^(?:(?<command>set|turn|change|adjust|dim|brighten|make|bring) [^%?!;]+? (?:to|at) )?" +
        @"(?<level>-?[0-9]{1,3})\s*(?:%|percent\b)(?<tail>.+)$", RegexOptions.NonBacktracking);
    private static readonly Regex AdditionalLevel = new(
        @"\b(?:to|at) (?<level>-?[0-9]{1,3})\s*(?:%|percent\b)", RegexOptions.NonBacktracking);
    private static readonly Regex NamedDevice = new(
        @"^(?:no,? )?(?:the|my|our) (?:[\p{L}\p{N}'’-]+ ){1,5}(?:tv|television|light|lamp|fan|switch|outlet|plug|speaker)$",
        RegexOptions.NonBacktracking);

    // Never split a hesitant or conflicting level request into independently
    // executable clauses. Explicit same-target corrections were handled first.
    internal static string? UnclearLevel(string Message)
    {
        var Match = LevelWithTail.Match(IntentClassifier.Normalize(Message));
        if (!Match.Success) return null;
        var Tail = Match.Groups["tail"].Value.Trim();
        if (Tail is "speed" or "brightness" or "instead" or "please") return null;
        var First = Match.Groups["level"].Value;
        var Second = AdditionalLevel.Match(Tail);
        if (Second.Success)
            return $"I heard {First} percent and {Second.Groups["level"].Value} percent. Which final setting do you want? Please repeat the command with the device name and one percentage.";
        return Match.Groups["command"].Success
            ? $"I heard {First} percent. Could you repeat the full command with the device name and final setting?"
            : null;
    }

    internal static bool NamesDeviceOnly(string Message) => NamedDevice.IsMatch(LanguageParser.Normalize(Message));

    internal static bool IsRoomReversal(string Text) =>
        Text.StartsWith("you just turned ", StringComparison.Ordinal) && Text.Contains(" in ", StringComparison.Ordinal);

    internal static bool MatchesCommand(IntentMatch Intent, ControlRequest Command, string[] Ids) =>
        Intent.Target == string.Join(" and ", Ids) && Intent.ExplicitArea == null &&
        Intent.BrightnessPercent == Command.Brightness && Intent.SpeedPercent == Command.SpeedPercent && Intent.Color == Command.Color &&
        (Intent.Kind, Command.Action) is (DirectIntentKind.TurnOn, "turn_on") or (DirectIntentKind.TurnOff, "turn_off")
            or (DirectIntentKind.SetColor, "set_color") or (DirectIntentKind.SetBrightness, "set_brightness") or (DirectIntentKind.SetFanSpeed, "set_fan_speed");

    internal static HomeAssistantEntity[] RoomLights(HomeAssistantSnapshot Snapshot, string Room)
    {
        var Lights = Snapshot.Entities.Where(Entity => Entity.Domain == "light" &&
            (string.Equals(Room, Entity.AreaId, StringComparison.OrdinalIgnoreCase)
             || Entity.AreaName != null && LanguageParser.Normalize(Entity.AreaName) == Room)).ToArray();
        // Two distinct HA areas may share a spoken name.
        return Lights.Select(Entity => Entity.AreaId).Distinct().Count() == 1 ? Lights : [];
    }

    internal static DeviceFollowUp? Bind(string Message, DeviceConversationContext? Prompt,
        ControlReceipt? Receipt, HomeAssistantStateCache Cache)
    {
        var Answer = LanguageParser.Normalize(Message);
        if (Answer is "the first one" or "the second one")
        {
            // Search order, model prose and a previous receipt are never a displayed choice.
            if (Prompt is not { Pending: { } Action, OfferedPair: { Length: 2 } Pair, References.Length: 2 }
                || !Pair.SequenceEqual(Prompt.References.Select(Item => Item.EntityId))
                || LanguageParser.Normalize(Prompt.References[0].Name) == LanguageParser.Normalize(Prompt.References[1].Name))
                return new([]);
            var Live = Cache.Snapshot().Entities.Where(Entity => Prompt.References.Any(Item =>
                Item.EntityId == Entity.EntityId && Item.Name == Entity.Name)).ToArray();
            if (Live.Length != 2) return new([]);
            var Id = Pair[Answer == "the first one" ? 0 : 1];
            return new([Live.Single(Entity => Entity.EntityId == Id)], Action with { Target = "it" });
        }
        var Text = IntentClassifier.Normalize(Message);
        if (IsRoomReversal(Text))
        {
            // A name search can replace References with just one suggestion.
            // The claimed prior action, its confirmed IDs and the entire live room must all agree.
            var Match = Reversal.Match(Text);
            if (!Match.Success || Receipt == null || Receipt.Action != "turn_" + Match.Groups["previous"].Value ||
                Match.Groups["power"].Value == Match.Groups["previous"].Value) return new([]);
            var Current = RoomLights(Cache.Snapshot(), Match.Groups["room"].Value);
            if (Current.Length != Receipt.EntityIds.Length || !Current.All(Entity => Receipt.EntityIds.Contains(Entity.EntityId)))
                return new([]);
            return new(Current, new("turn_" + Match.Groups["power"].Value, "them"));
        }

        var Selection = RoomSelection.Match(Text);
        // "Main Lights" can be a device name in an offered pair. Only treat
        // its first word as a room when the registry actually has that room.
        if (Selection.Success && RoomLights(Cache.Snapshot(), Selection.Groups["room"].Value) is { Length: > 0 } Lights)
        {
            var Room = Selection.Groups["room"].Value;
            if (Selection.Groups["single"].Success && Lights.Length != 1) return new([]);
            if (Selection.Groups["both"].Success)
            {
                if (Lights.Length != 2) return new([]);
                if (Prompt?.Pending is { } Pending)
                    return Lights.All(Entity => Prompt.References.Any(Item => Item.EntityId == Entity.EntityId))
                        ? new(Lights, Pending with { Target = "both" }) : new([]);
            }
            // Naming a room alone never authorizes a change.
            return new(Lights, Room: Room);
        }

        if (Prompt?.Pending is not { } Choice || ControlRequest.IsSelection(Text)) return null;
        var Reply = LanguageParser.Noun(Text);
        var Offered = Cache.Snapshot().Entities.Where(Entity =>
            Prompt.References.Any(Item => Item.EntityId == Entity.EntityId && Item.Name == Entity.Name)).ToArray();
        var Candidates = Offered.Where(Entity => MatchesName(Entity, Reply)).ToArray();
        return Candidates.Length switch
        {
            0 => null,
            1 when Offered.Length == Prompt.References.Length => new(Candidates, Choice with { Target = "it" }),
            _ => new([])
        };
    }

    private static bool MatchesName(HomeAssistantEntity Entity, string Reply)
    {
        // A registry name can include the assigned room or omit it. Normalize
        // both sides against that one room, never an arbitrary word prefix.
        if (Reply == Entity.EntityId) return true;
        var Name = LanguageParser.Noun(Entity.Name);
        if (!string.IsNullOrWhiteSpace(Entity.AreaName))
        {
            var Prefix = LanguageParser.Normalize(Entity.AreaName) + " ";
            if (Name.StartsWith(Prefix, StringComparison.Ordinal)) Name = Name[Prefix.Length..];
            if (Reply.StartsWith(Prefix, StringComparison.Ordinal)) Reply = Reply[Prefix.Length..];
        }
        if (Reply is "" or "light" or "lights" or "switch" or "fan" or "on" or "off") return false;
        return Name == Reply || Name == Reply + " " + Entity.Domain ||
            Entity.Domain == "light" && Reply.EndsWith(" light", StringComparison.Ordinal) && Name == Reply + "s";
    }
}
