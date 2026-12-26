using System.Text.RegularExpressions;
using Assister.Intents;

namespace Assister.Voice;

// These are replies to otherwise unhandled turns. They never create an
// actionable choice, even if the next utterance is "yes" or a room name.
internal static class ConversationClarification
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;

    // A pronoun can refer to the last user-named item, never to a name
    // invented in a model answer. A ring request only supplies a name.
    internal static string? TrackerTarget(string Message, string? Previous)
    {
        if (string.IsNullOrWhiteSpace(Previous) || !Regex.IsMatch(IntentClassifier.Normalize(Message),
            @"^(?:(?:yes|yeah|okay)[, ]+)?(?:please )?(?:help me )?(?:find|locate|track) (?:it|them)(?: again)?$", Options))
            return null;
        // Further sentences can only restate the loss or repeat the question.
        var Match = Regex.Match(IntentClassifier.Normalize(Previous).Replace('’', '\''),
            @"^(?:ring|find|locate|track|where is|where are|where's) (?<name>[^.!?]+)" +
            @"(?:[.!?] (?:(?:or )?(?:it's|it is|they're|they are) (?:lost|missing)|(?:can you )?(?:help me )?(?:find|locate) (?:it|them)))*$", Options);
        return Match.Groups["name"].Value;
    }

    internal static NativeModuleResult? TryAnswer(string Message, bool HasHistory)
    {
        var Text = LanguageParser.Normalize(LiveSessionRules.WithoutWake(Message)).Replace('’', '\'');
        if (Regex.IsMatch(Text, @"^(?:who (?:made|built|created|developed|programmed|designed) you|who (?:is|was) your (?:creator|developer)|who were you (?:made|created|built) by)$", Options))
            return new("I'm Assister, a local voice assistant. I don't have a verified name for my creator.", "unavailable");
        if (Regex.IsMatch(Text, @"^(?:when were you (?:created|built|made|developed)|what(?: is|'s) your (?:creation date|birthday)|how old are you)$", Options))
            return new("I'm Assister. I don't have a verified creation date.", "unavailable");

        static NativeModuleResult Ask(string Question) => new(Question, "ambiguous");
        // With no previous task or attached document, a pronoun gives us
        // neither an action to confirm nor an object we can inspect.
        if (!HasHistory && Regex.IsMatch(Text,
            @"^(?:so )?(?:(?:if|when|while) (?:i'm|i am|we're|we are) (?:away|gone|not (?:here|there|home)),? (?:then )?)?" +
            @"(?:(?:will|can|would|could) you (?:still )?(?:complete|finish|do)|(?:you'll|you will) (?:still )?(?:complete|finish|do)|(?:you're|you are) (?:still )?(?:completing|finishing|doing))" +
            @"(?: (?:it|that|this))?(?: (?:later|anyway|when i'm away))?$", Options))
            return Ask("Which task do you mean?");
        if (!HasHistory && Regex.IsMatch(Text, @"\b(?:look|see|read|show)\b", Options)
            && Regex.IsMatch(Text, @"\bwhat(?:'s| is) (?:in here|inside (?:this|that|it))(?:\? |$)", Options))
            return Ask("I can't see what you're looking at. Could you describe the item or read the text to me?");
        // A cancellation quoted inside continuing speech is not a selection
        // of any particular timer, reminder or device.
        if (Regex.IsMatch(Text, @"^[^.!?]+, cancel(?: that)?[.!?] .+", Options))
            return Ask("Did you want me to stop, or was that part of the conversation?");
        if (Regex.IsMatch(Text, @"^(?:hey|hi|okay|ok),? (?:guys|everyone|everybody|folks|team|kids)[,!.]? .+", Options))
            return Ask("Did you want to make an announcement? If so, say what to announce and where.");
        if (Regex.IsMatch(Text, @"^(?:(?:oh|wait|oh wait)[, ]+)?i (?:should(?: have|'ve)|wish (?:i had|i'd)) (?:brought|packed|taken|remembered) (?:my|the|a|an) [\p{L}\d'-]+(?: [\p{L}\d'-]+){0,4}$", Options))
            return Ask("Would you like help with that, or were you thinking aloud?");

        // Don't borrow a number from an older topic when a spoken calculation
        // is missing an operand or the direction of the division is unclear.
        if (Regex.IsMatch(Text, @"^(?:(?:i'm|i am|it's|it is) )?divided (?:by|into) [-+]?\d[\d,.]*$|^[-+]?\d[\d,.]* divided (?:by|into)$", Options))
            return Ask("Which number should I divide, and by what number?");
        if (Regex.IsMatch(Text, @"^(?:(?:it's|it is|that's|that is|i|i'm|i was|well)[, ]+)?(?:u+h+|u+m+|e+rm+)[,…]*$", Options))
            return Ask("I only caught the beginning. Could you finish your thought?");
        if (!HasHistory && Text is "yeah" or "yep" or "yes" or "yes please")
            return Ask("What would you like me to do?");
        return null;
    }
}
