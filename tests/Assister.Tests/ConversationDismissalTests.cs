using Assister.Voice;

namespace Assister.Tests;

public sealed class ConversationDismissalTests
{
    [Theory]
    [InlineData("Cancel! Cancel!")]
    [InlineData("Cancel, cancel.")]
    [InlineData("Jarvis, cancel cancel.")]
    [InlineData("Mom always looked after you. Cancel.")]
    [InlineData("The first two. I didn't talk to you. Cancel that.")]
    [InlineData("I wasn't talking to you. Please cancel.")]
    [InlineData("Thank you. Cancel.")]
    [InlineData("Remind me to check the oven at 6. Cancel that!")]
    [InlineData("Set the office lights to 10%. Actually, cancel.")]
    [InlineData("Turn on the kitchen lights? No, cancel that.")]
    [InlineData("Announce to kitchen: lunch is ready. Cancel.")]
    public void StandaloneDismissalEndsTheTurnBeforeAnEarlierClauseCanRun(string Message)
    {
        Assert.True(StopCommands.IsStop(Message));
        var Result = LiveSessionRules.AssistantIntent(Message, Overlapping: false);
        Assert.Equal(LiveIntent.Stop, Result.Intent);
        Assert.Empty(Result.Message);
    }

    [Theory]
    [InlineData("What does it mean to cancel?")]
    [InlineData("What did you cancel?")]
    [InlineData("No. Don't cancel that.")]
    [InlineData("Please cancel my reminder.")]
    [InlineData("Cancel that alarm.")]
    [InlineData("I changed my mind. Cancel the tea timer.")]
    [InlineData("Cancel! Cancel the morning reminder.")]
    [InlineData("Stop the kitchen fan.")]
    [InlineData("Turn on switch.cancel.")]
    [InlineData("Cancel. Turn off the office lights.")]
    [InlineData("Cancel that and set the lights to 30%.")]
    public void NamedTasksCommandsAndQuestionsKeepTheirNormalRoute(string Message)
    {
        Assert.False(StopCommands.IsStop(Message));
    }
}
