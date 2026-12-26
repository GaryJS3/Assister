using System.Text.Json;
using Assister.Intents;
using Assister.Modules.HomeAssistant;
using Assister.Tools;
using Assister.Voice;
using Microsoft.Extensions.Logging.Abstractions;

namespace Assister.Tests;

public sealed class RoomLightInventoryTests : IHomeAssistantClient
{
    Task IHomeAssistantClient.ControlAsync(HomeAssistantControl Control, CancellationToken Token) => throw new NotSupportedException();

    [Fact]
    public async Task CountNamesAndStatusUseTheSameRoomWithFreshState()
    {
        var Context = new DeviceConversationContext();
        var Service = Coordinator();
        Task<Assister.Contracts.RequestResult> Ask(string Text) =>
            Service.ProcessWithHistoryAsync(new(Text), [], default, DeviceContext: Context);
        var Count = await Ask("How many lights are in the office?");
        Assert.Contains("2 available lights", Count.Response);
        var Names = await Ask("What are they named?");
        Assert.Contains("Desk and Floor", Names.Response);
        var State = await Ask("What are their status?");
        Assert.Contains("Desk is on and Floor is off", State.Response);
        Assert.Equal(Count.EntityIds, State.EntityIds);
        Assert.Equal("ambiguous", (await Ask("What is it set to now?")).Outcome);
    }

    [Fact]
    public async Task UnboundSettingDoesNotGuessVolume()
    {
        var Result = await Coordinator().ProcessAsync(new("What's it set to now?"), default);
        Assert.Equal("ambiguous", Result.Outcome);
        Assert.Empty(Result.EntityIds);
    }

    [Theory]
    [InlineData("What lights are in the office?")]
    [InlineData("Which lights do we have in the Office?")]
    public async Task ReadsOnlyAssignedLightsAndConsumesThePreviousChoice(string Text)
    {
        var Context = new DeviceConversationContext
        {
            References = [new("light.other", "Other Light")], Pending = new("turn_on", "kitchen light"),
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var Result = await Coordinator().ProcessWithHistoryAsync(new(Text, Area: "kitchen"), [], default, DeviceContext: Context);
        Assert.Equal("succeeded", Result.Outcome);
        Assert.Equal("direct-intent", Result.HandledBy);
        Assert.Equal(["light.desk", "light.floor"], Result.EntityIds);
        Assert.Contains("Desk and Floor", Result.Response);
        Assert.DoesNotContain("Office Sign", Result.Response);
        Assert.Null(Context.Pending);
        Assert.False(Context.AwaitingAction);
        Assert.Equal("office", Context.SelectedLightRoom);
        Assert.Equal(Result.EntityIds, Context.References.Select(Item => Item.EntityId));
    }

    [Theory]
    [InlineData("kitchen", "succeeded")]
    [InlineData("garage", "not-found")]
    [InlineData("attic", "unavailable")]
    public async Task NeverWidensUnknownOrPartiallyUnavailableRooms(string Room, string Outcome)
    {
        var Context = new DeviceConversationContext();
        var Result = await Coordinator().ProcessWithHistoryAsync(new($"What lights are in the {Room}?", Area: "office"),
            [], default, DeviceContext: Context);
        Assert.Equal(Outcome, Result.Outcome);
        Assert.Empty(Context.References);
        if (Room == "kitchen")
        {
            Assert.Equal("light.other", Assert.Single(Result.EntityIds));
            Assert.Contains("unavailable", Result.Response);
        }
        else Assert.Empty(Result.EntityIds);
    }

    private RequestCoordinator Coordinator()
    {
        static JsonElement Json(string Text) => JsonSerializer.Deserialize<JsonElement>(Text);
        var Cache = new HomeAssistantStateCache();
        Cache.Load(Json("""
            [{"entity_id":"light.floor","state":"off","attributes":{"friendly_name":"Floor"}},
             {"entity_id":"light.desk","state":"on","attributes":{"friendly_name":"Desk"}},
             {"entity_id":"light.other","state":"on","attributes":{"friendly_name":"Office Sign"}},
             {"entity_id":"light.garage","state":"on","attributes":{"friendly_name":"Garage"}},
             {"entity_id":"switch.office","state":"on","attributes":{"friendly_name":"Office Switch"}},
             {"entity_id":"light.sink","state":"unavailable","attributes":{}},
             {"entity_id":"light.attic","state":"unknown","attributes":{}}]
            """), Json("{}"), Json("""
            [{"entity_id":"light.floor","area_id":"office"},{"entity_id":"light.desk","area_id":"office"},
             {"entity_id":"switch.office","area_id":"office"},{"entity_id":"light.other","area_id":"kitchen"},
             {"entity_id":"light.sink","area_id":"kitchen"},{"entity_id":"light.attic","area_id":"attic"}]
            """), Json("[]"), Json("""[{"area_id":"office","name":"Office"},{"area_id":"kitchen","name":"Kitchen"}]"""));
        Cache.SetStale(false);
        return new(new IntentClassifier(), new HomeAssistantEntityResolver(), new(this), Cache, NullLogger<RequestCoordinator>.Instance);
    }
}
