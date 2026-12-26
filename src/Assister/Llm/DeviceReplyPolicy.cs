using System.Text.RegularExpressions;

namespace Assister.Llm;

// This is a check on model wording only. It must never grant control authority.
internal static class DeviceReplyPolicy
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;

    internal static bool MightReferToControl(string Request) => Regex.IsMatch(Request,
        @"\b(?:lights?|lamps?|fans?|switch(?:es)?|brightness)\b|\b(?:set|dim|turn|adjust|change)\b[^.!?]*\d\s*(?:%|percent\b)", Options);

    internal static bool ClaimsAction(string? Reply)
    {
        if (string.IsNullOrWhiteSpace(Reply)) return false;
        // Inspect the first sentence independently so a follow-up question cannot
        // turn an unsupported confirmation into a clarification.
        var Text = Reply.Trim();
        var End = Text.IndexOfAny(['.', '!', '?']);
        if (End >= 0 && Text[End] == '?') return false;
        var First = End < 0 ? Text : Text[..End].TrimEnd();
        return Regex.IsMatch(First, @"^(?:done|all set|completed|consider it done)$", Options)
            || Regex.IsMatch(First,
                @"^(?:(?:ok(?:ay)?|sure|done),? )?(?:i(?:'ve|’ve| have|'m|’m| am)? )?(?:set|setting|dimmed|dimming|brightened|brightening|turned|turning|switched|switching|adjusted|adjusting)\b.*(?:\b(?:on|off|brightness|percent)\b|%)$", Options);
    }
}
