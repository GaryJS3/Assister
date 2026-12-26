using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Assister.Contracts;
using Assister.Conversations;
using Assister.Diagnostics;
using Assister.Satellites;

namespace Assister.Voice;

internal sealed record LivePlaybackConfirmation(Guid ConversationId, Guid RunId, string SatelliteId);
internal sealed record LiveVoiceFrame(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RequestResult? Result = null);

internal static class LiveVoiceEndpoints
{
    internal const string MediaType = "application/x-ndjson";
    internal const string TokenHeader = "X-Office-Token";
    internal const string PlaybackPath = "/api/office/playback";
    internal const string NativePath = "/api/native/message";

    internal static void Map(WebApplication App)
    {
        App.MapPost("/api/test/message", MessageAsync);
        App.MapPost(NativePath, MessageAsync);
        App.MapPost(PlaybackPath, async (LivePlaybackConfirmation Receipt, HttpContext Context, IRequestCoordinator Coordinator,
            IConfiguration Configuration, CancellationToken Token) =>
        {
            if (AuthenticatedRoom(Context.Request, Receipt.SatelliteId, Configuration) == null) return Results.StatusCode(403);
            if (Receipt.ConversationId == Guid.Empty || Receipt.RunId == Guid.Empty || Coordinator is not ConversationCoordinator Conversations)
                return Results.BadRequest();
            return await Conversations.MarkOfficeFinishedAsync(Receipt.ConversationId, Receipt.SatelliteId, Receipt.RunId, Token)
                ? Results.NoContent() : Results.Conflict();
        });
    }

    private static NativeRoomSettings? AuthenticatedRoom(HttpRequest Request, string? SatelliteId, IConfiguration Configuration)
    {
        if (Request.Headers.ContainsKey("Origin") || SatelliteId?.StartsWith("echomuse-", StringComparison.Ordinal) != true ||
            NativeRoomSettings.Find(Configuration, SatelliteId["echomuse-".Length..]) is not { } Room ||
            Room.Token is not { Length: >= 32 } Key || SatelliteId != "echomuse-" + Room.DeviceId) return null;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Key),
            Encoding.UTF8.GetBytes(Request.Headers[TokenHeader].ToString())) ? Room : null;
    }

    private static async Task<IResult> MessageAsync(UserRequest Request, IRequestCoordinator Coordinator, RunStore Store,
        VoicePipelinePolicy Policy, HttpContext Context, IConfiguration Configuration, CancellationToken CancellationToken)
    {
        var Native = Context.Request.Path.StartsWithSegments(NativePath);
        var Office = Native || Context.Request.Headers.ContainsKey(TokenHeader);
        if (Office && (Request.VoiceTrace is not { Session: > 0, Reply: > 0 } Trace ||
            Trace.SessionId == Guid.Empty || Request.DeviceId != null ||
            AuthenticatedRoom(Context.Request, Request.SatelliteId, Configuration) is not { } Room ||
            Native == string.Equals(Room.Area, "office", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Room.Area, Request.Area, StringComparison.OrdinalIgnoreCase))) return Results.StatusCode(403);
        var Stream = Office && Context.Request.Headers.Accept == MediaType;
        if (Stream)
        {
            Context.Response.ContentType = MediaType;
            Context.Response.Headers.CacheControl = "no-store";
        }
        // Keep single, complete responses buffered for outcome-specific tones and
        // deterministic formatting. Only approved multi-part prose can start early.
        string? First = null;
        var Streaming = false;
        async Task DeltaAsync(string Text, CancellationToken Token)
        {
            if (Text.Length == 0) return;
            if (!Streaming)
            {
                if (First == null) { First = Text; return; }
                Streaming = true;
                Text = First + Text;
            }
            await WriteAsync(new(Text), Token);
        }
        async Task WriteAsync(LiveVoiceFrame Frame, CancellationToken Token)
        {
            await JsonSerializer.SerializeAsync(Context.Response.Body, Frame, JsonSerializerOptions.Web, Token);
            await Context.Response.WriteAsync("\n", Token);
            await Context.Response.Body.FlushAsync(Token);
        }

        var Voice = Request.VoiceTrace;
        using var Run = RunTracing.BeginRun(Store, Voice is null ? "debug" : "voice", Request.SatelliteId, Request.Area,
            Voice?.SessionId, Request.ConversationId, Request.Message);
        if (Voice is not null)
        {
            using (var Recognition = RunTracing.Start("SpeechToText", "Live transcript import",
                $"The live host reported {Voice.RecognitionMilliseconds} ms for the primary transcription."))
            {
                Recognition.Metadata(new { Voice.Session, Voice.Reply, Voice.Language, Voice.RecognitionMilliseconds });
                Recognition.Output(new { text = Voice.Transcript });
                Recognition.Complete();
            }
            using (var Routing = RunTracing.Start("VoiceRouting", "Live voice routing",
                "Compare stop verification, wake phrase removal and follow-up expansion with the text sent to the controller."))
            {
                Routing.Input(new { Voice.Transcript, Voice.VerifiedText });
                Routing.Output(new { Voice.RoutedText, controllerText = Request.Message });
                Routing.Metadata(new { Voice.Decision, verificationChanged = Voice.Transcript != Voice.VerifiedText,
                    routingChanged = Voice.VerifiedText != Voice.RoutedText, coordinatorChanged = Voice.RoutedText != Request.Message });
                Routing.Complete();
            }
            Request = Request with { VoiceTrace = null };
        }
        using (var Input = RunTracing.Start("Input", "Text input", "Text received by the controller before conversation and intent processing."))
        {
            Input.Metadata(new { Request.SatelliteId, Request.Area, Request.ConversationId });
            Input.Output(new { text = Request.Message });
            Input.Complete();
        }
        var Windows = Voice is null ? null : await Policy.WindowsAsync(Request.SatelliteId, CancellationToken);
        var Result = Office && Coordinator is ConversationCoordinator Conversations
            ? await Conversations.ProcessOfficeAsync(Request, Stream ? DeltaAsync : null, CancellationToken)
            : await Coordinator.ProcessAsync(Request, CancellationToken);
        if (Windows is not null) Result = Result with { FollowUp = Windows };
        RunTracing.Response(Result.Response, Result.SpokenResponse ?? VoiceFormatter.Format(Result.Response), Result.Outcome, Result.HandledBy, Result.ConversationId);
        Run.Complete(Result.Outcome);
        if (!Stream) return Result.Outcome == "invalid-request" ? Results.BadRequest(Result) : Results.Ok(Result);
        await WriteAsync(new(Result: Result), CancellationToken);
        return Results.Empty;
    }
}
