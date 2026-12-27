using System.Text.RegularExpressions;
using Assister.Contracts;
using Assister.Intents;
using Assister.Llm;
using Assister.Modules.Briefings;
using Assister.Tools;

namespace Assister.Voice;

public enum ReplyKind { Command, Fact, General, Clarification, Conversation }

// Eligibility for a wake-free turn only. The controller still validates every action.
public sealed record LiveFollowUp(string Question, string Answer, ReplyKind Kind, int Seconds, bool DeviceTopic)
{
    private static bool Matches(string Text, string Pattern) =>
        Regex.IsMatch(Text, Pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static LiveFollowUp From(string Question, RequestResult Result, bool Continuing, bool PreviousDevice = false)
    {
        var Windows = Result.FollowUp is { } Saved && Saved.Valid() ? Saved : new FollowUpWindows();
        var Answer = (Result.SpokenResponse ?? Result.Response).Trim();
        var Words = LiveSessionRules.Normalize(Question);
        var Control = ControlRequest.Parse(Question) != null;
        var Device = Control || Result.EntityIds.Any(Id => Id.Split('.')[0] is "light" or "switch" or "fan") || PreviousDevice && Continuing ||
            Matches(Words, @"\b(lights?|lamps?|fans?|switches|switch|brightness|volume)\b");
        // Older providers can still return a clarification as successful. An optional
        // offer after a complete answer should not open the longer choice window.
        var Clarify = Result.Outcome == "ambiguous" || Result is { Outcome: "succeeded", HandledBy: "language-model" }
            && Answer.EndsWith('?') && DeviceReplyPolicy.Outcome(Answer, Question) == "ambiguous";
        var Command = Result.Outcome == "succeeded" && (Control || Result.EntityIds.Any(Id => Id.StartsWith("notify.", StringComparison.Ordinal)) ||
            Result.HandledBy is "satellite-volume" or "satellite-announcement" or "satellite-acknowledgement" or "satellite-snooze" ||
            Result.HandledBy is "timer" or "reminder" && !Matches(Words, @"^(what|whats|how|list|show)\b"));
        var Fact = Result.HandledBy is "direct-intent" or "action-receipt" or "timer" ||
            Matches(Words, @"\b(time|temperature|degrees|weather|forecast|date|humidity|battery|solar|state|how hot|how cold)\b");
        var (Kind, Seconds) = Clarify ? (ReplyKind.Clarification, Windows.Clarification)
            : Command ? (ReplyKind.Command, Windows.Command)
            : Continuing ? (ReplyKind.Conversation, Windows.Conversation)
            : Fact ? (ReplyKind.Fact, Windows.Fact) : (ReplyKind.General, Windows.General);
        return new(Question, Answer, Kind, Seconds, Device)
        {
            Module = Result.HandledBy,
            RingCommand = Result.RingCommand,
            LightInventory = RoomLightInventory.CanContinue(Question, Result)
        };
    }

    private string? Module { get; init; }
    private string? RingCommand { get; init; }
    private bool LightInventory { get; init; }

    // Return a diagnostic reason for permitted continuations. Never send a rejected
    // transcript to the controller or ask a model to judge background speech.
    public string? Relevant(string Text)
    {
        var Words = LiveSessionRules.Normalize(Text.Replace("%", " percent "));
        var Prior = LiveSessionRules.Normalize(Question + " " + Answer);
        if (Words is "why" or "why not" or "how come" or "tell me more" or "go on" or "say that again"
            or "repeat that" or "what do you mean" or "what about the other one" or "how about the other one")
            return "continuation";

        if (Module == "timer" && Matches(Words, @"^(cancel|stop) (the )?(\d{1,2}|first|second|third|fourth|fifth|sixth|seventh|eighth|ninth|tenth) (one|timer)( please)?$"))
            return "timer-selection";
        if (Kind == ReplyKind.Clarification)
        {
            if (Module == "reminder" && Matches(Words, @"^[ap] ?m( please)?$")) return "clarification-option";
            if (Module == "timer" && Matches(Words, @"^(the )?(number )?(\d{1,2}|first|second|third|fourth|fifth|sixth|seventh|eighth|ninth|tenth)( one| timer)?( please)?$"))
                return "clarification-choice";
            if (Module == "timer" && Words.EndsWith(" timer") && Words.Split(' ').Length <= 6 &&
                (" " + Prior + " ").Contains(" " + Regex.Replace(Words, @"^(?:the |my )", "") + " ", StringComparison.Ordinal))
                return "clarification-option";
            if (Matches(Words, @"^(yes|no|both|neither|all of them|both of them|the (first|second|other) one|on|off|that one)( please)?$"))
                return "clarification-choice";
            if (DeviceTopic)
            {
                // Only admit a named choice that was actually spoken in the reply.
                // The controller checks the corresponding IDs and pending action.
                var Offered = " " + LiveSessionRules.Normalize(Answer) + " ";
                var Choice = Regex.Replace(Words, @"^(?:the |please )| please$", "", RegexOptions.NonBacktracking);
                bool WasOffered(string Name) => Offered.Contains(" " + Name + " ", StringComparison.Ordinal)
                    || Name.EndsWith(" light", StringComparison.Ordinal) && Offered.Contains(" " + Name + "s ", StringComparison.Ordinal);
                var Parts = Choice.Split(' ');
                if (Choice.Length > 0 && Parts.Length <= 6)
                {
                    if (WasOffered(Choice)) return "clarification-option";
                    // A registry can omit the room in "Yellow Light or White Light".
                    // Admit "Office White Light" only when the question named Office.
                    var Asked = " " + LiveSessionRules.Normalize(Question) + " ";
                    for (var Index = 1; Index <= Parts.Length - 2 && Index <= 4; Index++)
                    {
                        var Prefix = " " + string.Join(' ', Parts[..Index]) + " ";
                        if (Parts[^1] == "light" && (Asked.Contains(Prefix + "light ") || Asked.Contains(Prefix + "lights "))
                            && WasOffered(string.Join(' ', Parts[Index..])))
                            return "clarification-option";
                    }
                }
                var Pair = Regex.Match(Choice, @"^both (?:the )?(?<room>[\p{L}\p{N}]+(?: [\p{L}\p{N}]+){0,3}) lights$", RegexOptions.NonBacktracking);
                if (Pair.Success && Offered.Split(" " + Pair.Groups["room"].Value + " ", StringSplitOptions.None).Length >= 3 &&
                    Matches(Offered, @"\blight\b.*\blight\b"))
                    return "clarification-option";
            }
            if (Words.Length > 0 && Words.Split(' ').Length <= 6 && (" " + Prior + " ").Contains(" " + Words + " ", StringComparison.Ordinal))
                return "clarification-option";
            if (Matches(Prior, @"\b(time|when|minutes?|hours?)\b") &&
                Matches(Words, @"^(at |in |tomorrow )?\d{1,2}( \d{2})?( am| pm| minutes?| hours?)?$"))
                return "clarification-time";
        }

        // The controller still requires the phone ID from the successful lookup.
        if (RingCommand != null && (PhonePrompt.IsRingReference(Text) ||
            LiveSessionRules.Normalize(IntentClassifier.Normalize(Text)) == LiveSessionRules.Normalize(RingCommand))) return "tracker-ring";
        if (LightInventory && RoomLightInventory.IsFollowUp(Text)) return "light-inventory";
        if (ConversationClarification.TrackerTarget(Text, Question) is { Length: > 0 } Target
            && !Matches(Target, @"\b(?:and|or|then)\b|[,;]")
            && new IntentClassifier().Classify($"find {Target}") is { Kind: DirectIntentKind.QueryTracker })
            return "tracker-location";

        if (DeviceTopic)
        {
            var Command = ControlRequest.Parse(Text);
            if (Command is { Action: "set_color" } && ControlRequest.IsReference(Command.Target))
                return "device-reference";
            if (DeviceReplyPolicy.AsksAboutLastAction(Text)) return "related-question";
            if (Matches(Words, @"^(actually |no |please )?((can|could|would) you )?((set|make|change|dim|adjust|bring|turn) ((it|them|those|both|the lights|the brightness|the speed) )?)?(to |at )?\d{1,3} percent( instead| please)?$") ||
                Matches(Words, @"^((can|could|would) you )?(send|set|make|adjust) .{1,40} to \d{1,3} percent instead$"))
                return "level-correction";
            if (Matches(Words, @"^(actually |no |please )?((can|could|would) you )?(turn|switch|set|dim|brighten) (on |off )?(it|them|those|both|the other one|that one|that light|that fan|that switch)( on| off| (to )?\d{1,3})?( instead| please)?$"))
                return "device-reference";
            if (Command is { } Control &&
                (Kind == ReplyKind.Clarification || Words.StartsWith("actually ") || Words.EndsWith(" instead")) &&
                SharesTopic(Prior, LiveSessionRules.Normalize(Control.Target)))
                return "device-correction";
        }

        if (HouseholdMeasurements.RelatedComparison(Words, Prior))
            return "time-comparison";
        if (Matches(Words, @"^(and |what about |how about |and what about |and how about )?(today|yesterday|tomorrow|now|tonight|(last |next |this )?(week|month|year|monday|tuesday|wednesday|thursday|friday|saturday|sunday))( instead)?$") &&
            Matches(Prior, @"\b(time|date|temperature|weather|forecast|solar|energy|today|yesterday|tomorrow|week|month|year|rain|degrees|hot|cold)\b"))
            return "time-comparison";
        if (Matches(Words, @"^(what (about|is)|how (about|much|many)|where (is|are)|when (was|is)|what are|how (are|is)) (it|they|those|them|that|that one|the other one)( now)?$"))
            return "subject-reference";
        if (Matches(Words, @"^(and |what |how |when |where |why |who |which |is |are |do |does |did |was |were |can |could |would )") &&
            ControlRequest.Parse(Text) == null && SharesTopic(Prior, Words))
            return "related-question";
        return null;
    }

    private static bool SharesTopic(string Prior, string Words)
    {
        var Common = " what when where which about could would should have does that this these those please actually instead there they them with from your their were will just into some then like turn make done today yesterday tomorrow ";
        return Words.Split(' ').Any(Word => Word.Length >= 4 && !Common.Contains(" " + Word + " ", StringComparison.Ordinal)
            && (" " + Prior + " ").Contains(" " + Word + " ", StringComparison.Ordinal));
    }
}
