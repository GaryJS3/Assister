using Assister.Contracts;
using Assister.Voice;

// Only fixed, non-actuating responses. Never echo microphone text in a reply.
internal sealed class OfficeSimulator(ILogger<OfficeSimulator> Log) : ILivePilotCoordinator, ISimulatedLights
{
    public Task<bool> TurnOnAsync(string Room)
    {
        Log.LogInformation("Simulator counted one light command");
        return Task.FromResult(true);
    }

    public Task<RequestResult> ProcessAsync(UserRequest Request, CancellationToken Token) =>
        ProcessStreamingAsync(Request, (_, _) => Task.CompletedTask, Token);

    public async Task<RequestResult> ProcessStreamingAsync(UserRequest Request,
        Func<string, CancellationToken, Task> OnText, CancellationToken Token)
    {
        var Topic = LiveSessionRules.PilotTopic(Request.Message);
        var Target = Topic == "named-stop" ? PilotStopTargets.Resolve(Request.Message) : null;
        string[] Parts = Topic switch
        {
            "forecast" => ["Today's forecast is mostly sunny, ", "with light winds this afternoon. ", "Clouds will move in after six."],
            "tomorrow" => ["Tomorrow will be mostly sunny, ", "with showers after six."],
            "calendar" => ["Your first meeting is at nine. ", "At eleven, you have a project review. ", "Lunch is at noon."],
            "time" => ["The simulated time is ten o'clock."],
            "named-stop" when Target != null => [$"I heard the {Target}. This is a simulation."],
            "named-stop" => ["Which timer, fan or alert did you mean?"],
            "lights" => ["Which simulated lights do you mean?"],
            _ => throw new InvalidOperationException("Unsupported simulator topic.")
        };
        if (Topic == "named-stop")
            Log.LogInformation("Simulator selected named-stop target={Target}", Target?.Replace(' ', '-') ?? "unresolved");
        else Log.LogInformation("Simulator selected {Topic}", Topic);
        foreach (var Part in Parts)
        {
            Token.ThrowIfCancellationRequested();
            await OnText(Part, Token);
        }
        return new(string.Concat(Parts), Request.ConversationId, "office-simulator", Guid.NewGuid(), "succeeded", [], null, 0);
    }
}
