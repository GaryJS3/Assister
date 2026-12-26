using System.Runtime.CompilerServices;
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

public sealed class ModelReplyOutcomeTests
{
    [Theory]
    [InlineData("I found two lights. Which one should I set to 20%?")]
    [InlineData("Desk or floor lamp?")]
    [InlineData("I need a time for that reminder.")]
    [InlineData("I need to know which lamp you mean.")]
    [InlineData("Please specify the room and device.")]
    [InlineData("I’m not sure what you mean by that.")]
    [InlineData("I don't know what present you're referring to. Is there something I can help you with?")]
    [InlineData("I don't know what present you're talking about. Can you tell me more?")]
    [InlineData("I need to clarify what 'red' refers to.")]
    [InlineData("Could you clarify what you meant? I can help with lights.")]
    [InlineData("What would you like me to do with them?")]
    [InlineData("I found the lamp. Would you like me to turn it on?")]
    [InlineData("I can set Main Lights to 20 percent brightness. Would you like me to do that?")]
    [InlineData("Which switch did you mean?")]
    [InlineData("Do you mean the reading lamp or the overhead light?")]
    [InlineData("Could you repeat that?")]
    [InlineData("I'm here. What light would you like me to change?")]
    [InlineData("Sure. What room did you mean?")]
    [InlineData("I'm still not following what you'd like me to do. Could you tell me more?")]
    [InlineData("I searched but couldn't find any matching entities. Let me know what it's called and I can try again.")]
    [InlineData("Got it. What would you like to do in the office?")]
    public async Task MissingInformationIsReportedAsClarification(string Reply)
    {
        var (Result, Spoken) = await AskAsync("The lamp, please.", Reply);
        Assert.Equal("ambiguous", Result.Outcome);
        Assert.Equal("clarification", Result.HandledBy);
        Assert.Equal(Reply, Result.Response);
        Assert.Equal(Reply, string.Concat(Spoken));
    }

    [Theory]
    [InlineData("I couldn't retrieve the forecast. Would you like me to try again?", "unavailable")]
    [InlineData("I’m sorry, but I can’t access the weather station right now.", "unavailable")]
    [InlineData("Hourly forecasts are unavailable.", "unavailable")]
    [InlineData("I searched but couldn't find any matching sensors.", "unavailable")]
    [InlineData("I don't have a rain forecast available from your station. It's cloudy now.", "unavailable")]
    [InlineData("The lights are on, but I can't see their brightness level. Would you like me to set them to 50%?", "unavailable")]
    [InlineData("I don't have a list of invitations to reference. Were you thinking of an earlier conversation?", "unavailable")]
    [InlineData("I'm unable to reach the provider.", "unavailable")]
    [InlineData("I'm your assistant. I don't have a verified name for my creator.", "unavailable")]
    [InlineData("I could not verify the readings.", "unavailable")]
    [InlineData("I don't have a reminder tool available right now, so I can't cancel anything.", "unavailable")]
    [InlineData("There's no connected speaker available to adjust.", "unavailable")]
    [InlineData("I don't have a tool to ring your phone.", "unavailable")]
    [InlineData("I found the sensor, but there's no historical data available for this week.", "unavailable")]
    [InlineData("I’m not finding a daily counter, so I can’t report actual production.", "unavailable")]
    [InlineData("I'm sorry, but I can't help with that.", "unmatched")]
    [InlineData("I cannot do that.", "unmatched")]
    [InlineData("I don't know who created me. What else can I help with?", "unavailable")]
    [InlineData("", "unavailable")]
    public async Task ARefusalOrUnavailableAnswerIsNotSuccess(string Reply, string Expected)
    {
        var (Result, _) = await AskAsync("Can you help me with this?", Reply);
        Assert.Equal(Expected, Result.Outcome);
        Assert.NotEmpty(Result.Response);
    }

    [Theory]
    [InlineData("What's the forecast?", "Tomorrow will be sunny. Would you like the hourly breakdown?")]
    [InlineData("List the hall lights.", "I found two lights. Would you like me to turn them on?")]
    [InlineData("Tell me something.", "Saturn has rings. Want to hear more?")]
    [InlineData("Hello", "Hello! How can I help you?")]
    [InlineData("What is the opposite of unfinished?", "Done.")]
    [InlineData("How bright is the light?", "The brightness is set to 20 percent.")]
    [InlineData("Tell me a recipe.", "I don't have a recipe tool, but here's a simple chicken soup recipe.")]
    [InlineData("Tell me a recipe.", "Here's a soup recipe:\n- Simmer carrots or peas in stock\n- Season to taste\n\nWant a thicker or lighter version?")]
    public async Task UsefulAnswersAndOptionalFollowUpsKeepSuccess(string Request, string Reply)
    {
        var (Result, Spoken) = await AskAsync(Request, Reply);
        Assert.Equal("succeeded", Result.Outcome);
        Assert.Equal(Reply, string.Concat(Spoken));
    }

    [Fact]
    public async Task SpeculativeNamesAreReplacedBeforeSpeech()
    {
        var (Result, Spoken) = await AskAsync("Who wrote that story?", "It sounds like A or possibly B. Can you give more details?");
        Assert.Equal("ambiguous", Result.Outcome);
        Assert.Contains("one more clue", Result.Response);
        Assert.Equal(Result.Response, string.Concat(Spoken));
    }

    [Theory]
    [InlineData("I'm not aware of a specific author. Do you remember any other details?", "ambiguous")]
    [InlineData("I can't identify the author. Could you share another clue?", "ambiguous")]
    [InlineData("I don't have that story in our conversation history. Do you remember any other details?", "ambiguous")]
    [InlineData("I'm not aware of a particular author.", "unavailable")]
    public async Task UnknownIdentificationIsNotAnAnswer(string Reply, string Expected)
    {
        var (Result, Spoken) = await AskAsync("Who wrote that story?", Reply);
        Assert.Equal(Expected, Result.Outcome);
        Assert.Equal(Reply, string.Concat(Spoken));
    }

    [Theory]
    [InlineData("Here. That's easier, right? There you go.", "I can't help with that.", "ambiguous")]
    [InlineData("Okay. That's easier. Here you are.", "I'm sorry, but I can't do that. Is there anything else you'd like to do?", "ambiguous")]
    [InlineData("Here. That's easier. Here you are.", "I'm sorry, but I can't do that. Is there something else you'd like to do?", "ambiguous")]
    [InlineData("Here. That's easier. Please help me.", "I can't do that. Is there something else I can do?", "unmatched")]
    [InlineData("Okay. That's easier. Can you help me?", "I can't help with that.", "unmatched")]
    [InlineData("Okay. That's easier. Here you are.", "I can't do that. I don't have permission.", "unmatched")]
    public async Task AskWhoWasAddressedOnlyForDialogueWithAnUnexplainedRefusal(string Input, string Reply, string Outcome)
    {
        var (Result, Spoken) = await AskAsync(Input, Reply);
        Assert.Equal(Outcome, Result.Outcome);
        Assert.Equal(Outcome == "unmatched" ? Reply : "Was that meant for me? If so, what would you like me to help with?", Result.Response);
        Assert.Equal(Result.Response, string.Concat(Spoken));
    }

    [Theory]
    [InlineData("If you tell me, I'll remember it for today.")]
    [InlineData("Sure, I’ve saved that to memory.")]
    [InlineData("I stored it for later.")]
    public async Task NoMemoryPromiseIsSpokenWithoutAWrite(string Claim)
    {
        var (Result, Spoken) = await AskAsync("I have a present for you.", Claim);
        Assert.Equal("unavailable", Result.Outcome);
        Assert.DoesNotContain(Claim, Result.Response);
        Assert.Equal(Result.Response, string.Concat(Spoken));
    }

    [Theory]
    [InlineData("""{"status":"stored","id":"aa264d94-6d17-4dc5-9240-8b72908b71a4"}""", "succeeded")]
    [InlineData("""{"status":"stored"}""", "unavailable")]
    [InlineData("""{"status":123}""", "unavailable")]
    [InlineData("""{"error":"refused"}""", "unavailable")]
    public async Task MemorySuccessRequiresAnActualStorageReceipt(string Data, string Expected)
    {
        var Model = new ScriptedModel("I'll remember that.", Measurement: "memory_store");
        var Stored = new Source("memory_store", Data);
        var Result = await Loop(Model, new Source("ha_search", "[]"), Stored)
            .RespondWithOutcomeAsync(new("Please remember my favorite tea is green."), [], default);
        Assert.Equal(1, Stored.Calls);
        Assert.Equal(Expected, Result.Outcome);
        Assert.Equal(Expected == "succeeded", Result.Response == "I'll remember that.");
    }

    [Theory]
    [InlineData("The light in the hall.", "Okay. Done. Anything else?")]
    [InlineData("The light in the hall.", "Done, anything else?")]
    [InlineData("The light in the hall.", "I turned it off, anything else?")]
    [InlineData("The light in the hall.", "I found it. The light has been switched off.")]
    [InlineData("The light in the hall.", "I’ve set it to 20%. Which one did you want?")]
    [InlineData("What about the bedroom?", "It was authorized — I set both lights to 15 percent.")]
    [InlineData("Not right now.", "I've set a reminder for tomorrow.")]
    [InlineData("Not right now.", "Sure. I scheduled an appointment. Anything else?")]
    public async Task AQuestionOrPreambleDoesNotAuthorizeAClaim(string Request, string Reply)
    {
        var (Result, Spoken) = await AskAsync(Request, Reply);
        Assert.Equal("failed", Result.Outcome);
        Assert.Contains("couldn't confirm", Result.Response);
        Assert.Empty(Spoken);
    }

    [Fact]
    public async Task AQuestionCannotBypassTheExplicitCommandGuard()
    {
        var Model = new ScriptedModel("Done. Anything else?");
        var Spoken = new List<string>();
        await Assert.ThrowsAsync<ControlNotConfirmedException>(() => Loop(Model).RespondWithOutcomeAsync(
            new("Turn off the hall lamp"), [], default, OnText: (Value, _) => { Spoken.Add(Value); return Task.CompletedTask; }));
        Assert.Empty(Spoken);
        Assert.Equal(1, Model.Calls);
    }

    [Fact]
    public async Task ADeviceApprovalPromptIsNotACompletedAction()
    {
        var (Result, _) = await AskAsync("I'm going to turn the light off. I want to use the other lights.",
            "It sounds like you're talking about the other lights. Would you like me to turn them on?");
        Assert.Equal("ambiguous", Result.Outcome);
    }

    [Theory]
    [InlineData("completed", 0, "succeeded")]
    [InlineData("completed", 10, "failed")]
    [InlineData("accepted-unconfirmed", 0, "failed")]
    [InlineData("rejected", 0, "failed")]
    public async Task AuthorizationQuestionUsesOnlyTheLatestVerifiedReceipt(string Status, int Age, string Outcome)
    {
        var Model = new ScriptedModel("Yes, I set both lights to 90 percent.");
        var Time = DateTimeOffset.UtcNow.AddMinutes(-Age);
        var Context = new DeviceConversationContext
        {
            LastCompleted = new("set_brightness", ["light.desk"], Time, 25)
                { Devices = [new("light.desk", "Desk Lamp", true, false)] },
            LastAttempted = new("set_brightness", ["light.desk"], Status, Time, 25)
        };
        var Coordinator = new RequestCoordinator(new IntentClassifier(), new HomeAssistantEntityResolver(), new(Model),
            new HomeAssistantStateCache(), NullLogger<RequestCoordinator>.Instance, Loop(Model));
        var Result = await Coordinator.ProcessWithHistoryAsync(new("Why was it not authorized?"),
            [new("assistant", "Done. Both lights are at 90 percent.")], default, DeviceContext: Context);
        Assert.Equal(Outcome, Result.Outcome);
        Assert.Equal("action-receipt", Result.HandledBy);
        Assert.DoesNotContain("90 percent", Result.Response);
        Assert.Equal(0, Model.Calls);
        if (Outcome == "succeeded")
        {
            Assert.Contains("Desk Lamp", Result.Response);
            Assert.Contains("25 percent", Result.Response);
        }
        else
        {
            Assert.DoesNotContain("Desk Lamp", Result.Response);
        }
    }

    [Theory]
    [InlineData("Why was it not authorized?")]
    [InlineData("Did you turn them off?")]
    public async Task ASubsetCannotConfirmAnOlderGroupAction(string Message)
    {
        var Time = DateTimeOffset.UtcNow;
        var Context = new DeviceConversationContext
        {
            LastCompleted = new("turn_off", ["light.a", "light.b"], Time)
                { Devices = [new("light.a", "Lamp A", true, false), new("light.b", "Lamp B", true, false)] },
            LastAttempted = new("turn_off", ["light.a"], "completed", Time)
        };
        var Coordinator = new RequestCoordinator(new IntentClassifier(), new HomeAssistantEntityResolver(),
            new(new ScriptedModel("")), new HomeAssistantStateCache(), NullLogger<RequestCoordinator>.Instance);
        var Reply = await Coordinator.ProcessWithHistoryAsync(new(Message), [], default, DeviceContext: Context);
        Assert.Equal("failed", Reply.Outcome);
        Assert.Equal("action-receipt", Reply.HandledBy);
        Assert.DoesNotContain("Lamp B", Reply.Response);
    }

    [Theory]
    [InlineData("""{"forecast":[]}""", "unavailable")]
    [InlineData("""{"forecast":[{"datetime":"tomorrow","temperature":null}]}""", "unavailable")]
    [InlineData("""{"forecast":[{"temperature":0}]}""", "succeeded")]
    public async Task EmptyForecastCannotSupportAnAnswerButZeroIsValid(string Data, string Expected)
    {
        var Model = new ScriptedModel("Tomorrow will be zero degrees.", CallForecast: true);
        var Spoken = new List<string>();
        var Result = await Loop(Model, new Forecast(false, Data)).RespondWithOutcomeAsync(new("What's the weather tomorrow?"), [], default,
            OnText: (Value, _) => { Spoken.Add(Value); return Task.CompletedTask; });
        Assert.Equal(Expected, Result.Outcome);
        if (Expected == "unavailable") Assert.Empty(Spoken);
        else Assert.Equal(Result.Response, string.Concat(Spoken));
    }

    [Theory]
    [InlineData("What's the weather right now?", "ha_get_state", """[{"state":"unavailable"},{"state":"unknown"}]""", "unavailable")]
    [InlineData("What's the weather right now?", "ha_get_state", """[{"state":"unknown"},{"state":"0"}]""", "succeeded")]
    [InlineData("What was the weather yesterday?", "ha_get_history", """[{"numeric_samples":0,"sum":0}]""", "unavailable")]
    [InlineData("What was the weather yesterday?", "ha_get_history", """[{"numeric_samples":3,"maximum":0}]""", "succeeded")]
    public async Task MissingMeasurementsAreNotReadings(string Request, string Name, string Data, string Expected)
    {
        var Model = new ScriptedModel("The reading was zero.", Measurement: Name);
        var LoopWithSource = Loop(Model, new Source("ha_search", """[{"entity_id":"sensor.weather"}]"""), new Source(Name, Data));
        var Result = await LoopWithSource.RespondWithOutcomeAsync(new(Request), [], default);
        Assert.Equal(Expected, Result.Outcome);
        if (Expected == "unavailable") Assert.DoesNotContain("zero", Result.Response);
    }

    [Theory]
    [InlineData("sensor.office", "succeeded")]
    [InlineData("sensor.kitchen", "unavailable")]
    public async Task CurrentAndHistoricalAnswersMustUseTheSameSensor(string Sensor, string Outcome)
    {
        var Model = new ScriptedModel("It peaked at 75 and is now 70.", Measurement: "ha_get_history", AlsoCurrent: true);
        var LoopWithSource = Loop(Model,
            new Source("ha_search", """[{"entity_id":"sensor.office"}]"""),
            new Source("ha_get_history", """[{"entity_id":"sensor.office","numeric_samples":4,"maximum":75}]"""),
            new Source("ha_get_state", JsonSerializer.Serialize(new[] { new { entity_id = Sensor, state = "70" } })));
        var Result = await LoopWithSource.RespondWithOutcomeAsync(
            new("What's the highest temperature in my office and what is it right now?"), [], default);
        Assert.Equal(Outcome, Result.Outcome);
        if (Outcome == "unavailable") Assert.DoesNotContain("75", Result.Response);
    }

    [Fact]
    public async Task DatedSolarQuestionsNeedAReading()
    {
        var Model = new ScriptedModel("It was 30 kilowatt hours.");
        var Result = await Loop(Model, new Source("ha_search", "[]"), new Source("ha_get_history", "[]"))
            .RespondWithOutcomeAsync(new("How much solar power did I get yesterday?"), [], default);
        Assert.Equal("unavailable", Result.Outcome);
        Assert.DoesNotContain("30", Result.Response);
    }

    [Theory]
    [InlineData("sensor.desk", 2, "unavailable")]
    [InlineData("sensor.office", 2, "unavailable")]
    [InlineData("sensor.hall", 0, "unavailable")]
    [InlineData("sensor.hall", 3, "succeeded")]
    public async Task RoomComparisonNeedsTwoMeasuredLocations(string Second, int Count, string Outcome)
    {
        var Model = new ScriptedModel("The office was warmer.", Measurement: "ha_get_history");
        var Search = new Source("ha_search", """
            [{"entity_id":"sensor.desk","name":"Desk","area":"Office"},
             {"entity_id":"sensor.office","name":"Ceiling","area":"Office"},
             {"entity_id":"sensor.hall","name":"Hall","area":"Hall"}]
            """);
        var Readings = new Source("ha_get_history", JsonSerializer.Serialize(new[] {
            new { entity_id = "sensor.desk", numeric_samples = 2 },
            new { entity_id = Second, numeric_samples = Count }
        }));
        var Result = await Loop(Model, Search, Readings).RespondWithOutcomeAsync(
            new("Has the office been warmer than the hall this afternoon?"), [], default);
        Assert.Equal(Outcome, Result.Outcome);
        if (Outcome == "unavailable") Assert.DoesNotContain("was warmer", Result.Response);
    }

    [Fact]
    public async Task FailedForecastCannotBeReplacedWithAnUnrelatedFollowUp()
    {
        var Model = new ScriptedModel("Would you like me to check the weather?", CallForecast: true);
        var Result = await Loop(Model, new Forecast(true)).RespondWithOutcomeAsync(new("Weather tomorrow?"), [], default);
        Assert.Equal("unavailable", Result.Outcome);
        Assert.Contains("forecast", Result.Response);
    }

    [Theory]
    [InlineData("What location should I check?", "ambiguous")]
    [InlineData("Tomorrow will be sunny.", "unavailable")]
    public async Task ARequiredSourceAllowsClarificationButNotAnInventedAnswer(string Reply, string Expected)
    {
        var LoopWithSource = Loop(new ScriptedModel(Reply), new Forecast(false));
        var Result = await LoopWithSource.RespondWithOutcomeAsync(new("What's the weather tomorrow?"), [], default);
        Assert.Equal(Expected, Result.Outcome);
        if (Expected == "unavailable") Assert.DoesNotContain("sunny", Result.Response);
    }

    [Fact]
    public async Task AProviderErrorCannotStreamAnInventedForecast()
    {
        var Model = new ScriptedModel("Tomorrow will be sunny.", CallForecast: true);
        var Source = new Forecast(true);
        var Spoken = new List<string>();
        var Result = await Loop(Model, Source).RespondWithOutcomeAsync(new("What's the weather tomorrow?"), [], default,
            OnText: (Value, _) => { Spoken.Add(Value); return Task.CompletedTask; });
        Assert.Equal("unavailable", Result.Outcome);
        Assert.Empty(Spoken);
        Assert.DoesNotContain("sunny", Result.Response);
        Assert.Equal(1, Source.Calls);
    }

    [Fact]
    public async Task AnApprovedReadDoesNotConfirmAnActionInTheStreamingRound()
    {
        var Model = new ScriptedModel("I turned off the lights. Anything else?", CallForecast: true);
        var Spoken = new List<string>();
        await Assert.ThrowsAsync<ControlNotConfirmedException>(() => Loop(Model, new Forecast(false)).RespondWithOutcomeAsync(
            new("What's the weather tomorrow?"), [], default, OnText: (Value, _) => { Spoken.Add(Value); return Task.CompletedTask; }));
        Assert.Empty(Spoken);
    }

    [Theory]
    [InlineData("I checked the tracker again. It is in the garage.")]
    [InlineData("The tracker shows it in the garage.")]
    public async Task TrackerClaimsNeedANewObservation(string Claim)
    {
        var (Result, Spoken) = await AskAsync("Any updates?", Claim);
        Assert.Equal("unavailable", Result.Outcome);
        Assert.DoesNotContain("garage", Result.Response);
        Assert.Equal(Result.Response, string.Concat(Spoken));
    }

    [Theory]
    [InlineData("ha_locate_tracker", """{"EntityId":"sensor.watch","CurrentlySeen":false}""", "succeeded")]
    [InlineData("ha_locate_tracker", """{"error":"unavailable"}""", "unavailable")]
    [InlineData("ha_get_state", """[{"entity_id":"sensor.vacuum_battery","state":"62"}]""", "succeeded")]
    [InlineData("ha_get_state", """[{"entity_id":"sensor.temperature","state":"62"}]""", "unavailable")]
    [InlineData("ha_get_state", """[{"entity_id":"sensor.vacuum_battery","state":"unknown"}]""", "unavailable")]
    public async Task DeviceReadClaimsRequireTheRelevantData(string Tool, string Data, string Expected)
    {
        var Tracker = Tool == "ha_locate_tracker";
        var Model = new ScriptedModel(Tracker ? "I checked the tracker again. It's out of range." : "It is at 62%.", Measurement: Tool);
        var SourceTool = new Source(Tool, Data);
        var Result = await Loop(Model, new Source("ha_search", "[]"), SourceTool).RespondWithOutcomeAsync(
            new(Tracker ? "Check the tracker for my watch." : "What's the battery level of the robot vacuum?"), [], default);
        Assert.Equal(Expected, Result.Outcome);
        Assert.Equal(1, SourceTool.Calls);
    }

    private static async Task<(RequestResult Result, List<string> Spoken)> AskAsync(string Request, string Reply)
    {
        var Model = new ScriptedModel(Reply);
        var Coordinator = new RequestCoordinator(new IntentClassifier(), new HomeAssistantEntityResolver(), new(Model),
            new HomeAssistantStateCache(), NullLogger<RequestCoordinator>.Instance, Loop(Model));
        var Spoken = new List<string>();
        var Result = await Coordinator.ProcessWithHistoryAsync(new(Request), [], default,
            OnText: (Value, _) => { Spoken.Add(Value); return Task.CompletedTask; });
        Assert.Equal(1, Model.Calls);
        return (Result, Spoken);
    }

    private static ToolLoop Loop(ScriptedModel Model, params IAssisterTool[] Tools)
    {
        var Registry = new ToolRegistry(Tools);
        return new(Model, Registry, new(Registry), new ConfigurationBuilder().Build());
    }

    private sealed class Forecast(bool Fails, string Data = """{"forecast":"Cloudy."}""")
        : Source("weather_forecast", Fails ? """{"error":"Forecast unavailable."}""" : Data);

    private class Source(string Name, string Data) : IAssisterTool
    {
        public int Calls { get; private set; }
        public bool StateChanging => false;
        public LlmTool Definition => new(new(Name, "Test provider",
            JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{}}""")));
        public Task<string> ExecuteAsync(JsonElement Arguments, ToolExecutionContext Context, CancellationToken Token)
        {
            Calls++;
            if (Name == "ha_search") Context.ObservedEntities.Add("sensor.weather");
            return Task.FromResult(Data);
        }
    }

    private sealed class ScriptedModel(string Reply, bool CallForecast = false, string? Measurement = null, bool AlsoCurrent = false) : ILanguageModel, IHomeAssistantClient
    {
        public int Calls { get; private set; }
        public Task ControlAsync(HomeAssistantControl Control, CancellationToken Token) => throw new NotSupportedException();
        public Task<LlmResponse> CompleteAsync(LlmRequest Request, CancellationToken Token)
        {
            Calls++;
            if (CallForecast && Calls == 1)
                return Task.FromResult(new LlmResponse(null, [new("forecast", new("weather_forecast", "{}"))], "tool_calls"));
            if (AlsoCurrent && Calls == 3)
                return Task.FromResult(new LlmResponse(null, [new("current", new("ha_get_state", "{}"))], "tool_calls"));
            if (Measurement != null && Calls <= 2)
                return Task.FromResult(new LlmResponse(null, [new("data-" + Calls, new(Calls == 1 ? "ha_search" : Measurement, "{}"))], "tool_calls"));
            return Task.FromResult(new LlmResponse(Reply, [], "stop"));
        }
        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest Request, [EnumeratorCancellation] CancellationToken Token)
        {
            var Response = await CompleteAsync(Request, Token);
            foreach (var Character in Response.Content ?? "") yield return new(TextDelta: Character.ToString());
            yield return new(Completed: Response);
        }
    }
}
