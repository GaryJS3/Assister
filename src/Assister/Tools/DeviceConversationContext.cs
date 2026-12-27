using System.Text.RegularExpressions;
using Assister.Intents;
using Assister.Modules.HomeAssistant;

namespace Assister.Tools;

public sealed record DeviceReference(string EntityId, string Name);
public sealed record PhonePrompt(string[] EntityIds, bool RingRequested)
{
    internal static bool IsRingReference(string Message) => Regex.IsMatch(IntentClassifier.Normalize(Message),
        @"^(?:(?:yes|yeah|okay),? (?:please )?)?(?:ring it|ping it|make it ring)$", RegexOptions.NonBacktracking);

    internal IntentMatch? FollowUp(string Message, HomeAssistantSnapshot Snapshot)
    {
        var Text = IntentClassifier.Normalize(Message);
        if (!RingRequested && EntityIds.Length == 1)
        {
            // A single located phone needs an explicit request to make noise.
            if (!IsRingReference(Text)) return null;
            return Snapshot.Phones.SingleOrDefault(Phone => Phone.EntityId == EntityIds[0]) is { } Selected
                ? new(DirectIntentKind.RingPhone, Selected.EntityId) : null;
        }
        // Accept only a named choice from the immediately preceding question.
        var Choices = Snapshot.Phones.Where(Phone => EntityIds.Contains(Phone.EntityId) && Phone.Matches(Text)).ToArray();
        return Choices is not [var Choice] ? null : RingRequested
            ? new(DirectIntentKind.RingPhone, Choice.EntityId)
            : new(DirectIntentKind.QueryTracker, LanguageParser.Noun(Choice.Name));
    }
}
public sealed record ControlledDevice(string EntityId, string Name, bool SupportsBrightness, bool SupportsFanSpeed);
public sealed record ControlReceipt(string Action, string[] EntityIds, DateTimeOffset CompletedAt, int? BrightnessPercent = null, int? SpeedPercent = null, string? Color = null)
{
    public ControlledDevice[] Devices { get; init; } = [];
}
public sealed record ControlAttempt(string Action, string[] EntityIds, string Outcome, DateTimeOffset AttemptedAt, int? BrightnessPercent = null, int? SpeedPercent = null, string? Color = null);
public sealed class DeviceConversationContext
{
    public Assister.Satellites.PendingAnnouncement? Announcement { get; set; }
    public Assister.Modules.Timers.TimerChoices? TimerChoices { get; set; }
    public Assister.Modules.Reminders.PendingReminderTime? ReminderTime { get; set; }
    public Guid? LastResponseRunId { get; set; }
    public bool OfficePlaybackPending { get; set; }
    public string? SourceDeviceId { get; set; }
    public DateTimeOffset? ResponseFinishedAt { get; set; }
    public DeviceReference[] References { get; set; } = [];
    public PhonePrompt? Phone { get; set; }
    public ControlRequest? Pending { get; set; }
    // Only a native two-device question records the order spoken to the user.
    public string[]? OfferedPair { get; set; }
    public string? SelectedLightRoom { get; set; }
    public bool AwaitingAction { get; set; }
    public bool AwaitingStateQuery { get; set; }
    public ControlReceipt? LastCompleted { get; set; }
    public bool CanCorrectLevel { get; set; }
    public string? LastControlRejection { get; set; }
    public ControlAttempt? LastAttempted { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public void Confirm(string Action, IEnumerable<HomeAssistantEntity> Entities, int? Brightness, int? Speed, string? Color = null)
    {
        var Devices = Entities.Select(Entity => new ControlledDevice(Entity.EntityId, Entity.Name,
            Entity.SupportsBrightness, Entity.SupportsFanSpeed)).ToArray();
        LastCompleted = new(Action, Devices.Select(Device => Device.EntityId).ToArray(), DateTimeOffset.UtcNow, Brightness, Speed, Color)
            { Devices = Devices };
        // A model search may have returned unrelated candidates. Follow-ups refer
        // only to the devices that actually have a receipt, never a truncated group.
        References = Devices.Length <= 10 ? Devices.Select(Device => new DeviceReference(Device.EntityId, Device.Name)).ToArray() : [];
        UpdatedAt = LastCompleted.CompletedAt;
        CanCorrectLevel = Action is "set_brightness" or "set_fan_speed";
    }

    // A failed or partially confirmed newer attempt must not suggest an older target.
    public ControlReceipt? RecentControl() =>
        LastAttempted is { Outcome: "completed" } && LastCompleted is { Devices.Length: > 0 } Receipt
        && Receipt.CompletedAt >= DateTimeOffset.UtcNow.AddMinutes(-5) ? Receipt : null;

    // The receipt and latest attempt must cover the same devices and level.
    // A later failed or partial request must not inherit an older confirmation.
    internal string? DescribeLastAction()
    {
        if (RecentControl() is not { } Receipt || LastAttempted is not { } Attempt
            || Receipt.Action != Attempt.Action || Receipt.BrightnessPercent != Attempt.BrightnessPercent
            || Receipt.Color != Attempt.Color || Receipt.SpeedPercent != Attempt.SpeedPercent || !Receipt.EntityIds.ToHashSet().SetEquals(Attempt.EntityIds)
            || !Receipt.Devices.Select(Device => Device.EntityId).SequenceEqual(Receipt.EntityIds))
            return null;
        var Devices = string.Join(" and ", Receipt.Devices.Select(Device => Device.Name));
        var Action = Receipt.Action switch
        {
            "turn_on" => $"turn on {Devices}",
            "turn_off" => $"turn off {Devices}",
            "set_color" when LightColors.Supports(Receipt.Color) => $"set {Devices} to {Receipt.Color}",
            "set_brightness" when Receipt.BrightnessPercent is >= 0 and <= 100 => $"set the brightness of {Devices} to {Receipt.BrightnessPercent} percent",
            "set_fan_speed" when Receipt.SpeedPercent is >= 0 and <= 100 => $"set the speed of {Devices} to {Receipt.SpeedPercent} percent",
            _ => null
        };
        return Action == null ? null : $"The last confirmed device action was to {Action}.";
    }

    // A choice belongs to exactly the next turn. Even a timer, announcement or
    // unrelated question that returns before device classification consumes it.
    internal DeviceConversationContext? TakeDevicePrompt()
    {
        var Prompt = References.Length == 0 ? null : new DeviceConversationContext
        {
            References = References, Pending = Pending, OfferedPair = OfferedPair, SelectedLightRoom = SelectedLightRoom,
            AwaitingAction = AwaitingAction, AwaitingStateQuery = AwaitingStateQuery, UpdatedAt = UpdatedAt
        };
        ClearDevicePrompt();
        return Prompt;
    }

    internal void ClearDevicePrompt()
    {
        Phone = null;
        References = [];
        Pending = null;
        OfferedPair = null;
        SelectedLightRoom = null;
        AwaitingAction = false;
        AwaitingStateQuery = false;
        CanCorrectLevel = false;
    }

    // Persist this copy before a follow-up can dispatch. If the turn is interrupted
    // after dispatch, neither a pending choice nor an older receipt can authorize a retry.
    internal DeviceConversationContext? BeforeDispatch()
    {
        if (Phone == null && References.Length == 0 && Pending == null && !CanCorrectLevel && RecentControl() == null
            && TimerChoices == null && ReminderTime == null && Announcement == null) return null;
        var Consumed = (DeviceConversationContext)MemberwiseClone();
        Consumed.ClearDevicePrompt();
        Consumed.LastAttempted = null;
        Consumed.LastCompleted = null;
        Consumed.LastControlRejection = null;
        Consumed.TimerChoices = null;
        Consumed.ReminderTime = null;
        Consumed.Announcement = null;
        return Consumed;
    }

    public void Expire()
    {
        if (UpdatedAt < DateTimeOffset.UtcNow.AddMinutes(-5)) ClearDevicePrompt();
    }
}

// Authorization is independent of the model. History/prose can describe a previous
// action but cannot authorize it. Only a current command or an answer to a bounded,
// structured pending command supplies an action.
public sealed record ControlRequest(string Action, string Target, int? Brightness = null, string? Area = null, int? SpeedPercent = null, string? Color = null)
{
    private static Match Match(string Text, string Pattern) => Regex.Match(Text, Pattern,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    public static bool IsSelection(string Text) => Match(LanguageParser.Noun(Text),
        @"^(?:both(?: of them)?|all(?: of them)?|them|it|yes|that one)$").Success;
    public static bool IsReference(string Text) => Match(LanguageParser.Noun(Text),
        @"^(?:both(?: of them)?|all(?: of them)?|them|it|those(?: lights)?|these(?: lights)?|that (?:one|light|fan|switch|device)|this (?:light|fan|switch|device)|(?:light|fan|switch|device|one) we were just talking about|yes)$").Success;

    public static bool IsSingularReference(string Text) => IsReference(Text)
        && !Match(LanguageParser.Noun(Text), @"^(?:both|all|them|those|these)\b").Success;

    public static string NormalizeTargetList(string Text)
    {
        var Target = Regex.Replace(Text, @"\s+(?:as well|too)$", "", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        return Regex.Replace(Target, @"\s*,\s*(?:and\s+)?(?:the\s+)?|\s+(?:as well as|and also)\s+(?:the\s+)?", " and ",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    }

    internal static ControlRequest? FromIntent(IntentMatch? Intent)
    {
        var Action = Intent?.Kind switch
        {
            DirectIntentKind.TurnOn => "turn_on",
            DirectIntentKind.TurnOff => "turn_off",
            DirectIntentKind.SetBrightness => "set_brightness",
            DirectIntentKind.SetFanSpeed => "set_fan_speed",
            DirectIntentKind.SetColor => "set_color",
            _ => null
        };
        return Action == null || Intent == null ? null
            : new(Action, Intent.Target, Intent.BrightnessPercent, Intent.ExplicitArea, Intent.SpeedPercent, Intent.Color);
    }

    public static ControlRequest? Parse(string Text, DeviceConversationContext? Conversation = null)
    {
        Conversation?.Expire();
        var Normalized = LanguageParser.Normalize(Text);
        // Validate the complete utterance before splitting clauses for the legacy model parser.
        var CommandText = IntentClassifier.Normalize(Normalized);
        // Only DeviceFollowUp can validate the whole room against the confirmed action.
        // Splitting this into clauses would lose the room and reuse an arbitrary search result.
        if (DeviceFollowUp.IsRoomReversal(CommandText)) return null;
        if (IntentClassifier.TryDirectionalLightLevel(CommandText, out var Level))
            return Level?.BrightnessPercent is >= 0 and <= 100 ? new("set_brightness", Level.Target, Level.BrightnessPercent) : null;
        var FollowUp = Match(Normalized, @"^(?<reference>(?:the )?(?:light|fan|switch|device|one) we were just talking about),? (?:can|could|would) you (?:go ahead and )?(?<command>turn (?:it|that|them) (?:on|off))$");
        if (FollowUp.Success)
            Normalized = FollowUp.Groups["command"].Value.Replace(" it ", " " + FollowUp.Groups["reference"].Value + " ", StringComparison.Ordinal)
                .Replace(" that ", " " + FollowUp.Groups["reference"].Value + " ", StringComparison.Ordinal);
        if (Conversation is { References.Length: > 0 })
        {
            if (Normalized is "on" or "off" && (Conversation.References.Length == 1 || Conversation.AwaitingAction))
                return new("turn_" + Normalized, "them");
            if (IsSelection(Normalized) && Conversation.Pending is { } Pending)
            { return Pending with { Target = Normalized }; }
            // DeviceFollowUp checks named answers against the offered IDs and current HA names.
        }
        // Inspect complete clauses, never a verb buried inside an information question.
        foreach (var Clause in Regex.Split(Normalized, @"[.!?;]\s+", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
        {
            var Command = IntentClassifier.Normalize(Clause);
            if (Match(Command, @"\b(?:don't|do not|never|not|if|when|unless)\b").Success) { continue; }
            Command = Regex.Replace(Command, @"\bback (on|off)\b", "$1", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            var Parsed = new IntentClassifier().Classify(Command);
            if (Parsed?.Kind == DirectIntentKind.SetColor && Command != CommandText) return null;
            if (FromIntent(Parsed) is { } Control) return Control;
            var Power = Match(Command, @"^(?:switch|put) (?<target>.+?) (?:back )?(?<power>on|off)$");
            if (!Power.Success) { Power = Match(Command, @"^turn (?<target>.+?) back (?<power>on|off)$"); }
            if (Power.Success) { return new("turn_" + Power.Groups["power"].Value, LanguageParser.Noun(Power.Groups["target"].Value)); }
            var Brightness = Match(Command, @"^(?:dim|brighten|set|make|bring|adjust) (?<target>.+?) (?:(?:to|at) )?(?<percent>\d{1,3})\s*(?:percent|%)?$");
            if (Brightness.Success)
            {
                var Target = LanguageParser.Noun(Brightness.Groups["target"].Value);
                var Fan = HomeAssistantEntitySearch.Words(Target).Contains("fan") && !HomeAssistantEntitySearch.Words(Target).Contains("light");
                return Fan ? new("set_fan_speed", Regex.Replace(Target, @"\s+speed\b", ""), SpeedPercent: int.Parse(Brightness.Groups["percent"].Value))
                    : new("set_brightness", Target, int.Parse(Brightness.Groups["percent"].Value));
            }
            var Full = Match(Command, @"^(?:make|set|bring) (?<target>.+?) (?:to )?(?:fully bright|full brightness|maximum brightness)$");
            if (Full.Success) { return new("set_brightness", LanguageParser.Noun(Full.Groups["target"].Value), 100); }
            var Relative = Match(Command, @"^(?:dim|brighten) (?<target>.+)$");
            if (Relative.Success) { return new("set_brightness", LanguageParser.Noun(Relative.Groups["target"].Value)); }
        }
        return null;
    }

    public HomeAssistantEntity[] Resolve(HomeAssistantSnapshot Snapshot, DeviceConversationContext? Conversation, string? SatelliteArea = null)
    {
        if (IsReference(Target))
        {
            var References = Conversation?.References ?? [];
            if (References.Length == 0 || IsSingularReference(Target) && References.Length != 1) { return []; }
            if (Target.StartsWith("both", StringComparison.Ordinal) && References.Length != 2) { return []; }
            if (Conversation?.SelectedLightRoom is { } Room && !DeviceFollowUp.RoomLights(Snapshot, Room)
                .Select(Entity => Entity.EntityId).ToHashSet().SetEquals(References.Select(Item => Item.EntityId))) return [];
            var Resolved = References.Select(Reference => Snapshot.Entities.FirstOrDefault(Entity => Entity.EntityId == Reference.EntityId))
                .OfType<HomeAssistantEntity>().Where(Entity => Entity.Domain is "light" or "switch" or "fan")
                .Where(Entity => Action != "set_fan_speed" || Entity.Domain == "fan")
                .Where(Entity => Action is not ("set_brightness" or "set_color") || Entity.Domain == "light").ToArray();
            var ReferenceWords = HomeAssistantEntitySearch.Words(Target);
            if (ReferenceWords.Contains("light")) { Resolved = Resolved.Where(Entity => Entity.Domain == "light").ToArray(); }
            if (ReferenceWords.Contains("fan")) { Resolved = Resolved.Where(Entity => Entity.Domain == "fan").ToArray(); }
            if (ReferenceWords.Contains("switch")) { Resolved = Resolved.Where(Entity => Entity.Domain == "switch").ToArray(); }
            return Resolved.Length == References.Length ? Resolved : [];
        }
        var NamedTarget = LanguageParser.WithoutGroupQuantifier(Target);
        NamedTarget = Regex.Replace(NamedTarget, @"^(?:both|all)\s+", "", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        var Domain = Action == "set_fan_speed" ? "fan" : HomeAssistantEntitySearch.Words(NamedTarget).Contains("light") || Action is "set_brightness" or "set_color" ? "light"
            : HomeAssistantEntitySearch.Words(Target).Contains("switch") ? "switch" : null;
        var Generic = Domain is not null && HomeAssistantEntitySearch.Words(NamedTarget).SequenceEqual([Domain]);
        var EffectiveArea = Area ?? (Generic ? SatelliteArea : null);
        if (Generic && EffectiveArea is null && !Target.StartsWith("all ", StringComparison.Ordinal)) { return []; }
        // An entity ID can contain an old room name. Use the same area-aware resolution as
        // direct commands so incidental ID matches cannot expand the authorized target set.
        var Scoped = Area is not null || Snapshot.Entities.Select(Entity => Entity.AreaName).OfType<string>()
            .Any(Name => NamedTarget.StartsWith(LanguageParser.Normalize(Name) + " ", StringComparison.Ordinal));
        if (Scoped)
            return new HomeAssistantEntityResolver().Resolve(new(Action switch
            {
                "turn_on" => DirectIntentKind.TurnOn, "turn_off" => DirectIntentKind.TurnOff,
                "set_fan_speed" => DirectIntentKind.SetFanSpeed, "set_color" => DirectIntentKind.SetColor, _ => DirectIntentKind.SetBrightness
            }, NamedTarget, Brightness, Area, Domain, SpeedPercent, Color), SatelliteArea, Snapshot).Entities.ToArray();
        var Parts = NormalizeTargetList(NamedTarget).Split(" and ", StringSplitOptions.None);
        var Whole = HomeAssistantEntitySearch.Find(Snapshot.Entities.Where(Entity => Entity.Domain is "light" or "switch" or "fan"), NamedTarget,
            EffectiveArea, Domain is null ? null : [Domain]);
        if (Parts.Length == 1 || Whole.Length > 0) { return Whole; }
        var Compound = new HomeAssistantEntityResolver().Resolve(new(Action switch
        {
            "turn_on" => DirectIntentKind.TurnOn, "turn_off" => DirectIntentKind.TurnOff,
            "set_fan_speed" => DirectIntentKind.SetFanSpeed, "set_color" => DirectIntentKind.SetColor, _ => DirectIntentKind.SetBrightness
        }, string.Join(" and ", Parts), Brightness, Area, Domain, SpeedPercent, Color), SatelliteArea, Snapshot);
        return Compound.Entities.ToArray();
    }
}
