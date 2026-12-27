namespace Assister.Contracts;

public sealed record UserRequest(string Message, string SatelliteId = "test", string? Area = null, Guid? ConversationId = null, bool NewConversation = false,
    IReadOnlyList<InputDocument>? Documents = null, string? DeviceId = null)
{
    public LiveVoiceTrace? VoiceTrace { get; init; }
}

// Diagnostic evidence from the live host only. Never an input to intent matching or tool authorization.
public sealed record LiveVoiceTrace(Guid SessionId, uint Session, uint Reply, string Transcript, string VerifiedText,
    string RoutedText, string? Language, long RecognitionMilliseconds, string? Decision = null);

public sealed record FollowUpWindows(int Command = 4, int Fact = 5, int General = 8, int Clarification = 15, int Conversation = 10)
{
    public bool Valid() => Command is >= 1 and <= 30 && Fact is >= 1 and <= 30 && General is >= 1 and <= 30
        && Clarification is >= 1 and <= 30 && Conversation is >= 1 and <= 30;
}

public sealed record RequestResult(string Response, Guid? ConversationId, string HandledBy, Guid RunId,
    string Outcome, IReadOnlyList<string> EntityIds, double? ResolutionConfidence, double DurationMilliseconds, string? SpokenResponse = null)
{
    // Compatibility for existing clients and audit columns. This is the Assister interaction ID, never an Activity trace ID.
    public Guid TraceId => RunId;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public FollowUpWindows? FollowUp { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RingCommand { get; init; }
}

public interface IRequestCoordinator
{
    Task<RequestResult> ProcessAsync(UserRequest Request, CancellationToken CancellationToken);
}

public interface IStreamingRequestCoordinator : IRequestCoordinator
{
    Task<RequestResult> ProcessStreamingAsync(UserRequest Request,
        Func<string, CancellationToken, Task> OnText, CancellationToken CancellationToken);
}

public static class RequestInputLimits
{
    public static bool ValidDocuments(UserRequest Request) => Request.Documents is not { } Items
        || Items.Count <= 8 && Items.All(Item => Item is not null && Item.Name is { Length: > 0 and <= 128 }
            && Item.Text is not null && !Item.Text.Contains('\0')) && Items.Sum(Item => Item.Text.Length) <= 12000;
}
