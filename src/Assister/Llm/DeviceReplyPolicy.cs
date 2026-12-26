using System.Text.RegularExpressions;

namespace Assister.Llm;

// This is a check on model wording only. It must never grant control authority.
internal static class DeviceReplyPolicy
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;

    internal static bool IdentificationQuestion(string Text) => Regex.IsMatch(Text,
        @"^\s*(?:who (?:was|is|wrote|invented|created)|what (?:was|is) the name of|can you identify)\b", Options);

    internal static bool SpeculativeIdentification(string Answer) =>
        Regex.IsMatch(Answer, @"\b(?:sounds like|possibly|might be|could be|my guess|you may be thinking)\b", Options)
        && Regex.IsMatch(Answer, @"\b(?:more (?:details|clues|context)|any other details|or possibly|not sure|can['’]t identify|not aware of)\b", Options);

    // A question can also be a greeting or an optional next step after an answer.
    // Look for the missing input or choice, not just a terminal question mark.
    internal static string Outcome(string Reply, string Request)
    {
        var Text = Reply.Trim().Replace('’', '\'');
        if (Text.Length == 0) return "unavailable";
        bool Matches(string Pattern) => Regex.IsMatch(Text, Pattern, Options);
        if (Matches(@"\bi(?:'m| am) not sure (?:what|who|where|when|which|how|if|i|you)\b")
            || Matches(@"\bi (?:didn't|did not|don't|do not) (?:understand|catch|follow)\b")
            || Matches(@"\bi(?:'m| am) (?:still )?not (?:following|understanding) (?:you|what|which|who|where|how)\b")
            || Matches(@"^(?:okay|ok|got it|sure)[.!,]\s+what would you like (?:me )?to do (?:in|with|about|to)\b[^?]*\?")
            || Matches(@"\b(?:could|can|would) you (?:please )?(?:clarify|rephrase|specify|repeat|say that again|tell me (?:what|which|where|when)|give me (?:a (?:bit|little) )?more (?:context|detail))\b")
            || Matches(@"\bplease (?:clarify|rephrase|specify|repeat|choose|select|provide (?:a|the|more|your)|tell me (?:what|which|when|where))\b")
            || Matches(@"\bi (?:still )?need to know (?:what|which|when|where|how|the)\b")
            || Matches(@"\bi (?:need to clarify|don't know|do not know) (?:what|which|who|where|when)\b[^.!?]*(?:referr?ing to|refers to|you mean|you want|you(?:'re| are) talking about)\b")
            || Matches(@"\bi (?:still )?need (?:a |the |more |some |your )?(?:time|date|location|name|room|device|context|details?|information)\b")
            || Matches(@"\b(?:tell me|let me know) (?:what (?:it|the (?:device|sensor))'s called|the (?:exact )?(?:device|sensor) name)\b")
            || Matches(@"\bwhat (?:lights?|lamps?|fans?|switch(?:es)?|devices?|rooms?|targets?) (?:do|did|should|would|are)\b[^?]*\?")
            || Matches(@"\b(?:which (?:one|of|should|would|do|did|[a-z]+ (?:do|did|should|would|or))|(?:did|do) you mean|are you (?:asking|referring))\b[^?]*\?"))
            return "ambiguous";

        const string Opening = @"^(?:(?:i'm |i am )?sorry[,!.\s]+(?:but )?)?";
        if (Matches(Opening + @"(?:i(?:'m| am) not aware of|i (?:can't|cannot|couldn't) identify|i (?:don't|do not) have [^.!?]+ in (?:our|the) conversation history)\b")
            && Regex.IsMatch(Request.Trim(), @"^(?:who|what (?:was|is|were)|identify|can you identify)\b", Options))
            return Matches(@"\b(?:do you (?:recall|remember|have)|(?:can|could) you (?:share|give|provide|tell))\b[^?]*\?")
                ? "ambiguous" : "unavailable";
        if (Matches(Opening + @"i (?:can't|cannot|can not|am unable to) (?:(?:help|assist) (?:you )?with (?:that|this)|do that|comply)\b"))
            return "unmatched";

        if (Matches(Opening + @"(?:i (?:can't|cannot|can not|couldn't|could not|was unable to|am unable to|failed to)|i'm unable to)\b")
            || Matches(Opening + @"i (?:don't|do not) (?:know|have (?:specific |verified )?information (?:about|on))\b[^.!?]*(?:who|when|where|what|how)\b")
            || Matches(Opening + @"i (?:don't|do not) have (?:access|(?:any |the |that )?(?:information|data|permission))\b")
            || Matches(@"\bi (?:don't|do not) have a verified (?:name for my (?:creator|developer)|creation date)\b")
            || Matches(Opening + @"i (?:don't|do not) have (?:a |the |any )?(?:[a-z]+ ){0,3}(?:forecast|reading|measurement)s? available\b")
            || Matches(Opening + @"i (?:don't|do not) have (?:a |the )?list of [^.!?]+ to (?:check|reference|consult)\b")
            || Matches(@"\bbut i (?:can't|cannot|couldn't) (?:see|read|verify|confirm) (?:its|their|the) (?:current )?(?:brightness|temperature|humidity|power|volume|state)\b")
            || Matches(Opening + @"i (?:don't|do not) have [^.!?]+\btool(?:s| calls)? available\b")
            || Matches(@"\b(?:couldn't|could not|didn't|did not) find (?:any |a )?matching (?:entities|entity|sensors?|devices?)\b")
            || Matches(@"\bi (?:don't|do not) have (?:a |the |any )?(?:[a-z]+ ){0,3}tools? to \w+")
            || Matches(@"\b(?:there(?:'s| is) no (?:historical|history|temperature|solar) data available|i'm not finding [^.!?]+\bso i can't (?:report|calculate|retrieve))\b")
            || Matches(Opening + @"there(?:'s| is| are) no [^.!?]+\bavailable to (?:adjust|control|set|turn|change|switch)\b")
            || Matches(Opening + @"[^.!?]*\b(?:unavailable|not available|could not be retrieved|timed out|failed to respond)\b"))
            return "unavailable";

        if (!Text.Contains('?')) return "succeeded";
        if (Matches(@"\bi can (?:turn|set|change|adjust|dim|switch)\b[^?]*\bwould you like me to do that\?"))
            return "ambiguous";
        // A later paragraph may offer variations after a complete answer.
        if (Matches(@"^[^.!?\r\n]+\bor\b[^.!?\r\n]+\?")
            || Matches(@"(?:^|[.!—]\s+)(?:which\b|what (?:time|date|day|room|device|setting|level|percentage|should|did you (?:mean|have in mind))\b|what would you like (?:me )?to (?:do with|set|name|call|change|turn)\b)")
            || Matches(@"\bwould you like (?:me )?to [^?]+ instead\?")
            || Matches(@"\bi (?:don't|do not) (?:see|have) [^?]+\b(?:would you like|could you|what .+ where)\b"))
            return "ambiguous";

        // An optional action offered after answering a state/list query is different
        // from asking for approval before the requested change.
        if (Matches(@"\bwould you like me to (?:turn|set|change|adjust|dim|switch)\b")
            && !Regex.IsMatch(Request, @"^\s*(?:what|where|which|how|is|are|do|did|list|show)\b", Options)
            && (Matches(@"\bi (?:found|can only)\b") || MightReferToControl(Request)
                && Regex.IsMatch(Request, @"\b(?:turn|set|change|adjust|dim|switch)\b", Options)))
            return "ambiguous";
        if (Matches(@"^(?:what|where|when|who|how (?:much|many|long|often)|would you like|(?:do|did) you want|should i|set|turn|switch|dim|adjust)\b")
            && !Matches(@"^what(?:'s on your mind| can i (?:do for|help) you| else)\b"))
            return "ambiguous";
        return "succeeded";
    }

    internal static bool ClaimsTrackerCheck(string Reply) =>
        Regex.IsMatch(Reply.Replace('’', '\''),
            @"\bi(?:'ve| have)? (?:just )?(?:checked|rechecked|queried|looked up) (?:[a-z'-]+ ){0,4}tracker\b" +
            @"|\btracker(?:, which)? (?:still )?(?:shows|reports|says)\b", Options);

    // A future-tense promise is as misleading as a false receipt. Do not
    // confuse retrieval ("I remember...") with a commitment to save a fact.
    internal static bool ClaimsMemoryWrite(string? Reply) =>
        !string.IsNullOrWhiteSpace(Reply) && Regex.IsMatch(Reply.Replace('’', '\''),
            @"\bi(?:(?:'ll| will) (?:always )?remember (?:that|this|it|your|you)\b" +
            @"|(?:'ve| have| just)? (?:saved|stored|added) [^.!?\n]*\b(?:memory|memories)\b" +
            @"|(?:'ve| have)? (?:saved|stored) (?:that|this|it) (?:for (?:you|later)|as a preference)\b)", Options);

    // Only replace a bare refusal when the transcript looks like several
    // pieces of dialogue and there is no clear request to the assistant.
    internal static bool UnaddressedDialogue(string Request, string Reply) =>
        Regex.IsMatch(Request.Trim(), @"^(?:here|there|well|oh|yeah|okay|wait)[.!?]\s+.+[.!?]\s+.+", Options)
        && !Regex.IsMatch(Request, @"\b(?:jarvis|assister|please|(?:can|could|will|would) you|help me|tell me|show me|remind|announce|broadcast)\b", Options)
        && Regex.IsMatch(Reply.Trim().Replace('’', '\''),
            @"^(?:(?:i'm |i am )?sorry[,!.\s]+(?:but )?)?i (?:can't|cannot) (?:do that|help with that)\.?(?: is there (?:anything|something) else [^.!?]*\?)?$", Options);

    internal static bool MightReferToControl(string Request) => Regex.IsMatch(Request,
        @"\b(?:lights?|lamps?|fans?|switch(?:es)?|brightness|volume)\b|\b(?:set|dim|turn|adjust|change)\b[^.!?]*(?:\d\s*(?:%|percent\b)|\b(?:on|off)\b)", Options);

    internal static bool AsksAboutLastAction(string Request) => Regex.IsMatch(Request.Trim().Replace('’', '\''),
        @"^(?:why )?was(?:n't)? (?:it|that|the (?:last )?(?:command|action|change)) (?:not )?(?:authori[sz]ed|confirmed|blocked|rejected|successful)[.?!]*$", Options);

    // A single pass keeps checking later sentences even when a busy host
    // would exhaust the wall-clock budget for a timed regular expression.
    private static IEnumerable<string> Statements(string Reply)
    {
        var Start = 0;
        for (var Index = 0; Index < Reply.Length; Index++)
        {
            if (Reply[Index] != '\n' && !(Index > 0 && Reply[Index - 1] is '.' or '!' or '?' && char.IsWhiteSpace(Reply[Index])))
                continue;
            if (Index > Start) yield return Reply[Start..Index];
            Start = Index + 1;
        }
        if (Start < Reply.Length) yield return Reply[Start..];
    }

    internal static bool ClaimsAction(string? Reply, bool IncludeAcknowledgement)
    {
        if (string.IsNullOrWhiteSpace(Reply)) return false;
        // A follow-up question cannot turn an unsupported confirmation into a
        // clarification. Check each statement, including claims after a preamble.
        foreach (var Sentence in Statements(Reply.Replace('’', '\'')))
        {
            var Text = Sentence.Trim().Trim('*').TrimEnd('.', '!');
            bool Matches(string Pattern) => Regex.IsMatch(Text, Pattern, Options);
            if (IncludeAcknowledgement && Matches(@"^(?:(?:ok(?:ay)?|sure),? )?(?:done|all set|completed|consider it done)(?:$|[,!])"))
                return true;
            if (Text.EndsWith('?') && !Matches(@"^(?:(?:ok(?:ay)?|sure),? )?i(?:'ve| have|'m| am)? (?:just )?(?:set|turned|switched|adjusted|scheduled|created)\b")) continue;
            if (Matches(@"\bi(?:'ve| have|'m| am)? (?:just )?(?:set|created|scheduled|changed|cancelled|canceled|updated|deleted|added|removed|rescheduled)\b.*\b(?:reminder|alarm|timer|appointment|event|calendar)\b")
                || Matches(@"\b(?:reminder|alarm|timer|appointment|event) (?:has been|was) (?:set|created|scheduled|cancelled|canceled|updated|deleted)\b"))
                return true;
            if (Matches(@"(?:^(?:(?:ok(?:ay)?|sure|done),? )?(?:i(?:'ve| have|'m| am)? )?|(?:[,;:—–-]\s*|\b(?:and|so|then) )i(?:'ve| have|'m| am)? )(?:just )?(?:set|setting|dimmed|dimming|brightened|brightening|turned|turning|switched|switching|adjusted|adjusting|changed)\b")
                && (Matches(@"\b(?:on|off|brightness|percent|lights?|lamps?|fans?|volume)\b|%") || IncludeAcknowledgement && Matches(@"\b(?:it|them|both)\b")))
                return true;
            if (Matches(@"\b(?:lights?|lamps?|fans?|switch(?:es)?|brightness|volume)\b.*\b(?:has been|have been|is now|are now) (?:set|turned|switched|dimmed|adjusted|on|off)\b"))
                return true;
        }
        return false;
    }
}
