using Assister.Contracts;
using Assister.Diagnostics;
using Assister.Satellites;
using Assister.Voice;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Assister.Tests;

public sealed class LiveVoiceTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(5);
    private const string OfficeKey = "test-private-office-credential-xxxxxxxxxxxx";

    [Theory]
    [InlineData("Turn on the office lights", "Done.", false, 4)]
    [InlineData("What time is it?", "It is noon.", false, 5)]
    [InlineData("Describe a quasar", "A bright galaxy core.", false, 8)]
    [InlineData("Turn on the lights", "Which lights?", true, 15)]
    [InlineData("And yesterday?", "It was warmer.", true, 10)]
    public void LiveWindowsDependOnActualReply(string Question, string Answer, bool Continuing, int Expected)
    {
        var Reply = LiveFollowUp.From(Question, new(Answer, null, "language-model", Guid.NewGuid(), "succeeded", [], null, 0), Continuing);
        Assert.Equal(Expected, Reply.Seconds);
    }

    [Theory]
    [InlineData("Main lights.")]
    [InlineData("Main light.")]
    public void SpokenDeviceChoiceMayUseSingularLight(string Reply)
    {
        var Last = LiveFollowUp.From("Set kitchen light to 15.",
            new("Which device do you mean: Main Lights or Sink Light?", null,
                "direct-intent", Guid.NewGuid(), "ambiguous", [], null, 0), false);
        Assert.Equal("clarification-option", Last.Relevant(Reply));
    }

    [Theory]
    [InlineData("Office White Light.", "clarification-option")]
    [InlineData("Kitchen White Light.", null)]
    [InlineData("Office Blue Light.", null)]
    [InlineData("Office White Light and the TV.", null)]
    public void RoomPrefixMustComeFromTheQuestionAndNameFromTheAnswer(string Reply, string? Expected)
    {
        var Last = LiveFollowUp.From("Set Office Light to 100.",
            new("Which device do you mean: Yellow Light or White Light?", null,
                "direct-intent", Guid.NewGuid(), "ambiguous", [], null, 0), false);
        Assert.Equal(Expected, Last.Relevant(Reply));
    }

    [Theory]
    [InlineData("The white light please.", "clarification-option")]
    [InlineData("Both office lights.", "clarification-option")]
    [InlineData("Yellow.", "clarification-option")]
    [InlineData("The second one.", "clarification-choice")]
    [InlineData("Turn off that light.", "device-reference")]
    [InlineData("Both kitchen lights.", null)]
    [InlineData("Both office lights and the server.", null)]
    public void SpokenChoicesStayBoundToTheOfferedRoom(string Reply, string? Expected)
    {
        var Last = LiveFollowUp.From("Turn on the light",
            new("Which device do you mean: Office Yellow Light or Office White Light?", null,
                "clarification", Guid.NewGuid(), "ambiguous", [], null, 0), false);
        Assert.Equal(Expected, Last.Relevant(Reply));
    }

    [Fact]
    public void AnOptionalQuestionDoesNotAcceptBareDeviceConfirmations()
    {
        var Last = LiveFollowUp.From("What lights are in the kitchen?",
            new("Main Lights and Sink Light are in the kitchen. Would you like me to turn them on?", null,
                "language-model", Guid.NewGuid(), "succeeded", [], null, 0), false);
        Assert.NotEqual(ReplyKind.Clarification, Last.Kind);
        Assert.Null(Last.Relevant("Yes"));
        Assert.Equal("device-reference", Last.Relevant("Turn them on, please."));
    }

    [Theory]
    [InlineData("How many lights are in the office?", "What are they named?")]
    [InlineData("What are they named?", "What are their status?")]
    [InlineData("Which lights do we have in the office?", "Are they on?")]
    public void WakeFreeInventoryFollowUpsRequireAConfirmedLightList(string Question, string FollowUp)
    {
        var Result = new RequestResult("Desk and Floor.", null, "direct-intent", Guid.NewGuid(), "succeeded",
            ["light.desk", "light.floor"], 1, 0);
        var (Intent, Text) = LiveSessionRules.AssistantIntent(FollowUp, false);
        Assert.Equal(LiveIntent.Request, Intent);
        var Last = LiveFollowUp.From(Question, Result, true);
        Assert.Equal("light-inventory", Last.Relevant(Text));
        Assert.Null(Last.Relevant("What are their names and turn them on?"));
        Assert.Null(LiveFollowUp.From("Turn on the lights", Result, false).Relevant(Text));
        Assert.Null(LiveFollowUp.From(Question, Result with { HandledBy = "language-model" }, false).Relevant(Text));
        Assert.Null(LiveFollowUp.From(Question, Result with { EntityIds = [] }, false).Relevant(Text));
        Assert.Null(LiveFollowUp.From(Question, Result with { EntityIds = ["switch.desk"] }, false).Relevant(Text));
        Assert.Null(LiveFollowUp.From(Question, Result with { EntityIds = Enumerable.Range(1, 9).Select(Id => $"light.{Id}").ToArray() }, false).Relevant(Text));
        Assert.Null(LiveFollowUp.From(Question, Result with { Response = "Desk. Other lights in that room are unavailable." }, false).Relevant(Text));
        Assert.Null(LiveFollowUp.From(Question, Result with { Outcome = "unavailable" }, false).Relevant(Text));
    }

    [Theory]
    [InlineData("Can you ring Jo's phone? Or it's lost. Can you help me find it?", "Yes, please help me find it.", "tracker-location")]
    [InlineData("Where are my keys?", "Please locate them again.", "tracker-location")]
    [InlineData("Find my phone.", "Yes, please ring it.", null)]
    [InlineData("Find my phone.", "Find it and turn on the lights.", null)]
    [InlineData("Find my phone and my keys.", "Please locate it.", null)]
    [InlineData("Find my phone. Actually, find my keys.", "Please locate it.", null)]
    [InlineData("Where is it?", "Help me find it.", null)]
    [InlineData("Where is Paris?", "Help me find it.", null)]
    [InlineData("Can you help me?", "Yes, please help me find it.", null)]
    public void WakeFreeTrackerLocationRequiresOneUserNamedTracker(string Question, string Reply, string? Expected)
    {
        var Last = LiveFollowUp.From(Question, new("I couldn't ring Jo's phone.", null, "language-model",
            Guid.NewGuid(), "unavailable", [], null, 0), false);
        var (Intent, Text) = LiveSessionRules.AssistantIntent(Reply, false);
        Assert.Equal(LiveIntent.Request, Intent);
        Assert.Equal(Expected, Last.Relevant(Text));
    }

    [Theory]
    [InlineData("Actually, make them 50%.", true)]
    [InlineData("Can you send the matri to 50% instead?", true)]
    [InlineData("What about the other one?", true)]
    [InlineData("Why was it not authorized?", true)]
    [InlineData("Did you remember to feed the dogs?", false)]
    [InlineData("What are we having for dinner?", false)]
    [InlineData("Turn on the kitchen lights", false)]
    [InlineData("Actually let's go shopping instead", false)]
    public void UnaddressedSpeechMustRelateToThePreviousTurn(string Text, bool Accepted)
    {
        var Previous = new LiveFollowUp("Turn on the office lights", "Done.", ReplyKind.Command, 4, true);
        Assert.Equal(Accepted, Previous.Relevant(Text) != null);
    }

    [Theory]
    [InlineData("Electricity use", "Compare electricity usage today with yesterday", true)]
    [InlineData("Solar generation", "Compare solar generation this week to last week", true)]
    [InlineData("Solar generation", "Compare electricity usage today with yesterday", false)]
    [InlineData("Electricity use", "Compare electricity usage today with last week", false)]
    [InlineData("Electricity use", "Compare electricity usage today with yesterday and turn off the lights", false)]
    public void WakeFreeComparisonsRequireTheSameTopicAndMatchedPeriods(string Topic, string Text, bool Accepted)
    {
        var Previous = new LiveFollowUp("How much yesterday?", Topic + " was 4 kilowatt-hours.", ReplyKind.Fact, 5, false);
        Assert.Equal(Accepted ? "time-comparison" : null, Previous.Relevant(Text));
    }

    [Fact]
    public async Task RepeatedWakeInterruptsPlaybackAndCannotResumeThePreviousConversation()
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var Token = Deadline.Token;
        var Handler = new LocalServer();
        using var Http = new HttpClient(Handler) { BaseAddress = new("http://127.0.0.1:8081/") };
        using var Services = new ServiceCollection().AddSingleton<ILiveAssistantCoordinator>(
            new LiveAssistantCoordinator(Http, NullLogger<LiveAssistantCoordinator>.Instance, Options: new(OfficeKey))).BuildServiceProvider();
        var Endpoint = new Peer { Calendar = true };
        var Asr = new Recognition("Tell me about solar", "Hey Jarvis, turn on the kitchen lights", "Resume", "Stop");
        uint Id = 16;
        var Session = new LiveVoiceSession(Endpoint, Asr, Endpoint, Services.GetRequiredService<IServiceScopeFactory>(),
            "unit", 1, () => ++Id, Limit, 400, NullLogger.Instance, AssistantArea: "office");
        var Running = Session.RunAsync(Token);
        Say(Session, 0);
        await Endpoint.Queued.Task.WaitAsync(Token);
        Say(Session, 19);
        await Endpoint.FollowUps.Reader.ReadAsync(Token);
        Assert.True(Endpoint.Cancelled);
        var Receipt = await Handler.Playback.Reader.ReadAsync(Token);
        Assert.Equal(new LivePlaybackConfirmation(Handler.Id, Handler.Runs[1], "echomuse-unit"), Receipt);
        Assert.False(Handler.Playback.Reader.TryRead(out _));
        Assert.Equal("turn on the kitchen lights", Handler.Calls[1].Message);
        Assert.True(Handler.Calls[1].NewConversation);
        Assert.Null(Handler.Calls[1].ConversationId);
        Say(Session, 38);
        await Task.Delay(200, Token);
        Say(Session, 57);
        await Running;
        Assert.Equal(18u, Id);
    }

    [Fact]
    public async Task SpokenClarificationOptionSurvivesEchoFilteringAfterPlayback()
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var Token = Deadline.Token;
        var Handler = new LocalServer { FirstAnswer = "Did you mean Yellow Light or White Light?" };
        using var Http = new HttpClient(Handler) { BaseAddress = new("http://127.0.0.1:8081/") };
        using var Services = new ServiceCollection().AddSingleton<ILiveAssistantCoordinator>(
            new LiveAssistantCoordinator(Http, NullLogger<LiveAssistantCoordinator>.Instance)).BuildServiceProvider();
        var Endpoint = new Peer();
        var Asr = new Recognition("Turn on the light", "Yellow Light", "Thank you");
        uint Id = 0;
        var Session = new LiveVoiceSession(Endpoint, Asr, Endpoint, Services.GetRequiredService<IServiceScopeFactory>(),
            "unit", 1, () => ++Id, Limit, 400, NullLogger.Instance, AssistantArea: "office");
        var Running = Session.RunAsync(Token);
        Say(Session, 0);
        Assert.InRange((await Endpoint.FollowUps.Reader.ReadAsync(Token)).TotalSeconds, 14.8, 15);
        await Task.Delay(350, Token);
        Say(Session, 19);
        await Endpoint.FollowUps.Reader.ReadAsync(Token);
        Say(Session, 38);
        await Running;
        Assert.Equal("clarification-option", Handler.Calls[1].VoiceTrace!.Decision);
        Assert.Equal(Handler.Id, Handler.Calls[1].ConversationId);
    }

    [Fact]
    public async Task BackgroundSpeechDoesNotRenewAndRepeatedWakeDiscardsContext()
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        var Token = Deadline.Token;
        var Handler = new LocalServer { Windows = new(Command: 6, Fact: 7) };
        using var Http = new HttpClient(Handler) { BaseAddress = new("http://127.0.0.1:8081/") };
        using var Services = new ServiceCollection().AddSingleton<ILiveAssistantCoordinator>(
            new LiveAssistantCoordinator(Http, NullLogger<LiveAssistantCoordinator>.Instance)).BuildServiceProvider();
        var Endpoint = new Peer();
        var Asr = new Recognition("Turn on the office lights", "Did you feed the dogs?", "Hey Jarvis, what time is it?",
            "Hey Jarvis", "How hot is it?", "Thanks");
        uint Id = 0;
        var Session = new LiveVoiceSession(Endpoint, Asr, Endpoint, Services.GetRequiredService<IServiceScopeFactory>(),
            "unit", 1, () => ++Id, Limit, 400, NullLogger.Instance, AssistantArea: "office");
        var Running = Session.RunAsync(Token);
        Say(Session, 0);
        Assert.InRange((await Endpoint.FollowUps.Reader.ReadAsync(Token)).TotalSeconds, 5.8, 6);
        await Task.Delay(350, Token);
        var Before = Session.Remaining;
        Say(Session, 19);
        await Task.Delay(250, Token);
        Assert.True(Session.Remaining < Before);
        Assert.False(Endpoint.FollowUps.Reader.TryRead(out _));
        Say(Session, 38);
        Assert.InRange((await Endpoint.FollowUps.Reader.ReadAsync(Token)).TotalSeconds, 6.8, 7);
        Say(Session, 57);
        Assert.InRange((await Endpoint.FollowUps.Reader.ReadAsync(Token)).TotalSeconds, 17.8, 18);
        await Task.Delay(350, Token);
        Say(Session, 76);
        await Endpoint.FollowUps.Reader.ReadAsync(Token);
        Say(Session, 95);
        await Running;
        Assert.Equal(3, Handler.Calls.Count);
        Assert.Equal("what time is it?", Handler.Calls[1].Message);
        Assert.Equal("repeated-wake", Handler.Calls[1].VoiceTrace!.Decision);
        var Report = await Handler.Reports.Reader.ReadAsync(Token);
        Assert.Equal(["Command", "unrelated", "repeated-wake"], Report.Events.Select(Item => Item.Reason));
        Assert.True(Report.Events[1].RemainingMs < Report.Events[0].RemainingMs);
        Assert.All(Handler.Calls, Request => { Assert.Null(Request.ConversationId); Assert.True(Request.NewConversation); });
    }

    [Theory]
    [InlineData("Hey Jarvis, was it 72.5 degrees yesterday?", false, LiveIntent.Request, "was it 72.5 degrees yesterday?")]
    [InlineData("And last Tuesday?", false, LiveIntent.Request, "And last Tuesday?")]
    [InlineData("Turn on the lights", true, LiveIntent.Ignore, "")]
    [InlineData("Jarvis, how about tomorrow?", true, LiveIntent.Request, "how about tomorrow?")]
    [InlineData("Never mind", true, LiveIntent.Cancel, "Never mind")]
    [InlineData("No, thank you, Jarvis. I appreciate it, though.", false, LiveIntent.Stop, "")]
    [InlineData("Turn on the lights. Never mind, Jarvis. I'm just frustrated.", false, LiveIntent.Stop, "")]
    [InlineData("Cancel, Jarvis!", true, LiveIntent.Stop, "")]
    [InlineData("Hey Jarvis, where are my keys?", false, LiveIntent.Request, "where are my keys?")]
    [InlineData("How much solar have I collected this week?", false, LiveIntent.Request, "How much solar have I collected this week?")]
    [InlineData("I didn't ask you", false, LiveIntent.Stop, "")]
    [InlineData("Hey Jarvis!", false, LiveIntent.Ignore, "")]
    [InlineData("[BLANK_AUDIO]", false, LiveIntent.Ignore, "")]
    [InlineData("Stop the office fan", false, LiveIntent.Request, "Stop the office fan")]
    public void AssistantPreservesRequestsAndSuppressesPlayback(string Text, bool DuringOutput,
        LiveIntent Intent, string Expected) =>
        Assert.Equal((Intent, Expected), LiveSessionRules.AssistantIntent(Text, DuringOutput));

    [Fact]
    public async Task OfficeUsesServerConversationOnlyWithinOneWake()
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var Token = Deadline.Token;
        var Handler = new LocalServer();
        using var Http = new HttpClient(Handler) { BaseAddress = new("http://127.0.0.1:8081/") };
        using var Services = new ServiceCollection().AddSingleton<ILiveAssistantCoordinator>(
            new LiveAssistantCoordinator(Http, NullLogger<LiveAssistantCoordinator>.Instance)).BuildServiceProvider();
        foreach (var Wake in new[] { 0, 1 })
        {
            var Endpoint = new Peer();
            var Asr = new Recognition("Hey Jarvis, how much solar yesterday?", "And last Tuesday?", "Stop");
            uint Id = 0;
            var Session = new LiveVoiceSession(Endpoint, Asr, Endpoint, Services.GetRequiredService<IServiceScopeFactory>(),
                "unit", 1, () => ++Id, Limit, 400, NullLogger.Instance, AssistantArea: "office");
            var Running = Session.RunAsync(Token);
            Say(Session, 0);
            Assert.Equal("Ten kilowatt hours.", await Endpoint.Said.Reader.ReadAsync(Token));
            await Endpoint.FollowUps.Reader.ReadAsync(Token);
            await Task.Delay(350, Token);
            Say(Session, 19);
            Assert.Equal("Ten kilowatt hours.", await Endpoint.Said.Reader.ReadAsync(Token));
            await Endpoint.FollowUps.Reader.ReadAsync(Token);
            Say(Session, 38);
            await Running;
            Assert.Equal(2 * (Wake + 1), Handler.Calls.Count);
            var Trace = Handler.Calls[^2].VoiceTrace!;
            Assert.Equal("Hey Jarvis, how much solar yesterday?", Trace.Transcript);
            Assert.Equal("how much solar yesterday?", Trace.RoutedText);
            Assert.Equal(Trace.SessionId, Handler.Calls[^1].VoiceTrace!.SessionId);
            if (Wake > 0) Assert.NotEqual(Handler.Calls[0].VoiceTrace!.SessionId, Trace.SessionId);
            Assert.Equal(new UserRequest("how much solar yesterday?", "echomuse-unit", "office", NewConversation: true),
                Handler.Calls[^2] with { VoiceTrace = null });
            Assert.Equal(new UserRequest("And last Tuesday?", "echomuse-unit", "office", Handler.Id),
                Handler.Calls[^1] with { VoiceTrace = null });
        }
    }

    [Fact]
    public async Task LostActionResponseNeverResubmitsOrReportsSuccess()
    {
        var Handler = new LocalServer { Fail = true };
        using var Http = new HttpClient(Handler) { BaseAddress = new("http://127.0.0.1:8081/") };
        var Coordinator = new LiveAssistantCoordinator(Http, NullLogger<LiveAssistantCoordinator>.Instance);
        var Result = await Coordinator.ProcessAsync(new("Turn on the lights"), CancellationToken.None);
        Assert.Equal("unavailable", Result.Outcome);
        Assert.Null(Result.ConversationId);
        Assert.Single(Handler.Calls);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Coordinator.ProcessAsync(new("Turn off the lights"), new CancellationToken(true)));
        Assert.Single(Handler.Calls);
    }

    [Fact]
    public async Task ANewRoomNeverFallsBackToTheLegacyMessageRoute()
    {
        var Handler = new LocalServer();
        using var Http = new HttpClient(Handler) { BaseAddress = new("http://127.0.0.1:8081/") };
        var Coordinator = new LiveAssistantCoordinator(Http, NullLogger<LiveAssistantCoordinator>.Instance, Options: new(OfficeKey));
        var Request = new UserRequest("What time is it?", "echomuse-peer", "kitchen")
            { VoiceTrace = new(Guid.NewGuid(), 1, 12, "input", "input", "input", "en", 200) };
        Assert.Equal("unavailable", (await Coordinator.ProcessAsync(Request, default)).Outcome);
        Assert.Equal("unavailable", (await Coordinator.ProcessAsync(Request with { VoiceTrace = null }, default)).Outcome);
        Assert.Equal(1, Handler.NativeRequests);
        Assert.Empty(Handler.Calls);
    }

    [Fact]
    public async Task ValidInvalidRequestKeepsItsWordingAndOutcomeOnLegacyHttp400()
    {
        var Handler = new LocalServer { BadRequest = true };
        using var Http = new HttpClient(Handler) { BaseAddress = new("http://127.0.0.1:8081/") };
        var Coordinator = new LiveAssistantCoordinator(Http, NullLogger<LiveAssistantCoordinator>.Instance);
        var Result = await Coordinator.ProcessAsync(new("set a timer for 25 hours"), default);
        Assert.Equal("invalid-request", Result.Outcome);
        Assert.Equal("Timers must be between one second and 24 hours.", Result.Response);
        Assert.Single(Handler.Calls);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("replaced")]
    [InlineData("duplicate")]
    [InlineData("oversized")]
    public async Task BrokenProgressiveStreamCannotCompleteOrResubmitAnAction(string Failure)
    {
        var Handler = new LocalServer { StreamFailure = Failure };
        using var Http = new HttpClient(Handler) { BaseAddress = new("http://127.0.0.1:8081/") };
        var Coordinator = new LiveAssistantCoordinator(Http, NullLogger<LiveAssistantCoordinator>.Instance, Options: new(OfficeKey));
        var Request = new UserRequest("What is a star?", "echomuse-unit", "office")
            { VoiceTrace = new(Guid.NewGuid(), 1, 12, "input", "input", "input", "en", 200) };
        var Text = new List<string>();
        await Assert.ThrowsAsync<InvalidDataException>(() => Coordinator.ProcessStreamingAsync(Request,
            (Chunk, _) => { Text.Add(Chunk); return Task.CompletedTask; }, default));
        Assert.Equal("A star shines. ", Assert.Single(Text));
        Assert.Single(Handler.Calls);
        Assert.False(Handler.Playback.Reader.TryRead(out _));
    }

    [Fact]
    public async Task SensorFormattingRemainsBufferedEvenWhenProgressiveRepliesAreEnabled()
    {
        var Handler = new LocalServer { Temperature = true };
        using var Http = new HttpClient(Handler) { BaseAddress = new("http://127.0.0.1:8081/") };
        var Coordinator = new LiveAssistantCoordinator(Http, NullLogger<LiveAssistantCoordinator>.Instance,
            new(TimeZoneInfo.Utc, "sensor.outdoor", null), new(OfficeKey));
        var Request = new UserRequest("What is the outdoor temperature?", "echomuse-unit", "office")
            { VoiceTrace = new(Guid.NewGuid(), 1, 12, "input", "input", "input", "en", 200) };
        var Text = new List<string>();
        await Coordinator.ProcessStreamingAsync(Request,
            (Chunk, _) => { Text.Add(Chunk); return Task.CompletedTask; }, default);
        Assert.Equal("Outdoor temperature is 75 degrees Fahrenheit.", Assert.Single(Text));
        Assert.Equal("What is the state of sensor.outdoor?", Assert.Single(Handler.Calls).Message);
    }

    private sealed class LocalServer : HttpMessageHandler
    {
        public Guid Id { get; } = Guid.NewGuid();
        public List<UserRequest> Calls { get; } = [];
        public List<Guid> Runs { get; } = [];
        public Channel<LivePlaybackConfirmation> Playback { get; } = Channel.CreateUnbounded<LivePlaybackConfirmation>();
        public FollowUpWindows? Windows;
        public string? FirstAnswer;
        public Channel<ListeningReport> Reports { get; } = Channel.CreateUnbounded<ListeningReport>();
        public bool Fail, BadRequest, Temperature;
        public int NativeRequests;
        public string? StreamFailure;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage Message, CancellationToken Token)
        {
            Assert.Equal(HttpMethod.Post, Message.Method);
            if (Message.RequestUri!.AbsolutePath == "/api/native/message")
            {
                Assert.Equal(OfficeKey, Assert.Single(Message.Headers.GetValues("X-Office-Token")));
                NativeRequests++;
                return new(System.Net.HttpStatusCode.NotFound);
            }
            if (Message.RequestUri!.AbsolutePath == "/api/office/playback")
            {
                Assert.Equal(OfficeKey, Assert.Single(Message.Headers.GetValues("X-Office-Token")));
                await Playback.Writer.WriteAsync((await Message.Content!.ReadFromJsonAsync<LivePlaybackConfirmation>(Token))!, Token);
                return new();
            }
            if (Message.RequestUri!.AbsolutePath.EndsWith("/listening"))
            {
                await Reports.Writer.WriteAsync((await Message.Content!.ReadFromJsonAsync<ListeningReport>(Token))!, Token);
                return new();
            }
            Assert.Equal("/api/test/message", Message.RequestUri!.AbsolutePath);
            Calls.Add((await Message.Content!.ReadFromJsonAsync<UserRequest>(Token))!);
            if (Fail) throw new HttpRequestException();
            Runs.Add(Guid.NewGuid());
            if (BadRequest)
                return new(System.Net.HttpStatusCode.BadRequest) { Content = JsonContent.Create(new RequestResult(
                    "Timers must be between one second and 24 hours.", null, "timer", Runs[^1], "invalid-request", [], null, 0)) };
            if (Temperature)
            {
                Assert.Empty(Message.Headers.Accept);
                return new() { Content = JsonContent.Create(new RequestResult("Weather station is 75 degrees Fahrenheit.",
                    Id, "direct-intent", Runs[^1], "succeeded", ["sensor.outdoor"], null, 0)) };
            }
            if (StreamFailure != null)
            {
                Assert.Equal("application/x-ndjson", Assert.Single(Message.Headers.Accept).MediaType);
                const string Initial = "A star shines. ";
                var Final = new RequestResult(StreamFailure == "replaced" ? "Changed." : Initial, Id, "language-model",
                    Runs[^1], "succeeded", [], null, 0);
                var End = System.Text.Json.JsonSerializer.Serialize(new LiveVoiceFrame(Result: Final)) + "\n";
                var Lines = System.Text.Json.JsonSerializer.Serialize(new LiveVoiceFrame(Initial)) + "\n" + (StreamFailure switch
                {
                    "missing" => "",
                    "oversized" => new string('x', 512 * 1024),
                    "duplicate" => End + End,
                    _ => End
                });
                return new() { Content = new StringContent(Lines, System.Text.Encoding.UTF8, "application/x-ndjson") };
            }
            return new() { Content = JsonContent.Create(new RequestResult("10 kWh", Id, "language-model",
                Runs[^1], "succeeded", [], null, 25, Calls.Count == 1 && FirstAnswer != null ? FirstAnswer : "Ten kilowatt hours.")
                { FollowUp = Windows }) };
        }
    }

    [Fact]
    public void OnlyLocalOptInWithFullEvidenceCanSelectLive()
    {
        var Evidence = new RealTimeTransportCapabilities(true, true, true, true, Limit);
        var Local = VoicePipelinePolicy.Resolve("TurnBased", "RealTime", false);
        Assert.Equal(VoicePipelineMode.RealTime, VoiceActivationRouter.Select(Local, Evidence).Effective);
        foreach (var Rejected in new[] {
            VoiceActivationRouter.Select(Local, null),
            VoiceActivationRouter.Select(Local, Evidence with { PlaybackGenerationFencing = false }),
            VoiceActivationRouter.Select(VoicePipelinePolicy.Resolve("RealTime", null, false), Evidence),
            VoiceActivationRouter.Select(VoicePipelinePolicy.Resolve(null, "RealTime", true), Evidence) })
            Assert.Equal(VoicePipelineMode.TurnBased, Rejected.Effective);
    }

    [Theory]
    [InlineData("stop ... the tea timer", "named-stop")]
    [InlineData("stop the fan", "named-stop")]
    [InlineData("What's the forecast?", "forecast")]
    [InlineData("Actually, tomorrow.", "tomorrow")]
    [InlineData("[unrecognized]", null)]
    [InlineData("Stap.", null)]
    public void UnrecognizedRequestsNeverGetGenericPilotSpeech(string Text, string? Topic) =>
        Assert.Equal(Topic, LiveSessionRules.PilotTopic(Text));

    [Theory]
    [InlineData("Stop ... the tea timer.", "tea timer")]
    [InlineData("Stop the T-timer", "tea timer")]
    [InlineData("Please stop my coffee timer.", "coffee timer")]
    [InlineData("Stop the pasta timer please", "pasta timer")]
    [InlineData("Stop the timer in the kitchen", "kitchen timer")]
    [InlineData("Stop the office timer", "office timer")]
    [InlineData("Stop the kitchen fan", "kitchen fan")]
    [InlineData("Stop the fan in the office", "office fan")]
    [InlineData("Stop the bedroom fan", "bedroom fan")]
    [InlineData("Stop my office alert", "office alert")]
    [InlineData("Stop the kitchen alert", "kitchen alert")]
    [InlineData("Stop the fan", null)]
    [InlineData("Stop the garage fan", null)]
    [InlineData("Stop the kitchen and office fans", null)]
    [InlineData("Stop the tea timer and the kitchen fan", null)]
    [InlineData("Do not stop the tea timer", null)]
    [InlineData("Start the office fan", null)]
    [InlineData("Stop", null)]
    public void OnlyAnExplicitSingleSimulatorTargetGetsALabel(string Text, string? Label)
    {
        Assert.Equal(Label, PilotStopTargets.Resolve(Text));
        if (Label != null)
        {
            Assert.Equal("named-stop", LiveSessionRules.PilotTopic(Text));
            Assert.False(LiveSessionRules.MayRetryStop(Text, Paused: true));
        }
    }

    [Theory]
    [InlineData("So", "Stop.", LiveIntent.Stop)]
    [InlineData("Shop", "shop", LiveIntent.Ignore)]
    [InlineData("Stap", "cancel that", LiveIntent.Ignore)]
    [InlineData("Stock", "turn on the office lights", LiveIntent.Ignore)]
    [InlineData("Top", "continue", LiveIntent.Ignore)]
    [InlineData("So", "stop the fan", LiveIntent.Ignore)]
    [InlineData("Stop the tea timber", "Stop.", LiveIntent.Ignore)]
    [InlineData("Stop the kitchen fam", "Stop the kitchen fan", LiveIntent.Request)]
    [InlineData("Don't stop", "Stop.", LiveIntent.Ignore)]
    [InlineData("Mm hmm", "Stop.", LiveIntent.Ignore)]
    [InlineData("Stop talking", "Stop.", LiveIntent.Silence)]
    [InlineData("Stop the timer", "Stop.", LiveIntent.Request)]
    public void SecondPassCannotChangeCommandScope(string Text, string Retry, LiveIntent Expected)
    {
        var Final = LiveSessionRules.ResolveStop(Text, Retry);
        Assert.Equal(Expected, LiveSessionRules.PilotIntent(Final));
        if (Expected == LiveIntent.Request) Assert.Equal("named-stop", LiveSessionRules.PilotTopic(Final));
    }

    [Fact]
    public async Task PausedStopRetriesTheEntireCommandAndKeepsListening()
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var Token = Deadline.Token;
        var Coordinator = new Script();
        Coordinator.Continue.SetResult();
        using var Services = new ServiceCollection().AddSingleton<ILivePilotCoordinator>(Coordinator).BuildServiceProvider();
        var Endpoint = new Peer { Calendar = true };
        var Primary = new Recognition("Calendar", "Stop", "Stop the tea time", "Stop");
        var Second = new Recognition("Stop the tea timer");
        uint Id = 16;
        var Session = new LiveVoiceSession(Endpoint, Primary, Endpoint, Services.GetRequiredService<IServiceScopeFactory>(),
            "office", 1, () => ++Id, Limit, 180, NullLogger.Instance, StopVerifier: Second, EarlyStop: true);
        var Done = Session.RunAsync(Token);
        Say(Session, 0);
        await Endpoint.Queued.Task.WaitAsync(Token);
        Say(Session, 19, 12);
        await Primary.Preview.Task.WaitAsync(Token);
        Say(Session, 31);
        await Endpoint.FollowUps.Reader.ReadAsync(Token);
        Assert.Equal(2, Coordinator.Calls);
        Assert.Equal(31, Assert.Single(Second.Frames));
        Assert.Equal(8, Assert.Single(Second.Voiced));
        Say(Session, 50);
        await Done.WaitAsync(Token);
    }

    [Theory]
    [InlineData("Stop the tea time", "Stop the tea timer", true)]
    [InlineData("So the tea timer", "Stop the tea timer", true)]
    [InlineData("So the tea timer", "Stop the kitchen fan", false)]
    [InlineData("So the tea timer", "Stop the coffee timer", false)]
    [InlineData("Stop the tea time", "Stop the pasta timer", false)]
    [InlineData("So the kitchen fan", "Stop the office fan", false)]
    [InlineData("So the kitchen fan", "Stop the kitchen timer", false)]
    [InlineData("So the kitchen fan", "Stop the fan in the kitchen", true)]
    [InlineData("Stop that", "Stop the kitchen fan", false)]
    [InlineData("So the office kitchen fan", "Stop the office fan", false)]
    [InlineData("So the kitchen or garage fan", "Stop the kitchen fan", false)]
    [InlineData("Stop the kitchen light", "Stop the kitchen fan", false)]
    [InlineData("Stop the office time", "Stop the office fan", false)]
    [InlineData("Stop the office fam", "Stop the office timer", false)]
    [InlineData("Stop the office fam", "Stop the office fan", true)]
    [InlineData("The fan in the office", "Stop the office fan", true)]
    [InlineData("Is the office fan", "Stop the office fan", false)]
    [InlineData("So the fan", "Stop the office fan", false)]
    [InlineData("Stop my coffee time", "Stop the coffee timer", true)]
    [InlineData("Stop the tea time", "Stop", false)]
    [InlineData("Start the tea timer", "Stop the tea timer", false)]
    [InlineData("Don't stop the tea timer", "Stop the tea timer", false)]
    [InlineData("What time is it", "Stop the tea timer", false)]
    [InlineData("Some other words", "Stop the tea timer", false)]
    [InlineData("So", "Stop", false)]
    public void PausedRetriesStayScopedToNamedCommands(string First, string Second, bool Accept)
    {
        var Resolved = LiveSessionRules.ResolveStop(First, Second, Paused: true);
        Assert.Equal(Accept ? LiveSessionRules.Normalize(Second) : First, Resolved);
    }

    [Fact]
    public async Task UnsupportedFollowUpIsRecheckedAndStopClosesSilently()
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var Token = Deadline.Token;
        using var Services = new ServiceCollection().AddScoped<ILivePilotCoordinator, Script>().BuildServiceProvider();
        var Endpoint = new Peer { Stall = true };
        var Primary = new Recognition("Forecast", "So");
        var Verifier = new Recognition("Stop");
        var Session = new LiveVoiceSession(Endpoint, Primary, Endpoint, Services.GetRequiredService<IServiceScopeFactory>(),
            "office", 1, () => 17, Limit, 180, NullLogger.Instance, StopVerifier: Verifier);
        var Done = Session.RunAsync(Token);
        Say(Session, 0);
        await Endpoint.Said.Reader.ReadAsync(Token);
        Assert.Empty(Verifier.Frames);
        Say(Session, 19);
        await Done.WaitAsync(Token);
        Assert.Equal(2, Primary.Frames.Count);
        Assert.Equal(Primary.Frames[^1], Assert.Single(Verifier.Frames));
        Assert.True(Endpoint.Cancelled);
        Assert.False(Endpoint.Said.Reader.TryRead(out _));
    }

    private sealed class Recognition(params string[] Words) : ISpeechToTextProvider
    {
        public List<int> Frames { get; } = [];
        public List<int> Voiced { get; } = [];
        public TaskCompletionSource Preview { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<TranscriptionResult> TranscribeAsync(IAsyncEnumerable<AudioChunk> Audio,
            SpeechToTextOptions Options, CancellationToken Token)
        {
            var Count = 0;
            var Speech = 0;
            await foreach (var Frame in Audio.WithCancellation(Token))
            {
                Count++;
                if (Frame.Pcm.Span[0] != 0) Speech++;
            }
            Voiced.Add(Speech);
            Frames.Add(Count);
            var Text = Words[Frames.Count - 1];
            if (Frames.Count == 2) Preview.TrySetResult();
            return new(Text, "en");
        }
    }

    [Theory]
    [InlineData("Stop.", LiveIntent.Stop)]
    [InlineData("Stop, stop!", LiveIntent.Stop)]
    [InlineData("Stop, stop the fan", LiveIntent.Request)]
    [InlineData("Stop talking!", LiveIntent.Silence)]
    [InlineData("Cancel that.", LiveIntent.Cancel)]
    [InlineData("Mm-hmm.", LiveIntent.Ignore)]
    [InlineData("Mmm-hmm, mm-hm.", LiveIntent.Ignore)]
    [InlineData("M-H-M.", LiveIntent.Ignore)]
    [InlineData("Um-hum.", LiveIntent.Ignore)]
    [InlineData("Um, actually tomorrow", LiveIntent.Request)]
    [InlineData("Hum", LiveIntent.Request)]
    [InlineData("Uh-huh. Yeah.", LiveIntent.Ignore)]
    [InlineData("Okay, stop the fan", LiveIntent.Request)]
    [InlineData("[coughing]", LiveIntent.Ignore)]
    [InlineData("Stop ... the tea timer.", LiveIntent.Request)]
    [InlineData("stop the kitchen fan", LiveIntent.Request)]
    [InlineData("Actually, tomorrow.", LiveIntent.Correct)]
    [InlineData("Where were we?", LiveIntent.Resume)]
    public void WholeUtterance(string Text, LiveIntent Expected) => Assert.Equal(Expected, LiveSessionRules.Classify(Text));

    [Theory]
    [InlineData("Time", LiveIntent.Ignore)]
    [InlineData("Mm-hmm, time", LiveIntent.Ignore)]
    [InlineData("A good time for that", LiveIntent.Ignore)]
    [InlineData("What time is it?", LiveIntent.Request)]
    [InlineData("What's the time?", LiveIntent.Request)]
    [InlineData("Tell me the time please", LiveIntent.Request)]
    [InlineData("Time, please", LiveIntent.Request)]
    [InlineData("Actually, tomorrow", LiveIntent.Correct)]
    [InlineData("Stop", LiveIntent.Stop)]
    public void DuringPlaybackClockRequestsNeedClearIntent(string Text, LiveIntent Expected)
    {
        Assert.Equal(Expected, LiveSessionRules.PilotIntent(Text, DuringOutput: true));
        Assert.Equal(LiveIntent.Request, LiveSessionRules.PilotIntent("Time"));
    }

    [Theory]
    [InlineData("Dr. Smith arrives at 1.25 p.m. today.")]
    [InlineData("The wind will not pick up until dusk, unless the storm moves north.")]
    [InlineData("Call Mary Jane at 11:30.")]
    [InlineData("Order 3.5 pounds of sugar.")]
    public void PreserveShortAndUncertainSentences(string Text)
    {
        var Buffer = new SentenceBuffer(true);
        foreach (var Letter in Text) Assert.Empty(Buffer.Append(Letter.ToString()));
        Assert.Equal(Text, Assert.Single(Buffer.Append("", true)));
    }

    [Theory]
    [InlineData(Exchange.Command, 3)]
    [InlineData(Exchange.Conversation, 30)]
    [InlineData(Exchange.Question, 15)]
    [InlineData(Exchange.Clarification, 15)]
    public void OnlyMatchingPlaybackStartsFollowUp(Exchange Kind, int Seconds)
    {
        var State = new LiveSessionRules(1, Limit);
        State.Start(new(1, 17), Kind);
        Assert.False(State.Complete(new(new(1, 16), false, 5, 0), TimeSpan.Zero));
        Assert.Equal(Limit, State.Until);
        var End = TimeSpan.FromSeconds(10);
        var Receipt = new PlaybackReceipt(new(1, 17), false, 5, 0);
        Assert.True(State.Complete(Receipt, End));
        Assert.False(State.Complete(Receipt, End + TimeSpan.FromSeconds(1)));
        Assert.Equal(End + TimeSpan.FromSeconds(Seconds), State.Until);
        Assert.Equal(ListeningPhase.Closed, State.Tick(State.Until));
    }

    [Theory]
    [InlineData("yes", true)]
    [InlineData("Yes, please", true)]
    [InlineData("continue", true)]
    [InlineData("please", true)]
    [InlineData("keep going", true)]
    [InlineData("No, please", false)]
    [InlineData("please stop", false)]
    [InlineData("don't continue", false)]
    [InlineData("", false)]
    [InlineData("Would you like to continue?", false)]
    [InlineData("yes turn on the lights", false)]
    public void ConfirmationIsSingleUseAndBoundToFreshGrant(string Text, bool Valid)
    {
        var State = Prompt();
        var Answered = Limit + TimeSpan.FromSeconds(3);
        Assert.False(State.Confirm(1, 3, "yes", Answered));
        Assert.Equal(Valid, State.Confirm(2, 3, Text, Answered));
        Assert.False(State.Confirm(2, 4, "yes", Answered));
        if (Valid)
        {
            Assert.Equal(Answered + Limit, State.Deadline);
            Assert.Equal(3u, State.Session);
        }
        else Assert.Equal(ListeningPhase.Closed, State.Phase);
    }

    private static LiveSessionRules Prompt()
    {
        var State = new LiveSessionRules(1, Limit);
        State.Start(new(1, 17), Exchange.Question);
        Assert.Equal(ListeningPhase.Finishing, State.Tick(Limit));
        State.Complete(new(new(1, 17), false, 5, 0), Limit);
        Assert.Equal(ListeningPhase.Prompt, State.Phase);
        State.Start(new(1, 18), Exchange.Clarification);
        State.Complete(new(new(1, 18), false, 10, 0), Limit + TimeSpan.FromSeconds(2), 2);
        Assert.Equal(ListeningPhase.Confirmation, State.Phase);
        return State;
    }

    [Fact]
    public void LateYesAndIdleExpiryCloseSilently()
    {
        var State = Prompt();
        Assert.False(State.Confirm(2, 3, "yes", State.Until));
        Assert.Equal(ListeningPhase.Closed, State.Phase);
        State = new(1, Limit);
        State.Start(new(1, 1), Exchange.Conversation);
        State.Complete(new(new(1, 1), false, 123, 0), Limit - TimeSpan.FromSeconds(5));
        Assert.Equal(Limit, State.Until);
        Assert.Equal(ListeningPhase.Closed, State.Tick(Limit));
    }

    [Fact]
    public async Task SilencingProgressiveSpeechAllowsPendingWorkButNeverAcknowledgesItAsPlayed()
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var Token = Deadline.Token;
        var Coordinator = new PendingAnswer();
        using var Services = new ServiceCollection().AddSingleton<ILiveAssistantCoordinator>(Coordinator).BuildServiceProvider();
        var Endpoint = new Peer();
        var Asr = new Recognition("What's the forecast?", "Stop talking", "Stop");
        uint Id = 16;
        var Session = new LiveVoiceSession(Endpoint, Asr, Endpoint, Services.GetRequiredService<IServiceScopeFactory>(),
            "unit", 1, () => ++Id, Limit, 400, NullLogger.Instance, AssistantArea: "office");
        var Running = Session.RunAsync(Token);
        Say(Session, 0);
        Assert.Equal("Sunny tomorrow.", await Endpoint.Said.Reader.ReadAsync(Token));
        Assert.False(Coordinator.Finished.Task.IsCompleted);
        Say(Session, 19);
        await Endpoint.FollowUps.Reader.ReadAsync(Token);
        Assert.True(Endpoint.Cancelled);
        Coordinator.Release.SetResult();
        Assert.True(await Coordinator.Finished.Task.WaitAsync(Token));
        Say(Session, 38);
        await Running;
        Assert.False(Endpoint.Said.Reader.TryRead(out _));
        Assert.Equal(0, Coordinator.Receipts);
    }

    private sealed class PendingAnswer : ILiveAssistantCoordinator
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Receipts;
        public async Task<RequestResult> ProcessLiveAsync(UserRequest Request, Func<string, CancellationToken, Task> OnEarlyText,
            CancellationToken Token)
        {
            try
            {
                await OnEarlyText("Sunny tomorrow. ", Token);
                await Release.Task.WaitAsync(Token);
                await OnEarlyText("Light wind.", Token);
                return new("Sunny tomorrow. Light wind.", Guid.NewGuid(), "language-model", Guid.NewGuid(), "succeeded", [], null, 0);
            }
            finally { Finished.TrySetResult(!Token.IsCancellationRequested); }
        }
        public Task ReportPlaybackAsync(Guid Conversation, Guid Run, string SatelliteId) { Receipts++; return Task.CompletedTask; }
        public Task ReportListeningAsync(Guid Run, ListeningReport Report) => Task.CompletedTask;
        public Task<RequestResult> ProcessAsync(UserRequest Request, CancellationToken Token) => throw new NotSupportedException();
        public Task<RequestResult> ProcessStreamingAsync(UserRequest Request, Func<string, CancellationToken, Task> OnText,
            CancellationToken Token) => throw new NotSupportedException();
    }

    [Fact]
    public async Task FirstPhraseStreamsWhileCoordinatorIsBlockedAndResumeUsesRenderedSamples()
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var Token = Deadline.Token;
        var Endpoint = new Peer();
        var Coordinator = new Script();
        var Answer = new LiveAnswer(new(1, 17), Endpoint, Endpoint);
        var Producer = Answer.GenerateAsync(Coordinator, new("forecast"), Token, Token);
        var Speaker = Answer.SpeakAsync(Token, Token);
        Assert.Equal("Tomorrow will be mostly sunny,", await Endpoint.Said.Reader.ReadAsync(Token));
        Assert.False(Producer.IsCompleted);
        Coordinator.Continue.TrySetResult();
        await Producer;
        Assert.Equal(900, (await Speaker).PlayedSamples);
        Assert.Equal(["with showers after six.", "Lunch is at noon."],
            Answer.Unfinished(new(new(1, 17), true, 599, 0)));
        Assert.Equal(3, Answer.Unfinished(new(new(1, 17), true, 0, 0)).Length);
        Assert.Equal(1, Coordinator.Calls);
    }

    [Fact]
    public async Task CorrectionWhileHeldSendsOnlyTheFinalSimulatedTarget()
    {
        var Actions = new PilotLightActions();
        var Sent = new List<string>();
        Task<bool> Send(string Target) { Sent.Add(Target); return Task.FromResult(true); }
        using var Old = new CancellationTokenSource();
        Actions.Pause();
        var Kitchen = Actions.TryPlan(Guid.NewGuid(), "Turn on the kitchen lights", Send, Old.Token)!;
        await Task.Delay(450);
        Assert.Empty(Sent);
        Old.Cancel();
        Actions.Release();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await Kitchen);
        var Id = Guid.NewGuid();
        var Final = Actions.TryPlan(Id, "Actually, the living room instead.", Send, default)!;
        Assert.Same(Final, Actions.TryPlan(Id, "Actually, the living room instead.", Send, default));
        Assert.Contains("living room", await Final);
        Assert.Equal(["living room"], Sent);
        Assert.Contains("already on", await Actions.TryPlan(Guid.NewGuid(), "Actually, the office instead", Send, default)!);
        Assert.Single(Sent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IssuedCommandsRemainAccountedForEvenIfCancelledOrTheResponseIsLost(bool Delivered)
    {
        var Actions = new PilotLightActions();
        var Sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var Ack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int Count = 0;
        Task<bool> Send(string Target) { Count++; Sent.TrySetResult(); return Ack.Task; }
        using var Work = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var Id = Guid.NewGuid();
        var First = Actions.TryPlan(Id, "turn on the kitchen lights", Send, Work.Token)!;
        await Sent.Task.WaitAsync(Work.Token);
        Work.Cancel();
        Assert.Contains("cannot confirm", await Actions.TryPlan(Guid.NewGuid(), "Actually, office instead", Send, default)!);
        if (Delivered) Ack.SetResult(true);
        else Ack.SetException(new IOException());
        Assert.Contains(Delivered ? "are on" : "cannot confirm", await First);
        Assert.Same(First, Actions.TryPlan(Id, "turn on the kitchen lights", Send, default));
        Assert.Equal(1, Count);
    }

    [Fact]
    public async Task EchoCanSpanPhrasesButCorrectionRemainsDistinct()
    {
        var Peer = new Peer();
        var Answer = new LiveAnswer(new(1, 17), Peer, Peer);
        await Answer.ReplayAsync(["Tomorrow will be mostly sunny,", "with showers after six."], default);
        Assert.True(Answer.IsEcho("Mostly sunny with showers after six."));
        Assert.True(Answer.IsEcho("Tomorrow will be sunny with showers after 6."));
        Assert.True(Answer.IsEcho("Mm-hmm, tomorrow."));
        Assert.True(Answer.IsEcho("Tomorrow, mm-hmm."));
        Assert.False(Answer.IsEcho("Uh-huh, what time is it?"));
        Assert.False(Answer.IsEcho("Actually tomorrow."));
    }

    [Theory]
    [InlineData("Mm-hmm")]
    [InlineData("Mm-hmm, time")]
    [InlineData("Yeah, your first meeting")]
    public async Task AcknowledgmentRestoresTheSameReplyWithoutExtendingListening(string Words)
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var Token = Deadline.Token;
        var Coordinator = new Script();
        using var Services = new ServiceCollection().AddSingleton<ILivePilotCoordinator>(Coordinator).BuildServiceProvider();
        var Endpoint = new Peer { Calendar = true };
        uint Id = 16;
        var Session = new LiveVoiceSession(Endpoint, new Recognition("Calendar", Words, "Stop"), Endpoint,
            Services.GetRequiredService<IServiceScopeFactory>(), "office", 1, () => ++Id, Limit, 180, NullLogger.Instance);
        var Done = Session.RunAsync(Token);
        Say(Session, 0);
        await Endpoint.Queued.Task.WaitAsync(Token);
        Say(Session, 19);
        Assert.Equal((17u, true), await Endpoint.Volume.Reader.ReadAsync(Token));
        Assert.Equal((17u, false), await Endpoint.Volume.Reader.ReadAsync(Token));
        Assert.False(Endpoint.Cancelled);
        Assert.False(Endpoint.FollowUps.Reader.TryRead(out _));
        Assert.Equal(1, Coordinator.Calls);
        Say(Session, 38);
        await Done.WaitAsync(Token);
    }

    [Fact]
    public async Task SideQuestionAndResumeReplayOnlyUnfinishedPhrasesWithNoNewCoordinatorCall()
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var Token = Deadline.Token;
        var Coordinator = new Script();
        Coordinator.Continue.SetResult();
        using var Services = new ServiceCollection().AddSingleton<ILivePilotCoordinator>(Coordinator).BuildServiceProvider();
        var Peer = new Peer { Calendar = true };
        uint Id = 16;
        var Session = new LiveVoiceSession(Peer, Peer, Peer, Services.GetRequiredService<IServiceScopeFactory>(),
            "office", 1, () => ++Id, Limit, 180, NullLogger.Instance);
        var Done = Session.RunAsync(Token);
        Say(Session, 0);
        await Peer.Queued.Task.WaitAsync(Token);
        Say(Session, 19);
        await Peer.FollowUps.Reader.ReadAsync(Token);
        Say(Session, 38);
        await Peer.FollowUps.Reader.ReadAsync(Token);
        Say(Session, 57);
        await Done.WaitAsync(Token);
        Assert.Equal(2, Coordinator.Calls);
        Assert.Equal(19u, Id);
        var Spoken = new List<string>();
        while (Peer.Said.Reader.TryRead(out var Phrase)) Spoken.Add(Phrase);
        Assert.Equal(["Your first meeting is at nine.", "At eleven you have a review.", "Lunch is at noon.",
            "It is ten.", "At eleven you have a review.", "Lunch is at noon."], Spoken);
    }

    [Fact]
    public async Task ListeningSurvivesBlockedSynthesisAndStopIsLocalToOneEndpoint()
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var Token = Deadline.Token;
        using var Services = new ServiceCollection().AddScoped<ILivePilotCoordinator, Script>().BuildServiceProvider();
        async Task<(LiveVoiceSession Session, Task Done, Peer Peer)> Open(string Name)
        {
            var Endpoint = new Peer { Stall = true };
            var Session = new LiveVoiceSession(Endpoint, Endpoint, Endpoint, Services.GetRequiredService<IServiceScopeFactory>(),
                Name, 1, () => 17, Limit, 180, NullLogger.Instance);
            var Done = Session.RunAsync(Token);
            Say(Session, 0);
            await Endpoint.Said.Reader.ReadAsync(Token);
            return (Session, Done, Endpoint);
        }
        var First = await Open("office");
        var Other = await Open("simulated");
        Say(First.Session, 19);
        await First.Done.WaitAsync(Token);
        Assert.True(First.Peer.Cancelled);
        Assert.False(Other.Done.IsCompleted);
        Assert.False(Other.Peer.Cancelled);
        Say(Other.Session, 19);
        await Other.Done.WaitAsync(Token);
    }

    [Theory]
    [InlineData("Mm-hmm", true)]
    [InlineData("Mm-hmm your first meeting", true)]
    [InlineData("Mm-hmm stop the fan", false)]
    [InlineData("Actually", false)]
    [InlineData("", false)]
    [InlineData("Uh huh", true)]
    [InlineData("Stop", false)]
    [InlineData("What time is it?", false)]
    public async Task ResumingAfterEightQuietFramesPreservesBothSidesOfThePause(string Partial, bool Restore)
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var Token = Deadline.Token;
        var Coordinator = new Script();
        using var Services = new ServiceCollection().AddSingleton<ILivePilotCoordinator>(Coordinator).BuildServiceProvider();
        var Endpoint = new Peer { Calendar = true };
        var Asr = new Recognition("Calendar", Partial, "Stop");
        uint Id = 16;
        var Session = new LiveVoiceSession(Endpoint, Asr, Endpoint, Services.GetRequiredService<IServiceScopeFactory>(),
            "office", 1, () => ++Id, Limit, 180, NullLogger.Instance, EarlyRestore: true, EarlyStop: true);
        var Done = Session.RunAsync(Token);
        Say(Session, 0);
        await Endpoint.Queued.Task.WaitAsync(Token);
        Say(Session, 19, 12);
        Assert.Equal((17u, true), await Endpoint.Volume.Reader.ReadAsync(Token));
        await Asr.Preview.Task.WaitAsync(Token);
        if (Restore) Assert.Equal((17u, false), await Endpoint.Volume.Reader.ReadAsync(Token));
        Assert.False(Endpoint.Cancelled);
        Assert.False(Endpoint.FollowUps.Reader.TryRead(out _));
        Say(Session, 31);
        if (Restore) Assert.Equal((17u, true), await Endpoint.Volume.Reader.ReadAsync(Token));
        await Done.WaitAsync(Token);
        Assert.False(Endpoint.Volume.Reader.TryRead(out _));
        Assert.Equal(new[] { 19, 12, 31 }, Asr.Frames);
        Assert.Equal(new[] { 4, 4, 8 }, Asr.Voiced);
        Assert.Equal(1, Coordinator.Calls);
        Assert.True(Endpoint.Cancelled);
    }

    [Fact]
    public async Task StandaloneStopUsesQuietFramesWhileRecognitionIsInFlight()
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var Token = Deadline.Token;
        using var Services = new ServiceCollection().AddScoped<ILivePilotCoordinator, Script>().BuildServiceProvider();
        var Endpoint = new Peer { Calendar = true };
        var Asr = new Recognition("Calendar", "Stop.");
        var Session = new LiveVoiceSession(Endpoint, Asr, Endpoint, Services.GetRequiredService<IServiceScopeFactory>(),
            "office", 1, () => 17, Limit, 180, NullLogger.Instance, EarlyStop: true);
        var Done = Session.RunAsync(Token);
        Say(Session, 0);
        await Endpoint.Queued.Task.WaitAsync(Token);
        Say(Session, 19, 16); // Four voiced frames and eight quiet frames after the lead.
        Assert.Equal((17u, true), await Endpoint.Volume.Reader.ReadAsync(Token));
        await Asr.Preview.Task.WaitAsync(Token);
        Assert.False(Endpoint.Cancelled);
        Say(Session, 35, 1);
        await Done.WaitAsync(Token);
        Assert.True(Endpoint.Cancelled);
        Assert.False(Endpoint.Volume.Reader.TryRead(out _));
        Assert.Equal(new[] { 19, 12 }, Asr.Frames);
    }

    [Theory]
    [InlineData("unknown short phrase", true)]
    [InlineData("unknown short phrase", false, 1800)]
    [InlineData("Actually", false)]
    [InlineData("Actually I", false)]
    [InlineData("Stop the", false)]
    [InlineData("What time is it", false)]
    [InlineData("Stop talking", false)]
    [InlineData("Turn on", false)]
    public async Task PossibleHumCanOnlyRestoreGainAndTheFullPhraseStillWins(string Partial, bool Restore, int Frequency = 200)
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var Token = Deadline.Token;
        using var Services = new ServiceCollection().AddScoped<ILivePilotCoordinator, Script>().BuildServiceProvider();
        var Endpoint = new Peer { Calendar = true };
        var Asr = new Recognition("Calendar", Partial, "Stop");
        var Session = new LiveVoiceSession(Endpoint, Asr, Endpoint, Services.GetRequiredService<IServiceScopeFactory>(),
            "office", 1, () => 17, Limit, 180, NullLogger.Instance, EarlyRestore: true, EarlyStop: true);
        var Done = Session.RunAsync(Token);
        Say(Session, 0);
        await Endpoint.Queued.Task.WaitAsync(Token);
        Say(Session, 19, 18, 8, Frequency);
        Assert.Equal((17u, true), await Endpoint.Volume.Reader.ReadAsync(Token));
        await Asr.Preview.Task.WaitAsync(Token);
        if (Restore) Assert.Equal((17u, false), await Endpoint.Volume.Reader.ReadAsync(Token));
        Assert.False(Endpoint.Cancelled);
        // A single loud frame after restoring gain must not lower it again.
        Say(Session, 37, 16, 1);
        await Done.WaitAsync(Token);
        Assert.False(Endpoint.Volume.Reader.TryRead(out _));
        Assert.Equal(new[] { 19, 16, 34 }, Asr.Frames);
        Assert.Equal(new[] { 4, 8, 9 }, Asr.Voiced);
        Assert.True(Endpoint.Cancelled);
    }

    private static void Say(LiveVoiceSession Session, ushort Start, int Frames = 19, int Voiced = 4, int Frequency = 0)
    {
        for (ushort I = 0; I < Frames; I++)
        {
            var Data = new byte[2560];
            if (I >= 4 && I < 4 + Voiced)
            {
                if (Frequency == 0) Array.Fill(Data, (byte)5);
                else for (int J = 0; J < 1280; J++)
                    System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(Data.AsSpan(2 * J),
                        (short)(2400 * Math.Cos(2 * Math.PI * Frequency * J / 16000)));
            }
            Assert.True(Session.Accept(new(1, (ushort)(Start + I), new(Data, 16000, 2, 1))));
        }
    }

    private sealed class Script : ILivePilotCoordinator
    {
        public int Calls;
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<RequestResult> ProcessAsync(UserRequest Request, CancellationToken Token) => throw new NotSupportedException();
        public async Task<RequestResult> ProcessStreamingAsync(UserRequest Request,
            Func<string, CancellationToken, Task> OnText, CancellationToken Token)
        {
            Calls++;
            if (Request.Message is "Calendar" or "What time is it?")
            {
                await OnText(Request.Message == "Calendar"
                    ? "Your first meeting is at nine. At eleven you have a review. Lunch is at noon." : "It is ten.", Token);
                return new("answer", Request.ConversationId, "test", Guid.NewGuid(), "succeeded", [], null, 0);
            }
            await OnText("Tomorrow will be mostly sun", Token);
            await OnText("ny, ", Token);
            await Continue.Task.WaitAsync(Token);
            await OnText("with showers after six. Lunch is at noon.", Token);
            return new("answer", null, "test", Guid.NewGuid(), "succeeded", [], null, 0);
        }
    }

    private sealed class Peer : ILiveVoiceEndpoint, ISpeechToTextProvider, ITextToSpeechProvider
    {
        public RealTimeTransportCapabilities Capabilities => new(true, true, true, true, Limit);
        public int OutputRate => 48000;
        public bool HasStarted(LiveReply Reply) => Samples > 0;
        public bool Cancelled, Stall, Calendar;
        public TaskCompletionSource Queued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Channel<TimeSpan> FollowUps { get; } = Channel.CreateBounded<TimeSpan>(4);
        private int Turns, Samples;
        public Channel<string> Said { get; } = Channel.CreateBounded<string>(6);
        public Task StartAsync(LiveReply Reply, CancellationToken Token) => Task.CompletedTask;
        public Task StartPromptAsync(LiveReply Reply, CancellationToken Token) => Task.CompletedTask;
        public Task WriteAsync(LiveReply Reply, AudioChunk Audio, CancellationToken Token)
        {
            Samples += Audio.Pcm.Length / 2;
            return Task.CompletedTask;
        }
        public async Task<PlaybackReceipt> FinishAsync(LiveReply Reply, CancellationToken Token)
        {
            if (Calendar && Reply.Id == 17)
            {
                Queued.TrySetResult();
                await Task.Delay(Timeout.Infinite, Token);
            }
            return new(Reply, false, Samples, 0);
        }
        public Task<PlaybackReceipt> CancelAsync(LiveReply Reply, CancellationToken Token)
        {
            Cancelled = true;
            return Task.FromResult(new PlaybackReceipt(Reply, true, Calendar ? 410 : 0, 0));
        }
        public Channel<(uint, bool)> Volume { get; } = Channel.CreateBounded<(uint, bool)>(6);
        public Task DuckAsync(LiveReply Reply, bool Lower, CancellationToken Token) =>
            Volume.Writer.WriteAsync((Reply.Id, Lower), Token).AsTask();
        public Task CloseCaptureAsync(uint Session) => Task.CompletedTask;
        public Task FollowUpAsync(uint Session, TimeSpan Duration) => FollowUps.Writer.WriteAsync(Duration).AsTask();
        public Task ChangeCaptureAsync(uint Previous, uint Fresh, TimeSpan Duration, bool Confirmation) => Task.CompletedTask;
        public async IAsyncEnumerable<AudioChunk> SynthesizeAsync(string Text, TextToSpeechOptions Options,
            [EnumeratorCancellation] CancellationToken Token)
        {
            await Said.Writer.WriteAsync(Text, Token);
            if (Stall) await Task.Delay(Timeout.Infinite, Token);
            yield return new(new byte[200], 16000, 2, 1);
        }
        public Task<TranscriptionResult> TranscribeAsync(IAsyncEnumerable<AudioChunk> Audio, SpeechToTextOptions Options, CancellationToken Token) =>
            Task.FromResult(new TranscriptionResult(Calendar
                ? (++Turns switch { 1 => "Calendar", 2 => "What time is it?", 3 => "Continue", _ => "Stop." })
                : ++Turns == 1 ? "Forecast" : "Stop.", "en"));
    }
}
