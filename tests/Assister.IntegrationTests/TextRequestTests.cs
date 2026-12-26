using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Assister.Contracts;
using Assister.Diagnostics;
using Assister.Modules.HomeAssistant;
using System.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Assister.IntegrationTests;

public sealed class TextRequestTests
{
    [Fact]
    public async Task BriefingChoicesAndReadOnlyHouseholdQueriesRunWithoutAModel()
    {
        var DirectoryPath = Path.Combine(Path.GetTempPath(), "assister-tests", Guid.NewGuid().ToString());
        await using var Factory = new TestApplication(DirectoryPath);
        using var Http = Factory.CreateClient();
        var Cache = Factory.Services.GetRequiredService<HomeAssistantStateCache>();
        Cache.Load(JsonSerializer.Deserialize<JsonElement>("""
            [{"entity_id":"sensor.office","state":"25","attributes":{"friendly_name":"Office","device_class":"temperature","unit_of_measurement":"°C"}},
             {"entity_id":"light.desk","state":"on","attributes":{"friendly_name":"Desk"}}]
            """), JsonSerializer.SerializeToElement(new {}), default, default, default);
        Cache.SetStale(false);
        async Task<string> Ask(string Words, string Speaker = "office")
        {
            var Reply = await (await Http.PostAsJsonAsync("/api/test/message", new UserRequest(Words, Speaker)))
                .Content.ReadFromJsonAsync<RequestResult>();
            Assert.Equal("succeeded", Reply!.Outcome);
            Assert.NotEqual("language-model", Reply.HandledBy);
            return Reply.Response;
        }
        Assert.Contains("Desk", await Ask("What lights are still on?"));
        Assert.Contains("Today is", await Ask("What's my day looking like?"));
        await Ask("Remember that I prefer temperatures in Fahrenheit.");
        await Ask("Keep my morning briefing short.");
        const string Query = "What is the state of sensor.office?";
        Assert.Contains("77 degrees Fahrenheit", await Ask(Query));
        Assert.Contains("25 degrees Celsius", await Ask(Query, "kitchen"));
        await Ask("Use default temperature units.");
        Assert.Contains("25 degrees Celsius", await Ask(Query));
        Assert.Empty(Factory.Fake.Calls);
    }

    [Fact]
    public async Task DisabledPayloadCaptureRetainsRoutingFlagsWithoutIntermediateTranscripts()
    {
        await using var Factory = new TestApplication(Path.Combine(Path.GetTempPath(), "assister-tests", Guid.NewGuid().ToString()),
            CapturePayloads: false);
        using var Http = Factory.CreateClient();
        var Request = new UserRequest("what is the state of light.desk")
        {
            VoiceTrace = new(Guid.NewGuid(), 1, 2, "private transcript", "private verified", "private routing", "en", 170)
        };
        var Result = await (await Http.PostAsJsonAsync("/api/test/message", Request)).Content.ReadFromJsonAsync<RequestResult>();
        var Run = await Http.GetFromJsonAsync<JsonElement>("/api/diagnostics/runs/" + Result!.RunId);
        Assert.DoesNotContain("private", Run.GetRawText());
        var Routing = Run.GetProperty("steps").EnumerateArray().Single(S => S.GetProperty("kind").GetString() == "VoiceRouting");
        Assert.True(Routing.GetProperty("metadata").GetProperty("routingChanged").GetBoolean());
    }

    [Fact]
    public async Task LiveTraceLinksTranscriptionRoutingAndPreviousActionWithoutAuthorizingChanges()
    {
        await using var Factory = new TestApplication(Path.Combine(Path.GetTempPath(), "assister-tests", Guid.NewGuid().ToString()));
        using var Http = Factory.CreateClient();
        var First = await (await Http.PostAsJsonAsync("/api/test/message", new UserRequest("turn the light off", Area: "office")))
            .Content.ReadFromJsonAsync<RequestResult>();
        var Trace = new LiveVoiceTrace(Guid.NewGuid(), 12, 3, "Hey Jarvis, turn the light on", "turn the light on",
            "turn on the light", "en", 165);
        var Request = new UserRequest("Can you send the matri to 50% instead?", Area: "office", ConversationId: First!.ConversationId)
            { VoiceTrace = Trace };
        var Result = await (await Http.PostAsJsonAsync("/api/test/message", Request)).Content.ReadFromJsonAsync<RequestResult>();
        Assert.Equal("ambiguous", Result!.Outcome);
        Assert.Single(Factory.Fake.Calls);
        var Run = await Http.GetFromJsonAsync<JsonElement>("/api/diagnostics/runs/" + Result.RunId);
        Assert.Equal("voice", Run.GetProperty("source").GetString());
        Assert.Equal(Trace.SessionId, Run.GetProperty("voiceSessionId").GetGuid());
        JsonElement Step(string Kind) => Run.GetProperty("steps").EnumerateArray().Single(S => S.GetProperty("kind").GetString() == Kind);
        Assert.Equal(Trace.Transcript, Step("SpeechToText").GetProperty("output").GetProperty("text").GetString());
        Assert.True(Step("VoiceRouting").GetProperty("metadata").GetProperty("coordinatorChanged").GetBoolean());
        Assert.Equal(Request.Message, Step("IntentClassification").GetProperty("input").GetProperty("classifierInput").GetString());
        Assert.Equal(First.RunId, Step("ConversationContext").GetProperty("metadata").GetProperty("previousRunId").GetGuid());
        Assert.Equal("ambiguous", Step("Clarification").GetProperty("status").GetString());
        var PathName = "/api/diagnostics/runs/" + Result.RunId;
        var Report = new ListeningReport(Trace.SessionId, [new(2000, "Clarification", 14998), new(4200, "unrelated", 12798)]);
        Assert.Equal(HttpStatusCode.BadRequest, (await Http.PostAsJsonAsync(PathName + "/listening", Report with { VoiceSessionId = Guid.NewGuid() })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Http.PostAsJsonAsync(PathName + "/listening", Report with { Events = [new(1, "arbitrary speech", 2)] })).StatusCode);
        (await Http.PostAsJsonAsync(PathName + "/listening", Report)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await Http.PostAsJsonAsync(PathName + "/listening", Report)).StatusCode);
        Assert.Equal(Report.Events, (await Http.GetFromJsonAsync<DiagnosticRun>(PathName))!.Listening);
        Assert.Single(Factory.Fake.Calls);
    }

    [Fact]
    public async Task TextStopBypassesBusyConversationAndCancelsOnlyItsSatellite()
    {
        await using var Factory = new TestApplication(Path.Combine(Path.GetTempPath(), "assister-tests", Guid.NewGuid().ToString()));
        using var Http = Factory.CreateClient();
        var Manager = Factory.Services.GetRequiredService<Assister.Satellites.SatelliteManager>();
        var Satellite = new StopSatellite();
        Manager.Register(Satellite);
        using var Active = new CancellationTokenSource();
        using var Other = new CancellationTokenSource();
        var Session = Guid.NewGuid();
        var OtherSession = Guid.NewGuid();
        Manager.BeginSession("test", Session, Active);
        Manager.BeginSession("other", OtherSession, Other);
        var Gate = Factory.Services.GetRequiredService<Assister.Conversations.ConversationLocks>().For("test");
        await Gate.WaitAsync();
        try
        {
            using var Timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var Response = await Http.PostAsJsonAsync("/api/test/message", new UserRequest("Please stop."), Timeout.Token);
            var Result = await Response.Content.ReadFromJsonAsync<RequestResult>(Timeout.Token);
            Assert.Equal("succeeded", Result!.Outcome);
            Assert.Equal("satellite-stop", Result.HandledBy);
            Assert.True(Active.IsCancellationRequested);
            Assert.False(Other.IsCancellationRequested);
            Assert.Equal("stop-playback", Assert.Single(Satellite.Events).Type);
            Assert.Empty(Factory.Fake.Calls);
        }
        finally
        {
            Gate.Release();
            Manager.EndSession("test", Session);
            Manager.EndSession("other", OtherSession);
        }
    }

    private sealed class StopSatellite : Assister.Satellites.ISatelliteConnection
    {
        public string SatelliteId => "test";
        public string Name => "Test";
        public string? Area => null;
        public List<Assister.Satellites.SatelliteEvent> Events { get; } = [];
        public IAsyncEnumerable<AudioChunk> ReceiveAudioAsync(CancellationToken Token) => throw new NotSupportedException();
        public Task SendAudioAsync(IAsyncEnumerable<AudioChunk> Audio, CancellationToken Token) => throw new NotSupportedException();
        public Task SendEventAsync(Assister.Satellites.SatelliteEvent Event, CancellationToken Token)
        {
            Events.Add(Event);
            return Task.CompletedTask;
        }
    }
    [Fact]
    public async Task TextEndpointExecutesDirectControlsAndRejectsInvalidRequests()
    {
        using var Parent = new Activity("shared-http-parent").Start();
        var Directory = Path.Combine(Path.GetTempPath(), "assister-tests", Guid.NewGuid().ToString());
        await using var Factory = new TestApplication(Directory);
        using var Http = Factory.CreateClient();
        var Response = await Http.PostAsJsonAsync("/api/test/message", new UserRequest("turn the light off", Area: "office"));
        Assert.Equal(HttpStatusCode.OK, Response.StatusCode);
        var Result = await Response.Content.ReadFromJsonAsync<RequestResult>();
        Assert.Equal("succeeded", Result!.Outcome);
        Assert.Equal("direct-intent", Result.HandledBy);
        Assert.Equal(["light.desk"], Result.EntityIds);
        Assert.Single(Factory.Fake.Calls);
        Assert.NotNull(Result.ConversationId);
        var FollowUp = await Http.PostAsJsonAsync("/api/test/message", new UserRequest("what is the state of light.desk"));
        Assert.Equal(Result.ConversationId, (await FollowUp.Content.ReadFromJsonAsync<RequestResult>())!.ConversationId);
        var OtherSatellite = await Http.PostAsJsonAsync("/api/test/message", new UserRequest("what is the state of light.desk", "other"));
        Assert.NotEqual(Result.ConversationId, (await OtherSatellite.Content.ReadFromJsonAsync<RequestResult>())!.ConversationId);
        var CrossSatellite = await Http.PostAsJsonAsync("/api/test/message", new UserRequest("hello", "other", ConversationId: Result.ConversationId));
        Assert.Equal(HttpStatusCode.BadRequest, CrossSatellite.StatusCode);

        Response = await Http.PostAsJsonAsync("/api/test/message", new UserRequest("set the light to 150 percent", Area: "office"));
        Assert.Equal(HttpStatusCode.BadRequest, Response.StatusCode);
        Response = await Http.PostAsJsonAsync("/api/test/message", new UserRequest(""));
        Assert.Equal(HttpStatusCode.BadRequest, Response.StatusCode);
        Response = await Http.PostAsJsonAsync("/api/test/message", new UserRequest("turn the kitchen light off", Area: "office"));
        Assert.Equal("unavailable", (await Response.Content.ReadFromJsonAsync<RequestResult>())!.Outcome);
        Assert.Single(Factory.Fake.Calls);
        var Runs = JsonDocument.Parse(await Http.GetStringAsync("/api/diagnostics/runs"));
        Assert.Equal(7, Runs.RootElement.GetArrayLength());
        Assert.Equal(7, Runs.RootElement.EnumerateArray().Select(Run => Run.GetProperty("runId").GetString()).Distinct().Count());
        var Run = JsonDocument.Parse(await Http.GetStringAsync("/api/diagnostics/runs/" + Result.RunId)).RootElement;
        Assert.Equal("debug", Run.GetProperty("source").GetString());
        Assert.Equal(Result.Response, Run.GetProperty("rawResponse").GetString());
        Assert.Equal(Result.SpokenResponse, Run.GetProperty("spokenResponse").GetString());
        Assert.Contains(Run.GetProperty("steps").EnumerateArray(), Step => Step.GetProperty("kind").GetString() == "ConversationContext");
        Assert.All(Run.GetProperty("steps").EnumerateArray(), Step =>
        {
            Assert.NotEqual("running", Step.GetProperty("status").GetString());
            Assert.True(Step.GetProperty("durationMilliseconds").GetDouble() >= 0);
            Assert.False(string.IsNullOrWhiteSpace(Step.GetProperty("summary").GetString()));
        });
        var Classification = Run.GetProperty("steps").EnumerateArray().Single(Step => Step.GetProperty("kind").GetString() == "IntentClassification");
        Assert.Equal("TurnPower", Classification.GetProperty("output").GetProperty("rule").GetString());
        Assert.Equal("light", Classification.GetProperty("output").GetProperty("target").GetString());
        var Resolution = Run.GetProperty("steps").EnumerateArray().Single(Step => Step.GetProperty("kind").GetString() == "EntityResolution");
        Assert.Equal("light.desk", Resolution.GetProperty("output").GetProperty("selected")[0].GetProperty("entityId").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Http.GetAsync("/api/diagnostics/runs/" + Run.GetProperty("runId").GetString())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Http.GetAsync("/api/diagnostics/runs/missing")).StatusCode);
    }

    [Fact]
    public async Task DebugLlmUsesToolsAndFollowUpsKeepConversationUntilExplicitReset()
    {
        var Directory = Path.Combine(Path.GetTempPath(), "assister-tests", Guid.NewGuid().ToString());
        await using var Factory = new TestApplication(Directory, true);
        using var Http = Factory.CreateClient();
        var First = await (await Http.PostAsJsonAsync("/api/test/message", new UserRequest("How hot did the office get this week?", "debug-ui-test", "office", NewConversation: true)))
            .Content.ReadFromJsonAsync<RequestResult>();
        Assert.Equal("language-model", First!.HandledBy);
        // The scripted model searches for office entities but never reads the requested history.
        Assert.Equal("unavailable", First.Outcome);
        Assert.DoesNotContain("warm", First.Response);
        var Run = JsonDocument.Parse(await Http.GetStringAsync("/api/diagnostics/runs/" + First.RunId)).RootElement;
        var Steps = Run.GetProperty("steps").EnumerateArray().ToArray();
        Assert.Equal("unmatched", Steps.Single(Step => Step.GetProperty("kind").GetString() == "IntentClassification").GetProperty("status").GetString());
        Assert.Contains(Steps, Step => Step.GetProperty("kind").GetString() == "ToolSelection");
        var Rounds = Steps.Where(Step => Step.GetProperty("kind").GetString() == "LanguageModel").ToArray();
        Assert.Equal(2, Rounds.Length);
        var Tool = Steps.Single(Step => Step.GetProperty("name").GetString() == "ha_search");
        Assert.Equal(Rounds[0].GetProperty("id").GetString(), Tool.GetProperty("parentId").GetString());
        Assert.Equal("office", Tool.GetProperty("input").GetProperty("query").GetString());
        Assert.Equal(JsonValueKind.Array, Tool.GetProperty("output").ValueKind);
        Assert.DoesNotContain(Steps, Step => Step.GetProperty("kind").GetString() is "SpeechToText" or "TextToSpeech" or "Playback");
        var FollowUp = await (await Http.PostAsJsonAsync("/api/test/message", new UserRequest("And now?", "debug-ui-test", "office", First.ConversationId)))
            .Content.ReadFromJsonAsync<RequestResult>();
        Assert.Equal(First.ConversationId, FollowUp!.ConversationId);
        Assert.NotEqual(First.RunId, FollowUp.RunId);
        Assert.Equal("succeeded", FollowUp.Outcome);
        var Reset = await (await Http.PostAsJsonAsync("/api/test/message", new UserRequest("Hello", "debug-ui-test", NewConversation: true)))
            .Content.ReadFromJsonAsync<RequestResult>();
        Assert.NotEqual(First.ConversationId, Reset!.ConversationId);
    }

    private sealed class TestApplication(string Directory, bool FakeLlm = false, bool CapturePayloads = true) : WebApplicationFactory<Program>
    {
        public FakeHomeAssistant Fake { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder Builder)
        {
            Builder.ConfigureAppConfiguration((_, Configuration) => Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Assister:DataPath"] = Directory,
                ["Diagnostics:CapturePayloads"] = CapturePayloads.ToString(),
                ["HomeAssistant:Url"] = "",
                ["LanguageModel:BaseUrl"] = "http://127.0.0.1:1/v1"
            }));
            Builder.ConfigureServices(Services =>
            {
                var Cache = new HomeAssistantStateCache();
                Cache.Load(JsonSerializer.Deserialize<JsonElement>("""[{"entity_id":"light.desk","state":"on","attributes":{"friendly_name":"Desk"}}]"""),
                    JsonSerializer.Deserialize<JsonElement>("{}"),
                    JsonSerializer.Deserialize<JsonElement>("""[{"entity_id":"light.desk","area_id":"office"}]"""),
                    JsonSerializer.Deserialize<JsonElement>("[]"), JsonSerializer.Deserialize<JsonElement>("""[{"area_id":"office","name":"Office"}]"""));
                Cache.SetStale(false);
                Services.RemoveAll<HomeAssistantStateCache>();
                Services.AddSingleton(Cache);
                Services.RemoveAll<IHomeAssistantClient>();
                Services.AddSingleton<IHomeAssistantClient>(Fake);
                if (FakeLlm)
                {
                    Services.RemoveAll<ILanguageModel>();
                    Services.AddSingleton<ILanguageModel>(new DebugModel());
                }
            });
        }
    }

    private sealed class DebugModel : ILanguageModel
    {
        private int Calls;
        public Task<LlmResponse> CompleteAsync(LlmRequest Request, CancellationToken Token)
            => Task.FromResult(++Calls == 1 ? new LlmResponse(null, [new("debug-search", new("ha_search", "{\"query\":\"office\",\"limit\":3}"))], "tool_calls")
                : new LlmResponse("The office is warm.", [], "stop"));
        public IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest Request, CancellationToken Token) => throw new NotSupportedException();
    }

    private sealed class FakeHomeAssistant : IHomeAssistantClient
    {
        public List<HomeAssistantControl> Calls { get; } = [];
        public Task ControlAsync(HomeAssistantControl Control, CancellationToken CancellationToken)
        {
            Calls.Add(Control);
            return Task.CompletedTask;
        }
    }
}
