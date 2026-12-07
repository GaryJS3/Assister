using Assister.Contracts;
using Assister.Satellites;
using Assister.Voice;
using Microsoft.Extensions.Configuration;

namespace Assister.Tests;

public sealed class VoicePipelineTests
{
    [Theory]
    [InlineData(false, "background speech", "ignored")]
    [InlineData(false, "I heard it", "acknowledged")]
    [InlineData(true, "unused", "no-speech")]
    public async Task RepeatedAcknowledgementTurnsStayQuiet(bool Empty, string Text, string Expected)
    {
        var Config = new ConfigurationBuilder().Build();
        var Catalog = new ToneCatalog(new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { ContentRootPath = AppContext.BaseDirectory }, Config);
        var Satellite = new FakeSatellite { Catalog = Catalog, EmptyAudio = Empty };
        var Manager = new SatelliteManager();
        Manager.Register(Satellite);
        Manager.Update("bedroom", State => State with { Capabilities = new() { AnnouncementPlayback = true } });
        await Manager.AnnounceAsync("bedroom", "74 degrees Fahrenheit", new FakeTts(), default, Importance: AnnouncementImportance.Acknowledge);
        var Coordinator = new FakeCoordinator();
        for (var Attempt = 0; Attempt < (Expected == "acknowledged" ? 1 : 3); Attempt++)
        {
            var Result = await new VoicePipeline(new FakeStt(Fail: Empty, Text: Text), new FakeTts(), Coordinator, Manager, Config, Tones: Catalog)
                .RunAsync(Satellite, null, default);
            Assert.Equal(Expected, Result.Outcome);
        }
        Assert.Equal(Expected == "acknowledged" ? new[] { "confirmed" } : [], Satellite.ToneNames);
        Assert.Null(Coordinator.Request);
        Assert.Equal(Expected != "acknowledged", Manager.PendingAnnouncementIds.Length > 0);
        Assert.Equal(0, Manager.ActiveSessionCount);
    }

    [Theory]
    [InlineData("turn on the lights", "ignored")]
    [InlineData("I heard it", "acknowledged")]
    public async Task AcknowledgementWindowNeverRoutesCommands(string Text, string Expected)
    {
        var Satellite = new FakeSatellite();
        var Manager = new SatelliteManager();
        Manager.Register(Satellite);
        Manager.Update("bedroom", State => State with { Capabilities = new() { AnnouncementPlayback = true } });
        await Manager.AnnounceAsync("bedroom", "74 degrees Fahrenheit", new FakeTts(), default,
            Importance: AnnouncementImportance.Acknowledge);
        var Coordinator = new FakeCoordinator();
        var Result = await new VoicePipeline(new FakeStt(Text: Text), new FakeTts(), Coordinator, Manager,
            new ConfigurationBuilder().Build()).RunAsync(Satellite, null, default);
        Assert.Equal(Expected, Result.Outcome);
        Assert.Null(Coordinator.Request);
        Assert.Equal(Expected != "acknowledged", Manager.PendingAnnouncementIds.Length > 0);
        Assert.False(Manager.IsBusy("bedroom"));
    }
    [Fact]
    public async Task BufferedVoiceRetainsInputAndOutputUnderTheExactRun()
    {
        var Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "assister-capture-" + Guid.NewGuid());
        var Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Assister:DataPath"] = Path }).Build();
        using var Runs = new Assister.Diagnostics.RunStore();
        using var Audio = new Assister.Diagnostics.RunAudioStore(Config, Microsoft.Extensions.Logging.Abstractions.NullLogger<Assister.Diagnostics.RunAudioStore>.Instance);
        var Satellite = new FakeSatellite();
        var Manager = new SatelliteManager(); Manager.Register(Satellite);
        var Result = await new VoicePipeline(new FakeStt(), new FakeTts(), new FakeCoordinator(), Manager, Config, Runs, RunAudio: Audio)
            .RunAsync(Satellite, null, default);
        Assert.Equal("succeeded", Result.Outcome);
        var Run = Assert.Single(Runs.Snapshot());
        Assert.Equal("available", Audio.Info(Run.RunId, "input").State);
        Assert.Equal("available", Audio.Info(Run.RunId, "output").State);
        Assert.NotNull(Audio.Get(Run.RunId, "input"));
        Assert.NotNull(Audio.Get(Run.RunId, "output"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ToneFeedbackIsOrderedAndFailureDoesNotPreventResponse(bool FailTone)
    {
        var Config = new ConfigurationBuilder().Build();
        var Catalog = new ToneCatalog(new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { ContentRootPath = AppContext.BaseDirectory }, Config);
        var Satellite = new FakeSatellite { Catalog = Catalog, FailTone = FailTone };
        var Manager = new SatelliteManager();
        Manager.Register(Satellite);
        var Result = await new VoicePipeline(new FakeStt(), new FakeTts(), new FakeCoordinator(), Manager, Config, Tones: Catalog)
            .RunAsync(Satellite, null, CancellationToken.None);
        Assert.Equal("succeeded", Result.Outcome);
        Assert.Equal(1, Satellite.AudioChunks);
        Assert.Equal(FailTone ? ["awake"] : new[] { "awake", "confirmed", "done", "goodbye" }, Satellite.ToneNames);
        Assert.Equal(0, Manager.ActiveSessionCount);
    }

    [Theory]
    [InlineData("Stop.")]
    [InlineData("please cancel!")]
    [InlineData("stop talking")]
    [InlineData("What? Canceled.")]
    [InlineData("Actually, cancel please.")]
    [InlineData("Cancelled.")]
    [InlineData("Jarvis, cancel.")]
    [InlineData("Oh, cancel. Sorry, I got distracted.")]
    public async Task SpokenStopIsSilentAndNeverRoutes(string Transcript)
    {
        var Satellite = new FakeSatellite();
        var Manager = new SatelliteManager();
        Manager.Register(Satellite);
        var Coordinator = new FakeCoordinator();
        var Result = await new VoicePipeline(new FakeStt(Text: Transcript), new FakeTts(), Coordinator, Manager,
            new ConfigurationBuilder().Build()).RunAsync(Satellite, null, CancellationToken.None);
        Assert.Equal("cancelled", Result.Outcome);
        Assert.Null(Coordinator.Request);
        Assert.Equal(0, Satellite.AudioChunks);
        Assert.Contains(Satellite.Events, Event => Event.Type == "stop-playback");
        Assert.Equal(0, Manager.ActiveSessionCount);
        Assert.Equal(VoiceSessionState.Cancelled, Manager.State("bedroom").Activity);
    }

    [Theory]
    [InlineData("cancel the tea timer")]
    [InlineData("stop the kitchen fan")]
    [InlineData("when does the rain stop?")]
    [InlineData("What timers were canceled?")]
    [InlineData("cancel the kitchen timer please")]
    [InlineData("Do not stop talking")]
    public void StopMatchingDoesNotConsumeOtherRequests(string Text) => Assert.False(StopCommands.IsStop(Text));

    [Theory]
    [InlineData("cancel my reminder")]
    [InlineData("Jarvis, cancel my reminder")]
    [InlineData("Oh, cancel my reminder. Sorry, I got distracted.")]
    public async Task ReminderCancellationStillRoutes(string Transcript)
    {
        var Satellite = new FakeSatellite();
        var Manager = new SatelliteManager();
        Manager.Register(Satellite);
        var Coordinator = new FakeCoordinator();
        var Result = await new VoicePipeline(new FakeStt(Text: Transcript), new FakeTts(), Coordinator, Manager,
            new ConfigurationBuilder().Build()).RunAsync(Satellite, null, CancellationToken.None);
        Assert.Equal("succeeded", Result.Outcome);
        Assert.Equal(Transcript, Coordinator.Request?.Message);
    }

    [Fact]
    public async Task StopDuringAnnouncementSynthesisCancelsWorkAndReleasesSatellite()
    {
        var Manager = new SatelliteManager();
        var Satellite = new FakeSatellite();
        Manager.Register(Satellite);
        Manager.Update("bedroom", State => State with { Capabilities = new() { AnnouncementPlayback = true } });
        var Tts = new BlockingTts();
        var Work = Manager.AnnounceAsync("bedroom", "Test", Tts, CancellationToken.None);
        await Tts.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(await Manager.StopAsync("bedroom", CancellationToken.None));
        Assert.True(await Work.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Contains(Manager.Events("bedroom"), Event => Event.Type == "Announcement cancelled");
        Assert.Equal(0, Manager.ActiveSessionCount);
        Assert.Equal(0, Satellite.AudioChunks);
        var Next = Guid.NewGuid();
        Assert.True(Manager.BeginSession("bedroom", Next));
        Manager.EndSession("bedroom", Next);
    }

    private sealed class BlockingTts : ITextToSpeechProvider
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async IAsyncEnumerable<AudioChunk> SynthesizeAsync(string Text, TextToSpeechOptions Options,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken Token)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, Token);
            yield break;
        }
    }
    [Fact]
    public async Task SuccessfulVoiceRunUsesSharedRoutingAndRetainsConversation()
    {
        var Satellite = new FakeSatellite();
        var Coordinator = new FakeCoordinator();
        var Manager = new SatelliteManager();
        var Result = await new VoicePipeline(new FakeStt(), new FakeTts(), Coordinator, Manager, new ConfigurationBuilder().Build())
            .RunAsync(Satellite, null, CancellationToken.None);
        Assert.Equal("succeeded", Result.Outcome);
        Assert.Equal("bedroom", Coordinator.Request!.SatelliteId);
        Assert.Equal("Bedroom", Coordinator.Request.Area);
        Assert.Equal(Result.Request!.ConversationId, Result.Session.ConversationId);
        Assert.Equal(1, Satellite.AudioChunks);
        Assert.Contains(Satellite.Events, Event => Event.Type == "response" && Event.Text == "74°F");
        Assert.Equal(0, Manager.ActiveSessionCount);
    }

    [Fact]
    public async Task SttFailureCannotInvokeRoutingAndTtsFailureKeepsCompletedText()
    {
        var Manager = new SatelliteManager();
        var Coordinator = new FakeCoordinator();
        var Config = new ConfigurationBuilder().Build();
        var Result = await new VoicePipeline(new FakeStt(true), new FakeTts(), Coordinator, Manager, Config).RunAsync(new FakeSatellite(), null, CancellationToken.None);
        Assert.Equal("stt-failed", Result.Outcome);
        Assert.Null(Coordinator.Request);
        Result = await new VoicePipeline(new FakeStt(), new FakeTts(true), Coordinator, Manager, Config).RunAsync(new FakeSatellite(), null, CancellationToken.None);
        Assert.Equal("tts-failed", Result.Outcome);
        Assert.Equal("74°F", Result.Request!.Response);
        Assert.Equal(0, Manager.ActiveSessionCount);
    }

    private sealed class FakeCoordinator : IRequestCoordinator
    {
        public UserRequest? Request { get; private set; }
        public Task<RequestResult> ProcessAsync(UserRequest Value, CancellationToken CancellationToken)
        {
            Request = Value;
            return Task.FromResult(new RequestResult("74°F", Guid.NewGuid(), "direct-intent", Guid.NewGuid(), "succeeded", [], 1, 1));
        }
    }
    private sealed class FakeStt(bool Fail = false, string Text = "what is the temperature in the bedroom") : ISpeechToTextProvider
    {
        public async Task<TranscriptionResult> TranscribeAsync(IAsyncEnumerable<AudioChunk> Audio, SpeechToTextOptions Options, CancellationToken CancellationToken)
        {
            await foreach (var _ in Audio.WithCancellation(CancellationToken)) { }
            if (Fail) { throw new IOException(); }
            return new(Text, "en");
        }
    }
    private sealed class FakeTts(bool Fail = false) : ITextToSpeechProvider
    {
        public async IAsyncEnumerable<AudioChunk> SynthesizeAsync(string Text, TextToSpeechOptions Options,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken CancellationToken)
        {
            await Task.Yield();
            if (Fail) { throw new IOException(); }
            Assert.Equal("74 degrees Fahrenheit", Text);
            yield return new(new byte[2], 16000, 2, 1);
        }
    }
    private sealed class FakeSatellite : ISatelliteConnection, ITonePlayback
    {
        public ToneCatalog? Catalog { get; init; }
        public bool FailTone { get; init; }
        public bool EmptyAudio { get; init; }
        public List<string> ToneNames { get; } = [];
        public async Task PlayToneAsync(IAsyncEnumerable<AudioChunk> Audio, CancellationToken Token)
        {
            await foreach (var Chunk in Audio.WithCancellation(Token))
                ToneNames.Add(ToneCatalog.Names.Single(Name => ToneCatalog.Render(Catalog!.Read(Name)).Pcm.Span.SequenceEqual(Chunk.Pcm.Span)));
            if (FailTone) { throw new IOException("Feedback unavailable"); }
        }
        public string SatelliteId => "bedroom";
        public string Name => "Bedroom";
        public string? Area => "Bedroom";
        public List<SatelliteEvent> Events { get; } = [];
        public int AudioChunks { get; private set; }
        public async IAsyncEnumerable<AudioChunk> ReceiveAudioAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken CancellationToken)
        {
            await Task.Yield();
            if (!EmptyAudio) yield return new(new byte[2], 16000, 2, 1);
        }
        public async Task SendAudioAsync(IAsyncEnumerable<AudioChunk> Audio, CancellationToken CancellationToken)
        {
            await foreach (var _ in Audio.WithCancellation(CancellationToken)) { AudioChunks++; }
        }
        public Task SendEventAsync(SatelliteEvent Event, CancellationToken CancellationToken)
        {
            Events.Add(Event);
            return Task.CompletedTask;
        }
    }
}
