using Assister.Contracts;
using Assister.Intents;
using Assister.Llm;
using Assister.Modules.HomeAssistant;
using Assister.Tools;
using Assister.Voice;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Assister.Tests;

public sealed class DeviceReplyPolicyTests
{
    [Theory]
    [InlineData("Anything else?\tDone.", true)]
    [InlineData("Hello!\u00a0 I turned the lights on.", true)]
    [InlineData("Thanks\r\n\r\nI’ve switched the lights off.", true)]
    [InlineData("At 3.5 percent. Shall I turn it up?", false)]
    public void ChecksClaimsAfterPunctuationAndLineBreaks(string Reply, bool Expected)
        => Assert.Equal(Expected, DeviceReplyPolicy.ClaimsAction(Reply, true));

    [Theory]
    [InlineData("Set kitchen sink to 10% I was going to say...", "Setting kitchen sink light to 10 percent.")]
    [InlineData("The light in the hall.", "Done.")]
    [InlineData("Hey helper, set kitchen lights to off.", "Done.")]
    [InlineData("The desk lamp.", "Done. Anything else?")]
    public async Task FragmentCannotClaimSuccessOrSpeakItBeforeValidation(string Text, string Reply)
    {
        var Model = new Fake(Reply);
        var Registry = new ToolRegistry([]);
        var Loop = new ToolLoop(Model, Registry, new(Registry), new ConfigurationBuilder().Build());
        var Spoken = new List<string>();
        await Assert.ThrowsAsync<ControlNotConfirmedException>(() => Loop.RespondAsync(new(Text),
            [new("assistant", "Turned on the lights.")], default,
            OnText: (Value, _) => { Spoken.Add(Value); return Task.CompletedTask; }));
        Assert.Empty(Spoken);
        Assert.Equal(1, Model.Calls);
    }

    [Fact]
    public async Task CoordinatorReportsFailureWithoutTakingAction()
    {
        var Model = new Fake("Done.");
        var Registry = new ToolRegistry([]);
        var Loop = new ToolLoop(Model, Registry, new(Registry), new ConfigurationBuilder().Build());
        var Coordinator = new RequestCoordinator(new IntentClassifier(), new HomeAssistantEntityResolver(), new(Model),
            new HomeAssistantStateCache(), NullLogger<RequestCoordinator>.Instance, Loop);
        var Result = await Coordinator.ProcessAsync(new("The light in the hall."), default);
        Assert.Equal("failed", Result.Outcome);
        Assert.Contains("couldn't confirm", Result.Response);
        Assert.Equal(1, Model.Calls);
    }

    [Theory]
    [InlineData("The light in the hall.", "Which light do you mean?")]
    [InlineData("The light in the hall.", "Set the hall light to 10 percent?")]
    [InlineData("What is the brightness of my lamp?", "The lamp is at 50 percent.")]
    [InlineData("What is the opposite of unfinished?", "Done.")]
    public async Task QuestionsObservationsAndUnrelatedRepliesPassThrough(string Text, string Reply)
    {
        var Registry = new ToolRegistry([]);
        var Loop = new ToolLoop(new Fake(Reply), Registry, new(Registry), new ConfigurationBuilder().Build());
        var Spoken = new List<string>();
        var Result = await Loop.RespondAsync(new(Text), [], default,
            OnText: (Value, _) => { Spoken.Add(Value); return Task.CompletedTask; });
        Assert.Equal(Reply, Result);
        Assert.Equal(Reply, string.Concat(Spoken));
    }

    private sealed class Fake(string Reply) : ILanguageModel, IHomeAssistantClient
    {
        public int Calls { get; private set; }
        public Task ControlAsync(HomeAssistantControl Control, CancellationToken Token) => throw new NotSupportedException();

        public Task<LlmResponse> CompleteAsync(LlmRequest Request, CancellationToken Token)
        {
            Calls++;
            return Task.FromResult(new LlmResponse(Reply, [], "stop"));
        }

        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest Request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken Token)
        {
            var Response = await CompleteAsync(Request, Token);
            yield return new(TextDelta: Reply[..3]);
            yield return new(TextDelta: Reply[3..]);
            yield return new(Completed: Response);
        }
    }
}
