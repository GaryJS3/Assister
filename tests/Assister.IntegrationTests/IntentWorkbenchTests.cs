using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Assister.Contracts;
using Assister.Intents;
using Assister.Modules.HomeAssistant;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Assister.IntegrationTests;

public sealed class IntentWorkbenchTests
{
    [Fact]
    public async Task ColorPreviewAndKitchenFollowUpUseTheSameGameRoomLight()
    {
        await using var Factory = new TestApplication();
        using var Http = Factory.CreateClient();
        var Cache = Factory.Services.GetRequiredService<HomeAssistantStateCache>();
        Cache.Load(JsonSerializer.Deserialize<JsonElement>("""
            [{"entity_id":"light.game_room_smart_light","state":"off","attributes":{"friendly_name":"Game Room Smart Light","supported_color_modes":["rgb"]}},
             {"entity_id":"light.kitchen","state":"on","attributes":{"friendly_name":"Kitchen Light","supported_color_modes":["brightness"]}}]
            """), JsonSerializer.Deserialize<JsonElement>("""{"light":{"turn_on":{}}}"""), JsonSerializer.Deserialize<JsonElement>("""
            [{"entity_id":"light.game_room_smart_light","area_id":"game_room"},{"entity_id":"light.kitchen","area_id":"kitchen"}]
            """), default, JsonSerializer.Deserialize<JsonElement>("""
            [{"area_id":"game_room","name":"Game Room"},{"area_id":"kitchen","name":"Kitchen"}]
            """));
        var Plan = await InspectAsync(Http, "Set the game room light to red.");
        Assert.True(Plan.StateChanging);
        Assert.True(Plan.CanExecute);
        Assert.Equal("Set to red.", Plan.Response);
        Assert.Equal(["light.game_room_smart_light"], Plan.EntityIds);
        Assert.Equal("unsupported", (await InspectAsync(Http, "Set the kitchen light to red.")).Outcome);
        Assert.Empty(Factory.Actions.Calls);

        async Task<RequestResult> Send(string Message, Guid? Conversation = null)
        {
            using var Response = await Http.PostAsJsonAsync("/api/test/message", new UserRequest(Message, "test-kitchen", "kitchen", Conversation));
            return (await Response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<RequestResult>())!;
        }
        var First = await Send("Turn on the game room lights.");
        Assert.Equal("succeeded", First.Outcome);
        var Second = await Send("Set it to red.", First.ConversationId);
        Assert.Equal(First.ConversationId, Second.ConversationId);
        Assert.Equal(Plan.Response, Second.Response);
        Assert.Equal(Plan.EntityIds, Second.EntityIds);
        Assert.Equal(2, Factory.Actions.Calls.Count);
        Assert.Equal("red", Factory.Actions.Calls.Last().Color);
    }

    [Fact]
    public async Task PhoneAlertRequiresExplicitExecutionAndTheCurrentMobileAppService()
    {
        await using var Factory = new TestApplication();
        using var Http = Factory.CreateClient();
        var Cache = Factory.Services.GetRequiredService<HomeAssistantStateCache>();
        void Load(string Services) => Cache.Load(
            JsonSerializer.Deserialize<JsonElement>("""[{"entity_id":"notify.garyspixels8","state":"unknown","attributes":{}}]"""),
            JsonSerializer.Deserialize<JsonElement>(Services),
            JsonSerializer.Deserialize<JsonElement>("""[{"entity_id":"notify.garyspixels8","platform":"mobile_app"}]"""), default, default);
        const string Command = "Ring Gary's phone";
        const string Services = """{"notify":{"mobile_app_garyspixels8":{}}}""";
        Load(Services);
        var Plan = await InspectAsync(Http, Command);
        Assert.True(Plan.StateChanging);
        Assert.True(Plan.CanExecute);
        Assert.Equal(["notify.garyspixels8"], Plan.EntityIds);
        Load("{}");
        Assert.Equal("unavailable", (await InspectAsync(Http, Command)).Outcome);
        var Execute = new IntentExecuteRequest(Command, null, Plan.Fingerprint);
        Assert.Equal(HttpStatusCode.Conflict, (await Http.PostAsJsonAsync("/api/intents/execute", Execute)).StatusCode);
        Assert.Empty(Factory.Actions.Calls);
        Load(Services);
        (await Http.PostAsJsonAsync("/api/intents/execute", Execute)).EnsureSuccessStatusCode();
        Assert.Equal(HomeAssistantAction.RingPhone, Assert.Single(Factory.Actions.Calls).Action);
    }

    [Fact]
    public async Task MovingASwitchIntoMdfInvalidatesPowerPlansAndKeepsStateReadable()
    {
        await using var Factory = new TestApplication();
        using var Http = Factory.CreateClient();
        var Cache = Factory.Services.GetRequiredService<HomeAssistantStateCache>();
        Cache.ApplyEvent(JsonSerializer.SerializeToElement(new
        {
            entity_id = "switch.rack",
            new_state = new { entity_id = "switch.rack", state = "on", attributes = new { friendly_name = "Rack switch" } }
        }));
        const string Command = "turn off the rack switch";
        var Before = await InspectAsync(Http, Command);
        Assert.True(Before.CanExecute);
        Assert.Equal(["switch.rack"], Before.EntityIds);

        Cache.UpdateRegistries(JsonSerializer.SerializeToElement(new[] { new { entity_id = "switch.rack", device_id = "pdu" } }),
            JsonSerializer.SerializeToElement(new[] { new { id = "pdu", area_id = "mdf" } }),
            JsonSerializer.SerializeToElement(new[] { new { area_id = "mdf", name = "MDF" } }));
        var Blocked = await InspectAsync(Http, Command);
        Assert.Equal("blocked", Blocked.Outcome);
        Assert.False(Blocked.CanExecute);
        Assert.Equal("blocked", (await InspectAsync(Http, "turn on the MDF switches")).Outcome);
        foreach (var Plan in new[] { Before, Blocked })
        {
            using var Execute = await Http.PostAsJsonAsync("/api/intents/execute", new IntentExecuteRequest(Command, null, Plan.Fingerprint));
            Assert.Equal(HttpStatusCode.Conflict, Execute.StatusCode);
        }

        var Read = await InspectAsync(Http, "is the rack switch on");
        Assert.True(Read.CanExecute);
        Assert.False(Read.StateChanging);
        Assert.Equal(["switch.rack"], Read.EntityIds);
        Assert.NotNull(Read.Response);
        Assert.Contains("is on", Read.Response);
        Assert.Empty(Factory.Actions.Calls);
    }

    [Fact]
    public async Task LegacyDefinitionsUpgradeOnceAndActionsExposeTheirOwningIntegration()
    {
        await using var Factory = new TestApplication();
        using var Http = Factory.CreateClient();
        using (var Scope = Factory.Services.CreateScope())
        {
            var Database = Scope.ServiceProvider.GetRequiredService<Assister.Persistence.AssisterDbContext>();
            Database.IntentDefinitions.Add(new() { Id = "legacy-reply", Version = 3,
                Payload = """{"Id":"legacy-reply","Name":"Legacy greeting","Handler":"Reply","Enabled":true,"Patterns":["legacy greeting"],"Response":"Preserved reply.","BuiltIn":false,"Version":3}""" });
            await Database.SaveChangesAsync();
            var Store = Scope.ServiceProvider.GetRequiredService<IntentStore>();
            await Store.InitializeAsync(CancellationToken.None);
            await Store.InitializeAsync(CancellationToken.None);
            var Upgraded = (await Store.DefinitionsAsync(CancellationToken.None)).Single(Row => Row.Id == "legacy-reply");
            Assert.Equal("assister.reply", Upgraded.ActionId);
            Assert.Equal(4, Upgraded.Version);
            Assert.Equal("Preserved reply.", Upgraded.Response);
            Assert.DoesNotContain("Handler", (await Database.IntentDefinitions.FindAsync("legacy-reply"))!.Payload);
        }
        var Preview = await InspectAsync(Http, "legacy greeting");
        Assert.Equal("assister", Preview.Action!.IntegrationId);
        Assert.Equal("Reply with text", Preview.Action.Name);
        Assert.False(Preview.StateChanging);
        var Device = await InspectAsync(Http, "set desk light to 40 percent");
        Assert.Equal("home-assistant.set-brightness", Device.Action!.Id);
        Assert.Equal("Home Assistant", Device.Action.IntegrationName);
        Assert.True(Device.Action.StateChanging);
        Assert.Contains(Device.Action.Inputs, Input => Input.Name == "brightness" && Input.Required);
        var Integrations = await Http.GetFromJsonAsync<JsonElement[]>("/api/integrations");
        Assert.Equal(2, Integrations!.Length);
        Assert.Equal(HttpStatusCode.OK, (await Http.GetAsync("/integrations.html")).StatusCode);
        var Invalid = new IntentDefinition("unknown-action", "Unknown", "trello.create-card", true, ["create a card"], Response: "Done.");
        Assert.Equal(HttpStatusCode.BadRequest, (await Http.PutAsJsonAsync("/api/intents/unknown-action", Invalid)).StatusCode);
        Assert.Empty(Factory.Actions.Calls);
    }

    [Fact]
    public async Task InspectorNeverExecutesAndPlansAreRevalidatedBeforeExplicitExecution()
    {
        await using var Factory = new TestApplication();
        using var Http = Factory.CreateClient();
        var Definition = new IntentDefinition("movie-lighting", "Movie lighting", "home-assistant.set-brightness", true,
            ["movie lighting"], "light.desk", 20, Response: "Movie lighting is ready.");
        Definition = await SaveAsync(Http, Definition);
        var Preview = await InspectAsync(Http, "movie lighting");
        Assert.Equal("matched", Preview.MatchStatus);
        Assert.Equal("ready", Preview.Outcome);
        Assert.Equal(["light.desk"], Preview.EntityIds);
        Assert.True(Preview.StateChanging);
        Assert.Empty(Factory.Actions.Calls);
        var Tests = await (await Http.PostAsJsonAsync("/api/intents/tests", new { })).Content.ReadFromJsonAsync<IntentTestResult[]>();
        Assert.All(Tests!, Test => Assert.True(Test.Passed));
        Assert.Empty(Factory.Actions.Calls);
        Definition = await SaveAsync(Http, Definition with { Brightness = 30 });
        var Stale = await Http.PostAsJsonAsync("/api/intents/execute", new IntentExecuteRequest("movie lighting", null, Preview.Fingerprint));
        Assert.Equal(HttpStatusCode.Conflict, Stale.StatusCode);
        Assert.Empty(Factory.Actions.Calls);
        Preview = await InspectAsync(Http, "movie lighting");
        var Execute = await Http.PostAsJsonAsync("/api/intents/execute", new IntentExecuteRequest("movie lighting", null, Preview.Fingerprint));
        var Result = JsonDocument.Parse(await Execute.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("succeeded", Result.GetProperty("outcome").GetString());
        Assert.Equal("Movie lighting is ready.", Result.GetProperty("response").GetString());
        Assert.Equal(30, Assert.Single(Factory.Actions.Calls).BrightnessPercent);

        Factory.Actions.Fail = true;
        Execute = await Http.PostAsJsonAsync("/api/intents/execute", new IntentExecuteRequest("movie lighting", null, Preview.Fingerprint));
        Result = JsonDocument.Parse(await Execute.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("failed", Result.GetProperty("outcome").GetString());
        Assert.DoesNotContain("Movie lighting is ready", Result.GetProperty("response").GetString());
        var Unmatched = await InspectAsync(Http, "some unknown request");
        Assert.False(Unmatched.CanExecute);
        Assert.Equal(HttpStatusCode.Conflict, (await Http.PostAsJsonAsync("/api/intents/execute", new IntentExecuteRequest("some unknown request", null, Unmatched.Fingerprint))).StatusCode);
        Assert.Equal(2, Factory.Actions.Calls.Count);
    }

    [Fact]
    public async Task CustomCrudPersistsAndTheNormalCoordinatorUsesTheSameEngine()
    {
        var Directory = Path.Combine(Path.GetTempPath(), "assister-intents", Guid.NewGuid().ToString());
        await using (var Factory = new TestApplication(Directory))
        {
            using var Http = Factory.CreateClient();
            var Definition = await SaveAsync(Http, new("hello-rule", "Greeting", "assister.reply", true, ["hello assister"], Response: "Hello from a saved intent."));
            var Normal = await (await Http.PostAsJsonAsync("/api/test/message", new UserRequest("hello assister"))).Content.ReadFromJsonAsync<RequestResult>();
            Assert.Equal("direct-intent", Normal!.HandledBy);
            Assert.Equal("Hello from a saved intent.", Normal.Response);
            var Example = new IntentExample("hello-test", "Greeting regression", "hello assister", null, Definition.Id);
            Assert.Equal(HttpStatusCode.OK, (await Http.PutAsJsonAsync("/api/intents/examples/hello-test", Example)).StatusCode);
            var Conflict = await Http.PutAsJsonAsync("/api/intents/hello-rule", Definition with { Version = 0 });
            Assert.Equal(HttpStatusCode.Conflict, Conflict.StatusCode);
            var BuiltIn = (await Http.GetFromJsonAsync<IntentDefinition[]>("/api/intents"))!.Single(Row => Row.ActionId == "home-assistant.turn-off");
            BuiltIn = await SaveAsync(Http, BuiltIn with { Enabled = false });
            Assert.Equal("unmatched", (await InspectAsync(Http, "turn desk light off")).MatchStatus);
            Assert.Equal(HttpStatusCode.BadRequest, (await Http.DeleteAsync($"/api/intents/{BuiltIn.Id}?version={BuiltIn.Version}")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Http.PutAsJsonAsync($"/api/intents/{BuiltIn.Id}", BuiltIn with { ActionId = "assister.reply" })).StatusCode);
            Assert.Empty(Factory.Actions.Calls);
        }
        await using (var Factory = new TestApplication(Directory))
        {
            using var Http = Factory.CreateClient();
            var Definition = (await Http.GetFromJsonAsync<IntentDefinition[]>("/api/intents"))!.Single(Row => Row.Id == "hello-rule");
            Assert.Equal("matched", (await InspectAsync(Http, "hello assister")).MatchStatus);
            Assert.Equal("unmatched", (await InspectAsync(Http, "turn desk light off")).MatchStatus);
            var Tests = await (await Http.PostAsJsonAsync("/api/intents/tests", new { })).Content.ReadFromJsonAsync<IntentTestResult[]>();
            Assert.Contains(Tests!, Test => Test.Example.Id == "hello-test" && Test.Passed);
            Assert.Contains(Tests!, Test => Test.Example.Id == "example-power" && !Test.Passed);
            Assert.Equal(HttpStatusCode.NoContent, (await Http.DeleteAsync($"/api/intents/{Definition.Id}?version={Definition.Version}")).StatusCode);
            Tests = await (await Http.PostAsJsonAsync("/api/intents/tests", new { })).Content.ReadFromJsonAsync<IntentTestResult[]>();
            Assert.Contains(Tests!, Test => Test.Example.Id == "hello-test" && !Test.Passed);
        }
    }

    [Fact]
    public async Task DraftsAndConflictsCannotExecuteAndUnknownHandlersAreRejected()
    {
        await using var Factory = new TestApplication();
        using var Http = Factory.CreateClient();
        var Draft = new IntentDefinition("draft-greeting", "Draft", "assister.reply", true, ["hi assister"], Response: "Hi.");
        var Preview = await (await Http.PostAsJsonAsync("/api/intents/inspect", new IntentInspectRequest("hi assister", Draft: Draft))).Content.ReadFromJsonAsync<IntentPreview>();
        Assert.Equal("matched", Preview!.MatchStatus);
        Assert.False(Preview.CanExecute);
        Assert.DoesNotContain((await Http.GetFromJsonAsync<IntentDefinition[]>("/api/intents"))!, Row => Row.Id == Draft.Id);
        await SaveAsync(Http, Draft);
        await SaveAsync(Http, Draft with { Id = "conflicting-greeting" });
        Assert.Equal("ambiguous", (await InspectAsync(Http, "hi assister")).MatchStatus);
        var Normal = await (await Http.PostAsJsonAsync("/api/test/message", new UserRequest("hi assister"))).Content.ReadFromJsonAsync<RequestResult>();
        Assert.Equal("ambiguous", Normal!.Outcome);
        Assert.Equal(HttpStatusCode.BadRequest, (await Http.PutAsJsonAsync("/api/intents/unsafe-handler", Draft with { Id = "unsafe-handler", ActionId = "shell" })).StatusCode);
        Assert.Equal("timer-route", (await InspectAsync(Http, "set a timer for 5 minutes")).MatchStatus);
        Assert.Empty(Factory.Actions.Calls);
        Assert.Equal(HttpStatusCode.OK, (await Http.GetAsync("/intents.html")).StatusCode);
    }

    private static async Task<IntentDefinition> SaveAsync(HttpClient Http, IntentDefinition Definition)
    {
        var Response = await Http.PutAsJsonAsync($"/api/intents/{Definition.Id}", Definition);
        Response.EnsureSuccessStatusCode();
        return (await Response.Content.ReadFromJsonAsync<IntentDefinition>())!;
    }
    private static async Task<IntentPreview> InspectAsync(HttpClient Http, string Text) =>
        (await (await Http.PostAsJsonAsync("/api/intents/inspect", new IntentInspectRequest(Text))).Content.ReadFromJsonAsync<IntentPreview>())!;

    private sealed class TestApplication(string? DataPath = null) : WebApplicationFactory<Program>
    {
        public RecordingActions Actions { get; } = new();
        protected override void ConfigureWebHost(IWebHostBuilder Builder)
        {
            Builder.ConfigureAppConfiguration((_, Config) => Config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Assister:DataPath"] = DataPath ?? Path.Combine(Path.GetTempPath(), "assister-intents", Guid.NewGuid().ToString()),
                ["HomeAssistant:Url"] = "", ["LanguageModel:BaseUrl"] = "http://127.0.0.1:1/v1"
            }));
            Builder.ConfigureServices((Context, Services) =>
            {
                var Cache = new HomeAssistantStateCache(Context.Configuration);
                Cache.Load(JsonSerializer.Deserialize<JsonElement>("""[{"entity_id":"light.desk","state":"on","attributes":{"friendly_name":"Desk light","brightness":255,"supported_color_modes":["brightness"]}}]"""),
                    JsonSerializer.Deserialize<JsonElement>("{}"), JsonSerializer.Deserialize<JsonElement>("[]"), JsonSerializer.Deserialize<JsonElement>("[]"), JsonSerializer.Deserialize<JsonElement>("[]"));
                Cache.SetStale(false);
                Services.RemoveAll<HomeAssistantStateCache>(); Services.AddSingleton(Cache);
                Services.RemoveAll<IHomeAssistantClient>(); Services.AddSingleton<IHomeAssistantClient>(Actions);
            });
        }
    }
    private sealed class RecordingActions : IHomeAssistantClient
    {
        public List<HomeAssistantControl> Calls { get; } = [];
        public bool Fail { get; set; }
        public Task ControlAsync(HomeAssistantControl Control, CancellationToken Token)
        {
            Calls.Add(Control);
            return Fail ? Task.FromException(new InvalidOperationException("not confirmed")) : Task.CompletedTask;
        }
    }
}
