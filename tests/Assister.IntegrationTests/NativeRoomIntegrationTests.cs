using System.Net;
using System.Net.WebSockets;
using Assister.Contracts;
using Assister.Satellites;
using Assister.Voice;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Assister.IntegrationTests;

// Isolated controller and test sockets. No microphone, connected rooms or HA endpoints.
public sealed class NativeRoomIntegrationTests
{
    private const string Office = "test-legacy-room-credential-000000000001";
    private const string Kitchen = "test-second-room-credential-000000000002";
    private const string Bedroom = "test-pending-room-credential-000000000003";

    [Fact]
    public async Task LegacyOfficeAndApprovedRoomKeepDistinctAnnouncementConnections()
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var Token = Deadline.Token;
        await using var App = new Host();

        Task<WebSocket> Connect(string Key, string? Device = null)
        {
            var Client = App.Server.CreateWebSocketClient();
            Client.ConfigureRequest = Request =>
            {
                Request.Headers["X-Office-Token"] = Key;
                if (Device != null) Request.Headers["X-Native-Device"] = Device;
            };
            return Client.ConnectAsync(new("ws://localhost/api/office/output"), Token);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => Connect(Kitchen));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Connect(Office, "two"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Connect(Bedroom, "three"));
        using var Original = await Connect(Office);
        using var Accepted = await Connect(Kitchen, "two");
        var Manager = App.Services.GetRequiredService<SatelliteManager>();
        while (Manager.Count != 2) await Task.Delay(5, Token);
        Assert.True(Manager.TryGet("echomuse-one", out var First));
        Assert.Equal("office", First!.Area);
        Assert.True(Manager.TryGet("echomuse-two", out var Second));
        Assert.Equal("kitchen", Second!.Area);
        Assert.Equal("Kitchen", Second.Name);
        Assert.False(Manager.TryGet("echomuse-three", out _));
        await Accepted.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", Token);
        while (Manager.Count != 1) await Task.Delay(5, Token);
        Assert.Equal("echomuse-one", Assert.Single(Manager.ConnectedIds));
        await Original.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", Token);
    }

    [Fact]
    public async Task OnlyTheApprovedRoomCanStartAndConfirmItsStreamedTurn()
    {
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var App = new Host();
        using var Http = App.CreateClient();
        LiveAssistantCoordinator Client(string Key) =>
            new(Http, NullLogger<LiveAssistantCoordinator>.Instance, Options: new(Key));
        const string Text = "What time is it?";
        static UserRequest Request(string Device, string Area) => new(Text, "echomuse-" + Device, Area, NewConversation: true)
        {
            VoiceTrace = new(Guid.NewGuid(), 3, 5, Text, Text, Text, "en", 6)
        };

        var Token = Deadline.Token;
        var HostClient = Client(Kitchen);
        var Turn = Request("two", "kitchen");
        Assert.Equal("unavailable", (await Client(Office).ProcessAsync(Turn, Token)).Outcome);
        Assert.Equal("unavailable", (await HostClient.ProcessAsync(Turn with { Area = "office" }, Token)).Outcome);
        Assert.Equal("unavailable", (await Client(Bedroom).ProcessAsync(Request("three", "bedroom"), Token)).Outcome);
        var Parts = new List<string>();
        var Reply = await HostClient.ProcessStreamingAsync(Turn, (Part, _) =>
        {
            Parts.Add(Part);
            return Task.CompletedTask;
        }, Token);
        Assert.Equal("succeeded", Reply.Outcome);
        Assert.Equal(Reply.SpokenResponse ?? Reply.Response, Assert.Single(Parts));
        var Id = Reply.ConversationId!.Value;
        var Other = await Assert.ThrowsAsync<HttpRequestException>(() =>
            Client(Office).ReportPlaybackAsync(Id, Reply.RunId, Turn.SatelliteId));
        Assert.Equal(HttpStatusCode.Forbidden, Other.StatusCode);
        await HostClient.ReportPlaybackAsync(Id, Reply.RunId, Turn.SatelliteId);
    }

    private sealed class Host : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder Builder)
        {
            Builder.ConfigureAppConfiguration((_, Config) =>
            {
                var Settings = new Dictionary<string, string?>
                {
                    ["Assister:DataPath"] = Path.Combine(Path.GetTempPath(), "assister-tests", Guid.NewGuid().ToString()),
                    ["HomeAssistant:Url"] = "", ["LanguageModel:BaseUrl"] = "",
                    ["OfficeOutput:DeviceId"] = "one", ["OfficeOutput:Token"] = Office
                };
                foreach (var (Name, Id, Key, Accepted) in new[] { ("Kitchen", "two", Kitchen, true), ("Bedroom", "three", Bedroom, false) })
                {
                    var Prefix = "NativeRooms:" + Name + ":";
                    Settings[Prefix + "Enabled"] = "true";
                    Settings[Prefix + "Name"] = Name;
                    Settings[Prefix + "Area"] = Name.ToLowerInvariant();
                    Settings[Prefix + "DeviceId"] = Id;
                    Settings[Prefix + "Token"] = Key;
                    Settings[Prefix + "PrivateCaptureVerified"] = "true";
                    Settings[Prefix + "MuteAndDisconnectVerified"] = "true";
                    Settings[Prefix + "PlaybackVerified"] = "true";
                    Settings[Prefix + "InterruptionVerified"] = Accepted.ToString();
                }
                Config.AddInMemoryCollection(Settings);
            });
        }
    }
}
