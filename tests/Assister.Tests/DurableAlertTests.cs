using System.Runtime.CompilerServices;
using Assister.Contracts;
using Assister.Interactions;
using Assister.Modules.Reminders;
using Assister.Modules.Timers;
using Assister.Persistence;
using Assister.Satellites;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Assister.Tests;

public sealed class DurableAlertTests : IAsyncLifetime
{
    private readonly string PathName = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
    private readonly TestClock Clock = new();
    private readonly Speech Audio = new();
    private readonly Speaker Office = new("office");
    private readonly Speaker Kitchen = new("kitchen");
    private ServiceProvider Provider = null!;
    private IServiceScope Scope = null!;
    private LocalStore Store = null!;
    private SatelliteManager Manager = null!;
    private NotificationStore? Notifications;

    public async Task InitializeAsync()
    {
        var Services = new ServiceCollection();
        if (Notifications != null) Services.AddSingleton(Notifications);
        Provider = Services
            .AddDbContext<AssisterDbContext>(Options => Options.UseSqlite($"Data Source={PathName};Pooling=false"))
            .AddSingleton<TimeProvider>(Clock)
            .AddScoped<LocalStore>()
            .AddSingleton<AlertLedger>()
            .AddSingleton<SatelliteManager>()
            .BuildServiceProvider();
        Scope = Provider.CreateScope();
        await Scope.ServiceProvider.GetRequiredService<AssisterDbContext>().Database.MigrateAsync();
        Store = Scope.ServiceProvider.GetRequiredService<LocalStore>();
        Manager = Provider.GetRequiredService<SatelliteManager>();
        Manager.RestoreAlerts();
    }

    private async Task RestartAsync()
    {
        Scope.Dispose();
        await Provider.DisposeAsync();
        await InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        Scope.Dispose();
        await Provider.DisposeAsync();
        File.Delete(PathName);
    }

    private void Connect(Speaker Speaker)
    {
        Assert.True(Manager.Register(Speaker));
        Manager.Update(Speaker.SatelliteId, State => State with { Capabilities = new() { AnnouncementPlayback = true } });
    }

    private Task TimersAsync() =>
        new TimerExpiryService(null!, Manager, NullLogger<TimerExpiryService>.Instance).TickAsync(Store, Audio, default);

    private Task RemindersAsync() =>
        new ReminderScheduler(null!, Manager, NullLogger<ReminderScheduler>.Instance).TickAsync(Store, Audio, Clock.GetUtcNow(), default);

    [Fact]
    public async Task SnoozedTimerRetainsDeadlineAndDismissalButNeverAListeningGrant()
    {
        await Store.ExecuteAsync("INSERT INTO Timers VALUES('1','pasta','office',NULL,NULL,0,1,'active')", default);
        Connect(Office);
        Office.Fail = true;
        await TimersAsync();
        Assert.Empty(await Store.QueryAsync("SELECT * FROM PendingAlerts", default));
        Office.Fail = false;
        await TimersAsync();
        var Session = Assert.Single(Office.Events).SessionId;
        Assert.True(Manager.IsAcknowledgementListening("office"));
        Assert.False(await Manager.HandleAlertWindowAsync("office", "snooze that for two minutes", default, Guid.NewGuid()));
        Assert.True(await Manager.HandleAlertWindowAsync("office", "snooze that for two minutes", default, Session));
        Assert.False(Manager.IsAcknowledgementListening("office"));
        await RestartAsync();
        Assert.False(await Manager.AcknowledgeAsync("office", "stop", default, Session));
        Assert.Contains("office", Manager.PendingAnnouncementIds);
        Clock.Advance(119);
        Connect(Office);
        await TimersAsync();
        await Manager.RepeatAnnouncementAsync("office", Audio, default);
        Assert.Single(Office.Events);
        Clock.Advance(1);
        await Manager.RepeatAnnouncementAsync("office", Audio, default);
        Assert.Equal(2, Office.Events.Count);
        await RestartAsync();
        Assert.False(Manager.IsAcknowledgementListening("office"));
        Assert.True(await Manager.AcknowledgeAsync("office", "dismiss the pasta timer", default));
        await RestartAsync();
        Assert.Empty(Manager.PendingAnnouncementIds);
        Assert.Single(await Store.QueryAsync("SELECT * FROM Timers WHERE Status='completed'", default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestoredBroadcastDismissalClearsDeliveredAndOfflinePeersImmediately(bool Stop)
    {
        foreach (var Id in new[] { "office", "kitchen", "offline" })
            await Store.ExecuteAsync("INSERT INTO Satellites VALUES($p0,$p0,NULL,'test','',1,'','', '')", default, Id);
        await Store.ExecuteAsync("INSERT INTO Reminders VALUES('id','tea','all','UTC',12,0,NULL,0,'active')", default);
        Connect(Office);
        await RemindersAsync();
        await RestartAsync();
        Connect(Kitchen);
        Connect(Office);
        await RemindersAsync();
        Assert.Single(Office.Events);
        Assert.Single(Kitchen.Events);
        Assert.Equal(2, Manager.PendingAnnouncementIds.Length);
        if (Stop) Assert.True(await Manager.StopAsync("office", default));
        else Assert.True(await Manager.AcknowledgeAsync("kitchen", "dismiss the tea reminder", default));
        // No extra scheduler tick to flush acknowledgement.
        await RestartAsync();
        Assert.Empty(Manager.PendingAnnouncementIds);
        Assert.Empty(await Store.QueryAsync("SELECT * FROM ReminderBroadcastDeliveries WHERE Delivered=0", default));
        Assert.Single(await Store.QueryAsync("SELECT * FROM Reminders WHERE Status='active'", default));
    }

    [Theory]
    [InlineData("all")]
    [InlineData("office")]
    public async Task NewOccurrenceAndCancellationRetireOnlyTheMatchingSchedule(string Recipient)
    {
        await Store.ExecuteAsync("INSERT INTO Satellites VALUES('office','office',NULL,'test','',1,'','', '')", default);
        await Store.ExecuteAsync("INSERT INTO Reminders VALUES('id','tea',$p0,'UTC',12,0,NULL,0,'active')", default, Recipient);
        Connect(Office);
        await RemindersAsync();
        await Manager.AnnounceAsync("office", "separate", Audio, default, Importance: AnnouncementImportance.Alarm);
        await RestartAsync();
        Connect(Office);
        Clock.Advance(86400);
        await RemindersAsync();
        Assert.Equal(3, Office.Events.Count);
        Assert.Equal(2, (await Store.QueryAsync("SELECT * FROM PendingAlerts", default)).Count);
        await Store.ExecuteAsync("UPDATE Reminders SET Status='cancelled'", default);
        await RemindersAsync();
        await RestartAsync();
        Assert.False(await Manager.AcknowledgeAsync("office", "dismiss the tea reminder", default));
        Assert.Equal(1, await Manager.AcknowledgePendingAsync(default));
        await RestartAsync();
        Assert.Empty(Manager.PendingAnnouncementIds);
    }

    [Fact]
    public async Task NamedSnoozeConsumesOneWindowAndPreservesTheLastPlayedOrderAcrossRestart()
    {
        Connect(Office);
        foreach (var Name in new[] { "pasta", "rice" })
            await Manager.AnnounceAsync("office", Name, Audio, default, Importance: AnnouncementImportance.Alarm,
                Target: new("timer", Name));
        var Window = Office.Events.Last().SessionId;
        Assert.True(await Manager.HandleAlertWindowAsync("office", "snooze the pasta timer for two minutes", default, Window));
        Assert.False(await Manager.HandleAlertWindowAsync("office", "stop", default, Window));
        await RestartAsync();
        Assert.True(await Manager.AcknowledgeAsync("office", "dismiss alert", default));
        Assert.True(await Manager.AcknowledgeAsync("office", "dismiss the pasta timer", default));
        Assert.Empty(Manager.PendingAnnouncementIds);
    }

    [Fact]
    public async Task CancelledDuringPlaybackDoesNotResurrectTheTimerAtCompletion()
    {
        await Store.ExecuteAsync("INSERT INTO Timers VALUES('1','pasta','office',NULL,NULL,0,1,'active')", default);
        Connect(Office);
        Office.BeforeReceipt = () => Store.ExecuteAsync("UPDATE Timers SET Status='cancelled'", default);
        await TimersAsync();
        Assert.Single(Office.Events);
        Assert.Empty(Manager.PendingAnnouncementIds);
        Assert.Single(await Store.QueryAsync("SELECT * FROM Timers WHERE Status='cancelled'", default));
        await RestartAsync();
        Assert.Empty(Manager.PendingAnnouncementIds);
    }

    [Theory]
    [InlineData("office")]
    [InlineData("all")]
    public async Task RestartBetweenCancellationAndNextSchedulerTickRetiresObsoleteReminder(string Recipient)
    {
        await Store.ExecuteAsync("INSERT INTO Satellites VALUES('office','office',NULL,'test','',1,'','', '')", default);
        await Store.ExecuteAsync("INSERT INTO Reminders VALUES('id','tea',$p0,'UTC',12,0,NULL,0,'active')", default, Recipient);
        Connect(Office);
        await RemindersAsync();
        Assert.Single(Manager.PendingAnnouncementIds);
        await Store.ExecuteAsync("UPDATE Reminders SET Status='cancelled'", default);
        await RestartAsync();
        Assert.Empty(Manager.PendingAnnouncementIds);
        Assert.Empty(await Store.QueryAsync("SELECT * FROM PendingAlerts", default));
    }

    [Fact]
    public async Task RestartReconcilesGroupReceiptAndChecksMembershipBeforeRepeating()
    {
        var Folder = Directory.CreateTempSubdirectory("alert-notice-");
        try
        {
            var Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["Assister:DataPath"] = Folder.FullName }).Build();
            using var Notices = new NotificationStore(Config, Clock);
            Notifications = Notices;
            Notices.SetSatelliteGroups("office", "home", ["upstairs"]);
            var Notice = Notices.Create("home", new("alarm", "Ready", "test", Importance: "alarm", TargetGroup: "upstairs"));
            Connect(Office);
            await Manager.AnnounceAsync("office", "Ready", Audio, default,
                Importance: AnnouncementImportance.Alarm, NotificationId: Notice.Id);
            // Crash before the separate notice store commits SatelliteDelivered.
            Assert.Single(Notices.PendingForSatellite("office"));
            await RestartAsync();
            Assert.Empty(Notices.PendingForSatellite("office"));
            Assert.Single(Manager.PendingAnnouncementIds);
            Notices.SetSatelliteGroups("office", "home", []);
            await RestartAsync();
            Assert.Empty(Manager.PendingAnnouncementIds);
            Assert.Empty(await Store.QueryAsync("SELECT * FROM PendingAlerts", default));
        }
        finally { Folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task BusyRecoveryHonorsOrderAndNotificationResolution()
    {
        Connect(Office);
        var Notice = Guid.NewGuid();
        await Manager.AnnounceAsync("office", "notify", Audio, default);
        await Manager.AnnounceAsync("office", "alarm", Audio, default, Importance: AnnouncementImportance.Alarm, NotificationId: Notice);
        await Manager.AnnounceAsync("office", "other", Audio, default, Importance: AnnouncementImportance.Acknowledge);
        await RestartAsync();
        Assert.Equal(2, (await Store.QueryAsync("SELECT * FROM PendingAlerts", default)).Count);
        Clock.Advance(610);
        await Manager.RepeatAnnouncementAsync("office", Audio, default);
        Connect(Office);
        var Voice = Guid.NewGuid();
        Assert.True(Manager.BeginSession("office", Voice));
        await Manager.RepeatAnnouncementAsync("office", Audio, default);
        Assert.Equal(3, Office.Events.Count);
        Manager.EndSession("office", Voice);
        await Manager.RepeatAnnouncementAsync("office", Audio, default);
        Assert.Equal("alarm", Office.Events[^1].Text);
        await Manager.StopNotificationAsync("office", Notice, default);
        await RestartAsync();
        Connect(Office);
        await Manager.RepeatAnnouncementAsync("office", Audio, default);
        Assert.Equal("other", Office.Events[^1].Text);
        Assert.Equal(1, await Manager.AcknowledgePendingAsync(default));
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
        public void Advance(int Seconds) => Now = Now.AddSeconds(Seconds);
    }

    private sealed class Speaker(string Id) : ISatelliteConnection
    {
        public string SatelliteId => Id;
        public string Name => Id;
        public string? Area => null;
        public bool Fail;
        public Func<Task>? BeforeReceipt;
        public List<SatelliteEvent> Events { get; } = [];
        public IAsyncEnumerable<AudioChunk> ReceiveAudioAsync(CancellationToken Token) => throw new NotSupportedException();
        public Task SendEventAsync(SatelliteEvent Event, CancellationToken Token)
        {
            if (Fail) throw new IOException();
            if (Event.Type == "announcement") Events.Add(Event);
            return Task.CompletedTask;
        }
        public async Task SendAudioAsync(IAsyncEnumerable<AudioChunk> Audio, CancellationToken Token)
        {
            await foreach (var _ in Audio.WithCancellation(Token)) { }
            if (BeforeReceipt != null) await BeforeReceipt();
        }
    }

    private sealed class Speech : ITextToSpeechProvider
    {
        public async IAsyncEnumerable<AudioChunk> SynthesizeAsync(string Text, TextToSpeechOptions Options,
            [EnumeratorCancellation] CancellationToken Token)
        {
            await Task.Yield();
            yield return new(new byte[2], 16000, 2, 1);
        }
    }
}
