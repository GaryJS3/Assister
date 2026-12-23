using System.Text.RegularExpressions;

namespace Assister.Voice;

public static class WakeFeedback
{
    public static bool MayBeCorrection(string Text)
    {
        var Words = Regex.Replace(Text.ToLowerInvariant(), "[^a-z]+", " ").Trim();
        return Words.Split(' ').Length <= 8
            && !Regex.IsMatch(Words, @"^(what|why|how|when|explain|define|play|repeat|say|read|not|no more)\b")
            && Regex.IsMatch(Words, @"\b(positive|positives|ask you|talking to you)$");
    }

    // Only a direct correction counts. Do not label a request quoting the phrase.
    public static string Classify(string Text)
    {
        var Words = Regex.Replace(Text.ToLowerInvariant().Replace("’", "").Replace("'", ""), "[^a-z]+", " ").Trim();
        // Tiny.en sometimes hears the tail of Jarvis in the command lead as "yes".
        Words = Regex.Replace(Words, @"^(?:(?:hey jarvis|jarvis|vis|hey|yes|no|stop|please) )+", "");
        Words = Regex.Replace(Words, @" (?:please|jarvis|stop)$", "");
        return Words switch
        {
            "i didnt ask you" or "i didn t ask you" or "i did not ask you" or
            "im not talking to you" or "i m not talking to you" or "i am not talking to you" or
            "i wasnt talking to you" or "i was not talking to you" or
            "false positive" or "a false positive" or "thats a false positive" or
            "that was a false positive" or "this is a false positive" => "false_positive",
            "cancel" or "stop" or "never mind" or "nevermind" => "cancelled",
            "" or "hey jarvis" or "jarvis" => "no_speech",
            _ => "speech"
        };
    }
}
