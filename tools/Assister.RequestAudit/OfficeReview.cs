using System.Text.RegularExpressions;
using Assister.Contracts;
using Assister.Voice;

// Replay only the transcript decisions inside a valid Office listening grant.
// Supply the verified text before wake removal, and the previous *spoken* reply
// for a continuation. A transcript alone cannot prove echo, timing or audibility.
internal static class OfficeReview
{
    internal sealed record Result(bool Admitted, bool Dropped, string Decision,
        string? RoutedText, string? ControllerText, string? Rewrite, LiveHistoryQuery? History,
        bool NewConversation);

    internal static Result Review(string Text, LiveHistorySettings? Settings = null, LiveFollowUp? Previous = null,
        string Area = "office", bool Overlapping = false, DateTimeOffset? At = null, bool PreviouslyAccepted = true)
    {
        Result Local(string Reason) => new(false, PreviouslyAccepted, Reason, null, null, null, null, false);

        // LiveVoiceSession.InterpretAsync handles wake-only turns and local controls
        // without submitting another request, even when an earlier answer is playing.
        var WithoutWake = LiveSessionRules.WithoutWake(Text);
        var Addressed = WithoutWake != Text.Trim();
        if (Addressed && WithoutWake.Length == 0) return Local("wake-only");
        var FollowUp = Addressed || Previous?.Kind == ReplyKind.Clarification ? null :
            LiveHistoryQuery.FollowUp(Previous?.Question, Text);
        var (Intent, Routed) = LiveSessionRules.AssistantIntent(FollowUp ?? Text, FollowUp == null && Overlapping);
        if (Intent == LiveIntent.Ignore) return Local("noise-acknowledgment-or-overlap");
        if (Intent is not (LiveIntent.Request or LiveIntent.Correct)) return Local("session-control");

        var Decision = Previous == null ? "initial-request" : Addressed ? "repeated-wake" :
            FollowUp != null ? "history-comparison" : Previous.Relevant(Routed);
        if (Decision == null) return Local("unrelated");

        // LiveAssistantCoordinator.ProcessCoreAsync adds the history document
        // separately. Preserve that distinction even when the message is unchanged.
        var Changes = new List<string>();
        if (Addressed) Changes.Add("wake-removal");
        if (FollowUp != null) Changes.Add("history-comparison");
        var Controller = Routed;
        LiveHistoryQuery? History = null;
        if (Settings != null)
        {
            History = LiveHistoryQuery.Parse(Routed, Settings.Zone, At ?? DateTimeOffset.UtcNow)?.WithSensors(Settings, Area);
            if (History != null) Changes.Add("history-metadata");
            if (Settings.CurrentTemperature(new UserRequest(Routed, Area: Area)) is { } Read &&
                Regex.IsMatch(Read.Sensor, @"^sensor\.[a-z0-9_]+$"))
            {
                Controller = $"What is the state of {Read.Sensor}?";
                Changes.Add("temperature-sensor");
            }
        }
        return new(true, false, Decision, Routed, Controller, Changes.Count == 0 ? null : string.Join("+", Changes),
            History, Previous == null || Addressed);
    }
}
