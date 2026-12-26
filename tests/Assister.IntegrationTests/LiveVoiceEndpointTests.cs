using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using Assister.Contracts;
using Assister.Llm;
using Assister.Tools;
using System.Text.Json;
using Assister.Voice;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Assister.IntegrationTests;

public sealed class LiveVoiceEndpointTests
{
    private const string Key = "office-test-host-local-credential-xxxxxxxx";
    private const string Satellite = "echomuse-mic";
    private static UserRequest Turn(string Message, Guid? Conversation = null) => new(Message, Satellite, "office",
        Conversation, NewConversation: Conversation == null)
        { VoiceTrace = new(Guid.NewGuid(), 1, 2, Message, Message, Message, "en", 10) };

    [Fact]
    public async Task LongPlaybackRestartsLifetimeOnceOnlyForMatchingRoomConversationAndRun()
    {
        await using var App = new Host();
        using var Http = App.CreateClient();
        var Live = new LiveAssistantCoordinator(Http, NullLogger<LiveAssistantCoordinator>.Instance, Options: new(Key));
        var First = await Live.ProcessAsync(Turn("What time is it?"), default);
        Assert.Equal("succeeded", First.Outcome);
        var Id = First.ConversationId!.Value;
        App.Clock.Advance(35);
        using var Anonymous = await Http.PostAsJsonAsync("/api/office/playback", new { ConversationId = Id, First.RunId, SatelliteId = Satellite });
        Assert.Equal(HttpStatusCode.Forbidden, Anonymous.StatusCode);
        var WrongDevice = await Assert.ThrowsAsync<HttpRequestException>(() => Live.ReportPlaybackAsync(Id, First.RunId, "echomuse-peer"));
        Assert.Equal(HttpStatusCode.Forbidden, WrongDevice.StatusCode);
        var WrongRun = await Assert.ThrowsAsync<HttpRequestException>(() => Live.ReportPlaybackAsync(Id, Guid.NewGuid(), Satellite));
        Assert.Equal(HttpStatusCode.Conflict, WrongRun.StatusCode);
        var WrongConversation = await Assert.ThrowsAsync<HttpRequestException>(() => Live.ReportPlaybackAsync(Guid.NewGuid(), First.RunId, Satellite));
        Assert.Equal(HttpStatusCode.Conflict, WrongConversation.StatusCode);
        await Live.ReportPlaybackAsync(Id, First.RunId, Satellite);
        App.Clock.Advance(2);
        var Replay = await Assert.ThrowsAsync<HttpRequestException>(() => Live.ReportPlaybackAsync(Id, First.RunId, Satellite));
        Assert.Equal(HttpStatusCode.Conflict, Replay.StatusCode);
        var Next = await Live.ProcessAsync(Turn("What is the date?", Id), default);
        Assert.Equal(Id, Next.ConversationId);
        var Late = await Assert.ThrowsAsync<HttpRequestException>(() => Live.ReportPlaybackAsync(Id, First.RunId, Satellite));
        Assert.Equal(HttpStatusCode.Conflict, Late.StatusCode);
        App.Clock.Advance(35);
        Assert.NotEqual(Id, (await Live.ProcessAsync(Turn("What time is it?", Id), default)).ConversationId);
    }

    [Fact]
    public async Task DebugTurnsCannotBeExtendedAndAuthenticatedTurnsCannotChangeRoom()
    {
        await using var App = new Host();
        using var Http = App.CreateClient();
        var Legacy = new LiveAssistantCoordinator(Http, NullLogger<LiveAssistantCoordinator>.Instance);
        var Live = new LiveAssistantCoordinator(Http, NullLogger<LiveAssistantCoordinator>.Instance, Options: new(Key));
        var First = await Legacy.ProcessAsync(Turn("What time is it?"), default);
        var Replay = await Assert.ThrowsAsync<HttpRequestException>(() => Live.ReportPlaybackAsync(First.ConversationId!.Value, First.RunId, Satellite));
        Assert.Equal(HttpStatusCode.Conflict, Replay.StatusCode);
        var Denied = await Live.ProcessAsync(Turn("What time is it?") with { Area = "kitchen" }, default);
        Assert.Equal("unavailable", Denied.Outcome);
    }

    [Fact]
    public async Task NativeRouteRequiresHostCredentialAndVoiceTrace()
    {
        await using var App = new Host();
        using var Http = App.CreateClient();
        var TurnRequest = Turn("What time is it?") with { SatelliteId = "echomuse-peer", Area = "kitchen" };
        Assert.Equal(HttpStatusCode.Forbidden, (await Http.PostAsJsonAsync("/api/native/message", TurnRequest)).StatusCode);
        Http.DefaultRequestHeaders.Add("X-Office-Token", Key);
        var InvalidTrace = Turn("What time is it?") with { VoiceTrace = new(Guid.Empty, 1, 2, "input", "input", "input", "en", 2) };
        Assert.Equal(HttpStatusCode.Forbidden, (await Http.PostAsJsonAsync("/api/test/message", InvalidTrace)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Http.PostAsJsonAsync("/api/native/message", TurnRequest with { VoiceTrace = null })).StatusCode);
    }

    [Fact]
    public async Task ApprovedAnswerReachesHostBeforeCompletionWithoutRepeatingText()
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var App = new Host(Forecast: true);
        using var Http = App.CreateClient();
        var Live = new LiveAssistantCoordinator(Http, NullLogger<LiveAssistantCoordinator>.Instance, Options: new(Key));
        var Early = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var Parts = new List<string>();
        var Reply = Live.ProcessStreamingAsync(Turn("What's the weather forecast tomorrow?"), (Text, Token) =>
        {
            Parts.Add(Text);
            Early.TrySetResult();
            return Task.CompletedTask;
        }, Deadline.Token);
        try
        {
            await Early.Task.WaitAsync(Deadline.Token);
            Assert.False(Reply.IsCompleted);
            Assert.Equal("Mostly sunny. ", Assert.Single(Parts));
        }
        finally { App.Model.Release.TrySetResult(); }
        var Result = await Reply;
        Assert.Equal("succeeded", Result.Outcome);
        Assert.Equal("Mostly sunny. Light wind.", Result.Response);
        Assert.Equal(Result.Response, string.Concat(Parts));
        Assert.True(Result.FollowUp!.Valid());
        Assert.Equal(2, App.Model.Calls);
        await Live.ReportPlaybackAsync(Result.ConversationId!.Value, Result.RunId, Satellite);
    }

    [Fact]
    public async Task ToolCapableProseStaysBufferedUntilTheAuthoritativeResult()
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var App = new Host();
        using var Http = App.CreateClient();
        var Live = new LiveAssistantCoordinator(Http, NullLogger<LiveAssistantCoordinator>.Instance, Options: new(Key));
        var Parts = new List<string>();
        var Reply = Live.ProcessStreamingAsync(Turn("Describe a galaxy"), (Text, Token) =>
        {
            Parts.Add(Text);
            return Task.CompletedTask;
        }, Deadline.Token);
        await App.Model.Blocked.Task.WaitAsync(Deadline.Token);
        App.Model.Release.TrySetResult();
        var Result = await Reply;
        Assert.Equal("Stars shine. Galaxies spin.", Assert.Single(Parts));
        Assert.Equal(Result.Response, Parts.Single());
        Assert.Equal(1, App.Model.Calls);
    }

    [Fact]
    public async Task InterruptionCancelsControllerStreamWithoutReplayingTheRequest()
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var Cancellation = CancellationTokenSource.CreateLinkedTokenSource(Deadline.Token);
        await using var App = new Host(Forecast: true);
        using var Http = App.CreateClient();
        var Live = new LiveAssistantCoordinator(Http, NullLogger<LiveAssistantCoordinator>.Instance, Options: new(Key));
        var Reply = Live.ProcessStreamingAsync(Turn("What's the weather forecast tomorrow?"), (Text, Token) =>
        {
            Cancellation.Cancel();
            return Task.CompletedTask;
        }, Cancellation.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Reply);
        await App.Model.Stopped.Task.WaitAsync(Deadline.Token);
        Assert.Equal(2, App.Model.Calls);
    }

    private sealed class ClockSource : TimeProvider
    {
        private DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
        public void Advance(int Seconds) => Now = Now.AddSeconds(Seconds);
    }

    private sealed class Host(bool Forecast = false) : WebApplicationFactory<Program>
    {
        public ClockSource Clock { get; } = new();
        public ModelStream Model { get; } = new(Forecast);
        protected override void ConfigureWebHost(IWebHostBuilder Builder)
        {
            Builder.ConfigureAppConfiguration((_, Config) => Config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Assister:DataPath"] = Path.Combine(Path.GetTempPath(), "assister-tests", Guid.NewGuid().ToString()),
                ["HomeAssistant:Url"] = "", ["LanguageModel:BaseUrl"] = "http://127.0.0.1:1/v1",
                ["OfficeOutput:Token"] = Key, ["OfficeOutput:DeviceId"] = "mic"
            }));
            Builder.ConfigureServices(Services =>
            {
                Services.AddSingleton<TimeProvider>(Clock);
                Services.AddSingleton<ILanguageModel>(Model);
                if (Forecast)
                {
                    Services.RemoveAll<IAssisterTool>();
                    Services.AddSingleton<IAssisterTool>(new ForecastSource());
                }
            });
        }
    }

    private sealed class ForecastSource : IAssisterTool
    {
        public LlmTool Definition => new(new("weather_forecast", "Test forecast",
            JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{}}""")));
        public bool StateChanging => false;
        public Task<string> ExecuteAsync(JsonElement Arguments, ToolExecutionContext Context, CancellationToken CancellationToken)
            => Task.FromResult("""{"forecast":"Mostly sunny. Light wind."}""");
    }

    private sealed class ModelStream(bool Forecast) : ILanguageModel
    {
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public Task<LlmResponse> CompleteAsync(LlmRequest Request, CancellationToken Token) => throw new NotSupportedException();
        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest Request, [EnumeratorCancellation] CancellationToken Token)
        {
            Calls++;
            if (Forecast && Calls == 1)
            {
                yield return new(TextDelta: "Heavy rain. ");
                yield return new(TextDelta: "Hail.");
                yield return new(Completed: new(null, [new("forecast", new("weather_forecast", "{}"))], "tool_calls"));
                yield break;
            }
            if (Forecast) Assert.Contains(Request.Messages, Row => Row.Role == "tool" && Row.Content!.Contains("Mostly sunny"));
            yield return new(TextDelta: Forecast ? "Mostly " : "Stars ");
            yield return new(TextDelta: Forecast ? "sunny. " : "shine. ");
            Blocked.TrySetResult();
            try { await Release.Task.WaitAsync(Token); }
            finally { Stopped.TrySetResult(); }
            yield return new(TextDelta: Forecast ? "Light wind." : "Galaxies spin.");
            yield return new(Completed: new(Forecast ? "Mostly sunny. Light wind." : "Stars shine. Galaxies spin.", [], "stop"));
        }
    }
}
