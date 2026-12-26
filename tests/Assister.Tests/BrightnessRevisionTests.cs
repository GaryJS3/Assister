using System.Text.Json;
using Assister.Contracts;
using Assister.Intents;
using Assister.Llm;
using Assister.Modules.HomeAssistant;
using Assister.Tools;
using Assister.Voice;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Assister.Tests;

public sealed class BrightnessRevisionTests
{
    [Theory]
    [InlineData("Set the office lights to 100% I mean 50% I mean 5%", 5)]
    [InlineData("Can you set the office lights to 50%? I mean 1%?", 1)]
    [InlineData("Please set the office lights to 90 percent. I mean, 40%. I mean 25 percent.", 25)]
    [InlineData("Set the lights in the office to 12%. I mean 80%.", 80)]
    public async Task OneCommandUsesOnlyTheFinalLevelAndNeverNeedsASecondSelection(string Text, int Final)
    {
        var House = new Home();
        var Context = new DeviceConversationContext();
        var Coordinator = House.Build();
        var Answer = await Coordinator.ProcessWithHistoryAsync(new(Text, Area: "kitchen"), [], default, DeviceContext: Context);
        Assert.Equal("succeeded", Answer.Outcome);
        Assert.Equal("direct-intent", Answer.HandledBy);
        var Call = Assert.Single(House.Calls);
        Assert.Equal(HomeAssistantAction.SetBrightness, Call.Action);
        Assert.Equal(Final, Call.BrightnessPercent);
        Assert.Equal(["light.one", "light.two"], Call.EntityIds.Order());
        Assert.Equal(Final, Context.LastCompleted!.BrightnessPercent);
        Assert.Null(Context.Pending);

        var Again = await Coordinator.ProcessWithHistoryAsync(new("Both."), [], default, DeviceContext: Context);
        Assert.Equal("ambiguous", Again.Outcome);
        Assert.Single(House.Calls);
    }

    [Fact]
    public async Task SingularCorrectionKeepsOnlyTheRevisedLevelWhenClarifying()
    {
        var House = new Home();
        var Context = new DeviceConversationContext();
        var Coordinator = House.Build();
        var Initial = await Coordinator.ProcessWithHistoryAsync(new("Set the office light to 55%? I mean 11%."), [], default, DeviceContext: Context);
        Assert.Equal("ambiguous", Initial.Outcome);
        Assert.Empty(House.Calls);
        Assert.Equal(11, Context.Pending!.Brightness);
        var Selected = await Coordinator.ProcessWithHistoryAsync(new("Both."), [], default, DeviceContext: Context);
        Assert.Equal("succeeded", Selected.Outcome);
        Assert.Equal(11, Assert.Single(House.Calls).BrightnessPercent);
    }

    [Theory]
    [InlineData("Set the office lights to 50%? I mean the kitchen lights to 2%.")]
    [InlineData("Set the office lights to 50%? I mean 5% and turn off the kitchen lights.")]
    [InlineData("Set the office lights to 50%? I mean 5% if it's dark.")]
    [InlineData("Set the office lights to 50%? I mean never mind.")]
    [InlineData("Set the office lights to 50%? I mean 5.")]
    [InlineData("Set the office lights to 50%? I mean 5%? I mean 101%.", "invalid-request")]
    [InlineData("Set the office lights to 101%? I mean 3%.", "invalid-request")]
    public async Task IncompleteConflictingAndInvalidRepairsDoNotUseTheOriginalLevelOrModel(string Text, string Outcome = "ambiguous")
    {
        var House = new Home();
        var Answer = await House.Build().ProcessAsync(new(Text), default);
        Assert.Equal(Outcome, Answer.Outcome);
        Assert.Empty(House.Calls);
    }

    private sealed class Home : IHomeAssistantClient, ILanguageModel
    {
        internal List<HomeAssistantControl> Calls { get; } = [];
        internal RequestCoordinator Build()
        {
            static JsonElement Json(string Input) => JsonSerializer.Deserialize<JsonElement>(Input);
            var Cache = new HomeAssistantStateCache();
            Cache.Load(Json("""
                [{"entity_id":"light.one","state":"on","attributes":{"friendly_name":"Desk","supported_color_modes":["brightness"]}},
                 {"entity_id":"light.two","state":"on","attributes":{"friendly_name":"Floor","supported_color_modes":["brightness"]}},
                 {"entity_id":"light.three","state":"on","attributes":{"friendly_name":"Kitchen","supported_color_modes":["brightness"]}}]
                """), Json("{}"), Json("""
                [{"entity_id":"light.one","area_id":"office"},{"entity_id":"light.two","area_id":"office"},
                 {"entity_id":"light.three","area_id":"kitchen"}]
                """), Json("[]"), Json("""[{"area_id":"office","name":"Office"},{"area_id":"kitchen","name":"Kitchen"}]"""));
            Cache.SetStale(false);
            var Registry = new ToolRegistry([]);
            return new(new IntentClassifier(), new HomeAssistantEntityResolver(), new(this), Cache, NullLogger<RequestCoordinator>.Instance,
                new ToolLoop(this, Registry, new(Registry), new ConfigurationBuilder().Build()));
        }

        public Task ControlAsync(HomeAssistantControl Control, CancellationToken Token)
        {
            Calls.Add(Control);
            return Task.CompletedTask;
        }
        public Task<LlmResponse> CompleteAsync(LlmRequest Request, CancellationToken Token) => throw new NotSupportedException();
        public IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest Request, CancellationToken Token) => throw new NotSupportedException();
    }
}
