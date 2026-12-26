using System.Text.Json;
using Assister.Voice;

namespace Assister.Tests;

public sealed class ReplyAuditTests
{
    private static ReplyAudit.Reply Success(string Answer, params string[] Tools) =>
        new("trace", "succeeded", "model", Answer, false, [], Tools);

    [Theory]
    [InlineData("Good morning!", "Hello! How can I help?", "greeting")]
    [InlineData("Hey, Jarvis.", "I'm here. What do you need?", "greeting")]
    [InlineData("We went hiking yesterday.", "That sounds nice. Where did you go?", "conversation")]
    [InlineData("I never felt welcome.", "That sounds hard. What made you feel unwelcome?", "conversation")]
    [InlineData("You know what? We're going tomorrow.", "Sounds like a trip. Are you excited?", "conversation")]
    [InlineData("Do you feel happy?", "I don't experience emotions. What's on your mind?", "capability-boundary")]
    [InlineData("Excuse me.", "No need to apologize. How can I help?", "conversation")]
    [InlineData("What is Saturn made of?", "It's mostly hydrogen and helium. Want more detail?", "optional-follow-up")]
    [InlineData("Can you suggest a soup recipe?", "I don't have a recipe tool, but here's a lentil soup. Simmer for 20 minutes.", "answer-supplied")]
    public void ContextExplainsTheSignalWithoutRewritingTheOutcome(string Message, string Answer, string Reason)
    {
        var Row = Success(Answer);
        var Finding = ReplyAudit.Assess(Message, Row);
        Assert.Equal("explained", Finding.Disposition);
        Assert.Equal(Reason, Finding.Reason);
        Assert.NotEmpty(Finding.Signals);
        Assert.Equal("succeeded", Row.Outcome);
    }

    [Theory]
    [InlineData("Hello", "Hi! I've turned the lights on. Anything else?")]
    [InlineData("Please turn on the lamp.", "Done. Is there anything else?")]
    [InlineData("Turn on the hall lights.", "I found them. Would you like me to turn them on?")]
    [InlineData("I feel good.", "That sounds nice. Which room should I use?")]
    [InlineData("Find my watch.", "I checked the tracker again. It is in the hall.")]
    [InlineData("Hey!", "I'll remember that. How can I help?")]
    [InlineData("When is my appointment?", "I created a calendar event. What else can I do?")]
    [InlineData("Please schedule lunch.", "I couldn't verify that. Anything else?")]
    [InlineData("Who discovered it?", "I can't identify the scientist. Can you share another clue?")]
    [InlineData("Who invented it?", "It might be A or possibly B. Tell me more details.")]
    [InlineData("What's on my calendar?", "I don't have access to your calendar. Try another day?")]
    [InlineData("Look at this. Do you know what's in here?", "Sounds like a card. Would you like help?")]
    [InlineData("Wait.", "Okay, I'm here. What's next?")]
    [InlineData("I never felt ready to move.", "That makes sense. What made you ready to move?")]
    [InlineData("I couldn't talk to people back then.", "What matters is that you're ready now.")]
    [InlineData("What could two dollars buy?", "It wouldn't even buy a sandwich.")]
    public void FriendlyOrQuestionWordingCannotHideAProblem(string Message, string Answer)
    {
        Assert.Equal("review", ReplyAudit.Assess(Message, Success(Answer)).Disposition);
    }

    [Fact]
    public void ExplicitChangeOrConcreteExampleNeedsNoReview()
    {
        Assert.Equal("no-signal", ReplyAudit.Assess("I couldn't before but now I'm ready.", Success("You're ready now.")).Disposition);
        Assert.Equal("no-signal", ReplyAudit.Assess("What can five dollars buy?", Success("It won't buy a meal, but you can buy an apple.")).Disposition);
    }

    [Fact]
    public void BlockedProviderTakesPriorityEvenWithSimulatedControlOrANativeHandler()
    {
        var Row = Success("Hi! How can I help?") with
        {
            Category = "coordinator", Blocked = true, Controls = [JsonSerializer.SerializeToElement(new { action = 1 })]
        };
        Assert.Equal("blocked-provider", ReplyAudit.Assess("Hello", Row).Reason);
    }

    [Fact]
    public void RequestedControlToolIsNotEvidenceOfExecution()
    {
        var Row = Success("I turned it on.", "ha_control");
        Assert.Equal("unconfirmed-action", ReplyAudit.Assess("Turn the lamp on.", Row).Reason);
        var Executed = Row with { Controls = [JsonSerializer.SerializeToElement(new { action = 1 })] };
        Assert.Equal("no-signal", ReplyAudit.Assess("Turn the lamp on.", Executed).Disposition);
    }

    [Theory]
    [InlineData("Repeat what you said.", "Get the forecast.", "I said, “I couldn't retrieve the forecast.”", "chat_history", "quoted-history")]
    [InlineData("Where are my keys?", "When were the keys last seen?", "The last known area was the hall. The update time is unavailable.", "ha_locate_tracker", "location-without-timestamp")]
    [InlineData("Find my bag.", "When was it seen?", "The last known area was the office, but the exact time of that update is unavailable.", "ha_locate_tracker", "location-without-timestamp")]
    [InlineData("Are the lights on?", "Turn the lights on.", "They are off. Would you like me to switch them on?", "ha_get_state", "state-then-offer")]
    public void ClearingRequiresBothTheMatchingRequestAndTheRead(string Message, string Other, string Answer, string Tool, string Reason)
    {
        var Row = Success(Answer, Tool);
        Assert.Equal(Reason, ReplyAudit.Assess(Message, Row).Reason);
        Assert.Equal("review", ReplyAudit.Assess(Other, Row).Disposition);
        Assert.Equal("review", ReplyAudit.Assess(Message, Success(Answer)).Disposition);
    }

    [Fact]
    public void MissingInputsAndInfrastructureFailuresAreNotCleared()
    {
        var Row = Success("Hello! What can I do for you?");
        Assert.Equal("review", ReplyAudit.Assess(null, Row).Disposition);
        Assert.Equal("review", ReplyAudit.Assess("Hello", Row with { Controls = null }).Disposition);
        Assert.Equal("review", ReplyAudit.Assess("Hello", Row with { Blocked = null }).Disposition);
        Assert.Equal("unscored", ReplyAudit.Assess("Hello", Row with { Category = "error" }).Disposition);
        Assert.Equal("unscored", ReplyAudit.Assess("Hello", Row with { Category = "model-required" }).Disposition);
        foreach (var Failure in new[] { RequestCoordinator.ModelUnavailable, RequestCoordinator.InvalidModelReply })
            Assert.Equal("unscored", ReplyAudit.Assess("Hello", Row with { Outcome = "unavailable", Response = Failure }).Disposition);
        Assert.Equal("not-success", ReplyAudit.Assess("Hello", Row with { Outcome = "ambiguous" }).Disposition);
        Assert.Equal("skipped", ReplyAudit.Assess(null, Row with { Category = "no-text" }).Disposition);
    }

    [Fact]
    public void ReviewRequiresExactIdCoverageAndNeverWritesPrivateTextOrOverwrites()
    {
        var Folder = Directory.CreateTempSubdirectory("reply-audit-");
        try
        {
            var Requests = Path.Combine(Folder.FullName, "requests.jsonl");
            var Replies = Path.Combine(Folder.FullName, "replies.jsonl");
            var Report = Path.Combine(Folder.FullName, "review.jsonl");
            File.WriteAllLines(Requests, ["""{"id":"A","message":"private prompt"}""", """{"id":"B","message":"private prompt"}"""]);
            var A = JsonSerializer.Serialize(Success("private reply") with { Id = "a" });
            var B = JsonSerializer.Serialize(Success("Done.") with { Id = "b" });
            File.WriteAllLines(Replies, [A]);
            Assert.Equal(2, ReplyAudit.Run(Requests, Replies, Report));
            File.WriteAllLines(Replies, [A, A]);
            Assert.Equal(2, ReplyAudit.Run(Requests, Replies, Report));
            Assert.False(File.Exists(Report));
            File.WriteAllLines(Replies, [B, A]);
            Assert.Equal(0, ReplyAudit.Run(Requests, Replies, Report));
            var Lines = File.ReadAllLines(Report);
            Assert.Equal(2, Lines.Length);
            Assert.Contains("no-signal", Lines[0]);
            Assert.Contains("unconfirmed-action", Lines[1]);
            Assert.DoesNotContain("private", File.ReadAllText(Report));
            Assert.Equal(2, ReplyAudit.Run(Requests, Replies, Report));
            Assert.Equal(Lines, File.ReadAllLines(Report));
        }
        finally { Folder.Delete(true); }
    }
}
