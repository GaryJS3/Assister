using System.Text.Json;
using System.Text.RegularExpressions;
using Assister.Contracts;
using Assister.Tools;

namespace Assister.Modules.GoogleCalendar;

// Calendar selection is intentionally broad enough for follow-ups and general
// questions. Only personal calendar reads require observations from this turn.
internal sealed class CalendarReadEvidence(bool ListCalendars)
{
    internal const string NoAccount = "No Google Calendar account is connected. Connect an account on the Calendars page.";
    internal const string NoSubscription = "No Google calendars are enabled. Enable a calendar on the Calendars page.";
    private const string CannotRead = "I couldn't read your Google Calendar. Please check the calendar connection and try again.";
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private bool Listed, ReadEvents, FoundEvents;
    private readonly HashSet<(string? Account, string? Calendar, string? From, string? To, string Page)> PendingPages = [];

    public static CalendarReadEvidence? ForRequest(string Text, IReadOnlyList<LlmMessage> History)
    {
        Text = Text.Trim();
        static bool PersonalRead(string Message) => GoogleCalendarTool.Relevant(Message)
            && !MemoryAuthorization.CanStore(Message) && !MemoryAuthorization.CanDelete(Message) && !Regex.IsMatch(Message,
            @"^(?:(?:please|can you|could you) )?(?:explain|help me|tell me how|how (?:do|can|should) (?:i|we)|how to|add|create|book|edit|change|move|reschedule|delete|cancel)\b", Options) &&
            (Regex.IsMatch(Message, @"\b(?:my|our|do (?:i|we) have|(?:i|we) have|on (?:the |google )?calendar)\b" +
                @"|^(?:(?:please )?(?:list|show|read|check|display|find)\b|(?:calendar|agenda|appointments|meetings|events)[.?!]*$)", Options) ||
             Regex.IsMatch(Message, @"\b(?:calendar|agenda|appointments?|meetings?)\b", Options)
             && Regex.IsMatch(Message, @"\b(?:today|tomorrow|yesterday|upcoming|next|this week)\b", Options));
        if (PersonalRead(Text))
            return new(Regex.IsMatch(Text, @"\b(?:calendars|calendar accounts?|calendar subscriptions?)\b", Options) &&
                !Regex.IsMatch(Text, @"\b(?:events?|appointments?|meetings?|agenda|what['’]?s on|what is on)\b", Options));
        if (Regex.IsMatch(Text, @"^(?:and |what about |how about )?(?:today|tomorrow|yesterday|(?:this|next|last) (?:week|month)|monday|tuesday|wednesday|thursday|friday|saturday|sunday)[?.!]*$", Options)
            && History.LastOrDefault(Item => Item.Role == "user")?.Content is { } Prior && PersonalRead(Prior.Trim()))
            return new(false);
        return null;
    }

    public string? Unavailable(ToolRegistry Registry, IReadOnlySet<string> Selected)
    {
        var Required = ListCalendars ? "calendar_list" : "calendar_events";
        if (!Selected.Contains(Required)) return "Google Calendar is unavailable on this assistant.";
        return (Registry.All[Required] as GoogleCalendarTool)?.ConnectionIssue();
    }

    public string? Observe(LlmFunction Tool, JsonElement Result)
    {
        if (Tool.Name == "calendar_list")
        {
            if (Result.ValueKind != JsonValueKind.Array) return CannotRead;
            if (Result.GetArrayLength() == 0) return NoAccount;
            foreach (var Account in Result.EnumerateArray())
            {
                if (Account.ValueKind != JsonValueKind.Object || !Account.TryGetProperty("calendars", out var Calendars) ||
                    Calendars.ValueKind != JsonValueKind.Array) return CannotRead;
                Listed |= Calendars.GetArrayLength() > 0;
            }
            return Listed ? null : NoSubscription;
        }
        if (Result.ValueKind != JsonValueKind.Object || Result.TryGetProperty("error", out _) ||
            !Result.TryGetProperty("items", out var Events) || Events.ValueKind != JsonValueKind.Array ||
            Events.EnumerateArray().Any(Item => Item.ValueKind != JsonValueKind.Object || !Item.TryGetProperty("id", out var Id)
                || Id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(Id.GetString()))) return CannotRead;
        ReadEvents = true;
        FoundEvents |= Events.GetArrayLength() != 0;
        // A complete read of a different calendar must not close this page.
        using var Arguments = JsonDocument.Parse(Tool.Arguments);
        string? Field(string Key) => Arguments.RootElement.TryGetProperty(Key, out var Value) ? Value.GetString() : null;
        (string?, string?, string?, string?, string) KeyFor(string Page) =>
            (Field("account"), Field("calendar"), Field("from"), Field("to"), Page);
        if (Field("page") is { } Page && !PendingPages.Remove(KeyFor(Page))) return CannotRead;
        if (Result.TryGetProperty("nextPageToken", out var Token) && Token.ValueKind != JsonValueKind.Null)
        {
            if (Token.ValueKind != JsonValueKind.String) return CannotRead;
            if (Token.GetString() is { Length: > 0 } Next) PendingPages.Add(KeyFor(Next));
        }
        return null;
    }

    public (string Response, string Outcome)? CheckAnswer(string? Answer)
    {
        if (ListCalendars ? Listed : ReadEvents)
        {
            if (!ListCalendars && PendingPages.Count != 0)
                return ("I couldn't verify the complete event list. Please ask for a shorter date range.", "unavailable");
            if (!ListCalendars && !FoundEvents)
                return ("I found no events in the calendar period I checked.", "succeeded");
            return null;
        }
        // A request for missing details is fine. A question appended to an
        // unsupported claim is not a substitute for reading the events.
        if (Answer != null && Regex.IsMatch(Answer.Trim(),
            @"^(?:which|what) (?:calendar|account|day|week|month|date|time|period|range)\b[^.?!]*\?$", Options))
            return (Answer, "ambiguous");
        // The model may introduce the calendar it just found before asking
        // for a date. Keep the missing detail without repeating any unverified
        // claims about appointments or exposing account identifiers.
        if (Listed && !ListCalendars)
        {
            if (Answer != null && Regex.IsMatch(Answer.Trim(),
                @"[.!?:]\s+(?:which|what) (?:day|week|month|date|time|period|range)\b[^.?!]*\?$", Options))
                return ("Which date or time range should I check?", "ambiguous");
            return ("I found your calendar, but I couldn't verify its events.", "unavailable");
        }
        return (CannotRead, "unavailable");
    }
}
