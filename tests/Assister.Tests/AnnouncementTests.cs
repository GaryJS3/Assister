using Assister.Contracts;
using Assister.Satellites;
using Assister.Tools;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.FileProviders;
using Assister.Voice;

namespace Assister.Tests;

public sealed class AnnouncementTests
{
    [Fact]
    public async Task TypedOutcomesDistinguishClarificationValidationAndUnavailableDestination()
    {
        var Handler = new AnnouncementHandler(new SatelliteManager(), new Speech());
        Assert.Equal("ambiguous", (await Handler.ExecuteResultAsync("", null, new(), default)).Outcome);
        Assert.Equal("invalid-request", (await Handler.ExecuteResultAsync(new string('x', 501), null, new(), default)).Outcome);
        Assert.Equal("unavailable", (await Handler.ExecuteResultAsync("Hello", "all", new(), default)).Outcome);
        Assert.Null(await Handler.TryHandleResultAsync(new("what time is it", "test"), new(), default));
    }
    [Theory]
    [InlineData("acknowledge", true)]
    [InlineData("acknowledge alerts", true)]
    [InlineData("Please dismiss all satellite alerts.", true)]
    [InlineData("cancel my reminder", false)]
    [InlineData("what happens when I acknowledge alerts", false)]
    [InlineData("acknowledge the office alert", false)]
    public void GlobalAcknowledgementRequiresAnExplicitWholeCommand(string Text, bool Expected)
        => Assert.Equal(Expected, AnnouncementLevels.IsGlobalAcknowledgement(Text));

    [Fact]
    public async Task GlobalAcknowledgementClearsIndependentPendingOccurrencesOnly()
    {
        var (Manager, _, _) = Setup();
        foreach (var Id in new[] { "kitchen", "office" })
            await Manager.AnnounceAsync(Id, "Reminder", new Speech(), default, Importance: AnnouncementImportance.Acknowledge);
        Assert.Equal(2, await Manager.AcknowledgePendingAsync(default));
        Assert.Empty(Manager.PendingAnnouncementIds);
        Assert.Equal(0, await Manager.AcknowledgePendingAsync(default));
        await Manager.AnnounceAsync("kitchen", "Tomorrow", new Speech(), default, Importance: AnnouncementImportance.Acknowledge);
        Assert.Single(Manager.PendingAnnouncementIds);
    }

    [Theory]
    [InlineData(AnnouncementImportance.HighImportance, 9)]
    [InlineData(AnnouncementImportance.Alarm, 5)]
    public async Task UrgentLevelsAddBeepsAndHighImportanceSpeaksTwice(AnnouncementImportance Importance, int Chunks)
    {
        var Manager = new SatelliteManager(Tones: new ToneCatalog(new ToneEnvironment(), new ConfigurationBuilder().Build()));
        var Speaker = new Speaker("test", "Test");
        Manager.Register(Speaker);
        Manager.Update("test", State => State with { Capabilities = new() { AnnouncementPlayback = true } });
        Assert.True(await Manager.AnnounceAsync("test", "Hello", new Speech(), default, Importance: Importance));
        Assert.Equal(Chunks, Speaker.Audio.Count);
    }

    [Theory]
    [InlineData(AnnouncementImportance.Acknowledge, 600, 10)]
    [InlineData(AnnouncementImportance.Alarm, 10, 10)]
    public async Task RepeatsAtDeadlineUntilAcknowledged(AnnouncementImportance Importance, int Seconds, int ListenSeconds)
    {
        var Clock = new TestClock();
        var Manager = new SatelliteManager(Clock: Clock);
        var Speaker = new Speaker("test", "Test");
        Manager.Register(Speaker);
        Manager.Update("test", State => State with { Capabilities = new() { AnnouncementPlayback = true } });
        await Manager.AnnounceAsync("test", "Hello", new Speech(), default, Importance: Importance);
        Assert.True(Manager.IsAcknowledgementListening("test"));
        Clock.Advance(ListenSeconds);
        Assert.False(Manager.IsAcknowledgementListening("test"));
        Clock.Advance(Seconds - ListenSeconds - 1);
        await Manager.RepeatAnnouncementAsync("test", new Speech(), default);
        Assert.Single(Speaker.Events, Event => Event.Type == "announcement");
        Clock.Advance(1);
        await Manager.RepeatAnnouncementAsync("test", new Speech(), default);
        Assert.Equal(2, Speaker.Events.Count(Event => Event.Type == "announcement"));
        Assert.False(await Manager.AcknowledgeAsync("other", "stop", default));
        Assert.False(await Manager.AcknowledgeAsync("test", "turn on the lights", default));
        Assert.True(await Manager.AcknowledgeAsync("test", "I heard it", default));
        Clock.Advance(Seconds);
        await Manager.RepeatAnnouncementAsync("test", new Speech(), default);
        Assert.Empty(Manager.PendingAnnouncementIds);
        Assert.Equal(2, Speaker.Events.Count(Event => Event.Type == "announcement"));
    }

    [Theory]
    [InlineData("Acknowledged.", true)]
    [InlineData("please stop", true)]
    [InlineData("cancel", true)]
    [InlineData("heard", true)]
    [InlineData("got it", true)]
    [InlineData("understood", true)]
    [InlineData("dismiss", true)]
    [InlineData("unstoppable", false)]
    [InlineData("the herd is outside", false)]
    public void AcknowledgementUsesWholeWords(string Text, bool Expected) => Assert.Equal(Expected, AnnouncementLevels.IsAcknowledgement(Text));

    [Fact]
    public async Task ImportanceSurvivesDestinationSelection()
    {
        var (Manager, Kitchen, _) = Setup();
        var Handler = new AnnouncementHandler(Manager, new Speech());
        var Context = new DeviceConversationContext();
        await Handler.TryHandleAsync(new("announce alarm Dinner is ready", "client"), Context, default);
        Assert.Equal(AnnouncementImportance.Alarm, Context.Announcement!.Importance);
        await Handler.TryHandleAsync(new("Kitchen", "client"), Context, default);
        Assert.Contains("kitchen", Manager.PendingAnnouncementIds);
        Assert.Equal("Dinner is ready", Kitchen.Events.Single(Event => Event.Type == "announcement").Text);
        await Manager.StopAsync("kitchen", default);
        Assert.Empty(Manager.PendingAnnouncementIds);
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
        public void Advance(int Seconds) => Now = Now.AddSeconds(Seconds);
    }

    [Fact]
    public async Task MicrophoneRequestRunsAfterPlaybackReleasesSession()
    {
        var Manager = new SatelliteManager();
        var Listener = new ListeningSpeaker(Manager);
        Manager.Register(Listener);
        Manager.Update("listener", State => State with { Capabilities = new() { AnnouncementPlayback = true } });
        await Manager.AnnounceAsync("listener", "Hello", new Speech(), default, Importance: AnnouncementImportance.Acknowledge);
        Assert.InRange(Listener.Duration.TotalSeconds, 9, 10);
        Assert.False(Listener.BusyDuringListen);
        Assert.True(Manager.IsAcknowledgementListening("listener"));
    }

    private sealed class ListeningSpeaker(SatelliteManager Manager) : Speaker("listener", "Listener"), IAcknowledgementListener
    {
        public TimeSpan Duration { get; private set; }
        public bool BusyDuringListen { get; private set; }
        public Task ListenForAcknowledgementAsync(TimeSpan Duration, CancellationToken Token)
        {
            this.Duration = Duration;
            BusyDuringListen = Manager.IsBusy(SatelliteId);
            return Task.CompletedTask;
        }
    }
    [Fact]
    public async Task AnnouncementIncludesHelloSpeechAndGoodbyeInOnePlayback()
    {
        var Tones = new ToneCatalog(new ToneEnvironment(), new ConfigurationBuilder().Build());
        var Manager = new SatelliteManager(Tones: Tones);
        var Speaker = new Speaker("test", "Test");
        Manager.Register(Speaker);
        Manager.Update("test", State => State with { Capabilities = new() { AnnouncementPlayback = true } });
        Assert.True(await Manager.AnnounceAsync("test", "Hello", new Speech(), default));
        Assert.Equal(3, Speaker.Audio.Count);
        Assert.Equal(Tones.RenderFor("awake", Speaker.Audio[1]).Pcm.ToArray(), Speaker.Audio[0].Pcm.ToArray());
        Assert.Equal(2, Speaker.Audio[1].Pcm.Length);
        Assert.Equal(Tones.RenderFor("goodbye", Speaker.Audio[1]).Pcm.ToArray(), Speaker.Audio[2].Pcm.ToArray());
    }

    private sealed class ToneEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "Assister";
        public string ContentRootPath { get; set; } = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
    [Fact]
    public async Task RequestingSatelliteQueuesUntilVoiceSessionEnds()
    {
        var (Manager, Kitchen, _) = Setup();
        using var Services = new ServiceCollection().AddTransient<ITextToSpeechProvider, Speech>().BuildServiceProvider();
        using var Queue = new AnnouncementQueue(Manager, Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<AnnouncementQueue>.Instance);
        var Session = Guid.NewGuid();
        Manager.BeginSession("kitchen", Session);
        await Queue.StartAsync(default);
        try
        {
            var Handler = new AnnouncementHandler(Manager, new Speech(), Queue);
            var Response = await Handler.TryHandleAsync(new("announce to Kitchen: Hello", "kitchen"), new(), default);
            Assert.Contains("Queued", Response);
            Assert.Empty(Kitchen.Events);
            Manager.EndSession("kitchen", Session);
            await Kitchen.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("Hello", Kitchen.Events.Single(Event => Event.Type == "announcement").Text);
        }
        finally { await Queue.StopAsync(default); }
    }

    [Fact]
    public async Task MissingDestinationListsAllFirstAndSelectionKeepsMessage()
    {
        var (Manager, Kitchen, Office) = Setup();
        var Handler = new AnnouncementHandler(Manager, new Speech());
        var Context = new DeviceConversationContext();
        var Prompt = await Handler.TryHandleAsync(new("announce Dinner is ready", "client"), Context, default);
        Assert.Equal("Which satellite should receive the announcement?\n1. All satellites\n2. Kitchen\n3. Office", Prompt);
        Assert.Empty(Kitchen.Events);
        Assert.Empty(Office.Events);
        Assert.Contains("Announced on Kitchen", await Handler.TryHandleAsync(new("2", "client"), Context, default));
        Assert.Equal("Dinner is ready", Kitchen.Events.Single(Event => Event.Type == "announcement").Text);
        Assert.Empty(Office.Events);
        Assert.Null(Context.Announcement);
    }

    [Theory]
    [InlineData("announce to Kitchen: Hello", false)]
    [InlineData("broadcast to all satellites Hello", true)]
    [InlineData("announce on Kitchen that Hello", false)]
    [InlineData("announce Hello to Kitchen", false)]
    public async Task ExplicitDestinationsDeliver(string Command, bool All)
    {
        var (Manager, Kitchen, Office) = Setup();
        var Handler = new AnnouncementHandler(Manager, new Speech());
        Assert.Contains("Announced", await Handler.TryHandleAsync(new(Command, "client"), new(), default));
        Assert.Equal("Hello", Kitchen.Events.Single(Event => Event.Type == "announcement").Text);
        Assert.Equal(All, Office.Events.Any(Event => Event.Type == "announcement"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VolumeRestoresAfterPlaybackIncludingFailure(bool Fail)
    {
        var (Manager, Kitchen, _) = Setup();
        Kitchen.Fail = Fail;
        var Task = Manager.AnnounceAsync("kitchen", "Hello", new Speech(), default);
        if (Fail) await Assert.ThrowsAsync<IOException>(() => Task);
        else Assert.True(await Task);
        Assert.Equal(new[] { "set-volume", "announcement", "set-volume" }, Kitchen.Events.Select(Event => Event.Type));
        Assert.Equal("0.9", Kitchen.Events[0].Text);
        Assert.Equal("0.35", Kitchen.Events[^1].Text);
        Assert.False(Manager.IsBusy("kitchen"));
    }

    [Fact]
    public async Task UnknownVolumeAndBusyDevicesReportFailureWithoutClaimingSuccess()
    {
        var (Manager, Kitchen, _) = Setup();
        Manager.Update("kitchen", State => State with { CurrentVolume = null });
        Manager.BeginSession("office", Guid.NewGuid());
        var Response = await new AnnouncementHandler(Manager, new Speech()).ExecuteAsync("Hello", "all", new(), default);
        Assert.DoesNotContain("Announced", Response);
        Assert.Contains("Could not announce", Response);
        Assert.Empty(Kitchen.Events);
    }

    [Fact]
    public async Task ToolUsesSamePickerAndCannotRepeat()
    {
        var (Manager, Kitchen, _) = Setup();
        var Tool = new SatelliteAnnouncementTool(new(Manager, new Speech()));
        var Context = new ToolExecutionContext(new("Please make an announcement", "client"), [], Conversation: new());
        var Arguments = JsonSerializer.SerializeToElement(new { message = "Hello" });
        Assert.Contains("All satellites", await Tool.ExecuteAsync(Arguments, Context, default));
        Assert.NotNull(Context.Conversation!.Announcement);
        Assert.Contains("error", await Tool.ExecuteAsync(Arguments, Context, default));
        Assert.Empty(Kitchen.Events);
    }

    [Fact]
    public async Task UnrelatedTurnAndExpiredSelectionCannotResurrectAnnouncement()
    {
        var (Manager, Kitchen, _) = Setup();
        var Handler = new AnnouncementHandler(Manager, new Speech());
        var Context = new DeviceConversationContext();
        await Handler.TryHandleAsync(new("announce Hello", "client"), Context, default);
        Assert.Null(await Handler.TryHandleAsync(new("what time is it", "client"), Context, default));
        Assert.Null(await Handler.TryHandleAsync(new("Kitchen", "client"), Context, default));
        Context.Announcement = new("Hello", ["kitchen"], DateTimeOffset.UtcNow.AddMinutes(-6));
        Assert.Null(await Handler.TryHandleAsync(new("2", "client"), Context, default));
        Assert.Empty(Kitchen.Events);
    }

    [Theory]
    [InlineData(AnnouncementImportance.Acknowledge)]
    [InlineData(AnnouncementImportance.Alarm)]
    public async Task BroadcastAcknowledgementClearsAllRecipientsAndPreservesVoiceSession(AnnouncementImportance Importance)
    {
        var (Manager, _, _) = Setup();
        var Handler = new AnnouncementHandler(Manager, new Speech());
        await Handler.ExecuteAsync("Broadcast", "all", new(), default, Importance: Importance);
        Assert.Equal(2, Manager.PendingAnnouncementIds.Length);
        var VoiceSession = Guid.NewGuid();
        Assert.True(Manager.BeginSession("office", VoiceSession));
        Assert.True(await Manager.AcknowledgeAsync("office", "acknowledged", default));
        Assert.Empty(Manager.PendingAnnouncementIds);
        Assert.True(Manager.IsBusy("office"));
        Assert.False(Manager.IsStopRequested(VoiceSession));
        Assert.Contains(Manager.Events("kitchen"), Event => Event.Type == "Broadcast announcement acknowledged");
    }

    [Fact]
    public async Task SeparateAnnouncementsWithSameTextRemainIndependent()
    {
        var (Manager, _, _) = Setup();
        foreach (var Id in new[] { "kitchen", "office" })
            await Manager.AnnounceAsync(Id, "Same text", new Speech(), default, Importance: AnnouncementImportance.Alarm);
        Assert.True(await Manager.AcknowledgeAsync("office", "acknowledged", default));
        Assert.Equal(new[] { "kitchen" }, Manager.PendingAnnouncementIds);
    }

    [Fact]
    public async Task AcknowledgedBroadcastSkipsDelayedDeliveryAndDoesNotClearReplacement()
    {
        var (Manager, Kitchen, _) = Setup();
        var Broadcast = new SatelliteManager.AnnouncementBroadcast();
        await Manager.AnnounceAsync("office", "Broadcast", new Speech(), default,
            Importance: AnnouncementImportance.Alarm, Broadcast: Broadcast);
        Assert.True(await Manager.AcknowledgeAsync("office", "acknowledged", default));
        Assert.True(await Manager.AnnounceAsync("kitchen", "Broadcast", new Speech(), default,
            Importance: AnnouncementImportance.Alarm, Broadcast: Broadcast));
        Assert.Empty(Kitchen.Events);
        Assert.Empty(Manager.PendingAnnouncementIds);
        await Manager.AnnounceAsync("kitchen", "Replacement", new Speech(), default, Importance: AnnouncementImportance.Alarm);
        Assert.False(await Manager.AcknowledgeAsync("office", "acknowledged", default));
        Assert.Equal(new[] { "kitchen" }, Manager.PendingAnnouncementIds);
    }

    [Theory]
    [InlineData(AnnouncementImportance.Acknowledge)]
    [InlineData(AnnouncementImportance.Alarm)]
    public async Task ClearingOneBroadcastRecipientClearsPeersAndSkipsQueuedDelivery(AnnouncementImportance Importance)
    {
        var (Manager, Kitchen, Office) = Setup();
        var Broadcast = new SatelliteManager.AnnouncementBroadcast();
        foreach (var Id in new[] { "kitchen", "office" })
            Assert.True(await Manager.AnnounceAsync(Id, "Broadcast", new Speech(), default, Importance: Importance, Broadcast: Broadcast));
        var Unrelated = new Speaker("other", "Other");
        Manager.Register(Unrelated);
        Manager.Update("other", State => State with { Capabilities = new() { AnnouncementPlayback = true } });
        await Manager.AnnounceAsync("other", "Unrelated alarm", new Speech(), default, Importance: AnnouncementImportance.Alarm);
        Assert.True(await Manager.StopAsync("office", default));
        Assert.Equal(new[] { "other" }, Manager.PendingAnnouncementIds);
        Assert.False(Manager.IsAcknowledgementListening("kitchen"));
        Assert.Contains(Manager.Events("kitchen"), Event => Event.Type == "Broadcast occurrence superseded or cancelled");
        var Count = Kitchen.Events.Count;
        Assert.True(await Manager.AnnounceAsync("kitchen", "Queued broadcast", new Speech(), default, Importance: Importance, Broadcast: Broadcast));
        Assert.Equal(Count, Kitchen.Events.Count);
        Assert.DoesNotContain(Unrelated.Events, Event => Event.Type == "stop-playback");
        Assert.Contains(Office.Events, Event => Event.Type == "stop-playback");
    }

    private static (SatelliteManager, Speaker, Speaker) Setup()
    {
        var Manager = new SatelliteManager();
        var Kitchen = new Speaker("kitchen", "Kitchen");
        var Office = new Speaker("office", "Office");
        foreach (var Speaker in new[] { Kitchen, Office })
        {
            Manager.Register(Speaker);
            Manager.Update(Speaker.SatelliteId, State => State with { CurrentVolume = .35,
                Capabilities = new() { AnnouncementPlayback = true, VolumeControl = true } });
        }
        return (Manager, Kitchen, Office);
    }
    [Fact]
    public async Task BroadcastAndNotificationCancellationPreserveBothTimersOnSameSpeaker()
    {
        var (Manager, _, _) = Setup();
        var Broadcast = new SatelliteManager.AnnouncementBroadcast();
        var Notice = Guid.NewGuid();
        foreach (var Id in new[] { "office", "kitchen" })
            Assert.True(await Manager.AnnounceAsync(Id, "Reminder", new Speech(), default,
                Importance: AnnouncementImportance.Acknowledge, Broadcast: Broadcast));
        Assert.True(await Manager.AnnounceAsync("office", "Notice", new Speech(), default,
            Importance: AnnouncementImportance.Acknowledge, NotificationId: Notice));
        for (var Index = 0; Index < 2; Index++)
            Assert.True(await Manager.AnnounceAsync("office", "Timer", new Speech(), default, Importance: AnnouncementImportance.Alarm));
        Assert.True(await Manager.AcknowledgeAsync("kitchen", "dismiss", default));
        await Manager.StopNotificationAsync("office", Notice, default);
        Assert.Equal(new[] { "office" }, Manager.PendingAnnouncementIds);
        Assert.Equal(2, await Manager.AcknowledgePendingAsync(default));
        Assert.Empty(Manager.PendingAnnouncementIds);
    }

    [Theory]
    [InlineData("Acknowledge.")]
    [InlineData("Thanks.")]
    [InlineData("Thank you!")]
    [InlineData("Heard you.")]
    [InlineData("Stop.")]
    [InlineData("I heard you.")]
    public async Task ShortAcknowledgementsOnlyApplyToTheCurrentWindow(string Text)
    {
        var (Manager, _, Office) = Setup();
        foreach (var Name in new[] { "pasta", "eggs" })
            await Manager.AnnounceAsync("office", Name, new Speech(), default,
                Importance: AnnouncementImportance.Alarm, Target: new("timer", Name));
        var Sessions = Office.Events.Where(Event => Event.Type == "announcement").Select(Event => Event.SessionId).ToArray();
        Assert.False(await Manager.AcknowledgeAsync("office", Text, default, Sessions[0]));
        Assert.True(await Manager.AcknowledgeAsync("office", Text, default, Sessions[1]));
        Assert.False(await Manager.AcknowledgeAsync("office", Text, default, Sessions[1]));
        Assert.True(await Manager.AcknowledgeAsync("office", "dismiss the pasta timer", default));
    }

    [Fact]
    public async Task NamedDismissalUsesTheWholeNameAndTypeAndNeverFallsBackToTheLatest()
    {
        var (Manager, _, _) = Setup();
        foreach (var Target in new AlertTarget[] { new("timer", "green tea"), new("reminder", "Green Tea"),
            new("timer", "rice"), new("timer", "rice"), new("reminder", "take my vitamins") })
            await Manager.AnnounceAsync("office", Target.Name, new Speech(), default,
                Importance: AnnouncementImportance.Acknowledge, Target: Target);
        Assert.False(await Manager.AcknowledgeAsync("office", "dismiss green tea", default));
        Assert.False(await Manager.AcknowledgeAsync("office", "dismiss tea timer", default));
        Assert.False(await Manager.AcknowledgeAsync("office", "stop the rice timer", default));
        Assert.False(await Manager.AcknowledgeAsync("office", "do not stop the green tea timer", default));
        Assert.True(await Manager.AcknowledgeAsync("office", "Please dismiss the green tea timer.", default));
        Assert.True(await Manager.AcknowledgeAsync("office", "dismiss reminder green tea", default));
        Assert.True(await Manager.AcknowledgeAsync("office", "dismiss the reminder to take my vitamins", default));
        Assert.Equal(2, await Manager.AcknowledgePendingAsync(default));
    }

    private sealed class Speech : ITextToSpeechProvider
    {
        public async IAsyncEnumerable<AudioChunk> SynthesizeAsync(string Text, TextToSpeechOptions Options,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken Token)
        { await Task.Yield(); yield return new(new byte[2], 16000, 2, 1); }
    }
    private class Speaker(string Id, string Label) : ISatelliteConnection
    {
        public string SatelliteId => Id;
        public string Name => Label;
        public string? Area => null;
        public bool Fail { get; set; }
        public List<SatelliteEvent> Events { get; } = [];
        public List<AudioChunk> Audio { get; } = [];
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IAsyncEnumerable<AudioChunk> ReceiveAudioAsync(CancellationToken Token) => throw new NotSupportedException();
        public async Task SendAudioAsync(IAsyncEnumerable<AudioChunk> Chunks, CancellationToken Token)
        { await foreach (var Chunk in Chunks.WithCancellation(Token)) { Audio.Add(Chunk); } if (Fail) throw new IOException(); }
        public Task SendEventAsync(SatelliteEvent Event, CancellationToken Token)
        {
            Events.Add(Event);
            if (Event.Type == "set-volume" && Event.Text == "0.35") Completed.TrySetResult();
            return Task.CompletedTask;
        }
    }
}
