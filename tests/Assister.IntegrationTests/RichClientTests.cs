using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using Assister.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Assister.IntegrationTests;

public sealed class RichClientTests
{
    [Theory]
    [InlineData("acknowledge")]
    [InlineData("acknowledge alerts")]
    public async Task PhoneAcknowledgementClearsSatelliteAlertsWithoutModel(string Message)
    {
        using var App = new TestApplication(UseFake: false);
        using var Http = App.CreateClient();
        Http.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        var Client = new Assister.Client.AssisterClient(Http);
        var Manager = App.Services.GetRequiredService<Assister.Satellites.SatelliteManager>();
        var Speaker = new AcknowledgementSpeaker();
        Manager.Register(Speaker);
        Manager.Update(Speaker.SatelliteId, State => State with { Capabilities = new() { AnnouncementPlayback = true } });
        await Manager.AnnounceAsync(Speaker.SatelliteId, "Reminder: vitamins.",
            new AcknowledgementSpeech(), default,
            Importance: Assister.Satellites.AnnouncementImportance.Acknowledge);
        Assert.Single(Manager.PendingAnnouncementIds);
        var Conversation = await Client.CreateConversationAsync();
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        foreach (var Expected in new[] { "Acknowledged pending satellite alerts.", "There are no pending satellite alerts to acknowledge." })
        {
            var Item = await Client.SubmitAsync(Conversation.Id, Message, Guid.NewGuid().ToString(), Deadline.Token);
            var Final = await WaitTerminal(Http, Item.Id, Deadline.Token);
            Assert.Equal("completed", Final.Status);
            var Run = App.Services.GetRequiredService<Assister.Diagnostics.RunStore>().Get(Final.RunId!.Value);
            Assert.NotNull(Run);
            Assert.Equal("satellite-acknowledgement", Run.HandledBy);
            Assert.Equal(Expected, Run.RawResponse);
            Assert.Empty(Manager.PendingAnnouncementIds);
        }
    }

    private sealed class AcknowledgementSpeech : ITextToSpeechProvider
    {
        public async IAsyncEnumerable<AudioChunk> SynthesizeAsync(string Text, TextToSpeechOptions Options,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken Token)
        { await Task.Yield(); yield return new(new byte[2], 16000, 2, 1); }
    }

    private sealed class AcknowledgementSpeaker : Assister.Satellites.ISatelliteConnection
    {
        public string SatelliteId => "ack-test-speaker";
        public string Name => "Bedroom";
        public string? Area => null;
        public async IAsyncEnumerable<AudioChunk> ReceiveAudioAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken CancellationToken) { await Task.CompletedTask; yield break; }
        public async Task SendAudioAsync(IAsyncEnumerable<AudioChunk> Audio, CancellationToken CancellationToken)
        { await foreach (var Chunk in Audio.WithCancellation(CancellationToken)) { } }
        public Task SendEventAsync(Assister.Satellites.SatelliteEvent Event, CancellationToken CancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task OneTimeAlarmDeliveryCompletesAndDoesNotRepeatTomorrow()
    {
        using var App = new TestApplication();
        using var Http = App.CreateClient(); Http.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        var Client = new Assister.Client.AssisterClient(Http);
        await Client.RegisterAsync(new("windows", "Audit client", []));
        var Conversation = await Client.CreateConversationAsync();
        var Route = "client-conversation-" + Conversation.Id.ToString("N");
        await using var Scope = App.Services.CreateAsyncScope();
        var Store = Scope.ServiceProvider.GetRequiredService<Assister.Persistence.LocalStore>();
        var Handler = ActivatorUtilities.CreateInstance<Assister.Modules.Reminders.ReminderIntentHandler>(Scope.ServiceProvider);
        var Before = DateTimeOffset.UtcNow;
        var Answer = await Handler.TryHandleAsync(new("set an alarm in 2 minutes to audit game", Route), default);
        Assert.Contains("one-time alarm reminder", Answer);
        var Row = Assert.Single(await Store.QueryAsync("SELECT Id,NextDueAt FROM Reminders", default));
        Assert.InRange(long.Parse(Row[1]) - Before.ToUnixTimeSeconds(), 120, 121);
        await Store.ExecuteAsync("UPDATE Reminders SET NextDueAt=0 WHERE Id=$p0", default, Row[0]);
        var Scheduler = ActivatorUtilities.CreateInstance<Assister.Modules.Reminders.ReminderScheduler>(Scope.ServiceProvider);
        await Scheduler.TickAsync(Store, Scope.ServiceProvider.GetRequiredService<ITextToSpeechProvider>(), DateTimeOffset.UtcNow, default);
        Assert.Equal("completed", Assert.Single(await Store.QueryAsync("SELECT Status FROM Reminders", default))[0]);
        var Notification = Assert.Single((await Client.GetNotificationsAsync(true))!);
        Assert.Equal("alarm", Notification.Importance);
        await Scheduler.TickAsync(Store, Scope.ServiceProvider.GetRequiredService<ITextToSpeechProvider>(), DateTimeOffset.UtcNow.AddDays(1), default);
        Assert.Single((await Client.GetNotificationsAsync(true))!);
    }

    private const string Token = "local-client-test-credential-123456789";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    [Fact]
    public async Task MixedGroupCommandsPreserveTimerTargetsAndSatelliteMembership()
    {
        using var App = new TestApplication(UseFake: false);
        using var Http = App.CreateClient(); Http.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        using var TabletHttp = App.CreateClient(); TabletHttp.DefaultRequestHeaders.Authorization = new("Bearer", "tablet-client-test-credential-123456789");
        var Client = new Assister.Client.AssisterClient(Http);
        await Client.RegisterAsync(new("windows", "Desktop", []));
        await new Assister.Client.AssisterClient(TabletHttp).RegisterAsync(new("android", "Phone", []));
        foreach (var Id in new[] { "local", "tablet" })
            (await Http.PutAsJsonAsync($"/api/devices/clients/{Id}/groups", new DeviceGroups(["Upstairs"]))).EnsureSuccessStatusCode();
        (await Http.PostAsJsonAsync("/api/satellites", new Assister.Satellites.SatelliteRegistration("group-speaker", "Speaker", null, ""))).EnsureSuccessStatusCode();
        (await Http.PutAsJsonAsync("/api/devices/satellites/group-speaker/groups", new Assister.Interactions.SatelliteGroupsInput("local", [" Upstairs ", "upstairs"]))).EnsureSuccessStatusCode();
        var Memberships = App.Services.GetRequiredService<Assister.Interactions.NotificationStore>();
        Assert.Equal("Upstairs", Assert.Single(Assert.Single(Memberships.SatelliteGroups()).Groups));
        var Invalid = await Http.PutAsJsonAsync("/api/devices/satellites/group-speaker/groups", new Assister.Interactions.SatelliteGroupsInput("unknown-owner", ["Upstairs"]));
        Assert.Equal(HttpStatusCode.BadRequest, Invalid.StatusCode);
        var Missing = await Http.PutAsJsonAsync("/api/devices/satellites/missing/groups", new Assister.Interactions.SatelliteGroupsInput("local", ["Upstairs"]));
        Assert.Equal(HttpStatusCode.NotFound, Missing.StatusCode);
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var Conversation = await Client.CreateConversationAsync();
        async Task<string> Send(string Text, string Expected = "completed")
        {
            var Request = await Client.SubmitAsync(Conversation.Id, Text, Guid.NewGuid().ToString(), Deadline.Token);
            var Final = await WaitTerminal(Http, Request.Id, Deadline.Token);
            Assert.Equal(Expected, Final.Status); return Final.Response;
        }
        Assert.Contains("Queued announcement for device group Upstairs", await Send("announce alarm to group Upstairs: Dinner is ready"));
        Assert.Contains("on device group Upstairs", await Send("set a tea timer for 1 hour on group Upstairs"));
        Assert.Contains("on device group Upstairs", await Send("set a toast timer for 30 minutes on group Upstairs"));
        Assert.Contains("Cancelled", await Send("cancel the toast timer"));
        Assert.Contains("unavailable", await Send("set a timer for 1 hour on group Unknown", "failed"));
        await using (var Scope = App.Services.CreateAsyncScope())
        {
            var Store = Scope.ServiceProvider.GetRequiredService<Assister.Persistence.LocalStore>();
            await Store.ExecuteAsync("UPDATE Timers SET DueAt=0", default);
            var Expiry = ActivatorUtilities.CreateInstance<Assister.Modules.Timers.TimerExpiryService>(Scope.ServiceProvider);
            await Expiry.TickAsync(Store, Scope.ServiceProvider.GetRequiredService<ITextToSpeechProvider>(), default);
            // Retry after durable notification acceptance must deduplicate rather than broadcast to the owner.
            await Store.ExecuteAsync("UPDATE Timers SET Status='notification-pending' WHERE Name='tea'", default);
            await Expiry.TickAsync(Store, Scope.ServiceProvider.GetRequiredService<ITextToSpeechProvider>(), default);
        }
        var Notices = (await Client.GetNotificationsAsync(true))!;
        Assert.Equal(2, Notices.Length);
        Assert.All(Notices, Notice => Assert.Equal("Upstairs", Notice.TargetGroup));
        Assert.All(Notices, Notice => Assert.Equal("alarm", Notice.Importance));
        Assert.Single(Notices, Notice => Notice.Kind == "timer");
        Assert.Equal(2, (await TabletHttp.GetFromJsonAsync<ClientNotification[]>("/api/client/notifications?dueOnly=true"))!.Length);
        Assert.Equal(2, Memberships.PendingForSatellite("group-speaker").Length);
        (await Http.DeleteAsync("/api/satellites/group-speaker")).EnsureSuccessStatusCode();
        Assert.Empty(Memberships.SatelliteGroups());
        Assert.Empty(Memberships.PendingForSatellite("group-speaker"));
    }

    [Fact]
    public async Task DevicesPageShowsPersistentClientsAndGroupNotificationsReachOnlyMembers()
    {
        using var App = new TestApplication();
        using var Http = App.CreateClient(); Http.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        using var TabletHttp = App.CreateClient(); TabletHttp.DefaultRequestHeaders.Authorization = new("Bearer", "tablet-client-test-credential-123456789");
        using var OtherHttp = App.CreateClient(); OtherHttp.DefaultRequestHeaders.Authorization = new("Bearer", "other-client-test-credential-123456789");
        var Registration = new ClientRegistration("android", "Kitchen tablet", [], "2.0.1", new("Android 16", SerialNumber: "optional-serial"));
        (await TabletHttp.PostAsJsonAsync("/api/client/clients/register", Registration)).EnsureSuccessStatusCode();
        var Devices = (await Http.GetFromJsonAsync<RegisteredClient[]>("/api/devices/clients"))!;
        var Tablet = Assert.Single(Devices);
        Assert.Equal("optional-serial", Tablet.Hardware!.SerialNumber);
        (await Http.PutAsJsonAsync($"/api/devices/clients/{Tablet.ClientId}/groups", new DeviceGroups(["Kitchen"]))).EnsureSuccessStatusCode();
        var Created = await Http.PostAsJsonAsync("/api/client/notifications", new CreateNotification("announcement", "Dinner is ready", "kitchen-notice", TargetGroup: "Kitchen"));
        Assert.Equal(HttpStatusCode.Created, Created.StatusCode);
        Assert.Single((await TabletHttp.GetFromJsonAsync<ClientNotification[]>("/api/client/notifications?dueOnly=true"))!);
        Assert.Empty((await Http.GetFromJsonAsync<ClientNotification[]>("/api/client/notifications?dueOnly=true"))!);
        Assert.Empty((await OtherHttp.GetFromJsonAsync<ClientNotification[]>("/api/client/notifications?dueOnly=true"))!);
        (await TabletHttp.DeleteAsync("/api/client/clients/current")).EnsureSuccessStatusCode();
        Tablet = Assert.Single((await Http.GetFromJsonAsync<RegisteredClient[]>("/api/devices/clients"))!);
        Assert.False(Tablet.Online);
        Assert.Equal("Kitchen", Assert.Single(Tablet.Groups!));
        var Page = await Http.GetStringAsync("/devices.html");
        Assert.Contains("Devices", Page);
        Assert.Contains("Registered clients", Page);
        Assert.Contains("Devices", await Http.GetStringAsync("/satellites.html"));
    }

    [Fact]
    public async Task RealCommandsDeliverTimersRemindersAndAnnouncementsWithoutASatellite()
    {
        using var App = new TestApplication(UseFake: false);
        using var Http = App.CreateClient(); Http.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        using var TabletHttp = App.CreateClient(); TabletHttp.DefaultRequestHeaders.Authorization = new("Bearer", "tablet-client-test-credential-123456789");
        using var OtherHttp = App.CreateClient(); OtherHttp.DefaultRequestHeaders.Authorization = new("Bearer", "other-client-test-credential-123456789");
        var Client = new Assister.Client.AssisterClient(Http);
        var Tablet = new Assister.Client.AssisterClient(TabletHttp);
        var Other = new Assister.Client.AssisterClient(OtherHttp);
        var Conversation = await Client.CreateConversationAsync();
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        async Task<InteractionSnapshot> Send(string Text)
        {
            var Item = await Client.SubmitAsync(Conversation.Id, Text, Guid.NewGuid().ToString(), Deadline.Token);
            var Final = await WaitTerminal(Http, Item.Id, Deadline.Token);
            Assert.Equal("completed", Final.Status);
            return Final;
        }
        Assert.Contains("Started", (await Send("set a tea timer for 1 second")).Response);
        ClientNotification[] Due;
        do { Due = (await Tablet.GetNotificationsAsync(true, Deadline.Token))!; if (Due.Length == 0) await Task.Delay(50, Deadline.Token); } while (Due.Length == 0);
        var Timer = Assert.Single(Due);
        Assert.Equal("timer", Timer.Kind); Assert.Equal("alarm", Timer.Importance);
        Assert.Contains("tea", Timer.Text);
        Assert.Empty((await Other.GetNotificationsAsync(true))!);
        await Send("set a toast timer for 1 hour");
        Assert.Contains("Cancelled", (await Send("cancel the toast timer")).Response);

        Assert.Contains("by notification to your clients", (await Send("remind me to stretch every day at 20:00")).Response);
        var Route = "client-conversation-" + Conversation.Id.ToString("N");
        await using (var Scope = App.Services.CreateAsyncScope())
        {
            var Store = Scope.ServiceProvider.GetRequiredService<Assister.Persistence.LocalStore>();
            await Store.ExecuteAsync("UPDATE Reminders SET NextDueAt=0 WHERE SatelliteId=$p0", Deadline.Token, Route);
            // The same production scheduler is also running; replaying a tick must not duplicate delivery.
            var Scheduler = ActivatorUtilities.CreateInstance<Assister.Modules.Reminders.ReminderScheduler>(Scope.ServiceProvider);
            await Scheduler.TickAsync(Store, Scope.ServiceProvider.GetRequiredService<ITextToSpeechProvider>(), DateTimeOffset.UtcNow, Deadline.Token);
            await Scheduler.TickAsync(Store, Scope.ServiceProvider.GetRequiredService<ITextToSpeechProvider>(), DateTimeOffset.UtcNow, Deadline.Token);
            // Simulate a crash after notification persistence but before updating the source ledger.
            await Store.ExecuteAsync("UPDATE Reminders SET NextDueAt=0 WHERE SatelliteId=$p0", Deadline.Token, Route);
            await Scheduler.TickAsync(Store, Scope.ServiceProvider.GetRequiredService<ITextToSpeechProvider>(), DateTimeOffset.UtcNow, Deadline.Token);
            await Store.ExecuteAsync("UPDATE Timers SET Status='notification-pending' WHERE SatelliteId=$p0 AND Name='tea'", Deadline.Token, Route);
            var Expiry = ActivatorUtilities.CreateInstance<Assister.Modules.Timers.TimerExpiryService>(Scope.ServiceProvider);
            await Expiry.TickAsync(Store, Scope.ServiceProvider.GetRequiredService<ITextToSpeechProvider>(), Deadline.Token);
        }
        Assert.Single((await Tablet.GetNotificationsAsync(true))!, Item => Item.Kind == "timer");
        var Reminder = Assert.Single((await Tablet.GetNotificationsAsync(true))!, Item => Item.Kind == "reminder");
        Assert.Equal("acknowledge", Reminder.Importance);
        await Tablet.ReportNotificationAsync(Reminder.Id, "ignored");
        Assert.Contains((await Client.GetNotificationsAsync(true))!, Item => Item.Id == Reminder.Id);
        await Send("cancel my reminder stretch");

        await Tablet.RegisterAsync(new("tablet", "Kitchen tablet", []));
        var Choice = await Send("announce dinner is ready");
        Assert.Contains("Which client", Choice.Response);
        Assert.DoesNotContain((await Client.GetNotificationsAsync())!, Item => Item.Kind == "announcement");
        Assert.Contains("Sent announcement", (await Send("Kitchen tablet")).Response);
        var Announcement = Assert.Single((await Tablet.GetNotificationsAsync(true))!, Item => Item.Kind == "announcement");
        Assert.Equal("tablet", Announcement.TargetClientId);
        Assert.DoesNotContain((await Client.GetNotificationsAsync(true))!, Item => Item.Id == Announcement.Id);
        Assert.Contains("Sent announcement to your clients", (await Send("announce alarm to all: Wake up")).Response);
        Assert.Contains((await Client.GetNotificationsAsync(true))!, Item => Item.Kind == "announcement" && Item.Importance == "alarm" && Item.TargetClientId is null);
        var Ws = App.Server.CreateWebSocketClient(); Ws.ConfigureRequest = Request => Request.Headers.Authorization = "Bearer tablet-client-test-credential-123456789";
        using (var Socket = await Ws.ConnectAsync(new Uri("ws://localhost/api/client/device/stream"), Deadline.Token))
        {
            Assert.Equal("connection.ready", (await Receive(Socket, Deadline.Token)).GetProperty("type").GetString());
            JsonElement Signal;
            do { Signal = await Receive(Socket, Deadline.Token); }
            while (Signal.GetProperty("type").GetString() != "notification.available" || Signal.GetProperty("data").GetProperty("text").GetString() != "Wake up");
            Assert.Equal("alarm", Signal.GetProperty("data").GetProperty("importance").GetString());
            await Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", Deadline.Token);
        }
        Assert.Empty((await Other.GetNotificationsAsync(true))!);
    }

    [Fact]
    public async Task RichReminderToolsKeepBroadcastsScopedAndRespectEditsAndCancellation()
    {
        using var App = new TestApplication();
        using var Http = App.CreateClient(); Http.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        var Client = new Assister.Client.AssisterClient(Http);
        var Conversation = await Client.CreateConversationAsync();
        var Route = "client-conversation-" + Conversation.Id.ToString("N");
        await using var Scope = App.Services.CreateAsyncScope();
        var Store = Scope.ServiceProvider.GetRequiredService<Assister.Persistence.LocalStore>();
        var Bridge = Scope.ServiceProvider.GetRequiredService<Assister.Interactions.RichNotificationBridge>();
        Assert.Equal("local", Bridge.Owner(Route));
        await Store.ExecuteAsync("INSERT INTO Reminders VALUES('native','Native only','all','America/New_York',20,0,NULL,0,'active')", default);
        async Task<JsonElement> Call(string Name, object Args)
        {
            var Tool = Scope.ServiceProvider.GetServices<Assister.Tools.IAssisterTool>().Single(Tool => Tool.Definition.Function.Name == Name);
            return JsonSerializer.Deserialize<JsonElement>(await Tool.ExecuteAsync(JsonSerializer.SerializeToElement(Args),
                  new(new(Name == "reminder_create" ? "Schedule my reminder every day at 8 PM" : Name == "reminder_edit" ? "Change my reminder every day at 9 PM" : "Change my reminder schedule", Route), []), default));
        }
        Assert.Empty((await Call("reminder_get", new { })).GetProperty("items").EnumerateArray());
        var Created = await Call("reminder_create", new { message = "Stretch", hour = 20, minute = 0, weekday = -1, all_satellites = true });
        var Id = Created.GetProperty("reminder").GetProperty("Id").GetString()!;
        Assert.Equal(Route, Created.GetProperty("reminder").GetProperty("SatelliteId").GetString());
        await Call("reminder_edit", new { id = Id, message = "Walk instead", hour = 21 });
        var Row = Assert.Single(await Store.QueryAsync("SELECT Message,Hour FROM Reminders WHERE Id=$p0", default, Id));
        Assert.Equal("Walk instead", Row[0]); Assert.Equal("21", Row[1]);
        await Call("reminder_cancel", new { id = Id });
        await Store.ExecuteAsync("UPDATE Reminders SET NextDueAt=0 WHERE Id=$p0", default, Id);
        var Scheduler = ActivatorUtilities.CreateInstance<Assister.Modules.Reminders.ReminderScheduler>(Scope.ServiceProvider);
        await Scheduler.TickAsync(Store, Scope.ServiceProvider.GetRequiredService<ITextToSpeechProvider>(), DateTimeOffset.UtcNow, default);
        Assert.Empty((await Client.GetNotificationsAsync(true))!);
        Assert.Equal("active", Assert.Single(await Store.QueryAsync("SELECT Status FROM Reminders WHERE Id='native'", default))[0]);
        Assert.Null(Bridge.Owner("client-conversation-" + Guid.NewGuid().ToString("N")));
        // Routing survives rich conversation cleanup and a new bridge instance.
        var Config = Scope.ServiceProvider.GetRequiredService<IConfiguration>();
        using (var Connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = Path.Combine(Config["Assister:DataPath"]!, "interactions.db"), Pooling = false }.ToString()))
        {
            Connection.Open();
            using var Delete = Connection.CreateCommand();
            Delete.CommandText = "DELETE FROM ClientConversations WHERE Id=$id";
            Delete.Parameters.AddWithValue("$id", Conversation.Id.ToString());
            Delete.ExecuteNonQuery();
        }
        Assert.Null(Scope.ServiceProvider.GetRequiredService<Assister.Interactions.InteractionStore>().ConversationOwner(Conversation.Id));
        using var Reopened = new Assister.Interactions.NotificationStore(Config);
        Assert.Equal("local", ActivatorUtilities.CreateInstance<Assister.Interactions.RichNotificationBridge>(Scope.ServiceProvider, Reopened).Owner(Route));
    }
    [Fact]
    public async Task NotificationsSupportOptionalReceiptsOwnerIsolationAndReconnectReplay()
    {
        using var App = new TestApplication();
        using var Http = App.CreateClient(); Http.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        using var Other = App.CreateClient(); Other.DefaultRequestHeaders.Authorization = new("Bearer", "other-client-test-credential-123456789");
        using var TabletHttp = App.CreateClient(); TabletHttp.DefaultRequestHeaders.Authorization = new("Bearer", "tablet-client-test-credential-123456789");
        using var Anonymous = App.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Anonymous.GetAsync("/api/client/notifications")).StatusCode);
        var Client = new Assister.Client.AssisterClient(Http);
        var Tablet = new Assister.Client.AssisterClient(TabletHttp);
        var Request = new CreateNotification("announcement", "Dinner is ready", "dinner", Importance: "acknowledge");
        var Item = await Client.CreateNotificationAsync(Request);
        Assert.Equal(Item, await Client.CreateNotificationAsync(Request));
        Assert.Equal(HttpStatusCode.Conflict, (await Http.PostAsJsonAsync("/api/client/notifications", Request with { Text = "Changed" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Other.GetAsync($"/api/client/notifications/{Item.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Other.PostAsJsonAsync($"/api/client/notifications/{Item.Id}/receipts", new NotificationAcknowledgement("ignored"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Other.DeleteAsync($"/api/client/notifications/{Item.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Http.PostAsJsonAsync("/api/client/notifications", Request with { IdempotencyKey = "wrong-owner", TargetClientId = "other" })).StatusCode);
        await Client.ReportNotificationAsync(Item.Id, "ignored");
        Assert.Single((await Tablet.GetNotificationsAsync(true))!);
        await Tablet.RegisterAsync(new("tablet", "Kitchen", []));
        var Ws = App.Server.CreateWebSocketClient(); Ws.ConfigureRequest = Request => Request.Headers.Authorization = "Bearer tablet-client-test-credential-123456789";
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        for (var Attempt = 0; Attempt < 2; Attempt++)
        {
            using var Socket = await Ws.ConnectAsync(new Uri("ws://localhost/api/client/device/stream"), Deadline.Token);
            Assert.Equal("connection.ready", (await Receive(Socket, Deadline.Token)).GetProperty("type").GetString());
            var Signal = await Receive(Socket, Deadline.Token);
            Assert.Equal("notification.available", Signal.GetProperty("type").GetString());
            Assert.Equal(Item.Id, Signal.GetProperty("data").GetProperty("id").GetGuid());
            if (Attempt == 1)
            {
                await Tablet.ReportNotificationAsync(Item.Id, "acknowledged");
                await Client.CancelNotificationAsync(Item.Id);
                Assert.Equal("notification.resolved", (await Receive(Socket, Deadline.Token)).GetProperty("type").GetString());
            }
            await Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", Deadline.Token);
        }
        Assert.Empty((await Client.GetNotificationsAsync(true))!);
        Assert.Equal("cancelled", (await Client.GetNotificationAsync(Item.Id))!.Status);
    }
    [Fact]
    public async Task ServerCanForceBufferedFallbackForAStreamingClient()
    {
        using var Base = new TestApplication();
        using var App = Base.WithWebHostBuilder(Builder =>
        {
            Builder.ConfigureAppConfiguration((_, Config) => Config.AddInMemoryCollection(new Dictionary<string, string?> { ["Voice:RichStreamingEnabled"] = "false" }));
            Builder.ConfigureServices(Services => Services.AddSingleton<ITextToSpeechProvider>(new FakeTts()));
        });
        using var Http = App.CreateClient(); Http.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        var Client = new Assister.Client.AssisterClient(Http);
        var Conversation = await Client.CreateConversationAsync();
        var Item = await Client.SubmitAsync(Conversation.Id, new("speech-stream", "forced-buffering", Speak: true, StreamSpeech: true));
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var Events = await WaitEvent(Http, Item.Id, "response.delta", Deadline.Token);
        Assert.DoesNotContain(Events, Event => Event.Type == "tts.started");
        Base.Coordinator.Release.TrySetResult(); await WaitTerminal(Http, Item.Id, Deadline.Token);
        Events = (await Http.GetFromJsonAsync<InteractionEvent[]>($"/api/client/interactions/{Item.Id}/events", Deadline.Token))!;
        Assert.DoesNotContain(Events, Event => Event.Type == "tts.segment");
        Assert.Single(Events, Event => Event.Type == "tts.audio");
    }
    [Fact]
    public async Task ExceedingSpeechTextLimitPreservesTheCompletedTextAnswer()
    {
        using var Base = new TestApplication();
        using var App = Base.WithWebHostBuilder(Builder => Builder.ConfigureServices(Services => Services.AddSingleton<ITextToSpeechProvider>(new FakeTts())));
        using var Http = App.CreateClient(); Http.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        var Client = new Assister.Client.AssisterClient(Http);
        var Conversation = await Client.CreateConversationAsync();
        var Item = await Client.SubmitAsync(Conversation.Id, new("speech-stream-large", "speech-text-bound", Speak: true, StreamSpeech: true));
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var Final = await WaitTerminal(Http, Item.Id, Deadline.Token);
        Assert.Equal("completed", Final.Status); Assert.Equal(17000, Final.Response.Length);
        var Events = (await Http.GetFromJsonAsync<InteractionEvent[]>($"/api/client/interactions/{Item.Id}/events", Deadline.Token))!;
        Assert.Single(Events, Event => Event.Type == "tts.failed");
        Assert.DoesNotContain(Events, Event => Event.Type == "tts.audio");
    }
    [Fact]
    public async Task StreamingSpeechArrivesBeforeGenerationAndRetainsExactlyOneRecording()
    {
        using var Base = new TestApplication();
        using var App = Base.WithWebHostBuilder(Builder => Builder.ConfigureServices(Services => Services.AddSingleton<ITextToSpeechProvider>(new FakeTts())));
        using var Http = App.CreateClient(); Http.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        var Client = new Assister.Client.AssisterClient(Http);
        var Conversation = await Client.CreateConversationAsync();
        var Item = await Client.SubmitAsync(Conversation.Id, new("speech-stream", "early-audio", Speak: true, StreamSpeech: true));
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var Events = await WaitEvent(Http, Item.Id, "tts.segment", Deadline.Token);
        Assert.DoesNotContain(Events, Event => Event.Type == "response.completed");
        var First = Events.Single(Event => Event.Type == "tts.segment").Data.Deserialize<SpeechSegment>(Json)!;
        Assert.Equal(0, First.Index);
        using var Segment = await Client.DownloadSpeechSegmentAsync(Item.Id, 0, Deadline.Token);
        using var Bytes = new MemoryStream(); await Segment.CopyToAsync(Bytes, Deadline.Token);
        Assert.Equal(3244, Bytes.Length);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(Bytes.ToArray(), 0, 4));
        var PlaybackId = Guid.NewGuid();
        await Client.ReportPlaybackAsync(Item.Id, new("started", PlaybackId), Deadline.Token);
        using var Other = App.CreateClient(); Other.DefaultRequestHeaders.Authorization = new("Bearer", "other-client-test-credential-123456789");
        Assert.Equal(HttpStatusCode.NotFound, (await Other.GetAsync($"/api/client/interactions/{Item.Id}/audio/segments/0", Deadline.Token)).StatusCode);
        Base.Coordinator.Release.TrySetResult();
        Assert.Equal("completed", (await WaitTerminal(Http, Item.Id, Deadline.Token)).Status);
        Events = (await Http.GetFromJsonAsync<InteractionEvent[]>($"/api/client/interactions/{Item.Id}/events", Deadline.Token))!;
        Assert.Equal(new[] { 0, 1 }, Events.Where(Event => Event.Type == "tts.segment").Select(Event => Event.Data.GetProperty("index").GetInt32()));
        Assert.Single(Events, Event => Event.Type == "tts.audio");
        Assert.Single(Events, Event => Event.Type == "tts.completed");
        Assert.DoesNotContain(Events, Event => Event.Type == "tts.failed");
        using var Recording = await Client.DownloadAudioAsync(Item.Id, Deadline.Token);
        Assert.Equal(6444, (await ReadAll(Recording)).Length);
        await Client.ReportPlaybackAsync(Item.Id, new("completed", PlaybackId), Deadline.Token);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamingCancellationOrChangedAuthoritativeAnswerStopsOutput(bool Changed)
    {
        using var Base = new TestApplication();
        using var App = Base.WithWebHostBuilder(Builder => Builder.ConfigureServices(Services => Services.AddSingleton<ITextToSpeechProvider>(new FakeTts())));
        using var Http = App.CreateClient(); Http.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        var Client = new Assister.Client.AssisterClient(Http);
        var Conversation = await Client.CreateConversationAsync();
        var Item = await Client.SubmitAsync(Conversation.Id, new(Changed ? "speech-stream-changed" : "speech-stream", "stream-stop", Speak: true, StreamSpeech: true));
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await WaitEvent(Http, Item.Id, "tts.segment", Deadline.Token);
        if (Changed) Base.Coordinator.Release.TrySetResult(); else await Client.CancelAsync(Item.Id, Deadline.Token);
        var Final = await WaitTerminal(Http, Item.Id, Deadline.Token);
        Assert.Equal(Changed ? "failed" : "cancelled", Final.Status);
        var Events = (await Http.GetFromJsonAsync<InteractionEvent[]>($"/api/client/interactions/{Item.Id}/events", Deadline.Token))!;
        Assert.DoesNotContain(Events, Event => Event.Type is "tts.audio" or "tts.completed");
        if (Changed) Assert.Single(Events, Event => Event.Type == "tts.failed");
    }
    [Fact]
    public async Task StreamingTtsFailureDoesNotDeadlockGenerationOrLoseText()
    {
        using var Base = new TestApplication(); Base.Coordinator.Release.TrySetResult();
        using var App = Base.WithWebHostBuilder(Builder => Builder.ConfigureServices(Services => Services.AddSingleton<ITextToSpeechProvider>(new FakeTts { Fail = true })));
        using var Http = App.CreateClient(); Http.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        var Client = new Assister.Client.AssisterClient(Http);
        var Conversation = await Client.CreateConversationAsync();
        var Item = await Client.SubmitAsync(Conversation.Id, new("speech-stream", "stream-tts-fail", Speak: true, StreamSpeech: true));
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Assert.Equal("Hello world. Another sentence.", (await WaitTerminal(Http, Item.Id, Deadline.Token)).Response);
        var Events = (await Http.GetFromJsonAsync<InteractionEvent[]>($"/api/client/interactions/{Item.Id}/events", Deadline.Token))!;
        Assert.Single(Events, Event => Event.Type == "tts.failed");
        Assert.DoesNotContain(Events, Event => Event.Type is "tts.segment" or "tts.audio");
    }
    private static async Task<byte[]> ReadAll(Stream Input)
    { using var Output = new MemoryStream(); await Input.CopyToAsync(Output); return Output.ToArray(); }
    private static async Task<InteractionEvent[]> WaitEvent(HttpClient Http, Guid Id, string Type, CancellationToken Token)
    {
        while (true)
        {
            var Events = (await Http.GetFromJsonAsync<InteractionEvent[]>($"/api/client/interactions/{Id}/events", Token))!;
            if (Events.Any(Event => Event.Type == Type)) return Events;
            await Task.Delay(20, Token);
        }
    }
    [Fact]
    public async Task UnusedUploadsCanBeDeletedThroughSdkWithOwnerIsolation()
    {
        using var App = new TestApplication();
        using var Http = App.CreateClient();
        Http.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        var Client = new Assister.Client.AssisterClient(Http);
        var Upload = await Client.UploadAttachmentAsync("notes"u8.ToArray(), "notes.txt", "text/plain");
        using var Other = App.CreateClient();
        Other.DefaultRequestHeaders.Authorization = new("Bearer", "other-client-test-credential-123456789");
        Assert.Equal(HttpStatusCode.NotFound, (await Other.DeleteAsync($"/api/client/attachments/{Upload.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Http.GetAsync($"/api/client/attachments/{Upload.Id}/metadata")).StatusCode);
        await Client.DeleteAttachmentAsync(Upload.Id);
        Assert.Equal(HttpStatusCode.NotFound, (await Http.GetAsync($"/api/client/attachments/{Upload.Id}")).StatusCode);
    }

    [Fact]
    public async Task PlaybackAfterLongStreamRefreshesContinuationOnce()
    {
        using var App = new TestApplication(UseFake: false).WithWebHostBuilder(Builder => Builder.ConfigureServices(Services =>
            Services.RemoveAll<Microsoft.Extensions.Hosting.IHostedService>()));
        using var Http = App.CreateClient();
        Http.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        var Store = App.Services.GetRequiredService<Assister.Interactions.InteractionStore>();
        var Conversation = Store.CreateConversation("local");
        var Item = Store.Submit(Conversation.Id, "local", new("hello", "long-playback"));
        var RoutingId = Guid.NewGuid();
        var Before = DateTimeOffset.UtcNow.AddMinutes(-2);
        using var Scope = App.Services.CreateScope();
        var Database = Scope.ServiceProvider.GetRequiredService<Assister.Persistence.AssisterDbContext>();
        var Context = new Assister.Tools.DeviceConversationContext { SourceDeviceId = "local", ResponseFinishedAt = Before };
        var Routing = new Assister.Persistence.Conversation { Id = RoutingId, SatelliteId = "client-conversation-" + Conversation.Id.ToString("N"),
            UpdatedAt = Before.ToUnixTimeSeconds(), DeviceContextJson = JsonSerializer.Serialize(Context) };
        Database.Conversations.Add(Routing);
        await Database.SaveChangesAsync();
        for (var Index = 0; Index < 300; Index++) Store.Append(Item.Id, "response.delta", new { text = "a" });
        Store.Append(Item.Id, "response.completed", new { routingConversationId = RoutingId });
        Store.SaveAudio(Item.Id, new byte[44]);
        Store.Append(Item.Id, "interaction.completed", new { }, "completed");
        var Client = new Assister.Client.AssisterClient(Http);
        var PlaybackId = Guid.NewGuid();
        await Client.ReportPlaybackAsync(Item.Id, new("started", PlaybackId));
        await Client.ReportPlaybackAsync(Item.Id, new("completed", PlaybackId));
        await Database.Entry(Routing).ReloadAsync();
        Assert.True(JsonSerializer.Deserialize<Assister.Tools.DeviceConversationContext>(Routing.DeviceContextJson)!.ResponseFinishedAt > Before);
        // A duplicate acknowledgement must not reopen the continuation window.
        Routing.DeviceContextJson = JsonSerializer.Serialize(Context);
        Routing.UpdatedAt = Before.ToUnixTimeSeconds();
        await Database.SaveChangesAsync();
        await Client.ReportPlaybackAsync(Item.Id, new("completed", PlaybackId));
        await Database.Entry(Routing).ReloadAsync();
        Assert.Equal(Before, JsonSerializer.Deserialize<Assister.Tools.DeviceConversationContext>(Routing.DeviceContextJson)!.ResponseFinishedAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ServerToneCuesAreOrderedReplayableAndRespectDisable(bool Enabled)
    {
        using var Base = new TestApplication(); Base.Coordinator.Release.TrySetResult();
        using var App = Base.WithWebHostBuilder(Builder => Builder.ConfigureAppConfiguration((_, Config) =>
            Config.AddInMemoryCollection(new Dictionary<string, string?> { ["Voice:Tones:Enabled"] = Enabled.ToString() })));
        using var Http = App.CreateClient(); Http.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        var Client = new Assister.Client.AssisterClient(Http);
        var Conversation = await Client.CreateConversationAsync();
        var Item = await Client.SubmitAsync(Conversation.Id, "Hello", "tone-cues");
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await WaitTerminal(Http, Item.Id, Deadline.Token);
        var Events = (await Http.GetFromJsonAsync<InteractionEvent[]>($"/api/client/interactions/{Item.Id}/events"))!;
        var Cues = Events.Where(Event => Event.Type == "tone.play").ToArray();
        if (!Enabled) { Assert.Empty(Cues); return; }
        Assert.Equal(new[] { "confirmed", "ai-think", "ai-thought", "done", "goodbye" },
            Cues.Select(Event => Event.Data.Deserialize<ToneCue>(Json)!.Name));
        Assert.True(Cues.Single(Event => Event.Data.GetProperty("name").GetString() == "done").Sequence < Events.First(Event => Event.Type == "response.delta").Sequence);
        Assert.True(Cues.Last().Sequence < Events.Single(Event => Event.Type == "interaction.completed").Sequence);
        foreach (var Event in Cues)
        {
            var Cue = Event.Data.Deserialize<ToneCue>(Json)!;
            Assert.Equal(Event.Timestamp.AddSeconds(5).ToUnixTimeSeconds(), Cue.ExpiresAt.ToUnixTimeSeconds());
            Assert.Equal("immediate", Cue.Placement);
            using var Audio = await Client.DownloadToneAsync(Cue.Name, Deadline.Token);
            Assert.True(Audio.CanRead);
        }
        var Ws = App.Server.CreateWebSocketClient(); Ws.ConfigureRequest = Request => Request.Headers.Authorization = "Bearer " + Token;
        var Observer = new Assister.Client.AssisterClient(Http, (Uri, Token) => Ws.ConnectAsync(Uri, Token));
        var Replayed = new List<InteractionEvent>();
        await foreach (var Event in Observer.ObserveAsync(Item.Id, Token: Deadline.Token)) Replayed.Add(Event);
        Assert.Equal(Cues.Select(Event => Event.EventId), Replayed.Where(Event => Event.Type == "tone.play").Select(Event => Event.EventId));
    }
    [Fact]
    public async Task SlowInteractionIssuesOneCueAndCancellationStopsFurtherCues()
    {
        using var Base = new TestApplication();
        using var App = Base.WithWebHostBuilder(Builder => Builder.ConfigureAppConfiguration((_, Config) =>
            Config.AddInMemoryCollection(new Dictionary<string, string?> { ["Voice:Tones:IssueAfterSeconds"] = "1" })));
        using var Http = App.CreateClient(); Http.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        var Client = new Assister.Client.AssisterClient(Http);
        var Conversation = await Client.CreateConversationAsync();
        var Item = await Client.SubmitAsync(Conversation.Id, "wait", "tone-cancel");
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        InteractionEvent[] Events;
        do
        {
            await Task.Delay(50, Deadline.Token);
            Events = (await Http.GetFromJsonAsync<InteractionEvent[]>($"/api/client/interactions/{Item.Id}/events", Deadline.Token))!;
        } while (!Events.Any(Event => Event.Type == "tone.play" && Event.Data.GetProperty("name").GetString() == "issue"));
        await Client.CancelAsync(Item.Id, Deadline.Token);
        await WaitTerminal(Http, Item.Id, Deadline.Token);
        Events = (await Http.GetFromJsonAsync<InteractionEvent[]>($"/api/client/interactions/{Item.Id}/events", Deadline.Token))!;
        Assert.Single(Events, Event => Event.Type == "tone.play" && Event.Data.GetProperty("name").GetString() == "issue");
        Assert.DoesNotContain(Events, Event => Event.Type == "tone.play" && Event.Data.GetProperty("name").GetString() is "error" or "goodbye");
        Assert.Equal("interaction.cancelled", Events.Last().Type);
    }
    [Fact]
    public async Task VoiceTranscriptTtsAndPlaybackHaveIndependentDurableStates()
    {
        var Stt = new FakeStt(); var Tts = new FakeTts();
        using var Base = new TestApplication(); Base.Coordinator.Release.TrySetResult();
        using var App = Base.WithWebHostBuilder(Builder => Builder.ConfigureServices(Services =>
        { Services.AddSingleton<ISpeechToTextProvider>(Stt); Services.AddSingleton<ITextToSpeechProvider>(Tts); }));
        using var Http = App.CreateClient(); Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        var Client = new Assister.Client.AssisterClient(Http);
        var Conversation = await Client.CreateConversationAsync();
        var Audio = await Client.UploadAttachmentAsync(new byte[3200], "voice.pcm", "audio/pcm");
        var Request = new SubmitInteraction("Voice input", "voice-key", AudioAttachmentId: Audio.Id, Speak: true);
        var Item = await Client.SubmitAsync(Conversation.Id, Request);
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var Final = await WaitTerminal(Http, Item.Id, Deadline.Token);
        Assert.Equal("completed", Final.Status); Assert.Equal("What time is it?", Final.Input);
        Assert.Equal("What time is it?", Base.Coordinator.LastRequest!.Message);
        var Events = (await Http.GetFromJsonAsync<InteractionEvent[]>($"/api/client/interactions/{Item.Id}/events"))!;
        Assert.Contains(Events, Event => Event.Type == "stt.partial"); Assert.Contains(Events, Event => Event.Type == "stt.final");
        Assert.True(Events.Single(Event => Event.Type == "response.completed").Sequence < Events.Single(Event => Event.Type == "tts.started").Sequence);
        Assert.Contains(Events, Event => Event.Type == "tts.completed");
        Assert.Equal("after-response-audio", Events.Single(Event => Event.Type == "tone.play" && Event.Data.GetProperty("name").GetString() == "goodbye").Data.GetProperty("placement").GetString());
        using var Wave = await Client.DownloadAudioAsync(Item.Id); using var Bytes = new MemoryStream(); await Wave.CopyToAsync(Bytes);
        Assert.True(Bytes.ToArray().AsSpan().StartsWith("RIFF"u8));
        Assert.Equal(Item.Id, (await Client.SubmitAsync(Conversation.Id, Request)).Id); // Transcript updates do not break submission idempotency.
        var Playback = Guid.NewGuid();
        var Ws = App.Server.CreateWebSocketClient(); Ws.ConfigureRequest = Request => Request.Headers.Authorization = "Bearer " + Token;
        var Following = new Assister.Client.AssisterClient(Http, (Uri, Token) => Ws.ConnectAsync(Uri, Token));
        await using (var Observer = Following.ObserveAsync(Item.Id, Final.LastSequence, Deadline.Token, FollowPlayback: true).GetAsyncEnumerator())
        {
            var Next = Observer.MoveNextAsync().AsTask();
            await Client.ReportPlaybackAsync(Item.Id, new("started", Playback));
            Assert.True(await Next); Assert.Equal("playback.started", Observer.Current.Type);
        }
        await Client.ReportPlaybackAsync(Item.Id, new("completed", Playback));
        var Sequence = (await Client.GetAsync(Item.Id))!.LastSequence;
        await Client.ReportPlaybackAsync(Item.Id, new("completed", Playback));
        Assert.Equal(Sequence, (await Client.GetAsync(Item.Id))!.LastSequence);
        Assert.Equal("completed", (await Client.GetAsync(Item.Id))!.Status);
        Tts.Fail = true;
        var NoSpeech = await Client.SubmitAsync(Conversation.Id, Request with { IdempotencyKey = "tts-fails" });
        Assert.Equal("completed", (await WaitTerminal(Http, NoSpeech.Id, Deadline.Token)).Status);
        Assert.Equal("Hello world", (await Client.GetAsync(NoSpeech.Id))!.Response);
        Assert.Equal(HttpStatusCode.NotFound, (await Http.GetAsync($"/api/client/interactions/{NoSpeech.Id}/audio")).StatusCode);
        Assert.Contains((await Http.GetFromJsonAsync<InteractionEvent[]>($"/api/client/interactions/{NoSpeech.Id}/events"))!, Event => Event.Type == "tts.failed");
        Assert.Contains((await Http.GetFromJsonAsync<InteractionEvent[]>($"/api/client/interactions/{NoSpeech.Id}/events"))!, Event => Event.Type == "tone.play" && Event.Data.GetProperty("name").GetString() == "issue");
        var Calls = Base.Coordinator.Calls; Stt.Fail = true;
        var NoTranscript = await Client.SubmitAsync(Conversation.Id, Request with { IdempotencyKey = "stt-fails" });
        Assert.Equal("failed", (await WaitTerminal(Http, NoTranscript.Id, Deadline.Token)).Status);
        Assert.Equal(Calls, Base.Coordinator.Calls);
        Assert.Contains((await Http.GetFromJsonAsync<InteractionEvent[]>($"/api/client/interactions/{NoTranscript.Id}/events"))!, Event => Event.Type == "tone.play" && Event.Data.GetProperty("name").GetString() == "error");
        Stt.Fail = false; Tts.Fail = false; Tts.Block = true;
        var StopSpeech = await Client.SubmitAsync(Conversation.Id, Request with { IdempotencyKey = "cancel-tts" });
        await Tts.Started.Task.WaitAsync(Deadline.Token); await Client.CancelAsync(StopSpeech.Id);
        Assert.Equal("cancelled", (await WaitTerminal(Http, StopSpeech.Id, Deadline.Token)).Status);
        Assert.Equal("Hello world", (await Client.GetAsync(StopSpeech.Id))!.Response);
    }
    [Fact]
    public async Task DeviceRequestsAreTargetedPermissionAwareAndCancelledOrExpired()
    {
        using var App = new TestApplication(); using var Http = App.CreateClient();
        Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        var Client = new Assister.Client.AssisterClient(Http); var Conversation = await Client.CreateConversationAsync();
        var Interaction = await Client.SubmitAsync(Conversation.Id, "wait", "device-interaction");
        using var TabletHttp = App.CreateClient(); TabletHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "tablet-client-test-credential-123456789");
        var Tablet = new Assister.Client.AssisterClient(TabletHttp);
        await Tablet.RegisterAsync(new("android_tablet", "Local test tablet", ["location.read"]));
        var Signals = App.Services.GetRequiredService<Assister.Interactions.ClientSignals>();
        var Parameters = JsonSerializer.SerializeToElement(new { });
        var Pending = Signals.RequestAsync(Interaction.Id, "tablet", "location.read", Parameters, TimeSpan.FromSeconds(5), CancellationToken.None);
        var Request = Assert.Single((await Tablet.GetDeviceRequestsAsync())!);
        var Ws = App.Server.CreateWebSocketClient(); Ws.ConfigureRequest = Request => Request.Headers.Authorization = "Bearer tablet-client-test-credential-123456789";
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var Socket = await Ws.ConnectAsync(new Uri("ws://localhost/api/client/device/stream"), Deadline.Token);
        Assert.Equal("connection.ready", (await Receive(Socket, Deadline.Token)).GetProperty("type").GetString());
        var Signal = await Receive(Socket, Deadline.Token);
        Assert.Equal("device.request", Signal.GetProperty("type").GetString());
        Assert.Equal(Request.RequestId, Signal.GetProperty("data").GetProperty("requestId").GetGuid());
        var Native = new Assister.Client.AssisterClient(TabletHttp, (Uri, Token) => Ws.ConnectAsync(Uri, Token));
        await using (var Observer = Native.ObserveDeviceRequestsAsync(Deadline.Token).GetAsyncEnumerator())
        { Assert.True(await Observer.MoveNextAsync()); Assert.Equal(Request.RequestId, Observer.Current.RequestId); }
        Assert.Empty((await Client.GetDeviceRequestsAsync())!);
        var Denied = new DeviceResponse(Request.RequestId, false, Error: new("permission_required", "Location permission is not granted."));
        Assert.Equal(HttpStatusCode.Conflict, (await Http.PostAsJsonAsync("/api/client/device/responses", Denied)).StatusCode);
        await Tablet.RespondAsync(Denied); Assert.Equal("permission_required", (await Pending).Error!.Code);
        await Tablet.RespondAsync(Denied); Assert.Empty((await Tablet.GetDeviceRequestsAsync())!);
        var Successful = Signals.RequestAsync(Interaction.Id, "tablet", "location.read", Parameters, TimeSpan.FromSeconds(5), CancellationToken.None);
        var SuccessRequest = Assert.Single((await Tablet.GetDeviceRequestsAsync())!);
        await Tablet.RespondAsync(new(SuccessRequest.RequestId, true, JsonSerializer.SerializeToElement(new { latitude = 51.5 })));
        Assert.True((await Successful).Success);
        Assert.Equal(HttpStatusCode.NotFound, (await Http.GetAsync($"/api/client/device/responses/{SuccessRequest.RequestId}")).StatusCode);
        var Saved = (await TabletHttp.GetFromJsonAsync<DeviceResponse>($"/api/client/device/responses/{SuccessRequest.RequestId}"))!;
        Assert.Equal(51.5, Saved.Result!.Value.GetProperty("latitude").GetDouble());
        var Progress = await Http.GetStringAsync($"/api/client/interactions/{Interaction.Id}/events");
        Assert.DoesNotContain("51.5", Progress);
        var Withdrawn = Signals.RequestAsync(Interaction.Id, "tablet", "location.read", Parameters, TimeSpan.FromSeconds(5), CancellationToken.None);
        await Tablet.RegisterAsync(new("android_tablet", "Local test tablet", []));
        Assert.Equal("device_unavailable", (await Withdrawn).Error!.Code);
        await Tablet.RegisterAsync(new("android_tablet", "Local test tablet", ["location.read"]));
        var Expired = await Signals.RequestAsync(Interaction.Id, "tablet", "location.read", Parameters, TimeSpan.FromMilliseconds(100), CancellationToken.None);
        Assert.Equal("device_timeout", Expired.Error!.Code);
        var Cancelled = Signals.RequestAsync(Interaction.Id, "tablet", "location.read", Parameters, TimeSpan.FromSeconds(5), CancellationToken.None);
        await Client.CancelAsync(Interaction.Id); Assert.Equal("cancelled", (await Cancelled).Error!.Code);
        Assert.Empty((await Tablet.GetDeviceRequestsAsync())!);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Signals.RequestAsync(Interaction.Id, "other", "location.read", Parameters, TimeSpan.FromSeconds(1), CancellationToken.None));
    }
    [Fact]
    public async Task TextAttachmentReachesRealModelBoundaryAndContextHasProvenance()
    {
        var Model = new CapturingModel();
        using var App = new TestApplication(UseFake: false).WithWebHostBuilder(Builder => Builder.ConfigureServices(Services => Services.AddSingleton<ILanguageModel>(Model)));
        using var Http = App.CreateClient();
        Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        var Client = new Assister.Client.AssisterClient(Http);
        var Attachment = await Client.UploadAttachmentAsync(System.Text.Encoding.UTF8.GetBytes("The meeting starts at 4 PM."), "notes.txt", "text/plain");
        var Conversation = await Client.CreateConversationAsync();
        var Item = await Client.SubmitAsync(Conversation.Id, new SubmitInteraction("Summarize the attached document.", "with-file", [Attachment.Id]));
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.Equal("completed", (await WaitTerminal(Http, Item.Id, Deadline.Token)).Status);
        Assert.Contains(Model.Request!.Messages, Message => Message.Content?.Contains("The meeting starts at 4 PM.") == true);
        var Context = (await Client.GetContextAsync(Item.Id))!;
        var Document = Assert.Single(Context, Record => Record.Type == "attachment");
        Assert.Equal(Attachment.Id, Document.Provenance.GetProperty("attachmentId").GetGuid());
        Assert.Equal("local", Document.Provenance.GetProperty("suppliedByClientId").GetString());
        Assert.Equal(new[] { 1 }, Document.ModelRounds);
        Assert.Contains("The meeting starts at 4 PM.", Document.Content);
        Assert.Single((await Client.GetAttachmentsAsync(Item.Id))!);
        var Events = (await Http.GetFromJsonAsync<InteractionEvent[]>($"/api/client/interactions/{Item.Id}/events"))!;
        Assert.Contains(Events, Event => Event.Type == "context.added");
        var Changed = await Http.PostAsJsonAsync($"/api/client/conversations/{Conversation.Id}/interactions", new SubmitInteraction("Summarize the attached document.", "with-file"));
        Assert.Equal(HttpStatusCode.Conflict, Changed.StatusCode);
        using var Other = App.CreateClient();
        Other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "other-client-test-credential-123456789");
        Assert.Equal(HttpStatusCode.NotFound, (await Other.GetAsync($"/api/client/attachments/{Attachment.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Other.GetAsync($"/api/client/interactions/{Item.Id}/context")).StatusCode);
        var OtherConversation = (await (await Other.PostAsync("/api/client/conversations", null)).Content.ReadFromJsonAsync<ClientConversation>())!;
        Assert.Equal(HttpStatusCode.Conflict, (await Other.PostAsJsonAsync($"/api/client/conversations/{OtherConversation.Id}/interactions", new SubmitInteraction("Summarize", "steal", [Attachment.Id]))).StatusCode);
    }
    [Fact]
    public async Task UploadLimitsAndUnsupportedImageProcessingAreExplicit()
    {
        using var App = new TestApplication();
        using var Http = App.CreateClient();
        Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        async Task<HttpResponseMessage> Upload(byte[] Bytes, string Type)
        {
            using var Content = new ByteArrayContent(Bytes); Content.Headers.ContentType = new(Type);
            return await Http.PostAsync("/api/client/attachments?name=test.bin&source=clipboard", Content);
        }
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await Upload(new byte[1048577], "text/plain")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload([255, 255], "text/plain")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload([1, 2, 3], "image/png")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload([1], "application/pdf")).StatusCode);
        var Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jP1sAAAAASUVORK5CYII=");
        var Image = (await (await Upload(Png, "image/png")).Content.ReadFromJsonAsync<ClientAttachment>())!;
        Assert.Equal("stored_only", Image.Processing);
        var Download = await Http.GetAsync($"/api/client/attachments/{Image.Id}");
        Assert.Equal(Png, await Download.Content.ReadAsByteArrayAsync());
        Assert.Equal("nosniff", Download.Headers.GetValues("X-Content-Type-Options").Single());
        var Conversation = (await (await Http.PostAsync("/api/client/conversations", null)).Content.ReadFromJsonAsync<ClientConversation>())!;
        var Rejected = await Http.PostAsJsonAsync($"/api/client/conversations/{Conversation.Id}/interactions", new SubmitInteraction("Describe the image", "image", [Image.Id]));
        Assert.Equal(HttpStatusCode.Conflict, Rejected.StatusCode);
        Assert.Equal("attachment_processing_unsupported", (await Rejected.Content.ReadFromJsonAsync<ProtocolError>())!.Code);
    }
    [Fact]
    public async Task RealCoordinatorEmitsIntentFeedbackAndPreservesAuthoritativeText()
    {
        using var App = new TestApplication(UseFake: false);
        using var Client = App.CreateClient();
        Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        var Conversation = (await (await Client.PostAsync("/api/client/conversations", null)).Content.ReadFromJsonAsync<ClientConversation>())!;
        var Item = (await (await Client.PostAsJsonAsync($"/api/client/conversations/{Conversation.Id}/interactions", new SubmitInteraction("turn light.protocol_missing on", "real-intent"))).Content.ReadFromJsonAsync<InteractionSnapshot>())!;
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var Final = await WaitTerminal(Client, Item.Id, Deadline.Token);
        Assert.Equal("failed", Final.Status); // An unconfigured HA connection must never issue a control.
        var Events = (await Client.GetFromJsonAsync<InteractionEvent[]>($"/api/client/interactions/{Item.Id}/events"))!;
        Assert.Contains(Events, Event => Event.Type == "step.started" && Event.Data.GetProperty("kind").GetString() == "IntentClassification");
        Assert.Contains(Events, Event => Event.Type == "tone.play" && Event.Data.GetProperty("name").GetString() == "intent-match");
        Assert.Equal(Final.Response, Events.Single(Event => Event.Type == "response.completed").Data.GetProperty("text").GetString());
        Assert.Equal(Final.Response, string.Concat(Events.Where(Event => Event.Type == "response.delta").Select(Event => Event.Data.GetProperty("text").GetString())));
        Assert.Equal(HttpStatusCode.OK, (await Client.GetAsync($"/api/client/interactions/{Item.Id}/trace")).StatusCode);
    }
    [Fact]
    public async Task NativeClientCanConsumeProtocolAndRelatedDevicesShareHistory()
    {
        using var App = new TestApplication();
        using var Http = App.CreateClient();
        Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        var Ws = App.Server.CreateWebSocketClient();
        Ws.ConfigureRequest = Request => Request.Headers.Authorization = "Bearer " + Token;
        var Client = new Assister.Client.AssisterClient(Http, (Uri, Token) => Ws.ConnectAsync(Uri, Token));
        var Conversation = await Client.CreateConversationAsync();
        var Item = await Client.SubmitAsync(Conversation.Id, "native client", "native-key");
        App.Coordinator.Release.TrySetResult();
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var Events = new List<InteractionEvent>();
        await foreach (var Event in Client.ObserveAsync(Item.Id, Token: Deadline.Token)) Events.Add(Event);
        Assert.Equal("Hello world", string.Concat(Events.Where(Event => Event.Type == "response.delta").Select(Event => Event.Data.GetProperty("text").GetString())));
        Assert.Equal("interaction.completed", Events.Last().Type);
        Assert.Equal(Enumerable.Range(1, Events.Count).Select(Value => (long)Value), Events.Select(Event => Event.Sequence));
        using var Tablet = App.CreateClient();
        Tablet.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "tablet-client-test-credential-123456789");
        Assert.Equal(HttpStatusCode.OK, (await Tablet.GetAsync($"/api/client/conversations/{Conversation.Id}")).StatusCode);
        var Count = 0;
        await foreach (var Event in Client.ObserveAsync(Item.Id, Events.Last().Sequence, Deadline.Token)) Count++;
        Assert.Equal(0, Count);
    }
    [Fact]
    public async Task StreamsBeforeCompletionReplaysAfterDisconnectAndCancels()
    {
        using var App = new TestApplication();
        using var Client = App.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.GetAsync("/api/client/conversations")).StatusCode);
        Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        var Conversation = await (await Client.PostAsync("/api/client/conversations", null)).Content.ReadFromJsonAsync<ClientConversation>();
        var Request = new SubmitInteraction("stream please", "first");
        var Submitted = await Client.PostAsJsonAsync($"/api/client/conversations/{Conversation!.Id}/interactions", Request);
        Assert.Equal(HttpStatusCode.Accepted, Submitted.StatusCode);
        var Item = (await Submitted.Content.ReadFromJsonAsync<InteractionSnapshot>())!;
        var Duplicate = await (await Client.PostAsJsonAsync($"/api/client/conversations/{Conversation.Id}/interactions", Request)).Content.ReadFromJsonAsync<InteractionSnapshot>();
        Assert.Equal(Item.Id, Duplicate!.Id);
        var Ws = App.Server.CreateWebSocketClient();
        Ws.ConfigureRequest = Request => Request.Headers.Authorization = "Bearer " + Token;
        using var Timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        long Cursor = 0;
        using (var Socket = await Ws.ConnectAsync(new Uri($"ws://localhost/api/client/interactions/{Item.Id}/stream"), Timeout.Token))
        {
            while (true)
            {
                var Event = await Receive(Socket, Timeout.Token);
                if (Event.TryGetProperty("sequence", out var Sequence)) Cursor = Sequence.GetInt64();
                if (Event.GetProperty("type").GetString() == "response.delta") break;
            }
            var Snapshot = await Client.GetFromJsonAsync<InteractionSnapshot>($"/api/client/interactions/{Item.Id}");
            Assert.Equal("responding", Snapshot!.Status);
            // Dispose disconnects this observer while server execution remains alive.
        }
        App.Coordinator.Release.TrySetResult();
        var Final = await WaitTerminal(Client, Item.Id, Timeout.Token);
        Assert.Equal("completed", Final.Status);
        Assert.Equal("Hello world", Final.Response);
        using (var Socket = await Ws.ConnectAsync(new Uri($"ws://localhost/api/client/interactions/{Item.Id}/stream?afterSequence={Cursor}"), Timeout.Token))
        {
            var Events = new List<InteractionEvent>();
            while (true)
            {
                var Event = await Receive(Socket, Timeout.Token);
                if (!Event.TryGetProperty("sequence", out _)) continue;
                Events.Add(Event.Deserialize<InteractionEvent>(Json)!);
                if (Event.GetProperty("type").GetString() == "interaction.completed") break;
            }
            Assert.Equal(Cursor + 1, Events[0].Sequence);
            Assert.Contains(Events, Event => Event.Type == "response.completed");
        }
        var Cancel = (await (await Client.PostAsJsonAsync($"/api/client/conversations/{Conversation.Id}/interactions", new SubmitInteraction("wait", "second"))).Content.ReadFromJsonAsync<InteractionSnapshot>())!;
        await Client.PostAsync($"/api/client/interactions/{Cancel.Id}/cancel", null);
        Assert.Equal("cancelled", (await WaitTerminal(Client, Cancel.Id, Timeout.Token)).Status);
        using var Other = App.CreateClient();
        Other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "other-client-test-credential-123456789");
        Assert.Equal(HttpStatusCode.NotFound, (await Other.GetAsync($"/api/client/interactions/{Item.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Other.GetAsync($"/api/client/interactions/{Item.Id}/events")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Other.GetAsync($"/api/client/conversations/{Conversation.Id}")).StatusCode);
        Client.DefaultRequestHeaders.Add("Origin", "https://hostile.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await Client.PostAsync("/api/client/conversations", null)).StatusCode);
    }
    [Fact]
    public async Task BrowserSessionAndFunctionalPageWork()
    {
        using var App = new TestApplication();
        using var Client = App.CreateClient();
        Assert.Contains("Conversation", await Client.GetStringAsync("/chat.html"));
        Assert.Equal(HttpStatusCode.OK, (await Client.PostAsJsonAsync("/api/client/session", new { token = Token })).StatusCode);
        var Protocol = await Client.GetFromJsonAsync<JsonElement>("/api/client/protocol");
        Assert.Equal(1, Protocol.GetProperty("protocolVersion").GetInt32());
        Assert.Equal(HttpStatusCode.NoContent, (await Client.DeleteAsync("/api/client/session")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client.GetAsync("/api/client/protocol")).StatusCode);
    }
    private static async Task<InteractionSnapshot> WaitTerminal(HttpClient Client, Guid Id, CancellationToken Token)
    {
        while (true)
        {
            var Item = (await Client.GetFromJsonAsync<InteractionSnapshot>($"/api/client/interactions/{Id}", Token))!;
            if (Item.Status is "completed" or "cancelled" or "failed") return Item;
            await Task.Delay(20, Token);
        }
    }
    private static async Task<JsonElement> Receive(WebSocket Socket, CancellationToken Token)
    {
        using var Stream = new MemoryStream();
        var Buffer = new byte[4096];
        WebSocketReceiveResult Result;
        do { Result = await Socket.ReceiveAsync(Buffer, Token); Assert.NotEqual(WebSocketMessageType.Close, Result.MessageType); Stream.Write(Buffer, 0, Result.Count); } while (!Result.EndOfMessage);
        return JsonSerializer.Deserialize<JsonElement>(Stream.ToArray());
    }
    private sealed class TestApplication(bool UseFake = true) : WebApplicationFactory<Program>
    {
        public FakeCoordinator Coordinator { get; } = new();
        protected override void ConfigureWebHost(IWebHostBuilder Builder)
        {
            Builder.ConfigureAppConfiguration((_, Config) => Config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Assister:DataPath"] = Path.Combine(Path.GetTempPath(), "assister-rich-" + Guid.NewGuid()),
                ["RichClients:Clients:local:Token"] = Token,
                ["RichClients:Clients:tablet:Token"] = "tablet-client-test-credential-123456789",
                ["RichClients:Clients:tablet:Owner"] = "local",
                ["RichClients:Clients:other:Token"] = "other-client-test-credential-123456789"
            }));
            if (UseFake) Builder.ConfigureServices(Services => Services.AddScoped<IRequestCoordinator>(_ => Coordinator));
        }
    }
    private sealed class CapturingModel : ILanguageModel
    {
        public LlmRequest? Request { get; private set; }
        public Task<LlmResponse> CompleteAsync(LlmRequest Input, CancellationToken Token)
        { Request = Input; return Task.FromResult(new LlmResponse("The meeting starts at 4 PM.", [], "stop")); }
        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest Input, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken Token)
        { yield return new(Completed: await CompleteAsync(Input, Token)); }
    }
    private sealed class FakeCoordinator : IStreamingRequestCoordinator
    {
        public UserRequest? LastRequest { get; private set; }
        public int Calls { get; private set; }
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<RequestResult> ProcessAsync(UserRequest Request, CancellationToken Token) => ProcessStreamingAsync(Request, (_, _) => Task.CompletedTask, Token);
        public async Task<RequestResult> ProcessStreamingAsync(UserRequest Request, Func<string, CancellationToken, Task> OnText, CancellationToken Token)
        {
            LastRequest = Request; Calls++;
            InteractionFeedback.Emit("step.started", new { stepId = Guid.NewGuid(), label = "Running local test model" });
            await Assister.Voice.VoiceFeedback.EmitAsync("ai-think", Token);
            await Assister.Voice.VoiceFeedback.EmitAsync("ai-thought", Token);
            var Speech = Request.Message.StartsWith("speech-stream", StringComparison.Ordinal);
            if (Request.Message == "speech-stream-large")
            {
                var Long = new string('a', 17000); await OnText(Long, Token);
                return new(Long, Request.ConversationId, "test-model", Guid.NewGuid(), "succeeded", [], null, 0);
            }
            await OnText(Speech ? "Hello world. " : "Hello", Token);
            if (Request.Message == "wait") await Task.Delay(Timeout.InfiniteTimeSpan, Token);
            else await Release.Task.WaitAsync(Token);
            if (Request.Message == "speech-stream-changed") return new("The language model is unavailable.", Request.ConversationId, "language-model", Guid.NewGuid(), "unavailable", [], null, 0);
            await OnText(Speech ? "Another sentence." : " world", Token);
            return new(Speech ? "Hello world. Another sentence." : "Hello world", Request.ConversationId, "test-model", Guid.NewGuid(), "succeeded", [], null, 0);
        }
    }
    private sealed class FakeStt : IStreamingSpeechToTextProvider
    {
        public bool Fail { get; set; }
        public Task<TranscriptionResult> TranscribeAsync(IAsyncEnumerable<AudioChunk> Audio, SpeechToTextOptions Options, CancellationToken Token)
            => TranscribeStreamingAsync(Audio, Options, (_, _) => Task.CompletedTask, Token);
        public async Task<TranscriptionResult> TranscribeStreamingAsync(IAsyncEnumerable<AudioChunk> Audio, SpeechToTextOptions Options, Func<string, CancellationToken, Task> OnPartial, CancellationToken Token)
        {
            await foreach (var Chunk in Audio.WithCancellation(Token)) Assert.Equal(16000, Chunk.SampleRate);
            if (Fail) throw new IOException("Unavailable test STT");
            await OnPartial("What time", Token); return new("What time is it?", "en");
        }
    }
    private sealed class FakeTts : ITextToSpeechProvider
    {
        public bool Fail { get; set; }
        public bool Block { get; set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async IAsyncEnumerable<AudioChunk> SynthesizeAsync(string Text, TextToSpeechOptions Options, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken Token)
        {
            await Task.Yield(); if (Fail) throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused);
            if (Block) { Started.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, Token); }
            yield return new(new byte[3200], 16000, 2, 1);
        }
    }
}
