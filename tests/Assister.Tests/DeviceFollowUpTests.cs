using System.Text.Json;
using Assister.Contracts;
using Assister.Intents;
using Assister.Modules.HomeAssistant;
using Assister.Tools;
using Assister.Voice;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Assister.Tests;

public sealed class DeviceFollowUpTests
{
    private const string Reversal = "You just turned the lights off in the kitchen. Can you turn them back on?";
    private const string SetOffice = "Set the office lights to 100% I mean 50% I mean 5%";
    private const string Correct = "Actually, can you set it to 50%?";

    [Fact]
    public async Task KitchenColorFollowUpUsesOnlyTheConfirmedGameRoomLight()
    {
        var House = new Home();
        const string Power = "Turn on the game room lights.";
        const string Color = "Set it to red.";
        var First = await House.Send(Power);
        Assert.Equal("succeeded", First.Outcome);
        var Window = LiveFollowUp.From(Power, First, false);
        Assert.Equal(ReplyKind.Command, Window.Kind);
        Assert.Equal("device-reference", Window.Relevant(Color));
        Assert.Null(Window.Relevant("Set it to red or blue."));
        Assert.Null(Window.Relevant("Set it to red. Never mind."));
        Assert.Null(Window.Relevant("Make it red if I'm home."));
        Assert.Null(Window.Relevant("Set it to red and turn off the kitchen lights."));

        var Second = await House.Send(Color);
        Assert.Equal("direct-intent", Second.HandledBy);
        Assert.Equal("succeeded", Second.Outcome);
        Assert.Equal("Set to red.", Second.Response);
        Assert.Equal(ReplyKind.Command, LiveFollowUp.From(Color, Second, true).Kind);
        Assert.Equal([HomeAssistantAction.TurnOn, HomeAssistantAction.SetColor], House.Calls.Select(Call => Call.Action));
        Assert.All(House.Calls, Call => Assert.Equal(["light.game_room_smart_light"], Call.EntityIds));
        Assert.Equal("red", House.Calls.Last().Color);
        Assert.Equal("red", House.Context.LastCompleted?.Color);
        Assert.Contains("red", (await House.Send("Did you change it?")).Response);
        Assert.Equal(2, House.Calls.Count);
    }

    [Theory]
    [InlineData("Set the game room light to green.", "green")]
    [InlineData("Could you make the game room light blue?", "blue")]
    [InlineData("Change the color of the lights in the game room to light blue.", "light blue")]
    [InlineData("Turn light.game_room_smart_light purple.", "purple")]
    public async Task NamedColorCommandsUseTheLightResolver(string Message, string Color)
    {
        var House = new Home();
        Assert.Equal("succeeded", (await House.Send(Message)).Outcome);
        var Call = Assert.Single(House.Calls);
        Assert.Equal(HomeAssistantAction.SetColor, Call.Action);
        Assert.Equal(["light.game_room_smart_light"], Call.EntityIds);
        Assert.Equal(Color, Call.Color);
        Assert.Null(Call.BrightnessPercent);
    }

    [Fact]
    public async Task ColorsRequireAnUnambiguousReferenceAndSupportOnEveryLight()
    {
        var House = new Home();
        Assert.Equal("ambiguous", (await House.Send("Set it to red.")).Outcome);
        Assert.Equal("ambiguous", (await House.Send("Set the kitchen light to blue.")).Outcome);
        Assert.Equal("unsupported", (await House.Send("Both.")).Outcome);
        Assert.Equal("ambiguous", (await House.Send("Make it red.")).Outcome);
        Assert.Empty(House.Calls);
        Assert.Equal("ambiguous", (await House.Send("Set the kitchen light to blue.")).Outcome);
        Assert.Equal("succeeded", (await House.Send("Sink light.")).Outcome);
        Assert.Equal("blue", Assert.Single(House.Calls).Color);
        Assert.Equal(["light.kitchen_sink"], House.Calls.Single().EntityIds);
    }

    [Fact]
    public void OnlyTheFinalExplicitLevelCorrectionIsUsed()
    {
        var Intent = new IntentClassifier().Classify(SetOffice);
        Assert.Equal(DirectIntentKind.SetBrightness, Intent?.Kind);
        Assert.Equal("office lights", Intent?.Target);
        Assert.Equal(5, Intent?.BrightnessPercent);
    }

    [Theory]
    [InlineData("Acknowledge.")]
    [InlineData("Dismiss the alert.")]
    [InlineData("Please acknowledge the timer.")]
    public async Task AnUnmatchedAlertCommandDoesNotFallThroughToChat(string Message)
    {
        var House = new Home();
        var Answer = await House.Send(Message);
        Assert.Equal("unavailable", Answer.Outcome);
        Assert.Equal("satellite-acknowledgement", Answer.HandledBy);
        Assert.Empty(House.Calls);
    }

    [Theory]
    [InlineData("Set kitchen sink to 10% I have to think, like...")]
    [InlineData("Can you set the sink light to 10 percent? I was going to say...")]
    [InlineData("Set it to 10%. If it is dark.")]
    [InlineData("Set the kitchen lights to 10% and turn off the office lights.")]
    public async Task UnfinishedLevelCannotConfirmAnEarlierChoiceOrExecuteAnInitialClause(string Message)
    {
        var House = new Home();
        await House.Send("Set the kitchen light to 10%.");
        Assert.NotNull(House.Context.Pending);
        var Answer = await House.Send(Message);
        Assert.Equal("ambiguous", Answer.Outcome);
        Assert.Equal("clarification", Answer.HandledBy);
        Assert.Contains("10 percent", Answer.Response);
        Assert.Contains("?", Answer.Response);
        Assert.Null(House.Context.Pending);
        Assert.Empty(House.Context.References);
        await House.Send("Yes.");
        await House.Send("Both.");
        Assert.Empty(House.Calls);
        Assert.Equal("succeeded", (await House.Send("Set the sink light to 10%.")).Outcome);
        Assert.Equal(["light.kitchen_sink"], Assert.Single(House.Calls).EntityIds);
    }

    [Theory]
    [InlineData("Set the office fan to 30%. Thank you.")]
    [InlineData("Set the office fan to 30 percent, thanks.")]
    public void AClosingCourtesyKeepsTheExplicitLevel(string Request)
    {
        var Command = new IntentClassifier().Classify(Request);
        Assert.Equal(DirectIntentKind.SetFanSpeed, Command?.Kind);
        Assert.Equal(30, Command?.SpeedPercent);
        Assert.Null(DeviceFollowUp.UnclearLevel(Request));
        Assert.NotNull(DeviceFollowUp.UnclearLevel(Request + " No."));
    }

    [Theory]
    [InlineData("40%. Kitchen lights to 30%.")]
    [InlineData("40 percent, set the kitchen lights to 30 percent.")]
    [InlineData("Set them to 40%. Kitchen lights to 30%.")]
    public async Task ConflictingLevelsRequireOneExplicitNewCommand(string Message)
    {
        var House = new Home();
        await House.Send("Set the kitchen lights to 10.");
        var Question = await House.Send(Message);
        Assert.Equal("ambiguous", Question.Outcome);
        Assert.Equal("clarification", Question.HandledBy);
        Assert.Contains("40 percent", Question.Response);
        Assert.Contains("30 percent", Question.Response);
        Assert.False(House.Context.CanCorrectLevel);
        Assert.Null(House.Context.Pending);
        await House.Send("Actually, 30 percent.");
        Assert.Equal(10, Assert.Single(House.Calls).BrightnessPercent);
        await House.Send("Set kitchen lights to 30%.");
        Assert.Equal([10, 30], House.Calls.Select(Call => Call.BrightnessPercent));
        Assert.Equal(["light.kitchen_main", "light.kitchen_sink"], House.Calls.Last().EntityIds.Order());
    }

    [Theory]
    [InlineData("The Game Room TV.")]
    [InlineData("The kitchen sink light.")]
    [InlineData("My bedroom lamp.")]
    [InlineData("No, the office light.")]
    public async Task ADeviceNameAfterFailedControlRequiresANewAction(string Name)
    {
        var House = new Home();
        House.AddSwitch("Game Room TV");
        Assert.Equal("not-found", (await House.Send("Turn off the Den TV.")).Outcome);
        var Question = await House.Send(Name);
        Assert.Equal("ambiguous", Question.Outcome);
        Assert.Equal("clarification", Question.HandledBy);
        Assert.Contains("What would you like", Question.Response);
        Assert.Null(House.Context.Pending);
        Assert.Empty(House.Context.References);
        await House.Send("Yes.");
        await House.Send("Turn it off.");
        Assert.Empty(House.Calls);
    }

    [Fact]
    public async Task ExplicitSwitchCommandStillUsesTheNamedOutlet()
    {
        var House = new Home();
        House.AddSwitch("Game Room TV");
        var Answer = await House.Send("Turn off the Game Room TV.");
        Assert.Equal("succeeded", Answer.Outcome);
        Assert.Equal(["switch.plug"], Assert.Single(House.Calls).EntityIds);
    }

    [Theory]
    [InlineData("No, thank you.", "acknowledgement")]
    [InlineData("No thanks!", "acknowledgement")]
    [InlineData("No, thank you, Jarvis. I appreciate it, though.", "acknowledgement")]
    [InlineData("Can you set the one reminder I have to 947 every night instead? No.", "clarification")]
    [InlineData("Could you turn off the kitchen lights? Never mind.", "clarification")]
    public async Task DecliningOrRetractingAnActionNeverExecutesIt(string Message, string Handler)
    {
        var House = new Home();
        await House.Send("Turn on the office light.");
        var Result = await House.Send(Message);
        Assert.Equal(Handler, Result.HandledBy);
        Assert.Null(House.Context.Pending);
        await House.Send("Yes.");
        Assert.Empty(House.Calls);
    }

    [Fact]
    public async Task YesAfterCompletionReportsTheReceiptWithoutRepeatingIt()
    {
        var House = new Home();
        await House.Send("Turn off the kitchen lights");
        var Answer = await House.Send("Yes.");
        Assert.Equal("action-receipt", Answer.HandledBy);
        Assert.Contains("already confirmed", Answer.Response);
        Assert.Single(House.Calls);
        Assert.NotEqual("action-receipt", (await House.Send("Yes.")).HandledBy);
        Assert.Single(House.Calls);
    }

    [Fact]
    public async Task AReferenceToOneRoomLightNeverExpandsToMultipleLights()
    {
        var House = new Home();
        var Choice = await House.Send("The light in the living room.");
        Assert.Equal("ambiguous", Choice.Outcome);
        Assert.Contains("Living Room Lights", Choice.Response);
        Assert.Empty(House.Calls);
        Assert.Equal("succeeded", (await House.Send("Turn off that light.")).Outcome);
        Assert.Equal("light.kitchen_living_room", Assert.Single(Assert.Single(House.Calls).EntityIds));
        Assert.Equal("ambiguous", (await House.Send("The light in the kitchen.")).Outcome);
        Assert.Equal("ambiguous", (await House.Send("Turn off that light.")).Outcome);
        Assert.Single(House.Calls);
    }

    [Fact]
    public async Task ANameLookupCannotNarrowTheConfirmedRoomGroup()
    {
        var House = new Home();
        await House.Send("Turn off the kitchen lights.");
        await House.Send("What is the state of the sink light?");
        Assert.Equal("light.kitchen_sink", Assert.Single(House.Context.References).EntityId);
        Assert.Null(ControlRequest.Parse(Reversal, House.Context));
        var Result = await House.Send(Reversal);
        Assert.Equal("succeeded", Result.Outcome);
        Assert.Equal(HomeAssistantAction.TurnOn, House.Calls.Last().Action);
        Assert.Equal(2, House.Calls.Count);
        Assert.All(House.Calls, Call => Assert.Equal(["light.kitchen_main", "light.kitchen_sink"], Call.EntityIds.Order()));
    }

    [Theory]
    [InlineData("Turn off the office lights")]
    [InlineData("Turn on the kitchen lights")]
    [InlineData("Turn off the sink light")]
    [InlineData("What is the state of the sink light?")]
    public async Task AClaimAboutARecentActionCannotSubstituteForAMatchingReceipt(string Prior)
    {
        var House = new Home();
        await House.Send(Prior);
        House.Calls.Clear();
        Assert.Equal("ambiguous", (await House.Send(Reversal)).Outcome);
        Assert.Empty(House.Calls);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("unconfirmed")]
    [InlineData("new light")]
    public async Task RestoringARoomRequiresAHeldConfirmationForTheWholeCurrentGroup(string Change)
    {
        var House = new Home();
        await House.Send("Turn off the kitchen lights");
        if (Change == "expired")
            House.Context.LastCompleted = House.Context.LastCompleted! with { CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-6) };
        if (Change == "unconfirmed")
            House.Context.LastAttempted = House.Context.LastAttempted! with { Outcome = "unconfirmed" };
        if (Change == "new light") House.AddKitchenLight();
        Assert.Equal("ambiguous", (await House.Send(Reversal)).Outcome);
        Assert.Single(House.Calls);
    }

    [Fact]
    public async Task BothAfterACompletedGroupDoesNotResendAndKeepsOneLevelCorrection()
    {
        var House = new Home();
        Assert.Equal("succeeded", (await House.Send(SetOffice)).Outcome);
        var Answer = await House.Send("Both.");
        Assert.Contains("5 percent", Answer.Response);
        Assert.Single(House.Calls);
        Assert.Equal("succeeded", (await House.Send(Correct)).Outcome);
        Assert.Equal([5, 50], House.Calls.Select(Call => Call.BrightnessPercent));
        Assert.All(House.Calls, Call => Assert.Equal(["light.office_fan_white", "light.office_fan_yellow"], Call.EntityIds.Order()));
    }

    [Theory]
    [InlineData("Both.")]
    [InlineData("What is the time?")]
    [InlineData("Set volume to 4")]
    public async Task ASecondInterveningTurnConsumesTheLevelCorrection(string Other)
    {
        var House = new Home();
        await House.Send(SetOffice);
        await House.Send("Both.");
        await House.Send(Other);
        await House.Send(Correct);
        Assert.Single(House.Calls);
    }

    [Theory]
    [InlineData("Turn them off, please.")]
    [InlineData("Turn them off please.")]
    public async Task BareRoomChoiceWaitsForAnExplicitAction(string Action)
    {
        var House = new Home();
        var First = await House.Send("the kitchen lights");
        Assert.Equal("ambiguous", First.Outcome);
        Assert.Contains("Main Lights", First.Response);
        Assert.Contains("Sink Light", First.Response);
        Assert.Empty(House.Calls);
        var Next = await House.Send(Action);
        Assert.Equal("succeeded", Next.Outcome);
        var Call = Assert.Single(House.Calls);
        Assert.Equal(HomeAssistantAction.TurnOff, Call.Action);
        Assert.Equal(["light.kitchen_main", "light.kitchen_sink"], Call.EntityIds.Order());
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("another topic")]
    [InlineData("new light")]
    public async Task APronounCannotUseANoLongerValidRoomChoice(string Change)
    {
        var House = new Home();
        await House.Send("the kitchen lights");
        if (Change == "expired") House.Context.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-6);
        if (Change == "another topic") await House.Send("What is the time?");
        if (Change == "new light") House.AddKitchenLight();
        Assert.Equal("ambiguous", (await House.Send("Turn them off, please.")).Outcome);
        Assert.Empty(House.Calls);
    }

    [Theory]
    [InlineData("Turn on the office fan light.", "White light.", "light.office_fan_white", null)]
    [InlineData("Turn on the office light.", "White light.", "light.office_fan_white", null)]
    [InlineData("Set bedroom lights to 5%.", "Yellow.", "light.bedroom_yellow", 5)]
    [InlineData("Set kitchen light to 100%.", "Main lights.", "light.kitchen_main", 100)]
    [InlineData("Set kitchen light to 1%.", "Main lights.", "light.kitchen_main", 1)]
    [InlineData("Set kitchen light to 15.", "Main light.", "light.kitchen_main", 15)]
    [InlineData("Set bedroom lights to 5%.", "Master Bedroom White Light.", "light.bedroom_white", 5)]
    public async Task ShortUniqueReplyChoosesOnlyAnOfferedDeviceAndKeepsTheRequestedLevel(
        string Command, string Reply, string Id, int? Percent)
    {
        var House = new Home();
        Assert.Equal("ambiguous", (await House.Send(Command)).Outcome);
        Assert.Empty(House.Calls);
        Assert.Equal("succeeded", (await House.Send(Reply)).Outcome);
        var Call = Assert.Single(House.Calls);
        Assert.Equal([Id], Call.EntityIds);
        Assert.Equal(Percent, Call.BrightnessPercent);
        Assert.Equal(Percent == null ? HomeAssistantAction.TurnOn : HomeAssistantAction.SetBrightness, Call.Action);
    }

    [Fact]
    public async Task RoomPrefixAndSingularReplyCanSelectTheSameOfferedLight()
    {
        var House = new Home();
        House.RenameLight("light.kitchen_main", "Kitchen Main Lights");
        Assert.Equal("ambiguous", (await House.Send("Set kitchen light to 15.")).Outcome);
        Assert.Equal("succeeded", (await House.Send("Main light.")).Outcome);
        var Call = Assert.Single(House.Calls);
        Assert.Equal(["light.kitchen_main"], Call.EntityIds);
        Assert.Equal(15, Call.BrightnessPercent);
    }

    [Fact]
    public async Task FullyBrightUsesTheResolvedLightsEvenIfTheEntityIdHasAnOldRoomName()
    {
        var House = new Home();
        var Reply = await House.Send("Could you make Living Room Lights fully bright?");
        Assert.Equal("succeeded", Reply.Outcome);
        var Call = Assert.Single(House.Calls);
        Assert.Equal(["light.kitchen_living_room"], Call.EntityIds);
        Assert.Equal(100, Call.BrightnessPercent);
    }

    [Fact]
    public async Task BothOfficeLightsRequiresExactlyTwoOfferedOfficeLights()
    {
        var House = new Home();
        Assert.Equal("ambiguous", (await House.Send("Turn on the light.")).Outcome);
        Assert.Equal("succeeded", (await House.Send("Both office lights.")).Outcome);
        Assert.Equal(["light.office_fan_white", "light.office_fan_yellow"], Assert.Single(House.Calls).EntityIds.Order());
    }

    [Theory]
    [InlineData("No, the office light.")]
    [InlineData("No, the yellow light.")]
    public async Task RejectingAProposedDeviceDoesNotAuthorizeTheReplacement(string Answer)
    {
        var House = new Home();
        await House.Send("Set the office light to 100%.");
        var Reply = await House.Send(Answer);
        Assert.Equal("ambiguous", Reply.Outcome);
        Assert.Equal("clarification", Reply.HandledBy);
        Assert.Null(House.Context.Pending);
        await House.Send("Yes.");
        Assert.Empty(House.Calls);
    }

    [Theory]
    [InlineData("No.")]
    [InlineData("Neither.")]
    public async Task DecliningAChoiceConsumesThePromptWithoutAnAction(string Reply)
    {
        var House = new Home();
        await House.Send("Turn on the office light.");
        var Declined = await House.Send(Reply);
        Assert.Equal("succeeded", Declined.Outcome);
        Assert.Contains("didn't change", Declined.Response);
        Assert.Null(House.Context.Pending);
        Assert.Empty(House.Context.References);
        await House.Send("The second one.");
        Assert.Empty(House.Calls);
    }

    [Theory]
    [InlineData("The first one.", "light.office_fan_white")]
    [InlineData("The second one.", "light.office_fan_yellow")]
    public async Task OrdinalUsesSpokenOrderEvenWhenCacheOrderChanges(string Answer, string Id)
    {
        var House = new Home();
        var Question = await House.Send("Set the office light to 25%.");
        Assert.Contains("Office White Light or Office Yellow Light", Question.Response);
        House.ReorderLights();
        Assert.Equal("succeeded", (await House.Send(Answer)).Outcome);
        var Call = Assert.Single(House.Calls);
        Assert.Equal([Id], Call.EntityIds);
        Assert.Equal(25, Call.BrightnessPercent);
    }

    [Theory]
    [InlineData("model search")]
    [InlineData("changed references")]
    [InlineData("renamed")]
    [InlineData("expired")]
    [InlineData("too many")]
    public async Task AnOrdinalNeedsAStillValidExplicitlyOfferedPair(string Situation)
    {
        var House = new Home();
        await House.Send(Situation == "too many" ? "Turn on the light." : "Turn on the office light.");
        if (Situation == "model search") House.Context.OfferedPair = null;
        if (Situation == "changed references") Array.Reverse(House.Context.References);
        if (Situation == "expired") House.Context.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-6);
        if (Situation == "renamed") House.RenameLight("light.office_fan_white");
        Assert.Equal("ambiguous", (await House.Send("The first one.")).Outcome);
        Assert.Empty(House.Calls);
    }

    [Theory]
    [InlineData("Turn on the light.", "White light.")]
    [InlineData("Turn on the office light.", "Both kitchen lights.")]
    [InlineData("Turn on the office light.", "Sink light.")]
    [InlineData("Turn on the office light.", "White light if it's dark.")]
    [InlineData("Turn on the office light.", "White light and the kitchen.")]
    [InlineData("Turn on the office light.", "Don't change the white light.")]
    [InlineData("Turn on the office light.", "White office light in.")]
    [InlineData("What is the state of the office light?", "White light.")]
    public async Task AmbiguityOutsideChoicesAndConditionsNeverSelectADevice(string Command, string Reply)
    {
        var House = new Home();
        await House.Send(Command);
        await House.Send(Reply);
        Assert.Empty(House.Calls);
    }

    [Fact]
    public async Task AChangedChoiceCannotMakeAPreviouslyAmbiguousNameUnique()
    {
        var House = new Home();
        await House.Send("Turn on the light.");
        House.RenameLight();
        await House.Send("White light.");
        Assert.Empty(House.Calls);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("Set volume to 4")]
    [InlineData("What is the time?")]
    [InlineData("stop")]
    public async Task InterruptionOrExpiryConsumesThePendingCommand(string Other)
    {
        var House = new Home();
        await House.Send("Turn on the office light");
        if (Other == "expired") House.Context.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-6);
        else await House.Send(Other);
        await House.Send("White light.");
        Assert.Empty(House.Calls);
    }

    [Fact]
    public async Task RoomFollowUpsStillCheckReadOnlyProtectionOnEveryDevice()
    {
        var House = new Home(ReadOnly: true);
        await House.Send("the kitchen lights");
        Assert.Equal("blocked", (await House.Send("Turn them off, please.")).Outcome);
        Assert.Empty(House.Calls);
    }

    private sealed class Home : IHomeAssistantClient
    {
        public DeviceConversationContext Context = new();
        public readonly List<HomeAssistantControl> Calls = [];
        private readonly RequestCoordinator Coordinator;
        private readonly HomeAssistantStateCache Cache;

        public Home(bool ReadOnly = false)
        {
            var Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["HomeAssistant:ReadOnlyEntities:0"] = ReadOnly ? "light.kitchen_sink" : "light.protected"
            }).Build();
            Cache = new(Config);
            Load(false);
            Coordinator = new(new IntentClassifier(), new HomeAssistantEntityResolver(), new(this, Cache),
                Cache, NullLogger<RequestCoordinator>.Instance);
        }

        public void AddKitchenLight() => Load(true);
        public void AddSwitch(string Name) => Cache.ApplyEvent(JsonSerializer.SerializeToElement(new
        {
            entity_id = "switch.plug",
            new_state = new { entity_id = "switch.plug", state = "on", attributes = new { friendly_name = Name } }
        }));
        public void ReorderLights() => Load(false, Reverse: true);
        public void RenameLight(string Id = "light.bedroom_white", string Name = "Desk") => Cache.ApplyEvent(JsonSerializer.SerializeToElement(new
        {
            entity_id = Id,
            new_state = new { entity_id = Id, state = "on", attributes = new { friendly_name = Name, supported_color_modes = new[] { "brightness" } } }
        }));

        private void Load(bool AddLight, bool Reverse = false)
        {
            var Lights = new List<(string Id, string Name, string Area)>
            {
                ("light.office_fan_white", "Office White Light", "Office"),
                ("light.office_fan_yellow", "Office Yellow Light", "Office"),
                ("light.bedroom_yellow", "Yellow Light", "Master Bedroom"),
                ("light.bedroom_white", "White Light", "Master Bedroom"),
                ("light.kitchen_main", "Main Lights", "Kitchen"),
                ("light.kitchen_sink", "Sink Light", "Kitchen"),
                ("light.game_room_smart_light", "Game Room Smart Light", "Game Room"),
                ("light.kitchen_living_room", "Living Room Lights", "Living Room")
            };
            if (AddLight) Lights.Add(("light.kitchen_counter", "Counter Light", "Kitchen"));
            if (Reverse) Lights.Reverse();
            static string Area(string Name) => Name.ToLowerInvariant().Replace(' ', '_');
            Cache.Load(JsonSerializer.SerializeToElement(Lights.Select(Light => new
            {
                entity_id = Light.Id, state = "on",
                attributes = new { friendly_name = Light.Name, supported_color_modes = new[]
                    { Light.Id is "light.game_room_smart_light" or "light.kitchen_sink" ? "hs" : "brightness" } }
            })), JsonSerializer.SerializeToElement(new { }),
                JsonSerializer.SerializeToElement(Lights.Select(Light => new { entity_id = Light.Id, area_id = Area(Light.Area) })),
                default, JsonSerializer.SerializeToElement(Lights.Select(Light => Light.Area).Distinct()
                    .Select(Name => new { area_id = Area(Name), name = Name })));
            Cache.SetStale(false);
        }

        public async Task<RequestResult> Send(string Message)
        {
            Context = JsonSerializer.Deserialize<DeviceConversationContext>(JsonSerializer.Serialize(Context))!;
            return await Coordinator.ProcessWithHistoryAsync(new(Message), [], default, DeviceContext: Context);
        }

        public Task ControlAsync(HomeAssistantControl Control, CancellationToken Token)
        {
            Calls.Add(Control);
            return Task.CompletedTask;
        }
    }
}
