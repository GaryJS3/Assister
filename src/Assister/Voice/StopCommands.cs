using Assister.Intents;
using System.Text.RegularExpressions;

namespace Assister.Voice;

public static class StopCommands
{
    public static bool IsStop(string Text)
    {
        var Normalized = IntentClassifier.Normalize(Text);
        if (Normalized is "cancel. sorry, i got distracted" or "oh, cancel. sorry, i got distracted") { return true; }
        if (Normalized.StartsWith("please ", StringComparison.Ordinal)) { Normalized = Normalized[7..]; }
        // Recognition can join background speech or an abandoned request to
        // a separate dismissal. Never dispatch the clause before that dismissal.
        // Require a sentence boundary or a repeated standalone cancellation,
        // so questions about cancelling and commands with a named target still route.
        if (Regex.IsMatch(Normalized,
            @"(?:[.!?;…] |^cancel(?: that)?[,!?. ]+)(?:(?:no|actually|okay|ok|oh|jarvis),? )?(?:please )?cancel(?: that)?(?:,? please)?$",
            RegexOptions.NonBacktracking)) return true;
        return Regex.IsMatch(Normalized,
            @"^(?:(?:what|okay|ok|oh|actually|never mind)[?.,!]?\s+)?(?:please\s+)?(?:stop|cancel|canceled|cancelled|stop talking|stop speaking|cancel that)(?:[, ]+please)?$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    }
}
