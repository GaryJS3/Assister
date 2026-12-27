using Assister.Diagnostics;
using System.Diagnostics;
using Assister.Contracts;
using Assister.Intents;
using Assister.Modules.HomeAssistant;
using Assister.Llm;
using Assister.Modules.Timers;
using Assister.Tools;

namespace Assister.Voice;

public sealed class RequestCoordinator(IIntentEngine Classifier, IEntityResolver Resolver, DirectIntentHandler Handler,
    HomeAssistantStateCache Cache, ILogger<RequestCoordinator> Logger, ToolLoop? LanguageModel = null, TimerIntentHandler? Timers = null, RunStore? Diagnostics = null,
    IConfiguration? Configuration = null, IntegrationActionDispatcher? Actions = null, Assister.Satellites.SatelliteManager? Satellites = null,
    DeviceNameRecovery? NameRecovery = null, Assister.Modules.Reminders.ReminderIntentHandler? Reminders = null,
    Assister.Satellites.AnnouncementHandler? Announcements = null,
    Assister.Interactions.RichNotificationBridge? Rich = null, Assister.Modules.Briefings.DailyBriefing? Briefing = null) : IRequestCoordinator
{
    internal const string InvalidModelReply = "The language model returned an invalid or incomplete response. Please try again.";
    internal const string ModelUnavailable = "The language model is unavailable. You can still use supported direct device commands.";

    public Task<RequestResult> ProcessAsync(UserRequest Request, CancellationToken CancellationToken) => ProcessWithHistoryAsync(Request, [], CancellationToken);

    public async Task<RequestResult> ProcessWithHistoryAsync(UserRequest Request, IReadOnlyList<LlmMessage> History, CancellationToken CancellationToken,
        Func<string, CancellationToken, Task>? OnText = null, DeviceConversationContext? DeviceContext = null)
    {
        using var Run = RunTracing.EnsureRun(Diagnostics, "text", Request.SatelliteId, Request.Area, Request.ConversationId, Request.Message);
        var TraceId = RunTracing.RunId;
        var Clock = Stopwatch.StartNew();
        using var Scope = Logger.BeginScope(new Dictionary<string, object> { ["RunId"] = TraceId, ["SatelliteId"] = Request.SatelliteId });
        EntityResolutionResult? Resolution = null;
        DeviceContext?.Expire();
        var PreviousLevel = DeviceContext is { CanCorrectLevel: true } ? DeviceContext.RecentControl() : null;
        var PhonePrompt = DeviceContext?.Phone;
        var DevicePrompt = DeviceContext?.TakeDevicePrompt();
        var PreviousRejection = DeviceContext?.LastControlRejection;
        var TimerChoices = DeviceContext?.TimerChoices;
        var ReminderTime = DeviceContext?.ReminderTime;
        if (DeviceContext is not null)
        {
            // Only the next turn can select a displayed timer or supply a missing period.
            DeviceContext.TimerChoices = null;
            DeviceContext.ReminderTime = null;
            DeviceContext.LastControlRejection = null;
        }
        RequestResult Result(string Text, string Outcome, string HandledBy = "direct-intent", LocatorPhone? Phone = null)
        {
            if (DeviceContext != null && Phone != null)
            {
                DeviceContext.Phone = new([Phone.EntityId], false);
                DeviceContext.UpdatedAt = DateTimeOffset.UtcNow;
            }
            // A partial tool sequence can leave a receipt even though the turn failed.
            if (DeviceContext is not null && Outcome != "succeeded") { DeviceContext.CanCorrectLevel = false; }
            var Spoken = VoiceFormatter.Format(Text);
            using (var Step = RunTracing.Start("ResponseFormatting", "Response formatting", "Normalize the exact text that will be supplied to speech synthesis."))
            {
                Step.Input(new { rawResponse = Text });
                Step.Output(new { spokenResponse = Spoken });
                Step.Complete();
            }
            RunTracing.Response(Text, Spoken, Outcome, HandledBy, Request.ConversationId);
            Logger.LogInformation("Request completed: {Outcome}, {DurationMilliseconds} ms.", Outcome, Clock.Elapsed.TotalMilliseconds);
            return new(Text, Request.ConversationId, HandledBy, TraceId, Outcome,
                Resolution?.Entities.Select(Entity => Entity.EntityId).ToArray() ?? [], Resolution?.Confidence, Clock.Elapsed.TotalMilliseconds, Spoken)
                { RingCommand = Phone?.RingCommand };
        }

        if (string.IsNullOrWhiteSpace(Request.Message) || Request.Message.Length > 1000 || string.IsNullOrWhiteSpace(Request.SatelliteId)
            || Request.SatelliteId.Length > 128 || Request.Area?.Length > 128 || !RequestInputLimits.ValidDocuments(Request))
        {
            return Result("Please send a message of 1 to 1000 characters and a valid satellite identifier.", "invalid-request", "validation");
        }

        if (System.Text.RegularExpressions.Regex.IsMatch(LanguageParser.Normalize(Request.Message),
            @"^(?:what (?:types|kinds|levels) of notifications (?:can we send|are (?:there|available))|what notification (?:types|levels) (?:are available|do you support))$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
            return Result(Assister.Satellites.AnnouncementLevels.Capabilities, "succeeded", "capabilities");

        if (Satellites is not null && Rich?.Owner(Request.SatelliteId) is not null
            && Assister.Satellites.AnnouncementLevels.IsGlobalAcknowledgement(Request.Message))
        {
            var Count = await Satellites.AcknowledgePendingAsync(CancellationToken);
            return Result(Count > 0 ? "Acknowledged pending satellite alerts." : "There are no pending satellite alerts to acknowledge.",
                "succeeded", "satellite-acknowledgement");
        }
        if (Satellites is not null && await Satellites.AcknowledgeAsync(Request.SatelliteId, Request.Message, CancellationToken))
            return Result("Acknowledged.", "succeeded", "satellite-acknowledgement");
        if (Assister.Satellites.AlertDismissal.IsExplicitDismissal(Request.Message))
            return Result("I couldn't match that to a single ringing alert.", "unavailable", "satellite-acknowledgement");
        // A pause or polite decline should not repeat work or prompt the
        // speaker to continue. Leave scheduled tasks alone.
        if (System.Text.RegularExpressions.Regex.IsMatch(LiveSessionRules.Normalize(Request.Message),
            @"^no (?:thank you|thanks)(?: jarvis)?(?: i appreciate it(?: though)?)?$" +
            @"|^(?:please )?(?:wait|hold on)(?: a (?:moment|second))?(?: please)?$",
            System.Text.RegularExpressions.RegexOptions.NonBacktracking))
        {
            if (DeviceContext != null) DeviceContext.Announcement = null;
            return Result("Okay.", "succeeded", "acknowledgement");
        }
        var Stop = StopCommands.IsStop(Request.Message, out var Retracted);
        if (Retracted || System.Text.RegularExpressions.Regex.IsMatch(IntentClassifier.Normalize(Request.Message),
            @"^(?:set|turn|switch|adjust|change|cancel|schedule|create|remind)\b.+\?\s+(?:no|never mind|nevermind|don't|do not)$",
            System.Text.RegularExpressions.RegexOptions.NonBacktracking))
        {
            if (DeviceContext != null) DeviceContext.Announcement = null;
            return Result("Okay. I didn't make that change.", "cancelled", "clarification");
        }
        if (Stop)
        {
            var Stopped = Satellites is not null && await Satellites.StopAsync(Request.SatelliteId, CancellationToken);
            return Result(Stopped ? "Stopped." : "There is no connected satellite to stop.", Stopped ? "succeeded" : "unavailable", "satellite-stop");
        }
        if (Announcements is not null && await Announcements.TryHandleResultAsync(Request, DeviceContext, CancellationToken) is { } Announcement)
            return Result(Announcement.Response, Announcement.Outcome, "satellite-announcement");
        if (System.Text.RegularExpressions.Regex.IsMatch(Request.Message.Trim(), @"^(?:please )?snooze\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100)))
        {
            if (!Assister.Satellites.SnoozeCommand.TryParse(Request.Message, out var Duration, out var Target))
                return Result("Give a snooze duration between one second and 24 hours.", "invalid-request", "satellite-snooze");
            var Snoozed = Satellites != null && await Satellites.SnoozeAsync(Request.SatelliteId, Duration, CancellationToken, Target);
            return Snoozed
                ? Result("Snoozed the alert.", "succeeded", "satellite-snooze")
                : Result("I could not find a unique ringing alert to snooze.", "unavailable", "satellite-snooze");
        }
        if (Reminders is not null && await Reminders.TryHandleResultAsync(Request, DeviceContext, CancellationToken,
            AllowModelFallback: LanguageModel is not null, Previous: ReminderTime) is { } ReminderResponse)
            return Result(ReminderResponse.Response, ReminderResponse.Outcome, "reminder");
        if (Timers is not null && await Timers.TryHandleResultAsync(Request, DeviceContext, CancellationToken, TimerChoices) is { } TimerResponse)
            return Result(TimerResponse.Response, TimerResponse.Outcome, "timer");
        if (Briefing != null && await Briefing.TryHandleAsync(Request, DateTimeOffset.UtcNow, CancellationToken) is { } Home)
            return Result(Home.Response, Home.Outcome, "household");
        if (RoomLightInventory.TryRead(Request.Message, Cache, DeviceContext, DevicePrompt) is { } Inventory)
        {
            Resolution = Inventory.Resolution;
            return Result(Inventory.Response, Inventory.Outcome);
        }
        var VolumeCommand = System.Text.RegularExpressions.Regex.Match(LanguageParser.Normalize(Request.Message),
            @"^(?:(?:set|turn|change) (?:the )?)?volume(?: (?:to|at))? (?<level>-?\d{1,3})(?<percent>\s*(?:percent|%))?$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        if (VolumeCommand.Success)
        {
            var Level = int.Parse(VolumeCommand.Groups["level"].Value, System.Globalization.CultureInfo.InvariantCulture);
            // Bare levels follow the familiar 0–10 voice-device scale; explicit percentages use 0–100.
            var Maximum = VolumeCommand.Groups["percent"].Length > 0 ? 100 : 10;
            if (Level < 0 || Level > Maximum) { return Result($"Volume must be between 0 and {Maximum}.", "invalid-request", "satellite-volume"); }
            if (Satellites is null || !Satellites.TryGet(Request.SatelliteId, out var Connection))
                return Result("There is no connected speaker to adjust.", "unavailable", "satellite-volume");
            if (!Satellites.State(Request.SatelliteId).Capabilities.VolumeControl)
                return Result("Voice volume control is unavailable on this speaker. Use its volume buttons or settings.", "unsupported", "satellite-volume");
            try
            {
                await Connection!.SendEventAsync(new("set-volume", (Level / (double)Maximum).ToString(System.Globalization.CultureInfo.InvariantCulture)), CancellationToken);
            }
            catch (Exception Error) when (Error is IOException or HttpRequestException or InvalidOperationException
                || Error is OperationCanceledException && !CancellationToken.IsCancellationRequested)
            { return Result("I could not confirm the volume command was sent. Please check the speaker.", "failed", "satellite-volume"); }
            return Result("Volume command sent.", "succeeded", "satellite-volume");
        }
        if (PreviousRejection is not null && LanguageParser.Normalize(Request.Message) is
            "why" or "why not" or "why was it not authorized" or "why wasn't it authorized" or "why was that not authorized")
            return Result(PreviousRejection, "succeeded", "action-receipt");

        if (DevicePrompt is { Pending: not null } or { AwaitingAction: true } or { AwaitingStateQuery: true }
            && LanguageParser.Normalize(Request.Message) is "no" or "neither")
            return Result("Okay. I didn't change anything.", "succeeded", "clarification");
        if (DevicePrompt?.Pending != null && System.Text.RegularExpressions.Regex.IsMatch(LiveSessionRules.Normalize(Request.Message),
            @"^no (?:the )?(?:[\p{L}\p{N}]+ ){0,5}(?:lights?|lamps?|fans?|switch(?:es)?)$",
            System.Text.RegularExpressions.RegexOptions.NonBacktracking))
            return Result("I didn't change anything. Which device and action did you mean?", "ambiguous", "clarification");
        if (DevicePrompt is { Pending: null, AwaitingAction: false, AwaitingStateQuery: false } &&
            DeviceContext?.RecentControl() is { } Completed && DevicePrompt.UpdatedAt == Completed.CompletedAt &&
            LanguageParser.Normalize(Request.Message) is "yes" or "yes please")
            return Result("That change was already confirmed. I didn't send it again.", "succeeded", "action-receipt");
        var Correction = PreviousLevel is null ? null : LevelCorrection(Request.Message, PreviousLevel);
        var (Revision, RevisionFailure) = RevisedBrightness(Request.Message);
        if (RevisionFailure != null)
        {
            return RevisionFailure == "invalid-request"
                ? Result("Brightness must be between 0 and 100 percent.", RevisionFailure)
                : Result("Which lights and final brightness did you mean? Please repeat the full command.", RevisionFailure, "clarification");
        }
        if (Revision == null && Correction == null && DeviceFollowUp.UnclearLevel(Request.Message) is { } LevelQuestion)
            return Result(LevelQuestion, "ambiguous", "clarification");
        var PhoneReply = Request.Documents is not { Count: > 0 } ? PhonePrompt?.FollowUp(Request.Message, Cache.Snapshot()) : null;
        var ClassifierText = Revision ?? Correction ?? (PhoneReply?.Kind switch
        {
            DirectIntentKind.RingPhone => "ring " + PhoneReply.Target,
            DirectIntentKind.QueryTracker => "find " + PhoneReply.Target,
            _ => Request.Message
        });
        var FollowUp = Correction == null && Revision == null
            ? DeviceFollowUp.Bind(Request.Message, DevicePrompt, DeviceContext?.RecentControl(), Cache) : null;
        if (FollowUp != null)
        {
            if (Cache.Snapshot().IsStale) return Result("Home Assistant is unavailable. Please try again when it reconnects.", "unavailable");
            if (FollowUp.Targets.Length is 0 or > 8 || DeviceContext == null)
                return Result("Please name the devices and the action you want.", "ambiguous", "clarification");
            if (FollowUp.Command == null)
            {
                DeviceContext.References = FollowUp.Targets.Select(Entity => new DeviceReference(Entity.EntityId, Entity.Name)).ToArray();
                DeviceContext.SelectedLightRoom = FollowUp.Room;
                DeviceContext.AwaitingAction = true;
                DeviceContext.UpdatedAt = DateTimeOffset.UtcNow;
                return Result("What would you like me to do with " + string.Join(" and ", FollowUp.Targets.Select(Item => Item.Name)) + "?",
                    "ambiguous", "clarification");
            }
        }
        if (FollowUp == null && DevicePrompt?.AwaitingStateQuery != true && DeviceFollowUp.NamesDeviceOnly(Request.Message))
            return Result("What would you like me to do with that device? Please include its name in your request.", "ambiguous", "clarification");
        var CurrentControl = FollowUp?.Command ?? ControlRequest.Parse(ClassifierText, Revision == null ? DevicePrompt : null);
        if (CurrentControl is null && LanguageParser.Normalize(Request.Message).Replace('’', '\'') is
            "what is it set to now" or "what's it set to now" or "what is it set to" or "what's it set to")
        {
            if (DevicePrompt is not { Pending: null, References: [var Device] })
                return Result("Which device would you like me to check?", "ambiguous", "clarification");
            ClassifierText = "what is the state of " + Device.EntityId;
        }
        if (CurrentControl is null && DevicePrompt is { AwaitingStateQuery: true })
        {
            var Candidates = Cache.Snapshot().Entities.Where(Entity => DevicePrompt.References.Any(Reference => Reference.EntityId == Entity.EntityId)).ToArray();
            var Selected = HomeAssistantEntitySearch.Find(Candidates, Request.Message);
            if (Selected.Length == 1) ClassifierText = "what is the state of " + Selected[0].EntityId;
        }
        if (CurrentControl is null && (DeviceReplyPolicy.AsksAboutLastAction(Request.Message)
            || DeviceContext?.LastAttempted != null && System.Text.RegularExpressions.Regex.IsMatch(
                LanguageParser.Normalize(Request.Message), @"^(?:did you|have you) (?:turn|switch|set|dim|change)\b.*\b(?:them|it|those|these|both)\b")))
        {
            if (DeviceContext?.LastAttempted?.Outcome == "rejected")
                return Result(PreviousRejection ?? "The last device command was blocked.", "failed", "action-receipt");
            return DeviceContext?.DescribeLastAction() is { } Confirmation
                ? Result(Confirmation, "succeeded", "action-receipt")
                : Result("I couldn't confirm the last device change. Please check the device before trying again.", "failed", "action-receipt");
        }
        if (DeviceContext != null && CurrentControl is null && ControlRequest.IsSelection(Request.Message)
            && (DevicePrompt != null || LanguageParser.Noun(Request.Message).StartsWith("both", StringComparison.Ordinal)))
        {
            var Both = LanguageParser.Noun(Request.Message).StartsWith("both", StringComparison.Ordinal);
            if (DevicePrompt == null || Both && DevicePrompt.References.Length != 2)
                return Result("Which two devices do you mean?", "ambiguous", "clarification");
            DeviceContext.References = DevicePrompt.References;
            DeviceContext.SelectedLightRoom = DevicePrompt.SelectedLightRoom;
            DeviceContext.UpdatedAt = DevicePrompt.UpdatedAt;
            if (DeviceContext.References.Length > 1 && LanguageParser.Noun(Request.Message) is "it" or "yes" or "that one")
                return Result("Which device do you mean: " + string.Join(" or ", DeviceContext.References.Select(Item => Item.Name)) + "?", "ambiguous", "clarification");
            DeviceContext.AwaitingAction = true;
            if (Both && !DevicePrompt.AwaitingAction && PreviousLevel is { EntityIds.Length: 2 }
                && DeviceContext.References.All(Item => PreviousLevel.EntityIds.Contains(Item.EntityId)))
            {
                var Question = Result($"I set both to {PreviousLevel.BrightnessPercent ?? PreviousLevel.SpeedPercent} percent. What would you like to change?",
                    "ambiguous", "clarification");
                DeviceContext.CanCorrectLevel = true;
                return Question;
            }
            return Result("Do you want " + string.Join(" and ", DeviceContext.References.Select(Item => Item.Name)) + " turned on or off?", "ambiguous", "clarification");
        }
        if (DevicePrompt is { References.Length: > 1 } && CurrentControl is null && LanguageParser.Normalize(Request.Message) is "on" or "off")
        {
            DeviceContext!.References = DevicePrompt.References;
            DeviceContext.SelectedLightRoom = DevicePrompt.SelectedLightRoom;
            DeviceContext.UpdatedAt = DevicePrompt.UpdatedAt;
            return Result("Which devices should I change? Please name them or say both.", "ambiguous", "clarification");
        }
        string[]? SelectedIds = null;
        if (Correction is null && Revision is null && CurrentControl is not null && ControlRequest.IsReference(CurrentControl.Target))
        {
            var Targets = FollowUp?.Targets ?? CurrentControl.Resolve(Cache.Snapshot(), DevicePrompt);
            if (Targets.Length is 0 or > 8) { return Result("Which device do you mean? Please name the devices and the action you want.", "ambiguous", "clarification"); }
            SelectedIds = Targets.Select(Item => Item.EntityId).ToArray();
            var Names = string.Join(" and ", SelectedIds);
            ClassifierText = CurrentControl.Action switch
            {
                "turn_on" => "turn on " + Names,
                "turn_off" => "turn off " + Names,
                "set_fan_speed" => "set " + Names + " to " + CurrentControl.SpeedPercent + " percent",
                _ => "set " + Names + " to " + CurrentControl.Brightness + " percent"
            };
        }
        IntentMatch? Intent;
        IntentDecision Decision;
        using (var Step = RunTracing.Start("Intent classification", "Match supported deterministic commands before selecting a device."))
        {
            Decision = await Classifier.MatchAsync(ClassifierText, CancellationToken);
            Intent = Decision.Match?.Intent;
            if (CurrentControl is null && Intent is { Kind: DirectIntentKind.TurnOn or DirectIntentKind.TurnOff or DirectIntentKind.SetBrightness or DirectIntentKind.SetFanSpeed })
                CurrentControl = new(Intent.Kind == DirectIntentKind.TurnOn ? "turn_on" : Intent.Kind == DirectIntentKind.TurnOff ? "turn_off" : Intent.Kind == DirectIntentKind.SetFanSpeed ? "set_fan_speed" : "set_brightness",
                    Intent.Target, Intent.BrightnessPercent, Intent.ExplicitArea, Intent.SpeedPercent);
            Step.Input(new { originalInput = Request.Message, classifierInput = ClassifierText, normalizedInput = IntentClassifier.Normalize(ClassifierText) });
            Step.Output(new { matched = Decision.Status == "matched", rule = Decision.Match?.Definition.BuiltIn == true && Intent is not null ? Intent.MatchedRule : Decision.Match?.Definition.Id, intent = Intent?.Kind.ToString(),
                Intent?.Target, Intent?.BrightnessPercent, Intent?.SpeedPercent, Intent?.ExplicitArea, reason = Decision.Reason }, false);
            Step.Metadata(new { ruleId = Decision.Match?.Definition.Id, actionId = Decision.Match?.Definition.ActionId, integrationId = Decision.Match?.Definition.ActionId.Split('.')[0],
                pattern = Decision.Match?.Pattern, candidates = Decision.Candidates.Select(Item => Item.Definition.Id), Decision.Reason });
            Step.Complete(Decision.Status);
        }
        if (Decision.Match is not null) { await VoiceFeedback.EmitAsync("intent-match", CancellationToken); }
        if (Decision.Status is "ambiguous" or "invalid-request") { return Result(Decision.Reason, Decision.Status); }
        if (PhoneReply != null && (Intent != PhoneReply || Decision.Match?.Definition.Id != IntentCatalog.NativeId(PhoneReply.Kind)))
            return Result("Please repeat the full command with the phone's name.", "ambiguous", "clarification");
        if (SelectedIds != null && (Intent == null || Decision.Match?.Definition.Id != IntentCatalog.NativeId(Intent.Kind)
            || !DeviceFollowUp.MatchesCommand(Intent, CurrentControl!, SelectedIds)))
            return Result("Please repeat the full command with the device names.", "ambiguous", "clarification");
        if (Revision != null && (Decision.Match?.Definition.Id != IntentCatalog.NativeId(DirectIntentKind.SetBrightness)
            || Intent is not { Kind: DirectIntentKind.SetBrightness } || CurrentControl is not { Action: "set_brightness" }
            || Intent.BrightnessPercent != CurrentControl.Brightness || Intent.Target != CurrentControl.Target
            || Intent.ExplicitArea != CurrentControl.Area))
            return Result("Please repeat the full command with the lights and final brightness.", "ambiguous", "clarification");
        if (Correction is not null && Intent?.Kind != (PreviousLevel!.Action == "set_brightness"
            ? DirectIntentKind.SetBrightness : DirectIntentKind.SetFanSpeed))
            return Result("Please name the device and setting you want to change.", "ambiguous", "clarification");
        if (Decision.Match is { } Registered && Actions is not null && !Actions.CanExecute(Registered.Definition.ActionId))
        {
            return Result("This integration does not have an available action executor.", "unavailable");
        }
        if (Decision.Match is { Intent: null } Simple)
        {
            var Response = Actions is null ? new IntentResult("", "succeeded") : await Actions.ExecuteAsync(Simple, null, CancellationToken);
            return Result(Response.Outcome == "succeeded" ? IntentResponses.Render(Simple, Response.Response, Configuration ?? new ConfigurationBuilder().Build()) : Response.Response, Response.Outcome);
        }
        if (Intent is null)
        {
            if (CurrentControl is null && Request.Documents is not { Count: > 0 }
                && ConversationClarification.TrackerTarget(Request.Message, History.LastOrDefault(Item => Item.Role == "user")?.Content) is { } Target)
            {
                var TrackerSnapshot = Cache.Snapshot();
                if (Target.Length == 0) return Result("Which item would you like me to locate?", "ambiguous", "clarification");
                if (TrackerSnapshot.IsStale) return Result("Home Assistant is unavailable.", "unavailable");
                var Matches = BermudaTracker.Find(TrackerSnapshot, Target);
                if (Matches.Length != 1) return Result("Which tracked item would you like me to locate?", "ambiguous", "clarification");
                Resolution = new(Matches, 1, []);
                var Location = BermudaTracker.Read(TrackerSnapshot, Matches[0]);
                return Result(Location.Response, "succeeded", Phone: Location.Phone);
            }
            if (CurrentControl is null && DeviceContext?.RecentControl() is { } Receipt
                && AdjustmentClarification(Request.Message, History, Receipt) is { } Question)
            {
                using (var Step = RunTracing.Start("Clarification", "Unclear device adjustment",
                    "A percentage correction had no recognized control. Suggest the last confirmed target without executing anything."))
                {
                    Step.Output(new { question = Question });
                    Step.Complete("ambiguous");
                }
                return Result(Question, "ambiguous", "clarification");
            }
            if (CurrentControl == null && Request.Documents is not { Count: > 0 }
                && ConversationClarification.TryAnswer(Request.Message, History.Count != 0) is { } Reply)
                return Result(Reply.Response, Reply.Outcome, Reply.Outcome == "ambiguous" ? "clarification" : "identity");
            if (LanguageModel is null) { return Result("I cannot handle that request yet.", "unmatched", "unhandled"); }
            try
            {
                var (Response, Outcome) = await LanguageModel.RespondWithOutcomeAsync(Request, History, CancellationToken, TraceId, OnText, DeviceContext);
                if (LanguageParser.Normalize(Response).Replace('’', '\'') is "i'm sorry, but i can't help with that" or "i can't help with that")
                {
                    using (var Step = RunTracing.Start("ResponseValidation", "Generic refusal",
                        "The model returned a generic refusal without explaining the problem or asking a question."))
                        Step.Complete("unmatched");
                    return Result(Response, "unmatched", "language-model");
                }
                return Result(Response, Outcome, Outcome == "ambiguous" ? "clarification" : "language-model");
            }
            catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested) { throw; }
            catch (ControlNotConfirmedException Error)
            {
                if (DeviceContext is not null && Error.Rejected)
                {
                    DeviceContext.LastControlRejection = Error.Response;
                    DeviceContext.CanCorrectLevel = false;
                    DeviceContext.LastAttempted = new(CurrentControl?.Action ?? "unknown", [], "rejected", DateTimeOffset.UtcNow);
                }
                return Result(Error.Response ?? "I could not confirm the command completed. Please check the device or use its full name.", "failed", "language-model");
            }
            catch (HomeAssistantConfirmationException)
            {
                if (DeviceContext?.LastAttempted is { } Attempt) DeviceContext.LastAttempted = Attempt with { Outcome = "accepted-unconfirmed" };
                return Result("Home Assistant accepted the command, but I could not confirm the final device state. Please check the device before trying again.", "accepted-unconfirmed", "language-model");
            }
            catch (DeviceClarificationRequiredException Error)
            {
                return Result(Error.Message, "ambiguous", "clarification");
            }
            catch (DeviceSearchFailedException)
            {
                return Result("I couldn't complete the device search. That does not mean the devices are missing. Please try again.", "unavailable", "language-model");
            }
            catch (Exception Error) when (Error is HttpRequestException or OperationCanceledException or InvalidOperationException or System.IO.IOException or System.Text.Json.JsonException)
            {
                using (var Failure = RunTracing.Start("Error", "Language model failure", "LLM routing stopped; supported direct commands remain available."))
                {
                    Failure.Metadata(new { failureCategory = Error.GetType().Name,
                        responseFailure = (Error as Assister.Llm.InvalidLanguageModelResponseException)?.Reason,
                        finishReason = (Error as Assister.Llm.InvalidLanguageModelResponseException)?.FinishReason,
                        streaming = (Error as Assister.Llm.InvalidLanguageModelResponseException)?.Streaming,
                        terminalEventSeen = (Error as Assister.Llm.InvalidLanguageModelResponseException)?.TerminalEventSeen });
                    Failure.Complete("failed");
                }
                Logger.LogWarning("Language model request failed ({FailureType}).", Error.GetType().Name);
                return Result(Error is Assister.Llm.InvalidLanguageModelResponseException
                    ? InvalidModelReply : ModelUnavailable, "unavailable", "language-model");
            }
        }
        if (Intent.Kind == DirectIntentKind.SetBrightness && Intent.BrightnessPercent is not (>= 0 and <= 100))
        {
            return Result("Brightness must be between 0 and 100 percent.", "invalid-request");
        }

        if (Intent.Kind == DirectIntentKind.SetFanSpeed && Intent.SpeedPercent is not (>= 0 and <= 100))
        { return Result("Fan speed must be between 0 and 100 percent.", "invalid-request"); }

        var Snapshot = Cache.Snapshot();
        if (Snapshot.IsStale) { return Result("Home Assistant is unavailable. Please try again when it reconnects.", "unavailable"); }
        using (var Step = RunTracing.Start("Entity resolution", "Resolve the named device against the current Home Assistant cache and requested area."))
        {
            if (SelectedIds != null)
            {
                // These are exact IDs, never names to re-resolve through aliases or name recovery.
                var Targets = Snapshot.Entities.Where(Entity => SelectedIds.Contains(Entity.EntityId)).ToArray();
                if (Targets.Length != SelectedIds.Length)
                    return Result("I couldn't verify every device, so I didn't change them.", "unavailable");
                Resolution = new(Targets, 1, []);
            }
            else if (Correction is not null)
            {
                var Ids = PreviousLevel!.EntityIds;
                var Targets = Snapshot.Entities.Where(Entity => Ids.Contains(Entity.EntityId)).ToArray();
                if (Targets.Length != Ids.Length || Targets.Length is < 1 or > 64 ||
                    Targets.Any(Entity => Entity.IsUnavailable || (Intent.Kind == DirectIntentKind.SetBrightness
                        ? !Entity.SupportsBrightness : !Entity.SupportsFanSpeed)))
                    return Result("I couldn't verify all the previous devices, so I didn't change them.", "failed");
                Resolution = new(Targets, 1, []);
            }
            else { Resolution = Resolver.Resolve(Intent, Request.Area, Snapshot); }
            Step.Input(new { Intent.Target, Intent.ExplicitArea, satelliteArea = Request.Area }, false);
            Step.Metadata(new { Resolution.EffectiveArea, Resolution.RequiredDomain, Resolution.Confidence });
            Step.Output(new { selected = Resolution.Entities.Select(Entity => new { Entity.EntityId, Entity.Name, Entity.AreaName }),
                alternatives = Resolution.Alternatives.Select(Entity => new { Entity.EntityId, Entity.Name, Entity.AreaName }) }, false);
            Step.Complete(Resolution.Entities.Count == 0 ? Resolution.Alternatives.Count > 0 ? "ambiguous" : "not-found" : "resolved");
        }
        if (Intent.Kind == DirectIntentKind.RingPhone && Resolution.Entities.Count == 0)
        {
            if (Resolution.Alternatives.Count > 0)
            {
                if (DeviceContext != null)
                {
                    DeviceContext.Phone = new(Resolution.Alternatives.Select(Item => Item.EntityId).ToArray(), true);
                    DeviceContext.UpdatedAt = DateTimeOffset.UtcNow;
                }
                return Result("Which phone should I ring? " + string.Join(" or ", Resolution.Alternatives.Select(Item => Item.Name)) + "?",
                    "ambiguous", "clarification");
            }
            if (Snapshot.Phones.Any(Phone => Phone.Matches(Intent.Target)) || LocatorPhone.IsGeneric(Intent.Target))
                return Result("The Home Assistant app for that phone is unavailable.", "unavailable");
            if (BermudaTracker.Find(Snapshot, Intent.Target) is [var Tag])
            {
                Resolution = new([Tag], 1, []);
                return Result("I can locate that tracker, but I can't ring it. " + BermudaTracker.Read(Snapshot, Tag).Response, "unsupported");
            }
            return Result("I can only ring a configured phone. Please name the phone.", "unsupported");
        }
        if (Intent.Kind == DirectIntentKind.QueryTracker && Intent.Target == "phone" && Snapshot.Phones.Count > 1)
        {
            if (DeviceContext != null)
            {
                DeviceContext.Phone = new(Snapshot.Phones.Select(Phone => Phone.EntityId).ToArray(), false);
                DeviceContext.UpdatedAt = DateTimeOffset.UtcNow;
            }
            Resolution = null;
            return Result("Which phone should I locate? " + string.Join(" or ", Snapshot.Phones.Select(Phone => Phone.Name)) + "?",
                "ambiguous", "clarification");
        }
        if (Resolution.Entities.Count == 0)
        {
            EntityResolutionResult? Recovered = null;
            if (Resolution.Alternatives.Count == 0 && NameRecovery is not null)
            {
                try { Recovered = await NameRecovery.SuggestAsync(Request, Intent, Snapshot, CancellationToken); }
                catch (DeviceNameRecoveryUnavailableException)
                {
                    return Result("I couldn't check a possible device-name correction. Please repeat the command using the device's name.", "unavailable", "clarification");
                }
            }
            if (Recovered is not null)
            {
                var Entity = Recovered.Entities.Single();
                if (DeviceContext is not null && CurrentControl is not null)
                {
                    DeviceContext.References = [new(Entity.EntityId, Entity.Name)];
                    DeviceContext.Pending = CurrentControl with { Target = Entity.EntityId };
                    DeviceContext.UpdatedAt = DateTimeOffset.UtcNow;
                }
                var Proposed = Intent.Kind switch
                {
                    DirectIntentKind.TurnOn => "turn on " + Entity.Name,
                    DirectIntentKind.TurnOff => "turn off " + Entity.Name,
                    DirectIntentKind.SetBrightness => "set " + Entity.Name + " to " + Intent.BrightnessPercent + " percent brightness",
                    DirectIntentKind.SetFanSpeed => "set " + Entity.Name + " to " + Intent.SpeedPercent + " percent speed",
                    _ => Entity.Name
                };
                return Result("Did you mean " + Proposed + "?" + (DeviceContext is null || CurrentControl is null ? " Please repeat the command using that name." : ""),
                    "ambiguous", "clarification");
            }
            var SpeechArtifact = System.Text.RegularExpressions.Regex.Match(Intent.Target, @"^[a-z],\s+(?<target>.+)$",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            if (Resolution.Alternatives.Count == 0 && SpeechArtifact.Success)
            {
                var Suggested = Resolver.Resolve(Intent with { Target = SpeechArtifact.Groups["target"].Value }, Request.Area, Snapshot);
                if (Suggested.Entities.Count > 0)
                    return Result("Did you mean " + string.Join(" and ", Suggested.Entities.Select(Entity => Entity.Name)) + "? Please repeat the command.", "ambiguous", "clarification");
            }
            if (DeviceContext is not null && Resolution.Alternatives.Count > 0)
            {
                DeviceContext.References = Resolution.Alternatives.Where(Entity => Entity.Domain is "light" or "switch" or "fan")
                    .Take(10).Select(Entity => new DeviceReference(Entity.EntityId, Entity.Name)).ToArray();
                DeviceContext.Pending = CurrentControl;
                if (CurrentControl != null && Resolution.Alternatives.Count == 2 && DeviceContext.References.Length == 2)
                    DeviceContext.OfferedPair = Resolution.Alternatives.Select(Item => Item.EntityId).ToArray();
                DeviceContext.AwaitingStateQuery = Intent.Kind == DirectIntentKind.QueryState;
                DeviceContext.UpdatedAt = DateTimeOffset.UtcNow;
            }
            return Result(Resolution.Alternatives.Count > 0 ? "Which device do you mean: " + string.Join(" or ", Resolution.Alternatives.Select(Entity => Entity.Name)) + "?" : "I could not find that device in the requested area.",
                Resolution.Alternatives.Count > 0 ? "ambiguous" : "not-found");
        }

        try
        {
            IntentResult Response;
            using (var Step = RunTracing.Start("Intent execution", "Execute the resolved intent or answer from cached state."))
            {
                Step.Input(new { action = Intent.Kind.ToString(), entities = Resolution.Entities.Select(Entity => Entity.EntityId), Intent.BrightnessPercent, Intent.SpeedPercent });
                if (DeviceContext is not null && CurrentControl is not null)
                    DeviceContext.LastAttempted = new(CurrentControl.Action, Resolution.Entities.Select(Entity => Entity.EntityId).ToArray(), "unconfirmed", DateTimeOffset.UtcNow, Intent.BrightnessPercent, Intent.SpeedPercent);
                Response = Actions is null ? await Handler.ExecuteAsync(Intent, Resolution, CancellationToken)
                    : await Actions.ExecuteAsync(Decision.Match!, Resolution, CancellationToken);
                if (Response.Outcome == "succeeded" && Briefing != null && Intent.Kind is DirectIntentKind.QueryTemperature or DirectIntentKind.QueryState
                    && Resolution.Entities is [{ IsTemperature: true } Sensor])
                    Response = Response with { Response = await Briefing.TemperatureAsync(Request.SatelliteId, Sensor, Response.Response, CancellationToken) };
                Step.Output(new { Response.Response, Response.Outcome });
                Step.Complete(Response.Outcome);
            }
            if (DeviceContext is not null && Resolution.Entities.All(Entity => Entity.Domain is "light" or "switch" or "fan"))
            {
                DeviceContext.References = Resolution.Entities.Take(10).Select(Entity => new DeviceReference(Entity.EntityId, Entity.Name)).ToArray();
                DeviceContext.UpdatedAt = DateTimeOffset.UtcNow;
                if (Response.Outcome == "succeeded" && CurrentControl is not null)
                    DeviceContext.Confirm(CurrentControl.Action, Resolution.Entities, Intent.BrightnessPercent, Intent.SpeedPercent);
                if (Response.Outcome == "blocked") DeviceContext.LastControlRejection = Response.Response;
                if (CurrentControl is not null && DeviceContext.LastAttempted is { } Attempt)
                    DeviceContext.LastAttempted = Attempt with
                    {
                        Outcome = Response.Outcome switch { "succeeded" => "completed", "blocked" => "rejected", _ => Response.Outcome }
                    };
            }
            return Result(Response.Outcome == "succeeded" && Decision.Match is { } Matched
                ? IntentResponses.Render(Matched, Response.Response, Configuration ?? new ConfigurationBuilder().Build()) : Response.Response,
                Response.Outcome, Phone: Response.Phone);
        }
        catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested) { throw; }
        catch (HomeAssistantConfirmationException)
        {
            if (DeviceContext?.LastAttempted is { } Attempt) DeviceContext.LastAttempted = Attempt with { Outcome = "accepted-unconfirmed" };
            return Result("Home Assistant accepted the command, but I could not confirm the final device state. Please check the device before trying again.", "accepted-unconfirmed");
        }
        catch (Exception Error) when (Error is HttpRequestException or OperationCanceledException or InvalidOperationException or System.Text.Json.JsonException or System.IO.IOException)
        {
            using (var Failure = RunTracing.Start("Error", "Direct action failure", "Device action completion could not be confirmed."))
            {
                Failure.Metadata(new { failureCategory = Error.GetType().Name });
                Failure.Complete("failed");
            }
            Logger.LogWarning("Home Assistant request failed ({FailureType}).", Error.GetType().Name);
            return Result("I could not confirm the command completed. Please check the device before trying again.", "failed");
        }
    }

    // Speech recognition can insert sentence breaks before "I mean". Resolve a
    // single light target before clause-based authorization can grab the old value.
    private static (string? Command, string? Failure) RevisedBrightness(string Message)
    {
        if (!Message.Contains("mean", StringComparison.OrdinalIgnoreCase)) return default;
        var Text = IntentClassifier.Normalize(Message);
        if (!System.Text.RegularExpressions.Regex.IsMatch(Text,
            @"^(?:set|turn) .*\blights?\b.*(?:%|\bpercent\b).*\bi mean\b",
            System.Text.RegularExpressions.RegexOptions.NonBacktracking)) return default;
        var Revision = System.Text.RegularExpressions.Regex.Match(Text,
            @"^(?<command>(?:set|turn) (?<target>(?:[\p{L}\p{N} '’_-]{1,96} )?lights?(?: in [\p{L}\p{N} '’_-]{1,96})?) (?:to|at) )(?<level>[0-9]{1,3}) ?(?:%|percent)" +
            @"(?:[,.?!]? i mean,? (?<level>[0-9]{1,3}) ?(?:%|percent))+$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        if (!Revision.Success || System.Text.RegularExpressions.Regex.IsMatch(Revision.Groups["target"].Value,
            @"\b(?:and|or|then|not|never|if|unless|when|except|instead|don['’]?t|cancel|stop|set|turn|mean|to|at|off|on|fans?|switch(?:es)?)\b",
            System.Text.RegularExpressions.RegexOptions.NonBacktracking)) return (null, "ambiguous");
        var Levels = Revision.Groups["level"];
        if (Levels.Captures.Any(Value => int.Parse(Value.Value, System.Globalization.CultureInfo.InvariantCulture) > 100))
            return (null, "invalid-request");
        return (Revision.Groups["command"].Value + Levels.Value + "%", null);
    }

    private static string? LevelCorrection(string Message, ControlReceipt Receipt)
    {
        var Match = System.Text.RegularExpressions.Regex.Match(LanguageParser.Normalize(Message),
            @"^(?:(?:(?:actually|no),? )?(?:(?:can|could|would) you |please )?(?:set|make|change|adjust|turn) (?<reference>it|them|those|both) (?:to|at) |(?:actually|no|i mean),? )(?<amount>\d{1,3})\s*(?:%|percent)(?: instead| please)?$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        if (!Match.Success || Match.Groups["reference"].Value == "both" && Receipt.EntityIds.Length != 2) return null;
        var Amount = Match.Groups["amount"].Value;
        return Receipt.Action switch
        {
            "set_brightness" => $"set lights to {Amount} percent",
            "set_fan_speed" => $"set fan to {Amount} percent",
            _ => null
        };
    }

    private static string? AdjustmentClarification(string Message, IReadOnlyList<LlmMessage> History, ControlReceipt Receipt)
    {
        var Text = LanguageParser.Normalize(Message);
        var Explain = Text is "why" or "why not" && History.Count >= 2;
        if (Explain) Text = LanguageParser.Normalize(History[^2].Content ?? "");
        var Match = System.Text.RegularExpressions.Regex.Match(Text,
            @"^(?:(?:can|could|would) you |please )?(?:send|set|make|change|adjust|dim|bring) .+? (?:to |at )?(?<amount>100|[0-9]{1,2})\s*(?:%|percent) instead$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        if (!Match.Success) return null;
        var Amount = Match.Groups["amount"].Value;
        var Property = Receipt.Devices.All(Device => Device.SupportsBrightness) ? "brightness"
            : Receipt.Devices.All(Device => Device.SupportsFanSpeed) ? "speed" : null;
        var Names = string.Join(" and ", Receipt.Devices.Select(Device => Device.Name));
        var Question = Property is null || Receipt.Devices.Length > 3
            ? $"Which device and setting did you mean by {Amount} percent?"
            : $"Did you mean to set the {Property} of {Names} to {Amount} percent? Please repeat the command with the device name.";
        if (!Explain) return Question;
        return History[^1].Content == Question
            ? $"I couldn't tell which device you meant, so I didn't change anything. {Question}" : null;
    }
}
