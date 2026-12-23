using System.Text.RegularExpressions;
using Assister.Contracts;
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
        var Clarify = Result.Outcome == "ambiguous" || Answer.EndsWith('?');
        var Command = Result.Outcome == "succeeded" && (Control ||
            Result.HandledBy is "satellite-volume" or "satellite-announcement" or "satellite-acknowledgement" ||
            Result.HandledBy is "timer" or "reminder" && Matches(Words, @"^(set|start|create|cancel|stop|remind|delete|pause|resume)\b"));
        var Fact = Result.HandledBy is "direct-intent" or "action-receipt" or "timer" ||
            Matches(Words, @"\b(time|temperature|degrees|weather|forecast|date|humidity|battery|solar|state|how hot|how cold)\b");
        var (Kind, Seconds) = Clarify ? (ReplyKind.Clarification, Windows.Clarification)
            : Command ? (ReplyKind.Command, Windows.Command)
            : Continuing ? (ReplyKind.Conversation, Windows.Conversation)
            : Fact ? (ReplyKind.Fact, Windows.Fact) : (ReplyKind.General, Windows.General);
        return new(Question, Answer, Kind, Seconds, Device);
    }

    // Return a diagnostic reason for permitted continuations. Never send a rejected
    // transcript to the controller or ask a model to judge background speech.
    public string? Relevant(string Text)
    {
        var Words = LiveSessionRules.Normalize(Text.Replace("%", " percent "));
        var Prior = LiveSessionRules.Normalize(Question + " " + Answer);
        if (Words is "why" or "why not" or "how come" or "tell me more" or "go on" or "say that again"
            or "repeat that" or "what do you mean" or "what about the other one" or "how about the other one")
            return "continuation";

        if (Kind == ReplyKind.Clarification)
        {
            if (Matches(Words, @"^(yes|no|both|neither|all of them|both of them|the (first|second|other) one|on|off|that one)( please)?$"))
                return "clarification-choice";
            if (Words.Length > 0 && Words.Split(' ').Length <= 6 && (" " + Prior + " ").Contains(" " + Words + " ", StringComparison.Ordinal))
                return "clarification-option";
            if (Matches(Prior, @"\b(time|when|minutes?|hours?)\b") &&
                Matches(Words, @"^(at |in |tomorrow )?\d{1,2}( \d{2})?( am| pm| minutes?| hours?)?$"))
                return "clarification-time";
        }

        if (DeviceTopic)
        {
            if (Matches(Words, @"^(actually |no |please )?((can|could|would) you )?((set|make|change|dim|adjust|bring|turn) ((it|them|those|both|the lights|the brightness|the speed) )?)?(to |at )?\d{1,3} percent( instead| please)?$") ||
                Matches(Words, @"^((can|could|would) you )?(send|set|make|adjust) .{1,40} to \d{1,3} percent instead$"))
                return "level-correction";
            if (Matches(Words, @"^(actually |no |please )?((can|could|would) you )?(turn|switch|set|dim|brighten) (on |off )?(it|them|those|both|the other one|that one)( on| off| (to )?\d{1,3})?( instead| please)?$"))
                return "device-reference";
            if (ControlRequest.Parse(Text) is { } Control &&
                (Kind == ReplyKind.Clarification || Words.StartsWith("actually ") || Words.EndsWith(" instead")) &&
                SharesTopic(Prior, LiveSessionRules.Normalize(Control.Target)))
                return "device-correction";
        }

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
