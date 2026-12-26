using System.Text.Json;
using Assister.Intents;
using Assister.Modules.HomeAssistant;
using Assister.Tools;
using Assister.Voice;
using Microsoft.Extensions.Logging.Abstractions;

namespace Assister.Tests;

public sealed class HistoryBrightnessTests
{
    [Theory]
    [InlineData("Dim Living Room Lights to 40 percent", "living room lights", 40, "light.sofa")]
    [InlineData("Turn the kitchen lights down to 100%", "kitchen lights", 100, "light.sink")]
    [InlineData("Turn the lights down to 50%", "lights", 50, "light.desk")]
    [InlineData("Hey Jarvis, please turn my lights down to 0 percent.", "lights", 0, "light.desk")]
    public async Task AbsolutePercentUsesTheSameTargetForNativeAndAuthorizedControls(string Text, string Target, int Level, string Id)
    {
        var Intent = new IntentClassifier().Classify(Text);
        Assert.Equal(new IntentMatch(DirectIntentKind.SetBrightness, Target, Level), Intent);
        var Control = ControlRequest.Parse(Text);
        Assert.Equal(new ControlRequest("set_brightness", Target, Level), Control);
        var (App, Cache, Fake) = Create();
        Assert.Equal(Id, Assert.Single(Control!.Resolve(Cache.Snapshot(), null, "Office")).EntityId);
        var Response = await App.ProcessAsync(new(Text, Area: "Office"), default);
        Assert.Equal("direct-intent", Response.HandledBy);
        Assert.Equal("succeeded", Response.Outcome);
        var Call = Assert.Single(Fake.Calls);
        Assert.Equal(Id, Assert.Single(Call.EntityIds));
        Assert.Equal(Level, Call.BrightnessPercent);
    }

    [Theory]
    [InlineData("Dim Living Room Lights by 40 percent")]
    [InlineData("Dim Living Room Lights to 40 percent and turn the fan on")]
    [InlineData("Dim Living Room Lights to 40 percent. Turn on a switch.")]
    [InlineData("Turn the kitchen lights down by 20%")]
    [InlineData("Turn the kitchen lights down 20%")]
    [InlineData("Turn the lights down to 40% and turn off the desk lamp")]
    [InlineData("Turn the lights down to 40%. Turn the fan on.")]
    [InlineData("Turn the lights down to 40% and kitchen lights down to 90%")]
    [InlineData("Turn off the fan and turn the lights down to 50%")]
    [InlineData("Turn the lights down to 40")]
    public async Task RelativeOrCompoundRequestsCannotAuthorizeAnAbsoluteChange(string Text)
    {
        Assert.Null(new IntentClassifier().Classify(Text));
        Assert.Null(ControlRequest.Parse(Text));
        var (App, _, Fake) = Create();
        await App.ProcessAsync(new(Text, Area: "Office"), default);
        Assert.Empty(Fake.Calls);
    }

    [Theory]
    [InlineData("Turn the lights down to 50%", "ambiguous")]
    [InlineData("Turn the kitchen lights down to 101%", "invalid-request")]
    [InlineData("Dim living room lights to -1 percent", "invalid-request")]
    public async Task UnresolvedRoomAndInvalidAmountsRemainBlocked(string Text, string Outcome)
    {
        var (App, Cache, Fake) = Create();
        Assert.Empty(ControlRequest.Parse(Text)?.Resolve(Cache.Snapshot(), null) ?? []);
        var Response = await App.ProcessAsync(new(Text), default);
        Assert.Equal(Outcome, Response.Outcome);
        Assert.Empty(Fake.Calls);
    }

    private static (RequestCoordinator, HomeAssistantStateCache, Actions) Create()
    {
        static JsonElement Json(string Value) => JsonSerializer.Deserialize<JsonElement>(Value);
        var Cache = new HomeAssistantStateCache();
        Cache.Load(Json("""
            [
                {"entity_id":"light.sofa","state":"on","attributes":{"friendly_name":"Sofa","supported_color_modes":["brightness"]}},
                {"entity_id":"light.sink","state":"on","attributes":{"friendly_name":"Sink","supported_color_modes":["brightness"]}},
                {"entity_id":"light.desk","state":"on","attributes":{"friendly_name":"Desk","supported_color_modes":["brightness"]}}
            ]
            """), Json("{}"), Json("""
            [
                {"entity_id":"light.sofa","area_id":"living"},
                {"entity_id":"light.sink","area_id":"kitchen"},
                {"entity_id":"light.desk","area_id":"office"}
            ]
            """), Json("[]"), Json("""
            [{"area_id":"office","name":"Office"},{"area_id":"kitchen","name":"Kitchen"},{"area_id":"living","name":"Living Room"}]
            """));
        Cache.SetStale(false);
        var Fake = new Actions();
        return (new(new IntentClassifier(), new HomeAssistantEntityResolver(), new(Fake), Cache, NullLogger<RequestCoordinator>.Instance), Cache, Fake);
    }

    private sealed class Actions : IHomeAssistantClient
    {
        public List<HomeAssistantControl> Calls { get; } = [];
        public Task ControlAsync(HomeAssistantControl Control, CancellationToken CancellationToken)
        {
            Calls.Add(Control);
            return Task.CompletedTask;
        }
    }
}
