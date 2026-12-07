using Assister.Intents;

namespace Assister.Voice;

public static class StopCommands
{
    public static bool IsStop(string Text)
    {
        var Normalized = IntentClassifier.Normalize(Text);
        if (Normalized is "cancel. sorry, i got distracted" or "oh, cancel. sorry, i got distracted") { return true; }
        if (Normalized.StartsWith("please ", StringComparison.Ordinal)) { Normalized = Normalized[7..]; }
        return System.Text.RegularExpressions.Regex.IsMatch(Normalized,
            @"^(?:(?:what|okay|ok|oh|actually|never mind)[?.,!]?\s+)?(?:please\s+)?(?:stop|cancel|canceled|cancelled|stop talking|stop speaking|cancel that)(?:[, ]+please)?$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    }
}
