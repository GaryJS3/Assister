using System.Text.Json;
using Assister.Intents;
using Assister.Modules.HomeAssistant;
using Assister.Tools;
using Assister.Voice;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Assister.Tests;

public sealed class PhoneLocatorTests : IHomeAssistantClient
{
    private readonly HomeAssistantStateCache Cache = new(new ConfigurationBuilder().AddJsonFile("appsettings.json").Build());
    private readonly List<HomeAssistantControl> Calls = [];
    private readonly RequestCoordinator Coordinator;
    private readonly DeviceConversationContext Context = new();

    public PhoneLocatorTests()
    {
        static JsonElement Json(string Text) => JsonSerializer.Deserialize<JsonElement>(Text);
        Cache.Load(Json("""
            [
              {"entity_id":"notify.garyspixels8","state":"unknown","attributes":{}},
              {"entity_id":"notify.garysfolds","state":"unknown","attributes":{}},
              {"entity_id":"notify.megsphone","state":"unknown","attributes":{}},
              {"entity_id":"sensor.pixel","state":"unknown","attributes":{}},
              {"entity_id":"sensor.fold","state":"Office","attributes":{}},
              {"entity_id":"sensor.meg","state":"Kitchen","attributes":{}},
              {"entity_id":"sensor.keys","state":"Garage","attributes":{}}
            ]
            """), Json("""{"notify":{"mobile_app_garyspixels8":{},"mobile_app_garysfolds":{},"mobile_app_megsphone":{}}}"""),
            Json("""
            [
              {"entity_id":"notify.garyspixels8","platform":"mobile_app"},
              {"entity_id":"notify.garysfolds","platform":"mobile_app"},
              {"entity_id":"notify.megsphone","platform":"mobile_app"},
              {"entity_id":"sensor.pixel","platform":"bermuda","device_id":"pixel","original_name":"Area"},
              {"entity_id":"sensor.fold","platform":"bermuda","device_id":"fold","original_name":"Area"},
              {"entity_id":"sensor.meg","platform":"bermuda","device_id":"meg","original_name":"Area"},
              {"entity_id":"sensor.keys","platform":"bermuda","device_id":"keys","original_name":"Area"}
            ]
            """), Json("""
            [
              {"id":"pixel","name":"Garys Phone"},{"id":"fold","name":"GarysFolds-Tracking"},
              {"id":"meg","name":"MegsPhone-Tracking"},{"id":"keys","name":"Garys Keys"}
            ]
            """), Json("[]"));
        Cache.SetStale(false);
        Coordinator = new(new IntentClassifier(), new HomeAssistantEntityResolver(), new(this, Cache), Cache,
            NullLogger<RequestCoordinator>.Instance);
    }

    Task IHomeAssistantClient.ControlAsync(HomeAssistantControl Control, CancellationToken CancellationToken)
    {
        Calls.Add(Control);
        return Task.CompletedTask;
    }

    private Task<Assister.Contracts.RequestResult> Ask(string Message) =>
        Coordinator.ProcessWithHistoryAsync(new(Message), [], default, DeviceContext: Context);

    [Theory]
    [InlineData("Can you ring Gary’s phone?", "garyspixels8")]
    [InlineData("Please make Gary's Pixel eight ring.", "garyspixels8")]
    [InlineData("Ring Gary's Fold", "garysfolds")]
    [InlineData("Ping Megs phone please", "megsphone")]
    public async Task RingTargetsOnlyOneConfiguredPhone(string Message, string App)
    {
        var Result = await Ask(Message);
        Assert.Equal("succeeded", Result.Outcome);
        Assert.Contains("sent a locator alert", Result.Response);
        var Call = Assert.Single(Calls);
        Assert.Equal(HomeAssistantAction.RingPhone, Call.Action);
        Assert.Equal("notify." + App, Assert.Single(Call.EntityIds));
    }

    [Theory]
    [InlineData("Find Gary's phone", "pixel", "garyspixels8")]
    [InlineData("Where's the Pixel Fold?", "fold", "garysfolds")]
    [InlineData("Locate Meg's phone", "meg", "megsphone")]
    public async Task LocationIsQuietUntilAnExplicitOneTurnFollowUp(string Question, string Sensor, string App)
    {
        var Result = await Ask(Question);
        Assert.Equal("sensor." + Sensor, Assert.Single(Result.EntityIds));
        Assert.NotNull(Result.RingCommand);
        Assert.Contains("You can say", Result.Response);
        Assert.Empty(Calls);
        Assert.Null(Context.BeforeDispatch()!.Phone);
        Assert.Equal("tracker-ring", LiveFollowUp.From(Question, Result, false).Relevant("Yes, please ring it."));
        Assert.Equal("tracker-ring", LiveFollowUp.From(Question, Result, false).Relevant(Result.RingCommand));
        await Ask("Yes, please ring it.");
        Assert.Equal("notify." + App, Assert.Single(Assert.Single(Calls).EntityIds));
        Assert.Equal("ambiguous", (await Ask("Ring it")).Outcome);
        Assert.Single(Calls);
    }

    [Fact]
    public async Task UnnamedPhoneNeedsAChoiceAndPreservesWhichActionWasAskedFor()
    {
        var Question = await Ask("Find my phone.");
        Assert.Equal("ambiguous", Question.Outcome);
        Assert.Contains("Gary's phone", Question.Response);
        Assert.Contains("Kitchen", (await Ask("Meg's phone")).Response);
        Assert.Equal("ambiguous", (await Ask("Ring my phone")).Outcome);
        Assert.Empty(Calls);
        await Ask("Gary's phone");
        Assert.Equal("notify.garyspixels8", Assert.Single(Assert.Single(Calls).EntityIds));
    }

    [Fact]
    public async Task TagsAndUnsupportedTargetsNeverReceiveCommands()
    {
        var Result = await Ask("Ring Gary's keys");
        Assert.Equal("unsupported", Result.Outcome);
        Assert.Contains("Garage", Result.Response);
        await Ask("Ring Meg's phone and Gary's phone");
        await Ask("Don't ring Meg's phone");
        await Ask("Ring notify.watch");
        await Ask("Where is Meg's phone?");
        var Keys = await Ask("Where are Gary's keys?");
        Assert.Null(Keys.RingCommand);
        Assert.DoesNotContain("Ring", Keys.Response);
        Assert.Null(LiveFollowUp.From("Where are Gary's keys?", Keys, false).Relevant("Ring it"));
        await Ask("Ring it");
        Cache.SetStale(true);
        Assert.Equal("unavailable", (await Ask("Ring Gary's phone")).Outcome);
        Assert.Empty(Calls);
    }
}
