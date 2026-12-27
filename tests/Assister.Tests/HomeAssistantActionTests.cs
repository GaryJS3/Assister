using System.Net;
using System.Text.Json;
using Assister.Modules.HomeAssistant;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Assister.Tests;

public sealed class HomeAssistantActionTests
{
    [Fact]
    public async Task ColorValidatesGroupMembersAndConfirmsRgbWithoutResending()
    {
        var Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["HomeAssistant:Url"] = "https://home.example/",
            ["HomeAssistant:Token"] = "test",
            ["HomeAssistant:ConfirmationTimeoutSeconds"] = "0.1"
        }).Build();
        var Cache = new HomeAssistantStateCache(Configuration);
        using var Connection = new HomeAssistantClient(Configuration, Cache, () => new FakeConnection(), NullLogger<HomeAssistantClient>.Instance);
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Connection.StartAsync(Deadline.Token);
        try
        {
            while (Connection.Status != "Connected") await Task.Delay(10, Deadline.Token);
            Cache.Load(JsonSerializer.Deserialize<JsonElement>("""
                [
                  {"entity_id":"light.desk","state":"off","attributes":{"supported_color_modes":["xy"]}},
                  {"entity_id":"light.warm","state":"on","attributes":{"supported_color_modes":["color_temp"]}},
                  {"entity_id":"light.group","state":"on","attributes":{"supported_color_modes":["rgb"],"entity_id":["light.desk","light.warm"]}}
                ]
                """), JsonSerializer.Deserialize<JsonElement>("""{"light":{"turn_on":{}}}"""), default, default, default);
            var Transport = new RecordingHandler { Rgb = [248, 3, 0] };
            using var Http = new HttpClient(Transport);
            var Client = new HomeAssistantActionClient(Http, Configuration, Connection, Cache);
            var Red = new HomeAssistantControl(HomeAssistantAction.SetColor, ["light.desk"], Color: "red");
            foreach (var Invalid in new[] { Red with { Color = "unknown" }, Red with { Action = HomeAssistantAction.TurnOn },
                Red with { BrightnessPercent = 50 }, Red with { EntityIds = ["light.group"] }, Red with { EntityIds = ["light.desk", "light.warm"] } })
                await Assert.ThrowsAsync<InvalidOperationException>(() => Client.ControlAsync(Invalid, Deadline.Token));
            Assert.Empty(Transport.Paths);

            await Client.ControlAsync(Red, Deadline.Token);
            Assert.Equal(["/api/services/light/turn_on", "/api/states/light.desk"], Transport.Paths);
            Assert.Equal([255, 0, 0], Transport.Body.GetProperty("rgb_color").Deserialize<int[]>()!);
            Assert.False(Transport.Body.TryGetProperty("brightness_pct", out _));
            Transport.Rgb = [0, 0, 255];
            await Assert.ThrowsAsync<HomeAssistantConfirmationException>(() => Client.ControlAsync(Red, Deadline.Token));
            Transport.Rgb = null;
            await Assert.ThrowsAsync<HomeAssistantConfirmationException>(() => Client.ControlAsync(Red, Deadline.Token));
            Assert.Equal(3, Transport.Calls);
        }
        finally { await Connection.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task PhoneLocatorValidatesTheAppAndPostsOneFixedAlertWithoutPowerReadback()
    {
        var Configuration = new ConfigurationBuilder().AddJsonFile("appsettings.json")
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["HomeAssistant:Url"] = "https://home.example/",
                ["HomeAssistant:Token"] = "test",
                ["HomeAssistant:ReadOnlyEntities:0"] = "notify.megsphone"
            }).Build();
        var Cache = new HomeAssistantStateCache(Configuration);
        using var Connection = new HomeAssistantClient(Configuration, Cache, () => new FakeConnection(), NullLogger<HomeAssistantClient>.Instance);
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Connection.StartAsync(Deadline.Token);
        try
        {
            while (Connection.Status != "Connected") await Task.Delay(10, Deadline.Token);
            string[] Ids = ["notify.garyspixels8", "notify.garysfolds", "notify.megsphone", "notify.watch", "sensor.keys"];
            Cache.Load(JsonSerializer.SerializeToElement(Ids.Select(entity_id => new { entity_id, state = "unknown", attributes = new { } })),
                JsonSerializer.Deserialize<JsonElement>("""{"notify":{"mobile_app_garyspixels8":{},"mobile_app_megsphone":{},"mobile_app_watch":{}}}"""),
                JsonSerializer.SerializeToElement(Ids.Select(entity_id => new { entity_id, platform = "mobile_app" })), default, default);
            var Transport = new RecordingHandler();
            using var Http = new HttpClient(Transport);
            var Client = new HomeAssistantActionClient(Http, Configuration, Connection, Cache);
            var Ring = new HomeAssistantControl(HomeAssistantAction.RingPhone, ["notify.garyspixels8"]);
            foreach (var Id in Ids.Skip(1))
                await Assert.ThrowsAnyAsync<InvalidOperationException>(() => Client.ControlAsync(Ring with { EntityIds = [Id] }, Deadline.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Client.ControlAsync(Ring with { EntityIds = Ids[..2] }, Deadline.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Client.ControlAsync(Ring with { BrightnessPercent = 50 }, Deadline.Token));
            Assert.Empty(Transport.Paths);

            await Client.ControlAsync(Ring, Deadline.Token);
            Assert.Equal(["/api/services/notify/mobile_app_garyspixels8"], Transport.Paths);
            Assert.Equal("Bearer test", Transport.Authorization);
            Assert.Equal("TTS", Transport.Body.GetProperty("message").GetString());
            var Data = Transport.Body.GetProperty("data");
            Assert.Equal("alarm_stream_max", Data.GetProperty("media_stream").GetString());
            Assert.Equal("high", Data.GetProperty("priority").GetString());
            Assert.Equal(0, Data.GetProperty("ttl").GetInt32());
            Assert.Contains("over here", Data.GetProperty("tts_text").GetString());

            Transport.ResponseStatus = HttpStatusCode.BadRequest;
            await Assert.ThrowsAsync<InvalidOperationException>(() => Client.ControlAsync(Ring, Deadline.Token));
            Assert.Equal(2, Transport.Calls);
            Cache.SetStale(true);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Client.ControlAsync(Ring, Deadline.Token));
            Assert.Equal(2, Transport.Calls);
        }
        finally { await Connection.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task ReadOnlyTargetsBlockWholeBatchesNestedGroupsAndFanPowerBeforeTransport()
    {
        var Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["HomeAssistant:Url"] = "https://home.example/",
            ["HomeAssistant:Token"] = "test",
            ["HomeAssistant:ReadOnlyAreas:0"] = "mdf",
            ["HomeAssistant:ReadOnlyEntities:0"] = "switch.ipmi_server_2_chassis"
        }).Build();
        var Cache = new HomeAssistantStateCache(Configuration);
        using var Connection = new HomeAssistantClient(Configuration, Cache, () => new FakeConnection(), NullLogger<HomeAssistantClient>.Instance);
        await Connection.StartAsync(CancellationToken.None);
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            while (Connection.Status != "Connected") { await Task.Delay(10, Deadline.Token); }
            static JsonElement Json(string Text) => JsonSerializer.Deserialize<JsonElement>(Text);
            Cache.Load(Json("""
                [
                  {"entity_id":"switch.desk","state":"on","attributes":{}},
                  {"entity_id":"switch.rack","state":"on","attributes":{}},
                  {"entity_id":"switch.ipmi_server_2_chassis","state":"on","attributes":{}},
                  {"entity_id":"switch.strip","state":"on","attributes":{"group_entities":["switch.rack"]}},
                  {"entity_id":"switch.all","state":"on","attributes":{"entity_id":["switch.desk","switch.strip"]}},
                  {"entity_id":"fan.rack","state":"off","attributes":{"supported_features":1}}
                ]
                """), Json("""{"switch":{"turn_on":{},"turn_off":{}},"fan":{"turn_on":{},"set_percentage":{}}}"""),
                Json("""[{"entity_id":"switch.rack","device_id":"pdu"},{"entity_id":"fan.rack","area_id":"mdf"}]"""),
                Json("""[{"id":"pdu","parent_device_id":"rack"},{"id":"rack","area_id":"mdf"}]"""),
                Json("""[{"area_id":"mdf","name":"Equipment Room"}]"""));
            var Transport = new RecordingHandler();
            using var Http = new HttpClient(Transport);
            var Client = new HomeAssistantActionClient(Http, Configuration, Connection, Cache);
            HomeAssistantControl[] Blocked =
            [
                new(HomeAssistantAction.TurnOff, ["switch.desk", "switch.rack"]),
                new(HomeAssistantAction.TurnOn, ["switch.all"]),
                new(HomeAssistantAction.TurnOff, ["switch.ipmi_server_2_chassis"]),
                new(HomeAssistantAction.SetFanSpeed, ["fan.rack"], SpeedPercent: 50)
            ];
            foreach (var Control in Blocked)
            {
                var Error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => Client.ControlAsync(Control, Deadline.Token));
                Assert.Contains("read-only", Error.Message, StringComparison.OrdinalIgnoreCase);
            }
            Assert.Empty(Transport.Paths);

            await Client.ControlAsync(new(HomeAssistantAction.TurnOff, ["switch.desk"]), Deadline.Token);
            Assert.Equal(["/api/services/switch/turn_off", "/api/states/switch.desk"], Transport.Paths);
        }
        finally { await Connection.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData(75, true)]
    [InlineData(75, true, false)]
    [InlineData(0, true)]
    [InlineData(0)]
    [InlineData(50)]
    [InlineData(35)]
    [InlineData(100)]
    public async Task FanSpeedUsesPercentageServiceAndConfirmsSpeed(int Speed, bool InitiallyOff = false, bool PowerConfirmed = true)
    {
        var Cache = new HomeAssistantStateCache();
        var Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["HomeAssistant:Url"] = "https://home.example/", ["HomeAssistant:Token"] = "test" }).Build();
        using var Connection = new HomeAssistantClient(Configuration, Cache, () => new FakeConnection(), NullLogger<HomeAssistantClient>.Instance);
        await Connection.StartAsync(CancellationToken.None);
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            while (Connection.Status != "Connected") { await Task.Delay(10, Deadline.Token); }
            Cache.ApplyEvent(JsonSerializer.Deserialize<JsonElement>("""{"entity_id":"fan.office","new_state":{"entity_id":"fan.office","state":"on","attributes":{"supported_features":1,"percentage":25,"percentage_step":25}}}"""));
            var Handler = new RecordingHandler();
            if (InitiallyOff)
            {
                Cache.ApplyEvent(JsonSerializer.Deserialize<JsonElement>("""{"entity_id":"fan.office","new_state":{"entity_id":"fan.office","state":"off","attributes":{"friendly_name":" ","supported_features":1,"percentage":80,"percentage_step":10}}}"""));
                Assert.Equal("office", Cache.Snapshot().Entities.Single(Item => Item.EntityId == "fan.office").Name);
            }
            using var FanHttp = new HttpClient(Handler);
            var Client = new HomeAssistantActionClient(FanHttp, Configuration, Connection, Cache);
            if (!PowerConfirmed)
            {
                Handler.ConfirmState = false;
                Configuration["HomeAssistant:ConfirmationTimeoutSeconds"] = "0.1";
                await Assert.ThrowsAsync<HomeAssistantConfirmationException>(() =>
                    Client.ControlAsync(new(HomeAssistantAction.SetFanSpeed, ["fan.office"], SpeedPercent: Speed), Deadline.Token));
                Assert.Equal(1, Handler.Calls);
                Assert.Equal("/api/services/fan/turn_on", Handler.Url!.AbsolutePath);
                return;
            }
            await Client.ControlAsync(new(HomeAssistantAction.SetFanSpeed, ["fan.office"], SpeedPercent: Speed), Deadline.Token);
            Assert.Equal("/api/services/fan/set_percentage", Handler.Url!.AbsolutePath);
            Assert.Equal(Speed, Handler.Body.GetProperty("percentage").GetInt32());
            Assert.False(Handler.Body.TryGetProperty("brightness_pct", out _));
            if (InitiallyOff && Speed > 0)
            {
                Assert.Equal(["/api/services/fan/turn_on", "/api/states/fan.office", "/api/services/fan/set_percentage", "/api/states/fan.office"], Handler.Paths);
                return;
            }
            Assert.Equal(1, Handler.Calls);
            if (Speed > 0)
            {
                Handler.PercentageOverride = 1;
                using var WrongSpeed = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client.ControlAsync(new(HomeAssistantAction.SetFanSpeed, ["fan.office"], SpeedPercent: Speed), WrongSpeed.Token));
                Assert.Equal(2, Handler.Calls);
                Configuration["HomeAssistant:ConfirmationTimeoutSeconds"] = "0.1";
                await Assert.ThrowsAsync<HomeAssistantConfirmationException>(() => Client.ControlAsync(new(HomeAssistantAction.SetFanSpeed, ["fan.office"], SpeedPercent: Speed), Deadline.Token));
                Assert.Equal(3, Handler.Calls); // Accepted once per call, never automatically resent.
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => Client.ControlAsync(new(HomeAssistantAction.SetFanSpeed, ["light.desk"], SpeedPercent: 50), Deadline.Token));
        }
        finally { await Connection.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData(HomeAssistantAction.TurnOn, null, "turn_on")]
    [InlineData(HomeAssistantAction.TurnOff, null, "turn_off")]
    [InlineData(HomeAssistantAction.SetBrightness, 50, "turn_on")]
    [InlineData(HomeAssistantAction.SetBrightness, 0, "turn_off")]
    public async Task ControlsUseFixedServiceRoutesValidatedTargetsAndFixedLengthJson(HomeAssistantAction Action, int? Percent, string Service)
    {
        var Cache = new HomeAssistantStateCache();
        var Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["HomeAssistant:Url"] = "https://home.example/",
            ["HomeAssistant:Token"] = "test-token"
        }).Build();
        using var Connection = new HomeAssistantClient(Configuration, Cache, () => new FakeConnection(), NullLogger<HomeAssistantClient>.Instance);
        await Connection.StartAsync(CancellationToken.None);
        using var Deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            while (Connection.Status != "Connected")
            {
                await Task.Delay(10, Deadline.Token);
            }
            var Transport = new RecordingHandler();
            using var Http = new HttpClient(Transport);
            var Client = new HomeAssistantActionClient(Http, Configuration, Connection, Cache);
            var Control = new HomeAssistantControl(Action, ["light.desk"], Percent);
            await Client.ControlAsync(Control, Deadline.Token);
            Assert.Equal($"https://home.example/api/services/light/{Service}", Transport.Url!.AbsoluteUri);
            Assert.Equal("Bearer test-token", Transport.Authorization);
            Assert.NotNull(Transport.ContentLength);
            Assert.Equal("light.desk", Transport.Body.GetProperty("entity_id")[0].GetString());
            Assert.Equal(Action == HomeAssistantAction.SetBrightness && Percent > 0, Transport.Body.TryGetProperty("brightness_pct", out _));

            Cache.SetStale(true);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Client.ControlAsync(Control, Deadline.Token));
            Assert.Equal(1, Transport.Calls);
            Cache.SetStale(false);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Client.ControlAsync(new(Action, ["light.missing"], Percent), Deadline.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Client.ControlAsync(new(HomeAssistantAction.SetBrightness, ["light.desk"], 101), Deadline.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Client.ControlAsync(new((HomeAssistantAction)999, ["light.desk"]), Deadline.Token));
            Assert.Equal(1, Transport.Calls);

            Transport.ResponseStatus = HttpStatusCode.Unauthorized;
            await Assert.ThrowsAsync<InvalidOperationException>(() => Client.ControlAsync(Control, Deadline.Token));
            Assert.Equal(2, Transport.Calls);

            Transport.ResponseStatus = HttpStatusCode.OK;
            Transport.ConfirmState = false;
            using var NoChange = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client.ControlAsync(Control, NoChange.Token));
            Assert.Equal(3, Transport.Calls); // One mutation, regardless of readback retries.
            Assert.True(Transport.Reads >= 2);
        }
        finally { await Connection.StopAsync(CancellationToken.None); }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public int Calls
        {
            get; private set;
        }
        public Uri? Url
        {
            get; private set;
        }
        public string? Authorization
        {
            get; private set;
        }
        public long? ContentLength
        {
            get; private set;
        }
        public JsonElement Body
        {
            get; private set;
        }
        public HttpStatusCode ResponseStatus { get; set; } = HttpStatusCode.OK;
        public bool ConfirmState { get; set; } = true;
        public int? PercentageOverride { get; set; }
        public int[]? Rgb { get; set; }
        public int Reads { get; private set; }
        public List<string> Paths { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage Request, CancellationToken CancellationToken)
        {
            Paths.Add(Request.RequestUri!.AbsolutePath);
            if (Request.Method == HttpMethod.Get)
            {
                Reads++;
                var Fan = Body.TryGetProperty("percentage", out var SpeedValue);
                var Off = Url!.AbsolutePath.EndsWith("turn_off", StringComparison.Ordinal) || Fan && SpeedValue.GetInt32() == 0;
                var Percent = Body.TryGetProperty("brightness_pct", out var Value) ? Value.GetInt32() : 100;
                var State = ConfirmState ? Off ? "off" : "on" : "unknown";
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
                {
                    entity_id = Body.GetProperty("entity_id")[0].GetString(), state = State, attributes = new { rgb_color = Rgb, brightness = (int)Math.Round(Percent * 255.0 / 100), percentage = PercentageOverride ?? (Fan ? (int)(Math.Ceiling(SpeedValue.GetInt32() / 25.0) * 25) : 0), supported_features = 1, percentage_step = 25 }
                })) };
            }
            Calls++;
            Url = Request.RequestUri;
            Authorization = Request.Headers.Authorization?.ToString();
            ContentLength = Request.Content!.Headers.ContentLength;
            Body = JsonSerializer.Deserialize<JsonElement>(await Request.Content.ReadAsStringAsync(CancellationToken));
            return new(ResponseStatus);
        }
    }

    private sealed class FakeConnection : IHomeAssistantConnection
    {
        private readonly Queue<JsonElement> Messages = new();
        public FakeConnection()
        {
            Messages.Enqueue(Json("""{"type":"auth_required"}"""));
            Messages.Enqueue(Json("""{"type":"auth_ok"}"""));
        }

        public Task ConnectAsync(Uri Url, CancellationToken Token) => Task.CompletedTask;
        public Task SendAsync(object Message, CancellationToken Token)
        {
            var Data = JsonSerializer.SerializeToElement(Message);
            if (Data.GetProperty("type").GetString() == "auth")
            {
                return Task.CompletedTask;
            }
            var Result = Data.GetProperty("type").GetString() switch
            {
                "get_states" => """[{"entity_id":"light.desk","state":"on","attributes":{"supported_color_modes":["brightness"]}}]""",
                "get_services" => """{"light":{"turn_on":{},"turn_off":{}},"fan":{"turn_on":{},"turn_off":{},"set_percentage":{}}}""",
                "subscribe_events" => "null",
                _ => "[]"
            };
            Messages.Enqueue(Json($$"""{"type":"result","id":{{Data.GetProperty("id").GetInt32()}},"success":true,"result":{{Result}}}"""));
            return Task.CompletedTask;
        }

        public async Task<JsonElement> ReceiveAsync(CancellationToken Token)
        {
            if (Messages.Count == 0)
            {
                await Task.Delay(Timeout.Infinite, Token);
            }
            return Messages.Dequeue();
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        private static JsonElement Json(string Text) => JsonSerializer.Deserialize<JsonElement>(Text);
    }
}
