using Assister.Intents;
using System.Text.RegularExpressions;

namespace Assister.Voice;

public static class StopCommands
{
    // A retracted utterance has no work to dispatch. In particular "cancel"
    // here is not an instruction to cancel an existing timer or reminder.
    private static readonly Regex Retraction = new(
            @"^(?:(?:oh|okay|ok),? )?cancel(?: that)?[.!?,] sorry\b" +
            @"|(?:^|[.!?;…] )(?:well,? )?(?:never mind|nevermind)(?:,? jarvis(?:[.!?]|$)|[.!,] stop$|$)" +
            @"|(?:[.!?;…] |^cancel(?: that)?[,!?. ]+)(?:(?:no|actually|okay|ok|oh|jarvis),? )?(?:please )?cancel(?: that)?(?:,? please)?$",
            RegexOptions.NonBacktracking);

    private static readonly Regex Stop = new(
            @"^(?:(?:what|okay|ok|oh|actually|never mind)[?.,!]?\s+)?(?:please\s+)?(?:stop|cancel|canceled|cancelled|stop talking|stop speaking|cancel that)(?:[, ]+please)?$",
            RegexOptions.NonBacktracking);

    public static bool IsStop(string Text) => IsStop(Text, out _);

    internal static bool IsStop(string Text, out bool Retracted)
    {
        var Words = IntentClassifier.Normalize(Text);
        Retracted = Retraction.IsMatch(Words);
        return Retracted || Stop.IsMatch(Words);
    }
}
