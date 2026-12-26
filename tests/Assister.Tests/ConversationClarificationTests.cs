using Assister.Contracts;
using Assister.Intents;
using Assister.Modules.HomeAssistant;
using Assister.Tools;
using Assister.Voice;
using Microsoft.Extensions.Logging.Abstractions;

namespace Assister.Tests;

public sealed class ConversationClarificationTests : IHomeAssistantClient
{
    Task IHomeAssistantClient.ControlAsync(HomeAssistantControl Control, CancellationToken Token) =>
        throw new InvalidOperationException("A clarification cannot issue a control.");

    private RequestCoordinator Coordinator() => new(new IntentClassifier(), new HomeAssistantEntityResolver(),
        new(this), new HomeAssistantStateCache(), NullLogger<RequestCoordinator>.Instance);

    [Theory]
    [InlineData("Oh wait I should have brought my laptop.", "help")]
    [InlineData("I should've packed an umbrella.", "help")]
    [InlineData("Hey guys, sit down and eat.", "announcement")]
    [InlineData("Hey everyone, it's dinner time.", "announcement")]
    [InlineData("Your wrist, cancel. Yours sounds more robotic.", "stop")]
    [InlineData("It’s um...", "finish")]
    [InlineData("So if I'm not there, then you're completing?", "task")]
    [InlineData("Will you still do it when I'm away?", "task")]
    [InlineData("Look at that. What's inside this? Can you tell?", "see")]
    [InlineData("Yeah.", "what")]
    [InlineData("I'm divided into 2,999.", "divide")]
    [InlineData("40 divided by", "divide")]
    public async Task NoNewActionIsInferredFromAnIncompleteRequest(string Text, string Expected)
    {
        var State = new DeviceConversationContext();
        var Reply = await Coordinator().ProcessWithHistoryAsync(new(Text), [], default, DeviceContext: State);
        Assert.Equal("ambiguous", Reply.Outcome);
        Assert.Equal("clarification", Reply.HandledBy);
        Assert.Contains(Expected, Reply.Response, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("?", Reply.Response);
        Assert.Null(State.Pending);
        Assert.Null(State.Announcement);
        Assert.Empty(Reply.EntityIds);
    }

    [Theory]
    [InlineData("Wait.")]
    [InlineData("Hold on a moment, please.")]
    [InlineData("Please wait a second.")]
    public async Task ABriefPauseDoesNotPromptOrCompleteAChoice(string Text)
    {
        var Context = new DeviceConversationContext
        {
            Pending = new("turn_off", "fan"), UpdatedAt = DateTimeOffset.UtcNow,
            Announcement = new("pending", ["Kitchen"], DateTimeOffset.UtcNow)
        };
        var Reply = await Coordinator().ProcessWithHistoryAsync(new(Text), [], default, DeviceContext: Context);
        Assert.Equal("acknowledgement", Reply.HandledBy);
        Assert.Equal("Okay.", Reply.Response);
        Assert.Null(Context.Announcement);
        Assert.Null(Context.Pending);
    }

    [Fact]
    public async Task AnInterveningTopicDoesNotSupplyAMissingOperand()
    {
        var Reply = await Coordinator().ProcessWithHistoryAsync(new("I'm divided into 2,999."),
            [new("user", "What do we divide nine by?"), new("assistant", "What is the divisor?"),
             new("user", "I'm worried about you."), new("assistant", "I am here.")], default);
        Assert.Equal("ambiguous", Reply.Outcome);
        Assert.DoesNotContain("nine", Reply.Response);
    }

    [Theory]
    [InlineData("When were you created?")]
    [InlineData("Who made you?")]
    [InlineData("Hey Jarvis, who built you?")]
    public async Task UnverifiedProvenanceIsNotInvented(string Question)
    {
        var Reply = await Coordinator().ProcessAsync(new(Question), default);
        Assert.Equal("unavailable", Reply.Outcome);
        Assert.Equal("identity", Reply.HandledBy);
        Assert.Contains("Assister", Reply.Response);
        Assert.Contains("verified", Reply.Response);
    }

    [Theory]
    [InlineData("Cancel. Sorry, I said it's me.")]
    [InlineData("I was thinking about... Well, never mind. Stop.")]
    [InlineData("Never mind, Jarvis. I'm just frustrated.")]
    [InlineData("Announce to Kitchen: It's dinner time. Never mind, Jarvis.")]
    [InlineData("Please turn off the lights. Never mind.")]
    public async Task AWithdrawalDiscardsThePendingAction(string Text)
    {
        var State = new DeviceConversationContext
        {
            Announcement = new("pending", ["Kitchen"], DateTimeOffset.UtcNow),
            Pending = new("turn_off", "fan"), UpdatedAt = DateTimeOffset.UtcNow
        };
        Assert.True(StopCommands.IsStop(Text));
        var Reply = await Coordinator().ProcessWithHistoryAsync(new(Text), [], default, DeviceContext: State);
        Assert.Equal("cancelled", Reply.Outcome);
        Assert.Null(State.Pending);
        Assert.Null(State.Announcement);
    }

    [Theory]
    [InlineData("Who created your favorite character?")]
    [InlineData("Tell me about who made you laugh.")]
    [InlineData("What is nine divided by 2,999?")]
    [InlineData("Announce to Kitchen: Hey everyone, sit down and eat.")]
    [InlineData("What does never mind mean?")]
    [InlineData("I should have brought my laptop. Can you locate it?")]
    [InlineData("Cancel my appointment.")]
    [InlineData("Yeah.")]
    [InlineData("Will you do it later?")]
    [InlineData("Look, what's inside this? I can't read it.")]
    public void CompleteQuestionsAndContextualAnswersKeepTheirRoute(string Text)
    {
        Assert.False(StopCommands.IsStop(Text));
        Assert.Null(ConversationClarification.TryAnswer(Text, HasHistory: true));
    }
}
