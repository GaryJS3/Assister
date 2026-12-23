using Assister.Voice;

namespace Assister.Tests;

public sealed class WakeFeedbackTests
{
    [Theory]
    [InlineData("I didn't ask you!")]
    [InlineData("im not talking to you")]
    [InlineData("I’m not talking to you.")]
    [InlineData("False positive.")]
    [InlineData("Yes, false positive.")]
    [InlineData("Jarvis, false-positive!")]
    [InlineData("No, I did not ask you.")]
    [InlineData("Hey Jarvis, I am not talking to you")]
    public void CorrectionsAreReported(string Input) =>
        Assert.Equal("false_positive", WakeFeedback.Classify(Input));

    [Theory]
    [InlineData("What is a false positive?", "speech")]
    [InlineData("Play I didn't ask you", "speech")]
    [InlineData("False positive rate", "speech")]
    [InlineData("Stop", "cancelled")]
    [InlineData("Cancel!", "cancelled")]
    [InlineData("", "no_speech")]
    public void OnlyExplicitReportsCount(string Input, string Outcome) =>
        Assert.Equal(Outcome, WakeFeedback.Classify(Input));
}
