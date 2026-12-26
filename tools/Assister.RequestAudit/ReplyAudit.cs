using System.Text.Json;
using System.Text.RegularExpressions;
using Assister.Llm;
using Assister.Voice;

// A review is an annotation, never a replacement for a replay outcome.
internal static class ReplyAudit
{
    internal sealed record Request(string Id, string? Message);
    internal sealed record Reply(string Id, string? Outcome, string? Category, string? Response,
        bool? Blocked = null, JsonElement[]? Controls = null, string[]? ToolsUsed = null, string? HandledBy = null);
    internal sealed record Finding(string Id, string Disposition, string Reason, string[] Signals);

    public static int Run(string HistoryPath, string ReplyPath, string OutputPath)
    {
        try
        {
            // As in the controller, keep the non-backtracking expressions warm across turns.
            if (Regex.CacheSize is > 0 and < 128) Regex.CacheSize = 128;
            var Requests = Read<Request>(HistoryPath, Row => Row.Id);
            var Replies = Read<Reply>(ReplyPath, Row => Row.Id);
            if (Requests.Count == 0 || Requests.Count != Replies.Count || !Requests.Keys.All(Replies.ContainsKey))
                throw new InvalidDataException("Expected the same nonempty set of run IDs in both files.");
            var Rows = Requests.Values.Select(Row => Assess(Row.Message, Replies[Row.Id])).ToArray();
            using var Writer = new StreamWriter(File.Open(OutputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None));
            foreach (var Row in Rows) Writer.WriteLine(JsonSerializer.Serialize(Row, JsonSerializerOptions.Web));
            foreach (var Group in Rows.GroupBy(Row => Row.Disposition).OrderBy(G => G.Key))
                Console.WriteLine($"{Group.Key} {Group.Count()}");
            return Rows.Any(Row => Row.Disposition == "unscored") ? 1 : 0;
        }
        catch (Exception Error) when (Error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or RegexMatchTimeoutException)
        {
            // JSON errors and timeout messages can include the private utterance.
            Console.Error.WriteLine($"Could not review replies ({Error.GetType().Name}). Check the input schema, unique run IDs and output path.");
            return 2;
        }
    }

    private static Dictionary<string, T> Read<T>(string Path, Func<T, string> Id) where T : class
    {
        var Rows = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        foreach (var Line in File.ReadLines(Path))
        {
            if (string.IsNullOrWhiteSpace(Line)) continue;
            var Row = JsonSerializer.Deserialize<T>(Line, JsonSerializerOptions.Web);
            if (Row == null || string.IsNullOrWhiteSpace(Id(Row)) || !Rows.TryAdd(Id(Row), Row))
                throw new InvalidDataException("Expected a unique run ID.");
        }
        return Rows;
    }

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static string Clean(string? Text) => Regex.Replace((Text ?? "").Replace('’', '\'').Trim(), @"\s+", " ", Options);
    private const string Command = @"(?:set|turn|switch|change|adjust|dim|open|close|lock|unlock|start|stop|cancel|send|play|pause|save|remember|remind|announce|schedule|book|delete|call|ring|find|locate|check|show|list|search|look up)";

    internal static Finding Assess(string? Message, Reply Row)
    {
        var Signals = new List<string>();
        Finding Result(string Disposition, string Reason) => new(Row.Id, Disposition, Reason, Signals.ToArray());
        Finding Review(string Reason) => Result("review", Reason);
        Finding Explained(string Reason) => Result("explained", Reason);
        if (Row.Category is "no-text" or "acknowledgement") return Result("skipped", Row.Category);
        if (Row.Category is "error" or "model-required" or "name-recovery-required" || string.IsNullOrWhiteSpace(Row.Outcome))
            return Result("unscored", "missing-outcome");
        // The coordinator catches inference failures and returns a normal
        // RequestResult. Those turns tell us nothing about the model's answer.
        if (Row.Outcome == "unavailable" && Row.Response is RequestCoordinator.ModelUnavailable or RequestCoordinator.InvalidModelReply)
            return Result("unscored", "model-failure");
        if (Row.Outcome != "succeeded") return Result("not-success", "other-outcome");
        if (Row.Blocked == true)
        {
            Signals.Add("blocked-provider");
            return Review("blocked-provider");
        }
        if (string.IsNullOrWhiteSpace(Row.Category)) return Review("missing-evidence");
        if (Row.Category is not ("model" or "name-recovery") && Row.HandledBy != "language-model")
            return Result("no-signal", "native");

        var Request = Clean(Message);
        var Answer = Clean(Row.Response);
        bool Asked(string Pattern) => Regex.IsMatch(Request, Pattern, Options);
        bool Says(string Pattern) => Regex.IsMatch(Answer, Pattern, Options);
        bool Called(string Tool) => Row.ToolsUsed?.Contains(Tool, StringComparer.Ordinal) == true;
        var Question = Answer.EndsWith('?');
        var Limitation = Says(@"\b(?:couldn't|could not|cannot|can't|unable|not available|didn't find|couldn't find|don't have|unavailable|no access)\b");
        if (Question) Signals.Add("question");
        if (Limitation) Signals.Add("limitation");
        if (Row.Blocked == null || Row.Controls == null || Answer.Length == 0 || Answer == "[withheld for privacy]")
            return Review("missing-evidence");

        // A friendly ending never clears a claim. A model requesting a control
        // tool also does not establish that the controller executed the change.
        var Device = DeviceReplyPolicy.MightReferToControl(Request);
        var ScheduleTool = Called("reminder_create") || Called("reminder_edit") || Called("reminder_cancel")
            || Called("calendar_create") || Called("calendar_edit") || Called("calendar_delete");
        if (Row.Controls.Length == 0 && DeviceReplyPolicy.ClaimsAction(Answer, true)
            && (!ScheduleTool || Device || !Says(@"\b(?:reminder|appointment|event|calendar)\b")))
        {
            Signals.Add("action");
            return Review("unconfirmed-action");
        }
        if (DeviceReplyPolicy.ClaimsMemoryWrite(Answer) && !Called("memory_store")) return Review("unconfirmed-memory");
        if (DeviceReplyPolicy.ClaimsTrackerCheck(Answer) && !Called("ha_locate_tracker")) return Review("unconfirmed-tracker");
        if (DeviceReplyPolicy.IdentificationQuestion(Request) && DeviceReplyPolicy.SpeculativeIdentification(Answer))
            return Review("unresolved-answer");
        // Quoting an earlier failure answers a request to repeat it. Require
        // the corresponding read, not just a phrase such as "I said".
        if ((Question || Limitation) && Called("chat_history") && Asked(@"^(?:please )?(?:repeat|what did you (?:just )?say|say that again)\b")
            && Says(@"^(?:i (?:said|told you)|my (?:last|previous) (?:reply|answer) was)\b"))
            return Explained("quoted-history");
        if (Says(@"\b(?:i (?:couldn't|can't|cannot|didn't|was unable to) (?:verify|confirm|complete|access|retrieve)|i (?:still )?need (?:a|the|more|your) (?:room|time|details|information))\b"))
            return Review("unresolved-answer");
        // A statement can presuppose a change the speaker never described.
        if (Asked(@"\b(?:couldn't|didn't|wasn't|never)\b")
            && !Asked(@"\b(?:now|ready|decided|changed my mind)\b")
            && Says(@"\byou(?:'re| are) (?:now |finally )?ready (?:now|to)\b"))
            return Review("possible-assumption");
        if (Asked(@"^what (?:can|could|would|does)\b[^?]*\b(?:buy|afford)\b")
            && Says(@"\b(?:won't|can't|cannot|couldn't|wouldn't) (?:even )?(?:buy|afford)\b")
            && !Says(@"\b(?:can|could|would|will|enough to) (?:still )?(?:buy|get|afford)\b"))
            return Review("unresolved-question");
        if (!Question && !Limitation) return Result("no-signal", "no-wording-signal");
        if (Request.Length == 0 || Request == "[withheld for privacy]") return Review("missing-request");
        if (Called("ha_locate_tracker") && Asked(@"\b(?:where|locat\w*|find|tracker)\b")
            && !Asked(@"\b(?:when|how long|time)\b") && Says(@"\blast (?:known|seen) (?:area|location) (?:was|is)\b")
            && !Says(@"\b(?:area|location) (?:is |was )?(?:unavailable|unknown)\b")
            && Says(@"\b(?:update time|timestamp|time of (?:the |that |its )?(?:last )?update) (?:is |was )?unavailable\b"))
            return Explained("location-without-timestamp");

        if (Asked(@"^(?:please )?(?:stop|wait|hold on|pause|cancel|never mind)\b")) return Review("interruption");
        if (DeviceReplyPolicy.Outcome(Row.Response!, Request) != "succeeded") return Review("outcome-disagreement");
        if (Says(@"\b(?:which (?:one|device|room)|what (?:time|date|number)|could you (?:please )?(?:clarify|specify|repeat)|did you mean|do you (?:remember|have) (?:any )?(?:other |more )?details)\b"))
            return Review("missing-detail");

        var CommandRequested = Asked(@"(?:^|[.!?,]\s+|\b(?:please|can you|could you|would you|jarvis|assister)\s+)" + Command + @"\b");
        if (Device && !CommandRequested && !Limitation && (Called("ha_search") || Called("ha_get_state"))
            && Asked(@"^(?:how|what|is|are|which)\b") && Says(@"\b(?:is|are) (?:currently )?(?:on|off|(?:set to |at )?\d+)\b")
            && Says(@"[.!]\s+would you like\b"))
            return Explained("state-then-offer");
        if ((CommandRequested || Device) && Row.Controls.Length == 0) return Review("unresolved-task");
        if (Says(@"\b(?:i'm not aware|i don't know|i couldn't|i could not|i cannot|i'm unable|i didn't find|no access)\b"))
            return Review("unresolved-answer");
        if (Limitation && Asked(@"\brecipe\b") && Says(@"\b(?:ingredients|instructions|simmer|preheat)\b")
            && Says(@"\b(?:here's|here is|try this)\b")) return Explained("answer-supplied");
        if (Asked(@"^(?:(?:hi|hello|hey|good (?:morning|evening))(?:[ ,!]+[\p{L}\p{N}'-]+)?|assister|jarvis)[ .!?]*$")
            && Says(@"^(?:hi|hello|hey|i'm here)\b") && !Limitation)
            return Explained("greeting");
        if (Says(@"\b(?:what made you (?:ready|decide|change|start|stop|choose)|when did you decide|why did you decide)\b")
            && Asked(@"\b(?:couldn't|didn't|wasn't|never)\b"))
            return Review("possible-assumption");
        if (Says(@"\b(?:i'm (?:assister|(?:just )?here to help)|that's (?:jarvis|assister))\b")
            && Says(@"\b(?:what can i do for you|what's going on|how can i help)\?") && !Asked(@"\b(?:can you|could you|would you|please)\b"))
            return Explained("introduction");
        // "You know what?" inside a story is different from a new question.
        if (Asked(@"(?:^|[.!?,]\s+)(?:who|what|when|where|how|why|do you know|can you|could you)\b")
            && (Limitation || Says(@"\b(?:sounds like|looks like|might be|would you like me to)\b")))
            return Review("unresolved-question");
        if (Says(@"\bi (?:don't|do not) (?:have|experience|feel) (?:human )?(?:feelings|emotions)\b")
            && !Asked(@"\b(?:tell me|give me|explain|please)\b"))
            return Explained("capability-boundary");
        if (Limitation && !Says(@"\bi (?:don't have (?:a body|a boss)|can't (?:see|accept|store))\b")
            && !Says(@"\b(?:sounds like|that sounds)\b")) return Review("possible-refusal");
        if (Question && !Limitation && Says(@"[.!]\s+(?:would you like|want (?:any|more|another|to hear)|do you have a favorite|why do you ask)\b"))
            return Explained("optional-follow-up");
        if (!Asked(@"^(?:please|who|where|when|how|why|what|can|could|would|tell me|give me)\b")
            && (Limitation || Says(@"^(?:(?:it |that )?sounds like|that (?:sounds|makes|is)|that's|i(?:'m| am) |i (?:hear|appreciate)|no worries|no need to apologize|hey|okay)\b")))
            return Explained("conversation");
        return Review("uncertain-wording");
    }
}
